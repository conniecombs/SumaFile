using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Ordinary mode already excludes the background writer. Check both queues
// before saving and before voluntarily closing, without taking ticket leases,
// probing a saved drive, replaying work or opening a database for recovery.
internal static class UpdateTransferCheckpoint
{
    private const int MaxJobs = TransferStorage.MaxIdentities;
    private const long MaxDatabaseBytes = 128L * 1024 * 1024;

    internal const string Unavailable =
        "SumaFile couldn't verify saved transfers. Review the queue and stop background transfers before updating.";

    internal static void Verify(string data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LocalCopyScope.Vacant(data)) return;
        SyncPaths.VerifyRoot(data);
        using var root = FileRevision.HoldCopyFolder(data);
        // We inspect headers and membership, not copies of the databases.
        // Allow 256 KiB per retained ID across both queues at capacity.
        long remaining = MaxJobs * 256L * 1024;
        VerifyQueue(data, background: false, ref remaining, ct);

        var workspace = Path.Combine(data, BackgroundTransfers.Workspace);
        if (LocalCopyScope.Vacant(workspace)) return;
        using var parent = FileRevision.HoldCopyFolder(workspace, exactLeaf: true);
        var profile = Path.Combine(workspace, "profile");
        using var owner = FileRevision.HoldCopyFolder(profile, exactLeaf: true);
        VerifyQueue(profile, background: true, ref remaining, ct);

        // The original job remains the fallback during an interrupted handoff.
        var archives = Directory.EnumerateFileSystemEntries(profile, "legacy-*").Take(MaxJobs + 1).ToArray();
        if (archives.Length > MaxJobs || archives.Any(p => !p.EndsWith(".saved", StringComparison.Ordinal)))
            throw new InvalidDataException(Unavailable);
        foreach (var path in archives)
        {
            ct.ThrowIfCancellationRequested();
            var id = TicketId(Path.GetFileName(path), "legacy-", ".saved");
            using var file = Pin(path, ref remaining);
            using var db = TransferStorage.OpenSnapshot(path, file, ct);
            TransferStorage.QueueVersion(db);
            TransferTicket.ReadStoredHeader(db, id);
        }
    }

    private static void VerifyQueue(string profile, bool background, ref long remaining, CancellationToken ct)
    {
        var queue = Path.Combine(profile, "transfer-queue");
        if (!background && LocalCopyScope.Vacant(queue)) return;
        using var directory = FileRevision.HoldCopyFolder(queue, exactLeaf: true);
        var files = TransferStorage.CheckpointedQueue(queue, MaxJobs);
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? catalog = null;
        var leases = new HashSet<Guid>();
        var tickets = new HashSet<Guid>();
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            using var file = Pin(path, ref remaining);
            if (background && name.EndsWith(".busy", StringComparison.Ordinal) && file.Length == 0)
            {
                leases.Add(TicketId(name, "", ".busy"));
                continue;
            }

            using var db = TransferStorage.OpenSnapshot(path, file, ct);
            var version = TransferStorage.QueueVersion(db);
            if (background && name == "copy-index.db")
            {
                catalog = ReadCatalog(db, version);
                continue;
            }
            var id = TicketId(name, "", ".queue");
            if (!tickets.Add(id) || tickets.Count > MaxJobs) throw new InvalidDataException(Unavailable);
            if (!background) TransferTicket.ReadStoredHeader(db, id);
            else if (LocalCopyPilot.ReadStoredIntent(db, profile, id).Accepted) accepted.Add(id.ToString("N"));
        }
        var compatible = catalog is null ? !background || tickets.Count == 0 : catalog.SetEquals(accepted);
        if (!compatible || !leases.IsSubsetOf(tickets)
            || !files.SequenceEqual(TransferStorage.CheckpointedQueue(queue, MaxJobs)))
            throw new InvalidDataException(Unavailable);
    }

    internal static HashSet<string> ReadCatalog(LocalDatabase db, long version)
    {
        if (!TransferStorage.Catalog.Supports(version)) throw new InvalidDataException(Unavailable);
        using var profile = db.Prepare("""
            SELECT jobs FROM profile WHERE id=1 AND typeof(jobs)='integer' AND jobs BETWEEN 0 AND ?1
                AND typeof(high_water)='integer' AND high_water BETWEEN 0 AND ?2
                AND high_water=(SELECT count(*) FROM changes)
                AND high_water=coalesce((SELECT max(seq) FROM changes),0)
            """);
        if (!profile.Bind(1, MaxJobs).Bind(2, MaxJobs * 3).Read()) throw new InvalidDataException(Unavailable);
        var jobs = profile.Long(0);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var query = db.Prepare("SELECT operation FROM changes WHERE phase=1 LIMIT ?1");
        query.Bind(1, MaxJobs + 1);
        while (query.Read())
            if (!ids.Add(query.Text(0))) throw new InvalidDataException(Unavailable);
        if (ids.Count != jobs || profile.Read()) throw new InvalidDataException(Unavailable);
        return ids;
    }

    private static Guid TicketId(string name, string prefix, string suffix)
    {
        if (name.Length != prefix.Length + 32 + suffix.Length ||
            !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var id) || id == Guid.Empty ||
            name != $"{prefix}{id:N}{suffix}") throw new InvalidDataException(Unavailable);
        return id;
    }

    private static FileStream Pin(string path, ref long remaining)
    {
        var file = FileRevision.OpenOrdinaryFile(path);
        try
        {
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length > MaxDatabaseBytes
                || (remaining -= file.Length) < 0)
                throw new InvalidDataException(Unavailable);
            return file;
        }
        catch { file.Dispose(); throw; }
    }
}
