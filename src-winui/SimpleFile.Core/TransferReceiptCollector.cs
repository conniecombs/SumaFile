using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Events for each pass precede its reply on the same pipe. The receive loop isolates
/// subscribers' exceptions, so remember invalid chunks and reject them at completion.
/// </summary>
internal sealed class TransferReceiptCollector(string operationId)
{
    private readonly Dictionary<(int Index, string Field), List<string>> _changes = [];
    private readonly List<TransferResult> _committed = [];
    private readonly List<TransferResult> _skipped = [];
    private readonly List<TransferFailure> _failed = [];
    private readonly List<string> _pending = [];
    private readonly List<TransferKept> _kept = [];
    private bool _invalid;
    private bool _partial;
    private bool _legacy;

    public void AddChanges(TransferChangeChunk chunk)
    {
        if (chunk.OperationId != operationId || _invalid) return;
        if (chunk.ResultIndex < 0 || chunk.Field is not ("files" or "revisions" or "created_dirs" or "directory_revisions" or "removed_source_dirs")
            || chunk.Paths is not { Length: > 0 } || Array.Exists(chunk.Paths, p => p is null))
        {
            _invalid = true;
            return;
        }
        var key = (chunk.ResultIndex, chunk.Field);
        if (!_changes.TryGetValue(key, out var paths)) _changes.Add(key, paths = []);
        if (chunk.Offset is { } offset && offset != paths.Count)
        {
            _invalid = true;
            return;
        }
        paths.AddRange(chunk.Paths);
    }

    public void AddResults(TransferResultChunk chunk)
    {
        if (chunk.OperationId != operationId || _invalid) return;
        if (chunk.Field is null && chunk.Offset is null)
        {
            // Original transfer-results events carry only committed items.
            _legacy = true;
            if (chunk.Results is null) { _invalid = true; return; }
            _committed.AddRange(chunk.Results);
            return;
        }

        _partial = true;
        switch (chunk.Field)
        {
            case "committed": Append(_committed, chunk.Results); break;
            case "skipped": Append(_skipped, chunk.Skipped); break;
            case "failed": Append(_failed, chunk.Failed); break;
            case "pending": Append(_pending, chunk.Pending); break;
            case "kept_files": Append(_kept, chunk.KeptFiles); break;
            default: _invalid = true; break;
        }

        void Append<T>(List<T> target, T[] rows)
        {
            if (chunk.Offset != target.Count || rows is not { Length: > 0 } || Array.Exists(rows, row => row is null))
                _invalid = true;
            else
                target.AddRange(rows);
        }
    }

    public void Complete(TransferBatchOutcome outcome)
    {
        if (outcome.OperationId != operationId || outcome.Status is not ("failed" or "cancelled")
            || outcome.Committed is null || outcome.Skipped is null || outcome.Failed is null
            || outcome.Pending is null || outcome.KeptFiles is null)
            throw Incomplete();

        if (outcome.StreamCounts is { } counts) CompleteStreamed(outcome, counts);
        else outcome.Committed = Complete(outcome.Committed);

        // Both wire formats feed the same path comparisons, retry prompts and evidence.
        if (Array.Exists(outcome.Skipped, row => string.IsNullOrWhiteSpace(row?.Source))
            || Array.Exists(outcome.Failed, row => row?.Error is null || row.Source is null || row.Destination is null)
            || Array.Exists(outcome.Pending, string.IsNullOrWhiteSpace)
            || Array.Exists(outcome.KeptFiles, row => string.IsNullOrWhiteSpace(row?.Source)
                || string.IsNullOrWhiteSpace(row.Destination)))
            throw Incomplete();
    }

    private void CompleteStreamed(TransferBatchOutcome outcome, Dictionary<string, int> counts)
    {
        if (_invalid || _legacy || counts.Count != 5
            || counts.GetValueOrDefault("committed", -1) != _committed.Count
            || counts.GetValueOrDefault("skipped", -1) != _skipped.Count
            || counts.GetValueOrDefault("failed", -1) != _failed.Count
            || counts.GetValueOrDefault("pending", -1) != _pending.Count
            || counts.GetValueOrDefault("kept_files", -1) != _kept.Count
            || outcome.Committed.Length != 0 || outcome.Skipped.Length != 0
            || outcome.Failed.Length != 0 || outcome.Pending.Length != 0 || outcome.KeptFiles.Length != 0)
            throw Incomplete();

        outcome.Committed = MergeChanges([.. _committed]);
        outcome.Skipped = [.. _skipped];
        outcome.Failed = [.. _failed];
        outcome.Pending = [.. _pending];
        outcome.KeptFiles = [.. _kept];
        outcome.StreamCounts = null;
    }

    public TransferResult[] Complete(TransferResult[] replied)
    {
        if (_invalid || _partial || replied is null) throw Incomplete();
        return MergeChanges(_committed.Count == 0 ? replied : [.. _committed, .. replied]);
    }

    private TransferResult[] MergeChanges(TransferResult[] results)
    {
        // An orphaned change chunk must never turn into a legacy whole-item Undo.
        foreach (var key in _changes.Keys)
            if (key.Index >= results.Length || results[key.Index]?.Changes is not { StreamedPaths: > 0 })
                throw Incomplete();

        for (var i = 0; i < results.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(results[i]?.Source) || string.IsNullOrWhiteSpace(results[i].Destination))
                throw Incomplete();
            if (results[i].Changes is not { } changes) continue;
            if (changes.StreamedPaths == 0)
            {
                ValidateVersions(changes);
                continue;
            }
            // The service clears each inline list after sending its chunks.
            if (changes.Files is not { Length: 0 } || changes.Revisions is not { Length: 0 }
                || changes.CreatedDirectories is not { Length: 0 } || changes.DirectoryRevisions is not { Length: 0 }
                || changes.RemovedSourceDirectories is not { Length: 0 })
                throw Incomplete();
            changes.Revisions = _changes.GetValueOrDefault((i, "revisions"))?.ToArray() ?? [];
            changes.Files = _changes.GetValueOrDefault((i, "files"))?.ToArray() ?? [];
            changes.DirectoryRevisions = _changes.GetValueOrDefault((i, "directory_revisions"))?.ToArray() ?? [];
            changes.CreatedDirectories = _changes.GetValueOrDefault((i, "created_dirs"))?.ToArray() ?? [];
            changes.RemovedSourceDirectories = _changes.GetValueOrDefault((i, "removed_source_dirs"))?.ToArray() ?? [];
            ValidateVersions(changes);
            if (changes.StreamedPaths != changes.Files.Length + changes.Revisions.Length + changes.CreatedDirectories.Length
                + changes.DirectoryRevisions.Length + changes.RemovedSourceDirectories.Length)
                throw Incomplete();
        }
        return results;
    }

    private static void ValidateVersions(TransferChanges changes)
    {
        static bool CompleteSet(string[] paths, string[] stamps) =>
            paths is not null && stamps is not null && !Array.Exists(paths, p => p is null) &&
            (stamps.Length == 0 || stamps.Length == paths.Length && !Array.Exists(stamps, r => r is null));
        if (!CompleteSet(changes.Files, changes.Revisions) ||
            !CompleteSet(changes.CreatedDirectories, changes.DirectoryRevisions) ||
            changes.RemovedSourceDirectories is null || Array.Exists(changes.RemovedSourceDirectories, d => d is null))
            throw Incomplete();
    }

    private static IOException Incomplete() =>
        new("The transfer receipt was incomplete or out of order. Check the destination before retrying.");
}
