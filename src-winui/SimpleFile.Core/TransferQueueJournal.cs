using System.ComponentModel;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Preserve the order of queue transitions, including a pause made before the
/// source list finishes saving. The runner awaits its start record before I/O.
/// </summary>
internal sealed class TransferQueueJournal(Task<TransferTicket?> opening, bool started,
    Func<Task, Task> keepWrite, Action<string> report, TransferQueueStore store)
{
    private async Task MarkSavedAsync(TransferTicket ticket, SavedTransferState state, TransferPolicy? policy)
    {
        try { await Task.Run(() => ticket.Mark(state, policy)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            report($"Could not update the saved transfer. {e.Message}");
        }
    }

    private Task _pending = Task.CompletedTask;
    private TransferTicket? _opened;

    private Task SaveAsync(SavedTransferState state, TransferPolicy? policy)
    {
        async Task WriteAsync(Task prior)
        {
            await prior;
            if (await opening is { } ticket) await MarkSavedAsync(ticket, state, policy);
        }
        _pending = keepWrite(WriteAsync(_pending));
        return _pending;
    }

    public async Task StartingAsync(TransferOperationViewModel operation)
    {
        var ticket = _opened = await opening;
        if (await Task.Run(() => store.HasPendingReview(operation.Destination, ticket?.Header.Id)))
        {
            operation.InterruptedBeforeStart = true;
            throw new IOException("A previous transfer needs review here. Open Unfinished transfers and check the destination.");
        }
        started = true;
        await SaveAsync(SavedTransferState.Running, operation.PolicyOverride);
    }

    public async Task TrackAsync(TransferOperationViewModel operation, TransferItemRequest[]? items)
    {
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (operation.RequiresReview)
            {
                if (args.PropertyName == nameof(operation.RequiresReview))
                {
                    // Make the block visible before a queued runner can
                    // start in the interval before SQLite commits.
                    if (_opened is { } ticket)
                        ticket.ReviewPending = true;
                    _ = SaveAsync(SavedTransferState.Review, operation.PolicyOverride);
                }
                return;
            }
            if (operation.IsTerminal || operation.EndedByReset || args.PropertyName is not
                (nameof(operation.IsPaused) or nameof(operation.IsWaitingForDrive) or nameof(operation.PolicyOverride))) return;
            var state = operation.IsPaused ? (started ? SavedTransferState.Paused : SavedTransferState.Held)
                : operation.IsWaitingForDrive ? SavedTransferState.WaitingForDrive
                : operation.Status != TransferOperationStatus.Queued ? SavedTransferState.Running
                : started ? SavedTransferState.Interrupted : SavedTransferState.Queued;
            _ = SaveAsync(state, operation.PolicyOverride);
        }
        operation.RetryPending = true;
        operation.PropertyChanged += OnChanged;
        await operation.CompletionTask;
        operation.PropertyChanged -= OnChanged;
        using (var ticket = await opening)
        {
            await _pending;
            if (operation.RequiresReview)
            {
                // A synchronous rejection can precede our event subscription.
                if (ticket is not null && ticket.Header.State != SavedTransferState.Review)
                    await keepWrite(MarkSavedAsync(ticket, SavedTransferState.Review, operation.PolicyOverride));
                operation.RememberInterruptedJob(ticket?.Header, items);
            }
            else if (operation.InterruptedBeforeStart)
                operation.RememberInterruptedJob(ticket?.Header, items);
            else if (ticket is not null && !operation.EndedByReset)
            {
                // Cancel is explicit. Closing the application leaves the record in place.
                try { await keepWrite(Task.Run(ticket.Forget)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    report($"Could not clear the saved transfer. {e.Message}");
                }
            }
        }
        operation.RetryPending = false;
    }
}
