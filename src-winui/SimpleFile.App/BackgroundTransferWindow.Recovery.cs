using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class BackgroundTransferWindow
{
    private BackgroundWindowSession? _windowSession;
    private bool _safeMode;

    private void CheckReceiptClick(object sender, RoutedEventArgs args) => Run("Check receipt", async () =>
    {
        if (Selected is not { AwaitingReceipt: true } copy) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Check the saved outcome?",
            Content = EngineConflictDialog.ReviewContent(
                "If the worker stopped without saving a receipt, SumaFile will flag the transfer for review. " +
                "Checking leaves both locations unchanged and never starts the transfer again.", [copy.Name]),
            PrimaryButtonText = "Check receipt",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || _closed) return;
        await _poll;
        if (!_closed) await UpdateAsync(action: (owner, ct) => owner.CheckReceiptAsync(copy, ct));
    });

    private async Task RegisterWindowAsync(CancellationToken ct)
    {
        if (_windowSession is not null) return;
        var registration = await Task.Run(() => new BackgroundWindowSession(), ct);
        if (_closed) { registration.Dispose(); return; }
        _windowSession = registration;
        _safeMode = registration.SafeMode;
        var note = "";
        if (_safeMode)
        {
            FromFolder.Text = ToFolder.Text = "";
            note = "Safe mode. Review transfer status before enabling controls. " + registration.Diagnostic;
        }
        else if (FromFolder.Text.Length == 0 && ToFolder.Text.Length == 0 && registration.Workspace?.Layout is { } saved)
        {
            FromFolder.Text = saved.Primary.Path;
            ToFolder.Text = saved.Secondary.Path;
            note = registration.Workspace.FromBackup ? "Restored the previous folder selection from backup." :
                "Restored your folder selection. Open Explorer to check the folders.";
        }
        if (note.Length == 0) return;
        RecoveryNote.Text = note;
        RecoveryNote.Visibility = Visibility.Visible;
    }

    private void RecoverClick(object sender, RoutedEventArgs args)
    {
        if (_state is not { } shown) return;
        Run("Resume controls", async () =>
        {
            if (_safeMode)
            {
                // Change only this window. Keep the supervisor's failure
                // budget until sustained, observed readiness clears it.
                _safeMode = false;
                RecoveryNote.Visibility = Visibility.Collapsed;
                await DetachAsync();
                await UpdateAsync();
            }
            else await UpdateAsync(action: (monitor, ct) => monitor.ResumeAdmissionAsync(shown, ct));
        });
    }

    private void ImportClick(object sender, RoutedEventArgs args) => Run("Saved transfers", ImportAsync);

    private async Task ImportAsync()
    {
        if (_busy || _state is not { Epoch: { } epoch, SafeMode: false, Frozen: false }) return;
        var ct = _lifetime.Token;
        var available = await Task.Run(() => BackgroundQueue.Available(ct), ct);
        if (_closed) return;
        if (available.Length == 0)
        {
            Notice.Text = _warning = "No eligible saved transfers. Choose an unstarted single-file copy or move without a saved policy.";
            return;
        }
        var jobs = new ListView { ItemsSource = available, MaxHeight = 320, SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(jobs, "Unstarted transfers");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(jobs, "BackgroundSavedJobs");
        var choose = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Choose an unstarted transfer", Content = jobs,
            PrimaryButtonText = "Review", SecondaryButtonText = "Return to queue…", CloseButtonText = "Cancel",
            IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Close,
        };
        jobs.SelectionChanged += (_, _) =>
        {
            choose.IsPrimaryButtonEnabled = _state?.CapacityBlock is null && jobs.SelectedItem is BackgroundQueue.Candidate;
            choose.IsSecondaryButtonEnabled = jobs.SelectedItem is BackgroundQueue.Candidate { Archived: true };
        };
        var result = await DialogHost.ShowAsync(choose);
        if (jobs.SelectedItem is not BackgroundQueue.Candidate item || _closed) return;
        if (result == ContentDialogResult.Secondary && item.Archived)
        {
            await ReturnAsync(item, epoch);
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        var review = await Task.Run(() => BackgroundQueue.Prepare(item, ct), ct);
        if (_closed) return;
        var effect = review.VerifiedMove
            ? "SumaFile will verify the copy on the other drive before moving the source file into recovery storage. Keep both drives connected."
            : item.Job.Move ? "The file will leave its current folder and move to the selected destination."
            : "The original file will stay in place.";
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = item.Job.Move ? "Move this file in the background?" : "Copy this file in the background?",
            Content = EngineConflictDialog.ReviewContent(
                effect + " SumaFile will archive the original queue record. No existing file will be replaced.",
                [$"{item.Verb} from\n{item.Job.FirstSource}", $"To\n{item.Target}", $"Job {item.Job.Id:N}"]),
            PrimaryButtonText = item.Job.Move ? "Start move" : "Start copy",
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || _closed) return;
        await _poll;
        if (!_closed) await UpdateAsync(action: (monitor, token) => monitor.ImportAsync(review, epoch, token));
    }

    private async Task ReturnAsync(BackgroundQueue.Candidate item, string epoch)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Return this transfer to the ordinary queue?",
            Content = EngineConflictDialog.ReviewContent(
                "The job will stay queued. This won’t start the transfer or change either file.",
                [$"{item.Verb} from {item.Job.FirstSource}", $"To {item.Target}"]),
            PrimaryButtonText = "Return to queue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || _closed) return;
        await _poll;
        if (_closed) return;
        await UpdateAsync(action: (monitor, token) => monitor.ReturnSavedTransferAsync(item, epoch, token));
        if (!_closed && _state is not null)
            Notice.Text = _warning = "Returned to the ordinary queue. Stop background mode before opening that queue.";
    }
}
