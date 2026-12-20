#if DEBUG
using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;
using SimpleFile.PluginSdk;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SimpleFile.App;

// Only the adapters access private window state. The runner owns scenario selection, timing,
// assertions, reporting and cleanup. An ordinary Debug launch constructs no probes.
public sealed partial class MainWindow
{
    private static string? UiSmokeRoot() => UiSmokeDriver.UiSmokeRoot();

    private Task<bool> RunUiSmokeIfRequestedAsync() => UiSmokeRoot() is null
        ? Task.FromResult(false)
        : new UiSmokeDriver(new WindowProbe(this)).RunUiSmokeIfRequestedAsync();

    private sealed class WindowProbe(MainWindow owner) : IWindowProbe
    {
        public Window Owner { get; } = owner;
        public ISessionSmokeProbe Session { get; } = new SessionSmokeProbe(owner);
        public ILayoutSmokeProbe Layout { get; } = new LayoutSmokeProbe(owner);
        public IPanesSmokeProbe Panes { get; } = new PanesSmokeProbe(owner);
        public INavigationSmokeProbe Navigation { get; } = new NavigationSmokeProbe(owner);
        public ISelectionSmokeProbe Selection { get; } = new SelectionSmokeProbe(owner);
        public ICommandsSmokeProbe Commands { get; } = new CommandsSmokeProbe(owner);
        public IFilesSmokeProbe Files { get; } = new FilesSmokeProbe(owner);
        public ITransfersSmokeProbe Transfers { get; } = new TransfersSmokeProbe(owner);
        public IPromptsSmokeProbe Prompts { get; } = new PromptsSmokeProbe(owner);
        public IPluginsSmokeProbe Plugins { get; } = new PluginsSmokeProbe(owner);
        public IPreviewSmokeProbe Preview { get; } = new PreviewSmokeProbe(owner);
        public ISearchSmokeProbe Search { get; } = new SearchSmokeProbe(owner);
        public IToolsSmokeProbe Tools { get; } = new ToolsSmokeProbe(owner);
    }

    private sealed class SessionSmokeProbe(MainWindow owner) : ISessionSmokeProbe
    {
        public BackendSession? Backend => owner._backend;
        public SessionMemory? SessionMemory => owner._sessionMemory;
        public SemaphoreSlim WatchGate => owner._watchGate;
        public int WatchRequestToken => owner._watchRequestToken;
        public string? WatchTargetPath => owner._watchTargetPath;
        public string? WatchedPath => owner._watchedPath;
        public int WatchesEstablished => owner._watchesEstablished;
        public ExplorerWorkspace? Workspace => owner._workspace;
        public Task CleanupSessionAsync(bool saveWorkspace, bool unwatchDirectory) =>
            owner.CleanupSessionAsync(saveWorkspace, unwatchDirectory);
        public void DispatchToUi(Action action) => owner.DispatchToUi(action);
        public void SyncFromWorkspace() => owner.SyncFromWorkspace();
    }

    private sealed class LayoutSmokeProbe(MainWindow owner) : ILayoutSmokeProbe
    {
        public ListView BookmarksList => owner.BookmarksList;
        public TextBlock CountText => owner.CountText;
        public Grid ExplorerContentGrid => owner.ExplorerContentGrid;
        public Grid FilePaneShell => owner.FilePaneShell;
        public ListView FolderTreeList => owner.FolderTreeList;
        public StackPanel FolderTreeSection => owner.FolderTreeSection;
        public InfoBar MessageBar => owner.MessageBar;
        public Grid PanesAndPanelGrid => owner.PanesAndPanelGrid;
        public Grid RootGrid => owner.RootGrid;
        public ColumnDefinition SidebarColumn => owner.SidebarColumn;
        public SidebarView SidebarPanel => owner.SidebarPanel;
        public void ApplyDualPaneLayout() => owner.ApplyDualPaneLayout();
        public void ApplySidebarLayout() => owner.ApplySidebarLayout();
        public void ApplyTheme(string? theme) => owner.ApplyTheme(theme);
        public Brush Brush(string key) => owner.Brush(key);
        public void OnRefreshFolderTree(object sender, RoutedEventArgs e) => owner.OnRefreshFolderTree(sender, e);
        public Task TogglePaneLinkAsync() => owner.TogglePaneLinkAsync();
        public Task ToggleSidebarAsync() => owner.ToggleSidebarAsync();
    }

    private sealed class PanesSmokeProbe(MainWindow owner) : IPanesSmokeProbe
    {
        public FileContainerCache FileContainers => owner._fileContainers;
        public FolderVisit? LeftVisit => owner._leftFolder.Visit;
        public bool RestoringLeftFolder => owner._leftFolder.Restore is not null;
        public Grid PrimaryColumnHeader => owner.PrimaryColumnHeader;
        public DetailsFileListView PrimaryDetailsFileList => owner.PrimaryDetailsFileList;
        public ListView PrimaryFileList => owner.PrimaryFileList;
        public Grid PrimaryFileViewport => owner.PrimaryFileViewport;
        public ObservableCollection<FileRow> PrimaryFiles => owner.PrimaryFiles;
        public Rectangle PrimaryMarqueeRect => owner.PrimaryMarqueeRect;
        public PaneView PrimaryPane => owner.PrimaryPane;
        public Grid PrimaryPaneRoot => owner.PrimaryPaneRoot;
        public bool IsLoadingRange(PaneId pane) => owner._rangeLoads.ContainsKey(pane);
        public DetailsFileListView SecondaryDetailsFileList => owner.SecondaryDetailsFileList;
        public ListView SecondaryFileList => owner.SecondaryFileList;
        public Grid SecondaryFileViewport => owner.SecondaryFileViewport;
        public ObservableCollection<FileRow> SecondaryFiles => owner.SecondaryFiles;
        public PaneView SecondaryPane => owner.SecondaryPane;
        public Grid SecondaryPaneRoot => owner.SecondaryPaneRoot;
        public void ApplyColumnWidths() => owner.ApplyColumnWidths();
        public void ApplyFileListViewPresentation() => owner.ApplyFileListViewPresentation();
        public string EffectiveFileListViewForPane(PaneId pane) => owner.EffectiveFileListViewForPane(pane);
        public T? FindDescendant<T>(DependencyObject root) where T : class => MainWindow.FindDescendant<T>(root);
        public int FirstFileIndex(ListViewBase view) => MainWindow.FirstFileIndex(view);
        public DetailsFileListView? MarqueeDetails(PaneId pane) => owner.MarqueeDetails(pane);
        public (ListViewBase List, Canvas Canvas, Rectangle Rect) MarqueeParts(PaneId pane) =>
            owner.MarqueeParts(pane);
        public void MoveColumnBy(PaneId pane, string columnId, int delta) => owner.MoveColumnBy(pane, columnId, delta);
        public bool SameFileRow(FileRow left, FileRow right) => MainWindow.SameFileRow(left, right);
        public double? VerticalPosition(ListViewBase list, int index) => MainWindow.VerticalPosition(list, index);
    }

    private sealed class NavigationSmokeProbe(MainWindow owner) : INavigationSmokeProbe
    {
        public ProviderPaneView? ActiveProvider => owner.ActiveProvider;
        public (FrameworkElement Element, Brush? Background)? DropTargetChrome => owner._dropTargetChrome;
        public bool EditingPrimaryPath => owner._editingPrimaryPath;
        public Flyout? FolderBranch => owner._breadcrumbs.FolderPicker;
        public bool OmnibarFocused => owner._omnibarFocused;
        public Grid OmnibarHost => owner.OmnibarHost;
        public TextBox OmnibarInput => owner.OmnibarInput;
        public ListView? PathSuggestList => owner._pathSuggestList;
        public StackPanel PrimaryBreadcrumbHost => owner.PrimaryPane.BreadcrumbHost;
        public ScrollViewer PrimaryBreadcrumbScroller => owner.PrimaryBreadcrumbScroller;
        public TextBox PrimaryPathInput => owner.PrimaryPathInput;
        public StackPanel PrimaryTabHost => owner.PrimaryTabHost;
        public string[] ProviderLocalSelection => owner.ProviderLocalSelection;
        public TextBox? SuggestBox => owner._suggestBox;
        public IReadOnlyList<OmnibarSuggestion> Suggestions => owner._suggestions;
        public bool SuggestionsOpen => owner._suggestionsOpen;
        public void BeginPathEdit(PaneId pane) => owner.BeginPathEdit(pane);
        public Task CloseProviderPaneAsync(ProviderPaneView pane) => owner.CloseProviderPaneAsync(pane);
        public string? DropPathOf(object? tag) => owner.DropPathOf(tag);
        public void EndPathEdit(PaneId pane, bool reset) => owner.EndPathEdit(pane, reset);
        public void FocusOmnibar(OmnibarMode mode) => owner.FocusOmnibar(mode);
        public void HidePathSuggestions() => owner.HidePathSuggestions();
        public Task OpenWindowAsync(PaneId pane, string tab, bool detach, Action<Process>? started = null) =>
            owner.OpenWindowAsync(new PaneTab(pane, tab), detach, started);
        public Task ReturnToFolderAsync(PaneId pane) => owner.ReturnToFolderAsync(pane);
        public void SetOmnibarMode(OmnibarMode mode, bool focus) => owner.SetOmnibarMode(mode, focus);
        public string? TabId(object? tag) => tag is PaneTab tab ? tab.TabId : null;
        public string? PrimaryBreadcrumbPath(object? tag) => tag is PanePath { Pane: PaneId.Primary } path ? path.Path : null;
        public string? BranchFolder(object? tag) => tag is SimpleFile.App.FolderBranch branch ? branch.Folder : null;
    }

    private sealed class SelectionSmokeProbe(MainWindow owner) : ISelectionSmokeProbe
    {
        public FileRow? ActiveSelectedRow => owner.ActiveSelectedRow;
        public IReadOnlyList<FileRow> ActiveSelectedRows => owner.ActiveSelectedRows;
        public FileRowView? InlineRenameView => owner._inlineRenameView;
        public bool IsInlineRenameActive => owner.IsInlineRenameActive;
        public string[]? SelectedPaths => owner.SelectedPaths;
        public void ClearSelectionForPane(PaneId pane) => owner.ClearSelectionForPane(pane);
        public bool IsFileListFocused() => owner.IsFileListFocused();
        public Task RevealListedPathAsync(ExplorerWorkspace workspace, PaneId pane, string target) =>
            owner.RevealListedPathAsync(workspace, pane, target);
        public void SelectAllActiveFileList() => owner.SelectAllActiveFileList();
        public void SelectRow(PaneId pane, string? path, bool replaceSelection = false) =>
            owner.SelectRow(pane, path, replaceSelection);
        public IReadOnlyList<FileRow> SelectedRowsForPane(PaneId pane) => owner.SelectedRowsForPane(pane);
        public bool TryBeginInlineRename() => owner.TryBeginInlineRename();
    }

    private sealed class CommandsSmokeProbe(MainWindow owner) : ICommandsSmokeProbe
    {
        public void InvalidateToolbar() => owner._appliedPrimaryToolbarSignature = null;
        public TextBlock CommandPaletteEmpty => owner.CommandPaletteEmpty;
        public TextBox CommandPaletteInput => owner.CommandPaletteInput;
        public ListView CommandPaletteList => owner.CommandPaletteList;
        public bool CommandPaletteOpen => owner._commandPaletteOpen;
        public Border CommandPalettePanel => owner.CommandPalettePanel;
        public IReadOnlyList<AppCommand> PaletteCommands => owner.Palette.Commands;
        public Button PrimaryMoreButton => owner.PrimaryMoreButton;
        public IReadOnlyDictionary<string, FrameworkElement> PrimaryToolbarActionElements =>
            owner._primaryToolbarActionElements;
        public IReadOnlySet<string> PrimaryToolbarOverflow => owner._primaryToolbarOverflow;
        public PrimaryToolbarView PrimaryToolbarPanel => owner.PrimaryToolbarPanel;
        public void ApplyCommandSurfaceLayout() => owner.ApplyCommandSurfaceLayout();
        public ContextMenuRequest BuildContextMenuRequest(IReadOnlyList<FileRow> selected,
            IReadOnlyCollection<string>? overflowedToolbarIds = null, bool forWhenOnly = false) =>
            owner.BuildContextMenuRequest(selected, overflowedToolbarIds, forWhenOnly);
        public void CloseCommandPalette() => owner.CloseCommandPalette();
        public void OnGeneratedToolbarCommandClick(object sender, RoutedEventArgs e) =>
            owner.OnGeneratedToolbarCommandClick(sender, e);
        public void OpenCommandPalette(string initialQuery = "") => owner.OpenCommandPalette(initialQuery);
        public bool PluginToolbarWhenAllows(string actionId, ref ContextMenuRequest? request) =>
            owner.PluginToolbarWhenAllows(actionId, ref request);
        public void RefreshCommandPalette(string query) => owner.RefreshCommandPalette(query);
        public Task RunAppCommandAsync(string id) => owner.RunAppCommandAsync(id);
        public Task RunKeyboardShortcutAsync(string commandId) => owner.RunKeyboardShortcutAsync(commandId);
        public string? ShortcutLabelFor(string commandOrMenuId) => owner.ShortcutLabelFor(commandOrMenuId);
    }

    private sealed class FilesSmokeProbe(MainWindow owner) : IFilesSmokeProbe
    {
        public AdvancedRenameDialog? AdvancedRenameWindow => owner._advancedRenameWindow;
        public SettingsWindowHost SettingsHost => owner._settingsHost;
        public FileOperationDialogService FileOperationDialogs => owner._fileOperationDialogs;
        public Task<UnpackCollisionAnswer?> AskAboutUnpackCollisionsAsync(int folders,
            UnpackCollisions collisions) =>
            owner.AskAboutUnpackCollisionsAsync(folders, collisions);
        public Task ExportFileListAsync(Func<Action<string>>? beginCopy = null) =>
            owner.ExportFileListAsync(beginCopy);
        public Task PasteAsFileAsync(string? destination = null, DataPackageView? provided = null) =>
            owner.PasteAsFileAsync(destination, provided);
        public Task PasteAsLinksFromClipboard(string kind, string? destinationOverride = null) =>
            owner.PasteAsLinksFromClipboard(kind, destinationOverride);
        public Task<string?> PickFolderAsync(string? defaultPath) => owner.PickFolderAsync(defaultPath);
        public Task<ClipboardDocument> ReadDocumentAsync(DataPackageView view, CancellationToken token) =>
            MainWindow.ReadDocumentAsync(view, token);
        public async Task<SmokeClipboardFiles?> ReadFilePackageAsync(DataPackageView content,
            CancellationToken token) =>
            await MainWindow.ReadFilePackageAsync(content, token) is { } offer
                ? new SmokeClipboardFiles(offer.Operation, offer.SourcePaths) : null;
        public Task<T> ReadPackageAsync<T>(DataPackageView content, Func<DataPackageView, CancellationToken,
            Task<T>> read, int seconds = 8) =>
            MainWindow.ReadPackageAsync<T>(content, read, seconds);
        public Task RedoLastAsync() => owner.RedoLastAsync();
        public Task<List<IStorageItem>> ResolveStorageItemsAsync(string[] paths, bool[] folders) =>
            MainWindow.ResolveStorageItemsAsync(paths, folders);
        public Task<int> RunShellMenuAsync(ShellMenuRequest request) => MainWindow.RunShellMenuAsync(request);
        public Task TrashSelected() => owner.TrashSelected();
        public Task UndoLastAsync() => owner.UndoLastAsync();
    }

    private sealed class TransfersSmokeProbe(MainWindow owner) : ITransfersSmokeProbe
    {
        public ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>> ContinueOffer => owner._continueOffer;
        public bool SavingQueue => owner._queueWrites.Count > 0;
        public TransferQueueStore SavedTransfers => owner._savedTransfers;
        public TransferManagerViewModel? Transfer => owner._transfer;
        public TransferProgressWindow? TransferProgressWindow => owner._transferProgressWindow;
        public void CloseTransferProgressWindow() => owner.CloseTransferProgressWindow();
        public SyncControl CreateSyncControl(SyncPair pair) => owner.CreateSyncControl(pair);
        public TransferOperationViewModel? EnqueueArchiveTransfer(ArchiveTransferRequest request) =>
            owner.EnqueueArchiveTransfer(request);
        public void OfferToContinue(string title, string message, InfoBarSeverity severity,
            IReadOnlyList<InterruptedTransferContinuation> continuations) =>
            owner.OfferToContinue(title, message, severity, continuations);
        public void OnTransferRetryRequested(TransferOperationViewModel operation) =>
            owner.OnTransferRetryRequested(operation);
        public TransferOperationViewModel QueueSync(ExplorerWorkspace workspace, FileOperationService service,
            TransferManagerViewModel transfers, SyncPlan plan, SyncApproval approval, bool saved) =>
            owner.QueueSync(workspace, service, transfers, plan, approval, saved);
        public Task ReportInterruptedTransfersAsync(ExplorerWorkspace workspace) =>
            owner.ReportInterruptedTransfersAsync(workspace);
        public Task ResumeSavedTransferAsync(Guid id, InterruptedTransferContinuation? recovery = null,
            SavedTransfer? reviewed = null, TransferOperationViewModel? retry = null) =>
            owner.ResumeSavedTransferAsync(id, recovery, reviewed, retry);
        public Task ShowSyncAsync(SyncPair? pair = null, bool preview = false) => owner.ShowSyncAsync(pair, preview);
        public void ShowTransferProgressWindow(bool activate = true) => owner.ShowTransferProgressWindow(activate);
        public async Task<TransferOperationStatus?> TransferWithConflictAsync(string[] sources, string destination,
            bool move, TransferItemRequest[]? startItems = null, IReadOnlyList<TransferKept>? kept = null,
            string? decidedAction = null, TransferTicket? restored = null, TransferTarget? chosen = null,
            TransferPolicy? retryPolicy = null) =>
            (await owner.TransferWithConflictAsync(sources, destination, move, startItems, kept, decidedAction,
                restored, chosen, retryPolicy)) switch
            {
                TransferRunStatus.NoOp => null,
                TransferRunStatus.Completed => TransferOperationStatus.Completed,
                TransferRunStatus.Failed => TransferOperationStatus.Failed,
                TransferRunStatus.Skipped => TransferOperationStatus.Skipped,
                TransferRunStatus.Cancelled => TransferOperationStatus.Cancelled,
                _ => throw new InvalidOperationException("Unknown transfer result."),
            };
    }

    private sealed class PromptsSmokeProbe(MainWindow owner) : IPromptsSmokeProbe
    {
        public Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move,
            CancellationToken cancellationToken) =>
            owner.CreateTransferPrompts().AskAboutPreflightAsync(lines, move, cancellationToken);
        public async Task<bool?> AskAboutSavedScanAsync(SavedScans saved, int selected,
            CancellationToken cancellationToken) =>
            (await owner.CreateTransferPrompts().AskAboutSavedScanAsync(saved, selected, cancellationToken)) switch
            {
                SavedScanChoice.ReadEverything => false,
                SavedScanChoice.SkipFinished => true,
                _ => null,
            };
        public Task<ImageSource?> LoadConflictThumbnailAsync(string path, CancellationToken token) =>
            owner.LoadConflictThumbnailAsync(path, token);
        public Task<string?> PromptConflictActionAsync(string destination, IReadOnlyList<string> conflicts,
            bool move, string[] sources, TransferConflictSession session, CancellationToken cancellationToken,
            string? existingConflictPath = null, ConflictDialog? reuse = null, (int Index,
            int Count)? position = null, bool allowReplace = true, string? incomingConflictPath = null,
            bool links = false) =>
            session.ChooseAsync(owner.CreateTransferPrompts(reuse), new TransferConflictRequest(destination,
                conflicts, move, sources, existingConflictPath, position, allowReplace, incomingConflictPath, links),
                cancellationToken);
        public async Task<bool?> PromptRetryFailedTransfersAsync(IReadOnlyList<TransferFailure> errors, bool move,
            int notStarted, IReadOnlyList<TransferKept> kept, CancellationToken cancellationToken) =>
            (await owner.CreateTransferPrompts().PromptRetryFailedTransfersAsync(errors, move, notStarted, kept,
                cancellationToken)) switch
            {
                TransferRetryChoice.Retry => true,
                TransferRetryChoice.Skip => false,
                _ => null,
            };
        public Task<TransferItemRequest[]> ReviewMetadataLossAsync(IReadOnlyList<TransferFailure> files, bool move,
            CancellationToken cancellationToken) =>
            TransferMetadataDecisions.ReviewAsync(owner.CreateTransferPrompts(), files, move, cancellationToken);
        public Task<string?> ShowComparisonAsync(TransferComparison found, string destination,
            CancellationToken cancellationToken, Func<string?, Task<string?>>? pickFolder = null) =>
            owner.ShowComparisonAsync(found, destination, cancellationToken, pickFolder);
    }

    private sealed class PluginsSmokeProbe(MainWindow owner) : IPluginsSmokeProbe
    {
        public CancellationToken PluginToken => owner._pluginIntegration.Token;
        public Border PluginPanelBottomHost => owner.PluginPanelBottomHost;
        public Grid PluginPanelBottomRegion => owner.PluginPanelBottomRegion;
        public IReadOnlyDictionary<string, PluginPanelChrome> PluginPanelChromes => owner._panelHost.Chromes;
        public ColumnDefinition PluginPanelRightColumn => owner.PluginPanelRightColumn;
        public Border PluginPanelRightRegion => owner.PluginPanelRightRegion;
        public PluginPanelWindow? PluginPanelWindow => owner._panelHost.DetachedWindow;
        public IReadOnlyList<PluginPanel> PluginPanels => owner._panelHost.Panels;
        public IEnumerable<SmokeSidebarSection> Sections =>
            owner._pluginSidebar.Sections;
        public StackPanel PluginSectionsHost => owner.SidebarPanel.PluginSections;
        public PluginManager? Plugins => owner._pluginIntegration.Manager;
        public PluginPanel? ShownPluginPanel => owner._panelHost.Shown;
        public bool StartedWithoutPlugins => MainWindow.StartedWithoutPlugins;
        public IPluginPanels CreatePluginPanels(string pluginId) => owner._panelHost.CreatePluginPanels(pluginId);
        public double CurrentPluginPanelBottomHeight() => owner._panelHost.CurrentPluginPanelBottomHeight();
        public double CurrentPluginPanelRightWidth() => owner._panelHost.CurrentPluginPanelRightWidth();
        public void HidePluginPanel() => owner._panelHost.HidePluginPanel();
        public Task LoadPluginPanelBodyAsync(PluginPanelChrome chrome, int presentation, bool detached,
            PluginPanelWindow? window = null) =>
            owner._panelHost.ProbeBodyLoadAsync(chrome, presentation, detached, window);
        public PluginWindowHost? PluginWindowHostFor(string pluginId) => owner._pluginIntegration.PluginWindowHostFor(pluginId);
        public void ResizePluginPanelBy(double delta) => owner._panelHost.ResizePluginPanelBy(delta);
        public Task ShowMarketplaceAsync() => owner.ShowMarketplaceAsync();
        public Task ShowPluginPanelAsync(string pluginId, string panelId) =>
            owner._panelHost.ShowPluginPanelAsync(pluginId, panelId);
    }

    private sealed class PreviewSmokeProbe(MainWindow owner) : IPreviewSmokeProbe
    {
        public void SettleEmptyPreview() => owner._previewEmptySettled = true;
        public void ClearManualExpansion() => owner._previewManuallyExpanded = false;
        public PreviewPaneView PreviewPanel => owner.PreviewPanel;
        public PreviewPresenter PreviewPresenter => owner._previewPresenter;
        public Button PreviewRail => owner.PreviewRail;
        public TextBlock PreviewSubtitle => owner.PreviewSubtitle;
        public TextBox PreviewTextBox => owner.PreviewTextBox;
        public void ApplyFileListThumbnailPolicy() => owner.ApplyFileListThumbnailPolicy();
        public void ApplyPreviewVisibility() => owner.ApplyPreviewVisibility();
        public Task<byte[]> LoadFileListImageThumbnailAsync(string path, uint size,
            CancellationToken cancellationToken) =>
            owner.LoadFileListImageThumbnailAsync(path, size, cancellationToken);
        public Task<byte[]> LoadFileListVideoThumbnailAsync(string path, uint size, int positionPercent,
            CancellationToken cancellationToken) =>
            owner.LoadFileListVideoThumbnailAsync(path, size, positionPercent, cancellationToken);
        public Task<(UIElement Body, Action? Cleanup)> LoadQuickLookBodyAsync(FileRow row,
            FileOperationService? fileOps, ExplorerWorkspace? workspace, double width, double previewHeight,
            CancellationToken cancellationToken) =>
            QuickLookPresenter.LoadQuickLookBodyAsync(row, fileOps, workspace, width, previewHeight, cancellationToken);
        public void QueuePreviewFromSelection() => owner.QueuePreviewFromSelection();
        public Task ShowQuickLookAsync() => owner.ShowQuickLookAsync();
    }

    private sealed class SearchSmokeProbe(MainWindow owner) : ISearchSmokeProbe
    {
        public FolderFilterPreset[] FolderFilters => owner._folderFilters;
        public FileNameCatalog NameCatalog => owner._nameCatalog;
        public FileNameMonitor NameMonitor => owner.NameMonitor;
        public SearchViewModel? Search => owner._search;
        public SelectionPreset[] SelectionPresets => owner._selectionPresets;
        public Guid ActiveCollection(PaneId pane) => owner.ActiveCollection(pane);
        public void ClearSearchState() => owner.ClearSearchState();
        public Task FindEverywhereAsync(string initial, XamlRoot? root = null, Func<Task<string?>>? choose = null,
            bool showLocations = false) =>
            owner.FindEverywhereAsync(initial, root, choose, showLocations);
        public Task OpenCollectionShortcutAsync(Guid id, PaneId? requested = null,
            ResultProjection? projection = null) =>
            owner.OpenCollectionShortcutAsync(id, requested, projection);
        public Task OpenFolderFiltersAsync(string? command = null) => owner.OpenFolderFiltersAsync(command);
        public Task RefineSearchAsync() => owner.RefineSearchAsync();
        public Task SaveSearchAsSmartFolderAsync() => owner.SaveSearchAsSmartFolderAsync();
        public Task StartSearchAsync(PaneId? requestedPane = null) => owner.StartSearchAsync(requestedPane);
    }

    private sealed class ToolsSmokeProbe(MainWindow owner) : IToolsSmokeProbe
    {
        public IReadOnlySet<Guid> ActiveWorkflowShortcuts => owner._activeWorkflowShortcuts;
        public IReadOnlySet<ChecksumWindow> ChecksumWindows => owner._checksumWindows;
        public HelpWindow? Help => owner._help;
        public bool HomeOpen => owner.HomeOpen;
        public HomePreferences HomePreferences => owner._homePreferences;
        public ContentControl HomeSurface => owner.HomeSurface;
        public IReadOnlySet<FilePartsWindow> PartsWindows => owner._partsWindows;
        public WorkspaceProfilePresenter ProfilePresenter => owner.ProfilePresenter;
        public IReadOnlySet<FileInspectorWindow> Viewers => owner._viewers;
        public IReadOnlySet<string> Arrivals(Guid workflowId) => owner._workflowArrivals[workflowId];
        public StackPanel WorkflowButtons => owner.WorkflowButtons;
        public IReadOnlyList<Workflow> Workflows => owner._workflows;
        public void CloseHome() => owner.CloseHome();
        public Task CustomizeHomeAsync() => owner.CustomizeHomeAsync();
        public Task ReloadWorkflowsAsync(FileOperationService service) => owner.ReloadWorkflowsAsync(service);
        public Task ShowHomeAsync() => owner.ShowHomeAsync();
        public Task ShowOperationHistoryAsync() => owner.ShowOperationHistoryAsync();
        public Task ShowReviewCatalogAsync(Func<string?, Task<string?>> pickFolder) =>
            owner.ShowReviewCatalogAsync(pickFolder);
        public Task ShowWorkflowsAsync() => owner.ShowWorkflowsAsync();
    }
}
#endif
