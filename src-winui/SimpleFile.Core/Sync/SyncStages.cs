using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

internal sealed partial class SyncVersions
{
    // When publication requires two steps, an otherwise complete temporary file
    // may outlive the process. Record the service receipt and the source's own
    // revision. A path or a recognizable temporary name alone never proves ownership.
    internal void NoteStage(string root, string relative, string stage, string? stamp, string sourceStamp)
    {
        if (string.IsNullOrEmpty(stamp) || sourceStamp.Length == 0) return;
        using var add = db.Prepare("INSERT INTO sync_stages VALUES(?,?,?,?,?)");
        add.Bind(1, stage).Bind(2, root).Bind(3, relative).Bind(4, stamp).Bind(5, sourceStamp).Run();
    }

    internal void ForgetStage(string stage)
    {
        using var clear = db.Prepare("DELETE FROM sync_stages WHERE stage=?");
        clear.Bind(1, stage).Run();
    }

    private void PruneStages(CancellationToken token)
    {
        using var pending = db.Prepare("SELECT stage,root,relative,stamp,source_stamp FROM sync_stages WHERE root IN (?,?)");
        pending.Bind(1, pair.Left).Bind(2, pair.Right);
        while (pending.Read())
        {
            token.ThrowIfCancellationRequested();
            var stage = pending.Text(0);
            var root = pending.Text(1);
            var relative = pending.Text(2);
            var other = root == pair.Left ? pair.Right : pair.Left;
            try
            {
                const string prefix = ".sumafile-sync-";
                var name = Path.GetFileNameWithoutExtension(stage);
                if (!name.StartsWith(prefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _)
                    || stage != Path.Combine(Path.GetDirectoryName(SyncPaths.Resolve(root, relative))!, name + ".tmp")
                    || !SyncPaths.CheckParents(root, stage)) continue;
                var file = SyncPaths.Current(root, stage);
                if (file.Present)
                {
                    var source = SyncPaths.Resolve(other, relative);
                    if (file.Kind != SyncEntryKind.File || SyncPaths.Current(other, source).Kind != SyncEntryKind.File) continue;
                    FileRevision.Require(source, pending.Text(4));
                    FileRevision.DeleteConfirmed(stage, pending.Text(3));
                }
                ForgetStage(stage);
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException or InvalidDataException)
                && e is not LocalDatabaseException)
            {
                // Keep it when either side changed, is unreachable or cannot be identified.
            }
        }
    }
}
