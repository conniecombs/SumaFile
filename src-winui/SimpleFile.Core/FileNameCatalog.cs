using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

public sealed record IndexedLocation(string Path, long Entries, DateTimeOffset Scanned, int Inaccessible,
    bool Live = false, string Exclusions = "", long Generation = 0);
public sealed record FileNameHit(string Path, bool IsFolder, long Size, string Provider, long Modified = 0)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Icon => IsFolder ? "\uE8B7" : "\uE8A5";
    public string Details => IsFolder ? "Folder" : EntryPresentation.FormatCompactFileSize(Size);
    public string Location => System.IO.Path.GetDirectoryName(Path) ?? "";
    public override string ToString() => $"{Name}, {Details}, {Location}, {Provider}";
}
public sealed record IndexProgress(long Entries, int Skipped, string Folder)
{
    public bool Finalizing { get; init; }
}
public sealed record FileNameMatches(IReadOnlyList<FileNameHit> Items, bool Limited, bool PrefixOnly);

/// <summary>
/// A per-profile filename index for explicitly chosen roots. Readers see the last
/// committed snapshot while a scan runs. No content or link target is opened.
/// </summary>
public sealed partial class FileNameCatalog(string? databasePath = null)
{
    private readonly string _file = databasePath ?? Path.Combine(SumaFilePaths.DataDirectory, "search", "names.db");
    private const string Local = "SumaFile";
    private readonly record struct QueryKey(string Revision, string Needle, int Limit, NameSearchFilters Filters);
    private readonly BoundedLruCache<QueryKey, FileNameMatches> _queries = new(64, 8 * SessionCachePolicy.MiB);
    internal BoundedLruCacheStats CacheStats => _queries.SnapshotStats();

    internal void SetCacheLimit(long bytes, bool clear)
    {
        _queries.SetMaxBytes(bytes);
        if (clear) _queries.Clear();
    }

    // A different process can remove and re-add a root in the same second, reusing its id and
    // generation. Change this key in the very transaction that publishes the new inventory.
    private static void Stamp(LocalDatabase db) =>
        db.Execute("INSERT OR REPLACE INTO catalog_state(id,revision) VALUES(1,hex(randomblob(16)))");

    private static string Revision(LocalDatabase db)
    {
        if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='catalog_state'") == 0)
            return ""; // Older snapshots are searchable but are not cached until their next scan.
        using var statement = db.Prepare("SELECT revision FROM catalog_state WHERE id=1");
        return statement.Read() ? statement.Text(0) : "";
    }

    internal string DatabasePath => _file;
    internal string LeasePath => _file + ".watch";
    public long DiskBytes
    {
        get
        {
            long bytes = 0;
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var info = new FileInfo(_file + suffix);
                if (info.Exists) bytes += info.Length;
            }
            return bytes;
        }
    }

    private const string ByName = "CREATE INDEX IF NOT EXISTS by_name ON names(folded)";
    private const string OnNameAdded = """
        CREATE TRIGGER IF NOT EXISTS name_added AFTER INSERT ON names BEGIN
          INSERT INTO terms(rowid,folded) VALUES(new.id,new.folded);
        END;
        """;

    private LocalDatabase OpenWriter(CancellationToken token)
    {
        var db = new LocalDatabase(_file, token);
        try
        {
            db.Execute("""
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS catalog_state (id INTEGER PRIMARY KEY, revision TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS roots (
                  id INTEGER PRIMARY KEY, path TEXT NOT NULL, canonical TEXT NOT NULL UNIQUE,
                  count INTEGER NOT NULL DEFAULT 0, scanned INTEGER NOT NULL DEFAULT 0,
                  skipped INTEGER NOT NULL DEFAULT 0, generation INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS names (
                  id INTEGER PRIMARY KEY, root INTEGER NOT NULL REFERENCES roots(id) ON DELETE CASCADE,
                  path TEXT NOT NULL, folded TEXT NOT NULL, directory INTEGER NOT NULL,
                  bytes INTEGER NOT NULL, generation INTEGER NOT NULL, UNIQUE(root,path)
                );
                """);
            db.Execute(ByName);
            if (db.Scalar("PRAGMA user_version") < 3)
            {
                using var tx = db.Begin();
                // Another window may have completed this migration while we waited for the writer.
                var schema = db.Scalar("PRAGMA user_version");
                if (schema >= 3) { tx.Commit(); return db; }
                db.Execute("""
                    ALTER TABLE roots ADD COLUMN live INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE roots ADD COLUMN exclusions TEXT NOT NULL DEFAULT '';
                    ALTER TABLE names ADD COLUMN modified INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE names ADD COLUMN hidden INTEGER NOT NULL DEFAULT 0;
                    """);
                // Some older Windows releases lack the trigram tokenizer.
                try
                {
                    db.Execute("""
                        CREATE VIRTUAL TABLE IF NOT EXISTS terms USING fts5(folded, content='names', content_rowid='id', tokenize='trigram');
                        """);
                }
                catch (IOException e) when (e.Message.Contains("tokenizer", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("no such module", StringComparison.OrdinalIgnoreCase))
                {
                    db.Execute("PRAGMA user_version=3");
                    tx.Commit();
                    return db;
                }
                // External-content FTS tables do not index rows that predate
                // their creation. Version 1 stored ordinary names only.
                if (schema < 2 && db.Scalar("SELECT EXISTS(SELECT 1 FROM names)") != 0)
                    db.Execute("INSERT INTO terms(terms) VALUES('rebuild')");
                db.Execute(OnNameAdded);
                db.Execute("""
                    CREATE TRIGGER IF NOT EXISTS name_removed AFTER DELETE ON names BEGIN
                      INSERT INTO terms(terms,rowid,folded) VALUES('delete',old.id,old.folded);
                    END;
                    PRAGMA user_version=4;
                    """);
                tx.Commit();
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public IReadOnlyList<IndexedLocation> Locations()
    {
        List<IndexedLocation> locations = [];
        if (!File.Exists(_file)) return locations;
        using var db = new LocalDatabase(_file, readOnly: true);
        var version = db.Scalar("PRAGMA user_version");
        if (version == 0) return locations;
        using var rows = db.Prepare(version < 3
            ? "SELECT path,count,scanned,skipped,0,'',generation FROM roots ORDER BY canonical"
            : "SELECT path,count,scanned,skipped,live,exclusions,generation FROM roots ORDER BY canonical");
        while (rows.Read())
            locations.Add(new(rows.Text(0), rows.Long(1), DateTimeOffset.FromUnixTimeSeconds(rows.Long(2)), rows.Int(3),
                rows.Int(4) != 0, rows.Text(5), rows.Long(6)));
        return locations;
    }

    public void Remove(string root, CancellationToken token = default)
    {
        if (!File.Exists(_file)) return;
        using var db = OpenWriter(token);
        using (var tx = db.Begin())
        {
            using var remove = db.Prepare("DELETE FROM roots WHERE canonical=?");
            remove.Bind(1, Canonical(root)).Run();
            if (db.Changes == 0) return;
            Stamp(db);
            tx.Commit();
        }

        _queries.Clear();
        // The removal is committed. Return free pages to the filesystem when possible.
        // A reader in another window may still have the old snapshot open.
        try
        {
            if (db.Scalar("PRAGMA freelist_count") > 0) db.Execute("VACUUM");
            db.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        }
        catch (Exception error) when (error is LocalDatabaseException or OperationCanceledException) { }
    }

    private static string Canonical(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();

    public FileNameMatches Find(string query, int limit = 250, CancellationToken token = default,
        NameSearchFilters? filters = null)
    {
        token.ThrowIfCancellationRequested();
        var needle = query.Trim().ToUpperInvariant();
        if (needle.Length == 0 || !File.Exists(_file)) return new([], false, false);
        if (needle.Length > 1024 || needle.Contains('\0')) throw new ArgumentException("Enter a shorter filename.");
        limit = Math.Clamp(limit, 1, 50_000);
        using var db = new LocalDatabase(_file, token, readOnly: true);
        using var snapshot = db.BeginRead();
        var version = db.Scalar("PRAGMA user_version");
        if (version == 0) return new([], false, false);
        filters ??= new();
        var key = new QueryKey(Revision(db), needle, limit, filters);
        if (key.Revision.Length != 0 && _queries.TryGetValue(key, out var previous))
        {
            token.ThrowIfCancellationRequested();
            return previous;
        }
        var shortQuery = needle.EnumerateRunes().Count() < 3;
        var useTerms = !shortQuery && version is 2 or 4;
        var hasMetadata = version >= 3;
        var metadata = hasMetadata ? "n.modified" : "0";
        var sql = $"SELECT n.path,n.directory,n.bytes,{metadata} FROM ";
        var order = "";
        if (shortQuery)
        {
            sql += "names n WHERE n.folded>=? AND n.folded<?";
            order = " ORDER BY n.folded";
        }
        else if (useTerms)
            sql += "terms JOIN names n ON n.id=terms.rowid WHERE terms MATCH ? AND instr(n.folded, ?) > 0";
        else
            sql += "names n WHERE instr(n.folded, ?) > 0";
        if (hasMetadata && !filters.IncludeHidden) sql += " AND n.hidden=0";
        if (filters.Folders is not null) sql += " AND n.directory=?";
        if (filters.Minimum is not null) sql += " AND n.directory=0 AND n.bytes>=?";
        if (filters.Maximum is not null) sql += " AND n.directory=0 AND n.bytes<=?";
        if (filters.Since is not null && hasMetadata) sql += " AND n.modified>=?";
        if (filters.Before is not null && hasMetadata) sql += " AND n.modified<?";
        if (filters.Extension.Length > 0) sql += " AND n.directory=0 AND substr(n.folded,-length(?))=?";
        // De-duplicate overlapping roots while preserving case-distinct entries.
        using var statement = db.Prepare(sql + order);
        var i = 1;
        if (shortQuery) statement.Bind(i++, needle).Bind(i++, needle + char.ConvertFromUtf32(0x10ffff));
        else if (useTerms) statement.Bind(i++, "\"" + needle.Replace("\"", "\"\"") + "\"").Bind(i++, needle);
        else statement.Bind(i++, needle);
        if (filters.Folders is { } folders) statement.Bind(i++, folders ? 1 : 0);
        if (filters.Minimum is { } min) statement.Bind(i++, min);
        if (filters.Maximum is { } max) statement.Bind(i++, max);
        if (hasMetadata && filters.Since is { } from) statement.Bind(i++, from);
        if (hasMetadata && filters.Before is { } to) statement.Bind(i++, to);
        if (filters.Extension.Length > 0)
        {
            var ext = "." + filters.Extension.TrimStart('.').ToUpperInvariant();
            statement.Bind(i++, ext).Bind(i, ext);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<FileNameHit> hits = [];
        long bytes = 384 + 2L * (needle.Length + filters.Extension.Length);
        bool limited = false;
        while (statement.Read())
        {
            var path = statement.Text(0);
            if (!seen.Add(path)) continue;
            if (hits.Count == limit) { limited = true; break; }
            bytes += 112 + 2L * path.Length;
            hits.Add(new(path, statement.Int(1) != 0, statement.Long(2), Local, statement.Long(3)));
        }
        token.ThrowIfCancellationRequested();
        var result = new FileNameMatches(hits.AsReadOnly(), limited, shortQuery);
        if (key.Revision.Length != 0) _queries.Set(key, result, bytes);
        return result;
    }
}

/// <summary>Byte limits are inclusive, dates are Unix seconds with an exclusive upper bound.</summary>
public sealed record NameSearchFilters(bool? Folders = null, string Extension = "", long? Minimum = null,
    long? Maximum = null, long? Since = null, long? Before = null, bool IncludeHidden = false)
{
    public bool Accepts(FileNameHit row) =>
        (Folders is null || row.IsFolder == Folders)
        && (Minimum is null || !row.IsFolder && row.Size >= Minimum)
        && (Maximum is null || !row.IsFolder && row.Size <= Maximum)
        && (Since is null || row.Modified >= Since) && (Before is null || row.Modified < Before)
        && (Extension.Length == 0 || !row.IsFolder && row.Name.EndsWith("." + Extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase));
}
