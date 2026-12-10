using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace SimpleFile.App;

public sealed partial class MainWindow : Window
{
    private const int WorkspaceSyncCoalesceMilliseconds = 75;
    /// <summary>How long after the last scroll or row change the rows on screen are reported for their lazy columns.</summary>
    private const int ViewportReportDelayMilliseconds = 120;

    private BackendSession? _backend;
    private ExplorerWorkspace? _workspace;
    private readonly PreviewPresenter _previewPresenter;
    private readonly FileOperationDialogService _fileOperationDialogs;
    private int _backendReconnectToken;
    private SearchViewModel? _search;
    private TransferManagerViewModel? _transfer;
    private ToolbarViewModel? _toolbar;
    private bool _quickAccessCollapsed;
    private bool _myPcCollapsed;
    private bool _tagsCollapsed;
    private bool _editingPrimaryPath;
    private bool _editingSecondaryPath;
    private bool _reconnectDialogOpen;
    private CancellationTokenSource? _networkReconnectCts;
    private bool _dividerDragging;
    private bool _dividerMoved;
    private bool _applyingToolbarOverflow;
    private readonly HashSet<string> _primaryToolbarOverflow = new(StringComparer.Ordinal);
    private IDisposable? _fileChangeSubscription;
    private string? _watchTargetPath;
    private string? _watchedPath;

    // How many watch requests the service has answered with success: the UI smoke waits on it before it changes
    // a folder from outside.
    private int _watchesEstablished;
    private readonly SemaphoreSlim _watchGate = new(1, 1);
    private readonly SemaphoreSlim _transferPromptGate = new(1, 1);
    private int _watchRequestToken;
    private TransferProgressWindow? _transferProgressWindow;
    private CancellationTokenSource? _archiveCts;
    private readonly UtilityOperationRegistry _utilityOperations = new();
    private bool _applyingWorkspace;
    private int _folderRefreshToken;
    private CancellationTokenSource? _folderRefreshCts;
    private string? _primaryColumnHeaderKey;
    private string? _secondaryColumnHeaderKey;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _paneSizeColumnRefreshTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _workspaceSyncTimer;
    private bool _workspaceSyncPending;
    private bool _workspaceSyncTimerRunning;
    private CancellationTokenSource? _startupNavigationCts;
    private readonly Dictionary<int, Style> _tileItemStyles = new();
    private ElementTheme? _appliedTheme;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _viewportReportTimer;
    private LazyColumnFillStatus? _shownLazyColumnFill;
    private bool _acceptingPathSuggestion;
    private int _pathLostFocusToken;
    private Flyout? _pathSuggestFlyout;
    private ListView? _pathSuggestList;

    // The box the suggestion list is open under (a pane's path box or the omnibar), and its lines.
    private TextBox? _suggestBox;
    private IReadOnlyList<OmnibarSuggestion> _suggestions = [];
    private bool _suggestionsOpen;

    public ObservableCollection<FileRow> PrimaryFiles { get; } = [];
    public ObservableCollection<FileRow> SecondaryFiles { get; } = [];
    public ObservableCollection<DriveRow> Drives { get; } = [];
    public ObservableCollection<QuickAccessRow> QuickAccess { get; } = [];

    public MainWindow()
    {
        try
        {
            InitializeComponent();
        }
        catch (Exception exception)
        {
            App.LogCrash("MainWindow.InitializeComponent", exception);
            throw;
        }

        AttachControlEvents();
        InitializePaneContextBars();
        InitializePreviewLayout();
        ApplyKeyboardShortcuts();

        _previewPresenter = new PreviewPresenter(
            () => _workspace,
            () => ActiveSelectedRow,
            () => ActiveSelectedRows,
            () => Content.XamlRoot,
            BeginUtilityOperation,
            FinishUtilityOperation,
            ShowOpenWithChooserAsync,
            ShowMessage,
            PreviewTitle,
            PreviewSubtitle,
            PreviewOpenButton,
            PreviewOpenWithButton,
            PreviewRevealButton,
            PreviewCompareButton,
            PreviewChecksumButton,
            PreviewMoreActionsButton,
            PreviewCompareMenuItem,
            PreviewChecksumMenuItem,
            PreviewOptionsPanel,
            PreviewRenderHtmlCheckBox,
            PreviewVideoPlaybackCheckBox,
            PreviewIconPanel,
            PreviewIconImage,
            PreviewIconLabel,
            PreviewImage,
            PreviewPdfWebView,
            PreviewMediaPlayer,
            PreviewVideoFrameControls,
            PreviewVideoFrameImage,
            PreviewVideoFramePresets,
            PreviewTextBox,
            PreviewEmptyText,
            PreviewMetadataRows,
            PreviewChecksumText);
            _fileOperationDialogs = new FileOperationDialogService(
            () => _workspace,
            () => Content.XamlRoot,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            () => ActiveSelectedRow,
            GetSelectedEntries,
            () => SelectedPaths,
            BeginUtilityOperation,
            FinishUtilityOperation,
            BeginArchiveOperation,
            FinishArchiveOperation,
            PickFolderAsync,
            PickFileAsync,
            RunUiActionAsync,
            ShowMessage,
            QueuePreview,
            ToFileRow,
            RefreshView,
            ApplyTheme,
            ApplyKeyboardShortcuts,
            ApplySettingsCommandSurfaceLayout,
            ClearRecentHistoryAsync,
            action => DispatcherQueue.TryEnqueue(() => action()),
            () => _plugins,
            EnqueueArchiveTransfer);
        _fileOperationDialogs.MoveToFolderAsync = async (paths, destination) => await TransferWithConflictAsync(paths, destination, move: true);
        _fileOperationDialogs.ApplyFileListChoices = ApplyFileListChoices;
        _fileOperationDialogs.StartedWithoutPlugins = StartedWithoutPlugins;
        _fileOperationDialogs.RestartWithoutPlugins = RestartWithoutPlugins;

        RootGrid.ActualThemeChanged += OnRootActualThemeChanged;
        Title = StartedWithoutPlugins ? "SumaFile (started without plugins)" : "SumaFile";
        AppIcon.ApplyTo(this);
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ApplyCaptionButtonColors(ElementTheme.Default);
        SecondaryWindowChrome.Resize(this, 1280, 840);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
        }

        RestoreWindowPlacement();

        PrimaryFileList.ItemsSource = PrimaryFiles;
        SecondaryFileList.ItemsSource = SecondaryFiles;
        PrimaryDetailsFileList.ItemsSource = PrimaryFiles;
        SecondaryDetailsFileList.ItemsSource = SecondaryFiles;
        AttachPaneActivationHandlers();
        AttachPaneGestureHandlers();
        // Before the box itself: a single-line box uses Up and Down, and Tab would leave it.
        foreach (var box in new[] { OmnibarInput, PrimaryPathInput, SecondaryPathInput })
        {
            box.PreviewKeyDown += OnSuggestBoxPreviewKeyDown;
        }
        DriveList.ItemsSource = Drives;
        QuickAccessList.ItemsSource = QuickAccess;
        Closed += OnClosed;
        Activated += OnActivated;
    }

    private async void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnActivated;
        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        var timer = new StartupTimer("MainWindow.Connect");
        timer.Mark("begin");
        // On the thread pool while the file service starts: reads and judges every plugin (manifests, bundled.json, the
        // approvals file, signatures), so the plugins-* span below (spec §5.2's 50 ms budget) reads and hashes nothing.
        var pluginScan = PreparePluginScan();
        // Carry-over (h): while the file service starts, the UI thread is idle; warm the first-use JIT of the
        // contribution render so the plugins-* span below does not pay it. Normal priority, queued before the first
        // await, so it runs before the backend-started continuation: at Low priority it only ran after ready (measured
        // in the phase 4 Task 4 report), when it can no longer help.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => WarmPluginRendering());
        try
        {
            SetStatusText("Starting SumaFile's file service...");
            var backend = new BackendSession();
            backend.Disconnected += OnBackendDisconnected;
            _backend = backend;
            await backend.StartAsync();
            timer.Mark("backend-started", backend.ServicePath);
            var client = backend.Client
                ?? throw new InvalidOperationException("SumaFile's file service started without an active client.");
            var journal = OperationJournal.CreateDefault();
#if DEBUG
            if (UiSmokeRoot() is { } smokeRoot)
                journal = new OperationJournal(System.IO.Path.Combine(smokeRoot, "operations.jsonl"));
#endif
            var fileOps = new FileOperationService(client, journal);
            await InitializePluginsAsync(fileOps, timer, pluginScan);
            _workspace = new ExplorerWorkspace(_backend, fileOps);
            AppServices.Configure(_workspace);
            _search = AppServices.GetRequired<SearchViewModel>();
            _transfer = AppServices.GetRequired<TransferManagerViewModel>();
            _toolbar = AppServices.GetRequired<ToolbarViewModel>();
            AttachViewModels();
            FileListThumbnailHost.Configure(LoadFileListImageThumbnailAsync, LoadFileListVideoThumbnailAsync);
            ColumnLayoutHost.Attach(_workspace.PrimaryColumns, _workspace.SecondaryColumns);
            ConfigureLazyColumns(_workspace);
            _workspace.Changed += OnWorkspaceChanged;
            _fileChangeSubscription = client.On<FileChangeEvent>(Protocol.FileChangeEvent, OnFileChange);
            await _workspace.InitializeAsync(deferInitialNavigation: true);
            timer.Mark("workspace-initialized");
            OnPluginWorkspaceInitialized();
            // Not awaited: startup must not wait on the service for this. Engines that register later raise
            // Changed, which refreshes again.
            _ = RefreshArchiveCapabilitiesAsync();
            ApplyKeyboardShortcuts();
            await LoadOpenWithPreferencesAsync(fileOps, CancellationToken.None);
            timer.Mark("open-with-preferences");
            PresentFileListChoices(_workspace.Settings);
            ApplyTheme(_workspace.Settings.Theme);
            SyncSidebarCollapseStateFromSettings();
            ApplyPreviewVisibility();
            ApplyColumnWidths();
            SyncFromWorkspace();
            timer.Mark("first-sync");
            timer.Mark("ready");
            // Startup is ready: plugin sidebar sections may now load their bodies, at low priority (like the
            // consent prompts). Before the smoke check, so the UI smoke runs with the same rule.
            QueuePluginSectionActivation();
#if DEBUG
            if (await RunUiSmokeIfRequestedAsync()) return;
#endif
            QueueDeferredStartupNavigation(_workspace);
        }
        catch (Exception exception)
        {
            timer.Mark("failed", exception.Message);
            await CleanupSessionAsync(saveWorkspace: false, unwatchDirectory: true);
#if DEBUG
            if (UiSmokeRoot() is { } smokeRoot)
            {
                await File.WriteAllTextAsync(System.IO.Path.Combine(smokeRoot, "report.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { passed = false, failure = exception.ToString() }));
                Close();
                return;
            }
#endif
            ShowMessage(
                "Could not start or reach SumaFile's file service.",
                exception.Message
                    + Environment.NewLine
                    + Environment.NewLine
                    + "Build the service first:"
                    + Environment.NewLine
                    + "  cargo build -p simplefile-service"
                    + Environment.NewLine
                    + "or set SIMPLEFILE_SERVICE_PATH to simplefile-service.exe.",
                InfoBarSeverity.Error);
        }
    }

    private void QueueDeferredStartupNavigation(ExplorerWorkspace workspace)
    {
        CancelStartupNavigation();
        var cts = new CancellationTokenSource();
        _startupNavigationCts = cts;
        _ = RunDeferredStartupNavigationAsync(workspace, cts);
        QueuePluginConsentPrompts();
    }

    private async Task RunDeferredStartupNavigationAsync(ExplorerWorkspace workspace, CancellationTokenSource cts)
    {
        var cancelled = false;
        try
        {
            var cancellationToken = cts.Token;
            await Task.Run(
                    async () => await workspace.RunDeferredStartupNavigationAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The window is closing, or the session is being replaced.
            cancelled = true;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_workspace, workspace))
            {
                DispatcherQueue.TryEnqueue(() => SetStatusText(exception.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_startupNavigationCts, cts))
            {
                _startupNavigationCts = null;
            }

            cts.Dispose();
        }

        // The first folder is shown (or could not be): start-up is over, and nothing waits on this.
        if (!cancelled)
        {
            await ReportInterruptedTransfersAsync(workspace).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks the file service to clean up what a transfer that was cut short (by a crash, a kill or a power
    /// cut) left in its destination folders, and says in the message bar what it did, or could not do. Nothing
    /// is shown when there was nothing to say. The service does the work once in its life, so a second window
    /// says nothing.
    /// </summary>
    private async Task ReportInterruptedTransfersAsync(ExplorerWorkspace workspace)
    {
        try
        {
            var fileOps = workspace.FileOps;
            if (fileOps is null)
            {
                return;
            }

            // Off the UI thread: the service may be waking a drive.
            var result = await Task.Run(() => fileOps.RecoverInterruptedTransfersAsync(CancellationToken.None))
                .ConfigureAwait(false);
            var text = InterruptedTransfersText.Message(result);
            if (text is null)
            {
                return;
            }

            var severity = InterruptedTransfersText.IsWarning(result)
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Informational;
            // Shown whatever the window shows by now: the service says this once in its life, and the message
            // is about the transfers, not about this workspace.
            var continuations = InterruptedTransfersText.Continuations(result);
            DispatcherQueue.TryEnqueue(() =>
            {
                ShowMessage("Transfers", text, severity);
                OfferToContinue("Transfers", text, severity, continuations);
            });
        }
        catch (Exception exception)
        {
            // A file service that cannot be asked: it is asked again at the next start.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(_workspace, workspace))
                {
                    SetStatusText(exception.Message);
                }
            });
        }
    }

    private void AttachViewModels()
    {
        if (_search is not null)
        {
            _search.ResultsChanged += OnSearchResultsChanged;
            _search.Cleared += OnSearchCleared;
            _search.MessageRequested += OnViewModelMessageRequested;
            _search.PropertyChanged += OnSearchPropertyChanged;
        }

        if (_transfer is not null)
        {
            _transfer.PropertyChanged += OnTransferPropertyChanged;
            // The queue starts tasks by the drives they touch, and the file service knows the drives. Asked
            // of the workspace there is at the time: without one, a task counts on an unknown drive.
            _transfer.DriveResolver = (sources, destination, cancellationToken) =>
                _workspace?.FileOps is { } fileOps
                    ? fileOps.TransferDrivesAsync(sources, destination, cancellationToken)
                    : Task.FromResult(Array.Empty<TransferDrive>());
        }

        AttachWindowsClipboard();
    }

    private void DetachViewModels()
    {
        if (_search is not null)
        {
            _search.ResultsChanged -= OnSearchResultsChanged;
            _search.Cleared -= OnSearchCleared;
            _search.MessageRequested -= OnViewModelMessageRequested;
            _search.PropertyChanged -= OnSearchPropertyChanged;
        }

        if (_transfer is not null)
        {
            _transfer.PropertyChanged -= OnTransferPropertyChanged;
            _transfer.DriveResolver = null;
        }

        DetachWindowsClipboard();
    }

    private void OnBackendDisconnected(object? sender, Exception? error)
    {
        if (sender is not BackendSession backend)
        {
            return;
        }

        var token = Interlocked.Increment(ref _backendReconnectToken);
        DispatcherQueue.TryEnqueue(() => _ = ReconnectBackendAsync(backend, error, token));
    }

    private async Task ReconnectBackendAsync(BackendSession backend, Exception? error, int token)
    {
        if (!ReferenceEquals(_backend, backend) || _workspace is null || token != _backendReconnectToken)
        {
            return;
        }

        _fileChangeSubscription?.Dispose();
        _fileChangeSubscription = null;
        _watchTargetPath = null;
        _watchedPath = null;
        Interlocked.Increment(ref _watchRequestToken);
        CancelNetworkReconnectPrompt();
        CancelUtilityOperation();
        CancelArchiveOperation();
        _transfer?.Reset();
        CloseTransferProgressWindow();
        ClearSearchState();
        SyncFromWorkspace();
        ShowMessage(
            "SumaFile's file service disconnected",
            error is null
                ? "SumaFile's file service stopped responding. Reconnecting..."
                : $"SumaFile's file service stopped responding: {error.Message}{Environment.NewLine}Reconnecting...",
            InfoBarSeverity.Warning);

        try
        {
            await backend.ReconnectAsync();
            if (!ReferenceEquals(_backend, backend) || _workspace is null || token != _backendReconnectToken)
            {
                return;
            }

            if (backend.Client is not null)
            {
                _workspace.FileOps?.ReplaceIpc(backend.Client);
                // The restarted service has no plugin engines yet: drop them from ArchivePaths now, so the panes
                // inside those archives show the note, and the Changed raised when re-registration ends sees
                // the engines come back and re-lists them. Without this, ArchivePaths would keep the engines
                // from before the restart and that later refresh would see no change. Not awaited; refreshes
                // run one at a time, so a re-registration that wins the race only makes this one a no-op.
                _ = RefreshArchiveCapabilitiesAsync();
                // The restarted service knows no plugin archive engines. Not awaited: against a stuck service the
                // attempts take about 50 s, and the refreshes and the message below must not wait for them. The
                // Changed it raises when done refreshes the archive capabilities.
                if (_plugins is not null)
                {
                    _ = ObserveAsync(_plugins.ReregisterArchiveEnginesAsync(_pluginCts?.Token ?? CancellationToken.None));
                }

                _fileChangeSubscription = backend.Client.On<FileChangeEvent>(Protocol.FileChangeEvent, OnFileChange);
            }

            QueueWatchActiveDirectory();
            await _workspace.RefreshDrivesAsync();
            // The views the panes followed died with the old service; the new one can open them again.
            _workspace.RestoreListingViews();
            await _workspace.RefreshAffectedPanesAsync(VisiblePanePaths(_workspace));
            ShowMessage("SumaFile's file service reconnected", "SumaFile's file service is running again.", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_backend, backend) && token == _backendReconnectToken)
            {
                ShowMessage("SumaFile's file service disconnected", exception.Message, InfoBarSeverity.Error);
            }
        }
    }

    private int _workspaceSyncQueued;

    private void OnWorkspaceChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _workspaceSyncQueued, 1) == 0
            && !DispatcherQueue.TryEnqueue(QueueWorkspaceSync))
        {
            Interlocked.Exchange(ref _workspaceSyncQueued, 0);
        }

        RefreshPluginWorkspace();
    }

    private void DispatchToUi(Action action)
    {
        DispatcherQueue.TryEnqueue(() => action());
    }

    private void SyncFromWorkspace()
    {
        if (_workspace is null || _applyingWorkspace)
        {
            return;
        }

        _applyingWorkspace = true;
        try
        {
            PresentFileListChoices(_workspace.Settings);
            SyncFromWorkspaceCore();
        }
        finally
        {
            _applyingWorkspace = false;
        }
    }

    private void QueueWorkspaceSync()
    {
        Interlocked.Exchange(ref _workspaceSyncQueued, 0);
        if (_workspace is null)
        {
            return;
        }

        if (_applyingWorkspace || WorkspaceHasListingInProgress(_workspace))
        {
            ScheduleWorkspaceSync();
            return;
        }

        FlushWorkspaceSync();
    }

    private void ScheduleWorkspaceSync()
    {
        _workspaceSyncPending = true;
        var timer = EnsureWorkspaceSyncTimer();
        if (!_workspaceSyncTimerRunning)
        {
            _workspaceSyncTimerRunning = true;
            timer.Start();
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer EnsureWorkspaceSyncTimer()
    {
        if (_workspaceSyncTimer is not null)
        {
            return _workspaceSyncTimer;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(WorkspaceSyncCoalesceMilliseconds);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _workspaceSyncTimerRunning = false;
            if (_workspaceSyncPending)
            {
                FlushWorkspaceSync();
            }
        };
        _workspaceSyncTimer = timer;
        return timer;
    }

    private void FlushWorkspaceSync()
    {
        if (_applyingWorkspace)
        {
            ScheduleWorkspaceSync();
            return;
        }

        _workspaceSyncPending = false;
        _workspaceSyncTimer?.Stop();
        _workspaceSyncTimerRunning = false;
        SyncFromWorkspace();
    }

    /// <summary>
    /// The new paths of the list's selected rows that were renamed from outside; null when none was. Asked before
    /// the rows are replaced, while the list still has the rows under their old paths.
    /// </summary>
    private static HashSet<string>? RenamedSelection(ListView list, IReadOnlyList<PathRename> renames)
    {
        if (renames.Count == 0 || list.SelectedItems.Count == 0)
        {
            return null;
        }

        var selected = new HashSet<string>(list.SelectedItems.OfType<FileRow>().Select(row => row.Path), PathRules.PathComparer);
        var renamed = new HashSet<string>(PathRules.PathComparer);
        foreach (var rename in renames)
        {
            // In the order they happened: a row renamed twice is followed to its last name.
            if (selected.Remove(rename.From))
            {
                selected.Add(rename.To);
                renamed.Remove(rename.From);
                renamed.Add(rename.To);
            }
        }

        return renamed.Count > 0 ? renamed : null;
    }

    /// <summary>Selects the rows at <paramref name="paths"/>, after the rows were replaced.</summary>
    private static void SelectRenamedRows(ListView list, IEnumerable<FileRow> rows, HashSet<string>? paths)
    {
        if (paths is null)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (!paths.Contains(row.Path) || list.SelectedItems.Contains(row))
            {
                continue;
            }

            if (list.SelectionMode == ListViewSelectionMode.Single)
            {
                list.SelectedItem = row;
            }
            else
            {
                list.SelectedItems.Add(row);
            }
        }
    }

    private void StopWorkspaceSyncTimer()
    {
        _workspaceSyncTimer?.Stop();
        _workspaceSyncTimer = null;
        _workspaceSyncPending = false;
        _workspaceSyncTimerRunning = false;
    }

    private void CancelStartupNavigation()
    {
        _startupNavigationCts?.Cancel();
        _startupNavigationCts = null;
    }

    private static bool WorkspaceHasListingInProgress(ExplorerWorkspace workspace)
    {
        return workspace.Primary.ListingInProgress || workspace.Secondary.ListingInProgress;
    }

    private void SyncFromWorkspaceCore()
    {
        if (_workspace is null)
        {
            return;
        }

        _search?.CheckSearchRootDrift();

        _activeSyncCutPaths = _workspace.Clipboard is { Operation: ClipboardOperation.Cut, HasItems: true } cutClipboard
            ? new HashSet<string>(cutClipboard.SourcePaths, PathRules.PathComparer)
            : null;
        try
        {
            // A row that was renamed from outside is a new row under a new path. Both lists keep it selected: the
            // Details list holds its selection by path, the other views' list by row.
            var primaryRenames = _workspace.TakeRenamedPaths(PaneId.Primary);
            var primaryRenamed = RenamedSelection(PrimaryFileList, primaryRenames);
            PrimaryDetailsFileList.BeginUpdate();
            try
            {
                PrimaryDetailsFileList.FollowRenames(primaryRenames);
                ReplaceIfChanged(
                    PrimaryFiles,
                    (_search?.IsActiveForPane(PaneId.Primary) == true
                        ? _search.Results.Select(result => SearchRowFrom(result, PaneId.Primary))
                        : _workspace.VisibleViewportEntriesFor(PaneId.Primary).Select(entry => ToFileRow(entry, PaneId.Primary))).ToList(),
                    SameFileRow);
            }
            finally
            {
                PrimaryDetailsFileList.EndUpdate();
            }

            SelectRenamedRows(PrimaryFileList, PrimaryFiles, primaryRenamed);

            var secondaryActive = _workspace.DualPaneEnabled || _search?.IsActiveForPane(PaneId.Secondary) == true;
            if (secondaryActive)
            {
                var secondaryRenames = _workspace.TakeRenamedPaths(PaneId.Secondary);
                var secondaryRenamed = RenamedSelection(SecondaryFileList, secondaryRenames);
                SecondaryDetailsFileList.BeginUpdate();
                try
                {
                    SecondaryDetailsFileList.FollowRenames(secondaryRenames);
                    ReplaceIfChanged(
                        SecondaryFiles,
                        (_search?.IsActiveForPane(PaneId.Secondary) == true
                            ? _search.Results.Select(result => SearchRowFrom(result, PaneId.Secondary))
                            : _workspace.VisibleViewportEntriesFor(PaneId.Secondary).Select(entry => ToFileRow(entry, PaneId.Secondary))).ToList(),
                        SameFileRow);
                }
                finally
                {
                    SecondaryDetailsFileList.EndUpdate();
                }

                SelectRenamedRows(SecondaryFileList, SecondaryFiles, secondaryRenamed);
            }
            else if (SecondaryFiles.Count > 0)
            {
                SecondaryDetailsFileList.BeginUpdate();
                try
                {
                    SecondaryFiles.Clear();
                }
                finally
                {
                    SecondaryDetailsFileList.EndUpdate();
                }
            }
        }
        finally
        {
            _activeSyncCutPaths = null;
        }

        ReplaceIfChanged(
            Drives,
            _workspace.Drives.Select(drive => DriveRow.From(drive, _workspace.Pane(_workspace.SidebarTarget).Path)).ToList(),
            SameDriveRow);
        ReplaceIfChanged(
            QuickAccess,
            ExplorerWorkspace.QuickAccessLocations.Select(item => new QuickAccessRow
            {
                Name = item.Name,
                Icon = item.Icon,
                Command = item.Command,
                Path = QuickAccessRow.ResolvePath(item.Command, _workspace.HomePath),
            }).ToList(),
            SameQuickAccessRow);

        RebuildBreadcrumbs(PrimaryBreadcrumbHost, _workspace.Primary.Breadcrumbs, PaneId.Primary);
        RebuildTabs(PrimaryTabHost, _workspace.Primary, PaneId.Primary);
        if (_workspace.DualPaneEnabled)
        {
            RebuildBreadcrumbs(SecondaryBreadcrumbHost, _workspace.Secondary.Breadcrumbs, PaneId.Secondary);
            RebuildTabs(SecondaryTabHost, _workspace.Secondary, PaneId.Secondary);
        }

        _toolbar?.SyncFromWorkspace();
        ApplyCommandSurfaceLayout();
        // Every sync, which follows every decoration change too: plugin toolbar `when` reads the active pane's
        // selection and decorations, which change without changing the overflow set.
        ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow);
        ApplyToolbarState();

        SetExpandGlyph(QuickAccessCollapseButton, _quickAccessCollapsed, "Quick access");
        SetExpandGlyph(MyPcCollapseButton, _myPcCollapsed, "This PC");
        SetExpandGlyph(TagsCollapseButton, _tagsCollapsed, "Labels");
        RefreshSmartFolders();
        RefreshTags();
        BindItemsSource(FolderTreeList, _workspace.FolderTreeRows);
        BindItemsSource(BookmarksList, _workspace.Bookmarks);
        BindItemsSource(RecentsList, _workspace.RecentPaths);
        ApplySidebarLayout();
        UpdateSidebarEmptyStates();
        ApplySidebarSectionVisibility();
        ApplyPreviewVisibility();
        ApplyDualPaneLayout();
        ApplyFileListViewPresentation();
        ApplyFileListThumbnailPolicy();
        ApplyColumnWidths();
        ApplyTheme(_workspace.Settings.Theme);
        UpdateEmptyStates();

        SidebarTargetSwitch.Visibility = _workspace.DualPaneEnabled ? Visibility.Visible : Visibility.Collapsed;
        HighlightSidebarTarget();
        HighlightActivePane();
        SyncQuickFilterFromWorkspace();
        SyncOmnibarFromWorkspace();
        UpdateSearchCancelButtons();
        UpdateDualPaneButton(_toolbar?.IsDualPaneEnabled ?? _workspace.DualPaneEnabled);

        if (!_editingPrimaryPath)
        {
            PrimaryPathInput.Text = _toolbar?.PrimaryPath ?? _workspace.Primary.Path;
        }

        if (!_editingSecondaryPath)
        {
            SecondaryPathInput.Text = _toolbar?.SecondaryPath ?? _workspace.Secondary.Path;
        }

        SelectRow(PaneId.Primary, _workspace.Primary.SelectedPath);
        SelectRow(PaneId.Secondary, _workspace.Secondary.SelectedPath);
        UpdateSelectionStatus();

        if (!string.IsNullOrEmpty(_workspace.ErrorMessage))
        {
            ShowSyncMessage("Could not open folder", _workspace.ErrorMessage, InfoBarSeverity.Error);
        }
        else if (_workspace.FileOpenUnsupported)
        {
            ShowSyncMessage(
                "Open file",
                _workspace.StatusMessage ?? "No file operation service is available to open this file.",
                InfoBarSeverity.Informational);
        }
        else if (_messageBarOwnedBySync)
        {
            // Only messages this sync opened are closed by it; explicit messages stay until
            // the user dismisses them.
            MessageBar.IsOpen = false;
            _messageBarOwnedBySync = false;
        }

        QueueWatchActiveDirectory();
        QueueViewportReport();
        ShowLazyColumnFillStatus();

        if (_workspace.PendingReconnect is { } drive && !_reconnectDialogOpen)
        {
            var workspace = _workspace;
            _ = RunUiActionAsync(
                "Network drive",
                () => PromptNetworkReconnectAsync(workspace, drive.Name, drive.StatusDetail, drive.RemotePath, drive.Path));
        }

        QueuePreviewFromSelection();
    }

    private void ApplyToolbarState()
    {
        if (_toolbar is null)
        {
            return;
        }

        PrimaryBackButton.IsEnabled = _toolbar.CanGoBack;
        PrimaryForwardButton.IsEnabled = _toolbar.CanGoForward;
        PrimaryUpButton.IsEnabled = _toolbar.CanGoUp;
        CountText.Text = _toolbar.CountText;
        StatusText.Text = _toolbar.StatusText;
        RefreshStatusCenter();
    }

    private void ApplyStatusBarState()
    {
        if (_toolbar is null)
        {
            return;
        }

        CountText.Text = _toolbar.CountText;
        StatusText.Text = _toolbar.StatusText;
    }

    private void SetCountText(string text)
    {
        if (_toolbar is not null)
        {
            _toolbar.SetCountText(text);
            CountText.Text = _toolbar.CountText;
            return;
        }

        CountText.Text = text;
    }

    private void SetStatusText(string text)
    {
        if (_toolbar is not null)
        {
            _toolbar.SetStatusText(text);
            StatusText.Text = _toolbar.StatusText;
            RefreshStatusCenter();
            return;
        }

        StatusText.Text = text;
        RefreshStatusCenter();
    }

    private void ApplyDualPaneLayout()
    {
        var dual = _workspace?.DualPaneEnabled == true;
        SecondaryPaneRoot.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        PaneDivider.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        DividerColumn.Width = dual ? new GridLength(UiSettings.DualPaneDividerWidth) : new GridLength(0);
        if (dual)
        {
            var available = PanesGrid.ActualWidth;
            var width = UiSettings.ResolveDualPanePrimaryWidth(
                _workspace?.Settings.DualPanePrimaryWidth ?? 0,
                _workspace?.Settings.DualPanePrimaryPercent ?? UiSettings.DualPaneDefaultPercent,
                available);
            if (_workspace is not null)
            {
                if (width > 0)
                {
                    _workspace.Settings.DualPanePrimaryWidth = width;
                }

                if (available > 0)
                {
                    _workspace.Settings.DualPanePrimaryPercent = UiSettings.NormalizeDualPanePrimaryPercent(
                        width / available * 100);
                }
            }

            PrimaryColumn.MinWidth = UiSettings.FilePaneMinWidth;
            SecondaryColumn.MinWidth = UiSettings.FilePaneMinWidth;
            if (width > 0)
            {
                PrimaryColumn.Width = new GridLength(width);
                SecondaryColumn.Width = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                PrimaryColumn.Width = new GridLength(1, GridUnitType.Star);
                SecondaryColumn.Width = new GridLength(1, GridUnitType.Star);
            }
        }
        else
        {
            PrimaryColumn.MinWidth = 0;
            SecondaryColumn.MinWidth = 0;
            PrimaryColumn.Width = new GridLength(1, GridUnitType.Star);
            SecondaryColumn.Width = new GridLength(0);
        }

        ApplyToolbarOverflow();
    }

    private void OnPanesGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_dividerDragging || _workspace?.DualPaneEnabled != true)
        {
            return;
        }

        ApplyDualPaneLayout();
    }

    private void OnPrimaryToolbarSizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyPrimaryToolbarOverflow();

    private void ApplyToolbarOverflow()
    {
        ApplyPrimaryToolbarOverflow();
    }

    private void ApplyPrimaryToolbarOverflow()
    {
        var toolbarWidth = PrimaryToolbar.ActualWidth;
        if (_applyingToolbarOverflow || toolbarWidth <= 0)
        {
            return;
        }

        var reserved = MeasuredWidth(PrimaryNavHost)
            + MeasuredWidth(PrimaryMoreButton)
            + OmnibarHost.MinWidth
            + (PrimaryToolbar.Padding.Left + PrimaryToolbar.Padding.Right)
            + (4 * ToolbarOverflowPlanner.ColumnSpacing);

        var layout = _workspace?.Settings.CommandSurface ?? CommandSurfaceLayout.CreateDefault();
        layout.Normalize();
        var widths = ToolbarOverflowPlanner.PrimaryItemWidthsFor(toolbarWidth, layout);

        var overflowed = ToolbarOverflowPlanner.OverflowIds(
            toolbarWidth,
            reserved,
            widths,
            ToolbarOverflowPlanner.PrimaryHideOrderFor(layout));

        ApplyOverflowSet(_primaryToolbarOverflow, overflowed, ApplyPrimaryOverflowVisibility);
    }

    private void ApplyOverflowSet(
        HashSet<string> target,
        HashSet<string> overflowed,
        Action<IReadOnlySet<string>> applyVisibility)
    {
        if (target.SetEquals(overflowed))
        {
            return;
        }

        _applyingToolbarOverflow = true;
        try
        {
            target.Clear();
            foreach (var id in overflowed)
            {
                target.Add(id);
            }

            applyVisibility(target);
        }
        finally
        {
            _applyingToolbarOverflow = false;
        }
    }

    private void ApplyPrimaryOverflowVisibility(IReadOnlySet<string> overflowed)
    {
        ApplyPrimaryToolbarCommandVisibility(overflowed);
        SetOverflowVisible(ClosePrimaryPaneButton, false);
        var actionsVisible = HasVisiblePrimaryToolbarAction();
        SetOverflowVisible(PrimaryActionsHost, actionsVisible);
        PrimaryActionsColumn.Width = actionsVisible ? GridLength.Auto : new GridLength(0);
    }

    private static void SetOverflowVisible(FrameworkElement element, bool visible)
    {
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static double MeasuredWidth(FrameworkElement element)
    {
        var width = element.ActualWidth;
        if (width <= 0)
        {
            width = element.DesiredSize.Width;
        }

        return width + element.Margin.Left + element.Margin.Right;
    }

    private async void OnToggleDualPane(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync("Dual pane", ToggleDualPaneFromUiAsync);
    }

    private async void OnClosePrimaryPane(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync("Close left pane", () => CloseFilePaneFromUiAsync(PaneId.Primary));
    }

    private async Task ToggleDualPaneFromUiAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var closing = _workspace.DualPaneEnabled;
        await _workspace.ToggleDualPaneAsync();
        SetStatusText(closing ? "Right pane closed" : "Second pane opened");
    }

    private async Task CloseFilePaneFromUiAsync(PaneId pane)
    {
        if (_workspace?.DualPaneEnabled != true)
        {
            return;
        }

        var closingLeft = _workspace.Normalize(pane) == PaneId.Primary;
        await _workspace.CloseFilePaneAsync(pane);
        SetStatusText(closingLeft ? "Left pane closed" : "Right pane closed");
    }

    private async void OnToggleSidebar(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Sidebar", ToggleSidebarAsync);

    private async Task ToggleSidebarAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        _workspace.Settings.SidebarVisible = !_workspace.Settings.SidebarVisible;
        ApplySidebarLayout();
        await _workspace.SaveUiSettingsAsync();
        SetStatusText(_workspace.Settings.SidebarVisible ? "Sidebar shown" : "Sidebar hidden");
    }

    private void OnSidebarLeft(object sender, RoutedEventArgs e) => _workspace?.ActivatePane(PaneId.Primary);

    private void OnSidebarRight(object sender, RoutedEventArgs e) => _workspace?.ActivatePane(PaneId.Secondary);

    private void AttachPaneActivationHandlers()
    {
        PrimaryPaneRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPrimaryPanePressed), true);
        SecondaryPaneRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSecondaryPanePressed), true);
        PrimaryFileList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPrimaryFileWheelChanged), true);
        SecondaryFileList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnSecondaryFileWheelChanged), true);
        PrimaryDetailsFileList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPrimaryFileWheelChanged), true);
        SecondaryDetailsFileList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnSecondaryFileWheelChanged), true);
    }

    private FileRow? ActiveSelectedRow =>
        SelectedRowForPane(_workspace?.ActivePane ?? PaneId.Primary);

    private IReadOnlyList<FileRow> ActiveSelectedRows =>
        SelectedRowsForPane(_workspace?.ActivePane ?? PaneId.Primary);

    private void OnDividerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_workspace?.DualPaneEnabled != true)
        {
            return;
        }

        _dividerDragging = true;
        _dividerMoved = false;
        PaneDivider.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnDividerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dividerDragging || _workspace is null)
        {
            return;
        }

        var available = PanesGrid.ActualWidth;
        if (available <= 0)
        {
            return;
        }

        var width = UiSettings.ResolveDualPanePrimaryWidth(
            e.GetCurrentPoint(PanesGrid).Position.X,
            _workspace.Settings.DualPanePrimaryPercent,
            available);
        if (Math.Abs(width - _workspace.Settings.DualPanePrimaryWidth) > 1)
        {
            _dividerMoved = true;
        }

        _workspace.Settings.DualPanePrimaryWidth = width;
        _workspace.Settings.DualPanePrimaryPercent = UiSettings.NormalizeDualPanePrimaryPercent(width / available * 100);
        ApplyDualPaneLayout();
        QueuePaneSizeColumnRefresh();
        e.Handled = true;
    }

    private async void OnDividerReleased(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _dividerDragging;
        _dividerDragging = false;
        PaneDivider.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        var workspace = _workspace;
        if (wasDragging && _dividerMoved && workspace is not null)
        {
            ApplyFileListViewPresentation();
            ApplyColumnWidths();
            QueueDetailsScrollRefresh();
            await RunUiActionAsync("Resize panes", () => workspace.SaveUiSettingsAsync());
        }
    }

    private async void OnDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_workspace?.DualPaneEnabled != true || PanesGrid.ActualWidth <= 0)
        {
            return;
        }

        e.Handled = true;
        _workspace.Settings.DualPanePrimaryWidth = 0;
        _workspace.Settings.DualPanePrimaryPercent = UiSettings.DualPaneDefaultPercent;
        ApplyDualPaneLayout();
        QueuePaneSizeColumnRefresh();
        await RunUiActionAsync("Reset pane split", () => _workspace.SaveUiSettingsAsync());
    }

    private async Task PromptNetworkReconnectAsync(
        ExplorerWorkspace workspace,
        string name,
        string? detail,
        string? remote,
        string path)
    {
        if (!ReferenceEquals(_workspace, workspace) || _reconnectDialogOpen)
        {
            return;
        }

        _reconnectDialogOpen = true;
        var reconnectCts = new CancellationTokenSource();
        _networkReconnectCts?.Cancel();
        _networkReconnectCts = reconnectCts;
        var dialog = new ContentDialog
        {
            Title = "Network drive unavailable",
            Content = string.Join(
                Environment.NewLine,
                new[]
                {
                    $"{name} is currently unavailable.",
                    detail ?? "",
                    string.IsNullOrEmpty(remote) ? "" : $"Share: {remote}",
                    $"Path: {path}",
                    "Retry probes the mapping again. Check VPN or credentials if it stays offline.",
                }.Where(line => line.Length > 0)),
            PrimaryButtonText = "Retry",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        try
        {
            var result = await DialogHost.ShowAsync(dialog);
            if (!ReferenceEquals(_workspace, workspace) || reconnectCts.IsCancellationRequested)
            {
                return;
            }

            if (result == ContentDialogResult.Primary)
            {
                await workspace.RetryPendingDriveAsync(reconnectCts.Token);
            }
            else
            {
                workspace.CancelPendingReconnect();
            }
        }
        finally
        {
            if (ReferenceEquals(_networkReconnectCts, reconnectCts))
            {
                _networkReconnectCts = null;
            }

            reconnectCts.Dispose();
            _reconnectDialogOpen = false;
        }
    }

    private bool _messageBarOwnedBySync;

    private void ShowMessage(string title, string message, InfoBarSeverity severity)
    {
        _messageBarOwnedBySync = false;
        MessageBar.Title = title;
        MessageBar.Message = message;
        MessageBar.Severity = severity;
        MessageBar.IsOpen = true;
        SetStatusText(message);
    }

    private void ShowSyncMessage(string title, string message, InfoBarSeverity severity)
    {
        ShowMessage(title, message, severity);
        _messageBarOwnedBySync = true;
    }

    private async Task RunUiActionAsync(string title, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage(title, exception.Message, InfoBarSeverity.Error);
        }
    }

    private CancellationTokenSource BeginArchiveOperation()
    {
        _archiveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _archiveCts = cts;
        return cts;
    }

    private void FinishArchiveOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_archiveCts, cts))
        {
            _archiveCts = null;
        }

        cts.Dispose();
    }

    private void CancelArchiveOperation()
    {
        _archiveCts?.Cancel();
        _archiveCts = null;
    }

    /// <summary>
    /// Starts a cancellable utility operation. Only a repeat of the same <paramref name="kind"/>
    /// cancels the previous one; unrelated operations run side by side.
    /// </summary>
    private CancellationTokenSource BeginUtilityOperation(string kind) => _utilityOperations.Begin(kind);

    private void FinishUtilityOperation(CancellationTokenSource cts) => _utilityOperations.Finish(cts);

    private void CancelUtilityOperation() => _utilityOperations.CancelAll();

    private void CancelNetworkReconnectPrompt()
    {
        _networkReconnectCts?.Cancel();
        _networkReconnectCts = null;
    }

    private static bool IsWatchableLocalDirectoryPane(ExplorerPane pane)
    {
        var path = pane.Path;
        return !string.IsNullOrWhiteSpace(path)
            && !pane.PathIsNetwork
            && !PathRules.IsRecycleBinPath(path)
            && !ArchivePaths.IsInsideArchivePath(path);
    }

    private string[] CollectWatchablePaneDirectories()
    {
        if (_workspace is null)
        {
            return [];
        }

        var list = new List<string>(2);
        var active = _workspace.Active;
        if (IsWatchableLocalDirectoryPane(active))
        {
            list.Add(active.Path);
        }

        if (_workspace.DualPaneEnabled)
        {
            var other = _workspace.OtherPane();
            if (IsWatchableLocalDirectoryPane(other)
                && !list.Contains(other.Path, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(other.Path);
            }
        }

        return list.ToArray();
    }

    /// <param name="listAgainOnceWatched">
    /// List the panes again once the watch is in place: a folder made again was listed before its new watch, and what
    /// changed in between is told by nothing else.
    /// </param>
    private void QueueWatchActiveDirectory(bool listAgainOnceWatched = false)
    {
        if (_workspace?.FileOps is null)
        {
            return;
        }

        var paths = CollectWatchablePaneDirectories();
        var targetSignature = string.Join("\n", paths);
        if (string.Equals(targetSignature, _watchTargetPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _watchTargetPath = targetSignature;
        var token = Interlocked.Increment(ref _watchRequestToken);
        _ = WatchDirectoriesCoreAsync(paths, targetSignature, token, listAgainOnceWatched);
    }

    private async Task WatchDirectoriesCoreAsync(string[] paths, string targetSignature, int token, bool listAgainOnceWatched = false)
    {
        var watched = false;
        await _watchGate.WaitAsync();
        try
        {
            if (token != _watchRequestToken || _workspace?.FileOps is null)
            {
                return;
            }

            await _workspace.FileOps.WatchDirectoriesAsync(paths);
            _watchesEstablished++;
            watched = token == _watchRequestToken;
            if (token == _watchRequestToken
                && string.Equals(targetSignature, _watchTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                _watchedPath = paths.Length > 0 ? paths[0] : null;
            }
        }
        catch (OperationCanceledException)
        {
            if (token == _watchRequestToken)
            {
                _watchedPath = null;
            }
        }
        catch (Exception exception)
        {
            if (token == _watchRequestToken
                && string.Equals(targetSignature, _watchTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                _watchTargetPath = null;
                _watchedPath = null;
                SetStatusText(exception.Message);
            }
        }
        finally
        {
            _watchGate.Release();
        }

        if (watched && listAgainOnceWatched && _workspace is not null && paths.Length > 0)
        {
            try
            {
                await _workspace.RefreshAffectedPanesAsync(paths);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                SetStatusText(exception.Message);
            }
        }
    }

    private void OnFileChange(FileChangeEvent change)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_workspace is null || string.IsNullOrEmpty(_watchedPath))
            {
                return;
            }

            if (string.Equals(change.Kind, FileChangeEvent.Gone, StringComparison.Ordinal))
            {
                _ = LeaveGoneFolderAsync(change.Path);
                return;
            }

            if (_search?.IsActive == true)
            {
                return;
            }

            var affectedPaths = FileChangeAffectedPaths(change.Path);
            FileListThumbnailHost.InvalidatePaths(affectedPaths);
            ShellIconLoader.InvalidatePath(change.Path);
            // The file in the preview pane: its thumbnail and icon are made again, and the pane loads it again
            // once it has been left alone, if it is another file by size or time. Nothing else is refreshed
            // for it.
            if (!string.IsNullOrEmpty(_previewPresenter.CurrentPath)
                && string.Equals(change.Path, _previewPresenter.CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                _previewPresenter.ReloadIfChanged();
                return;
            }

            var affectedPanes = _workspace.AffectedVisiblePanes(affectedPaths);
            if (affectedPanes.Count == 0)
            {
                return;
            }

            var name = System.IO.Path.GetFileName(change.Path);
            SetStatusText(string.IsNullOrEmpty(name)
                ? $"{change.Kind}: {change.Path}"
                : $"{change.Kind}: {name}");

            // A pane whose rows follow the service's view of the changed folder is told which rows moved by the
            // view itself: listing the folder again would only repeat that. The same holds for a change of the
            // pane's own folder ("more changed here than is listed"): the service reads the folder again for its
            // view and sends what differs.
            var changedFolder = PathRules.GetParentPath(change.Path);
            if (affectedPanes.All(pane =>
                    _workspace.FollowsListingView(pane, changedFolder) || _workspace.FollowsListingView(pane, change.Path)))
            {
                return;
            }

            ScheduleInPlaceRefresh(affectedPaths);
        });
    }

    /// <summary>
    /// A watched folder is no longer there: it was deleted, renamed or moved from outside, or its drive was taken
    /// out. The panes that show it go to the nearest folder that still exists, and the service is asked again for
    /// what the panes show now, as it let the folder go.
    /// </summary>
    private async Task LeaveGoneFolderAsync(string path)
    {
        if (_workspace is not { } workspace)
        {
            return;
        }

        try
        {
            FileListThumbnailHost.InvalidatePaths([path]);
            ShellIconLoader.InvalidatePath(path);
            await workspace.LeaveGoneFolderAsync(path);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetStatusText(exception.Message);
        }
        finally
        {
            // Also for a pane that stayed where it was (the folder was made again): its watch ended with the old one,
            // and what is made in it before the new watch is in place is seen only by listing it again after.
            _watchTargetPath = null;
            QueueWatchActiveDirectory(listAgainOnceWatched: true);
        }
    }

    private static IReadOnlyList<string> FileChangeAffectedPaths(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        var parent = PathRules.GetParentPath(path);
        return string.IsNullOrWhiteSpace(parent)
            ? [path]
            : [path, parent];
    }

    // What changed since the last refresh ran: a second change within the wait restarts the wait, and the first
    // one's folders are still to refresh.
    private readonly HashSet<string> _pendingRefreshPaths = new(StringComparer.OrdinalIgnoreCase);

    private async void ScheduleInPlaceRefresh(IReadOnlyList<string> affectedPaths)
    {
        _pendingRefreshPaths.UnionWith(affectedPaths);
        _folderRefreshCts?.Cancel();
        var cts = new CancellationTokenSource();
        _folderRefreshCts = cts;
        var token = Interlocked.Increment(ref _folderRefreshToken);
        try
        {
            var cancellationToken = cts.Token;
            await Task.Delay(350, cancellationToken);
            if (token != _folderRefreshToken || _workspace is null)
            {
                return;
            }

            string[] gathered = [.. _pendingRefreshPaths];
            _pendingRefreshPaths.Clear();
            await _workspace.RefreshAffectedPanesAsync(gathered, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetStatusText(exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_folderRefreshCts, cts))
            {
                _folderRefreshCts = null;
            }

            cts.Dispose();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        SaveWindowPlacement();
        Interlocked.Increment(ref _watchRequestToken);
        Interlocked.Increment(ref _backendReconnectToken);
        Interlocked.Increment(ref _folderRefreshToken);
        Interlocked.Increment(ref _viewIconSizeSaveToken);
        _folderRefreshCts?.Cancel();
        _folderRefreshCts = null;
        _previewPresenter.CancelPending();
        CancelNetworkReconnectPrompt();
        _fileOperationDialogs.CloseSettingsWindow();
        CancelUtilityOperation();
        CancelArchiveOperation();
        // Closing stops the transfers; it does not cancel them. Resetting the queue cancels every task's
        // token, which told the file service to cancel, and a cancelled transfer deletes what it wrote. Told
        // nothing, the service sees the app go, stops its transfers, and keeps the large files they were
        // copying: the next start offers to continue them.
        _workspace?.FileOps?.StopTransfersOnClose();
        _transfer?.Reset();
        CloseTransferProgressWindow();
        // Plugin windows close with the main window, before the awaits below (the plugin teardown then finds none).
        ClosePluginWindows();
        _search?.ClearState(notifyHost: false);
        _paneSizeColumnRefreshTimer?.Stop();
        _paneSizeColumnRefreshTimer = null;
        StopWorkspaceSyncTimer();
        CancelViewportReport();
        CancelStartupNavigation();
        _watchTargetPath = null;
        _watchedPath = null;

        await CleanupSessionAsync(saveWorkspace: true, unwatchDirectory: true);
    }

    private async Task CleanupSessionAsync(bool saveWorkspace, bool unwatchDirectory)
    {
        StopWorkspaceSyncTimer();
        CancelStartupNavigation();
        _watchTargetPath = null;
        _watchedPath = null;

        _fileChangeSubscription?.Dispose();
        _fileChangeSubscription = null;

        if (unwatchDirectory && await _watchGate.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            try
            {
                if (_workspace?.FileOps is not null)
                {
                    await _workspace.FileOps.UnwatchDirectoryAsync();
                }
            }
            catch
            {
                // Best-effort shutdown cleanup.
            }
            finally
            {
                _watchGate.Release();
            }
        }

        if (_workspace is not null)
        {
            var workspace = _workspace;
            try
            {
                if (saveWorkspace)
                {
                    await workspace.SaveWorkspaceLayoutAsync();
                    await workspace.SaveUiSettingsAsync();
                }
            }
            catch
            {
                // Best-effort cleanup and persistence.
            }

            workspace.Changed -= OnWorkspaceChanged;
            ColumnLayoutHost.Detach(workspace.PrimaryColumns, workspace.SecondaryColumns);
            FileListThumbnailHost.Configure(null);
            DetachViewModels();
            _search?.ClearState(notifyHost: false);
            _transfer?.Reset();
            _search = null;
            _transfer = null;
            _toolbar = null;
            _workspace = null;
        }

        // Before the service goes: plugin settings go through it, and backends must die with the window.
        await DisposePluginsAsync();

        if (_backend is not null)
        {
            var backend = _backend;
            _backend = null;
            backend.Disconnected -= OnBackendDisconnected;
            try
            {
                await backend.DisposeAsync();
            }
            catch
            {
                // Best-effort service teardown.
            }
        }
    }

    private readonly record struct PanePath(PaneId Pane, string Path);

    private readonly record struct PaneTab(PaneId Pane, string TabId);

    private readonly record struct PaneSort(PaneId Pane, string Sort);

    private readonly record struct ColumnResizeTarget(string ColumnId, PaneId Pane);

}
