using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

// A reminder for the one outstanding Explorer conflict, before there is
// an operation or a user decision. It owns no reservation or queue entry.
internal sealed class BackgroundConflict
{
    private const string Name = "pending-copy-review.bin";
    private const int Limit = 128 * 1024;
    private static string FileName => Path.Combine(BackgroundTransfers.Profile, Name);
    private static readonly JsonSerializerOptions Format = new()
    {
        MaxDepth = 4, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Entry(int Version, Guid Id, string[] Sources, string Destination, bool Tree, string Digest);
    private readonly Entry _entry;
    private readonly string _revision;

    internal IReadOnlyList<string> Sources => Array.AsReadOnly(_entry.Sources);
    internal string Input => Path.GetDirectoryName(_entry.Sources[0])!;
    internal string Destination => _entry.Destination;
    internal bool Tree => _entry.Tree;

    private BackgroundConflict(Entry entry, string revision)
    {
        Validate(entry);
        if (revision.Length == 0) throw Invalid();
        _entry = entry;
        _revision = revision;
    }

    private static void Validate(Entry entry)
    {
        if (entry.Version != 1 || entry.Id == Guid.Empty ||
            entry.Digest is not { Length: 64 } || !entry.Digest.All(char.IsAsciiHexDigit) ||
            entry.Sources is not { Length: > 0 and <= ExplorerEngineRoute.SelectionLimit } ||
            entry.Tree && entry.Sources.Length != 1 ||
            entry.Sources.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(entry.Destination) ||
            entry.Sources.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entry.Sources.Length)
            throw Invalid();
        var workspace = Path.GetDirectoryName(BackgroundTransfers.Profile)!;
        BackgroundTransfers.CheckPath(workspace, entry.Destination, folder: true);
        var input = Path.GetDirectoryName(entry.Sources[0]) ?? throw Invalid();
        foreach (var source in entry.Sources)
        {
            BackgroundTransfers.CheckPair(workspace, source, Path.Combine(entry.Destination, Path.GetFileName(source)),
                directory: entry.Tree);
            if (Path.GetDirectoryName(source) != input) throw Invalid();
        }
        BackgroundTransfers.RequireSeparateFolders(input, entry.Destination);
    }

    private static InvalidDataException Invalid() => new("Cannot verify the interrupted copy review.");
    private static byte[] Key(string profile) =>
        Encoding.UTF8.GetBytes("SumaFile.background-copy-review.v1\0" + PilotEndpoint.Identity(profile));

    internal static bool Pending => File.Exists(FileName);

    internal static string DamagedRevision()
    {
        BackgroundTransfers.RequireProfile(BackgroundTransfers.Profile);
        using var pin = FileRevision.HoldCopyFolder(BackgroundTransfers.Profile);
        using var file = FileRevision.OpenOrdinaryFile(FileName);
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle)) throw Invalid();
        var revision = FileRevision.ViewerVersion(file);
        try { _ = Read(); }
        catch (InvalidDataException) when (revision.Length > 0) { return revision; }
        throw new IOException("The reminder changed. Refresh and try again.");
    }

    internal static void PreserveDamaged(string revision)
    {
        using var pin = FileRevision.HoldCopyFolder(BackgroundTransfers.Profile);
        if (DamagedRevision() != revision) throw Invalid();
        FileRevision.MoveConfirmed(FileName, FileName + $".{Guid.NewGuid():N}.saved", revision);
    }

    internal static BackgroundConflict Begin(string[] sources, string destination, bool tree, string digest)
    {
        var profile = BackgroundTransfers.Profile;
        BackgroundTransfers.RequireProfile(profile);
        using var pin = FileRevision.HoldCopyFolder(profile);
        if (!LocalCopyScope.Vacant(FileName))
            throw new IOException("An earlier copy needs a decision. Close Explorer and choose Interrupted copy in the background window.");
        var entry = new Entry(1, Guid.NewGuid(), sources.ToArray(), destination, tree, digest);
        Validate(entry);
        var plain = JsonSerializer.SerializeToUtf8Bytes(entry, Format);
        if (plain.Length > Limit) throw Invalid();
        var data = ProtectedData.Protect(plain, Key(profile), DataProtectionScope.CurrentUser);
        if (data.Length > Limit) throw Invalid();
        // Never replace another prompt. A crash before publication leaves
        // only a private temporary file with no authority to start a copy.
        FileRevision.PublishPilotRecord(FileName, data, overwrite: false);
        var published = Read();
        if (published._entry.Id != entry.Id || published._entry.Digest != entry.Digest) throw Invalid();
        return published;
    }

    // Reading the reminder never opens a selected path, including a
    // disconnected volume. Only a new explicit review can do that.
    internal static BackgroundConflict Read()
    {
        var profile = BackgroundTransfers.Profile;
        BackgroundTransfers.RequireProfile(profile);
        using var pin = FileRevision.HoldCopyFolder(profile);
        using var file = FileRevision.OpenOrdinaryFile(FileName);
        if (file.Length is <= 0 or > Limit || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle)) throw Invalid();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        try
        {
            var plain = ProtectedData.Unprotect(bytes, Key(profile), DataProtectionScope.CurrentUser);
            return new(JsonSerializer.Deserialize<Entry>(plain, Format) ?? throw Invalid(), FileRevision.ViewerVersion(file));
        }
        catch (Exception error) when (error is CryptographicException or JsonException) { throw Invalid(); }
    }

    internal void RequireCurrent(string digest)
    {
        var live = Read();
        if (live._entry.Id != _entry.Id || live._revision != _revision || _entry.Digest != digest)
            throw new IOException("The interrupted copy changed. Dismiss the reminder and select the files again.");
    }

    // Retire before any folder ticket, queue row or writer is created.
    // An old window racing a second approval cannot consume a newer reminder.
    internal void Retire()
    {
        using var pin = FileRevision.HoldCopyFolder(BackgroundTransfers.Profile);
        RequireCurrent(_entry.Digest);
        FileRevision.DeleteConfirmed(FileName, _revision);
    }
}
