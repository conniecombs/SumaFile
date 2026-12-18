using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Collect all passes into one user operation. The report includes unsuccessful passes, while Undo
/// covers only additions the service has confirmed. Both survive cancellation during a later prompt.
/// </summary>
internal sealed class TransferRunReceipt(
    ExplorerWorkspace workspace, TransferOperationViewModel operation, ITransferPresentation presentation)
{
    private readonly TransferEvidence _evidence = new();
    private readonly List<TransferResult> _undoable = [];
    private bool _hasCommits;
    private readonly PathSet _skippedSelections = new();
    private readonly PathSet _skippedChildren = new();
    private PathSet? _selection;
    private IReadOnlyDictionary<string, string>? _previousRevisions;
    private bool _canRegisterUndo = true;
    private bool _replacedOnRetry;
    private bool _undoSettled;
    private bool _undoRegistered;
    private bool Current => presentation.IsCurrent(workspace);
    internal TransferMetadataDecisions Metadata { get; } = new(operation.Move);

    internal async Task BeginAsync(string action, CancellationToken token)
    {
        RecordPolicy(action);
        if (operation.Move)
            _previousRevisions = await workspace.Undo.CapturePreviousAsync(operation.Sources, token);
    }

    // A replacement policy for the whole pass makes that operation ineligible for Undo. A targeted
    // retry reports its own additions separately, so the other items can still be undone.
    internal void RecordPolicy(string action) => _canRegisterUndo &= !TransferConflictActions.MayReplace(action);

    internal void RecordRetry(TransferItemRequest[] chosen, TransferItemRequest[] next)
    {
        Metadata.Apply(chosen, next);
        _replacedOnRetry |= next.Any(item => TransferConflictActions.MayReplace(item.Action));
    }

    internal void RecordSkipped(IEnumerable<TransferFailure> failures)
    {
        foreach (var failure in failures) RecordSkipped(failure.Source);
    }

    private void RecordSkipped(string source)
    {
        _selection ??= new PathSet(operation.Sources);
        if (_selection.Contains(source)) _skippedSelections.Add(source);
        else _skippedChildren.Add(source);
    }

    internal Task SuccessAsync(string passId, string[] sources, TransferResult[] results, bool inferSkipped)
    {
        List<TransferResult>? skipped = null;
        if (inferSkipped)
        {
            // The plain "skip" path returns just the items that arrived.
            var arrived = new PathSet(results.Select(item => item.Source));
            foreach (var source in sources)
                if (!arrived.Contains(source))
                    (skipped ??= []).Add(new TransferResult
                    {
                        Source = source,
                        Destination = PathRules.JoinPath(operation.Destination, PathRules.Basename(source)),
                    });
        }

        return CaptureAsync(new TransferBatchOutcome
        {
            Status = "completed", OperationId = passId, Committed = results, Skipped = skipped?.ToArray() ?? [],
        });
    }

    internal async Task CaptureAsync(TransferBatchOutcome outcome)
    {
        // Reconciled copies belong in the report but confer no ownership, even in a mixed batch.
        _hasCommits |= outcome.Committed.Length > 0;
        foreach (var item in outcome.Committed)
            if (item.CanUndo) _undoable.Add(item);
        Metadata.Record(outcome.Committed);
        foreach (var item in outcome.Skipped) RecordSkipped(item.Source);
        await _evidence.CaptureAsync(outcome);
    }

    private void PushUndoIfAny()
    {
        if (_undoSettled || !_hasCommits || !Current) return;
        _undoSettled = true;
        if (!_canRegisterUndo || _undoable.Count == 0)
        {
            if (!_canRegisterUndo || _replacedOnRetry) presentation.UndoChanged(operation, null);
            return;
        }

        var undo = workspace.Undo;
        var service = workspace.RequireFileOps();
        if (operation.Move) undo.PushMove(_undoable, service, _previousRevisions);
        else undo.PushCopy(_undoable, service);
        _undoRegistered = true;
        presentation.UndoChanged(operation, undo);
    }

    internal void Complete()
    {
        if (!Current) return;
        PushUndoIfAny();
        presentation.CompleteTransferProgress(operation.Move, operation.Sources.Length - _skippedSelections.Count,
            operation.Destination, _skippedSelections.Count, _undoRegistered, _skippedChildren.Count);
    }

    internal void Finish()
    {
        if (_evidence.PassCount > 0) operation.SetReport(_evidence);
        try
        {
            PushUndoIfAny();
        }
        finally
        {
            if (Metadata.Warning is { } warning)
            {
                operation.StreamWarning = warning;
                if (Current)
                    presentation.ShowWarning("Windows metadata omitted",
                        Metadata.Summary + " See Details in Transfers for the paths.");
            }
        }
    }
}
