using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

// Fixture-only Settings surface. No general service, plugin host, external
// feed, settings database or writer attachment in this window.
internal sealed partial class PilotUpdateWindow : Window
{
    private readonly PilotSettingsSession _session;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TextBlock _status = Text("Status"), _detail = Text("Detail"), _message = Text("Message");
    private readonly TextBlock _proposal = Text("Review");
    private readonly Button _prepare = Command("Prepare signed update", "Prepare");
    private readonly Button _check = Command("Review staged update", "Check");
    private readonly Button _recover = Command("Review recovery", "Recover");
    private readonly Button _accept = Command("Install update", "Confirm");
    private readonly Button _decline = Command("Not now", "Decline");
    private readonly Button _resume = Command("Resume transfer", "Resume");
    private readonly Button _cancel = Command("Cancel transfer…", "Cancel");
    private readonly ComboBox _pending = new() { Header = "Transfers holding this update", MinWidth = 340 };
    private readonly StackPanel _decision = new() { Spacing = 12, Visibility = Visibility.Collapsed };
    private PilotUpdateStatus? _seen;
    private PilotSettingsReview? _review;
    private bool _closed, _refreshing, _working, _launching;

    internal static PilotUpdateWindow Open()
    {
        var desktop = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var stage = Path.GetDirectoryName(desktop) ?? throw new InvalidDataException();
        if (Path.GetFileName(desktop) != "desktop" || Environment.ProcessPath != Path.Combine(desktop, "SumaFile.exe") ||
            stage != Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT") ||
            Environment.GetEnvironmentVariable("SUMAFILE_PILOT_UPDATE_ROOT") is not { } root)
            throw new InvalidDataException("Missing staged Settings context.");
        var window = new PilotUpdateWindow(new(stage, root));
        if (Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_DESKTOP_SMOKE") == "1")
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        return window;
    }

    private PilotUpdateWindow(PilotSettingsSession session)
    {
        _session = session;
        Title = "SumaFile Settings · Update pilot";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(700, 580));
        _status.FontSize = 20;
        _decision.Children.Add(_proposal);
        _decision.Children.Add(Row(_accept, _decline));
        AutomationProperties.SetAutomationId(_pending, "Update.Transfers");
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Padding = new Thickness(28), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "Updates", FontSize = 28 },
                    new TextBlock { Text = "Offline test installation", FontSize = 14 },
                    _status, _detail, _prepare, Row(_check, _recover), _decision, _pending, Row(_resume, _cancel), _message,
                },
            },
        };
        _prepare.Click += async (_, _) => await RunAsync(PrepareAsync);
        _check.Click += async (_, _) => await RunAsync(() => ReviewAsync(null));
        _recover.Click += async (_, _) =>
        {
            if (_seen?.Transaction is { } transaction) await RunAsync(() => ReviewAsync(transaction));
        };
        _decline.Click += (_, _) => { Dismiss(); Render(); };
        _accept.Click += async (_, _) => await SubmitAsync();
        _resume.Click += async (_, _) => await RunAsync(() => ControlAsync(PilotDrainAction.Resume));
        _cancel.Click += async (_, _) => await RunAsync(() => ControlAsync(PilotDrainAction.Cancel));
        _timer.Tick += async (_, _) => await RefreshAsync();
        Closed += (_, _) => { _closed = true; _timer.Stop(); };
        Render();
        _timer.Start();
    }

    private async Task RefreshAsync()
    {
        if (_closed || _refreshing) return;
        _refreshing = true;
        try
        {
            var state = await Task.Run(_session.Read);
            if (_closed) return;
            if (_review is not null && !_review.IsCurrent(state, DateTimeOffset.UtcNow))
            {
                Dismiss();
                _message.Text = "The update changed or the review expired. Check the current status before continuing.";
            }
            _status.Text = $"{state.Phase} · Selected generation {state.Selected}";
            _detail.Text = state.Transaction is null ? state.Detail :
                $"{state.Detail}\nTransaction {state.Transaction}";
            if (_seen is null || _seen.Transaction != state.Transaction || !_seen.Transfers.SequenceEqual(state.Transfers))
            {
                _pending.ItemsSource = state.Transfers;
                if (state.Transfers.Length > 0) _pending.SelectedIndex = 0;
            }
            _seen = state;
        }
        catch (Exception) when (_closed) { }
        catch (Exception)
        {
            _seen = null;
            Dismiss();
            _status.Text = "Update status unavailable";
            _detail.Text = "Couldn’t verify the installation journal. No update action is available.";
        }
        finally { _refreshing = false; Render(); }
    }

    private void Render()
    {
        if (_closed) return;
        var idle = !_working && !_launching && _review is null;
        _prepare.Visibility = _seen is { CanPrepare: true } or { Preparing: true } ? Visibility.Visible : Visibility.Collapsed;
        _prepare.IsEnabled = idle && _seen?.CanPrepare == true;
        _check.IsEnabled = idle && _seen?.CanReview == true;
        _recover.IsEnabled = idle && _seen?.CanRecover == true;
        _accept.IsEnabled = _review is not null && !_working && !_launching;
        var pending = _seen?.Transfers.Length > 0;
        _pending.Visibility = _resume.Visibility = _cancel.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        _resume.IsEnabled = _cancel.IsEnabled = pending && !_working && _review is null;
    }

    private static TextBlock Text(string id)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(text, "Update." + id);
        return text;
    }

    private static Button Command(string text, string id)
    {
        var button = new Button { Content = text };
        AutomationProperties.SetAutomationId(button, "Update." + id);
        return button;
    }

    private static StackPanel Row(Button first, Button second) =>
        new() { Orientation = Orientation.Horizontal, Spacing = 10, Children = { first, second } };
}
