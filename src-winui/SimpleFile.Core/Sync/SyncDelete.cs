namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private sealed partial class Execution
    {
        // Absence of a file is meaningful only inside a folder we can still
        // identify and read. A cloud mount can leave the drive and even the
        // root visible while one album has gone away.
        private sealed record DeletionSource(string Requested, string Folder, long Created, string? Child)
        {
            public long NextListing { get; set; }
        }

        private DeletionSource? _leftSource, _rightSource;
        private long _deletions, _nextRootCheck;

        private void CheckDeletionSource(SyncRow row)
        {
            var now = Environment.TickCount64;
            if (_deletions % BatchSize == 0 || now >= _nextRootCheck)
            {
                CheckRoots();
                _nextRootCheck = now + 2000;
                if (_deletions == 0)
                {
                    // Copies may have taken hours since the initial checks.
                    SyncPaths.CheckListing(Pair.Left, plan._leftCount);
                    SyncPaths.CheckListing(Pair.Right, plan._rightCount);
                }
            }
            _deletions++;
            // When replacing a folder by a file or link, Validate checks the
            // blocking entry instead. Never descend through it.
            if (row.ParentDecision != 0) return;

            var left = row.Action == SyncAction.DeleteRight;
            var root = left ? Pair.Left : Pair.Right;
            var requested = Path.GetDirectoryName(row.Path) ?? "";
            ref var source = ref (left ? ref _leftSource : ref _rightSource);
            if (source is null || !source.Requested.Equals(requested, StringComparison.OrdinalIgnoreCase))
                source = FindDeletionSource(left, requested, source);

            var folder = root;
            if (source.Folder.Length > 0)
            {
                folder = SyncPaths.Resolve(root, source.Folder);
                var stamp = SyncPaths.Current(root, folder, Pair.IncludeHidden);
                if (!stamp.Directory || stamp.Created != source.Created)
                    throw new IOException($"The source folder changed or disappeared. Check its connection and preview again. {folder}");
            }
            if (now >= source.NextListing)
            {
                SyncPaths.CheckListing(folder, source.Child is null ? 0 : 1);
                source.NextListing = now + 2000;
            }
            // Check a surviving sibling on *each* deletion, including within
            // a single batch. A placeholder can still report Directory here.
            if (source.Child is not null)
            {
                try { _ = File.GetAttributes(Path.Combine(folder, source.Child)); }
                catch (IOException e) when (SyncPaths.Missing(e))
                {
                    throw new IOException($"The listing changed after review. Check its connection and preview again. {folder}", e);
                }
            }
        }

        private DeletionSource FindDeletionSource(bool left, string requested, DeletionSource? previous)
        {
            // A whole subtree can be absent by design. Walk back to the nearest
            // folder that *did* exist on this side when the plan was reviewed.
            var folder = requested;
            var side = left ? "l" : "r";
            var created = 0L;
            if (folder.Length > 0)
            {
                using var lookup = _db.Prepare($"SELECT {side}k,{side}c FROM items WHERE k=?");
                while (folder.Length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (!lookup.Bind(1, folder.ToUpperInvariant()).Read())
                        throw new IOException($"Missing parent in the sync preview. {folder}");
                    var kind = (SyncEntryKind)lookup.Int(0);
                    if (kind == SyncEntryKind.Directory)
                    {
                        created = lookup.Long(1);
                        break;
                    }
                    if (kind != SyncEntryKind.Missing) throw new IOException($"Expected an ordinary source folder. {folder}");
                    lookup.Reset();
                    folder = Path.GetDirectoryName(folder) ?? "";
                }
            }
            if (previous is not null && previous.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))
                return previous with { Requested = requested };

            // Use the inventory index once per group. A two-way run can
            // legitimately delete the last child on this side as well.
            var deleting = left ? SyncAction.DeleteLeft : SyncAction.DeleteRight;
            var range = folder.Length == 0 ? "" : "i.k>=? AND i.k<? AND ";
            using var child = _db.Prepare($"""
                SELECT i.path FROM items i WHERE {range}i.depth=? AND i.{side}k<>0
                  AND NOT EXISTS(SELECT 1 FROM changes c WHERE c.id=i.id AND c.action={(int)deleting})
                LIMIT 1
                """);
            if (folder.Length > 0)
            {
                var key = folder.ToUpperInvariant();
                child.Bind(1, key + "\\").Bind(2, key + "]").Bind(3, 2 + folder.Count(ch => ch == '\\'));
            }
            else child.Bind(1, 1);
            return new(requested, folder, created, child.Read() ? Path.GetFileName(child.Text(0)) : null);
        }
    }
}
