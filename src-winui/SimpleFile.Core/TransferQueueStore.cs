using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum SavedTransferState { Queued, Running, Paused, WaitingForDrive, Interrupted, Held, Review, Reviewed, SyncReview }

public sealed record SavedTransfer(Guid Id, bool Move, string Destination, long Count, string FirstSource,
    DateTimeOffset Created, SavedTransferState State, bool Exact, TransferPolicy? Policy)
{
    internal TransferTarget? ChosenFolder { get; init; }
    public string Label => $"{(State == SavedTransferState.SyncReview ? "Sync" : Move ? "Move" : "Copy")} · {Count:N0} {(Count == 1 ? "item" : "items")} · {Status}";
    // Versions through 0.8.1 persisted destination holds. Keep these records readable without
    // applying them to any other job. A sync plan or uncertain source removal cannot be replayed.
    public bool LegacyResult => State is SavedTransferState.Review or SavedTransferState.Reviewed or SavedTransferState.SyncReview;
    public bool CanResume => State != SavedTransferState.SyncReview && !(Move && LegacyResult);
    public bool Started => State is not (SavedTransferState.Queued or SavedTransferState.Held);
    public string Status => State switch
    {
        SavedTransferState.Queued => "Queued",
        SavedTransferState.Held => "Paused before starting",
        SavedTransferState.Paused => "Paused",
        SavedTransferState.WaitingForDrive => "Waiting for drive",
        SavedTransferState.SyncReview => "Compare again before syncing",
        SavedTransferState.Review or SavedTransferState.Reviewed when Move => "Check both folders before moving again",
        SavedTransferState.Review or SavedTransferState.Reviewed => "Interrupted · recheck on resume",
        _ => "Interrupted",
    };
    public string Icon => Move ? "\uE8DE" : "\uE8C8";
    public string Route => $"{FirstSource}  →  {Destination}";
    public string CreatedText => Created.LocalDateTime.ToString("g");
    public string Details => $"{FirstSource}{(Count > 1 ? $" and {Count - 1:N0} more" : "")}\n→ {Destination}   ·   {Created.LocalDateTime:g}";
    public override string ToString() => $"{Label}\n{Details}";
}

/// <summary>
/// Each local copy or move owns a small SQLite database. Exclusive leases live
/// only as long as the owning process. No running window's job can be resumed
/// or forgotten by another. The list is read from headers only at startup.
/// </summary>
public sealed class TransferQueueStore
{
    private readonly string _folder;

    private bool HasCopyOwner()
    {
        try { _ = File.GetAttributes(Path.Combine(Path.GetDirectoryName(_folder)!, "local-copy.owner")); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        return true;
    }

    public TransferQueueStore(string? directory = null) =>
        _folder = Path.Combine(directory ?? SumaFilePaths.DataDirectory, "transfer-queue");

    public TransferTicket Reserve(IReadOnlyList<string> sources, string destination, bool move,
        IReadOnlyList<TransferItemRequest>? items = null) => Reserve(sources, destination, move, items, null);

    internal TransferTicket Reserve(IReadOnlyList<string> sources, string destination, bool move,
        IReadOnlyList<TransferItemRequest>? items, TransferTarget? chosen, TransferPolicy? policy = null,
        bool syncReview = false)
    {
        if (chosen is not null && chosen.Path != destination)
            throw new InvalidDataException("The selected folder differs from the transfer destination.");
        if (sources.Count == 0 || items is not null && items.Count != sources.Count)
            throw new InvalidDataException("A transfer needs its complete list of sources.");
        Directory.CreateDirectory(_folder);
        if (HasCopyOwner())
            throw new InvalidDataException("The transfer queue belongs to the isolated copy service.");
        var id = Guid.NewGuid();
        var ticket = Take(id);
        try
        {
            // The isolated owner rechecks for existing leases after creating
            // its marker. Check it with our lease visible, before creating any job.
            if (HasCopyOwner())
                throw new InvalidDataException("The transfer queue belongs to the isolated copy service.");
        }
        catch { ticket.Dispose(); throw; }
        try
        {
            ticket.Create(sources, destination, move, items, chosen, policy, syncReview);
            return ticket;
        }
        catch
        {
            try { ticket.Forget(); }
            finally { ticket.Dispose(); }
            throw;
        }
    }

    internal string TicketPrefix(Guid id) => Path.Combine(_folder, id.ToString("N"));

    // Only a live job's exclusive lease prevents another window from claiming the same record.
    private TransferTicket Take(Guid id) => new(id, TicketPrefix(id));

    public TransferTicket Claim(Guid id, SavedTransfer? reviewed = null)
    {
        if (HasCopyOwner())
            throw new InvalidDataException("The transfer queue belongs to the isolated copy service.");
        var ticket = Take(id);
        try
        {
            // A quiescent handoff may have fenced the profile between the
            // initial check and acquisition of this ticket's lease.
            if (HasCopyOwner())
                throw new InvalidDataException("The transfer queue belongs to the isolated copy service.");
            ticket.ReadHeader();
            if (reviewed is not null && ticket.Header != reviewed)
                throw new IOException("The saved job changed. Reopen the queue to review it.");
            return ticket;
        }
        catch { ticket.Dispose(); throw; }
    }

    public IReadOnlyList<SavedTransfer> Available() => Inspect().Jobs;

    internal (IReadOnlyList<SavedTransfer> Jobs, int Unreadable) Inspect()
    {
        var list = new List<SavedTransfer>();
        var unreadable = 0;
        if (!Directory.Exists(_folder) || HasCopyOwner()) return (list, 0);
        foreach (var file in Directory.EnumerateFiles(_folder, "*.queue"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            try
            {
                using var ticket = Take(id);
                if (HasCopyOwner()) return ([], 0);
                try
                {
                    ticket.ReadHeader();
                    list.Add(ticket.Header);
                }
                catch (FileNotFoundException) { } // A concurrent completion.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    // Preserve the file and make it clear the list is incomplete.
                    unreadable++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A running window owns the lease. Its job is unavailable here.
            }
        }
        return (list.OrderBy(t => t.Created).ThenBy(t => t.Id).ToList(), unreadable);
    }

    /// <summary>Match service recovery to its queue entry without duplicating offers.</summary>
    public Guid? Match(InterruptedTransferContinuation transfer, IReadOnlyList<SavedTransfer> candidates)
    {
        // A service record can name only the remaining sources or kept files.
        // Never expand that scope to a superset in the saved queue, or claim a
        // job that had not started. Duplicate jobs need their own review.
        if (transfer.Items.Length == 0) return null;
        Guid? match = null;
        foreach (var candidate in candidates)
        {
            if (!candidate.Started || candidate.LegacyResult || candidate.Count != transfer.Items.Length
                || candidate.Move != transfer.Move || candidate.Destination != transfer.Destination) continue;
            try
            {
                using var ticket = Claim(candidate.Id);
                if (!ticket.Matches(transfer)) continue;
                if (match.HasValue) return null;
                match = candidate.Id;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        return match;
    }
}

public sealed class TransferTicket : IDisposable
{
    private readonly FileStream _lease;
    private readonly string _path;
    private readonly Guid _id;
    private bool _disposed;
    private bool _hasChecksums;
    public SavedTransfer Header { get; private set; } = null!;

    internal TransferTicket(Guid id, string prefix, bool requireNewLease = false)
    {
        _id = id;
        _path = prefix + ".queue";
        _lease = requireNewLease
            ? new FileStream(prefix + ".busy", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)
            : AcquireLease(prefix);
    }

    internal static FileStream AcquireLease(string prefix) =>
        new(prefix + ".busy", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    internal void Create(IReadOnlyList<string> sources, string destination, bool move, IReadOnlyList<TransferItemRequest>? exact,
        TransferTarget? chosen, TransferPolicy? policy, bool syncReview = false)
    {
        if (syncReview && (chosen is not null || policy is not null || move || exact is null))
            throw new InvalidDataException("Sync review requires exact paths and cannot be replayed.");
        var prefix = DestinationPrefix(destination);
        var created = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var job = new SavedTransfer(_id, move, destination, sources.Count, sources[0], created,
            syncReview ? SavedTransferState.SyncReview : SavedTransferState.Queued,
            exact is not null, SafePolicy(policy)) { ChosenFolder = chosen };
        using var db = new LocalDatabase(_path);
        db.Execute("PRAGMA synchronous=FULL;");
        using var tx = db.Begin();
        db.Execute("""
            CREATE TABLE job(created INTEGER,move INTEGER,destination TEXT,total INTEGER,example TEXT,state INTEGER,exact INTEGER,policy TEXT,checksum INTEGER NOT NULL);
            CREATE TABLE items(position INTEGER PRIMARY KEY,source TEXT NOT NULL,target TEXT NOT NULL,checksum INTEGER NOT NULL);
            """);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var add = db.Prepare("INSERT INTO items VALUES(?,?,?,?)");
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var target = exact?[i].Destination ?? PathRules.JoinPath(destination, PathRules.Basename(source));
            if (exact is not null && !PathRules.PathsEqual(source, exact[i].Source))
                throw new InvalidDataException("Inconsistent source list.");
            CheckPaths(source, target, prefix);
            add.Bind(1, i).Bind(2, source).Bind(3, target).Bind(4, Checksum(hash, _id, i, source, target)).Run();
        }
        using var header = db.Prepare("INSERT INTO job VALUES(?,?,?,?,?,?,?,?,?)");
        header.Bind(1, created.ToUnixTimeMilliseconds()).Bind(2, move ? 1 : 0).Bind(3, destination)
            .Bind(4, sources.Count).Bind(5, sources[0]).Bind(6, (int)job.State).Bind(7, exact is null ? 0 : 1)
            .Bind(8, job.Policy is null ? null : JsonSerializer.Serialize(job.Policy))
            .Bind(9, HeaderChecksum(hash, job)).Run();
        // Create Sync records directly in a review-only format. A crash between
        // two writes must never leave a runnable copy of a partial Sync batch.
        if (syncReview) db.Execute("PRAGMA user_version=3;");
        else if (chosen is null) db.Execute("PRAGMA user_version=1;");
        else
        {
            // Keep the original schema for existing jobs. Older readers refuse
            // version two so they cannot resume a job without its folder check.
            db.Execute("CREATE TABLE folder(path TEXT NOT NULL,resolved TEXT NOT NULL,identity TEXT NOT NULL);");
            using var folder = db.Prepare("INSERT INTO folder VALUES(?,?,?)");
            folder.Bind(1, chosen.Path).Bind(2, chosen.Resolved).Bind(3, chosen.Identity).Run();
            db.Execute("PRAGMA user_version=2;");
        }
        tx.Commit();
        Header = job;
        _hasChecksums = true;
    }

    // An accidental edit can still form a valid path, or turn a copy into a
    // move. Bind each row to its job and position so review can verify a page
    // independently. Keep the first 64 bits of SHA-256 in one SQLite integer.
    // This detects damage. It does not authenticate a database from elsewhere.
    private static long Checksum(IncrementalHash hash, Guid id, int position, string source, string target)
    {
        Span<byte> prefix = stackalloc byte[24];
        id.TryWriteBytes(prefix);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[16..], position);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[20..], source.Length);
        hash.AppendData(prefix);
        hash.AppendData(MemoryMarshal.AsBytes(source.AsSpan()));
        hash.AppendData(MemoryMarshal.AsBytes(target.AsSpan()));
        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return BinaryPrimitives.ReadInt64LittleEndian(digest);
    }

    // State and policy change while a job is running, including in builds
    // that predate the optional checksum columns. Only the request is fixed.
    private static long HeaderChecksum(IncrementalHash hash, SavedTransfer job)
    {
        var fields = FormattableString.Invariant(
            $"{job.Created.ToUnixTimeMilliseconds()}\0{job.Move}\0{job.Count}\0{job.Exact}\0{job.Destination}\0{job.ChosenFolder?.Resolved}\0{job.ChosenFolder?.Identity}");
        if (job.State == SavedTransferState.SyncReview) fields += "\0sync-review-only";
        return Checksum(hash, job.Id, -1, job.FirstSource, fields);
    }

    private static string DestinationPrefix(string destination)
    {
        if (!Path.IsPathFullyQualified(destination))
            throw new InvalidDataException("Cannot restore a transfer without its destination.");
        return PathRules.NormalizeComparablePath(Path.GetFullPath(destination)) + "/";
    }

    private static void CheckPaths(string source, string target, string destinationPrefix)
    {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(target)
            || !PathRules.NormalizeComparablePath(Path.GetFullPath(target)).StartsWith(destinationPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("Cannot restore a transfer outside its destination.");
    }

    internal void ReadHeader()
    {
        using var db = Open();
        ReadHeader(db);
    }

    internal void ReadHeader(LocalDatabase db) =>
        (Header, _hasChecksums) = ReadStoredHeader(db, _id);

    // A read-only update check must not create or remove a .busy lease.
    internal static (SavedTransfer Job, bool Checksums) ReadStoredHeader(LocalDatabase db, Guid id)
    {
        var version = db.Scalar("PRAGMA user_version");
        if (!TransferStorage.Saved.Supports(version)) throw new InvalidDataException("Unknown transfer queue version.");
        // Older jobs have neither column. A partial schema is never a legacy job.
        var columns = db.Scalar("""
            SELECT (SELECT count(*) FROM pragma_table_info('job') WHERE name='checksum')
                 + (SELECT count(*) FROM pragma_table_info('items') WHERE name='checksum')
            """);
        if (columns == 1) throw new InvalidDataException("Incomplete saved transfer checksums.");
        var hasChecksums = columns == 2;
        var check = hasChecksums ? ", checksum, typeof(checksum)='integer'" : "";
        using var read = db.Prepare($"""
            SELECT move,destination,total,example,created,state,exact,policy,
                typeof(move)='integer' AND typeof(total)='integer' AND typeof(created)='integer'
                AND typeof(state)='integer' AND typeof(exact)='integer'
                AND typeof(destination)='text' AND typeof(example)='text' AND typeof(policy) IN ('text','null'){check}
            FROM job
            """);
        if (!read.Read() || read.Int(8) == 0 || read.Long(2) is < 1 or > int.MaxValue
            || !Path.IsPathFullyQualified(read.Text(1)) || !Path.IsPathFullyQualified(read.Text(3))
            || read.Long(4) is < 0 or > 253402300799999L || read.Long(5) is < 0 or > int.MaxValue
            || !Enum.IsDefined((SavedTransferState)read.Int(5))
            || read.Long(0) is not (0 or 1) || read.Long(6) is not (0 or 1))
            throw new InvalidDataException("Incomplete transfer queue entry.");
        var policy = read.String(7) is { } json ? TransferPolicy.Parse(json) with { Inplace = false } : null;
        var job = new SavedTransfer(id, read.Int(0) != 0, read.Text(1), read.Long(2), read.Text(3),
            DateTimeOffset.FromUnixTimeMilliseconds(read.Long(4)), (SavedTransferState)read.Int(5), read.Int(6) != 0, policy);
        if ((version == 3) != (job.State == SavedTransferState.SyncReview)
            || version == 3 && (job.Move || !job.Exact || !hasChecksums || policy is not null))
            throw new InvalidDataException("Invalid Sync review record.");
        long? checksum = hasChecksums && read.Int(10) == 1 ? read.Long(9) : null;
        if (read.Read()) throw new InvalidDataException("More than one job was found in this transfer record.");
        if (version == 2)
        {
            using var folder = db.Prepare("SELECT path,resolved,identity FROM folder");
            if (!folder.Read() || folder.Text(0) != job.Destination || !Path.IsPathFullyQualified(folder.Text(1))
                || folder.String(2) is not { Length: <= 128 } identity)
                throw new InvalidDataException("The saved folder does not match this transfer.");
            var chosen = new TransferTarget(folder.Text(0), folder.Text(1), identity);
            if (folder.Read()) throw new InvalidDataException("Multiple destinations in one queue record.");
            job = job with { ChosenFolder = chosen };
        }
        if (hasChecksums)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (HeaderChecksum(hash, job) != checksum)
                throw new InvalidDataException("The saved transfer details changed. No files were changed.");
        }
        return (job, hasChecksums);
    }

    private LocalDatabase Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(_path)) throw new FileNotFoundException("The transfer was already completed or removed.");
        return new LocalDatabase(_path);
    }

    internal bool Matches(InterruptedTransferContinuation transfer)
    {
        if (!Header.Started || Header.LegacyResult || Header.Move != transfer.Move
            || Header.Destination != transfer.Destination || Header.Count != transfer.Items.Length) return false;
        using var db = Open();
        using var hash = _hasChecksums ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var query = db.Prepare(ItemsSql(_hasChecksums, "ORDER BY position"));
        for (var i = 0; i < transfer.Items.Length; i++)
        {
            var item = transfer.Items[i];
            if (!query.Read() || query.Text(0) != item.Source || query.Text(1) != item.Destination
                || query.Long(2) != i || !ChecksumMatches(query, hash, _id, i, item.Source, item.Destination)) return false;
        }
        return !query.Read();
    }

    private static string ItemsSql(bool checksums, string range) =>
        "SELECT source,target,position,typeof(source)='text' AND typeof(target)='text' AND typeof(position)='integer'"
        + (checksums ? ",checksum,typeof(checksum)='integer'" : "")
        + " FROM items " + range;

    private static bool ChecksumMatches(LocalDatabase.Statement row, IncrementalHash? hash, Guid id,
        int position, string source, string target) =>
        row.Int(3) == 1 && (hash is null || row.Int(5) == 1 && row.Long(4) == Checksum(hash, id, position, source, target));

    /// <summary>Never replay an old Replace, stream loss or in-place permission after a restart.</summary>
    public TransferItemRequest[] ReadItems(int offset = 0, int? limit = null, CancellationToken token = default)
    {
        using var db = Open();
        return ReadItems(db, offset, limit, token);
    }

    // Read only an already pinned database. This path must never create a
    // missing job, recover a journal, or relax a saved destination check.
    internal void RequireQueuedTransfer(LocalDatabase db, string source, string destination, TransferTarget folder, bool move)
    {
        ReadHeader(db);
        if (!_hasChecksums || Header is not { State: SavedTransferState.Queued, Count: 1, Policy: null } || Header.Move != move
            || Header.Destination != folder.Path || Header.FirstSource != source
            || Header.ChosenFolder is { } chosen && (chosen.Identity.Length == 0 || chosen != folder))
            throw new InvalidDataException("Expected the reviewed, never-started single-file transfer.");
        var item = ReadItems(db, 0, null, default).Single();
        if (item.Source != source || item.Destination != destination)
            throw new InvalidDataException("The queued transfer differs from the reviewed file.");
    }

    private TransferItemRequest[] ReadItems(LocalDatabase db, int offset, int? limit, CancellationToken token)
    {
        var result = new List<TransferItemRequest>();
        ReadStoredItems(db, Header, _hasChecksums, Math.Max(0, offset), limit, token, result);
        return result.ToArray();
    }

    // Setup must exercise the same reader as Resume, without a lease, a writer or a list of every path.
    internal static void VerifyStoredJob(LocalDatabase db, Guid id, CancellationToken token)
    {
        var (job, checksums) = ReadStoredHeader(db, id);
        ReadStoredItems(db, job, checksums, 0, null, token, null);
    }

    private static void ReadStoredItems(LocalDatabase db, SavedTransfer job, bool checksums, int offset,
        int? limit, CancellationToken token, List<TransferItemRequest>? result)
    {
        var remaining = Math.Max(0, job.Count - offset);
        var expected = limit.HasValue ? Math.Min(remaining, Math.Max(0, limit.Value)) : remaining;
        var prefix = DestinationPrefix(job.Destination);
        using var hash = checksums ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var read = db.Prepare(ItemsSql(checksums, result is null
            ? "ORDER BY position" : "WHERE position>=? ORDER BY position LIMIT ?"));
        if (result is not null) read.Bind(1, offset).Bind(2, limit.HasValue ? Math.Max(0, limit.Value) : -1);
        // A corrupt count must not force an allocation for billions of entries.
        result?.EnsureCapacity((int)Math.Min(expected, 100_000));
        long count = 0;
        while (read.Read())
        {
            token.ThrowIfCancellationRequested();
            var source = read.Text(0);
            var target = read.Text(1);
            var position = read.Long(2);
            if (position != offset + count || position >= job.Count
                || !ChecksumMatches(read, hash, job.Id, (int)position, source, target)
                || position == 0 && source != job.FirstSource
                || !job.Exact && target != PathRules.JoinPath(job.Destination, PathRules.Basename(source)))
                throw new InvalidDataException("The saved paths do not match the transfer. No files were changed.");
            CheckPaths(source, target, prefix);
            result?.Add(new() { Source = source, Destination = target, Action = "error" });
            count++;
        }
        if (count != expected)
            throw new InvalidDataException("The saved source list is incomplete. Review it before continuing.");
    }

    /// <summary>Bound allocations while validating or comparing a saved selection.</summary>
    internal IEnumerable<TransferItemRequest> ReviewItems(CancellationToken token)
    {
        const int batch = 256;
        for (long offset = 0; offset < Header.Count; offset += batch)
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in ReadItems((int)offset, batch, token))
            {
                token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    internal TransferItemRequest[] ReadResumeItems(InterruptedTransferContinuation? recovery = null)
    {
        if (!Header.CanResume)
            throw new IOException("Start a new comparison or move after checking both folders. This saved job cannot be replayed.");
        if (recovery is not null && !Matches(recovery))
            throw new IOException("The saved transfer changed. Review its current paths in Unfinished transfers.");
        var items = ReadItems();
        // A committed move may have removed some sources. Skip only
        // positively missing files with a corresponding destination.
        return Header.Started && Header.Move ? items.Where(item => !AlreadyMoved(item)).ToArray() : items;
    }

    private static bool AlreadyMoved(TransferItemRequest item)
    {
        try { _ = File.GetAttributes(item.Source); }
        catch (FileNotFoundException) { return Path.Exists(item.Destination) && Directory.Exists(Path.GetDirectoryName(item.Source)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    internal static TransferPolicy? SafePolicy(TransferPolicy? policy) =>
        policy is null ? null : policy.Normalize() with { Inplace = false };

    public void Mark(SavedTransferState state, TransferPolicy? policy = null)
    {
        if (state == SavedTransferState.SyncReview || !Header.CanResume)
            throw new IOException("This saved job cannot be replayed.");
        WriteState(state, policy);
    }

    private void WriteState(SavedTransferState state, TransferPolicy? policy)
    {
        using var db = Open();
        var safe = SafePolicy(policy);
        using var update = db.Prepare("UPDATE job SET state=?,policy=?");
        update.Bind(1, (int)state).Bind(2, safe is null ? null : JsonSerializer.Serialize(safe)).Run();
        Header = Header with { State = state, Policy = safe };
    }

    public void Forget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        File.Delete(_path);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lease.Dispose();
    }
}
