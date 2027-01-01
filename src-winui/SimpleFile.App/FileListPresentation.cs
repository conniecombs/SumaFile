using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

// The two panes share a per-window cache of tile widths. A list can load
// after the view changes, so look up its current pane and settings on load.
internal sealed class FileListPresentation(
    PaneView primary,
    PaneView secondary,
    Func<ExplorerWorkspace?> currentWorkspace,
    EventHandler<ScrollViewerViewChangedEventArgs> thumbnailViewportChanged)
{
    private readonly Dictionary<int, Style> _tileItemStyles = new();

    internal void Apply(ListView list, string view, int iconSize)
    {
        var usesTiles = view == "tiles";
        var usesDetails = view == "details";
        var itemStyleKey = usesTiles
            ? "SfFileTileItemStyle"
            : usesDetails
                ? "SfFileDetailsItemStyle"
                : "SfFileListItemStyle";
        var itemsPanelKey = usesTiles ? "SfWrapItemsPanelTemplate" : "SfStackItemsPanelTemplate";

        var style = usesTiles ? TileItemStyleFor(iconSize) : MainWindow.ChromeStyle(itemStyleKey);
        if (style is not null && !ReferenceEquals(list.ItemContainerStyle, style))
        {
            list.ItemContainerStyle = style;
        }

        var itemsPanel = MainWindow.ChromeResource<ItemsPanelTemplate>(itemsPanelKey);
        if (itemsPanel is not null && !ReferenceEquals(list.ItemsPanel, itemsPanel))
        {
            list.ItemsPanel = itemsPanel;
        }

        list.Loaded -= OnTileFileListLoaded;
        if (usesTiles)
        {
            list.Loaded += OnTileFileListLoaded;
            ApplyTileItemsPanelMetrics(list, iconSize);
        }

        list.Padding = usesTiles
            ? new Thickness(6, 6, 2, 6)
            : usesDetails
                ? new Thickness(10, 4, 0, 6)
                : new Thickness(2, 4, 2, 6);
        ScrollViewer.SetHorizontalScrollBarVisibility(
            list,
            ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollMode(
            list,
            ScrollMode.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.Loaded -= OnFileListLoadedResetHiddenHorizontalScroll;
        list.Loaded += OnFileListLoadedResetHiddenHorizontalScroll;
        WindowLayoutController.ResetHiddenListHorizontalScroll(list);
        list.ContainerContentChanging -= OnFileListContainerContentChanging;
        if (usesDetails)
        {
            list.ContainerContentChanging += OnFileListContainerContentChanging;
        }
    }

    private void OnFileListLoadedResetHiddenHorizontalScroll(object sender, RoutedEventArgs e)
    {
        if (sender is ListView list)
        {
            WindowLayoutController.ResetHiddenListHorizontalScroll(list);
            if (VisualDescendants.Find<ScrollViewer>(list) is { } scroll)
            {
                scroll.ViewChanged -= thumbnailViewportChanged;
                scroll.ViewChanged += thumbnailViewportChanged;
            }
        }
    }

    private Style? TileItemStyleFor(int iconSize)
    {
        var normalized = UiSettings.NormalizeIconSize(iconSize);
        if (_tileItemStyles.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var baseStyle = MainWindow.ChromeStyle("SfFileTileItemStyle");
        if (baseStyle is null)
        {
            return null;
        }

        var style = new Style(typeof(ListViewItem))
        {
            BasedOn = baseStyle,
        };
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, FileTileLayoutMetrics.ContainerWidthFor(normalized)));
        _tileItemStyles[normalized] = style;
        return style;
    }

    private void OnTileFileListLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list || currentWorkspace() is not { } workspace)
        {
            return;
        }

        var pane = ReferenceEquals(list, secondary.FileList) ? PaneId.Secondary : PaneId.Primary;
        if (workspace.ViewFor(pane) == "tiles")
        {
            ApplyTileItemsPanelMetrics(list, workspace.IconSizeFor(pane));
        }
    }

    private static void ApplyTileItemsPanelMetrics(ListView list, int iconSize, bool deferIfMissing = true)
    {
        if (VisualDescendants.Find<ItemsWrapGrid>(list) is { } panel)
        {
            ApplyTileItemsPanelMetrics(panel, iconSize);
            return;
        }

        if (deferIfMissing)
        {
            _ = list.DispatcherQueue.TryEnqueue(() => ApplyTileItemsPanelMetrics(list, iconSize, deferIfMissing: false));
        }
    }

    private static void ApplyTileItemsPanelMetrics(ItemsWrapGrid panel, int iconSize)
    {
        SetPanelDimension(panel.ItemWidth, FileTileLayoutMetrics.ContainerWidthFor(iconSize), value => panel.ItemWidth = value);
        SetPanelDimension(panel.ItemHeight, FileTileLayoutMetrics.ContainerHeightFor(iconSize), value => panel.ItemHeight = value);
    }

    private static void SetPanelDimension(double current, double next, Action<double> assign)
    {
        if (double.IsNaN(current) || Math.Abs(current - next) > 0.1)
        {
            assign(next);
        }
    }

    private void OnFileListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem item)
        {
            var viewport = ReferenceEquals(sender, secondary.FileList) ? secondary.FileViewport : primary.FileViewport;
            var viewportWidth = Math.Max(1, viewport.ActualWidth > 0 ? viewport.ActualWidth : sender.ActualWidth);
            item.Width = viewportWidth;
            item.MinWidth = 0;
            item.HorizontalAlignment = HorizontalAlignment.Left;
        }
    }
}
