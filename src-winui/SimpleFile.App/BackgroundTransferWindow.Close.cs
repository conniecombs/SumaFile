using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class BackgroundTransferWindow
{
    private bool _confirmingClose;

    private void ConfirmMonitorClose(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closed) return;
        if (_confirmingClose) { args.Cancel = true; return; }
        if (_monitor is null || _state is null) return;
        args.Cancel = true;
        _confirmingClose = true;
        _ = _actions.RunAsync("Close monitor", async () =>
        {
            try
            {
                // Leave the native Closing callback before closing the window.
                await Task.Yield();
                if (_closed || !await CanCloseMonitorAsync() || _closed) return;
                sender.Closing -= ConfirmMonitorClose;
                Close();
            }
            finally { _confirmingClose = false; }
        });
    }

    private async Task<BackgroundClosePlan?> InspectCloseAsync()
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            await _refresh.WaitAsync(limit.Token);
            if (_busy || _monitor is not { } monitor) return null;
            return await Task.Run(() => monitor.InspectCloseAsync(limit.Token), limit.Token);
        }
        catch (Exception)
        {
            // A blocked pipe or unavailable owner must not trap the window or
            // turn a missing reply into permission to control a transfer.
            return null;
        }
    }

    private async Task<bool> CanCloseMonitorAsync()
    {
        var plan = await InspectCloseAsync();
        if (_closed || plan is { HasWork: false }) return true;

        var transfer = plan?.Transfer;
        var options = new StackPanel { Spacing = 8 };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Close the transfer monitor?",
            Content = options,
            PrimaryButtonText = "Close monitor",
            CloseButtonText = "Keep open",
            DefaultButton = ContentDialogButton.Close,
        };
        options.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = plan is null
                ? "SumaFile couldn’t check the current transfers. Accepted work can continue after you close."
                : transfer is null
                    ? "Accepted transfers keep their current state. Keep the monitor open to manage individual transfers."
                    : transfer.Name,
        });

        RadioButton Option(string id, string text, string confirm)
        {
            var choice = new RadioButton { Content = text };
            AutomationProperties.SetAutomationId(choice, id);
            choice.Checked += (_, _) => dialog.PrimaryButtonText = confirm;
            options.Children.Add(choice);
            return choice;
        }

        RadioButton? pause = null, cancel = null;
        if (transfer is not null)
        {
            Option("BackgroundCloseContinue", transfer.Pause?.Paused == true ? "Leave paused" :
                transfer.Pause?.Requested == true ? "Leave pause requested" : "Continue in background", "Close monitor").IsChecked = true;
            if (plan!.Value.CanPause) pause = Option("BackgroundClosePause", "Pause before closing", "Pause and close");
            cancel = Option("BackgroundCloseCancel", "Cancel this transfer and stay open", "Request cancellation");
        }

        var answer = await DialogHost.ShowIfFreeAsync(dialog);
        if (answer is null) Notice.Text = "Finish the open dialog before closing the monitor.";
        if (answer != ContentDialogResult.Primary || _closed) return false;
        var requestPause = pause?.IsChecked == true;
        if (!requestPause && cancel?.IsChecked != true) return true;

        // No implicit action on window close. Only an explicit choice on
        // this dialog can reach the existing versioned transfer controls.
        var shown = plan!.Value;
        await UpdateAsync(action: (owner, ct) => owner.ControlOnCloseAsync(shown, requestPause, ct));
        if (_closed || !requestPause || _state is null) return false;
        if (shown.ConfirmedPause(_state)) return true;
        Notice.Text = _warning = "Pause wasn’t confirmed. Check the transfer before closing.";
        return false;
    }
}
