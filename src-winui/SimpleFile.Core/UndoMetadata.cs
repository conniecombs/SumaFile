namespace SimpleFile.Core;

public sealed partial class UndoStack
{
    internal async Task<int> EditMetadataAsync(IEnumerable<MetadataChange> reviewed, CancellationToken token,
        IProgress<string>? progress = null)
    {
        await _replay.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var changed = reviewed.Where(item => item.Changes).ToArray();
                token.ThrowIfCancellationRequested();
                if (changed.Length == 0) return 0;
                var paths = changed.Select(item => item.Source.Path).ToArray();
                var revisions = changed.Select(item => item.Source.Revision).ToArray();
                var inverse = revisions.ToArray();
                ApplyMetadata(changed, paths, revisions, null, forward: true, token, progress);
                Push(new UndoEntry
                {
                    Description = $"Edit dates and attributes on {Items(paths.Length)}",
                    VisitRevisions = update => Visit(paths, revisions, update),
                    Undo = ct => Replay(false, ct),
                    Redo = ct => Replay(true, ct),
                });
                return changed.Length;

                Task Replay(bool forward, CancellationToken ct) => Task.Run(() =>
                {
                    var before = revisions.ToArray();
                    ApplyMetadata(changed, paths, revisions, inverse, forward, ct, null);
                    inverse = before;
                }, ct);
            }, token).ConfigureAwait(false);
        }
        finally { _replay.Release(); }
    }

    private void ApplyMetadata(MetadataChange[] changes, string[] paths, string[] revisions,
        string[]? inverse, bool forward, CancellationToken token, IProgress<string>? progress)
    {
        MetadataValues Initial(int i) => forward ? changes[i].Source.Before : changes[i].After;
        MetadataValues Target(int i) => forward ? changes[i].After : changes[i].Source.Before;

        // Reject the whole plan before writing if anything changed after review. The handle
        // check below covers changes between this preflight and an individual write.
        var parents = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(paths[i])!;
            if (parents.Add(parent)) SyncPaths.VerifyRoot(parent);
            FileRevision.Require(paths[i], revisions[i]);
            if (i % 256 == 0) progress?.Report($"Checking {i + 1:N0} of {paths.Length:N0}");
        }
        var done = 0;
        using var returned = new ReturnedItems(this);
        var results = new string[paths.Length];
        try
        {
            while (done < paths.Length)
            {
                token.ThrowIfCancellationRequested();
                results[done] = FileRevision.ChangeMetadata(paths[done], revisions[done], Initial(done), Target(done));
                done++;
                if (done == 1 || done % 64 == 0) progress?.Report($"Updated {done:N0} of {paths.Length:N0}");
            }
        }
        catch (Exception failure)
        {
            var failed = 0;
            string? first = null;
            // Cancellation must not interrupt the rollback. Never write over a further edit.
            for (var i = done - 1; i >= 0; i--)
            {
                try
                {
                    var original = FileRevision.ChangeMetadata(paths[i], results[i], Target(i), Initial(i));
                    returned.Add(paths[i], revisions[i], original);
                    revisions[i] = original;
                }
                catch (Exception error)
                {
                    failed++;
                    first ??= error.Message;
                }
            }
            if (failed > 0)
                throw new IOException($"Restoration failed for {failed:N0} items. {first} Original error was {failure.Message}", failure);
            throw;
        }
        for (var i = 0; i < paths.Length; i++)
        {
            if (inverse is not null) returned.Add(paths[i], inverse[i], results[i]);
            revisions[i] = results[i];
        }
    }
}
