namespace SimpleFile.Core;

public sealed partial class UndoStack
{
    // A replay updates the receipts it returned to a known path. A second replay must see
    // those updates before it checks its inputs. Recording a newly completed operation is
    // still allowed while a replay is active.
    private readonly SemaphoreSlim _replay = new(1, 1);

    public Task UndoAsync(CancellationToken cancellationToken = default) =>
        ReplayUndoAsync(null, cancellationToken);

    /// <summary>Undo only the entry the user reviewed. A newer action may have completed while waiting.</summary>
    internal Task<bool> UndoIfCurrentAsync(UndoEntry expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return ReplayUndoAsync(expected, cancellationToken);
    }

    private async Task<bool> ReplayUndoAsync(UndoEntry? expected, CancellationToken cancellationToken)
    {
        await _replay.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await UndoOneAsync(expected, cancellationToken).ConfigureAwait(false); }
        finally { _replay.Release(); }
    }

    public async Task RedoAsync(CancellationToken cancellationToken = default)
    {
        await _replay.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await RedoOneAsync(cancellationToken).ConfigureAwait(false); }
        finally { _replay.Release(); }
    }

    /// <summary>
    /// A Windows rename advances change time, even if undone. Remember an existing receipt
    /// only if the full stamp still matches immediately before the new operation. A previous
    /// edit must never be legitimized by renaming the file and undoing that rename.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> CapturePreviousAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        if (!CanUndo) return null;
        await _replay.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var requested = paths.ToHashSet(StringComparer.Ordinal);
                var captured = new Dictionary<string, string>(StringComparer.Ordinal);
                UndoEntry[] snapshot;
                lock (_gate) snapshot = _undo.ToArray();
                foreach (var entry in snapshot)
                {
                    ct.ThrowIfCancellationRequested();
                    if (requested.Count == 0) break;
                    entry.VisitRevisions?.Invoke((path, revision) =>
                    {
                        if (revision.Length != 0 && requested.Remove(path))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (FileRevision.Read(path) == revision) captured.Add(path, revision);
                        }
                        return revision;
                    });
                }
                return captured.Count == 0 ? null : captured;
            }, ct).ConfigureAwait(false);
        }
        finally { _replay.Release(); }
    }

    private static void Visit(string[] paths, string[] revisions, Func<string, string, string> change)
    {
        for (var i = 0; i < Math.Min(paths.Length, revisions.Length); i++)
            revisions[i] = change(paths[i], revisions[i]);
    }

    private sealed class ReturnedItems(UndoStack owner) : IDisposable
    {
        private readonly Dictionary<string, (string Before, string After)> _changes = new(StringComparer.Ordinal);

        public void Add(string path, string? before, string after)
        {
            if (string.IsNullOrEmpty(before) || before == after || after.Length == 0) return;
            // Allow only the change time to advance. Check volume, file id, length, birth
            // and write times. Do not transfer authority to a cross-volume copy.
            var last = before.LastIndexOf('.');
            if (last <= 0 || last != after.LastIndexOf('.') || !before.AsSpan(0, last).SequenceEqual(after.AsSpan(0, last))
                || before.Count(c => c == '.') != 5) return;
            _changes[path] = (before, after);
        }

        public void Dispose()
        {
            if (_changes.Count == 0) return;
            UndoEntry[] snapshot;
            lock (owner._gate) snapshot = [.. owner._undo, .. owner._redo];
            foreach (var entry in snapshot) entry.VisitRevisions?.Invoke(Change);
        }

        private string Change(string path, string stamp) =>
            _changes.TryGetValue(path, out var pair) && stamp == pair.Before ? pair.After : stamp;
    }
}
