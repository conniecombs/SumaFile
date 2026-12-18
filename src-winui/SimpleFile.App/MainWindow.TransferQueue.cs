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
        var text = count == 1 ? "One unfinished transfer is saved." : $"{count:N0} unfinished transfers are saved.";
        if (unreadable > 0) text = (count > 0 ? text + " " : "") + SavedTransfersDialog.UnreadableMessage(unreadable);
        ShowMessage("Transfers", text, unreadable > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
        if (count == 0) return;
        var review = new Button { Content = "Open queue" };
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
        if (_workspace?.FileOps is null || !TransferServiceReady()) return;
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

    private async Task ShowSavedTransfersAsync(Guid? selected)
    {
        if (_workspace is null) return;
        var (available, unreadable) = await Task.Run(_savedTransfers.Inspect);
        var dialog = new SavedTransfersDialog(Content.XamlRoot, _savedTransfers, available, selected, unreadable);
        var answer = await DialogHost.ShowAsync(dialog);
        if (dialog.Chosen is not { } chosen) return;
        if (dialog.CompareOnly && chosen.LegacyResult)
        {
            await TransferHoldDialog.ShowComparisonAsync(Content.XamlRoot, _savedTransfers, chosen);
            return;
        }
        if (answer == ContentDialogResult.Primary && chosen.CanResume)
        {
            await ResumeSavedTransferAsync(chosen.Id, reviewed: chosen);
        }
        else if (answer == ContentDialogResult.Secondary)
        {
            using var ticket = await Task.Run(() => _savedTransfers.Claim(chosen.Id, chosen));
            await Task.Run(ticket.Forget);
            if (_transfer?.Operations.FirstOrDefault(row => row.SavedRetry?.Id == chosen.Id) is { } previous)
                _transfer.Remove(previous);
            SetStatusText("Removed the saved job. Files on both sides were left in place.");
        }
    }
}
