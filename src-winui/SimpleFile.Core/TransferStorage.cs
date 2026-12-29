using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Shared by ordinary Setup, the saved job reader and the managed update
// trial. The release checks compare these ranges with the signed declaration.
internal static class TransferStorage
{
    // Retention compacts old receipts but keeps the original IDs and tickets.
    // The managed trial has a separate, smaller sealed-snapshot budget.
    internal const int MaxIdentities = 16_384;

    internal readonly record struct Format(string Name, int First, int Last)
    {
        internal bool Supports(long version) => version >= First && version <= Last;
    }

    internal static readonly Format Saved = new("saved-transfer", 1, 3);
    internal static readonly Format Catalog = new("transfer-catalog", 1, 8);
    internal static readonly Format Proposal = new("copy-proposal", 4, 5);
    // 6 is an outstanding skip for the engine to resolve.
    internal static readonly Format Reviewed = new("reviewed-transfer", 7, 12);

    internal static LocalDatabase OpenSnapshot(string path, FileStream file, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[20];
        file.ReadExactly(header);
        file.Position = 0;
        if (!header[..16].SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1)
            throw new InvalidDataException("Unrecognized or uncheckpointed database.");
        return LocalDatabase.OpenCheckpoint(path, ct);
    }

    internal static long QueueVersion(LocalDatabase db)
    {
        // Match the engine's write transactions. A readable ticket or catalog
        // with a persistent trigger cannot be reopened safely for new work.
        if (db.Scalar("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='trigger')") != 0)
            throw new InvalidDataException("Unsupported trigger in transfer storage.");
        return db.Scalar("PRAGMA user_version");
    }

    internal static string[] CheckpointedQueue(string queue, int ticketLimit)
    {
        var limit = checked(2 * ticketLimit + 1); // tickets, leases and the index
        var files = Directory.EnumerateFileSystemEntries(queue).Take(limit + 1).Order(StringComparer.Ordinal).ToArray();
        if (files.Length > limit) throw new InvalidDataException("Unbounded queue.");
        // Opening a WAL database can create shared memory even with a read-only
        // connection. Require a clean checkpoint before opening any database.
        if (files.Any(path => path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A database checkpoint is incomplete.");
        return files;
    }
}
