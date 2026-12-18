using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum TransferFailureAction
{
    Propagate,
    Unconfirmed,
    Cancel,
    Report,
    ResolveItems,
    ResolveConflict,
}

/// <summary>Choose the response to a failed copy or move pass before prompting or updating the row.</summary>
internal readonly record struct TransferPassDecision(TransferFailureAction Action, TransferBatchOutcome? Outcome = null)
{
    internal static TransferPassDecision Classify(Exception error, bool dispatched, bool cancellationRequested,
        IEnumerable<string> requestedSources, string destination)
    {
        var outcome = error switch
        {
            TransferOperationException failed => failed.Outcome,
            TransferCanceledException cancelled => cancelled.Outcome,
            _ => null,
        };

        // A late cancellation cannot tell us whether the last write reached the destination.
        if (TransferHoldReview.Required(error.Message, outcome)
            || (dispatched && TransferHoldReview.LostReply(error)))
            return new(TransferFailureAction.Unconfirmed, outcome);

        if (outcome is null)
        {
            if (dispatched && error is IpcException && FileOperationService.IsConflict(error))
                return new(cancellationRequested ? TransferFailureAction.Cancel : TransferFailureAction.ResolveConflict);
            return new(TransferFailureAction.Propagate);
        }

        if (error is TransferCanceledException)
            return new(TransferFailureAction.Cancel, outcome);

        // A structured failure without a failed path cannot authorize a whole-selection retry.
        // Older services can still identify a top-level conflict by its message.
        if (outcome.Failed.Length == 0 && !FileOperationService.IsConflict(error))
        {
            // Admission and planning failures return the entire request as pending, in order.
            if (outcome.Committed.Length == 0 && outcome.Skipped.Length == 0 && outcome.KeptFiles.Length == 0
                && outcome.Pending.Length > 0 && outcome.Pending.SequenceEqual(requestedSources))
                return new(cancellationRequested ? TransferFailureAction.Cancel : TransferFailureAction.Report, outcome);
            return new(TransferFailureAction.Unconfirmed, outcome);
        }
        if (cancellationRequested)
            return new(TransferFailureAction.Cancel, outcome);
        // A prompt can authorize the next IPC request. Only offer one for exact paths.
        if (outcome.Failed.Any(f => (!f.IsConflict && f.Kind != "streams_unsupported")
            || !TransferRetryPlan.HasExactPaths(f.Source, f.Destination, destination)))
            return new(TransferFailureAction.Report, outcome);
        return new(TransferFailureAction.ResolveItems, outcome);
    }
}
