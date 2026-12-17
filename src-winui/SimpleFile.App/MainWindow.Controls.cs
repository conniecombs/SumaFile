using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly PluginPanelHost _panelHost;
    private readonly PluginSidebarPresenter _pluginSidebar;

    private (PluginPanelHost, PluginSidebarPresenter) CreatePluginViews()
    {
        // Both presenters use the same low-priority dispatcher. The callbacks resolve the current
        // controller state only when an action runs, after the window has wired its plugin services.
        var loads = PluginBodyLoadQueue.ForDispatcher(
            load => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => load()),
            error => _uiActions.RecordFailure(error));
        var context = new PluginPresentationContext(DispatcherQueue, loads, _uiActions, () => _workspace,
            () => _pluginIntegration.Manager, () => _pluginIntegration.Token,
            command => _pluginIntegration.RunPluginCommandAsync(command), ChromeStyle);
        var regions = new PluginPanelViews(PanesAndPanelGrid, FilePaneShell, PluginPanelRightRegion,
            PluginPanelRightColumn, PluginPanelRightGripColumn, PluginPanelRightGrip,
            PluginPanelBottomRegion, PluginPanelBottomHost);
        return (new PluginPanelHost(context, regions, _primaryToolbarActionElements,
                    () => ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow), SetToggleChromeState,
                    id => _pluginIntegration.PluginWindowHostFor(id), OpenProviderPane),
                new PluginSidebarPresenter(context, SidebarPanel.PluginSections,
                    () => ChromeResource<FontFamily>("SfIconFont"), SetExpandGlyph));
    }

    // XAML may send an initial size during InitializeComponent, before a panel can be shown.
    private void OnPluginPanelHostSizeChanged(object sender, SizeChangedEventArgs e) =>
        _panelHost?.OnPluginPanelHostSizeChanged();

    private void OnPluginPanelGripPressed(object sender, PointerRoutedEventArgs e) =>
        _panelHost.OnPluginPanelGripPressed(sender, e);

    private void OnPluginPanelGripMoved(object sender, PointerRoutedEventArgs e) =>
        _panelHost.OnPluginPanelGripMoved(sender, e);

    private void OnPluginPanelGripReleased(object sender, PointerRoutedEventArgs e) =>
        _ = RunUiActionAsync("Resize plugin panel", () => _panelHost.OnPluginPanelGripReleasedAsync(sender, e));

    private void OnPluginPanelGripDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        _ = RunUiActionAsync("Resize plugin panel", () => _panelHost.OnPluginPanelGripDoubleTappedAsync(e));

    private Grid SidebarRoot => SidebarPanel.Root;
    private Border SidebarTargetSwitch => SidebarPanel.TargetSwitch;
    private Button SidebarLeftButton => SidebarPanel.LeftButton;
    private Button SidebarRightButton => SidebarPanel.RightButton;
    private Button SidebarCloseButton => SidebarPanel.CloseButton;
    private StackPanel QuickAccessSection => SidebarPanel.QuickAccessSectionRoot;
    private Button QuickAccessCollapseButton => SidebarPanel.QuickAccessCollapse;
    private ListView QuickAccessList => SidebarPanel.QuickAccess;
    private Button RefreshDrivesButton => SidebarPanel.RefreshDrives;
    private Button MyPcCollapseButton => SidebarPanel.MyPcCollapse;
    private ListView DriveList => SidebarPanel.DriveItems;
    private StackPanel FolderTreeSection => SidebarPanel.FolderTreeSectionRoot;
    private TextBlock FolderTreeEmptyText => SidebarPanel.FolderTreeEmpty;
    private ListView FolderTreeList => SidebarPanel.FolderTree;
    private StackPanel BookmarksSection => SidebarPanel.BookmarksSectionRoot;
    private TextBlock BookmarksEmptyText => SidebarPanel.BookmarksEmpty;
    private ListView BookmarksList => SidebarPanel.Bookmarks;
    private StackPanel RecentSection => SidebarPanel.RecentSectionRoot;
    private Button ClearRecentsButton => SidebarPanel.ClearRecents;
    private TextBlock RecentsEmptyText => SidebarPanel.RecentsEmpty;
    private ListView RecentsList => SidebarPanel.Recents;
    private StackPanel SmartFoldersSection => SidebarPanel.SmartFoldersSectionRoot;
    private TextBlock SmartFoldersEmptyText => SidebarPanel.SmartFoldersEmpty;
    private ListView SmartFoldersList => SidebarPanel.SmartFolders;
    private StackPanel TagsSection => SidebarPanel.TagsSectionRoot;
    private Button TagsCollapseButton => SidebarPanel.TagsCollapse;
    private TextBlock TagsEmptyText => SidebarPanel.TagsEmpty;
    private ListView TagsList => SidebarPanel.Tags;

    private Grid PrimaryToolbar => PrimaryToolbarPanel.ToolbarRoot;
    private ColumnDefinition PrimaryActionsColumn => PrimaryToolbarPanel.ActionsColumn;
    private StackPanel PrimaryNavHost => PrimaryToolbarPanel.NavHost;
    private Button PrimarySidebarToggleButton => PrimaryToolbarPanel.SidebarToggleButton;
    private Button PrimaryBackButton => PrimaryToolbarPanel.BackButton;
    private Button PrimaryForwardButton => PrimaryToolbarPanel.ForwardButton;
    private Button PrimaryUpButton => PrimaryToolbarPanel.UpButton;
    private Grid OmnibarHost => PrimaryToolbarPanel.OmnibarRoot;
    private TextBox OmnibarInput => PrimaryToolbarPanel.OmnibarTextBox;
    private ToggleButton OmnibarPathModeButton => PrimaryToolbarPanel.OmnibarPathMode;
    private ToggleButton OmnibarSearchModeButton => PrimaryToolbarPanel.OmnibarSearchMode;
    private ToggleButton OmnibarFilterModeButton => PrimaryToolbarPanel.OmnibarFilterMode;
    private ToggleButton OmnibarCommandModeButton => PrimaryToolbarPanel.OmnibarCommandMode;
    private ToggleButton ContentSearchButton => PrimaryToolbarPanel.ContentSearchToggle;
    private Button SearchCancelButton => PrimaryToolbarPanel.SearchCancel;
    private StackPanel PrimaryActionsHost => PrimaryToolbarPanel.ActionsHost;
    private Button PrimaryNewButton => PrimaryToolbarPanel.NewButton;
    private MenuFlyoutItem NewFolderMenuItem => PrimaryToolbarPanel.NewFolderItem;
    private MenuFlyoutItem NewTextMenuItem => PrimaryToolbarPanel.NewTextItem;
    private Button DualPaneButton => PrimaryToolbarPanel.DualPaneToggleButton;
    private Button ClosePrimaryPaneButton => PrimaryToolbarPanel.ClosePaneButton;
    private Button WorkspaceProfileButton => PrimaryToolbarPanel.ProfileButton;
    private WorkspaceProfilePresenter? _profilePresenter;
    private WorkspaceProfilePresenter ProfilePresenter => _profilePresenter ??= new(
        this, PrimaryToolbarPanel, () => _workspace, _uiActions, SyncFromWorkspace, ShowMessage, PickFileAsync);
    private Button PrimaryViewButton => PrimaryToolbarPanel.ViewButton;
    private RadioButtons ViewStyleRadioButtons => PrimaryToolbarPanel.ViewStyleOptions;
    private TextBlock ViewIconSizeValueText => PrimaryToolbarPanel.ViewIconSizeValue;
    private Slider ViewIconSizeSlider => PrimaryToolbarPanel.ViewIconSize;
    private Button ViewApplyBothButton => PrimaryToolbarPanel.ViewApplyBoth;
    private TextBlock ViewFolderRuleStatusText => PrimaryToolbarPanel.ViewFolderRuleStatus;
    private Button PrimarySettingsButton => PrimaryToolbarPanel.SettingsButton;
    private Button PrimaryMoreButton => PrimaryToolbarPanel.MoreButton;

    private Grid PrimaryPaneRoot => PrimaryPane.Root;
    private Border PrimaryActivePaneRail => PrimaryPane.ActivePaneRail;
    private Grid PrimaryPaneHeader => PrimaryPane.PaneHeader;
    private StackPanel PrimaryPaneCaption => PrimaryPane.PaneCaption;
    private Rectangle PrimaryPaneCaptionRail => PrimaryPane.PaneCaptionRail;
    private TextBlock PrimaryPaneCaptionText => PrimaryPane.PaneCaptionText;
    private StackPanel PrimaryTabHost => PrimaryPane.TabHost;
    private Grid PrimaryPathBar => PrimaryPane.PathBar;
    private ScrollViewer PrimaryBreadcrumbScroller => PrimaryPane.BreadcrumbScroller;
    private StackPanel PrimaryBreadcrumbHost => PrimaryPane.BreadcrumbHost;
    private TextBox PrimaryPathInput => PrimaryPane.PathInput;
    private Button PrimaryEditPathButton => PrimaryPane.EditPathButton;
    private Grid PrimaryFileViewport => PrimaryPane.FileViewport;
    private Grid PrimaryColumnHeader => PrimaryPane.ColumnHeader;
    private DetailsFileListView PrimaryDetailsFileList => PrimaryPane.DetailsFileList;
    private ListView PrimaryFileList => PrimaryPane.FileList;
    private Canvas PrimaryMarqueeCanvas => PrimaryPane.MarqueeCanvas;
    private Rectangle PrimaryMarqueeRect => PrimaryPane.MarqueeRect;
    private StackPanel PrimaryEmptyState => PrimaryPane.EmptyState;
    private TextBlock PrimaryEmptyTitle => PrimaryPane.EmptyTitle;
    private TextBlock PrimaryEmptyHint => PrimaryPane.EmptyHint;

    private Grid SecondaryPaneRoot => SecondaryPane.Root;
    private Border SecondaryActivePaneRail => SecondaryPane.ActivePaneRail;
    private Grid SecondaryPaneHeader => SecondaryPane.PaneHeader;
    private StackPanel SecondaryPaneCaption => SecondaryPane.PaneCaption;
    private Rectangle SecondaryPaneCaptionRail => SecondaryPane.PaneCaptionRail;
    private TextBlock SecondaryPaneCaptionText => SecondaryPane.PaneCaptionText;
    private StackPanel SecondaryTabHost => SecondaryPane.TabHost;
    private Grid SecondaryPathBar => SecondaryPane.PathBar;
    private ScrollViewer SecondaryBreadcrumbScroller => SecondaryPane.BreadcrumbScroller;
    private StackPanel SecondaryBreadcrumbHost => SecondaryPane.BreadcrumbHost;
    private TextBox SecondaryPathInput => SecondaryPane.PathInput;
    private Button SecondaryEditPathButton => SecondaryPane.EditPathButton;
    private Grid SecondaryFileViewport => SecondaryPane.FileViewport;
    private Grid SecondaryColumnHeader => SecondaryPane.ColumnHeader;
    private DetailsFileListView SecondaryDetailsFileList => SecondaryPane.DetailsFileList;
    private ListView SecondaryFileList => SecondaryPane.FileList;
    private Canvas SecondaryMarqueeCanvas => SecondaryPane.MarqueeCanvas;
    private Rectangle SecondaryMarqueeRect => SecondaryPane.MarqueeRect;
    private StackPanel SecondaryEmptyState => SecondaryPane.EmptyState;
    private TextBlock SecondaryEmptyTitle => SecondaryPane.EmptyTitle;
    private TextBlock SecondaryEmptyHint => SecondaryPane.EmptyHint;

    private Border PreviewPane => PreviewPanel.PaneRoot;
    private TextBlock PreviewTitle => PreviewPanel.TitleText;
    private TextBlock PreviewSubtitle => PreviewPanel.SubtitleText;
    private Button PreviewOpenButton => PreviewPanel.OpenButton;
    private Button PreviewOpenWithButton => PreviewPanel.OpenWithButton;
    private Button PreviewRevealButton => PreviewPanel.RevealButton;
    private Button PreviewCompareButton => PreviewPanel.CompareButton;
    private Button PreviewChecksumButton => PreviewPanel.ChecksumButton;
    private Button PreviewMoreActionsButton => PreviewPanel.MoreActionsButton;
    private MenuFlyoutItem PreviewCompareMenuItem => PreviewPanel.CompareMenuItem;
    private MenuFlyoutItem PreviewChecksumMenuItem => PreviewPanel.ChecksumMenuItem;
    private StackPanel PreviewOptionsPanel => PreviewPanel.OptionsPanel;
    private CheckBox PreviewRenderHtmlCheckBox => PreviewPanel.RenderHtmlCheckBox;
    private CheckBox PreviewVideoPlaybackCheckBox => PreviewPanel.VideoPlaybackCheckBox;
    private StackPanel PreviewIconPanel => PreviewPanel.IconPanel;
    private Image PreviewIconImage => PreviewPanel.IconImage;
    private TextBlock PreviewIconLabel => PreviewPanel.IconLabel;
    private Image PreviewImage => PreviewPanel.ImagePreview;
    private WebView2 PreviewPdfWebView => PreviewPanel.PdfPreview;
    private MediaPlayerElement PreviewMediaPlayer => PreviewPanel.MediaPreview;
    private StackPanel PreviewVideoFrameControls => PreviewPanel.VideoFrameControls;
    private Image PreviewVideoFrameImage => PreviewPanel.VideoFrameImage;
    private RadioButtons PreviewVideoFramePresets => PreviewPanel.VideoFramePresets;
    private TextBox PreviewTextBox => PreviewPanel.TextPreview;
    private TextBlock PreviewEmptyText => PreviewPanel.EmptyText;
    private StackPanel PreviewMetadataRows => PreviewPanel.MetadataRows;
    private TextBlock PreviewChecksumText => PreviewPanel.ChecksumText;

    private void AttachControlEvents()
    {
        SidebarPanel.SidebarLeft += OnSidebarLeft;
        SidebarPanel.SidebarRight += OnSidebarRight;
        SidebarPanel.ToggleSidebar += OnToggleSidebar;
        SidebarPanel.ToggleQuickAccess += OnToggleQuickAccess;
        SidebarPanel.QuickAccessClick += OnQuickAccessClick;
        SidebarPanel.DashboardButton.Click += async (_, _) => await RunUiActionAsync("Home", ShowHomeAsync);
        SidebarPanel.RefreshDrivesClick += OnRefreshDrives;
        SidebarPanel.ToggleMyPc += OnToggleMyPc;
        SidebarPanel.DriveClick += OnDriveClick;
        SidebarPanel.RefreshFolderTree += OnRefreshFolderTree;
        SidebarPanel.TreeHere.Click += OnTreeHere;
        SidebarPanel.TreeUp.Click += OnTreeUp;
        FolderTreeList.PreviewKeyDown += OnFolderTreeKeyDown;
        SidebarPanel.FolderTreeClick += OnFolderTreeClick;
        SidebarPanel.FolderTreeToggle += OnFolderTreeToggle;
        SidebarPanel.AddBookmark += OnAddBookmark;
        SidebarPanel.BookmarkClick += OnBookmarkClick;
        SidebarPanel.RemoveBookmark += OnRemoveBookmark;
        SidebarPanel.ClearRecentHistory += OnClearRecentHistory;
        SidebarPanel.RecentClick += OnRecentClick;
        SidebarPanel.SaveSmartFolder += OnSaveSmartFolder;
        SidebarPanel.SavedCollections.ItemClick += async (_, args) =>
        {
            if (args.ClickedItem is CollectionShortcut shortcut)
                await RunUiActionAsync("Open collection", () => OpenCollectionShortcutAsync(shortcut.Id));
        };
        SidebarPanel.CollectionMenu.Click += async (_, _) => await RunUiActionAsync("File collections", () => ManageCollectionsAsync());
        SidebarPanel.SmartFolderClicked += OnSmartFolderClicked;
        SidebarPanel.DeleteSmartFolderClicked += OnDeleteSmartFolderClicked;
        SidebarPanel.ReviewLibrary.Click += async (_, _) => await RunUiActionAsync("Ratings and notes", FindAnnotationsAsync);
        SidebarPanel.LabelMenu.Click += async (_, _) => await RunUiActionAsync("Manage labels", ManageLabelsAsync);
        SidebarPanel.ToggleTags += OnToggleTags;
        SidebarPanel.TagClicked += OnTagClicked;

        PrimaryToolbarPanel.PrimaryToolbarSizeChanged += OnPrimaryToolbarSizeChanged;
        PrimaryToolbarPanel.ToggleSidebar += OnToggleSidebar;
        PrimaryToolbarPanel.PrimaryBack += OnPrimaryBack;
        PrimaryToolbarPanel.PrimaryForward += OnPrimaryForward;
        PrimaryToolbarPanel.PrimaryUp += OnPrimaryUp;
        PrimaryToolbarPanel.OmnibarKeyDown += OnOmnibarKeyDown;
        PrimaryToolbarPanel.OmnibarExecuteClick += OnOmnibarExecuteClick;
        PrimaryToolbarPanel.OmnibarModeRequested += OnOmnibarModeRequested;
        PrimaryToolbarPanel.OmnibarGotFocus += OnOmnibarGotFocus;
        PrimaryToolbarPanel.OmnibarLostFocus += OnOmnibarLostFocus;
        PrimaryToolbarPanel.OmnibarTextChanged += OnOmnibarTextChanged;
        PrimaryToolbarPanel.FolderFiltersClick += OnFolderFiltersClicked;
        PrimaryToolbarPanel.EverywhereClick += OnSearchPc;
        PrimaryToolbarPanel.ContentSearchToggleClick += OnContentSearchToggle;
        PrimaryToolbarPanel.CancelSearchClick += OnCancelSearchClick;
        PrimaryToolbarPanel.PrimaryNewItemRequested += OnPrimaryNewItemRequested;
        PrimaryToolbarPanel.ToggleDualPane += OnToggleDualPane;
        PrimaryToolbarPanel.ClosePrimaryPane += OnClosePrimaryPane;
        PrimaryToolbarPanel.WorkspaceProfilesFlyoutOpening += (sender, e) => ProfilePresenter.OnWorkspaceProfilesFlyoutOpening(sender!, e);
        PrimaryToolbarPanel.WorkspaceProfileSaveClicked += ProfilePresenter.OnWorkspaceProfileSaveClicked;
        PrimaryToolbarPanel.WorkspaceProfileManageClicked += ProfilePresenter.OnWorkspaceProfileManageClicked;
        PrimaryToolbarPanel.ViewOptionsFlyoutOpening += (sender, e) => OnViewOptionsFlyoutOpening(sender!, e);
        PrimaryToolbarPanel.ViewStyleSelectionChanged += OnViewStyleSelectionChanged;
        PrimaryToolbarPanel.ViewIconSizeSliderChanged += OnViewIconSizeSliderChanged;
        PrimaryToolbarPanel.ViewApplyBothClicked += OnViewApplyBothClicked;
        PrimaryToolbarPanel.ViewRememberRequested += OnViewRememberRequested;
        PrimaryToolbarPanel.SettingsClicked += OnSettingsClicked;
        PrimaryToolbarPanel.PrimaryMoreMenuOpening += (sender, e) => OnPrimaryMoreMenuOpening(sender!, e);

        PrimaryPane.TabFinder.Click += OnFindTab;
        SecondaryPane.TabFinder.Click += OnFindTab;
        PrimaryPane.PathKeyDown += OnPrimaryPathKeyDown;
        PrimaryPane.PathLostFocus += OnPrimaryPathLostFocus;
        PrimaryPane.PathTextChanged += OnPrimaryPathTextChanged;
        PrimaryPane.EditPath += OnEditPrimaryPath;
        PrimaryPane.DetailsSelectionChanged += OnPrimaryDetailsSelectionChanged;
        PrimaryPane.DetailsRowInvoked += OnPrimaryDetailsRowInvoked;
        PrimaryPane.DetailsViewportChanged += (_, _) => QueueViewportReport();
        PrimaryPane.DetailsRowContextRequested += OnPrimaryDetailsRowContextRequested;
        PrimaryPane.DetailsBackgroundContextRequested += OnPrimaryDetailsBackgroundContextRequested;
        PrimaryPane.DetailsRowsDragStarting += OnDetailsRowsDragStarting;
        PrimaryPane.DetailsRowsDragCompleted += OnDetailsRowsDragCompleted;
        PrimaryPane.DetailsFileKeyDown += OnPrimaryDetailsFileKeyDown;
        PrimaryPane.MarqueePressed += OnPrimaryMarqueePressed;
        PrimaryPane.MarqueePointerMoved += OnMarqueePointerMoved;
        PrimaryPane.MarqueePointerReleased += OnMarqueePointerReleased;
        PrimaryPane.MarqueePointerCanceled += OnMarqueePointerCanceled;
        PrimaryPane.FilePointerPressed += OnPrimaryFilePointerPressed;
        PrimaryPane.FilePointerMoved += OnFilePointerMoved;
        PrimaryPane.FilePointerEnded += OnFilePointerEnded;
        PrimaryPane.FilePointerCaptureLost += OnFilePointerCaptureLost;
        PrimaryPane.FilePointerWheelChanged += OnFilePointerWheelChanged;
        PrimaryPane.FileDoubleTapped += OnPrimaryFileDoubleTapped;
        PrimaryPane.FileTapped += (_, e) => OnFileTapped(SimpleFile.Core.PaneId.Primary, e);
        PrimaryPane.FileDragItemsStarting += OnFileDragItemsStarting;
        PrimaryPane.FileDragItemsCompleted += OnFileDragItemsCompleted;
        PrimaryPane.FileDragLeave += OnFileDragLeave;
        PrimaryPane.FileDragOver += OnPrimaryFileDragOver;
        PrimaryPane.FileDrop += OnPrimaryFileDrop;
        PrimaryPane.FileKeyDown += OnPrimaryFileKeyDown;
        PrimaryPane.FileRightTapped += OnPrimaryFileRightTapped;
        PrimaryPane.FileSelectionChanged += OnPrimarySelectionChanged;
        PrimaryPane.FileListContextOpening += (sender, e) => OnPrimaryFileListContextOpening(sender!, e);
        PrimaryPane.FileRowContextRequested += (sender, e) => OnFileRowContextRequested(sender!, e);

        SecondaryPane.PathKeyDown += OnSecondaryPathKeyDown;
        SecondaryPane.PathLostFocus += OnSecondaryPathLostFocus;
        SecondaryPane.PathTextChanged += OnSecondaryPathTextChanged;
        SecondaryPane.EditPath += OnEditSecondaryPath;
        SecondaryPane.DetailsSelectionChanged += OnSecondaryDetailsSelectionChanged;
        SecondaryPane.DetailsRowInvoked += OnSecondaryDetailsRowInvoked;
        SecondaryPane.DetailsViewportChanged += (_, _) => QueueViewportReport();
        SecondaryPane.DetailsRowContextRequested += OnSecondaryDetailsRowContextRequested;
        SecondaryPane.DetailsBackgroundContextRequested += OnSecondaryDetailsBackgroundContextRequested;
        SecondaryPane.DetailsRowsDragStarting += OnDetailsRowsDragStarting;
        SecondaryPane.DetailsRowsDragCompleted += OnDetailsRowsDragCompleted;
        SecondaryPane.DetailsFileKeyDown += OnSecondaryDetailsFileKeyDown;
        SecondaryPane.MarqueePressed += OnSecondaryMarqueePressed;
        SecondaryPane.MarqueePointerMoved += OnMarqueePointerMoved;
        SecondaryPane.MarqueePointerReleased += OnMarqueePointerReleased;
        SecondaryPane.MarqueePointerCanceled += OnMarqueePointerCanceled;
        SecondaryPane.FilePointerPressed += OnSecondaryFilePointerPressed;
        SecondaryPane.FilePointerMoved += OnFilePointerMoved;
        SecondaryPane.FilePointerEnded += OnFilePointerEnded;
        SecondaryPane.FilePointerCaptureLost += OnFilePointerCaptureLost;
        SecondaryPane.FilePointerWheelChanged += OnFilePointerWheelChanged;
        SecondaryPane.FileDoubleTapped += OnSecondaryFileDoubleTapped;
        SecondaryPane.FileTapped += (_, e) => OnFileTapped(SimpleFile.Core.PaneId.Secondary, e);
        SecondaryPane.FileDragItemsStarting += OnFileDragItemsStarting;
        SecondaryPane.FileDragItemsCompleted += OnFileDragItemsCompleted;
        SecondaryPane.FileDragLeave += OnFileDragLeave;
        SecondaryPane.FileDragOver += OnSecondaryFileDragOver;
        SecondaryPane.FileDrop += OnSecondaryFileDrop;
        SecondaryPane.FileKeyDown += OnSecondaryFileKeyDown;
        SecondaryPane.FileRightTapped += OnSecondaryFileRightTapped;
        SecondaryPane.FileSelectionChanged += OnSecondarySelectionChanged;
        SecondaryPane.FileListContextOpening += (sender, e) => OnSecondaryFileListContextOpening(sender!, e);
        SecondaryPane.FileRowContextRequested += (sender, e) => OnFileRowContextRequested(sender!, e);

        PreviewPanel.TogglePreview += OnTogglePreview;
        PreviewPanel.PreviewOpenClick += OnPreviewOpenClick;
        PreviewPanel.PreviewOpenWithClick += OnPreviewOpenWithClick;
        PreviewPanel.PreviewRevealClick += OnPreviewRevealClick;
        PreviewPanel.PreviewCompareClick += OnPreviewCompareClick;
        PreviewPanel.PreviewChecksumClick += OnPreviewChecksumClick;
    }
}
