using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

internal readonly record struct ColumnResizeTarget(string ColumnId, PaneId Pane);

internal sealed record LayoutViews(
    Grid Root, Grid Panes, PaneResizeGrip Divider,
    ColumnDefinition PrimaryWidth, ColumnDefinition DividerWidth, ColumnDefinition SecondaryWidth,
    PaneView Primary, PaneView Secondary);

internal interface IWindowLayoutHost
{
    ExplorerWorkspace? Workspace { get; }
    bool IsSearching(PaneId pane);
    void ApplyHeader(PaneId pane, ColumnLayout columns);
    void ApplyFileListViewPresentation();
    void ApplyToolbarOverflow();
    void ApplySidebarLayout();
    void ApplyPreviewVisibility();
}

/// <summary>One layout and one active pointer per window. Reads the current workspace on each new gesture.</summary>
internal sealed class WindowLayoutController
{
    private readonly LayoutViews _views;
    private readonly IWindowLayoutHost _host;
    private readonly PaneColumnProjection _primaryProjection = new(), _secondaryProjection = new();
    private DispatcherQueueTimer? _resizeTimer;
    private bool _refreshQueued;
    private bool _closed;
    private Drag? _drag;

    private sealed record Drag(UIElement Grip, ExplorerWorkspace Workspace, PaneResizeDrag Motion, ColumnResizeTarget? Column);

    internal WindowLayoutController(LayoutViews views, IWindowLayoutHost host)
    {
        _views = views;
        _host = host;
        views.Primary.Root.SizeChanged += OnPaneRootSizeChanged;
        views.Secondary.Root.SizeChanged += OnPaneRootSizeChanged;
        views.Primary.DetailsHorizontalScrollChanged += OnPrimaryDetailsHorizontalScrollChanged;
        views.Secondary.DetailsHorizontalScrollChanged += OnSecondaryDetailsHorizontalScrollChanged;
    }

    internal void Close()
    {
        _closed = true;
        _resizeTimer?.Stop();
        _resizeTimer = null;
        _drag = null;
        _views.Primary.Root.SizeChanged -= OnPaneRootSizeChanged;
        _views.Secondary.Root.SizeChanged -= OnPaneRootSizeChanged;
        _views.Primary.DetailsHorizontalScrollChanged -= OnPrimaryDetailsHorizontalScrollChanged;
        _views.Secondary.DetailsHorizontalScrollChanged -= OnSecondaryDetailsHorizontalScrollChanged;
    }

    internal void Begin(object sender, PointerRoutedEventArgs e, ResizeEdge edge)
    {
        if (_closed || _drag is not null || sender is not FrameworkElement grip || _host.Workspace is not { } workspace)
            return;

        var settings = workspace.Settings;
        ColumnResizeTarget? column = null;
        double width;
        switch (edge)
        {
            case ResizeEdge.Sidebar when settings.SidebarVisible:
                width = settings.SidebarWidth;
                break;
            case ResizeEdge.Preview when settings.PreviewVisible:
                width = settings.PreviewWidth;
                break;
            case ResizeEdge.Pane when workspace.DualPaneEnabled && _views.Panes.ActualWidth > 0:
                width = UiSettings.ResolveDualPanePrimaryWidth(settings.DualPanePrimaryWidth,
                    settings.DualPanePrimaryPercent, _views.Panes.ActualWidth);
                break;
            case ResizeEdge.Column when grip.Tag is ColumnResizeTarget target:
                column = target;
                // A compact projection may clamp the displayed width. Resize the saved layout from its own width.
                width = workspace.ColumnsFor(target.Pane).WidthOf(target.ColumnId);
                break;
            default:
                return;
        }

        var start = e.GetCurrentPoint(_views.Root).Position.X;
        if (!grip.CapturePointer(e.Pointer)) return;
        _drag = new(grip, workspace, new PaneResizeDrag(edge, e.Pointer.PointerId, start, width), column);
        e.Handled = true;
    }

    internal void Move(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Grip, sender)
            || !ReferenceEquals(_host.Workspace, drag.Workspace)) return;
        var available = _views.Panes.ActualWidth;
        if (!drag.Motion.TryMove(e.Pointer.PointerId, e.GetCurrentPoint(_views.Root).Position.X, available, out var width))
            return;

        var settings = drag.Workspace.Settings;
        switch (drag.Motion.Edge)
        {
            case ResizeEdge.Sidebar:
                settings.SidebarWidth = width;
                _host.ApplySidebarLayout();
                break;
            case ResizeEdge.Preview:
                settings.PreviewWidth = width;
                _host.ApplyPreviewVisibility();
                break;
            case ResizeEdge.Pane:
                settings.DualPanePrimaryWidth = width;
                settings.DualPanePrimaryPercent = UiSettings.NormalizeDualPanePrimaryPercent(width / available * 100);
                ApplyDualPaneLayout();
                QueuePaneSizeColumnRefresh();
                break;
            case ResizeEdge.Column when drag.Column is { } column:
                drag.Workspace.ColumnsFor(column.Pane).Resize(column.ColumnId, width);
                ApplyColumnWidths();
                break;
        }
        e.Handled = true;
    }

    internal Task EndAsync(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Grip, sender) || !drag.Motion.TryEnd(e.Pointer.PointerId))
            return Task.CompletedTask;

        // Releasing can synchronously raise capture-lost. Clear ownership before it can re-enter.
        _drag = null;
        e.Handled = true;
        drag.Grip.ReleasePointerCapture(e.Pointer);
        if (!drag.Motion.Changed || !ReferenceEquals(_host.Workspace, drag.Workspace)) return Task.CompletedTask;
        if (drag.Motion.Edge == ResizeEdge.Pane) RefreshColumns();
        return drag.Workspace.SaveUiSettingsAsync();
    }

    internal Task ResetSplitAsync(DoubleTappedRoutedEventArgs e)
    {
        if (_host.Workspace is not { DualPaneEnabled: true } workspace || _views.Panes.ActualWidth <= 0)
            return Task.CompletedTask;
        e.Handled = true;
        workspace.Settings.DualPanePrimaryWidth = 0;
        workspace.Settings.DualPanePrimaryPercent = UiSettings.DualPaneDefaultPercent;
        ApplyDualPaneLayout();
        QueuePaneSizeColumnRefresh();
        return workspace.SaveUiSettingsAsync();
    }

    internal void PanesSizeChanged()
    {
        if (_drag?.Motion.Edge != ResizeEdge.Pane && _host.Workspace?.DualPaneEnabled == true) ApplyDualPaneLayout();
    }

    internal void ApplyDualPaneLayout()
    {
        var workspace = _host.Workspace;
        var dual = workspace?.DualPaneEnabled == true;
        _views.Secondary.Root.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        _views.Divider.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        _views.DividerWidth.Width = new GridLength(dual ? UiSettings.DualPaneDividerWidth : 0);
        _views.PrimaryWidth.MinWidth = _views.SecondaryWidth.MinWidth = dual ? UiSettings.FilePaneMinWidth : 0;
        var star = new GridLength(1, GridUnitType.Star);
        if (workspace is { DualPaneEnabled: true })
        {
            var settings = workspace.Settings;
            var available = _views.Panes.ActualWidth;
            var width = UiSettings.ResolveDualPanePrimaryWidth(settings.DualPanePrimaryWidth,
                settings.DualPanePrimaryPercent, available);
            if (width > 0) settings.DualPanePrimaryWidth = width;
            if (available > 0) settings.DualPanePrimaryPercent = UiSettings.NormalizeDualPanePrimaryPercent(width / available * 100);
            _views.PrimaryWidth.Width = width > 0 ? new GridLength(width) : star;
            _views.SecondaryWidth.Width = star;
        }
        else
        {
            _views.PrimaryWidth.Width = star;
            _views.SecondaryWidth.Width = new GridLength(0);
        }
        _host.ApplyToolbarOverflow();
    }

    private void OnPaneRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            QueuePaneSizeColumnRefresh();
    }

    internal void QueuePaneSizeColumnRefresh()
    {
        if (_closed || _host.Workspace is null) return;
        if (_resizeTimer is null)
        {
            _resizeTimer = _views.Root.DispatcherQueue.CreateTimer();
            _resizeTimer.IsRepeating = false;
            _resizeTimer.Interval = TimeSpan.FromMilliseconds(50);
            _resizeTimer.Tick += (_, _) =>
            {
                if (!_closed && _host.Workspace is not null) RefreshColumns();
            };
        }
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void RefreshColumns()
    {
        _host.ApplyFileListViewPresentation();
        ApplyColumnWidths();
        QueueDetailsScrollRefresh();
    }

    internal void ApplyColumnWidths()
    {
        var primary = EffectiveColumnsForPane(_views.Primary, _primaryProjection);
        var secondary = EffectiveColumnsForPane(_views.Secondary, _secondaryProjection);
        ColumnLayoutHost.ApplyEffective(primary, secondary);
        _host.ApplyHeader(PaneId.Primary, primary);
        _host.ApplyHeader(PaneId.Secondary, secondary);
        ApplyDetailsSurface(_views.Primary, primary);
        ApplyDetailsSurface(_views.Secondary, secondary);
    }

    private ColumnLayout EffectiveColumnsForPane(PaneView view, PaneColumnProjection projection)
    {
        var workspace = _host.Workspace;
        var columns = workspace?.ColumnsFor(view.Pane) ?? ColumnLayoutHost.For(view.Pane);
        return projection.Resolve(columns, view.Root.ActualWidth, workspace?.DualPaneEnabled == true,
            workspace?.RowDecorations.HasProviders == true, _host.IsSearching(view.Pane));
    }

    private void ApplyDetailsSurface(PaneView view, ColumnLayout columns)
    {
        var details = (_host.Workspace?.ViewFor(view.Pane) ?? UiSettings.NormalizeDefaultView(null)) == "details";
        var scrollBar = view.DetailsHorizontalScrollBar;
        var surface = view.FileSurface;
        var viewport = view.FileViewport;
        var list = view.FileList;
        var detailsList = view.DetailsFileList;
        surface.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (!details)
        {
            list.Width = double.NaN;
            scrollBar.Visibility = Visibility.Collapsed;
            scrollBar.Value = 0;
            foreach (var (_, item) in DetailsFileListView.RealizedContainers(list))
            {
                item.MinWidth = 0;
                item.Width = double.NaN;
            }
            ApplyDetailsHorizontalOffset(view, 0);
            ResetHiddenListHorizontalScroll(list);
            return;
        }

        var viewportWidth = Math.Max(1, viewport.ActualWidth > 0 ? viewport.ActualWidth : view.Root.ActualWidth);
        var maxOffset = Math.Max(0, columns.VisibleWidth + 10 - viewportWidth);
        var nextOffset = Math.Min(scrollBar.Value, maxOffset);
        ConfigureDetailsHorizontalScrollBar(scrollBar, viewportWidth, maxOffset, nextOffset);
        ApplyDetailsHorizontalOffset(view, nextOffset);
        detailsList.ApplyDetailsLayout(columns, FileListViewHost.IconSizeFor(view.Pane), viewportWidth, nextOffset);
        surface.InvalidateMeasure();
        viewport.InvalidateMeasure();
        detailsList.InvalidateMeasure();
        ResetHiddenListHorizontalScroll(list);
    }

    private void OnPrimaryDetailsHorizontalScrollChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        ApplyDetailsHorizontalOffset(_views.Primary, e.NewValue);

    private void OnSecondaryDetailsHorizontalScrollChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        ApplyDetailsHorizontalOffset(_views.Secondary, e.NewValue);

    private static void ApplyDetailsHorizontalOffset(PaneView view, double offset)
    {
        var nextOffset = Math.Clamp(offset, 0, view.DetailsHorizontalScrollBar.Maximum);
        if (view.ColumnHeader.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            view.ColumnHeader.RenderTransform = transform;
        }
        transform.X = nextOffset > 0.5 ? -nextOffset : 0;
        FileListHorizontalScrollHost.Apply(view.Pane, nextOffset);
    }

    internal void QueueDetailsScrollRefresh()
    {
        if (_closed || _refreshQueued) return;
        _refreshQueued = _views.Root.DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            if (_closed || _host.Workspace is null) return;
            RefreshPane(_views.Primary);
            RefreshPane(_views.Secondary);
            ApplyColumnWidths();
        });

        static void RefreshPane(PaneView view)
        {
            view.FileSurface.UpdateLayout();
            view.DetailsFileList.UpdateLayout();
            ResetHiddenListHorizontalScroll(view.FileList);
        }
    }

    private static void ConfigureDetailsHorizontalScrollBar(
        ScrollBar scrollBar,
        double viewportWidth,
        double maxOffset,
        double value)
    {
        scrollBar.Minimum = 0;
        scrollBar.Maximum = maxOffset;
        scrollBar.ViewportSize = viewportWidth;
        scrollBar.SmallChange = 32;
        scrollBar.LargeChange = Math.Max(32, viewportWidth * 0.85);
        scrollBar.Visibility = maxOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        if (Math.Abs(scrollBar.Value - value) > 0.5)
        {
            scrollBar.Value = value;
        }
    }

    internal static void ResetHiddenListHorizontalScroll(ListView list)
    {
        if (VisualDescendants.Find<ScrollViewer>(list) is not { } scroller)
        {
            return;
        }

        scroller.HorizontalScrollMode = ScrollMode.Disabled;
        scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        if (Math.Abs(scroller.HorizontalOffset) > 0.5)
        {
            scroller.ChangeView(0, null, null, disableAnimation: true);
        }
    }
}
