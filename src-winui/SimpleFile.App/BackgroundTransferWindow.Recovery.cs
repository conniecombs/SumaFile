using Microsoft.UI.Xaml;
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
}
