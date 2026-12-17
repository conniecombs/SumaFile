using System.Diagnostics;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private long _hashedFiles, _hashedBytes;

    private sealed record HashItem(long Id, string Path, SyncStamp Left, SyncStamp Right, long LeftChange, long RightChange);

    // Hash after applying exclusions from BOTH sides. A blocked path on either
    // side must prevent reading the other side as well as copying or deleting it.
    private void ReadContents(LocalDatabase db, IProgress<SyncProgress>? progress, CancellationToken token)
    {
        using var page = db.Prepare($"""
            SELECT i.id,i.path,{Current},i.lchange,i.rchange FROM items i
            WHERE i.id>? AND i.protected=0 AND (i.lk=1 OR i.rk=1) ORDER BY i.id LIMIT 128
            """);
        using var write = db.Prepare("UPDATE items SET lx=CASE WHEN lk=1 THEN ? ELSE lx END, rx=CASE WHEN rk=1 THEN ? ELSE rx END WHERE id=?");
        using var block = db.Prepare("INSERT OR REPLACE INTO protections(k,path,reason) VALUES(?,?,?)");
        var timer = Stopwatch.StartNew();
        var batch = new List<HashItem>(128);
        var blocked = false;
        long after = 0;
        do
        {
            batch.Clear();
            page.Bind(1, after);
            while (page.Read())
                batch.Add(new(page.Long(0), page.Text(1), ReadStamp(page, 2), ReadStamp(page, 7), page.Long(12), page.Long(13)));
            page.Reset();
            foreach (var item in batch)
            {
                token.ThrowIfCancellationRequested();
                after = item.Id;
                string? Read(string root, SyncStamp stamp, long changed, string side)
                {
                    if (stamp.Kind != SyncEntryKind.File) return null;
                    var file = SyncPaths.Resolve(root, item.Path);
                    var hash = ReadDigest(root, file, stamp, changed, token, count =>
                    {
                        if (timer.ElapsedMilliseconds < 100 || progress is null) return;
                        timer.Restart();
                        var amount = EntryPresentation.FormatFileSize((ulong)(_hashedBytes + count));
                        progress.Report(new(_hashedFiles, 0, $"SHA-256 · {amount} · {side} · {item.Path}"));
                    });
                    _hashedFiles++;
                    _hashedBytes += stamp.Size;
                    return hash;
                }

                try
                {
                    var left = Read(Pair.Left, item.Left, item.LeftChange, "Left");
                    var right = Read(Pair.Right, item.Right, item.RightChange, "Right");
                    write.Bind(1, left).Bind(2, right).Bind(3, item.Id).Run();
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && e is not LocalDatabaseException)
                {
                    blocked = true;
                    block.Bind(1, item.Path.ToUpperInvariant()).Bind(2, item.Path)
                        .Bind(3, $"Could not verify contents. Both sides are protected. {e.Message}").Run();
                }
            }
        } while (batch.Count != 0);
        if (blocked) Protect(db);
        progress?.Report(new(_hashedFiles, _hashedFiles, "Compared file contents with SHA-256"));
    }

    private string ReadDigest(string root, string path, SyncStamp stamp, long change, CancellationToken token,
        Action<long>? progress = null, bool allowRename = false)
    {
        token.ThrowIfCancellationRequested();
        void RequireSnapshot()
        {
            if (stamp.Kind != SyncEntryKind.File || SyncPaths.Current(root, path, Pair.IncludeHidden) != stamp
                || change != 0 && FileRevision.ChangeTime(path) != change)
                throw new IOException($"File changed during verification. Compare again. {path}");
        }
        RequireSnapshot();
        using var input = FileRevision.OpenOrdinaryFile(path, allowRename);
        var hash = FileDigest.Read(input, token, progress);
        RequireSnapshot();
        return hash;
    }

    private sealed partial class Execution
    {
        private void RequireDigest(string root, string path, SyncStamp stamp, long change, string? expected, bool stage = false)
        {
            if (!Pair.CompareContents || stamp.Kind != SyncEntryKind.File) return;
            if (expected is null || plan.ReadDigest(root, path, stamp, change, token, allowRename: stage) != expected)
                throw new IOException($"File contents differ from the preview. Compare again. {path}");
        }

        private void VerifyReviewedFiles(SyncRow row)
        {
            if (!Pair.CompareContents) return;
            RequireDigest(Pair.Left, SyncPaths.Resolve(Pair.Left, row.Path), row.Left, row.LeftChange, row.LeftHash);
            RequireDigest(Pair.Right, SyncPaths.Resolve(Pair.Right, row.Path), row.Right, row.RightChange, row.RightHash);
        }
    }
}
