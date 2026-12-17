using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using Windows.Foundation;

namespace SimpleFile.App;

/// <summary>
/// One file pane (tabs, path bar, context bar, list/details views, marquee, empty state).
/// The window hosts two instances distinguished only by <see cref="Pane"/>.
/// </summary>
public sealed partial class PaneView : UserControl
{
    public static readonly DependencyProperty PaneProperty = DependencyProperty.Register(
        nameof(Pane),
        typeof(PaneId),
        typeof(PaneView),
        new PropertyMetadata(PaneId.Primary, OnPaneChanged));

    public PaneView()
    {
        InitializeComponent();
        ApplyPane(PaneId.Primary);
        PartDetailsFileList.SelectionChanged += (_, e) => DetailsSelectionChanged?.Invoke(this, e);
        PartDetailsFileList.RowInvoked += (_, e) => DetailsRowInvoked?.Invoke(this, e);
        // Also when a row has handled the tap to select itself: the row is selected by then.
        PartFileList.AddHandler(
            TappedEvent,
            new Microsoft.UI.Xaml.Input.TappedEventHandler((sender, e) => FileTapped?.Invoke(sender, e)),
            handledEventsToo: true);
        PartDetailsFileList.ViewportChanged += (_, e) => DetailsViewportChanged?.Invoke(this, e);
        PartDetailsFileList.RowContextRequested += (_, e) => DetailsRowContextRequested?.Invoke(this, e);
        PartDetailsFileList.BackgroundContextRequested += (_, e) => DetailsBackgroundContextRequested?.Invoke(this, e);
        PartDetailsFileList.RowsDragStarting += (_, e) => DetailsRowsDragStarting?.Invoke(this, e);
        PartDetailsFileList.RowsDragCompleted += (_, e) => DetailsRowsDragCompleted?.Invoke(this, e);

        // A list handles a press on one of its rows, and the XAML handlers above never hear of it. These hear every
        // pointer event in the file area, handled or not: a drag-select can start on the empty part of a row, and
        // while it is dragged the wheel scrolls the list.
        PartFileViewport.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => FilePointerPressed?.Invoke(s, e)), handledEventsToo: true);
        PartFileViewport.AddHandler(PointerMovedEvent, new PointerEventHandler((s, e) => FilePointerMoved?.Invoke(s, e)), handledEventsToo: true);
        PartFileViewport.AddHandler(PointerReleasedEvent, new PointerEventHandler((s, e) => FilePointerEnded?.Invoke(s, e)), handledEventsToo: true);
        PartFileViewport.AddHandler(PointerCanceledEvent, new PointerEventHandler((s, e) => FilePointerEnded?.Invoke(s, e)), handledEventsToo: true);
        PartFileViewport.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) => FilePointerCaptureLost?.Invoke(s, e)), handledEventsToo: true);
        PartFileViewport.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((s, e) => FilePointerWheelChanged?.Invoke(s, e)), handledEventsToo: true);
    }

    public PaneId Pane
    {
        get => (PaneId)GetValue(PaneProperty);
        set => SetValue(PaneProperty, value);
    }

    private static void OnPaneChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is PaneView view && args.NewValue is PaneId pane)
        {
            view.ApplyPane(pane);
        }
    }

    private void ApplyPane(PaneId pane)
    {
        var side = pane == PaneId.Secondary ? "Right" : "Left";
        PartDetailsFileList.Pane = pane;
        PartPaneCaptionText.Text = side;
        AutomationProperties.SetName(PartDetailsFileList, $"{side} pane detail files");
        AutomationProperties.SetName(PartFileList, $"{side} pane files");
        if (pane == PaneId.Secondary)
        {
            // The right pane stays hidden until the window enables dual-pane mode.
            PartPaneRoot.Visibility = Visibility.Collapsed;
        }
    }

    public Grid Root => PartPaneRoot;
    public PaneContextBar ContextBar => PartContextBar;
    public Border ActivePaneRail => PartActivePaneRail;
    public Grid PaneHeader => PartPaneHeader;
    public Button LinkButton => PartLinkButton;
    public TextBlock LinkText => PartLinkText;
    public StackPanel PaneCaption => PartPaneCaption;
    public Rectangle PaneCaptionRail => PartPaneCaptionRail;
    public TextBlock PaneCaptionText => PartPaneCaptionText;
    public StackPanel TabHost => PartTabHost;
    public Button TabFinder => PartTabFinder;
    public ScrollViewer TabScroller => PartTabScroller;
    public Grid PathBar => PartPathBar;
    public ScrollViewer BreadcrumbScroller => PartBreadcrumbScroller;
    public StackPanel BreadcrumbHost => PartBreadcrumbHost;
    public TextBox PathInput => PartPathInput;
    public Button EditPathButton => PartEditPathButton;
    internal Button StopFolder => PartStopFolder;
    internal Button RetryFolder => PartRetryFolder;
    internal Button RetryRefresh => PartRetryRefresh;
    internal Button ReturnFolder => PartReturnFolder;

    private DispatcherTimer? _showStop;
    private FolderOpen? _opening;
    internal void ShowNavigationState(ExplorerPane state, bool searching)
    {
        var opening = searching ? null : state.Opening;
        if (_opening != opening)
        {
            _opening = opening;
            _showStop?.Stop();
            StopFolder.Visibility = Visibility.Collapsed;
            if (opening != null)
            {
                // Keep the path bar still during fast local navigation.
                if (_showStop == null)
                {
                    _showStop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                    _showStop.Tick += (_, _) =>
                    {
                        _showStop.Stop();
                        if (_opening != null) StopFolder.Visibility = Visibility.Visible;
                    };
                }
                _showStop.Start();
            }
        }
        var warning = searching ? null : state.RefreshError;
        if (PartRefreshError.Text != (warning ?? ""))
        {
            PartRefreshError.Text = warning ?? "";
            ToolTipService.SetToolTip(PartRefreshError, warning);
            PartStale.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
        }
        var issue = searching ? null : state.OpenProblem;
        var recover = issue != null && opening == null && !state.ListingInProgress;
        PartEmptyState.IsHitTestVisible = recover;
        PartRecovery.Visibility = recover ? Visibility.Visible : Visibility.Collapsed;
        if (!recover)
        {
            if (ToolTipService.GetToolTip(PartEmptyHint) != null) ToolTipService.SetToolTip(PartEmptyHint, null);
            return;
        }
        ToolTipService.SetToolTip(PartEmptyHint, issue!.Message);
        var back = state.ReturnFolder;
        ReturnFolder.Visibility = back == null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(ReturnFolder, back);
    }
    public ScrollBar DetailsHorizontalScrollBar => PartDetailsHorizontalScrollBar;
    public Grid FileSurface => PartFileSurface;
    public Grid FileViewport => PartFileViewport;
    public Grid ColumnHeader => PartColumnHeader;
    public DetailsFileListView DetailsFileList => PartDetailsFileList;
    public ListView FileList => PartFileList;
    public Canvas MarqueeCanvas => PartMarqueeCanvas;
    public Rectangle MarqueeRect => PartMarqueeRect;
    public StackPanel EmptyState => PartEmptyState;
    public TextBlock EmptyTitle => PartEmptyTitle;
    public TextBlock EmptyHint => PartEmptyHint;

    public event KeyEventHandler? PathKeyDown;
    public event RoutedEventHandler? PathLostFocus;
    public event TextChangedEventHandler? PathTextChanged;
    public event RoutedEventHandler? EditPath;
    public event PointerEventHandler? MarqueePressed;
    public event PointerEventHandler? MarqueePointerMoved;
    public event PointerEventHandler? MarqueePointerReleased;
    public event PointerEventHandler? MarqueePointerCanceled;

    /// <summary>Every press in the file area, on a row or not, handled or not.</summary>
    public event PointerEventHandler? FilePointerPressed;

    public event PointerEventHandler? FilePointerMoved;

    /// <summary>The pointer was released or cancelled in the file area.</summary>
    public event PointerEventHandler? FilePointerEnded;

    public event PointerEventHandler? FilePointerCaptureLost;

    public event PointerEventHandler? FilePointerWheelChanged;
    public event DoubleTappedEventHandler? FileDoubleTapped;
    public event DragItemsStartingEventHandler? FileDragItemsStarting;
    public event TypedEventHandler<ListViewBase, DragItemsCompletedEventArgs>? FileDragItemsCompleted;
    public event DragEventHandler? FileDragLeave;
    public event DragEventHandler? FileDragOver;
    public event DragEventHandler? FileDrop;
    public event KeyEventHandler? FileKeyDown;
    public event RightTappedEventHandler? FileRightTapped;
    public event SelectionChangedEventHandler? FileSelectionChanged;
    public event EventHandler<object>? FileListContextOpening;
    public event EventHandler<ContextRequestedEventArgs>? FileRowContextRequested;
    public event RangeBaseValueChangedEventHandler? DetailsHorizontalScrollChanged;
    public event EventHandler<DetailsFileSelectionChangedEventArgs>? DetailsSelectionChanged;
    public event EventHandler<DetailsFileRowEventArgs>? DetailsRowInvoked;

    /// <summary>A tap anywhere in the list of the views that are not Details: on a row, or on blank space.</summary>
    public event Microsoft.UI.Xaml.Input.TappedEventHandler? FileTapped;

    /// <summary>One click on a row of the Details view opens it; the other views ask the window on each tap.</summary>
    public bool SingleClickOpen
    {
        get => PartDetailsFileList.SingleClickOpen;
        set => PartDetailsFileList.SingleClickOpen = value;
    }
    public event EventHandler? DetailsViewportChanged;
    public event EventHandler<DetailsFileRowContextEventArgs>? DetailsRowContextRequested;
    public event EventHandler<DetailsFileBackgroundContextEventArgs>? DetailsBackgroundContextRequested;
    public event EventHandler<DetailsFileRowsDragStartingEventArgs>? DetailsRowsDragStarting;
    public event EventHandler? DetailsRowsDragCompleted;
    public event KeyEventHandler? DetailsFileKeyDown;

    private void OnPathKeyDown(object sender, KeyRoutedEventArgs e) => PathKeyDown?.Invoke(sender, e);

    private void OnPathLostFocus(object sender, RoutedEventArgs e) => PathLostFocus?.Invoke(sender, e);

    private void OnPathTextChanged(object sender, TextChangedEventArgs e) => PathTextChanged?.Invoke(sender, e);

    private void OnEditPath(object sender, RoutedEventArgs e) => EditPath?.Invoke(sender, e);

    private void OnPathBarPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (PartPathInput.Visibility == Visibility.Visible)
        {
            return;
        }

        for (var current = e.OriginalSource as DependencyObject;
            current is not null && !ReferenceEquals(current, PartPathBar);
            current = VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or TextBox)
            {
                return;
            }
        }

        e.Handled = true;
        EditPath?.Invoke(this, new RoutedEventArgs());
    }

    private void OnDetailsHorizontalScrollChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        DetailsHorizontalScrollChanged?.Invoke(sender, e);

    private void OnDetailsFileKeyDown(object sender, KeyRoutedEventArgs e) =>
        DetailsFileKeyDown?.Invoke(sender, e);

    private void OnMarqueePressed(object sender, PointerRoutedEventArgs e) => MarqueePressed?.Invoke(sender, e);

    private void OnMarqueePointerMoved(object sender, PointerRoutedEventArgs e) => MarqueePointerMoved?.Invoke(sender, e);

    private void OnMarqueePointerReleased(object sender, PointerRoutedEventArgs e) => MarqueePointerReleased?.Invoke(sender, e);

    private void OnMarqueePointerCanceled(object sender, PointerRoutedEventArgs e) => MarqueePointerCanceled?.Invoke(sender, e);

    private void OnFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        FileDoubleTapped?.Invoke(sender, e);

    private void OnFileDragItemsStarting(object sender, DragItemsStartingEventArgs e) =>
        FileDragItemsStarting?.Invoke(sender, e);

    private void OnFileDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs e) =>
        FileDragItemsCompleted?.Invoke(sender, e);

    private void OnFileDragLeave(object sender, DragEventArgs e) => FileDragLeave?.Invoke(sender, e);

    private void OnFileDragOver(object sender, DragEventArgs e) => FileDragOver?.Invoke(sender, e);

    private void OnFileDrop(object sender, DragEventArgs e) => FileDrop?.Invoke(sender, e);

    private void OnFileKeyDown(object sender, KeyRoutedEventArgs e) => FileKeyDown?.Invoke(sender, e);

    private void OnFileRightTapped(object sender, RightTappedRoutedEventArgs e) =>
        FileRightTapped?.Invoke(sender, e);

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        FileSelectionChanged?.Invoke(sender, e);

    private void OnFileListContextOpening(object sender, object e) =>
        FileListContextOpening?.Invoke(sender, e);

    private void OnFileRowContextRequested(object sender, ContextRequestedEventArgs e) =>
        FileRowContextRequested?.Invoke(sender, e);
}
