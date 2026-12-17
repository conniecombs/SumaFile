using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

public sealed record SyncProgress(long Done, long Total, string Detail, ulong Transferred = 0)
{
    public ulong CopiedBytes { get; init; }
    public ulong PlannedBytes { get; init; }
}
public sealed record SyncSummary
{
    public long LeftCount { get; init; }
    public long RightCount { get; init; }
    public long ToRight { get; init; }
    public long ToLeft { get; init; }
    public long BytesRight { get; init; }
    public long BytesLeft { get; init; }
    public long DeleteRight { get; init; }
    public long DeleteLeft { get; init; }
    public long Replacements { get; init; }
    public long SameSize { get; init; }
    public long Conflicts { get; init; }
    public long Blocked { get; init; }
    public long Skipped { get; init; }
    public long Actions { get; init; }
    public long Changes { get; init; }
    public long Unchanged { get; init; }
    public long HashedFiles { get; init; }
    public long HashedBytes { get; init; }
    public long Interrupted { get; init; }
    public bool EmptyWarning { get; init; }
    public bool DeletionWarning { get; init; }
    public long Deletes => DeleteLeft + DeleteRight;
    public bool NeedsReview => EmptyWarning || DeletionWarning || Replacements + Deletes + Blocked + Conflicts + Interrupted + SameSize > 0;
    public bool CanStartImmediately => Actions > 0 && !NeedsReview && Skipped == 0;
    public SyncGroup InitialGroup => SameSize == 0 ? SyncGroup.Changes
        : Actions + Conflicts > 0 ? SyncGroup.Proposed
        : Blocked > 0 ? SyncGroup.Protected : SyncGroup.OtherTime;
}

public enum SyncGroup { Changes, ToRight, ToLeft, DeleteRight, DeleteLeft, Conflicts, OtherTime, Protected, Skipped, Proposed }

/// <summary>
/// The two inventories, review decisions and last synchronized state live in
/// one database per pair. The lease prevents another window replacing the
/// preview while it is being reviewed or run.
/// </summary>
public sealed partial class SyncPlan : IDisposable
{
    private readonly FileStream _lease;
    private string _file;
    private string? _versionsFile;
    private string _resolvedLeft = "", _resolvedRight = "";
    private string _leftIdentity = "", _rightIdentity = "";
    private bool _empty;
    private long _leftCount, _rightCount, _unchanged, _timeDifferences, _interrupted;
    private int _running;
    private bool _disposed;
    public SyncPair Pair { get; }
    public SyncSummary Summary { get; private set; } = new();
    public bool HasHistory { get; private set; }

    // Sync can write on either side. Reserve the two reviewed trees, including
    // the resolved names captured by the preview, without doing I/O on the UI thread.
    internal TransferPathScope TransferScope() =>
        new([Pair.Left, _resolvedLeft, _resolvedRight], Pair.Right, move: true);

    private SyncPlan(SyncPair pair, string? profile, bool oneOff = false)
    {
        var normalized = pair.Normalize();
        // An unsaved edit may share its ID with a saved pair. Isolate its
        // working inventory and keep only receipts needed to restore versions.
        Pair = oneOff ? normalized with { Id = Guid.NewGuid(), LastRun = null } : normalized;
        var root = Path.Combine(profile ?? SumaFilePaths.DataDirectory, "sync", Pair.Id.ToString("N"));
        if (SyncPaths.Under(root, Pair.Left) || SyncPaths.Under(root, Pair.Right))
            throw new InvalidDataException("The sync database must be outside the folders being synced.");
        Directory.CreateDirectory(root);
        _lease = new FileStream(Path.Combine(root, "pair.lock"), oneOff ? FileMode.CreateNew : FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, oneOff ? FileOptions.DeleteOnClose : FileOptions.None);
        _file = Path.Combine(root, oneOff ? "preview.db" : "plan.db");
        _versionsFile = oneOff ? Path.Combine(root, "plan.db") : null;
    }

    public bool CanSavePair => _versionsFile is not null && Pair.Selection is null;

    /// <summary>Keep an unsaved comparison under its own fresh ID. The old pair,
    /// even if edited for this preview, keeps its settings and baseline.</summary>
    public async Task SavePairAsync(ISettingsBackend settings, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _running, 3, 0) != 0)
            throw new InvalidOperationException("Wait for the current review to finish.");
        try
        {
            if (!CanSavePair || _versionsFile is not { } destination)
                throw new InvalidOperationException("Only an unsaved whole-folder comparison can be saved as a new pair.");
            var preview = _file;
            await Task.Run(() =>
            {
                // The last connection checkpoints and closes the WAL. Never move a database
                // if some of the user's review decisions are still in a separate log.
                using (var db = new LocalDatabase(preview, token))
                    db.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
                if (new FileInfo(preview + "-wal") is { Exists: true, Length: > 0 })
                    throw new IOException("The comparison is still busy. Try saving again.");
                token.ThrowIfCancellationRequested();
                File.Move(preview, destination);
            }, token).ConfigureAwait(false);
            _file = destination;
            _versionsFile = null;
            try { await SyncPair.SaveAsync(settings, Pair, token: token).ConfigureAwait(false); }
            catch
            {
                // The directory belongs only to this preview. Restore its temporary
                // state so a failed settings write can be retried or discarded.
                File.Move(destination, preview);
                _file = preview;
                _versionsFile = destination;
                throw;
            }
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_versionsFile is not null)
            {
                // SQLite removes its own sidecars as its last connection
                // closes. Never recursively delete a profile folder.
                try { File.Delete(_file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { _lease.Dispose(); }
        if (_versionsFile is not null)
        {
            try { Directory.Delete(Path.GetDirectoryName(_file)!); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static Task<SyncPlan> PreviewAsync(SyncPair pair, IProgress<SyncProgress>? progress = null,
        CancellationToken token = default, string? profile = null, bool oneOff = false) => Task.Run(() =>
    {
        var plan = new SyncPlan(pair, profile, oneOff);
        try
        {
            plan.Scan(progress, token);
            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }, token);

    // Only a completed action records two real kinds. This marker in the
    // same row is replaced atomically by Record after a successful publish.
    private const int Replacing = -1;
    private const string Both = "lk,ls,lt,lc,lx,rk,rs,rt,rc,rx";
    private const string Current = "i.lk,i.ls,i.lt,i.lc,i.lx,i.rk,i.rs,i.rt,i.rc,i.rx";
    private const string Previous = "h.lk,h.ls,h.lt,h.lc,h.lx,h.rk,h.rs,h.rt,h.rc,h.rx";

    private void Prepare(LocalDatabase db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS identity(signature TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS history (
              k TEXT PRIMARY KEY, lk INTEGER,ls INTEGER,lt INTEGER,lc INTEGER,lx TEXT,
              rk INTEGER,rs INTEGER,rt INTEGER,rc INTEGER,rx TEXT
            ) WITHOUT ROWID;
            DROP TABLE IF EXISTS items;
            DROP TABLE IF EXISTS protections;
            DROP TABLE IF EXISTS changes;
            DROP TABLE IF EXISTS empty_folders;
            CREATE TABLE empty_folders(k TEXT NOT NULL,side INTEGER NOT NULL);
            CREATE TABLE items (
              id INTEGER PRIMARY KEY,k TEXT UNIQUE NOT NULL,path TEXT NOT NULL,depth INTEGER NOT NULL,
              lk INTEGER NOT NULL DEFAULT 0,ls INTEGER,lt INTEGER,lc INTEGER,lx TEXT,
              rk INTEGER NOT NULL DEFAULT 0,rs INTEGER,rt INTEGER,rc INTEGER,rx TEXT,
              lchange INTEGER,rchange INTEGER,protected INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE protections(k TEXT PRIMARY KEY, path TEXT NOT NULL, reason TEXT) WITHOUT ROWID;
            CREATE TABLE changes(
              id INTEGER PRIMARY KEY, original INTEGER NOT NULL, action INTEGER NOT NULL, note TEXT,
              owner INTEGER, held INTEGER NOT NULL DEFAULT 0, chosen INTEGER
            );
            """);
        using var identity = db.Prepare("SELECT 1 FROM identity WHERE signature=?");
        // Previewing another mode or a different pair of paths must not destroy
        // the last known state. Only a confirmed run can replace that state.
        HasHistory = identity.Bind(1, Pair.Signature).Read() && db.Scalar("SELECT EXISTS(SELECT 1 FROM history)") != 0;
    }

    private void StartBaseline(LocalDatabase db)
    {
        if (HasHistory) return;
        using var tx = db.Begin();
        db.Execute("DELETE FROM history; DELETE FROM identity;");
        using var save = db.Prepare("INSERT INTO identity(signature) VALUES(?)");
        save.Bind(1, Pair.Signature).Run();
        tx.Commit();
    }

    private void Scan(IProgress<SyncProgress>? progress, CancellationToken token)
    {
        _resolvedLeft = SyncPaths.VerifyRoot(Pair.Left);
        _resolvedRight = SyncPaths.VerifyRoot(Pair.Right);
        _leftIdentity = SyncPaths.RootIdentity(Pair.Left);
        _rightIdentity = SyncPaths.RootIdentity(Pair.Right);
        if (SyncPaths.Under(_resolvedLeft, _resolvedRight) || SyncPaths.Under(_resolvedRight, _resolvedLeft)
            || _leftIdentity.Length > 0 && _leftIdentity == _rightIdentity)
            throw new InvalidDataException("Both folders resolve to overlapping locations.");
        using var db = new LocalDatabase(_file, token);
        db.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        using var transaction = db.Begin();
        Prepare(db);
        var patterns = Pair.Exclude.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pattern => pattern.Replace('/', '\\')).ToArray();
        var selection = Pair.Selection?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _leftCount = Inventory(db, Pair.Left, true, patterns, selection, progress, token);
        _rightCount = Inventory(db, Pair.Right, false, patterns, selection, progress, token);
        _empty = (_leftCount == 0 || _rightCount == 0) && (_leftCount + _rightCount > 0 || HasHistory);
        Protect(db);
        if (Pair.CompareContents) ReadContents(db, progress, token);
        Classify(db, progress);
        PreserveAncestors(db);
        PrepareSubtrees(db);
        _empty |= db.Scalar($"""
            SELECT EXISTS(SELECT 1 FROM empty_folders f WHERE EXISTS (
              SELECT 1 FROM items i JOIN changes c ON c.id=i.id
              WHERE i.k>=f.k||char(92) AND i.k<f.k||']' AND
                (f.side=1 AND c.action={(int)SyncAction.DeleteRight} OR f.side=2 AND c.action={(int)SyncAction.DeleteLeft})))
            """) != 0;
        transaction.Commit();
        Summary = Summarize(db);
    }

    // lx/rx are the optional value associated with the entry kind. A link
    // stores its target, an ordinary file can store the digest of its bytes.
    private static SyncStamp ReadStamp(LocalDatabase.Statement s, int start, bool evidence = false)
    {
        var kind = (SyncEntryKind)s.Int(start);
        var value = s.String(start + 4);
        return new(kind, s.Long(start + 1), s.Long(start + 2), s.Long(start + 3),
            kind is SyncEntryKind.FileLink or SyncEntryKind.DirectoryLink ? value : null)
        { Sha256 = evidence && kind == SyncEntryKind.File ? value : null };
    }

    private static void BindStamp(LocalDatabase.Statement s, int start, SyncStamp value) =>
        s.Bind(start, (int)value.Kind).Bind(start + 1, value.Size).Bind(start + 2, value.Modified)
            .Bind(start + 3, value.Created).Bind(start + 4, value.Sha256 ?? value.Target);

    private static LocalDatabase.Statement Writer(LocalDatabase db, bool left)
    {
        var prefix = left ? "l" : "r";
        return db.Prepare($"""
            INSERT INTO items(k,path,depth,{prefix}k,{prefix}s,{prefix}t,{prefix}c,{prefix}x,{prefix}change)
            VALUES(?,?,?,?,?,?,?,?,?)
            ON CONFLICT(k) DO UPDATE SET {prefix}k=excluded.{prefix}k,{prefix}s=excluded.{prefix}s,
             {prefix}t=excluded.{prefix}t,{prefix}c=excluded.{prefix}c,{prefix}x=excluded.{prefix}x,
             {prefix}change=excluded.{prefix}change
            WHERE items.{prefix}k=0
            """);
    }

    private static void WriteItem(LocalDatabase.Statement writer, string path, int depth, SyncStamp stamp, long change)
    {
        writer.Bind(1, path.ToUpperInvariant()).Bind(2, path).Bind(3, depth);
        BindStamp(writer, 4, stamp);
        writer.Bind(9, stamp.Kind == SyncEntryKind.File ? change : 0).Run();
    }

    private long Inventory(LocalDatabase db, string root, bool left, string[] patterns,
        HashSet<string>? selection, IProgress<SyncProgress>? progress, CancellationToken token)
    {
        var side = left ? "Left" : "Right";
        using var writer = Writer(db, left);
        using var protect = db.Prepare("""
            INSERT INTO protections(k,path,reason) VALUES(?,?,?)
            ON CONFLICT(k) DO UPDATE SET reason=coalesce(excluded.reason,protections.reason)
            """);
        void Block(string relative, string? note = null) =>
            protect.Bind(1, relative.ToUpperInvariant()).Bind(2, relative).Bind(3, note).Run();

        var pending = new Stack<(string Relative, int Depth)>();
        pending.Push(("", 0));
        long count = 0;
        var local = (left ? _leftIdentity : _rightIdentity).Length > 0;
        while (pending.TryPop(out var segment))
        {
            token.ThrowIfCancellationRequested();
            var folder = segment.Relative.Length == 0 ? root : SyncPaths.Resolve(root, segment.Relative);
            try
            {
                if (segment.Depth > 0 && !SyncPaths.CheckParents(root, folder, includeHidden: Pair.IncludeHidden))
                    throw new DirectoryNotFoundException(folder);
                SyncPaths.RequireDirectory(folder, segment.Depth == 0 || Pair.IncludeHidden);
                var sawChild = false;
                foreach (var entry in SyncDirectory.Read(folder, local))
                {
                    token.ThrowIfCancellationRequested();
                    var name = entry.Name;
                    if (segment.Depth == 0 && selection is not null && !selection.Contains(name)) continue;
                    var relative = segment.Relative.Length == 0 ? name : Path.Combine(segment.Relative, name);
                    if (SyncPaths.Leftover(name))
                    {
                        if (segment.Depth != 0) Block(relative);
                        continue;
                    }
                    if (!SyncPaths.ValidPart(name))
                    {
                        Block(relative, $"{side} has a name that cannot be copied safely.");
                        continue;
                    }
                    var attributes = entry.Attributes;
                    if (attributes == (FileAttributes)(-1)) throw new IOException("An item disappeared while the folder was scanned.");
                    bool directory = attributes.HasFlag(FileAttributes.Directory);
                    bool link = attributes.HasFlag(FileAttributes.ReparsePoint);
                    if ((!Pair.IncludeHidden && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        || (!Pair.KeepLinks && link) || SyncPaths.Ignored(patterns, relative, name, directory))
                    {
                        Block(relative);
                        continue;
                    }
                    sawChild = true;
                    SyncStamp stamp;
                    try { stamp = entry.Stamp(folder); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Block(relative, $"{side} could not read this entry. {e.Message}");
                        continue;
                    }

                    WriteItem(writer, relative, segment.Depth + 1, stamp, entry.Changed);
                    if (db.Changes == 0)
                    {
                        Block(relative, $"{side} has more than one name differing only by case.");
                        continue;
                    }
                    if (stamp.Directory) pending.Push((relative, segment.Depth + 1));
                    if ((++count & 2047) == 0) progress?.Report(new(count, 0, $"Reading {side.ToLowerInvariant()} · {folder}"));
                }
                if (!sawChild && segment.Depth > 0)
                {
                    // An apparently empty subfolder that previously held files may be a partial cloud listing.
                    using var mark = db.Prepare("INSERT INTO empty_folders(k,side) VALUES(?,?)");
                    mark.Bind(1, segment.Relative.ToUpperInvariant()).Bind(2, left ? 1 : 2).Run();
                    if (!HasHistory) continue;
                    using var previous = db.Prepare("SELECT 1 FROM history WHERE k>=? AND k<? LIMIT 1");
                    var key = segment.Relative.ToUpperInvariant();
                    if (previous.Bind(1, key + "\\").Bind(2, key + "]").Read())
                        Block(segment.Relative, $"{side} returned an empty folder that previously contained items. Check its connection.");
                }
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && e is not LocalDatabaseException)
            {
                if (segment.Depth == 0) throw new IOException($"{side} folder could not be read. {e.Message}", e);
                Block(segment.Relative, $"{side} folder could not be read. {e.Message}");
            }
        }
        return count;
    }

    private void PreserveAncestors(LocalDatabase db)
    {
        if (Pair.Mode != SyncMode.TwoWay) return;
        // A file edited or added in a folder removed on the opposite side
        // survives. Put its parents back before copying the file home.
        foreach (var (delete, copy, kind) in new[]
        {
            (SyncAction.DeleteRight, SyncAction.CopyLeft, "rk"),
            (SyncAction.DeleteLeft, SyncAction.CopyRight, "lk"),
        })
        {
            db.Execute($"""
                UPDATE changes SET action={(int)copy},original={(int)copy}
                WHERE action={(int)delete} AND id IN (
                  SELECT d.id FROM items d WHERE d.{kind}=2 AND EXISTS (
                    SELECT 1 FROM items child JOIN changes c ON c.id=child.id
                    WHERE child.k>=d.k||char(92) AND child.k<d.k||']' AND c.action={(int)copy}
                  )
                );
                """);
        }
    }

    private static void Protect(LocalDatabase db)
    {
        using var protectedRows = db.Prepare("SELECT k,path,reason FROM protections");
        using var mark = db.Prepare("UPDATE items SET protected=1 WHERE k=? OR (k>=? AND k<?)");
        using var ensure = db.Prepare("INSERT OR IGNORE INTO items(k,path,depth,protected) VALUES(?,?,0,1)");
        using var explain = db.Prepare("INSERT OR REPLACE INTO changes(id,original,action,note) SELECT id,?,?,? FROM items WHERE k=?");
        while (protectedRows.Read())
        {
            var key = protectedRows.Text(0);
            mark.Bind(1, key).Bind(2, key + "\\").Bind(3, key + "]").Run();
            if (protectedRows.String(2) is not { } reason) continue;
            ensure.Bind(1, key).Bind(2, protectedRows.Text(1)).Run();
            explain.Bind(1, (int)SyncAction.Blocked).Bind(2, (int)SyncAction.Blocked).Bind(3, reason).Bind(4, key).Run();
        }
    }

    private void Classify(LocalDatabase db, IProgress<SyncProgress>? progress)
    {
        using var rows = db.Prepare(HasHistory
            ? $"SELECT i.id,{Current},{Previous} FROM items i LEFT JOIN history h ON h.k=i.k WHERE i.protected=0"
            : $"SELECT i.id,{Current} FROM items i WHERE i.protected=0");
        using var insert = db.Prepare("INSERT INTO changes(id,original,action,note) VALUES(?,?,?,?)");
        long count = 0;
        while (rows.Read())
        {
            if ((++count & 4095) == 0) progress?.Report(new(count, 0, "Comparing both inventories"));
            var left = ReadStamp(rows, 1, Pair.CompareContents);
            var right = ReadStamp(rows, 6, Pair.CompareContents);
            var interrupted = HasHistory && rows.Int(11) == Replacing;
            var action = interrupted ? SyncRules.Interrupted(Pair, left, right)
                : SyncRules.Decide(Pair, left, right,
                    HasHistory ? ReadStamp(rows, 11, Pair.CompareContents) : default,
                    HasHistory ? ReadStamp(rows, 16, Pair.CompareContents) : default);
            if (action == SyncAction.SameSize) _timeDifferences++;
            if (action == SyncAction.Matched) { _unchanged++; continue; }
            if (interrupted) _interrupted++;
            var note = interrupted ? (action == SyncAction.Blocked
                ? "Interrupted replacement. The original is missing. Check both folders and the saved versions."
                : $"Interrupted replacement · Left {left.Describe()} · Right {right.Describe()}") : null;
            insert.Bind(1, rows.Long(0)).Bind(2, (int)action).Bind(3, (int)action).Bind(4, note).Run();
        }
        db.Execute("CREATE INDEX by_action ON changes(action,id); CREATE INDEX by_original ON changes(original,id);");
        if (_timeDifferences > 0)
            db.Execute($"CREATE INDEX by_proposal ON changes(id) WHERE {ProposalFilter};");
    }
}
