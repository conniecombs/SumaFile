using SimpleFile.Core.Storage;
using DriveInfo = System.IO.DriveInfo;

namespace SimpleFile.Core;

public sealed partial class FileNameCatalog
{
    public IndexedLocation Refresh(string root, IProgress<IndexProgress>? progress = null,
        CancellationToken token = default, bool? live = null, string? exclusions = null) =>
        Scan(root, token, progress, live, exclusions, automatic: false, null, null)!;

    // Automatic updates can only update an existing, opted-in root. In particular,
    // queued filesystem notifications cannot recreate a removed location.
    internal IndexedLocation? UpdateLive(string path, IReadOnlyDictionary<string, bool>? changes,
        Action<CancellationToken>? wait, CancellationToken token) =>
        Scan(path, token, null, null, null, automatic: true, changes, wait);

    internal static string CheckRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Choose an absolute folder path.");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var drive = Path.GetPathRoot(folder)!;
        if (drive.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Ram))
            throw new IOException("Choose a local fixed drive or a folder on one. Network and removable drives are skipped.");
        if (SyncPaths.Under(folder, SumaFilePaths.IndexExclusion))
            throw new IOException("Choose a folder outside SumaFile’s private data.");
        var current = drive;
        SyncPaths.RequireDirectory(current);
        foreach (var segment in folder[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!SyncPaths.ValidPart(segment) || SyncPaths.Leftover(segment))
                throw new IOException("Choose an ordinary folder outside sync versions and temporary files.");
            current = Path.Combine(current, segment);
            SyncPaths.RequireDirectory(current);
        }
        return folder;
    }

    internal static bool IsDatabaseFile(string database, string path)
    {
        if (!path.StartsWith(database, StringComparison.OrdinalIgnoreCase)) return false;
        return path[database.Length..].ToUpperInvariant() is "" or "-WAL" or "-SHM" or "-JOURNAL" or ".WATCH";
    }

    public void SetLive(string path, bool active, CancellationToken token = default)
    {
        if (active) CheckRoot(path);
        using var db = OpenWriter(token);
        using var statement = db.Prepare("UPDATE roots SET live=? WHERE canonical=?");
        statement.Bind(1, active ? 1 : 0).Bind(2, Canonical(path)).Run();
    }

    private IndexedLocation? Scan(string path, CancellationToken token, IProgress<IndexProgress>? progress,
        bool? live, string? exclusions, bool automatic, IReadOnlyDictionary<string, bool>? changes, Action<CancellationToken>? wait)
    {
        token.ThrowIfCancellationRequested();
        var folder = CheckRoot(path);
        var identity = SyncPaths.RootIdentity(folder);
        var canonical = Canonical(folder);
        using var db = OpenWriter(token);
        using var scan = db.Begin();
        var newRoot = false;
        if (!automatic)
        {
            using var add = db.Prepare("INSERT OR IGNORE INTO roots(path,canonical) VALUES(?,?)");
            add.Bind(1, folder).Bind(2, canonical).Run();
            newRoot = db.Changes == 1;
        }
        long rootId, generation, count;
        int inaccessible;
        using (var select = db.Prepare("SELECT id,generation+1,live,exclusions,count,skipped FROM roots WHERE canonical=?"))
        {
            if (!select.Bind(1, canonical).Read() || automatic && select.Int(2) == 0) return null;
            rootId = select.Long(0);
            generation = select.Long(1);
            live ??= select.Int(2) != 0;
            exclusions ??= select.Text(3);
            count = changes is null ? 0 : select.Long(4);
            inaccessible = changes is null ? 0 : select.Int(5);
        }
        var patterns = exclusions.Replace('/', '\\').Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (patterns.Length > 100 || exclusions.Length > 4096)
            throw new ArgumentException("Use at most 100 exclusions and 4,096 characters.");
        // SQLite holds the writer lock through commit. On a new root, build the
        // search data in bulk inside that transaction. Readers keep the old
        // schema and snapshot, including if the build is cancelled. Existing
        // roots and watcher updates retain their normal per-row triggers.
        var first = newRoot && db.Scalar("SELECT EXISTS(SELECT 1 FROM names)") == 0;
        var bulkTerms = newRoot && db.Scalar("PRAGMA user_version") == 4;
        if (first) db.Execute("DROP INDEX by_name");
        if (bulkTerms) db.Execute("DROP TRIGGER IF EXISTS name_added");
        using var insert = db.Prepare("""
            INSERT INTO names(root,path,folded,directory,bytes,generation,modified,hidden) VALUES(?,?,?,?,?,?,?,?)
            ON CONFLICT(root,path) DO UPDATE SET directory=excluded.directory,bytes=excluded.bytes,
                generation=excluded.generation,modified=excluded.modified,hidden=excluded.hidden
            """);
        var entries = new ScanEntries(folder, _file, patterns, token, progress, wait)
        {
            Count = count,
            Inaccessible = inaccessible,
        };
        entries.Write(db, insert, rootId, generation, changes);
        count = entries.Count;
        inaccessible = entries.Inaccessible;
        if (first || bulkTerms)
        {
            progress?.Report(new(count, inaccessible, folder) { Finalizing = true });
            token.ThrowIfCancellationRequested();
            if (bulkTerms)
            {
                // On an empty catalog the row IDs are already in insertion
                // order. On a second root scope the read to its unique index.
                using var terms = db.Prepare(first
                    ? "INSERT INTO terms(rowid,folded) SELECT id,folded FROM names NOT INDEXED WHERE root=?"
                    : "INSERT INTO terms(rowid,folded) SELECT id,folded FROM names WHERE root=?");
                terms.Bind(1, rootId).Run();
                db.Execute(OnNameAdded);
            }
            if (first) db.Execute(ByName);
        }
        // A rename and rapid replacement can leave the same path naming
        // two different folders during one pass. Never publish a mixed tree.
        CheckRoot(folder);
        if (identity.Length != 0 && identity != SyncPaths.RootIdentity(folder))
            throw new IOException("The indexed folder was replaced during the scan. Kept the previous index.");
        if (changes is null)
        {
            using var clear = db.Prepare("DELETE FROM names WHERE root=? AND generation<>?");
            clear.Bind(1, rootId).Bind(2, generation).Run();
        }
        var now = DateTimeOffset.UtcNow;
        using (var finish = db.Prepare("UPDATE roots SET count=?,scanned=?,skipped=?,generation=?,live=?,exclusions=? WHERE id=?"))
            finish.Bind(1, count).Bind(2, now.ToUnixTimeSeconds()).Bind(3, inaccessible).Bind(4, generation)
                .Bind(5, live.Value ? 1 : 0).Bind(6, exclusions).Bind(7, rootId).Run();
        Stamp(db);
        scan.Commit();
        _queries.Clear();
        return new(folder, count, now, inaccessible, live.Value, exclusions, generation);
    }

    // The caller owns the transaction. Full scans and watcher updates use the
    // same exclusion checks, hidden ancestry and insertion progress.
    private sealed class ScanEntries(string folder, string database, string[] patterns, CancellationToken token,
        IProgress<IndexProgress>? progress, Action<CancellationToken>? wait)
    {
        private readonly string _profile = SumaFilePaths.IndexExclusion;
        private readonly bool _databaseInTree = SyncPaths.Under(database, folder);
        private readonly Stack<(DirectoryInfo Directory, bool Hidden)> _pending = new();
        private readonly EnumerationOptions _options = new() { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 64 * 1024 };

        public long Count { get; set; }
        public int Inaccessible { get; set; }

        public void Write(LocalDatabase db, LocalDatabase.Statement insert, long rootId, long generation,
            IReadOnlyDictionary<string, bool>? changes)
        {
            if (changes is null) _pending.Push((new(folder), false));
            else ApplyChanges(db, rootId, changes, Add);

            while (_pending.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                var directory = next.Directory;
                try
                {
                    SyncPaths.RequireDirectory(directory.FullName);
                    foreach (var item in directory.EnumerateFileSystemInfos("*", _options))
                    {
                        token.ThrowIfCancellationRequested();
                        if (Skip(item)) continue;
                        Add(item, next.Hidden || IsHidden(item), true);
                    }
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException)
                    && e is not LocalDatabaseException && !directory.FullName.Equals(folder, StringComparison.OrdinalIgnoreCase))
                {
                    Inaccessible++;
                }
            }

            void Add(FileSystemInfo item, bool hidden, bool descend)
            {
                long length = 0;
                if (item is DirectoryInfo sub && descend) _pending.Push((sub, hidden));
                else if (item is FileInfo file) length = file.Length;
                insert.Bind(1, rootId).Bind(2, item.FullName).Bind(3, item.Name.ToUpperInvariant())
                    .Bind(4, item is DirectoryInfo ? 1 : 0).Bind(5, length).Bind(6, generation)
                    .Bind(7, new DateTimeOffset(item.LastWriteTimeUtc).ToUnixTimeSeconds()).Bind(8, hidden ? 1 : 0).Run();
                Count++;
                if ((Count & 2047) == 0)
                {
                    progress?.Report(new(Count, Inaccessible, Path.GetDirectoryName(item.FullName) ?? folder));
                    wait?.Invoke(token);
                }
            }
        }

        private void ApplyChanges(LocalDatabase db, long rootId, IReadOnlyDictionary<string, bool> changes,
            Action<FileSystemInfo, bool, bool> add)
        {
            using var remove = db.Prepare("DELETE FROM names WHERE root=? AND path=?");
            using var children = db.Prepare("DELETE FROM names WHERE root=? AND path>=? AND path<?");
            using var known = db.Prepare("SELECT directory,hidden FROM names WHERE root=? AND path=?");
            var refreshedTrees = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (change, structural) in changes.OrderBy(pair => pair.Key.Length))
            {
                token.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(change);
                if (WillBeEnumerated(full)) continue;
                if (!SyncPaths.Under(full, folder) || full.Equals(folder, StringComparison.OrdinalIgnoreCase)) continue;
                // Re-read the current state. A create and delete may both have been queued.
                var current = Inspect(full);
                bool sameTree = false;
                if (!structural && current?.Item is DirectoryInfo)
                {
                    sameTree = known.Bind(1, rootId).Bind(2, full).Read() && known.Int(0) != 0
                        && (known.Int(1) != 0) == current.Value.Hidden;
                    known.Reset();
                }
                remove.Bind(1, rootId).Bind(2, full).Run();
                Count -= db.Changes;
                if (!sameTree)
                {
                    // Backslash and the next ASCII character bound a component, not a similarly named sibling.
                    children.Bind(1, rootId).Bind(2, full + "\\").Bind(3, full + "]").Run();
                    Count -= db.Changes;
                    if (current?.Item is DirectoryInfo) refreshedTrees.Add(full);
                }
                if (current is { } entry) add(entry.Item, entry.Hidden, !sameTree);
            }

            bool WillBeEnumerated(string full)
            {
                if (refreshedTrees.Count == 0) return false;
                for (var parent = Path.GetDirectoryName(full); parent is not null && parent.Length > folder.Length;
                     parent = Path.GetDirectoryName(parent))
                    if (refreshedTrees.Contains(parent)) return true;
                return false;
            }
        }

        private bool Skip(FileSystemInfo item)
        {
            if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) return true;
            var name = item.Name;
            return SyncPaths.Leftover(name) || string.Equals(item.FullName, _profile, StringComparison.OrdinalIgnoreCase)
                || _databaseInTree && IsDatabaseFile(database, item.FullName)
                || patterns.Length != 0 && SyncPaths.Ignored(patterns, Path.GetRelativePath(folder, item.FullName), name, item is DirectoryInfo);
        }

        private static bool IsHidden(FileSystemInfo item) => item.Name.StartsWith('.') || item.Attributes.HasFlag(FileAttributes.Hidden);

        private (FileSystemInfo Item, bool Hidden)? Inspect(string full)
        {
            var current = folder;
            var hidden = false;
            FileSystemInfo? item = null;
            foreach (var part in full[folder.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!SyncPaths.ValidPart(part)) return null;
                // An old spelling can still open after a case-only rename on NTFS.
                // Read the actual component name, avoiding phantom duplicate rows.
                try
                {
                    item = new DirectoryInfo(current).EnumerateFileSystemInfos(part, _options)
                        .FirstOrDefault(candidate => candidate.Name == part);
                }
                catch (IOException e) when (SyncPaths.Missing(e)) { return null; }
                if (item is null) return null;
                current = item.FullName;
                if (Skip(item)) return null;
                hidden |= IsHidden(item);
            }
            return item is null ? null : (item, hidden);
        }
    }
}
