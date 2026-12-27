using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class BackgroundTransferWindow
{
    private BackgroundWindowSession? _windowSession;
    private bool _safeMode;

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

    private void ImportClick(object sender, RoutedEventArgs args) => Run("Saved copies", ImportAsync);

    private async Task ImportAsync()
    {
        if (_busy || _state is not { Epoch: { } epoch, SafeMode: false, Frozen: false }) return;
        var ct = _lifetime.Token;
        var available = await Task.Run(() => BackgroundQueue.Available(ct), ct);
        if (_closed) return;
        if (available.Length == 0)
        {
            Notice.Text = _warning = "No eligible saved copies. Only unstarted single-file copies without a saved policy can move to background mode.";
            return;
        }
        var jobs = new ListView { ItemsSource = available, MaxHeight = 320, SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(jobs, "Unstarted copies");
        var choose = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Choose an unstarted copy", Content = jobs,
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
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Start this copy in the background?",
            Content = EngineConflictDialog.ReviewContent(
                "SumaFile will move the saved job out of the ordinary queue and copy this version of the file. " +
                "The original job record will be archived. Existing files will stay untouched.",
                [$"Copy from\n{item.Job.FirstSource}", $"To\n{item.Target}", $"Job {item.Job.Id:N}"]),
            PrimaryButtonText = "Start copy", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || _closed) return;
        await _poll;
        if (!_closed) await UpdateAsync(action: (monitor, token) => monitor.ImportAsync(review, epoch, token));
    }

    private async Task ReturnAsync(BackgroundQueue.Candidate item, string epoch)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Return this saved copy to the ordinary queue?",
            Content = EngineConflictDialog.ReviewContent(
                "The job will stay queued. This won’t start the copy or change either file.",
                [$"Copy from {item.Job.FirstSource}", $"Copy to {item.Target}"]),
            PrimaryButtonText = "Return to queue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || _closed) return;
        await _poll;
        if (_closed) return;
        await UpdateAsync(action: (monitor, token) => monitor.ReturnSavedCopyAsync(item, epoch, token));
        if (!_closed && _state is not null)
            Notice.Text = _warning = "Returned to the ordinary queue. Stop background mode before opening that queue.";
    }
}
