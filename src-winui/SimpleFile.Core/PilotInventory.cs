using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed record PilotInventoryEntry(string Component, string Path, long Length, string Sha256);
internal sealed record PilotInventoryManifest(int Version, string Target, string InstallId, long Sequence,
    long Expires, bool Held, PilotInventoryEntry[] Files);

// Offline trial fixture only. The trusted caller supplies its pinned public key,
// durable sequence floor and component selection independently of the candidate.
internal sealed class PilotInventory : IDisposable
{
    internal const string Executable = "SumaFile.PilotTrial.exe";
    internal const string DataFile = "trial-data.bin";
    private const string Target = "sumafile/pilot-trial/windows-x64";
    private const long MaxFile = 64L << 20, MaxGeneration = 128L << 20, Margin = 16L << 20;
    private static readonly string[] Required = [Executable, "SumaFile.PilotTrial.dll",
        "SumaFile.PilotTrial.deps.json", "SumaFile.PilotTrial.runtimeconfig.json"];
    private static readonly JsonSerializerOptions Format = new()
    {
        MaxDepth = 5, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly List<IDisposable> _pins = [];
    private readonly List<(PilotInventoryEntry Entry, FileStream File)> _files = [];
    private readonly string _install;
    private readonly long _expires;
    internal string Root { get; }
    internal string Digest { get; }
    internal string InstallId { get; }
    internal long Sequence { get; }
    internal bool IncludeData { get; }
    internal string ExecutableDigest { get; }

    internal static string InstallIdentity(string installRoot)
    {
        if (Path.GetFileName(installRoot) != "pilot-install") throw Invalid();
        CheckDirectory(installRoot);
        var stamp = FileRevision.Read(installRoot).Split('.');
        if (stamp.Length != 6) throw Invalid();
        return Hash(Encoding.UTF8.GetBytes($"{Target}\0{installRoot}\0{stamp[0]}.{stamp[1]}"));
    }

    // Constructs unsigned test metadata. Signing and private keys stay outside Core.
    internal static PilotInventoryManifest Describe(string installRoot, string source, long sequence, long expires)
    {
        var identity = InstallIdentity(installRoot);
        CheckDirectory(source);
        using var directory = PinFolder(source);
        var entries = Names(source).Select(name =>
        {
            var component = Component(name);
            using var file = FileRevision.OpenOrdinaryFile(Path.Combine(source, name));
            return new PilotInventoryEntry(component, name, file.Length, Fingerprint(file));
        }).ToArray();
        CheckEntries(entries);
        return new(1, Target, identity, sequence, expires, false, entries);
    }

    internal static PilotInventory Stage(string installRoot, string source, byte[] bytes, byte[] signature,
        byte[] pinnedKey, long previousSequence, bool includeData) =>
        new(installRoot, source ?? throw Invalid(), bytes, signature, pinnedKey, previousSequence, includeData);

    internal static PilotInventory Open(string installRoot, byte[] bytes, byte[] signature,
        byte[] pinnedKey, long previousSequence, bool includeData) =>
        new(installRoot, null, bytes, signature, pinnedKey, previousSequence, includeData);

    private PilotInventory(string installRoot, string? source, byte[] bytes, byte[] signature,
        byte[] pinnedKey, long previousSequence, bool includeData)
    {
        if (bytes is not { Length: > 0 and <= 16384 } || signature is not { Length: 64 }
            || pinnedKey is not { Length: > 0 and <= 256 } || previousSequence < 0) throw Invalid();
        bytes = [.. bytes];
        var manifest = Verify(bytes, signature, pinnedKey);
        if (manifest.Version != 1 || manifest.Target != Target || manifest.Sequence <= previousSequence
            || manifest.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || manifest.Held) throw Invalid();
        CheckEntries(manifest.Files);
        if (includeData && !manifest.Files.Any(f => f.Path == DataFile)) throw Invalid();
        var selected = manifest.Files.Where(f => includeData || f.Component == "app").ToArray();
        _install = installRoot;
        _expires = manifest.Expires;
        IncludeData = includeData;
        Sequence = manifest.Sequence;
        InstallId = InstallIdentity(installRoot);
        if (manifest.InstallId != InstallId) throw Invalid();
        Digest = Hash([includeData ? (byte)1 : (byte)0, .. bytes]);
        ExecutableDigest = selected.Single(f => f.Path == Executable).Sha256;
        var generations = Path.Combine(installRoot, "generations");
        Root = Path.Combine(generations, Digest);
        try
        {
            // Pin each ancestor before touching its descendants. The trial
            // must continue to resolve to this exact directory and file set.
            foreach (var directory in Ancestors(installRoot)) _pins.Add(PinFolder(directory));
            if (InstallIdentity(installRoot) != InstallId) throw Invalid();
            if (source is not null) Directory.CreateDirectory(generations);
            _pins.Add(PinFolder(generations));
            if (source is not null) StagePayload(source, generations, manifest.Files, selected);
            _pins.Add(PinFolder(Root));
            CheckNames(Root, selected);
            foreach (var entry in selected)
            {
                var file = OpenChecked(Root, entry);
                _pins.Add(file);
                _files.Add((entry, file));
            }
            Revalidate();
        }
        catch { Dispose(); throw; }
    }

    private static PilotInventoryManifest Verify(byte[] bytes, byte[] signature, byte[] pinnedKey)
    {
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(pinnedKey, out var read);
            if (read != pinnedKey.Length || verifier.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value
                || !verifier.VerifyData(bytes, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Invalid();
            return JsonSerializer.Deserialize<PilotInventoryManifest>(bytes, Format) ?? throw Invalid();
        }
        catch (Exception e) when (e is JsonException or CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("Invalid signed trial inventory.", e);
        }
    }

    private void StagePayload(string source, string generations, PilotInventoryEntry[] inventory, PilotInventoryEntry[] selected)
    {
        CheckDirectory(source);
        if (SyncPaths.Under(source, generations)) throw Invalid();
        // Check all components together, including unselected data. Copy from
        // the verified handles so a later open cannot resolve to new content.
        var inputs = new Dictionary<PilotInventoryEntry, FileStream>();
        var directories = new Stack<IDisposable>();
        try
        {
            foreach (var directory in Ancestors(source)) directories.Push(PinFolder(directory));
            CheckNames(source, inventory);
            foreach (var entry in inventory) inputs.Add(entry, OpenChecked(source, entry));
            CheckNames(source, inventory);
            if (!Directory.Exists(Root)) Prepare(generations, selected, inputs);
        }
        finally
        {
            foreach (var input in inputs.Values) input.Dispose();
            foreach (var directory in directories) directory.Dispose();
        }
    }

    private void Prepare(string generations, PilotInventoryEntry[] selected, Dictionary<PilotInventoryEntry, FileStream> inputs)
    {
        RequireSpace(Available(), selected.Sum(file => file.Length));
        var temp = Path.Combine(generations, ".preparing-" + Guid.NewGuid().ToString("N"));
        if (!CreateDirectoryW(NativePath.VerbatimForm(temp), IntPtr.Zero))
            throw new IOException("Cannot create a fresh trial directory.");
        using var directory = FileRevision.HoldForRename(temp, directory: true, shareDelete: false);
        SyncPaths.RequireDirectory(temp);
        var owned = new List<(string Path, string Identity)>();
        try
        {
            foreach (var entry in selected)
            {
                var path = Path.Combine(temp, entry.Path);
                using var output = FileRevision.CreateReport(path);
                var id = FileRevision.ReadIdentity(output);
                if (id.Length == 0) throw Invalid();
                owned.Add((path, id));
                inputs[entry].CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            CheckNames(temp, selected);
            foreach (var entry in selected) { using var file = OpenChecked(temp, entry); }
            FileRevision.RequireHeldName(directory, temp);
            FileRevision.RenameHeld(directory, temp, Root);
        }
        catch
        {
            // Never recursively delete scratch or discard a replaced file.
            // A crash leaves an unselected directory. A retry starts clean.
            try
            {
                foreach (var item in owned)
                {
                    var stamp = FileRevision.Read(item.Path);
                    if (stamp.StartsWith(item.Identity, StringComparison.Ordinal))
                        FileRevision.DeleteConfirmed(item.Path, stamp);
                }
                FileRevision.DeleteConfirmed(temp, FileRevision.Read(temp), directory: true, held: directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal void Revalidate()
    {
        ObjectDisposedException.ThrowIf(_pins.Count == 0, this);
        if (InstallIdentity(_install) != InstallId) throw Invalid();
        foreach (var (entry, file) in _files)
        {
            FileRevision.RequireHeldName(file.SafeFileHandle, Path.Combine(Root, entry.Path));
            if (file.Length != entry.Length || Fingerprint(file) != entry.Sha256) throw Invalid();
        }
        CheckNames(Root, _files.Select(f => f.Entry));
        if (_expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw Invalid();
        RequireSpace(Available(), 0);
    }

    private static FileStream OpenChecked(string root, PilotInventoryEntry entry)
    {
        var file = FileRevision.OpenOrdinaryFile(Path.Combine(root, entry.Path));
        try
        {
            if (file.Length != entry.Length || Fingerprint(file) != entry.Sha256) throw Invalid();
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static string Fingerprint(FileStream file)
    {
        if (file.Length is < 0 or > MaxFile || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle)) throw Invalid();
        file.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static void CheckEntries(PilotInventoryEntry[] files)
    {
        if (files is not { Length: 4 or 5 }) throw Invalid();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            if (file is null || file.Component != Component(file.Path) || !names.Add(file.Path)
                || file.Length is <= 0 or > MaxFile || file.Sha256 is not { Length: 64 }
                || !file.Sha256.All(char.IsAsciiHexDigitLower)) throw Invalid();
        if (!Required.All(names.Contains) || files.Sum(f => f.Length) > MaxGeneration) throw Invalid();
    }

    private static string Component(string name) =>
        name == DataFile ? "data" : Required.Contains(name, StringComparer.Ordinal) ? "app" : throw Invalid();

    private static string[] Names(string root) => Directory.EnumerateFileSystemEntries(root)
        .Take(6).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();

    private static void CheckNames(string root, IEnumerable<PilotInventoryEntry> files)
    {
        if (!Names(root).SequenceEqual(files.Select(f => f.Path).Order(StringComparer.Ordinal))) throw Invalid();
    }

    private static void CheckDirectory(string path)
    {
        if (FileCollection.OrdinaryPath(path) != path || path.StartsWith(@"\\", StringComparison.Ordinal)) throw Invalid();
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") throw Invalid();
        // Reject a junction before examining anything beneath it.
        foreach (var directory in Ancestors(path)) SyncPaths.RequireDirectory(directory);
        if (!NativePath.VerbatimForm(SyncPaths.VerifyRoot(path)).Equals(NativePath.VerbatimForm(path),
            StringComparison.OrdinalIgnoreCase)) throw Invalid();
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        var folders = new Stack<string>();
        for (var dir = new DirectoryInfo(path); dir.Parent is not null; dir = dir.Parent)
            folders.Push(dir.FullName);
        return folders;
    }

    private static IDisposable PinFolder(string path)
    {
        var revision = FileRevision.Read(path);
        // Sibling activity in a shared ancestor can change its timestamps
        // between the handle and path reads. Never recapture its identity.
        for (var attempt = 0; ; attempt++)
        {
            try { return FileRevision.HoldFolder(path, revision) ?? throw Invalid(); }
            catch (IOException) when (attempt < 4 && FileRevision.SameFolder(path, revision))
            {
                Thread.Sleep(2 << attempt);
            }
        }
    }

    private long Available() => new DriveInfo(Path.GetPathRoot(_install)!).AvailableFreeSpace;
    internal static void RequireSpace(long available, long content)
    {
        // Older generations already occupy their space. Staging uses one
        // additional full copy, renamed in place, plus a fixture safety margin.
        if (content is < 0 or > MaxGeneration || available < content + Margin)
            throw new IOException("Insufficient space for the trial generation.");
    }

    public void Dispose()
    {
        for (var i = _pins.Count - 1; i >= 0; --i) _pins[i].Dispose();
        _pins.Clear();
        _files.Clear();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException Invalid() => new("The pilot trial inventory cannot be trusted.");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}

internal static partial class FileRevision
{
    // An exact NTFS payload has one name and just the unnamed data stream.
    internal static bool IsPlainInventoryFile(SafeFileHandle handle)
    {
        const int fileStreamInfo = 7;
        var stream = new byte[64];
        return GetFileInformationByHandle(handle, out var info) && info.Links == 1
            && ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.Device |
                FileAttributes.Offline | FileAttributes.ReparsePoint)) == 0
            && ReadStreams(handle, fileStreamInfo, stream, (uint)stream.Length)
            && BitConverter.ToUInt32(stream, 0) == 0 && BitConverter.ToUInt32(stream, 4) == 14
            && Encoding.Unicode.GetString(stream, 24, 14) == "::$DATA";
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadStreams(SafeFileHandle handle, int kind, [Out] byte[] data, uint length);
}
