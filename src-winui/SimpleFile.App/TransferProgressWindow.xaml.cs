using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;

namespace SimpleFile.App;

public sealed partial class TransferProgressWindow : Window
{
    private readonly TransferActivity _activity = new();
    private readonly System.Diagnostics.Stopwatch _elapsed = System.Diagnostics.Stopwatch.StartNew();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _meter;
    private bool _settingDrive;
    private bool _detailsUpdatePending;

    private readonly HashSet<string> _expandedOperationIds = new(StringComparer.Ordinal);
    private TransferManagerViewModel? _manager;
    private ISettingsBackend? _settings;
    private Window? _mainWindow;

    // True from a click on Transfer defaults or a task's Options until its dialog is closed and its change saved.
    private bool _optionsRequested;
    private bool _savingReport;

    // True while the notice says that the options wait behind a dialog of another window.
    private bool _noticeIsAboutADialog;
    private bool _syncingContainer;

    public TransferProgressWindow()
    {
        InitializeComponent();
        // Escape closes the window; transfers keep running in the background.
        SecondaryWindowChrome.Apply(this, "Transfers", 800, 620, mica: false, cancel: () => CloseRequested?.Invoke());

        // Taken while the window is open: a closed window's root may be gone.
        Root.Loaded += (_, _) => _xamlRoot ??= Root.XamlRoot;
        Activated += OnWindowActivated;
        Closed += (_, _) =>
        {
            IsClosed = true;
            // WinUI may never complete the ShowAsync of a dialog whose window closed, and the dialog would hold
            // DialogHost's app-wide gate: no dialog in the app would open again.
            DialogHost.HideDialogsOn(_xamlRoot ?? Root.XamlRoot);
            DetachManager();
        };
    }

    private XamlRoot? _xamlRoot;

    public bool IsClosed { get; private set; }

    public event Action<TransferOperationViewModel>? CancelRequested;
    public event Action<TransferOperationViewModel>? PauseRequested;
    public event Action<TransferOperationViewModel>? RemoveRequested;
    public event Action<TransferOperationViewModel>? RetryRequested;
    public event Action? ClearCompletedRequested;
    public event Action? CloseRequested;
    public event Action? UnfinishedRequested;

    private async void OnSaveTransferReport(object sender, RoutedEventArgs args)
    {
        if (_engineProgressOnly || _savingReport || IsClosed || sender is not Button { Tag: TransferOperationViewModel { CanExportReport: true } row } button) return;
        _savingReport = true;
        try
        {
            button.IsHitTestVisible = false;
            var picker = new Windows.Storage.Pickers.FolderPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
            };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is not { } folder || IsClosed) return;
            var path = await row.SaveReportAsync(folder.Path);
            var note = row.SyncResults is { Omitted: > 0 } sync ? $" {sync.Omitted:N0} items have counts only."
                : row.Evidence?.Summarized == true ? " Some large passes include counts only." : "";
            if (!IsClosed) ShowNotice($"Saved {path}.{note}", note.Length > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception error)
        {
            if (!IsClosed) ShowNotice($"Could not save the report. {error.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _savingReport = false;
            if (!IsClosed) button.IsHitTestVisible = true;
        }
    }

    private async void OnReviewTransferResults(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: TransferOperationViewModel { CanReviewResults: true } row } button
            || IsClosed || Root.XamlRoot is not { } root) return;
        try
        {
            button.IsEnabled = false;
            HideNotice();
            var dialog = row.SyncResults is { } sync ? new FileActionResultsDialog(root, sync)
                : new FileActionResultsDialog(root, row.Evidence!.Review(row.Move));
            if (await DialogHost.ShowIfFreeAsync(dialog) is null
                && !IsClosed && DialogHost.TryGetCurrent(out var other) && !ReferenceEquals(other.Root, root))
            {
                var title = string.IsNullOrWhiteSpace(other.Title) ? "the dialog in the other window" : $"“{other.Title.Trim()}”";
                ShowOptionsNotice(new TransferOptionsNotice($"Close {title}, then choose Review results again.", other));
            }
        }
        catch (Exception error)
        {
            if (!IsClosed) ShowNotice($"Could not display the results. {error.Message}", InfoBarSeverity.Error);
        }
        finally { if (!IsClosed) button.IsEnabled = true; }
    }

    private void OnUnfinished(object sender, RoutedEventArgs e) => UnfinishedRequested?.Invoke();

    private bool _engineProgressOnly;

    internal void ShowEngineProgressOnly()
    {
        _engineProgressOnly = true;
        UnfinishedButton.Visibility = DefaultsButton.Visibility = Visibility.Collapsed;
    }

    /// <param name="manager">The transfers the window lists.</param>
    /// <param name="settings">Where the transfer options are read and saved; without it the options do not open.</param>
    /// <param name="mainWindow">
    /// The main window, where the questions of a transfer are asked: it is brought to the front when the options are
    /// asked for while one of them waits for an answer.
    /// </param>
    public void Start(TransferManagerViewModel manager, ISettingsBackend? settings = null, Window? mainWindow = null)
    {
        _settings = settings;
        _mainWindow = mainWindow;
        if (!ReferenceEquals(_manager, manager))
        {
            DetachManager();
            _expandedOperationIds.Clear();
            _manager = manager;
            _manager.Operations.CollectionChanged += OnOperationsCollectionChanged;
        }

        Root.DataContext = manager;
        TransferList.ItemsSource = manager.Operations;
        if (_meter is null)
        {
            _meter = DispatcherQueue.CreateTimer();
            _meter.Interval = TimeSpan.FromMilliseconds(500);
            _meter.Tick += (timer, _) =>
            {
                UpdateActivity();
                if (_manager is { ActiveCount: 0, QueuedCount: 0 } && !_activity.NeedsSamples)
                    timer.Stop();
            };
        }
        if (!_meter.IsRunning) _meter.Start();
        UpdateActivity();
        UpdateDetailsHeights();
    }

    private async void OnDefaultsClicked(object sender, RoutedEventArgs e)
    {
        // One request for the options at a time: a click while one is being answered does not start a second.
        if (_settings is not { } settings || _optionsRequested)
        {
            return;
        }

        _optionsRequested = true;
        try
        {
            if (CanOpenOptions(forOneTask: false, out var root))
            {
                await TransferOptionsDialog.ShowAsync(
                    root, settings, tasksWithOwnOptions: TasksWithOwnOptions(), notice: ShowOptionsNotice);
            }
        }
        catch (Exception error)
        {
            // An async void handler that throws would end the app. It is said in the window, not in a dialog.
            ShowNotice(TransferOptionsText.NotShown(error.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _optionsRequested = false;
        }
    }

    private async void OnTaskOptionsClicked(object sender, RoutedEventArgs e)
    {
        // A plugin or archive-engine row never reads transfer.overrides.v1: its settings live in its plugin.
        if (_settings is not { } settings
            || sender is not Button { Tag: TransferOperationViewModel { IsExternal: false } operation }
            || _optionsRequested)
        {
            return;
        }

        _optionsRequested = true;
        try
        {
            if (CanOpenOptions(forOneTask: true, out var root))
            {
                await TransferOptionsDialog.ShowAsync(root, settings, operation, notice: ShowOptionsNotice);
            }
        }
        catch (Exception error)
        {
            ShowNotice(TransferOptionsText.NotShown(error.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _optionsRequested = false;
        }
    }

    /// <summary>
    /// True when the transfer options can open now, with the root to show them on. The notice of an earlier
    /// request goes away. While a dialog is open or waits to open in another window, the options would wait unseen
    /// behind it: the window says which question is waiting, that window comes to the front, and nothing opens.
    /// </summary>
    private bool CanOpenOptions(bool forOneTask, [NotNullWhen(true)] out XamlRoot? root)
    {
        HideNotice();
        root = _xamlRoot ?? Root.XamlRoot;
        if (root is null)
        {
            return false;
        }

        if (!DialogHost.TryGetCurrent(out var other))
        {
            return true;
        }

        // A dialog on this window itself covers these buttons; there is nothing to say about another window.
        if (!ReferenceEquals(other.Root, root))
        {
            ShowOptionsNotice(new TransferOptionsNotice(
                TransferOptionsText.WaitsBehindAnotherDialog(other.Title, forOneTask), other));
        }

        return false;
    }

    /// <summary>The unfinished tasks that have options of their own, which the defaults do not reach.</summary>
    private int TasksWithOwnOptions() =>
        _manager?.Operations.Count(operation => !operation.IsTerminal && operation.PolicyOverride is not null) ?? 0;

    /// <summary>
    /// Says in the window what the transfer options could not do. When they wait behind a dialog of another
    /// window, that window is brought to the front, so that its question is what the user sees next.
    /// </summary>
    private void ShowOptionsNotice(TransferOptionsNotice notice)
    {
        ShowNotice(notice.Message, notice.WaitsBehind is null ? InfoBarSeverity.Error : InfoBarSeverity.Informational);
        _noticeIsAboutADialog = notice.WaitsBehind is not null;
        if (notice.WaitsBehind is { Root: { } root }
            && SecondaryWindowChrome.WindowFor(root, _mainWindow) is { } window
            && !ReferenceEquals(window, this))
        {
            SecondaryWindowChrome.BringToFront(window);
        }
    }

    /// <summary>Shows <paramref name="message"/> in the notice above the window's buttons, until it is dismissed.</summary>
    private void ShowNotice(string message, InfoBarSeverity severity)
    {
        if (IsClosed)
        {
            return;
        }

        try
        {
            _noticeIsAboutADialog = false;
            NoticeBar.Severity = severity;
            NoticeBar.Message = message;
            NoticeBar.Visibility = Visibility.Visible;
            NoticeBar.IsOpen = true;
        }
        catch (Exception)
        {
            // The window is closing: there is no one left to tell.
        }
    }

    // The user comes back from the window whose question the options waited behind: once no dialog is open or
    // waiting any more, the notice that says so is no longer true. A notice of a failure stays until dismissed.
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_noticeIsAboutADialog
            && args.WindowActivationState != WindowActivationState.Deactivated
            && !IsClosed
            && !DialogHost.TryGetCurrent(out _))
        {
            HideNotice();
        }
    }

    private void HideNotice()
    {
        _noticeIsAboutADialog = false;
        NoticeBar.IsOpen = false;
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    // Dismissed, or closed by HideNotice: a closed notice takes no room above the buttons.
    private void OnNoticeClosed(InfoBar sender, InfoBarClosedEventArgs args) => sender.Visibility = Visibility.Collapsed;

    private void OnActivePathClick(object sender, RoutedEventArgs e) => ShowPathMenu((Button)sender, null);

    private void OnActivePathContext(UIElement sender, ContextRequestedEventArgs e)
    {
        ShowPathMenu((Button)sender, e.TryGetPosition(sender, out var point) ? point : null);
        e.Handled = true;
    }

    private void OnActivePathKeyDown(object sender, KeyRoutedEventArgs e)
    {
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        if (e.Key != VirtualKey.C || !Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.Shift)
            || sender is not Button { Tag: string { Length: > 0 } path }) return;
        e.Handled = true;
        CopyPath(path);
    }

    private void ShowPathMenu(Button line, Windows.Foundation.Point? point)
    {
        // A transfer can move to its next file while the menu is open.
        // Keep the exact path that was on the focused row at invocation.
        if (line.Tag is not string { Length: > 0 } path) return;
        var copy = new MenuFlyoutItem { Text = "Copy path", Tag = path, KeyboardAcceleratorTextOverride = "Ctrl+C" };
        copy.Click += (_, _) => CopyPath(path);
        var menu = new MenuFlyout();
        menu.Items.Add(copy);
        if (point is { } location) menu.ShowAt(line, new FlyoutShowOptions { Position = location });
        else menu.ShowAt(line);
    }

    private void CopyPath(string path)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(path);
            Clipboard.SetContent(package);
        }
        catch (Exception error)
        {
            ShowNotice($"Could not copy the path. {error.Message}", InfoBarSeverity.Error);
        }
    }

    private void OnPauseOperationClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferOperationViewModel operation })
        {
            PauseRequested?.Invoke(operation);
        }
    }

    private void OnCancelOperationClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferOperationViewModel operation })
        {
            CancelRequested?.Invoke(operation);
        }
    }

    private void OnRetryOperationClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferOperationViewModel operation })
        {
            RetryRequested?.Invoke(operation);
        }
    }

    private void OnRemoveOperationClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferOperationViewModel operation })
        {
            RemoveRequested?.Invoke(operation);
        }
    }

    private void OnClearCompletedClicked(object sender, RoutedEventArgs e)
    {
        ClearCompletedRequested?.Invoke();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke();
    }

    private void DetachManager()
    {
        _meter?.Stop();
        if (_manager is not null)
        {
            _manager.Operations.CollectionChanged -= OnOperationsCollectionChanged;
            _manager = null;
        }
    }

    private void OnOperationsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
            _expandedOperationIds.Clear();
        if (e.Action != NotifyCollectionChangedAction.Move)
        {
            if (_expandedOperationIds.Count > 0 && e.OldItems is { } removed)
                foreach (TransferOperationViewModel row in removed) _expandedOperationIds.Remove(row.Id);
            if (e.NewItems is { } added)
            {
                var now = _elapsed.Elapsed.TotalSeconds;
                foreach (TransferOperationViewModel row in added) _activity.ObserveAdded(now, row);
                if (_meter is { IsRunning: false }) _meter.Start();
            }
        }
        ScheduleDetailsUpdate();
    }

    private void UpdateActivity()
    {
        if (_manager is null || IsClosed) return;
        _activity.Sample(_elapsed.Elapsed.TotalSeconds, _manager.Operations);
        var drives = _activity.Drives;
        if (drives.Count == 0) return;
        var selected = ActivityDrive.SelectedItem as TransferDriveActivity;
        if (!ActivityDrive.Items.OfType<TransferDriveActivity>().Select(d => (d.Id, d.Label))
            .SequenceEqual(drives.Select(d => (d.Id, d.Label))))
        {
            _settingDrive = true;
            ActivityDrive.ItemsSource = drives;
            ActivityDrive.SelectedItem = drives.FirstOrDefault(d => d.Id == selected?.Id) ?? drives[0];
            _settingDrive = false;
        }
        DrawActivity();
    }

    private void OnActivityDriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingDrive) DrawActivity();
    }

    private void OnChartSizeChanged(object sender, SizeChangedEventArgs e) => DrawActivity();

    private void DrawActivity()
    {
        if (RateChart is not { ActualWidth: > 0 } || ActivityDrive.SelectedItem is not TransferDriveActivity selected) return;
        var drive = _activity.Drives.FirstOrDefault(d => d.Id == selected.Id);
        if (drive is null) return;
        var points = _activity.Series(drive.Id);
        if (points.Count == 0) return;
        string Rate(double value) => EntryPresentation.FormatFileSize((ulong)Math.Max(0, value)) + "/s";
        var peak = points.Max(point => point.BytesPerSecond);
        var now = Rate(points[^1].BytesPerSecond);
        ActivityRate.Text = $"Speed  {now}";
        ActivityPeak.Text = $"Peak {Rate(peak)}  ·  60 s";
        DriveCounts.Text = $"{drive.Running:N0} active · {drive.Paused:N0} paused · {drive.Queued:N0} queued";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RateChart, $"{drive.Label}. {now}. Peak {Rate(peak)} over 60 seconds.");
        var line = new PointCollection();
        var area = new PointCollection();
        var width = Math.Max(1, RateChart.ActualWidth - 2);
        var height = Math.Max(1, RateChart.ActualHeight - 2);
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            // Two endpoints draw a flat interval exactly. Avoid sending
            // every intervening sample through both XAML collections.
            if (i > 0 && i + 1 < points.Count
                && points[i - 1].BytesPerSecond == p.BytesPerSecond
                && points[i + 1].BytesPerSecond == p.BytesPerSecond) continue;
            var x = 1 + width * (1 - p.SecondsAgo / TransferActivity.Seconds);
            var y = 1 + height * (1 - p.BytesPerSecond / Math.Max(1, peak));
            if (area.Count == 0) area.Add(new Windows.Foundation.Point(x, height + 1));
            line.Add(new Windows.Foundation.Point(x, y));
            area.Add(new Windows.Foundation.Point(x, y));
        }
        area.Add(new Windows.Foundation.Point(width + 1, height + 1));
        RateLine.Points = line;
        RateArea.Points = area;
    }

    private void OnTransferContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem container
            || !TryGetDetailsElements(container, out var expander, out _, out var scrollViewer))
        {
            return;
        }

        if (args.InRecycleQueue)
        {
            _syncingContainer = true;
            try
            {
                expander.IsExpanded = false;
                scrollViewer.Height = double.NaN;
            }
            finally
            {
                _syncingContainer = false;
            }

            return;
        }

        if (args.Item is TransferOperationViewModel operation)
        {
            var shouldExpand = _expandedOperationIds.Contains(operation.Id);
            if (expander.IsExpanded != shouldExpand)
            {
                _syncingContainer = true;
                try
                {
                    expander.IsExpanded = shouldExpand;
                }
                finally
                {
                    _syncingContainer = false;
                }
            }

            if (!shouldExpand)
            {
                scrollViewer.Height = double.NaN;
            }
        }
    }

    private void OnDetailsExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (!_syncingContainer && sender.DataContext is TransferOperationViewModel operation)
        {
            _expandedOperationIds.Add(operation.Id);
        }

        UpdateDetailsHeights();
        ScheduleDetailsUpdate();
    }

    private void OnDetailsExpanderCollapsed(Expander sender, ExpanderCollapsedEventArgs args)
    {
        if (!_syncingContainer && sender.DataContext is TransferOperationViewModel operation)
        {
            _expandedOperationIds.Remove(operation.Id);
        }

        if (TryGetScrollViewer(sender) is { } scrollViewer)
        {
            scrollViewer.Height = double.NaN;
        }

        UpdateDetailsHeights();
        ScheduleDetailsUpdate();
    }

    private void OnTransferListSizeChanged(object sender, SizeChangedEventArgs e) => UpdateDetailsHeights();

    private void OnTransferCardSizeChanged(object sender, SizeChangedEventArgs e) => UpdateDetailsHeights();

    private void OnDetailsExpanderSizeChanged(object sender, SizeChangedEventArgs e) => UpdateDetailsHeights();

    private void ScheduleDetailsUpdate()
    {
        if (_detailsUpdatePending || IsClosed || _expandedOperationIds.Count == 0) return;
        _detailsUpdatePending = DispatcherQueue.TryEnqueue(() =>
        {
            _detailsUpdatePending = false;
            UpdateDetailsHeights();
        });
    }

    private void UpdateDetailsHeights()
    {
        if (IsClosed || _expandedOperationIds.Count == 0)
        {
            return;
        }

        var viewportHeight = TransferList.ActualHeight - TransferList.Padding.Top - TransferList.Padding.Bottom;
        if (!double.IsFinite(viewportHeight) || viewportHeight <= 0)
        {
            return;
        }

        var itemCount = TransferList.Items.Count;
        if (itemCount == 0)
        {
            return;
        }

        var expandedScrollViewers = new List<ScrollViewer>();
        var expandedChromeHeights = new List<double>();
        var collapsedRowHeights = new List<double>();
        // Only realized cards can contribute measured heights. Keep the
        // normal reserve for siblings outside the virtualized panel cache.
        var first = 0;
        var last = itemCount - 1;
        if (TransferList.ItemsPanelRoot is ItemsStackPanel panel
            && panel.FirstCacheIndex >= 0 && panel.LastCacheIndex >= panel.FirstCacheIndex)
        {
            first = panel.FirstCacheIndex;
            last = Math.Min(last, panel.LastCacheIndex);
        }
        var hasUnrealized = first > 0 || last + 1 < itemCount;

        for (var index = first; index <= last; index++)
        {
            if (TransferList.ContainerFromIndex(index) is not ListViewItem container)
            {
                hasUnrealized = true;
                continue;
            }

            if (container.ActualHeight <= 0
                || !TryGetDetailsElements(container, out var expander, out var contentGrid, out var scrollViewer))
            {
                continue;
            }

            var outerHeight = container.ActualHeight + container.Margin.Top + container.Margin.Bottom;
            if (expander.IsExpanded)
            {
                if (!IsDetailsArranged(expander, contentGrid))
                {
                    // Wait for the newly expanding card's arrange pass so already-open rows do not jump.
                    return;
                }

                var chromeHeight = outerHeight - scrollViewer.ActualHeight;
                if (chromeHeight <= 0)
                {
                    return;
                }

                expandedScrollViewers.Add(scrollViewer);
                expandedChromeHeights.Add(chromeHeight);
            }
            else
            {
                collapsedRowHeights.Add(outerHeight);
            }
        }

        if (expandedScrollViewers.Count == 0)
        {
            return;
        }

        if (hasUnrealized)
        {
            collapsedRowHeights.Add(TransferWindowLayout.CollapsedSiblingReserveCap);
        }

        var targetHeight = TransferWindowLayout.DetailsScrollHeight(
            viewportHeight,
            expandedChromeHeights,
            collapsedRowHeights);
        if (double.IsNaN(targetHeight))
        {
            return;
        }

        foreach (var scrollViewer in expandedScrollViewers)
        {
            if (!TransferWindowLayout.HeightMatches(scrollViewer.Height, targetHeight))
            {
                scrollViewer.Height = targetHeight;
            }
        }
    }

    private static bool TryGetDetailsElements(
        ListViewItem container,
        [NotNullWhen(true)] out Expander? expander,
        [NotNullWhen(true)] out Grid? contentGrid,
        [NotNullWhen(true)] out ScrollViewer? scrollViewer)
    {
        expander = null;
        contentGrid = null;
        scrollViewer = null;

        if (container.ContentTemplateRoot is not Border { Child: Grid cardGrid })
        {
            return false;
        }

        foreach (var child in cardGrid.Children)
        {
            if (child is Expander foundExpander)
            {
                expander = foundExpander;
                break;
            }
        }

        if (expander?.Content is not Grid foundContentGrid)
        {
            expander = null;
            return false;
        }

        contentGrid = foundContentGrid;
        scrollViewer = TryGetScrollViewer(expander);
        if (scrollViewer is null)
        {
            expander = null;
            contentGrid = null;
            return false;
        }

        return true;
    }

    private static ScrollViewer? TryGetScrollViewer(Expander expander)
    {
        if (expander.Content is not Grid contentGrid)
        {
            return null;
        }

        foreach (var child in contentGrid.Children)
        {
            if (child is ScrollViewer foundScrollViewer)
            {
                return foundScrollViewer;
            }
        }

        return null;
    }

    private static bool IsDetailsArranged(Expander expander, Grid contentGrid)
    {
        if (contentGrid.ActualHeight <= 0 || expander.ActualHeight <= contentGrid.ActualHeight)
        {
            return false;
        }

        DependencyObject? current = contentGrid;
        while (current is not null && !ReferenceEquals(current, expander))
        {
            if (current is UIElement { Visibility: Visibility.Collapsed }
                || current is FrameworkElement { ActualHeight: <= 0 })
            {
                return false;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return ReferenceEquals(current, expander);
    }
}
