using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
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
    private readonly UiActionRunner _uiActions;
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
    private bool _applyingToolbarOverflow;
    private readonly HashSet<string> _primaryToolbarOverflow = new(StringComparer.Ordinal);
    private IDisposable? _fileChangeSubscription;
    private string? _watchTargetPath;
    private string? _watchedPath;

    // Reordering the panes supersedes a watch request. A folder rebuilt
    // during that handoff still needs a fresh listing after the next reply.
    private readonly HashSet<string> _refreshOnceWatched = new(StringComparer.OrdinalIgnoreCase);

    // The UI smoke waits for the current request to succeed before changing a folder from outside.
    private int _watchesEstablished;
    private readonly SemaphoreSlim _watchGate = new(1, 1);
    private readonly SemaphoreSlim _transferPromptGate = new(1, 1);
    private int _watchRequestToken;
    private TransferProgressWindow? _transferProgressWindow;
    private CancellationTokenSource? _archiveCts;
    private readonly UtilityOperationRegistry _utilityOperations = new();
    private bool _applyingWorkspace;
    private readonly FolderRefreshQueue _folderRefresh;
    private string? _primaryColumnHeaderKey;
    private string? _secondaryColumnHeaderKey;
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

    public ObservableCollection<FileRow> PrimaryFiles { get; } = new PaneRowCollection<FileRow>();
    public ObservableCollection<FileRow> SecondaryFiles { get; } = new PaneRowCollection<FileRow>();
    public ObservableCollection<DriveRow> Drives { get; } = [];
    public ObservableCollection<QuickAccessRow> QuickAccess { get; } = [];

    public MainWindow()
    {
        _uiActions = new((title, message) => ShowMessage(title, message, InfoBarSeverity.Error));
        try
        {
            InitializeComponent();
        }
        catch (Exception exception)
        {
            App.LogCrash("MainWindow.InitializeComponent", exception);
            throw;
        }

        _windowLayout = new WindowLayoutController(
            new LayoutViews(RootGrid, PanesGrid, PaneDivider, PrimaryColumn, DividerColumn, SecondaryColumn,
                PrimaryPane, SecondaryPane), new LayoutHost(this));
        (_panelHost, _pluginSidebar) = CreatePluginViews();
        _pluginIntegration = CreatePluginIntegration();
        _folderRefresh = new FolderRefreshQueue(
            (paths, token) => _workspace?.RefreshAffectedPanesAsync(paths, token) ?? Task.CompletedTask, SetStatusText);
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
            (title, action) => RunUiActionAsync(title, action, caller: nameof(FileOperationDialogService)),
            ShowMessage,
            QueuePreview,
            ToFileRow,
            RefreshView,
            ApplyTheme,
            ApplyKeyboardShortcuts,
            ApplySettingsCommandSurfaceLayout,
            ClearRecentHistoryAsync,
            action => DispatcherQueue.TryEnqueue(() => action()),
            () => _pluginIntegration.Manager,
            EnqueueArchiveTransfer);
        _fileOperationDialogs.MoveToFolderAsync = async (paths, destination) => await TransferWithConflictAsync(paths, destination, move: true);
        _fileOperationDialogs.ApplyFileListChoices = ApplyFileListChoices;
        _fileOperationDialogs.ReloadSavedCommands = ReloadSavedCommandsAsync;
        _fileOperationDialogs.StartedWithoutPlugins = StartedWithoutPlugins;
        _fileOperationDialogs.RestartWithoutPlugins = RestartWithoutPlugins;
        _fileOperationDialogs.PluginContextMenus = () => _pluginIntegration.Menus;
        _fileOperationDialogs.ManageMemory = root =>
            RunUiActionAsync("Memory and performance", () => ShowMemoryAsync(root));
        _fileOperationDialogs.ManageIndex = (root, choose) =>
            RunUiActionAsync("Filename index", () => FindEverywhereAsync("", root, choose, showLocations: true));
        _fileOperationDialogs.UnfinishedTransfers = () => (_transfer?.ActiveCount ?? 0, _transfer?.QueuedCount ?? 0);
        _fileOperationDialogs.SaveBeforeUpdate = SaveBeforeUpdateAsync;
        // As in OnClosed: the service, told nothing, keeps the large files it was copying when the setup ends it.
        _fileOperationDialogs.UpdateInstallStarted = () => _workspace?.FileOps?.StopTransfersOnClose();

        RootGrid.ActualThemeChanged += OnRootActualThemeChanged;
        Title = StartedWithoutPlugins ? "SumaFile (started without plugins)" : "SumaFile";
        TitleReleaseText.Text = ReleaseText.DisplayVersion(Protocol.HostVersion);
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

        PrimaryBreadcrumbScroller.SizeChanged += (_, _) =>
        {
            if (_workspace is { } workspace) RebuildBreadcrumbs(PrimaryBreadcrumbHost, workspace.Primary.Breadcrumbs, PaneId.Primary);
        };
        SecondaryBreadcrumbScroller.SizeChanged += (_, _) =>
        {
            if (_workspace is { DualPaneEnabled: true } workspace)
                RebuildBreadcrumbs(SecondaryBreadcrumbHost, workspace.Secondary.Breadcrumbs, PaneId.Secondary);
        };
        _fileContainers.Attach(PrimaryFileList);
        _fileContainers.Attach(SecondaryFileList);
        _fileContainers.Attach(PrimaryDetailsFileList.MarqueeList);
        _fileContainers.Attach(SecondaryDetailsFileList.MarqueeList);
        PrimaryFileList.ContainerContentChanging += TrackVirtualRows;
        SecondaryFileList.ContainerContentChanging += TrackVirtualRows;
        PrimaryFileList.ItemsSource = PrimaryFiles;
        SecondaryFileList.ItemsSource = SecondaryFiles;
        PrimaryDetailsFileList.ItemsSource = PrimaryFiles;
        SecondaryDetailsFileList.ItemsSource = SecondaryFiles;
        PrimaryPane.LinkButton.Click += async (_, _) => await RunUiActionAsync("Link panes", TogglePaneLinkAsync);
        foreach (var pane in new[] { PrimaryPane, SecondaryPane })
        {
            pane.StopFolder.Click += (_, _) => _workspace?.StopOpeningFolder(pane.Pane);
            pane.RetryRefresh.Click += async (_, _) => await RunUiActionAsync("Refresh folder", async () =>
            {
                if (_workspace is not { } workspace || workspace.Pane(pane.Pane).RefreshError == null) return;
                pane.RetryRefresh.IsEnabled = false;
                try
                {
                    workspace.ActivatePane(pane.Pane);
                    await workspace.RefreshAsync(pane.Pane);
                }
                finally { pane.RetryRefresh.IsEnabled = true; }
            });
            pane.RetryFolder.Click += async (_, _) => await RunUiActionAsync("Retry opening folder", () => RecoverFolderAsync(pane.Pane, false));
            pane.ReturnFolder.Click += async (_, _) => await RunUiActionAsync("Go back", () => RecoverFolderAsync(pane.Pane, true));
        }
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
        AppWindow.Closing += FinishQueueOnClosing;
        Activated += OnActivated;
    }

    private async void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnActivated;
        await RunUiActionAsync("Start SumaFile", ConnectAsync);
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
            backend.ClientChanged += OnBackendClientChanged;
            _backend = backend;
            await backend.StartAsync();
            if (_pluginIntegration.IsClosing) return;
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
            if (_pluginIntegration.IsClosing) return;
            var initialLayout = await ReadWindowLayoutAsync();
            if (_pluginIntegration.IsClosing) return;
            _workspace = new ExplorerWorkspace(backend, fileOps) { InitialWindowLayout = initialLayout };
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
            _wiredBackendClient = client;
            await _workspace.InitializeAsync(deferInitialNavigation: true);
            if (_pluginIntegration.IsClosing) return;
            timer.Mark("workspace-initialized");
            OnPluginWorkspaceInitialized();
            // Not awaited: startup must not wait on the service for this. Engines that register later raise
            // Changed, which refreshes again.
            _ = RefreshArchiveCapabilitiesAsync();
            ApplyKeyboardShortcuts();
            await LoadOpenWithPreferencesAsync(fileOps, CancellationToken.None);
            if (_pluginIntegration.IsClosing) return;
            timer.Mark("open-with-preferences");
            PresentFileListChoices(_workspace.Settings);
            ApplyTheme(_workspace.Settings.Theme);
            SyncSidebarCollapseStateFromSettings();
            ApplyPreviewVisibility();
            ApplyColumnWidths();
            SyncFromWorkspace();
            timer.Mark("first-sync");
            timer.Mark("ready");
            _sessionMemory = new SessionMemory(DispatcherQueue, fileOps, _nameCatalog, _fileContainers);
            _sessionMemory.Reload();
            _ = ReloadSavedCommandsAsync(fileOps);
            _ = ReloadCollectionsAsync(fileOps);
            NameMonitor.Start();
            // Startup is ready: plugin sidebar sections may now load their bodies, at low priority (like the
            // consent prompts). Before the smoke check, so the UI smoke runs with the same rule.
            _pluginSidebar.QueuePluginSectionActivation();
#if DEBUG
            if (await RunUiSmokeIfRequestedAsync()) return;
#endif
            QueueDeferredStartupNavigation(_workspace);
        }
        catch (Exception exception) when (_pluginIntegration.IsClosing)
        {
            // OnClosed owns cleanup. A late startup failure must not reopen UI or clean up the session twice.
            _uiActions.RecordFailure(exception);
            return;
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
        if (_windowSession is not null)
        {
            await ConfirmWindowAsync(workspace, cancelled).ConfigureAwait(false);
        }
        else if (!cancelled)
        {
            await MaybeShowHomeAsync(workspace).ConfigureAwait(false);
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
        if (workspace.IsIndependentWindow) return;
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
            var (saved, unreadable) = _savedTransfers.Inspect();
            if (text is null)
            {
                if (saved.Count != 0 || unreadable > 0) DispatcherQueue.TryEnqueue(() => OfferSavedTransfers(saved.Count, unreadable));
                return;
            }

            if (unreadable > 0) text += "  " + SavedTransfersDialog.UnreadableMessage(unreadable);
            var severity = unreadable > 0 || InterruptedTransfersText.IsWarning(result)
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Informational;
            // Shown whatever the window shows by now: the service says this once in its life, and the message
            // is about the transfers, not about this workspace.
            var continuations = InterruptedTransfersText.Continuations(result)
                .Where(plan => !TransferQueueStore.NeedsReview(plan.Destination, saved))
                .Select(plan => plan with { QueueId = _savedTransfers.Match(plan, saved) }).ToArray();
            var extra = saved.Count(s => !continuations.Any(plan => plan.QueueId == s.Id));
            if (extra > 0) text += $"  {extra:N0} more saved in Transfers → Unfinished.";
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

    private void OnBackendDisconnected(object? sender, BackendDisconnectedEventArgs disconnected)
    {
        if (sender is not BackendSession backend)
        {
            return;
        }

        var token = Interlocked.Increment(ref _backendReconnectToken);
        DispatcherQueue.TryEnqueue(() => _ = ReconnectBackendAsync(backend, disconnected, token));
    }

    private async Task ReconnectBackendAsync(BackendSession backend, BackendDisconnectedEventArgs disconnected, int token)
    {
        var error = disconnected.Error;
        if (!ReferenceEquals(_backend, backend) || _workspace is null || token != _backendReconnectToken)
        {
            return;
        }

        _fileChangeSubscription?.Dispose();
        _fileChangeSubscription = null;
        // Whatever client was wired has lost its subscription here: the wiring below is done again in full.
        _wiredBackendClient = null;
        _watchTargetPath = null;
        _watchedPath = null;
        Interlocked.Increment(ref _watchRequestToken);
        CancelNetworkReconnectPrompt();
        CancelUtilityOperation();
        CancelArchiveOperation();
        // Not Reset(): that empties the list and cancels every row, a plugin's FTP, SFTP or Git work among
        // them, which the file service's restart does not touch. The Transfers window stays open on what is left.
        _transfer?.ResetForServiceRestart();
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
            await backend.RecoverAsync(disconnected.FailedClient);
            if (!ReferenceEquals(_backend, backend) || _workspace is null || token != _backendReconnectToken)
            {
                return;
            }

            WireBackendClient(backend);

            QueueWatchActiveDirectory();
            await _workspace.RefreshDrivesAsync();
            // The views the panes followed died with the old service; the new one can open them again.
            _workspace.RestoreListingViews();
            await _workspace.RefreshAffectedPanesAsync(VisiblePanePaths(_workspace));
            ShowMessage("SumaFile's file service reconnected", "SumaFile's file service is running again.", InfoBarSeverity.Success);
            // The transfers the old service was running were cut short. The new one is asked, as at start-up,
            // to clean up after them and to say what can be continued. Not awaited: it may wake a drive.
            _ = ReportInterruptedTransfersAsync(_workspace);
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

    // The client the file operations and the file-change subscription are on.
    private ISimpleFileIpc? _wiredBackendClient;

    /// <summary>
    /// The file service was started again. The window's own reconnect wires the new client itself; this is for a
    /// restart nobody announced: a request made after that reconnect failed starts the service by itself, and the
    /// file operations would stay on the client that was disposed.
    /// </summary>
    private void OnBackendClientChanged(object? sender, EventArgs e)
    {
        if (sender is not BackendSession backend)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_backend, backend) && _workspace is not null)
            {
                WireBackendClient(backend);
            }
        });
    }

    /// <summary>
    /// Puts the file operations and the file-change subscription on the session's current client. Does nothing
    /// when they are on it already, so the reconnect and <see cref="OnBackendClientChanged"/> may both call it.
    /// </summary>
    private void WireBackendClient(BackendSession backend)
    {
        if (backend.Client is not { } client || ReferenceEquals(client, _wiredBackendClient))
        {
            return;
        }

        _wiredBackendClient = client;
        _workspace?.FileOps?.ReplaceIpc(client);
        _sessionMemory?.Reload();
        // The restarted service has no plugin engines yet: drop them from ArchivePaths now, so the panes
        // inside those archives show the note, and the Changed raised when re-registration ends sees
        // the engines come back and re-lists them. Without this, ArchivePaths would keep the engines
        // from before the restart and that later refresh would see no change. Not awaited; refreshes
        // run one at a time, so a re-registration that wins the race only makes this one a no-op.
        _ = RefreshArchiveCapabilitiesAsync();
        // The restarted service knows no plugin archive engines. Not awaited: against a stuck service the
        // attempts take about 50 s, and the refreshes and the message below must not wait for them. The
        // Changed it raises when done refreshes the archive capabilities.
        if (_pluginIntegration.Manager is { } manager)
        {
            _ = PluginIntegrationController.ObserveAsync(manager.ReregisterArchiveEnginesAsync(_pluginIntegration.Token));
        }

        _fileChangeSubscription?.Dispose();
        _fileChangeSubscription = client.On<FileChangeEvent>(Protocol.FileChangeEvent, OnFileChange);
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
#if DEBUG
            _workspace.Navigator.Timing?.Invoke("sync");
#endif
            PresentFileListChoices(_workspace.Settings);
            SyncFromWorkspaceCore();
#if DEBUG
            _workspace.Navigator.Timing?.Invoke("synced");
#endif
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

        var selected = new HashSet<string>(list.SelectedItems.OfType<FileRow>().Select(row => row.Path), StringComparer.Ordinal);
        var renamed = new HashSet<string>(StringComparer.Ordinal);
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

        LeaveFolder(_workspace, PaneId.Primary);
        LeaveFolder(_workspace, PaneId.Secondary);
        _search?.CheckSearchRootDrift();
        // Changing the address text can force synchronous layout in WinUI.
        // Finish that before replacing the row source and rebuilding the tabs.
        SyncOmnibarFromWorkspace();
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("omni");
#endif

        _activeSyncCutPaths = _workspace.Clipboard is { Operation: ClipboardOperation.Cut, HasItems: true } cutClipboard
            ? new HashSet<string>(cutClipboard.SourcePaths, StringComparer.Ordinal)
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
                SyncPaneRows(PaneId.Primary, PrimaryFiles, PrimaryDetailsFileList, PrimaryFileList);
#if DEBUG
                _workspace.Navigator.Timing?.Invoke("rows");
#endif
            }
            finally
            {
                PrimaryDetailsFileList.EndUpdate();
            }

            SelectRenamedRows(PrimaryFileList, PrimaryFiles, primaryRenamed);
#if DEBUG
            _workspace.Navigator.Timing?.Invoke("rows-bound");
#endif

            var secondaryActive = _workspace.DualPaneEnabled || _search?.IsActiveForPane(PaneId.Secondary) == true;
            if (secondaryActive)
            {
                var secondaryRenames = _workspace.TakeRenamedPaths(PaneId.Secondary);
                var secondaryRenamed = RenamedSelection(SecondaryFileList, secondaryRenames);
                SecondaryDetailsFileList.BeginUpdate();
                try
                {
                    SecondaryDetailsFileList.FollowRenames(secondaryRenames);
                    SyncPaneRows(PaneId.Secondary, SecondaryFiles, SecondaryDetailsFileList, SecondaryFileList);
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
                    SecondaryDetailsFileList.ItemsSource = SecondaryFiles;
                    SecondaryFileList.ItemsSource = SecondaryFiles;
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
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("breadcrumbs");
#endif
        RebuildTabs(PrimaryTabHost, PaneId.Primary);
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("tabs");
#endif
        if (_workspace.DualPaneEnabled)
        {
            RebuildBreadcrumbs(SecondaryBreadcrumbHost, _workspace.Secondary.Breadcrumbs, PaneId.Secondary);
            RebuildTabs(SecondaryTabHost, PaneId.Secondary);
        }

        _toolbar?.SyncFromWorkspace();
        ActiveProvider?.UpdateLocalTarget();
        ApplyCommandSurfaceLayout();
        // Every sync, which follows every decoration change too: plugin toolbar `when` reads the active pane's
        // selection and decorations, which change without changing the overflow set.
        ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow);
        ApplyToolbarState();
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("toolbar");
#endif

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
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("sidebar");
#endif
        ApplyPreviewVisibility();
        ApplyDualPaneLayout();
        ApplyFileListViewPresentation();
        ApplyFileListThumbnailPolicy();
        ApplyColumnWidths();
        ApplyTheme(_workspace.Settings.Theme);
        UpdateEmptyStates();
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("view");
#endif

        SidebarTargetSwitch.Visibility = _workspace.DualPaneEnabled ? Visibility.Visible : Visibility.Collapsed;
        HighlightSidebarTarget();
        HighlightActivePane();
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
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("selected");
#endif
        SelectRow(PaneId.Secondary, _workspace.Secondary.SelectedPath);
        EnterFolder(_workspace, PaneId.Primary);
        EnterFolder(_workspace, PaneId.Secondary);
        UpdateSelectionStatus();
#if DEBUG
        _workspace.Navigator.Timing?.Invoke("selection");
#endif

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

    private Task RunUiActionAsync(string title, Func<Task> action, Action<string>? showInline = null,
        [CallerMemberName] string caller = "") => _uiActions.RunAsync(title, action, showInline, caller);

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

    private void QueueWatchActiveDirectory()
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
        _refreshOnceWatched.IntersectWith(paths);
        var token = Interlocked.Increment(ref _watchRequestToken);
        _ = WatchDirectoriesCoreAsync(paths, targetSignature, token);
    }

    private async Task WatchDirectoriesCoreAsync(string[] paths, string targetSignature, int token)
    {
        string[] refresh = [];
        await _watchGate.WaitAsync();
        try
        {
            if (token != _watchRequestToken || _workspace?.FileOps is null)
            {
                return;
            }

            await _workspace.FileOps.WatchDirectoriesAsync(paths);
            if (token == _watchRequestToken
                && string.Equals(targetSignature, _watchTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                _watchesEstablished++;
                _watchedPath = paths.Length > 0 ? paths[0] : null;
                refresh = [.. _refreshOnceWatched];
                _refreshOnceWatched.Clear();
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

        if (_workspace is not null && refresh.Length > 0)
        {
            try
            {
                await _workspace.RefreshAffectedPanesAsync(refresh);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                SetStatusText(exception.Message);
            }
        }
    }

    private void OnFileChange(FileChangeEvent change)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_workspace is null || string.IsNullOrEmpty(_watchTargetPath))
            {
                return;
            }

            NoticeWorkflowArrival(change);
            if (string.Equals(change.Kind, FileChangeEvent.Gone, StringComparison.Ordinal))
            {
                _ = LeaveGoneFolderAsync(change.Path);
                return;
            }

            var affectedPaths = FileChangeAffectedPaths(change.Path);
            FileListThumbnailHost.InvalidatePath(ThumbnailCacheKey.InvalidationRoot(change.Path, change.Kind));
            // The preview follows the file even when it was selected in a search.
            // An overflow event names just the directory. The stamp check after
            // the quiet period keeps unrelated edits from reloading the preview.
            if (_previewPresenter.CurrentPath is { Length: > 0 } previewPath
                && (string.Equals(change.Path, previewPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(change.Path, PathRules.GetParentPath(previewPath), StringComparison.OrdinalIgnoreCase)))
            {
                _previewPresenter.ReloadIfChanged();
            }

            var affectedPanes = _workspace.AffectedVisiblePanes(affectedPaths);
            if (affectedPanes.Count == 0)
            {
                return;
            }

            // The listing reflects background changes. Preserve any operation result or error on
            // the status bar instead of replacing it with a stream of raw watcher events.

            // A pane whose rows follow the service's view of the changed folder is told which rows moved by the
            // view itself: listing the folder again would only repeat that. The same holds for a change of the
            // pane's own folder ("more changed here than is listed"): the service reads the folder again for its
            // view and sends what differs.
            var changedFolder = PathRules.GetParentPath(change.Path);
            // Search owns the rows of its pane only. The other pane can still need a refresh.
            if (affectedPanes.All(pane =>
                    _search?.IsActiveForPane(pane) == true ||
                    _workspace.FollowsListingView(pane, changedFolder) || _workspace.FollowsListingView(pane, change.Path)))
            {
                return;
            }

            _ = _folderRefresh.EnqueueAsync(affectedPaths);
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
            FileListThumbnailHost.InvalidatePath(path);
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
            _refreshOnceWatched.Add(path);
            _watchTargetPath = null;
            QueueWatchActiveDirectory();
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

    /// <summary>
    /// What a close saves, saved before the in-app update: its setup ends this process without a close.
    /// </summary>
    private async Task SaveBeforeUpdateAsync()
    {
        SaveWindowPlacement();
        if (_workspace is { IsIndependentWindow: false } workspace)
        {
            await workspace.SaveWorkspaceLayoutAsync();
            await workspace.SaveUiSettingsAsync();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _uiActions.Close();
        SaveWindowPlacement();
        _sessionMemory?.Dispose();
        _nameMonitor?.Dispose();
        _seek?.Cancel();
        foreach (var selection in _rangeLoads.Values.ToArray()) selection.Cancel();
        Interlocked.Increment(ref _watchRequestToken);
        Interlocked.Increment(ref _backendReconnectToken);
        _folderRefresh.Close();
        Interlocked.Increment(ref _viewIconSizeSaveToken);
        _previewPresenter.CancelPending();
        CancelNetworkReconnectPrompt();
        _fileOperationDialogs.CloseSettingsWindow();
        _help?.Close();
        _advancedRenameWindow?.Close();
        foreach (var viewer in _viewers.ToArray()) viewer.Close();
        foreach (var checksums in _checksumWindows.ToArray()) checksums.Close();
        foreach (var parts in _partsWindows.ToArray()) parts.RequestClose();
        _folderBranch?.Hide();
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
        RetireProviderPanes([]);
        ClosePluginWindows();
        _search?.ClearState(notifyHost: false);
        _windowLayout.Close();
        StopWorkspaceSyncTimer();
        CancelViewportReport();
        CancelStartupNavigation();
        _watchTargetPath = null;
        _watchedPath = null;

        await RunUiActionAsync("Close SumaFile", async () =>
            await CleanupSessionAsync(saveWorkspace: true, unwatchDirectory: true));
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
                if (saveWorkspace && !workspace.IsIndependentWindow)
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
            CancelPosition(PaneId.Primary);
            CancelPosition(PaneId.Secondary);
            _folderPositions.Clear();
            _workspace = null;
        }

        // Before the service goes: plugin settings go through it, and backends must die with the window.
        await DisposePluginsAsync();

        if (_backend is not null)
        {
            var backend = _backend;
            _backend = null;
            backend.Disconnected -= OnBackendDisconnected;
            backend.ClientChanged -= OnBackendClientChanged;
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


}
