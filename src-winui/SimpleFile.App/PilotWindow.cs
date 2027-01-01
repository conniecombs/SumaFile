using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

// Deliberately separate from MainWindow, its production settings and plugin hosts.
internal sealed class PilotWindow : Window
{
    private readonly PilotDesktopController _desktop;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _requests = new(1);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _connection = Text("Connecting to the local engine…");
    private readonly TextBlock _inputPath = Text("");
    private readonly TextBlock _outputPath = Text("");
    private readonly TextBlock _hint = Text("");
    private readonly TextBlock _detail = Text("");
    private readonly TextBlock _notice = Text("");
    private readonly ListView _input = List("Input files", "Input");
    private readonly ListView _output = List("Output files", "Output");
    private readonly ListView _copies = List("Recent transfers", "Copies");
    private readonly Button _refresh = ActionButton("Refresh", "Refresh");
    private readonly Button _start = ActionButton("Copy to output", "Start");
    private readonly Button _move = ActionButton("Move and verify…", "VerifiedMove");
    private readonly Button _pause = ActionButton("Pause", "Pause");
    private readonly Button _cancel = ActionButton("Cancel copy", "Cancel");
    private readonly Button _history = ActionButton("Undo copy", "History");
    private readonly ProgressBar _progress = new() { Maximum = 100, Visibility = Visibility.Collapsed };
    private PilotDesktopState? _state;
    internal bool ReadyForSmoke => _state is { EngineId: > 0, Input.Available: true, Output.Available: true };
    internal bool ShowsSmokeCopy(Guid id, bool parked) =>
        ReadyForSmoke && SelectedCopy is { } copy && copy.Id == id &&
        (parked ? copy.Pause?.Paused == true && _pause.IsEnabled && _cancel.IsEnabled :
            copy.UndoEligible && _history.IsEnabled && !_pause.IsEnabled && !_cancel.IsEnabled);
    private bool _busy, _closed, _connected, _rendering, _selectLatest;
    private int _failures;

    internal PilotWindow(string root, string profile, bool safeMode, bool offline)
    {
        _desktop = new(root, profile, safeMode, offline);
        Title = safeMode ? "SumaFile · Local copy pilot (safe mode)" : "SumaFile · Local copy pilot";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1040, 800));
        var page = new StackPanel { Margin = new Thickness(26, 20, 26, 20), Spacing = 14, MaxWidth = 1220 };
        AutomationProperties.SetAutomationId(page, "Pilot.Workspace");
        var heading = new StackPanel { Spacing = 3 };
        heading.Children.Add(Text(safeMode ? "Local transfers · Safe mode" : "Local transfers", 26, true));
        heading.Children.Add(_connection);
        page.Children.Add(Pair(heading, _refresh));
        var panes = Pair(Folder("Input", _inputPath, _input), Folder("Output", _outputPath, _output), equal: true);
        page.Children.Add(panes);
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent) && accent is Style style)
            _start.Style = style;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_move);
        actions.Children.Add(_start);
        page.Children.Add(Pair(_hint, actions));
        page.Children.Add(Text("Recent transfers", 18, true));
        _copies.Height = 126;
        page.Children.Add(_copies);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(_history);
        controls.Children.Add(_pause);
        controls.Children.Add(_cancel);
        page.Children.Add(Pair(_detail, controls));
        AutomationProperties.SetName(_progress, "Selected transfer progress");
        page.Children.Add(_progress);
        AutomationProperties.SetAutomationId(_notice, "Pilot.Notice");
        _notice.Visibility = Visibility.Collapsed;
        page.Children.Add(_notice);
        var detach = ActionButton("Close and continue", "Detach");
        page.Children.Add(Pair(Text("Closing this window leaves accepted transfers running in the engine."), detach));
        Content = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _input.SelectionChanged += (_, _) => ShowSelection();
        _copies.SelectionChanged += (_, _) => ShowSelection();
        _refresh.Click += async (_, _) => await UpdateAsync(manual: true);
        _move.Click += async (_, _) => await ReviewMoveAsync();
        _start.Click += async (_, _) =>
        {
            if (SelectedFile is not { } file) return;
            _selectLatest = true;
            await UpdateAsync(manual: true, ct => _desktop.StartAsync(file, ct));
        };
        _pause.Click += async (_, _) =>
        {
            if (SelectedCopy is { Pause: { } pause } copy)
                await UpdateAsync(manual: true, ct => _desktop.ControlAsync(copy, !pause.Requested, ct));
        };
        _cancel.Click += async (_, _) =>
        {
            if (SelectedCopy is { } copy)
                await UpdateAsync(manual: true, ct => _desktop.ControlAsync(copy, null, ct));
        };
        _history.Click += async (_, _) =>
        {
            if (SelectedCopy is { } copy)
                await UpdateAsync(manual: true, ct => _desktop.ChangeHistoryAsync(copy, ct));
        };
        detach.Click += (_, _) => Close();
        _timer.Tick += async (_, _) => await UpdateAsync(manual: false);
        page.Loaded += async (_, _) =>
        {
            if (_closed || _timer.IsEnabled) return;
            _timer.Start();
            await UpdateAsync(manual: true);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            DialogHost.HideDialogsOn(page.XamlRoot);
            _lifetime.Cancel();
            _ = DetachAsync();
        };
        ShowSelection();
    }

    private PilotFile? SelectedFile => _state?.Input.Files.ElementAtOrDefault(_input.SelectedIndex);
    private PilotCopy? SelectedCopy => _state?.Copies.ElementAtOrDefault(_copies.SelectedIndex);

    private async Task ReviewMoveAsync()
    {
        if (_closed || _busy || !_connected || _state?.ReviewVerifiedMove(SelectedFile) is not { } selection) return;
        bool StillSelected()
        {
            if (_closed || !_connected) return false;
            if (_state?.ReviewVerifiedMove(SelectedFile) == selection) return true;
            Notice("The selection or engine changed. Refresh and review the file again.");
            return false;
        }

        try
        {
            PilotMoveReview? review = null;
            await UpdateAsync(manual: true, _ =>
            {
                review = _desktop.PrepareVerifiedMove(selection);
                return Task.CompletedTask;
            }, "Could not verify both folders. Check the output drive and refresh.");
            if (review is null || !StillSelected()) return;
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "Move and verify this file?",
                Content = EngineConflictDialog.ReviewContent(
                    "Both folders must already exist. The engine copies and verifies the file, then moves the original " +
                    "from Input into the profile for Undo. This frees no space on the input drive. Keep both folders " +
                    "and the profile together. No existing file will be replaced.",
                    [$"Move from\n{selection.Source}", $"Move to\n{selection.Destination}"]),
                PrimaryButtonText = "Move file",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await DialogHost.ShowIfFreeAsync(dialog) != ContentDialogResult.Primary || !StillSelected()) return;
            _selectLatest = true;
            await UpdateAsync(manual: true, ct => _desktop.StartVerifiedMoveAsync(review, ct),
                "Move not confirmed. Check both folders, the selected file and the output drive, then refresh.");
        }
        catch (Exception)
        {
            if (!_closed) Notice("The move review could not open. Refresh and try again.");
        }
    }

    private async Task UpdateAsync(bool manual, Func<CancellationToken, Task>? command = null, string? failure = null)
    {
        if (_closed || _busy || !manual && (_requests.CurrentCount == 0 || _failures >= 3)) return;
        if (manual) { _busy = true; ShowSelection(); }
        try
        {
            await _requests.WaitAsync(_lifetime.Token);
            try
            {
                var state = await Task.Run(async () =>
                {
                    var token = _lifetime.Token;
                    token.ThrowIfCancellationRequested();
                    if (command is not null) await command(token);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    return await _desktop.RefreshAsync(manual, deadline.Token);
                });
                if (_closed) return;
                _connected = state.EngineId > 0;
                _failures = 0;
                Render(state);
            }
            finally { _requests.Release(); }
        }
        catch (Exception)
        {
            if (_closed) return;
            _connected = false;
            _failures++;
            _connection.Text = "Waiting for a verified engine connection";
            Notice(command is null
                ? "Could not refresh the workspace. Check the engine and select Refresh."
                : failure ?? "The request could not be confirmed. Refresh to check the file and its current state.");
        }
        finally
        {
            if (manual) _busy = false;
            if (!_closed) ShowSelection();
        }
    }

    private void Render(PilotDesktopState next)
    {
        var selected = SelectedFile;
        var copy = SelectedCopy?.Id;
        var previous = _state;
        _rendering = true;
        _state = next;
        if (previous?.Input != next.Input)
        {
            _inputPath.Text = Describe(next.Input);
            _input.ItemsSource = next.Input.Files.Select(f => f.ToString()).ToArray();
            _input.SelectedIndex = Array.FindIndex(next.Input.Files, f => f == selected);
        }
        if (previous?.Output != next.Output)
        {
            _outputPath.Text = Describe(next.Output);
            _output.ItemsSource = next.Output.Files.Select(f => f.ToString()).ToArray();
        }
        if (previous is null || _selectLatest || !previous.Copies.Select(c => (c.Id, c.Status, c.Name))
                .SequenceEqual(next.Copies.Select(c => (c.Id, c.Status, c.Name))))
        {
            _copies.ItemsSource = next.Copies.Select(c => c.ToString()).ToArray();
            var index = _selectLatest ? 0 : Array.FindIndex(next.Copies, c => c.Id == copy);
            _copies.SelectedIndex = next.Copies.Length == 0 ? -1 : Math.Max(0, index);
            _selectLatest = false;
        }
        _connection.Text = next.EngineId == 0 ? "Engine unavailable. Reopen the pilot to reconnect."
            : $"Engine {next.EngineId} connected" + (next.FromBackup ? "   ·   Previous workspace restored" : "");
        Notice(next.LostReply ? "The submit reply was lost. Check the engine status below before starting another transfer." : "");
        _rendering = false;
    }

    private void ShowSelection()
    {
        if (_rendering || _closed) return;
        var ready = !_busy && _connected;
        var file = SelectedFile;
        var copy = SelectedCopy;
        _refresh.IsEnabled = !_busy;
        _start.IsEnabled = ready && _state?.CanStart(file) == true;
        _move.Visibility = _state?.VerifiedMoveDrive is null ? Visibility.Collapsed : Visibility.Visible;
        _move.IsEnabled = ready && _state?.ReviewVerifiedMove(file) is not null;
        if (_state?.VerifiedMoveDrive is { } drive) _move.Content = $"Move and verify on {drive}:…";
        _pause.IsEnabled = ready && copy?.CanPauseOrResume == true;
        _pause.Content = copy?.Pause?.Requested == true ? "Resume" : "Pause";
        _cancel.IsEnabled = ready && copy?.CanControl == true;
        _cancel.Content = copy?.VerifiedMove == true ? "Cancel move" : "Cancel copy";
        _history.Visibility = copy?.History is null ? Visibility.Collapsed : Visibility.Visible;
        _history.IsEnabled = ready && _state is { SafeMode: false, Frozen: false }
            && copy is { UndoEligible: true } or { RedoEligible: true };
        var redo = copy?.History?.State == "undone";
        var move = copy?.Move == true;
        var replace = copy?.Replace == true;
        _history.Content = replace ? (redo ? "Redo replacement" : "Undo replacement")
            : move ? (redo ? "Redo move" : "Undo move") : (redo ? "Redo copy" : "Undo copy");
        AutomationProperties.SetName(_history, (string)_history.Content);
        ToolTipService.SetToolTip(_history, copy?.VerifiedMove == true
            ? (redo ? "Restore the verified output and retain the original in the profile."
                : "Return the original to Input and keep the verified file beside the output for Redo.")
            : replace
            ? (redo ? "Put the verified new copy back in Output and retain the original for Undo."
                : "Restore the retained original to Output and keep the new copy for Redo.")
            : move
            ? (redo ? "Move the verified file back to Output without replacing another file."
                : "Return the verified file to its original Input location without replacing another file.")
            : redo
            ? "Restore the retained file to Output without replacing another file."
            : "Move the verified copy from Output into the pilot profile for Redo.");
        _hint.Text = _state switch
        {
            { SafeMode: true } => "Read-only safe mode. Transfer controls and history updates are off.",
            { Frozen: true } => "The engine has stopped accepting new transfers.",
            { CapacityBlock: "catalogFull" } => "Transfer history is full. Keep this workspace and use a fresh stage if reopening the idle pilot does not free space.",
            { CapacityBlock: "pendingFull" } => "Too many unresolved transfers. Wait for active transfers or review interrupted work, then refresh.",
            { CapacityBlock: not null } => "The engine has reached a transfer limit. Refresh to check availability.",
            { Input.Available: false } or { Output.Available: false } => "A folder is unavailable. Restore it and select Refresh.",
            { Submitting: true } => "The engine is processing your transfer.",
            _ when copy?.VerifiedMove == true => "For move history, keep both folders and the profile. The Output list shows the local workspace only.",
            _ when replace => "Replacement history requires the unchanged input, output and retained file. Keep the profile for review if interrupted.",
            _ when file is null => "Choose one input file. Existing files are never replaced.",
            _ when _move.IsEnabled => "Review both paths before moving. The original stays in the profile for Undo.",
            _ when _state?.CanStart(file) == false => "This file is already present or involved in another transfer.",
            _ => "The copy keeps its original name.",
        };
        _detail.Text = copy is null ? "No transfers to show." : $"{copy.Status}   ·   {copy.Id:N}";
        if (copy?.History?.State == "needsReview") _detail.Text += "   ·   Keep both locations for review";
        else if (replace && copy is { UndoEligible: true } or { RedoEligible: true }) _detail.Text += "   ·   Both versions verified";
        else if (copy?.UndoEligible == true) _detail.Text += "   ·   Original output verified";
        else if (copy?.RedoEligible == true) _detail.Text += move ? "   ·   Original input verified" : "   ·   File retained for Redo";
        else if (copy?.History is not null && _state?.SafeMode == false)
            _detail.Text += copy.History.Version >= 64 ? "   ·   History limit reached" : "   ·   Check the files and refresh";
        _progress.Visibility = copy?.Active == true ? Visibility.Visible : Visibility.Collapsed;
        _progress.IsIndeterminate = copy?.Active == true && copy.Progress is null;
        if (copy?.Progress is { } sample)
        {
            _progress.Value = sample.TotalBytes == 0 ? 0 : 100d * sample.BytesTransferred / sample.TotalBytes;
            _detail.Text = $"{copy.Status}   ·   {TransferProgressFormatter.FormatBytes((ulong)sample.BytesTransferred)}" +
                $" of {TransferProgressFormatter.FormatBytes((ulong)sample.TotalBytes)}";
        }
        if (copy is { CanControl: true, CanPauseOrResume: false })
            _detail.Text += "   ·   Pause limit reached. You can still cancel.";
    }

    private void Notice(string text)
    {
        _notice.Text = text;
        _notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task DetachAsync()
    {
        await _requests.WaitAsync().ConfigureAwait(false);
        try { await _desktop.DisposeAsync().ConfigureAwait(false); }
        finally { _requests.Release(); _lifetime.Dispose(); }
    }

    private static string Describe(PilotFolder folder) => folder.Path + (folder switch
    {
        { Available: false } => "   ·   Unavailable",
        { Limited: true } => "   ·   First 256 entries",
        _ => $"   ·   {folder.Files.Length} files",
    });

    private static FrameworkElement Folder(string title, TextBlock path, ListView files)
    {
        path.IsTextSelectionEnabled = true;
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(Text(title, 17, true));
        stack.Children.Add(path);
        stack.Children.Add(files);
        var panel = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = stack };
        if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var brush))
            panel.Background = brush as Brush;
        return panel;
    }

    private static Grid Pair(FrameworkElement first, FrameworkElement second, bool equal = false)
    {
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = equal ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Grid.SetColumn(second, 1);
        row.Children.Add(first);
        row.Children.Add(second);
        return row;
    }

    private static TextBlock Text(string value, double size = 14, bool heading = false) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = heading ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    private static Button ActionButton(string text, string id)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, "Pilot." + id);
        return button;
    }

    private static ListView List(string label, string id)
    {
        var list = new ListView { Height = 174, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetAutomationId(list, "Pilot." + id);
        AutomationProperties.SetName(list, label);
        return list;
    }
}
