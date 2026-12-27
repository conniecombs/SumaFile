using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace SimpleFile.Core;

// Only an explicitly created child of the disposable portable fixture is owned.
// Moving the tree requires manual recovery: its selection, profile markers and
// release signatures all refer to the original directory and volume.
internal sealed class PilotPortable : IDisposable
{
    internal const string Marker = "portable-owner.bin";
    private const string Scope = "sumafile/portable-pilot/v1";
    private sealed record Identity(string Scope, string Install, string Parent, string File, string Account);
    private readonly Stack<IDisposable> _pins = [];
    private readonly FileStream _file;
    internal string Root { get; }
    internal string Digest { get; }

    internal static PilotPortable Enroll(string location, bool optIn, byte[] publisher, Func<byte[], byte[]> sign)
    {
        if (!optIn || sign is null || publisher is not { Length: > 0 and <= 256 }) throw Invalid();
        return new(Path.Combine(location, "pilot-install"), [.. publisher], sign);
    }

    internal static PilotPortable? Validate(string root, PilotSelection state)
    {
        if (state.PortableDigest is null)
        {
            if (IsFixtureRoot(root)) throw Invalid();
            try { _ = File.GetAttributes(Path.Combine(root, Marker)); }
            catch (FileNotFoundException) { return null; }
            throw Invalid();
        }
        if (state.Registration is not null || state.Consent?.BridgeSignature is not null) throw Invalid();
        var portable = new PilotPortable(root, state.PortablePublisher ?? state.Publisher, null);
        if (portable.Digest == state.PortableDigest) return portable;
        portable.Dispose();
        throw Invalid();
    }

    internal static bool IsFixtureRoot(string root)
    {
        var location = Path.GetDirectoryName(root);
        if (location is null || Path.Combine(location, "pilot-install") != root ||
            !Path.IsPathFullyQualified(location) || location.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetFullPath(location) != location) return false;
        var workspace = Directory.GetParent(location);
        return workspace?.Parent is not null &&
            workspace.Parent.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
            workspace.Name.StartsWith("sf-portable-", StringComparison.Ordinal) &&
            workspace.Name.Length > "sf-portable-".Length;
    }

    private PilotPortable(string root, byte[] publisher, Func<byte[], byte[]>? sign)
    {
        Root = root;
        if (!IsFixtureRoot(root)) throw Invalid();
        var location = Path.GetDirectoryName(root)!;
        try
        {
            PilotInventory.CheckDirectory(location);
            foreach (var ancestor in PilotInventory.Ancestors(location)) _pins.Push(PilotInventory.PinFolder(ancestor));
            CheckLocation(location);
            if (sign is not null && !CreateDirectoryW(NativePath.VerbatimForm(root), IntPtr.Zero))
                throw new IOException("Choose a new portable directory or use a manual ZIP.");
            _pins.Push(PilotInventory.PinFolder(root));
            PilotInventory.CheckDirectory(root);
            var path = Path.Combine(root, Marker);
            if (sign is not null)
            {
                // Never adopt an older directory or clean up a partial enrollment.
                // A failed create or signature requires a different empty location.
                if (Directory.EnumerateFileSystemEntries(root).Any()) throw Invalid();
                using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                var data = JsonSerializer.SerializeToUtf8Bytes(Describe(writer));
                var signature = sign([.. data]);
                if (signature is not { Length: 64 } ||
                    PilotInventory.Verify<Identity>(data, signature, publisher) != Describe(writer)) throw Invalid();
                writer.Write(signature);
                writer.Write(data);
                writer.Flush(true);
            }
            _file = FileRevision.OpenOrdinaryFile(path);
            _pins.Push(_file);
            Digest = ReadMarker(publisher, enrolled: sign is null);
        }
        catch { Dispose(); throw; }
    }

    private Identity Describe(FileStream file)
    {
        using var user = WindowsIdentity.GetCurrent();
        var parent = FileRevision.Read(Path.GetDirectoryName(Root)!).Split('.');
        var id = FileRevision.ReadIdentity(file);
        if (parent.Length != 6 || id.Length == 0 || user.User is null) throw Invalid();
        return new(Scope, PilotInventory.InstallIdentity(Root), parent[0] + "." + parent[1], id, user.User.Value);
    }

    private string ReadMarker(byte[] publisher, bool enrolled)
    {
        if (!FileRevision.IsPlainInventoryFile(_file.SafeFileHandle) || _file.Length is <= 64 or > 4096 ||
            (File.GetAttributes(Root) & (FileAttributes.ReadOnly | FileAttributes.Offline)) != 0)
            throw Invalid();
        var bytes = new byte[(int)_file.Length];
        _file.Position = 0;
        _file.ReadExactly(bytes);
        if (PilotInventory.Verify<Identity>(bytes[64..], bytes[..64], publisher) != Describe(_file)) throw Invalid();
        CheckContents(enrolled);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private void CheckContents(bool enrolled)
    {
        bool selection = false, launch = false;
        foreach (var entry in new DirectoryInfo(Root).EnumerateFileSystemInfos())
        {
            var directory = entry.Name switch
            {
                "generations" or "profiles" or "shadows" => true,
                Marker or "launch.lock" or "selection.lock" or "selection.bin" or "drain.lock" => false,
                _ => throw Invalid(),
            };
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0 ||
                entry.Attributes.HasFlag(FileAttributes.Directory) != directory) throw Invalid();
            // An activation can hold the locks exclusively. Use the directory
            // entry here, then check the actual handle at lock acquisition.
            if (entry.Name is "launch.lock" or "selection.lock" or "drain.lock")
            {
                if (entry is not FileInfo { Length: 0 }) throw Invalid();
                selection |= entry.Name == "selection.lock";
                launch |= entry.Name == "launch.lock";
            }
        }
        if (enrolled && (!selection || !launch)) throw Invalid();
    }

    internal void Revalidate(string root, byte[] publisher)
    {
        if (Root != root || Digest != ReadMarker(publisher, enrolled: false)) throw Invalid();
        CheckLocation(Path.GetDirectoryName(root)!);
    }

    private static void CheckLocation(string location)
    {
        if ((File.GetAttributes(location) & (FileAttributes.ReadOnly | FileAttributes.Offline)) != 0)
            throw Invalid();
        CheckRegistration(location, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI", "InstallLocation");
        CheckRegistration(location, @"Software\SumaFile\WinUI", "InstallDir");
    }

    private static void CheckRegistration(string location, string key, string value)
    {
        using var registration = Registry.CurrentUser.OpenSubKey(key, writable: false);
        if (registration is null) return;
        if (registration.GetValue(value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string path ||
            registration.GetValueKind(value) != RegistryValueKind.String)
            throw Invalid();
        RequireSeparate(location, path);
        // Check the registered root's canonical form to rule out aliases and
        // junctions. Never enumerate an unrelated install or resolve UNC paths.
        var other = FileCollection.OrdinaryPath(path);
        if (new DriveInfo(Path.GetPathRoot(other)!).DriveType != DriveType.Fixed) throw Invalid();
        PilotInventory.CheckDirectory(other);
    }

    internal static void RequireSeparate(string location, string path)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw Invalid();
        var other = FileCollection.OrdinaryPath(path);
        if (SyncPaths.Under(location, other) ||
            SyncPaths.Under(other, location)) throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("Portable ownership could not be verified. Keep the original files and use a manual ZIP.");

    public void Dispose()
    {
        while (_pins.TryPop(out var pin)) pin.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}
