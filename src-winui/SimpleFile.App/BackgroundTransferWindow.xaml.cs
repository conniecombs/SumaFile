using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

public sealed partial class BackgroundTransferWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly UiActionRunner _actions;
    private Task _poll = Task.CompletedTask;
    private Task _refresh = Task.CompletedTask;
    private BackgroundMonitor? _monitor;
    private PilotDesktopState? _state;
    private MainWindow? _explorer;
    private bool _closed, _busy, _rendering;
    private string? _warning;
    private PilotCopy? Selected => Copies.SelectedItem is PilotCopy item
        ? _state?.Copies.FirstOrDefault(copy => copy.Id == item.Id) : null;

    public BackgroundTransferWindow()
    {
        InitializeComponent();
        _actions = new((_, message) => Notice.Text = _warning = message);
        SecondaryWindowChrome.Apply(this, Title, 900, 720);
        SecondaryWindowChrome.ApplyMinimum(this, 620, 580);
        AppWindow.Closing += ConfirmMonitorClose;
        FromFolder.Text = TakeFolder("SUMAFILE_BACKGROUND_INPUT");
        ToFolder.Text = TakeFolder("SUMAFILE_BACKGROUND_OUTPUT");
        _timer.Tick += (_, _) =>
        {
            if (!_busy && !_confirmingClose) _poll = _actions.RunAsync("Check transfers", () => UpdateAsync(manual: false));
        };
        Body.Loaded += (_, _) =>
        {
            if (_monitor is null) Run("Connect to transfers", () => UpdateAsync());
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _actions.Close();
            _timer.Stop();
            _lifetime.Cancel();
            _windowSession?.Dispose();
            if (!_busy) _ = _actions.RunAsync("Disconnect", DetachAsync);
        };
    }

    private void Run(string title, Func<Task> action) => _ = _actions.RunAsync(title, async () =>
    {
        // A background poll should never swallow an explicit click.
        await _poll;
        if (!_closed && !_busy && !_confirmingClose) await action();
    });

    private static string TakeFolder(string key)
    {
        var folder = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, null);
        return folder is { Length: > 3 } && char.IsAsciiLetter(folder[0]) && folder[1..3] == @":\"
            ? folder : "";
    }

    private async Task DetachAsync()
    {
        var old = _monitor;
        _monitor = null;
        if (old is not null) await old.DisposeAsync();
    }

    // Only one refresh or explicit command may use the monitor at a time.
    // A failed command is never replayed by Refresh or by a timer tick.
    private Task UpdateAsync(bool manual = true, Func<PilotDesktopController, CancellationToken, Task>? action = null)
    {
        if (_closed || _busy) return Task.CompletedTask;
        // Clicks wait only for a timer poll. Closing must also wait for the
        // current command to finish refreshing the state it just changed.
        return _refresh = RefreshMonitorAsync(manual, action);
    }

    private async Task RefreshMonitorAsync(bool manual, Func<PilotDesktopController, CancellationToken, Task>? action)
    {
        _busy = true;
        if (manual)
        {
            _warning = null;
            SetControls(false);
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            if (_monitor is null)
            {
                await RegisterWindowAsync(ct);
                if (_closed) return;
                _monitor = new(_safeMode);
            }
            var selected = Selected?.Id;
            var next = await Task.Run(() => _monitor.UpdateAsync(manual, action, ct, selected), ct);
            _hasReminder = await Task.Run(() => BackgroundConflict.Pending, ct);
            if (_closed) return;
            Render(next);
            _windowSession?.Ready();
            _timer.Start();
        }
        catch (Exception error)
        {
            _timer.Stop();
            if (!_closed)
            {
                Notice.Text = error is PilotRestartLimitException
                    ? "Automatic restart is paused after repeated failures. Refresh later to reconnect."
                    : $"{error.Message} Refresh to check the recorded outcome before trying again.";
                _state = null;
            }
            await DetachAsync();
        }
        finally
        {
            _busy = false;
            if (_closed) await DetachAsync();
            else SetControls(_state is not null);
        }
    }

    private void Render(PilotDesktopState next)
    {
        var previous = _state;
        _state = next;
        if (previous is null || !previous.Copies.Select(c => (c.Id, c.Name, c.Status))
                .SequenceEqual(next.Copies.Select(c => (c.Id, c.Name, c.Status))))
        {
            var id = (Copies.SelectedItem as PilotCopy)?.Id;
            _rendering = true;
            try
            {
                Copies.ItemsSource = next.Copies;
                Copies.SelectedItem = next.Copies.FirstOrDefault(copy => copy.Id == id) ?? next.Copies.FirstOrDefault();
            }
            finally { _rendering = false; }
        }
        Empty.Visibility = next.Copies.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (next.LostReply) _warning = "The reply was lost. Check the job’s status before trying again.";
        Notice.Text = _warning ?? StatusMessage(next);
    }

    private static string StatusMessage(PilotDesktopState state)
    {
        if (state.Frozen) return "New transfers are paused.";
        if (state.Copies.Any(c => c.AwaitingReceipt))
            return state.SafeMode ? "Enable transfer controls to check the pending receipt." :
                "Select a transfer waiting for a receipt to check its outcome.";
        return state.CapacityBlock ?? (state.Copies.Any(c => c.Active) ? "Transfers are running." : "Connected. Ready for transfers.");
    }

    private void SetControls(bool ready)
    {
        var copy = Selected;
        var writable = ready && _state is { Frozen: false, SafeMode: false };
        Recover.Visibility = _safeMode || _state is { Frozen: true } ? Visibility.Visible : Visibility.Collapsed;
        Recover.Content = _safeMode ? "Enable transfer controls" : "Resume accepting transfers";
        Recover.IsEnabled = ready;
        Open.IsEnabled = !_reviewing && (ready && _explorer is not null || writable && _state!.CapacityBlock is null);
        Import.IsEnabled = writable && !_reviewing && _state is { Submitting: false };
        Interrupted.Visibility = _hasReminder && _explorer is null ? Visibility.Visible : Visibility.Collapsed;
        Interrupted.IsEnabled = writable && !_reviewing;
        Refresh.IsEnabled = !_busy;
        var page = _state?.HistoryPage;
        HistoryBar.Visibility = page is { HasOlder: true } or { Pinned: true } ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = page is { Pinned: true } ? $"History · Page {page.Number}" : "Latest transfers";
        Latest.IsEnabled = ready && page?.Pinned == true;
        Newer.IsEnabled = ready && page is { Number: > 1 };
        Older.IsEnabled = ready && page?.HasOlder == true;
        Stop.IsEnabled = ready && !_safeMode && !_reviewing && _explorer is null && !_state!.Copies.Any(c => c.Active);
        // A drain blocks new admissions. A captured worker must still be
        // able to leave a pause or cancel under its original epoch.
        var control = ready && _state is { SafeMode: false } && copy?.CanControl == true;
        Pause.IsEnabled = control && copy?.CanPauseOrResume == true;
        Pause.Content = copy?.Pause?.Requested == true ? "Resume" : "Pause";
        CancelJob.IsEnabled = control;
        History.IsEnabled = writable && copy is { UndoEligible: true } or { RedoEligible: true };
        History.Content = copy?.RedoEligible == true ? "Redo" : "Undo";
        Review.Visibility = copy?.RequiresReview == true ? Visibility.Visible : Visibility.Collapsed;
        Review.IsEnabled = writable && copy is { Active: false, RequiresReview: true };
        CheckReceipt.Visibility = copy?.AwaitingReceipt == true ? Visibility.Visible : Visibility.Collapsed;
        CheckReceipt.IsEnabled = writable && copy?.AwaitingReceipt == true;
        Progress.Visibility = copy is { Active: true, AwaitingReceipt: false } ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = copy is { Active: true, Progress: null };
        Detail.Text = copy is null ? "" : $"{copy.Status}   ·   {copy.Name}";
        if (copy?.Progress is { } sample)
        {
            Progress.Value = sample.TotalBytes <= 0 ? 0 : Math.Clamp(100d * sample.BytesTransferred / sample.TotalBytes, 0, 100);
            Detail.Text = $"{copy.Status}   ·   {TransferProgressFormatter.FormatBytes((ulong)sample.BytesTransferred)} of " +
                $"{TransferProgressFormatter.FormatBytes((ulong)sample.TotalBytes)}   ·   {copy.Name}";
        }
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_closed && !_rendering) SetControls(!_busy && _state is not null);
    }

    private void RefreshClick(object sender, RoutedEventArgs args) => Run("Refresh", () => UpdateAsync());
    private void BrowseClick(object sender, RoutedEventArgs args) => Run("Browse transfers", () =>
    {
        if (_state?.HistoryPage is not { } page) return Task.CompletedTask;
        var direction = ReferenceEquals(sender, Older) ? HistoryDirection.Older :
            ReferenceEquals(sender, Newer) ? HistoryDirection.Newer : HistoryDirection.Latest;
        return UpdateAsync(action: (monitor, ct) => monitor.BrowseHistoryAsync(page, direction, ct));
    });
    private void PauseClick(object sender, RoutedEventArgs args)
    {
        if (Selected is { Pause: { } pause } copy)
            Run("Pause or resume", () => UpdateAsync(action: (monitor, ct) => monitor.ControlAsync(copy, !pause.Requested, ct)));
    }

    private void CancelClick(object sender, RoutedEventArgs args)
    {
        if (Selected is { } copy) Run("Cancel transfer", () => UpdateAsync(action: (monitor, ct) => monitor.ControlAsync(copy, null, ct)));
    }

    private void HistoryClick(object sender, RoutedEventArgs args)
    {
        if (Selected is { } copy) Run("Change history", () => UpdateAsync(action: (monitor, ct) => monitor.ChangeHistoryAsync(copy, ct)));
    }

    private void ReviewClick(object sender, RoutedEventArgs args) => Run("Review transfer", ReviewAsync);

    private async Task ReviewAsync()
    {
        if (Selected is not { RequiresReview: true } copy) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Have you checked both locations?",
            Content = new TextBlock
            {
                Text = $"{copy.Name}\n\nSumaFile could not confirm the outcome. Check both folders and keep any " +
                    "recovery files you need. Marking this reviewed leaves every file as it is and releases the " +
                    "reservation for future transfers. The interrupted action cannot be retried or undone here.",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
            PrimaryButtonText = "Keep files and mark reviewed",
            CloseButtonText = "Leave for review",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary)
            Run("Keep files", () => UpdateAsync(action: (monitor, ct) => monitor.PreserveAsync(copy, ct)));
    }

    private void ChooseSource(object sender, RoutedEventArgs args) => Run("Choose source", () => ChooseAsync(FromFolder));
    private void ChooseDestination(object sender, RoutedEventArgs args) => Run("Choose destination", () => ChooseAsync(ToFolder));
    private async Task ChooseAsync(TextBox box)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is { } folder && !_closed) box.Text = folder.Path;
        }
        catch (Exception error) { if (!_closed) Notice.Text = _warning = error.Message; }
    }

    private void OpenExplorer(object sender, RoutedEventArgs args) => Run("Open Explorer", OpenExplorerAsync);

    private async Task OpenExplorerAsync()
    {
        if (_explorer is not null) { _explorer.Activate(); return; }
        if (_busy || _closed || _safeMode) return;
        _busy = true;
        _warning = null;
        SetControls(false);
        ExplorerEngineRoute? route = null;
        try
        {
            var from = FromFolder.Text;
            var to = ToFolder.Text;
            route = await Task.Run(() => new ExplorerEngineRoute(BackgroundTransfers.Install, BackgroundTransfers.Profile, from, to));
            if (_closed) return;
            await Task.Run(() => BackgroundWindowSession.Save(from, to));
            if (_closed) return;
            _explorer = MainWindow.OpenTransferExplorer(route);
            route = null;
            _explorer.Closed += (_, _) =>
            {
                _explorer = null;
                if (!_closed) UpdateFolders();
            };
            _explorer.Activate();
            UpdateFolders();
        }
        catch (Exception error) { if (!_closed) Notice.Text = _warning = error.Message; }
        finally
        {
            route?.Dispose();
            _busy = false;
            if (_closed) await DetachAsync();
            else SetControls(_state is not null);
        }
    }

    private void UpdateFolders()
    {
        FromFolder.IsEnabled = ToFolder.IsEnabled = _explorer is null;
        Open.Content = _explorer is null ? "Open Explorer" : "Show Explorer";
    }

    private void StopClick(object sender, RoutedEventArgs args) => Run("Stop background transfers", StopAsync);

    private async Task StopAsync()
    {
        if (_busy || _closed || _explorer is not null) return;
        _timer.Stop();
        _busy = true;
        SetControls(false);
        try
        {
            if (await Task.Run(() => BackgroundRuntime.StopAsync(_lifetime.Token)))
            {
                if (!_closed) Close();
                return;
            }
            _warning = "Close all transfer Explorer windows and resolve pending transfers before stopping.";
        }
        catch (Exception error) { _warning = error.Message; }
        finally
        {
            _busy = false;
            if (_closed) await DetachAsync();
            else { Notice.Text = _warning ?? "Refresh to check the engine."; _timer.Start(); }
        }
    }
}
