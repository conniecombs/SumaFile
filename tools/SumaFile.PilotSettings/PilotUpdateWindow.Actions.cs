using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class PilotUpdateWindow
{
    private void Dismiss()
    {
        _review = null;
        _decision.Visibility = Visibility.Collapsed;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_working || _closed) return;
        _working = true;
        _message.Text = "";
        Render();
        try { await action(); }
        catch (Exception error) { if (!_closed) _message.Text = error.Message; }
        finally { _working = false; Render(); }
    }

    private async Task PrepareAsync()
    {
        _message.Text = "Verifying the local update source…";
        var staged = await Task.Run(() => _session.PrepareAsync());
        if (_closed) return;
        _message.Text = $"Prepared generation {staged.Release.Sequence}. Review it to decide whether to install.";
        await RefreshAsync();
    }

    private async Task ReviewAsync(string? transaction)
    {
        var review = await Task.Run(() => transaction is null ? _session.Review() : _session.ReviewRecovery(transaction));
        if (_closed) return;
        _review = review;
        _proposal.Text = review.Recover
            ? $"Check interrupted transaction {review.Consent.Transaction} and return to a verified generation if possible?"
            : $"Install verified generation {review.Target.Sequence} with " +
              (review.Target.IncludeData ? "the optional data component" : "only the required files") +
              "? New transfers will wait. Unfinished work can defer the update.";
        _accept.Content = review.Recover ? "Recover update" : "Install update";
        _decision.Visibility = Visibility.Visible;
        _decline.Focus(FocusState.Programmatic);
    }

    private async Task SubmitAsync()
    {
        if (_review is not { } review || _closed || _working || _launching) return;
        Dismiss();
        _launching = true;
        _message.Text = "Waiting for the update coordinator…";
        Render();
        try
        {
            var result = await Task.Run(() => _session.ExecuteAsync(review));
            if (!_closed) _message.Text = result.Detail;
        }
        catch (Exception error) { if (!_closed) _message.Text = error.Message; }
        finally { _launching = false; await RefreshAsync(); Render(); }
    }

    private async Task ControlAsync(PilotDrainAction action)
    {
        if (_seen?.Transaction is not { } transaction || _pending.SelectedItem is not PilotPendingTransfer transfer) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var current = await _session.ControlAsync(transaction, transfer, PilotDrainAction.Status, 0, deadline.Token);
        if (_closed) return;
        if (!current.Observed.Active) { _message.Text = "This transfer has finished."; return; }
        if (action == PilotDrainAction.Cancel)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = "Cancel this transfer?", Content = transfer.ToString(),
                PrimaryButtonText = "Cancel transfer", CloseButtonText = "Keep transfer",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await DialogHost.ShowIfFreeAsync(dialog) != ContentDialogResult.Primary) return;
        }
        if (_closed || _seen?.Transaction != transaction || _pending.SelectedItem is not PilotPendingTransfer selected ||
            selected != transfer) return;
        var result = await _session.ControlAsync(transaction, transfer, action, current.Observed.Version, deadline.Token);
        if (!_closed) _message.Text = result.CancellationAccepted ? "Cancellation requested." :
            result.Observed.Active ? "Pause released." : "Transfer settled.";
    }
}
