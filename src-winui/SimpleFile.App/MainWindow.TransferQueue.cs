using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly TransferQueueStore _savedTransfers = new();

    private async Task<TransferTicket?> SaveTransferAsync(string[] sources, string destination,
        bool move, TransferItemRequest[]? items, TransferTarget? chosen, TransferPolicy? policy)
    {
        try { return await Task.Run(() => _savedTransfers.Reserve(sources, destination, move, items, chosen, policy)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            ShowMessage("Transfers", $"Could not save this queue entry for a restart. {e.Message}", InfoBarSeverity.Warning);
            return null;
        }
    }

    private readonly HashSet<Task> _queueWrites = [];
    private bool _waitingForQueue;
    private bool _closingAfterQueue;

    private async Task KeepQueueWriteAsync(Task write)
    {
        _queueWrites.Add(write);
        try { await write; }
        finally { _queueWrites.Remove(write); }
    }

    private async void FinishQueueOnClosing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_closingAfterQueue || _queueWrites.Count == 0) return;
        args.Cancel = true;
        if (_waitingForQueue) return;
        _waitingForQueue = true;
        SetStatusText("Saving the transfer queue…");
        // Wait for the current local source lists and state changes only. A
        // stalled disk must not prevent shutdown or force a transfer to finish.
        try
        {
            var pending = Task.WhenAll(_queueWrites.ToArray());
            await Task.Yield();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine($"Saving the queue failed. {e.Message}"); }
        _closingAfterQueue = true;
        Close();
    }

    private void OfferSavedTransfers(int count, int unreadable)
    {
        var text = count == 1 ? "One unfinished transfer is ready to review." : $"{count:N0} unfinished transfers are ready to review.";
        if (unreadable > 0) text = (count > 0 ? text + " " : "") + SavedTransfersDialog.UnreadableMessage(unreadable);
        ShowMessage("Transfers", text, unreadable > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
        if (count == 0) return;
        var review = new Button { Content = "Review queue" };
        review.Click += (_, _) => { MessageBar.IsOpen = false; OnUnfinishedRequested(); };
        MessageBar.ActionButton = review;
        void Changed(InfoBar bar, InfoBarClosedEventArgs args)
        {
            MessageBar.Closed -= Changed;
            if (ReferenceEquals(MessageBar.ActionButton, review)) MessageBar.ActionButton = null;
        }
        MessageBar.Closed += Changed;
    }

    private void OnUnfinishedRequested()
    {
        Activate();
        _ = RunUiActionAsync("Unfinished transfers", ShowSavedTransfersAsync);
    }

    private bool TransferServiceReady()
    {
        if (_wiredBackendClient is { IsConnected: true }) return true;
        ShowMessage("Transfers", "Wait for the file service to reconnect, then try again.", InfoBarSeverity.Warning);
        return false;
    }

    private async Task ResumeSavedTransferAsync(Guid id, InterruptedTransferContinuation? recovery = null,
        SavedTransfer? reviewed = null, TransferOperationViewModel? retry = null)
    {
        // Re-claim at the point of use. Another window may already have started it.
        using var ticket = await Task.Run(() => _savedTransfers.Claim(id, reviewed));
        var job = ticket.Header;
        if (_workspace?.FileOps is not { } service || !TransferServiceReady()) return;
        await TransferHoldReview.RequireClearAsync(job.Destination, service.ReviewTransferHoldAsync, ticket);
        if (job.ChosenFolder is { } chosen) await chosen.RequireCurrentAsync(default);
        var items = await Task.Run(() => ticket.ReadResumeItems(recovery));
        var alreadyStarted = job.Started;
        if (items.Length == 0)
        {
            ShowMessage("Unfinished transfers",
                "The sources are missing and the destinations exist. Check the files before forgetting this job. No new move was started.",
                InfoBarSeverity.Warning);
            return;
        }
        // A row's Retry and Unfinished transfers can refer to the same job.
        // Keep the row until all checks pass, then hand its checkpoints to the
        // replacement. A second click or a removed row must not start it again.
        if (_workspace?.FileOps is null || _transfer is null || !TransferServiceReady()) return;
        var previous = _transfer.Operations.FirstOrDefault(row => row.SavedRetry?.Id == id);
        if (retry is not null && !ReferenceEquals(previous, retry)) return;
        var kept = recovery?.Kept ?? previous?.KeptFiles.ToArray();
        if (previous is not null && !_transfer.Remove(previous)) return;
        var sources = items.Select(i => i.Source).ToArray();
        await TransferWithConflictAsync(sources, job.Destination, job.Move, alreadyStarted || job.Exact ? items : null,
            kept, restored: ticket);
    }

    private Task ShowSavedTransfersAsync() => ShowSavedTransfersAsync(null);

    private async Task<bool> ReviewTransferHoldAsync(string destination, Func<CancellationToken, IEnumerable<TransferItemRequest>>? items,
        bool picked = false)
    {
        var workspace = _workspace;
        if (workspace?.FileOps is not { } service || !TransferServiceReady()) return false;
        return await TransferHoldReview.ConfirmAsync(destination, service.ReviewTransferHoldAsync, async () =>
        {
            if (_workspace != workspace) return false;
            return await TransferHoldDialog.ConfirmAsync(Content.XamlRoot, destination, items) && _workspace == workspace;
        }, unlisted: picked ? _savedTransfers : null);
    }

    private async Task ShowSavedTransfersAsync(Guid? selected)
    {
        while (_workspace is not null)
        {
            var (available, unreadable) = await Task.Run(_savedTransfers.Inspect);
            var dialog = new SavedTransfersDialog(Content.XamlRoot, _savedTransfers, available, selected, unreadable);
            selected = null;
            var answer = await DialogHost.ShowAsync(dialog);
            if (dialog.PickDestination)
            {
                if (await PickFolderAsync(null) is { Length: > 0 } path &&
                    await ReviewTransferHoldAsync(path, null, picked: true))
                    SetStatusText("Review complete. No transfer was started.");
                return;
            }
            if (dialog.Chosen is not { } chosen || answer == ContentDialogResult.None) return;
            if (answer == ContentDialogResult.Primary)
            {
                if (chosen.RequiresReview)
                {
                    // Keep the exclusive lease through review. Release only the
                    // hold we observed, then require a separate click to resume.
                    using var ticket = await Task.Run(() => _savedTransfers.Claim(chosen.Id, chosen));
                    if (!await ReviewTransferHoldAsync(chosen.Destination, ticket.ReviewItems)) return;
                    await KeepQueueWriteAsync(Task.Run(ticket.FinishReview));
                    if (_transfer?.Operations.FirstOrDefault(row => row.SavedRetry?.Id == chosen.Id) is { } reviewed)
                        _transfer.DismissReviewed(reviewed);
                    var sync = chosen.State == SavedTransferState.SyncReview;
                    SetStatusText(sync ? "Review complete. Compare the folders again before syncing."
                        : "Review complete. Resume the job separately to check the destination again.");
                    if (sync) return;
                    selected = chosen.Id;
                    continue;
                }
                await ResumeSavedTransferAsync(chosen.Id, reviewed: chosen);
                return;
            }
            if (answer == ContentDialogResult.Secondary)
            {
                using var ticket = await Task.Run(() => _savedTransfers.Claim(chosen.Id, chosen));
                if (chosen.Started)
                {
                    if (_workspace?.FileOps is not { } service || !TransferServiceReady()) return;
                    await TransferHoldReview.RequireClearAsync(chosen.Destination, service.ReviewTransferHoldAsync, ticket);
                }
                await Task.Run(ticket.Forget);
                if (_transfer?.Operations.FirstOrDefault(row => row.SavedRetry?.Id == chosen.Id) is { } previous)
                    _transfer.Remove(previous);
                SetStatusText("Removed the saved job. Files on both sides were left in place.");
            }
        }
    }
}
