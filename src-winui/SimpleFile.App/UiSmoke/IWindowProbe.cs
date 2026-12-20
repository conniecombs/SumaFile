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

// The in-process smoke scenarios need the actual window, plus targeted observations and actions
// for each feature. No production members become public for the harness.
internal interface IWindowProbe
{
    Window Owner { get; }
    ISessionSmokeProbe Session { get; }
    ILayoutSmokeProbe Layout { get; }
    IPanesSmokeProbe Panes { get; }
    INavigationSmokeProbe Navigation { get; }
    ISelectionSmokeProbe Selection { get; }
    ICommandsSmokeProbe Commands { get; }
    IFilesSmokeProbe Files { get; }
    ITransfersSmokeProbe Transfers { get; }
    IPromptsSmokeProbe Prompts { get; }
    IPluginsSmokeProbe Plugins { get; }
    IPreviewSmokeProbe Preview { get; }
    ISearchSmokeProbe Search { get; }
    IToolsSmokeProbe Tools { get; }
}

internal sealed record SmokeSidebarSection(
    PluginSidebarSection Section, StackPanel Root, ContentPresenter Body, bool Removed);

internal sealed record SmokeClipboardFiles(ClipboardOperation Operation, string[] SourcePaths);

internal interface ISessionSmokeProbe
{
    BackendSession? Backend { get; }
    SessionMemory? SessionMemory { get; }
    SemaphoreSlim WatchGate { get; }
    int WatchRequestToken { get; }
    string? WatchTargetPath { get; }
    string? WatchedPath { get; }
    int WatchesEstablished { get; }
    ExplorerWorkspace? Workspace { get; }
    Task CleanupSessionAsync(bool saveWorkspace, bool unwatchDirectory);
    void DispatchToUi(Action action);
    void SyncFromWorkspace();
}

internal interface ILayoutSmokeProbe
{
    ListView BookmarksList { get; }
    TextBlock CountText { get; }
    Grid ExplorerContentGrid { get; }
    Grid FilePaneShell { get; }
    ListView FolderTreeList { get; }
    StackPanel FolderTreeSection { get; }
    InfoBar MessageBar { get; }
    Grid PanesAndPanelGrid { get; }
    Grid RootGrid { get; }
    ColumnDefinition SidebarColumn { get; }
    SidebarView SidebarPanel { get; }
    void ApplyDualPaneLayout();
    void ApplySidebarLayout();
    void ApplyTheme(string? theme);
    Brush Brush(string key);
    void OnRefreshFolderTree(object sender, RoutedEventArgs e);
    Task TogglePaneLinkAsync();
    Task ToggleSidebarAsync();
}

internal interface IPanesSmokeProbe
{
    FileContainerCache FileContainers { get; }
    FolderVisit? LeftVisit { get; }
    bool RestoringLeftFolder { get; }
    Grid PrimaryColumnHeader { get; }
    DetailsFileListView PrimaryDetailsFileList { get; }
    ListView PrimaryFileList { get; }
    Grid PrimaryFileViewport { get; }
    ObservableCollection<FileRow> PrimaryFiles { get; }
    Rectangle PrimaryMarqueeRect { get; }
    PaneView PrimaryPane { get; }
    Grid PrimaryPaneRoot { get; }
    bool IsLoadingRange(PaneId pane);
    DetailsFileListView SecondaryDetailsFileList { get; }
    ListView SecondaryFileList { get; }
    Grid SecondaryFileViewport { get; }
    ObservableCollection<FileRow> SecondaryFiles { get; }
    PaneView SecondaryPane { get; }
    Grid SecondaryPaneRoot { get; }
    void ApplyColumnWidths();
    void ApplyFileListViewPresentation();
    string EffectiveFileListViewForPane(PaneId pane);
    T? FindDescendant<T>(DependencyObject root) where T : class;
    int FirstFileIndex(ListViewBase view);
    DetailsFileListView? MarqueeDetails(PaneId pane);
    (ListViewBase List, Canvas Canvas, Rectangle Rect) MarqueeParts(PaneId pane);
    void MoveColumnBy(PaneId pane, string columnId, int delta);
    bool SameFileRow(FileRow left, FileRow right);
    double? VerticalPosition(ListViewBase list, int index);
}

internal interface INavigationSmokeProbe
{
    ProviderPaneView? ActiveProvider { get; }
    (FrameworkElement Element, Brush? Background)? DropTargetChrome { get; }
    bool EditingPrimaryPath { get; }
    Flyout? FolderBranch { get; }
    bool OmnibarFocused { get; }
    Grid OmnibarHost { get; }
    TextBox OmnibarInput { get; }
    ListView? PathSuggestList { get; }
    StackPanel PrimaryBreadcrumbHost { get; }
    ScrollViewer PrimaryBreadcrumbScroller { get; }
    TextBox PrimaryPathInput { get; }
    StackPanel PrimaryTabHost { get; }
    string[] ProviderLocalSelection { get; }
    TextBox? SuggestBox { get; }
    IReadOnlyList<OmnibarSuggestion> Suggestions { get; }
    bool SuggestionsOpen { get; }
    void BeginPathEdit(PaneId pane);
    Task CloseProviderPaneAsync(ProviderPaneView pane);
    string? DropPathOf(object? tag);
    void EndPathEdit(PaneId pane, bool reset);
    void FocusOmnibar(OmnibarMode mode);
    void HidePathSuggestions();
    Task OpenWindowAsync(PaneId pane, string tab, bool detach, Action<Process>? started = null);
    Task ReturnToFolderAsync(PaneId pane);
    void SetOmnibarMode(OmnibarMode mode, bool focus);
    string? TabId(object? tag);
    string? PrimaryBreadcrumbPath(object? tag);
    string? BranchFolder(object? tag);
}

internal interface ISelectionSmokeProbe
{
    FileRow? ActiveSelectedRow { get; }
    IReadOnlyList<FileRow> ActiveSelectedRows { get; }
    FileRowView? InlineRenameView { get; }
    bool IsInlineRenameActive { get; }
    string[]? SelectedPaths { get; }
    void ClearSelectionForPane(PaneId pane);
    bool IsFileListFocused();
    Task RevealListedPathAsync(ExplorerWorkspace workspace, PaneId pane, string target);
    void SelectAllActiveFileList();
    void SelectRow(PaneId pane, string? path, bool replaceSelection = false);
    IReadOnlyList<FileRow> SelectedRowsForPane(PaneId pane);
    bool TryBeginInlineRename();
}

internal interface ICommandsSmokeProbe
{
    void InvalidateToolbar();
    TextBlock CommandPaletteEmpty { get; }
    TextBox CommandPaletteInput { get; }
    ListView CommandPaletteList { get; }
    bool CommandPaletteOpen { get; }
    Border CommandPalettePanel { get; }
    IReadOnlyList<AppCommand> PaletteCommands { get; }
    Button PrimaryMoreButton { get; }
    IReadOnlyDictionary<string, FrameworkElement> PrimaryToolbarActionElements { get; }
    IReadOnlySet<string> PrimaryToolbarOverflow { get; }
    PrimaryToolbarView PrimaryToolbarPanel { get; }
    void ApplyCommandSurfaceLayout();
    ContextMenuRequest BuildContextMenuRequest(IReadOnlyList<FileRow> selected,
        IReadOnlyCollection<string>? overflowedToolbarIds = null, bool forWhenOnly = false);
    void CloseCommandPalette();
    void OnGeneratedToolbarCommandClick(object sender, RoutedEventArgs e);
    void OpenCommandPalette(string initialQuery = "");
    bool PluginToolbarWhenAllows(string actionId, ref ContextMenuRequest? request);
    void RefreshCommandPalette(string query);
    Task RunAppCommandAsync(string id);
    Task RunKeyboardShortcutAsync(string commandId);
    string? ShortcutLabelFor(string commandOrMenuId);
}

internal interface IFilesSmokeProbe
{
    AdvancedRenameDialog? AdvancedRenameWindow { get; }
    SettingsWindowHost SettingsHost { get; }
    FileOperationDialogService FileOperationDialogs { get; }
    Task<UnpackCollisionAnswer?> AskAboutUnpackCollisionsAsync(int folders, UnpackCollisions collisions);
    Task ExportFileListAsync(Func<Action<string>>? beginCopy = null);
    Task PasteAsFileAsync(string? destination = null, DataPackageView? provided = null);
    Task PasteAsLinksFromClipboard(string kind, string? destinationOverride = null);
    Task<string?> PickFolderAsync(string? defaultPath);
    Task<ClipboardDocument> ReadDocumentAsync(DataPackageView view, CancellationToken token);
    Task<SmokeClipboardFiles?> ReadFilePackageAsync(DataPackageView content, CancellationToken token);
    Task<T> ReadPackageAsync<T>(DataPackageView content, Func<DataPackageView, CancellationToken, Task<T>> read,
        int seconds = 8);
    Task RedoLastAsync();
    Task<List<IStorageItem>> ResolveStorageItemsAsync(string[] paths, bool[] folders);
    Task<int> RunShellMenuAsync(ShellMenuRequest request);
    Task TrashSelected();
    Task UndoLastAsync();
}

internal interface ITransfersSmokeProbe
{
    ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>> ContinueOffer { get; }
    bool SavingQueue { get; }
    TransferQueueStore SavedTransfers { get; }
    TransferManagerViewModel? Transfer { get; }
    TransferProgressWindow? TransferProgressWindow { get; }
    void CloseTransferProgressWindow();
    SyncControl CreateSyncControl(SyncPair pair);
    TransferOperationViewModel? EnqueueArchiveTransfer(ArchiveTransferRequest request);
    void OfferToContinue(string title, string message, InfoBarSeverity severity,
        IReadOnlyList<InterruptedTransferContinuation> continuations);
    void OnTransferRetryRequested(TransferOperationViewModel operation);
    TransferOperationViewModel QueueSync(ExplorerWorkspace workspace, FileOperationService service,
        TransferManagerViewModel transfers, SyncPlan plan, SyncApproval approval, bool saved);
    Task ReportInterruptedTransfersAsync(ExplorerWorkspace workspace);
    Task ResumeSavedTransferAsync(Guid id, InterruptedTransferContinuation? recovery = null,
        SavedTransfer? reviewed = null, TransferOperationViewModel? retry = null);
    Task ShowSyncAsync(SyncPair? pair = null, bool preview = false);
    void ShowTransferProgressWindow(bool activate = true);
    Task<TransferOperationStatus?> TransferWithConflictAsync(string[] sources, string destination, bool move,
        TransferItemRequest[]? startItems = null, IReadOnlyList<TransferKept>? kept = null,
        string? decidedAction = null, TransferTicket? restored = null, TransferTarget? chosen = null,
        TransferPolicy? retryPolicy = null);
}

internal interface IPromptsSmokeProbe
{
    Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken);
    Task<bool?> AskAboutSavedScanAsync(SavedScans saved, int selected, CancellationToken cancellationToken);
    Task<ImageSource?> LoadConflictThumbnailAsync(string path, CancellationToken token);
    Task<string?> PromptConflictActionAsync(string destination, IReadOnlyList<string> conflicts, bool move,
        string[] sources, TransferConflictSession session, CancellationToken cancellationToken,
        string? existingConflictPath = null, ConflictDialog? reuse = null, (int Index, int Count)? position = null,
        bool allowReplace = true, string? incomingConflictPath = null, bool links = false);
    Task<bool?> PromptRetryFailedTransfersAsync(IReadOnlyList<TransferFailure> errors, bool move, int notStarted,
        IReadOnlyList<TransferKept> kept, CancellationToken cancellationToken);
    Task<TransferItemRequest[]> ReviewMetadataLossAsync(IReadOnlyList<TransferFailure> files, bool move,
        CancellationToken cancellationToken);
    Task<string?> ShowComparisonAsync(TransferComparison found, string destination,
        CancellationToken cancellationToken, Func<string?, Task<string?>>? pickFolder = null);
}

internal interface IPluginsSmokeProbe
{
    CancellationToken PluginToken { get; }
    Border PluginPanelBottomHost { get; }
    Grid PluginPanelBottomRegion { get; }
    IReadOnlyDictionary<string, PluginPanelChrome> PluginPanelChromes { get; }
    ColumnDefinition PluginPanelRightColumn { get; }
    Border PluginPanelRightRegion { get; }
    PluginPanelWindow? PluginPanelWindow { get; }
    IReadOnlyList<PluginPanel> PluginPanels { get; }
    IEnumerable<SmokeSidebarSection> Sections { get; }
    StackPanel PluginSectionsHost { get; }
    PluginManager? Plugins { get; }
    PluginPanel? ShownPluginPanel { get; }
    bool StartedWithoutPlugins { get; }
    IPluginPanels CreatePluginPanels(string pluginId);
    double CurrentPluginPanelBottomHeight();
    double CurrentPluginPanelRightWidth();
    void HidePluginPanel();
    Task LoadPluginPanelBodyAsync(PluginPanelChrome chrome, int presentation, bool detached,
        PluginPanelWindow? window = null);
    PluginWindowHost? PluginWindowHostFor(string pluginId);
    void ResizePluginPanelBy(double delta);
    Task ShowMarketplaceAsync();
    Task ShowPluginPanelAsync(string pluginId, string panelId);
}

internal interface IPreviewSmokeProbe
{
    void SettleEmptyPreview();
    void ClearManualExpansion();
    PreviewPaneView PreviewPanel { get; }
    PreviewPresenter PreviewPresenter { get; }
    Button PreviewRail { get; }
    TextBlock PreviewSubtitle { get; }
    TextBox PreviewTextBox { get; }
    void ApplyFileListThumbnailPolicy();
    void ApplyPreviewVisibility();
    Task<byte[]> LoadFileListImageThumbnailAsync(string path, uint size, CancellationToken cancellationToken);
    Task<byte[]> LoadFileListVideoThumbnailAsync(string path, uint size, int positionPercent,
        CancellationToken cancellationToken);
    Task<(UIElement Body, Action? Cleanup)> LoadQuickLookBodyAsync(FileRow row, FileOperationService? fileOps,
        ExplorerWorkspace? workspace, double width, double previewHeight, CancellationToken cancellationToken);
    void QueuePreviewFromSelection();
    Task ShowQuickLookAsync();
}

internal interface ISearchSmokeProbe
{
    FolderFilterPreset[] FolderFilters { get; }
    FileNameCatalog NameCatalog { get; }
    FileNameMonitor NameMonitor { get; }
    SearchViewModel? Search { get; }
    SelectionPreset[] SelectionPresets { get; }
    Guid ActiveCollection(PaneId pane);
    void ClearSearchState();
    Task FindEverywhereAsync(string initial, XamlRoot? root = null, Func<Task<string?>>? choose = null,
        bool showLocations = false);
    Task OpenCollectionShortcutAsync(Guid id, PaneId? requested = null, ResultProjection? projection = null);
    Task OpenFolderFiltersAsync(string? command = null);
    Task RefineSearchAsync();
    Task SaveSearchAsSmartFolderAsync();
    Task StartSearchAsync(PaneId? requestedPane = null);
}

internal interface IToolsSmokeProbe
{
    IReadOnlySet<Guid> ActiveWorkflowShortcuts { get; }
    IReadOnlySet<ChecksumWindow> ChecksumWindows { get; }
    HelpWindow? Help { get; }
    bool HomeOpen { get; }
    HomePreferences HomePreferences { get; }
    ContentControl HomeSurface { get; }
    IReadOnlySet<FilePartsWindow> PartsWindows { get; }
    WorkspaceProfilePresenter ProfilePresenter { get; }
    IReadOnlySet<FileInspectorWindow> Viewers { get; }
    IReadOnlySet<string> Arrivals(Guid workflowId);
    StackPanel WorkflowButtons { get; }
    IReadOnlyList<Workflow> Workflows { get; }
    void CloseHome();
    Task CustomizeHomeAsync();
    Task ReloadWorkflowsAsync(FileOperationService service);
    Task ShowHomeAsync();
    Task ShowOperationHistoryAsync();
    Task ShowReviewCatalogAsync(Func<string?, Task<string?>> pickFolder);
    Task ShowWorkflowsAsync();
}
#endif
