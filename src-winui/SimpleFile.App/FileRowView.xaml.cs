using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using Windows.UI;

namespace SimpleFile.App;

public sealed partial class FileRowView : UserControl
{
    private readonly Dictionary<string, TextBlock> _textCells = new(StringComparer.Ordinal);
    private readonly TranslateTransform _rowTransform = new();
    private string _renderedColumnKey = "";
    private Ellipse? _tagPip;
    private Image? _iconImage;
    private FontIcon? _linkBadge;
    private TextBlock? _nameText;
    private TextBlock? _metadataText;
    private TextBlock? _secondaryText;
    private CancellationTokenSource? _thumbnailCts;
    private IReadOnlyList<FileListColumn>? _explicitColumns;
    private string? _explicitView;
    private int? _explicitIconSize;
    private double _explicitHorizontalOffset;
    private string _explicitPresentationKey = "";
    private FileRow? _renameRow;
    private Func<FileRow, string, Task>? _renameCommit;
    private bool _renameBoxFocused;

    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(
        nameof(Row),
        typeof(FileRow),
        typeof(FileRowView),
        new PropertyMetadata(null, OnRowChanged));

    public FileRowView()
    {
        InitializeComponent();
        RowGrid.RenderTransform = _rowTransform;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
        // Keep pointer gestures inside the rename box from opening or re-selecting the row.
        RenameBox.DoubleTapped += (_, e) => e.Handled = true;
        RenameBox.RightTapped += (_, e) => e.Handled = true;
        RenameBox.GotFocus += (_, _) => _renameBoxFocused = _renameRow is not null;
    }

    /// <summary>True while the inline rename box is showing for this row.</summary>
    public bool IsRenaming => _renameRow is not null;

    /// <summary>
    /// Whether the pointer is on the row's handle: its icon and the text of its name, where a press selects the row
    /// or drags it. The rest of the row is empty space, where a drag-select can start. Worked out from where the
    /// icon and the text are (<see cref="MarqueeStart.OnHandle"/>), not from the element under the pointer: the
    /// name's text block is as wide as its column, and the name only as wide as its text.
    /// </summary>
    public bool IsOnIconOrName(PointerRoutedEventArgs e)
    {
        if (IsRenaming)
        {
            return true;
        }

        MarqueeBox? icon = null;
        if (_iconImage is { ActualWidth: > 0, ActualHeight: > 0 } image)
        {
            var bounds = image.TransformToVisual(RowRoot).TransformBounds(new Windows.Foundation.Rect(0, 0, image.ActualWidth, image.ActualHeight));
            icon = new MarqueeBox(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        MarqueeBox? name = null;
        if (_nameText is { ActualWidth: > 0, ActualHeight: > 0 } text)
        {
            var side = text.TextAlignment switch
            {
                TextAlignment.Center => TextSide.Center,
                TextAlignment.Right => TextSide.Right,
                _ => TextSide.Left,
            };
            var (from, to) = MarqueeStart.TextSpan(text.ActualWidth, text.DesiredSize.Width, side);
            var bounds = text.TransformToVisual(RowRoot).TransformBounds(new Windows.Foundation.Rect(from, 0, Math.Max(0, to - from), text.ActualHeight));
            name = new MarqueeBox(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        var point = e.GetCurrentPoint(RowRoot).Position;
        return MarqueeStart.OnHandle(point.X, point.Y, icon, name, RowRoot.ActualHeight);
    }

    /// <summary>
    /// Shows the rename box over the name cell with the current name, selecting the name
    /// without its extension. Enter commits through <paramref name="commit"/>; Escape or
    /// losing focus cancels. Returns false when the row cannot be edited in place.
    /// </summary>
    public bool BeginRename(Func<FileRow, string, Task> commit)
    {
        if (Row is not { } row || _nameText is null || _renameRow is not null)
        {
            return false;
        }

        RenameBox.HorizontalAlignment = HorizontalAlignment.Left;
        RenameBox.VerticalAlignment = VerticalAlignment.Top;
        try
        {
            // The box goes where the name is: on the row's one line in Details and List, on the first of a tile's
            // two lines, under the icon in a tile that stacks them.
            var origin = _nameText.TransformToVisual(RowRoot).TransformPoint(new Windows.Foundation.Point(0, 0));
            var top = RenameBoxLayout.Top(origin.Y);
            if (RenameBoxLayout.NameIsBelowIcon(origin.Y, _nameText.ActualHeight, RowRoot.ActualHeight))
            {
                // Across the tile: the name is centred under the icon and wraps.
                RenameBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                RenameBox.Margin = new Thickness(2, top, 2, 0);
                RenameBox.Width = double.NaN;
            }
            else
            {
                var left = Math.Max(0, origin.X - 6);
                var available = RowRoot.ActualWidth > 0 ? RowRoot.ActualWidth - left : double.PositiveInfinity;
                RenameBox.Margin = new Thickness(left, top, 0, 0);
                RenameBox.Width = RenameBoxLayout.RowWidth(_nameText.ActualWidth, available);
            }
        }
        catch (ArgumentException)
        {
            RenameBox.VerticalAlignment = VerticalAlignment.Center;
            RenameBox.Margin = new Thickness(0);
            RenameBox.Width = double.NaN;
        }

        _renameRow = row;
        _renameCommit = commit;
        _renameBoxFocused = false;
        RenameBox.Text = row.Name;
        RenameBox.Visibility = Visibility.Visible;
        _nameText.Opacity = 0;
        // The box was collapsed until now; lay it out so it can take focus.
        RowRoot.UpdateLayout();
        if (!RenameBox.Focus(FocusState.Programmatic))
        {
            EndRename(restoreFocus: false);
            return false;
        }

        SelectRenameStem(row);
        // Focus can apply its own selection after this call returns; select again once it settles.
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (ReferenceEquals(_renameRow, row))
            {
                SelectRenameStem(row);
            }
        });
        return true;
    }

    /// <summary>Hides the rename box without renaming.</summary>
    public void CancelRename() => EndRename(restoreFocus: true);

    /// <summary>Whether the row is shown as the folder a drag would drop into.</summary>
    public bool IsDropTarget => DropTargetOutline.Visibility == Visibility.Visible;

    /// <summary>Shows, or stops showing, this row as the folder a drag would drop into.</summary>
    public void SetDropTarget(bool active) =>
        DropTargetOutline.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

    private void SelectRenameStem(FileRow row)
    {
        var length = Math.Clamp(NewItemTemplate.RenameSelectionLength(row.Name, row.IsDir), 0, RenameBox.Text.Length);
        RenameBox.Select(0, length);
    }

    private async void OnRenameBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            EndRename(restoreFocus: true);
            return;
        }

        if (e.Key != Windows.System.VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        if (_renameRow is not { } row || _renameCommit is not { } commit)
        {
            EndRename(restoreFocus: true);
            return;
        }

        var newName = RenameBox.Text.Trim();
        EndRename(restoreFocus: true);
        if (newName.Length == 0 || string.Equals(newName, row.Name, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await commit(row, newName);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnRenameBoxLostFocus(object sender, RoutedEventArgs e)
    {
        // Ignore focus changes from before the box really had focus (a closing menu handing
        // focus back), and stale ones after focus has already returned to the box.
        if (_renameRow is null || !_renameBoxFocused)
        {
            return;
        }

        if (XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), RenameBox))
        {
            return;
        }

        EndRename(restoreFocus: false);
    }

    private void EndRename(bool restoreFocus)
    {
        var wasRenaming = _renameRow is not null;
        _renameRow = null;
        _renameBoxFocused = false;
        _renameCommit = null;
        if (restoreFocus && wasRenaming && FindListItem() is { } item)
        {
            item.Focus(FocusState.Programmatic);
        }

        RenameBox.Visibility = Visibility.Collapsed;
        if (_nameText is not null)
        {
            _nameText.Opacity = 1;
        }
    }

    private ListViewItem? FindListItem()
    {
        for (var current = VisualTreeHelper.GetParent(this); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListViewItem item)
            {
                return item;
            }
        }

        return null;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyThemeResources();
    }

    public FileRow? Row
    {
        get => (FileRow?)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    public void ApplyDetailsPresentation(
        IReadOnlyList<FileListColumn> columns,
        int iconSize,
        double horizontalOffset)
    {
        var normalizedIconSize = UiSettings.NormalizeIconSize(iconSize);
        var normalizedOffset = Math.Max(0, horizontalOffset);
        var nextKey = $"details:{normalizedIconSize}:{ColumnSignature(columns)}";
        var structureChanged = !string.Equals(_explicitView, "details", StringComparison.Ordinal)
            || _explicitIconSize != normalizedIconSize
            || !string.Equals(_explicitPresentationKey, nextKey, StringComparison.Ordinal);

        _explicitView = "details";
        _explicitIconSize = normalizedIconSize;
        _explicitHorizontalOffset = normalizedOffset;
        _explicitPresentationKey = nextKey;

        if (structureChanged || _explicitColumns is null)
        {
            _explicitColumns = columns
                .Select(column => new FileListColumn(
                    column.Id,
                    column.Label,
                    column.Sort,
                    column.Width,
                    column.MinWidth,
                    column.MaxWidth))
                .ToArray();
            _renderedColumnKey = "";
            ApplyRow();
            return;
        }

        ApplyHorizontalOffset();
    }

    private static void OnRowChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is FileRowView view)
        {
            // A recycled container shows a different item: never rename the wrong file.
            if (view._renameRow is not null && !ReferenceEquals(view._renameRow, args.NewValue))
            {
                view.EndRename(restoreFocus: false);
            }

            // Nor mark another row as the folder a drag is over.
            view.SetDropTarget(false);
            view.ApplyRow();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ColumnLayoutHost.Changed += OnColumnsChanged;
        FileListViewHost.Changed += OnViewSettingsChanged;
        FileListHorizontalScrollHost.Changed += OnHorizontalScrollChanged;
        FileListThumbnailHost.Changed += OnThumbnailsChanged;
        ShellIconLoader.Changed += OnIconsChanged;
        ApplyColumns();
        ApplyRow();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ColumnLayoutHost.Changed -= OnColumnsChanged;
        FileListViewHost.Changed -= OnViewSettingsChanged;
        FileListHorizontalScrollHost.Changed -= OnHorizontalScrollChanged;
        FileListThumbnailHost.Changed -= OnThumbnailsChanged;
        ShellIconLoader.Changed -= OnIconsChanged;
        CancelThumbnailLoad();
    }

    private void OnIconsChanged(object? sender, EventArgs e)
    {
        // A real file icon arrived; re-read it from the cache only for the matching row.
        if (Row is { } row && _iconImage is not null
            && (sender is not string changedPath || PathRules.PathsEqual(changedPath, row.Path))
            && !FileListThumbnailHost.ShouldUseThumbnails(row, IconSizeFor(row.Pane)))
        {
            _iconImage.Source = ShellIconLoader.ForEntry(row.Path, row.IsDir, IconSizeFor(row.Pane), row.Size, row.ModifiedText);
        }
    }

    private void OnColumnsChanged(object? sender, EventArgs e)
    {
        ApplyColumns();
    }

    private void OnViewSettingsChanged(object? sender, EventArgs e)
    {
        ApplyColumns();
        ApplyRow();
    }

    private void OnHorizontalScrollChanged(object? sender, EventArgs e)
    {
        ApplyHorizontalOffset();
    }

    private void OnThumbnailsChanged(object? sender, EventArgs e)
    {
        ApplyRow();
    }

    private void ApplyRow()
    {
        if (Row is null)
        {
            return;
        }

        ApplyColumns();
        ApplyIcon();
        ApplyLinkBadge(Row);
        Opacity = EntryPresentation.RowOpacity(Row.IsCut, Row.IsHidden);

        if (_nameText is not null)
        {
            _nameText.Text = Row.Name;
            ToolTipService.SetToolTip(_nameText, Row.Name);
        }

        var isTileView = ViewFor(Row.Pane) == "tiles";

        if (_metadataText is not null)
        {
            var value = isTileView ? TilePrimaryMetadataText(Row) : MetadataText(Row);
            _metadataText.Text = value;
            ToolTipService.SetToolTip(_metadataText, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        if (_secondaryText is not null)
        {
            var value = isTileView ? Row.ModifiedText : SecondaryText(Row);
            _secondaryText.Text = value;
            _secondaryText.Foreground = SecondaryTextBrush(isTileView);
            ToolTipService.SetToolTip(_secondaryText, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        foreach (var (id, text) in _textCells)
        {
            var value = Row.ColumnText(id);
            text.Text = value;
            if (string.Equals(id, ColumnLayout.DecorationColumnId, StringComparison.OrdinalIgnoreCase))
            {
                text.Foreground = DecorationBrush();
                text.FontWeight = string.IsNullOrWhiteSpace(value)
                    ? Microsoft.UI.Text.FontWeights.Normal
                    : Microsoft.UI.Text.FontWeights.SemiBold;
                ToolTipService.SetToolTip(text, DecorationTooltipFor(Row, value));
                continue;
            }

            ToolTipService.SetToolTip(
                text,
                string.Equals(value, EntryPresentation.PendingMark, StringComparison.Ordinal)
                    ? "Not read yet. Click to read it."
                    : string.IsNullOrWhiteSpace(value) ? null : value);
        }

        ApplyTagPip(Row.TagColor);
        AutomationProperties.SetName(this, Row.AutomationName);
    }

    private void ApplyColumns()
    {
        var pane = Row?.Pane ?? PaneId.Primary;
        var visible = VisibleColumnsFor(pane);
        var view = ViewFor(pane);
        var iconSize = IconSizeFor(pane);
        var columnKey = view == "details"
            ? ColumnSignature(visible)
            : "";
        var key = $"{view}:{iconSize}:{columnKey}";
        if (!string.Equals(_renderedColumnKey, key, StringComparison.Ordinal))
        {
            RebuildLayout(view, iconSize, visible);
            _renderedColumnKey = key;
        }

        if (view == "tiles")
        {
            var tileWidth = FileTileLayoutMetrics.ContentWidthFor(iconSize);
            RowGrid.Width = tileWidth;
            RowGrid.HorizontalAlignment = HorizontalAlignment.Left;
            MinWidth = tileWidth;
            ApplyHorizontalOffset();
            return;
        }

        if (view != "details")
        {
            MinWidth = 0;
            RowGrid.Width = double.NaN;
            RowGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
            ApplyHorizontalOffset();
            return;
        }

        var total = 0.0;
        for (var index = 0; index < visible.Count && index < RowGrid.ColumnDefinitions.Count; index++)
        {
            var column = visible[index];
            RowGrid.ColumnDefinitions[index].Width = new GridLength(column.Width);
            total += column.Width;
        }

        RowGrid.Width = total;
        RowGrid.HorizontalAlignment = HorizontalAlignment.Left;
        MinWidth = total;
        ApplyHorizontalOffset();
    }

    private void ApplyHorizontalOffset()
    {
        var pane = Row?.Pane ?? PaneId.Primary;
        var details = ViewFor(pane) == "details";
        var offset = details ? HorizontalOffsetFor(pane) : 0;
        _rowTransform.X = Math.Abs(offset) > 0.5 ? -offset : 0;
    }

    private void ApplyIcon()
    {
        if (_iconImage is null || Row is null)
        {
            CancelThumbnailLoad();
            return;
        }

        var row = Row;
        var iconSize = IconSizeFor(row.Pane);
        _iconImage.Width = iconSize;
        _iconImage.Height = iconSize;
        CancelThumbnailLoad();
        _iconImage.Source = ShellIconLoader.ForEntry(row.Path, row.IsDir, iconSize, row.Size, row.ModifiedText);

        if (!FileListThumbnailHost.ShouldUseThumbnails(row, iconSize))
        {
            return;
        }

        var cached = FileListThumbnailHost.CachedThumbnail(row, iconSize);
        if (cached is not null)
        {
            _iconImage.Source = cached;
            return;
        }

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;
        _ = LoadThumbnailAsync(row, iconSize, cts);
    }

    private async Task LoadThumbnailAsync(FileRow row, int iconSize, CancellationTokenSource cts)
    {
        try
        {
            var source = await FileListThumbnailHost.LoadThumbnailAsync(row, iconSize, cts.Token);
            if (source is null || !IsCurrentThumbnailTarget(row, iconSize, cts.Token))
            {
                return;
            }

            _iconImage!.Source = source;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_thumbnailCts, cts))
            {
                _thumbnailCts = null;
            }

            cts.Dispose();
        }
    }

    private bool IsCurrentThumbnailTarget(FileRow row, int iconSize, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested
            && _iconImage is not null
            && Row is not null
            && Row.Pane == row.Pane
            && string.Equals(Row.Path, row.Path, StringComparison.OrdinalIgnoreCase)
            && IconSizeFor(Row.Pane) == iconSize;
    }

    private void CancelThumbnailLoad()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts = null;
    }

    private void RebuildLayout(string view, int iconSize, IReadOnlyList<FileListColumn> columns)
    {
        ResetLayout();
        switch (view)
        {
            case "list":
                RebuildListLayout(iconSize);
                break;
            case "tiles":
                RebuildTileLayout(iconSize);
                break;
            case "content":
                RebuildContentLayout(iconSize);
                break;
            default:
                RebuildDetailsLayout(columns, iconSize);
                break;
        }
    }

    private void ResetLayout()
    {
        RowGrid.ColumnDefinitions.Clear();
        RowGrid.RowDefinitions.Clear();
        RowGrid.Children.Clear();
        RowGrid.Width = double.NaN;
        RowGrid.MinHeight = 28;
        RowGrid.ColumnSpacing = 10;
        MinWidth = 0;
        RowGrid.RowSpacing = 0;
        _textCells.Clear();
        _tagPip = null;
        _iconImage = null;
        _linkBadge = null;
        _nameText = null;
        _metadataText = null;
        _secondaryText = null;
    }

    private void RebuildDetailsLayout(IReadOnlyList<FileListColumn> columns, int iconSize)
    {
        RowGrid.MinHeight = Math.Max(28, iconSize + 10);
        RowGrid.ColumnSpacing = 0;
        RowGrid.HorizontalAlignment = HorizontalAlignment.Left;

        var total = 0.0;
        for (var index = 0; index < columns.Count; index++)
        {
            var column = columns[index];
            RowGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(column.Width),
            });
            total += column.Width;

            FrameworkElement cell = column.Id == "name"
                ? CreateNameCell(iconSize, wrapName: false)
                : CreateTextCell(column.Id);
            Grid.SetColumn(cell, index);
            RowGrid.Children.Add(cell);
        }

        RowGrid.Width = total;
        MinWidth = total;
    }

    private void RebuildListLayout(int iconSize)
    {
        RowGrid.MinHeight = Math.Max(30, iconSize + 10);
        RowGrid.ColumnSpacing = 8;
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _tagPip = CreateTagPip();
        Grid.SetColumn(_tagPip, 0);
        RowGrid.Children.Add(_tagPip);

        _iconImage = CreateIcon(iconSize);
        Grid.SetColumn(_iconImage, 1);
        RowGrid.Children.Add(_iconImage);
        AddLinkBadge(RowGrid, 1);

        var text = new Grid { ColumnSpacing = 10 };
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _nameText = CreateNameText(wrapName: false);
        _metadataText = CreateMetadataText();
        Grid.SetColumn(_nameText, 0);
        Grid.SetColumn(_metadataText, 1);
        text.Children.Add(_nameText);
        text.Children.Add(_metadataText);
        Grid.SetColumn(text, 2);
        RowGrid.Children.Add(text);
    }

    private void RebuildTileLayout(int iconSize)
    {
        if (FileTileLayoutMetrics.UsesStackedLayout(iconSize))
        {
            RebuildStackedTileLayout(iconSize);
            return;
        }

        RowGrid.Width = FileTileLayoutMetrics.ContentWidthFor(iconSize);
        RowGrid.MinHeight = FileTileLayoutMetrics.MinHeightFor(iconSize);
        RowGrid.ColumnSpacing = 10;
        RowGrid.HorizontalAlignment = HorizontalAlignment.Left;
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconHost = new Grid();
        _iconImage = CreateIcon(iconSize);
        iconHost.Children.Add(_iconImage);
        AddLinkBadge(iconHost, 0);
        _tagPip = CreateTagPip();
        _tagPip.HorizontalAlignment = HorizontalAlignment.Right;
        _tagPip.VerticalAlignment = VerticalAlignment.Top;
        iconHost.Children.Add(_tagPip);
        Grid.SetColumn(iconHost, 0);
        RowGrid.Children.Add(iconHost);

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
        };
        _nameText = CreateNameText(wrapName: true);
        _metadataText = CreateMetadataText();
        _secondaryText = CreateMetadataText(opacity: 0.74);
        stack.Children.Add(_nameText);
        stack.Children.Add(_metadataText);
        stack.Children.Add(_secondaryText);
        Grid.SetColumn(stack, 1);
        RowGrid.Children.Add(stack);
    }

    private void RebuildStackedTileLayout(int iconSize)
    {
        RowGrid.Width = FileTileLayoutMetrics.ContentWidthFor(iconSize);
        RowGrid.MinHeight = FileTileLayoutMetrics.MinHeightFor(iconSize);
        RowGrid.ColumnSpacing = 0;
        RowGrid.RowSpacing = 7;
        RowGrid.HorizontalAlignment = HorizontalAlignment.Left;
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var iconHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _iconImage = CreateIcon(iconSize);
        iconHost.Children.Add(_iconImage);
        AddLinkBadge(iconHost, 0);
        _tagPip = CreateTagPip();
        _tagPip.HorizontalAlignment = HorizontalAlignment.Right;
        _tagPip.VerticalAlignment = VerticalAlignment.Top;
        iconHost.Children.Add(_tagPip);
        Grid.SetRow(iconHost, 0);
        RowGrid.Children.Add(iconHost);

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Spacing = 2,
        };
        _nameText = CreateNameText(wrapName: true);
        _nameText.HorizontalAlignment = HorizontalAlignment.Stretch;
        _nameText.TextAlignment = TextAlignment.Center;
        _metadataText = CreateMetadataText();
        _metadataText.HorizontalAlignment = HorizontalAlignment.Stretch;
        _metadataText.TextAlignment = TextAlignment.Center;
        _secondaryText = CreateMetadataText(opacity: 0.74);
        _secondaryText.HorizontalAlignment = HorizontalAlignment.Stretch;
        _secondaryText.TextAlignment = TextAlignment.Center;
        stack.Children.Add(_nameText);
        stack.Children.Add(_metadataText);
        stack.Children.Add(_secondaryText);
        Grid.SetRow(stack, 1);
        RowGrid.Children.Add(stack);
    }

    private void RebuildContentLayout(int iconSize)
    {
        RowGrid.MinHeight = Math.Max(54, iconSize + 14);
        RowGrid.ColumnSpacing = 12;
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconHost = new Grid();
        _iconImage = CreateIcon(iconSize);
        iconHost.Children.Add(_iconImage);
        AddLinkBadge(iconHost, 0);
        _tagPip = CreateTagPip();
        _tagPip.HorizontalAlignment = HorizontalAlignment.Right;
        _tagPip.VerticalAlignment = VerticalAlignment.Top;
        iconHost.Children.Add(_tagPip);
        Grid.SetColumn(iconHost, 0);
        RowGrid.Children.Add(iconHost);

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
        };
        _nameText = CreateNameText(wrapName: false);
        _metadataText = CreateMetadataText();
        _secondaryText = CreateMetadataText(opacity: 0.74);
        stack.Children.Add(_nameText);
        stack.Children.Add(_metadataText);
        stack.Children.Add(_secondaryText);
        Grid.SetColumn(stack, 1);
        RowGrid.Children.Add(stack);
    }

    private Grid CreateNameCell(int iconSize, bool wrapName)
    {
        var cell = new Grid
        {
            ColumnSpacing = 9,
        };
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _tagPip = CreateTagPip();
        Grid.SetColumn(_tagPip, 0);
        cell.Children.Add(_tagPip);

        _iconImage = CreateIcon(iconSize);
        Grid.SetColumn(_iconImage, 1);
        cell.Children.Add(_iconImage);
        AddLinkBadge(cell, 1);

        _nameText = CreateNameText(wrapName);
        Grid.SetColumn(_nameText, 2);
        cell.Children.Add(_nameText);
        return cell;
    }

    private static Ellipse CreateTagPip()
    {
        return new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
    }

    /// <summary>A small glyph over the icon's lower left, shown for a link (another for a broken one).</summary>
    private void AddLinkBadge(Panel parent, int column)
    {
        _linkBadge = new FontIcon
        {
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(_linkBadge, column);
        parent.Children.Add(_linkBadge);
    }

    private void ApplyLinkBadge(FileRow row)
    {
        if (_linkBadge is null)
        {
            return;
        }

        _linkBadge.Glyph = row.LinkBadge ?? "";
        _linkBadge.Visibility = row.LinkBadge is null ? Visibility.Collapsed : Visibility.Visible;
        _linkBadge.Foreground = Brush(row.LinkState == "broken" ? "SfDecorationDeletedBrush" : "SfAccentBrush");
        ToolTipService.SetToolTip(_linkBadge, row.LinkBadge is null ? null : row.LinkText);
    }

    private static Image CreateIcon(int iconSize)
    {
        return new Image
        {
            Width = iconSize,
            Height = iconSize,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
        };
    }

    private TextBlock CreateNameText(bool wrapName)
    {
        return new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
            Foreground = Brush("SfTextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = wrapName ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MaxLines = wrapName ? 2 : 1,
        };
    }

    private FrameworkElement CreateTextCell(string id)
    {
        var text = CreateMetadataText();
        text.Margin = new Thickness(10, 0, 8, 0);
        text.Tag = id;
        text.Tapped += OnTextCellTapped;
        _textCells[id] = text;
        return text;
    }

    /// <summary>A click on a lazy column's "…" reads that one value; any other click is the row's.</summary>
    private void OnTextCellTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Row is not { } row
            || sender is not TextBlock { Tag: string id } cell
            || !string.Equals(cell.Text, EntryPresentation.PendingMark, StringComparison.Ordinal)
            || ColumnLayoutHost.For(row.Pane).Find(id)?.FactKind is not { } kind)
        {
            return;
        }

        LazyColumnHost.RequestFact(row.Pane, row.Path, kind);
    }

    private TextBlock CreateMetadataText(double opacity = 0.9)
    {
        return new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Foreground = Brush("SfTextMutedBrush"),
            Opacity = opacity,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
    }

    private static string MetadataText(FileRow row)
    {
        var sizeOrItems = row.IsDir && !string.IsNullOrWhiteSpace(row.ItemsText) ? row.ItemsText : row.SizeText;
        return string.Join("  ", new[] { sizeOrItems, row.TypeText, row.ModifiedText }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string TilePrimaryMetadataText(FileRow row)
    {
        var sizeOrItems = row.IsDir && !string.IsNullOrWhiteSpace(row.ItemsText) ? row.ItemsText : row.SizeText;
        return string.Join("  ", new[] { sizeOrItems, row.TypeText }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string SecondaryText(FileRow row)
    {
        return EntryPresentation.ContentSecondaryText(
            row.ParentText,
            row.DecorationText,
            row.SymlinkText,
            row.ExtensionText);
    }

    /// <summary>The decoration's tooltip, else its text; null when the row has no decoration.</summary>
    private static string? DecorationTooltipFor(FileRow row, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(row.DecorationTooltip) ? text : row.DecorationTooltip;
    }

    /// <summary>
    /// The decoration's brush: the plugin's key only when the allow-list holds it (else <c>SfTextMutedBrush</c>),
    /// looked up against this row so it follows the row's actual theme.
    /// </summary>
    private Brush DecorationBrush() =>
        ThemeResourceLookup.Brush(this, DecorationBrushKeys.Normalize(Row?.DecorationBrushKey));

    /// <summary>The secondary line is drawn in the decoration's brush when it leads with the decoration text.</summary>
    private Brush SecondaryTextBrush(bool isTileView) =>
        Row is not null && !isTileView && !string.IsNullOrWhiteSpace(Row.DecorationText) && string.IsNullOrWhiteSpace(Row.SymlinkText)
            ? DecorationBrush()
            : Brush("SfTextMutedBrush");

    private void ApplyTagPip(string color)
    {
        var brush = TryBrush(color);
        if (brush is null)
        {
            if (_tagPip is not null)
            {
                _tagPip.Visibility = Visibility.Collapsed;
            }

            return;
        }

        if (_tagPip is null)
        {
            return;
        }

        _tagPip.Fill = brush;
        _tagPip.Visibility = Visibility.Visible;
    }

    private void ApplyThemeResources()
    {
        if (_nameText is not null)
        {
            _nameText.Foreground = Brush("SfTextPrimaryBrush");
        }

        if (_metadataText is not null)
        {
            _metadataText.Foreground = Brush("SfTextMutedBrush");
        }

        if (_secondaryText is not null)
        {
            var isTileView = Row is not null && ViewFor(Row.Pane) == "tiles";
            _secondaryText.Foreground = SecondaryTextBrush(isTileView);
        }

        foreach (var (id, text) in _textCells)
        {
            text.Foreground = string.Equals(id, ColumnLayout.DecorationColumnId, StringComparison.OrdinalIgnoreCase)
                ? DecorationBrush()
                : Brush("SfTextMutedBrush");
        }
    }

    private Brush Brush(string key)
    {
        return ThemeResourceLookup.Brush(this, key);
    }

    private IReadOnlyList<FileListColumn> VisibleColumnsFor(PaneId pane) =>
        _explicitColumns ?? ColumnLayoutHost.For(pane).VisibleColumns;

    private string ViewFor(PaneId pane) =>
        _explicitView ?? FileListViewHost.ViewFor(pane);

    private int IconSizeFor(PaneId pane) =>
        _explicitIconSize ?? FileListViewHost.IconSizeFor(pane);

    private double HorizontalOffsetFor(PaneId pane) =>
        _explicitView == "details"
            ? _explicitHorizontalOffset
            : FileListHorizontalScrollHost.OffsetFor(pane);

    private static string ColumnSignature(IReadOnlyList<FileListColumn> columns) =>
        string.Join('\u001f', columns.Select(column => $"{column.Id}:{column.Width:0.###}"));

    [ThreadStatic]
    private static Dictionary<string, SolidColorBrush>? s_tagBrushCache;

    private static Brush? TryBrush(string color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return null;
        }

        try
        {
            var hex = color.Trim().TrimStart('#');
            if (hex.Length != 6)
            {
                return null;
            }

            var cache = s_tagBrushCache ??= new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
            if (cache.TryGetValue(hex, out var cached))
            {
                return cached;
            }

            var r = Convert.ToByte(hex[..2], 16);
            var g = Convert.ToByte(hex[2..4], 16);
            var b = Convert.ToByte(hex[4..6], 16);
            if (cache.Count >= 128)
            {
                cache.Clear();
            }

            var brush = new SolidColorBrush(Color.FromArgb(255, r, g, b));
            cache[hex] = brush;
            return brush;
        }
        catch
        {
            return null;
        }
    }
}

public static class ColumnLayoutHost
{
    public static event EventHandler? Changed;

    private static ColumnLayout _primary = new();
    private static ColumnLayout _secondary = new();
    private static ColumnLayout? _effectivePrimary;
    private static ColumnLayout? _effectiveSecondary;
    private static string _effectiveSignature = "";

    public static ColumnLayout For(PaneId pane) =>
        pane == PaneId.Secondary ? _effectiveSecondary ?? _secondary : _effectivePrimary ?? _primary;

    public static void Attach(ColumnLayout primary, ColumnLayout secondary)
    {
        Unhook(_primary);
        Unhook(_secondary);
        _primary = primary;
        _secondary = secondary;
        _effectivePrimary = null;
        _effectiveSecondary = null;
        _effectiveSignature = "";
        Hook(_primary);
        Hook(_secondary);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Detach(ColumnLayout primary, ColumnLayout secondary)
    {
        Unhook(primary);
        Unhook(secondary);
        if (ReferenceEquals(_primary, primary))
        {
            _primary = new ColumnLayout();
        }

        if (ReferenceEquals(_secondary, secondary))
        {
            _secondary = new ColumnLayout();
        }

        _effectivePrimary = null;
        _effectiveSecondary = null;
        _effectiveSignature = "";
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyEffective(ColumnLayout primary, ColumnLayout secondary)
    {
        var signature = Signature(primary) + "|" + Signature(secondary);
        if (string.Equals(_effectiveSignature, signature, StringComparison.Ordinal))
        {
            return;
        }

        _effectivePrimary = primary;
        _effectiveSecondary = secondary;
        _effectiveSignature = signature;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void Hook(ColumnLayout layout) => layout.Changed += OnLayoutChanged;

    private static void Unhook(ColumnLayout layout) => layout.Changed -= OnLayoutChanged;

    private static void OnLayoutChanged(object? sender, EventArgs e) => Changed?.Invoke(sender, e);

    private static string Signature(ColumnLayout layout) =>
        string.Join('\u001f', layout.VisibleColumns.Select(column => $"{column.Id}:{column.Width:0.###}"));
}

public static class FileListViewHost
{
    public static event EventHandler? Changed;

    private static string _primaryView = UiSettings.NormalizeDefaultView(null);
    private static string _secondaryView = UiSettings.NormalizeDefaultView(null);
    private static int _primaryIconSize = UiSettings.NormalizeIconSize((int?)null);
    private static int _secondaryIconSize = UiSettings.NormalizeIconSize((int?)null);

    public static string ViewFor(PaneId pane) =>
        pane == PaneId.Secondary ? _secondaryView : _primaryView;

    public static int IconSizeFor(PaneId pane) =>
        pane == PaneId.Secondary ? _secondaryIconSize : _primaryIconSize;

    public static void Apply(PaneId pane, string? view, int iconSize)
    {
        var nextView = UiSettings.NormalizeDefaultView(view);
        var nextIconSize = UiSettings.NormalizeIconSize(iconSize);
        if (pane == PaneId.Secondary)
        {
            if (string.Equals(_secondaryView, nextView, StringComparison.Ordinal) && _secondaryIconSize == nextIconSize)
            {
                return;
            }

            _secondaryView = nextView;
            _secondaryIconSize = nextIconSize;
        }
        else
        {
            if (string.Equals(_primaryView, nextView, StringComparison.Ordinal) && _primaryIconSize == nextIconSize)
            {
                return;
            }

            _primaryView = nextView;
            _primaryIconSize = nextIconSize;
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }
}

public static class FileListHorizontalScrollHost
{
    public static event EventHandler? Changed;

    private static double _primaryOffset;
    private static double _secondaryOffset;

    public static double OffsetFor(PaneId pane) =>
        pane == PaneId.Secondary ? _secondaryOffset : _primaryOffset;

    public static void Apply(PaneId pane, double offset)
    {
        var next = Math.Max(0, offset);
        ref var current = ref OffsetRef(pane);
        if (Math.Abs(current - next) <= 0.5)
        {
            return;
        }

        current = next;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static ref double OffsetRef(PaneId pane)
    {
        if (pane == PaneId.Secondary)
        {
            return ref _secondaryOffset;
        }

        return ref _primaryOffset;
    }
}
