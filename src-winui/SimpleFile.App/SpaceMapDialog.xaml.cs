using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using Windows.UI;

namespace SimpleFile.App;

public sealed record SpaceMapRow(SpaceItem Item, string Share, SolidColorBrush Color)
{
    public SolidColorBrush RowBrush => Color;
    public string RowName => Item.Name;
    public string FormattedSize => Item.Size;
    public string RowInfo => Item.Kind switch
    {
        SpaceKind.Folder => $"Folder  ·  {Share}  ·  {Item.Files:N0} files",
        SpaceKind.Group => $"Grouped  ·  {Share}",
        _ => $"File  ·  {Share}",
    };

    public string Tip => $"{Item.Name}\n{RowInfo}  ·  {Item.Size}\n{Item.Description}";
}

public sealed partial class SpaceMapDialog : ContentDialog
{
    private readonly Func<string?, Task<string?>> _pick;
    private readonly Stack<(string Path, SpaceItem Folder)> _history = new();
    private string _path;
    private SpaceItem? _folder;
    private IReadOnlyList<SpaceMapRow> _rows = [];
    private CancellationTokenSource? _scan;
    private bool _closed;
    private SpaceItem? Selected => (Rows.SelectedItem as SpaceMapRow)?.Item;
    internal bool ShowFile => Selected?.Kind == SpaceKind.File;
    internal string Target => Selected is { Kind: not SpaceKind.Group } child ? Path.Combine(_path, child.Name) : _path;
    private static readonly int[] Palette =
        [0x245B9E, 0x08776F, 0x7452AD, 0xAD5431, 0x326B8C, 0x984673, 0x496F3E, 0x695096, 0x925E1B];

    internal SpaceMapDialog(XamlRoot root, string path, Func<string?, Task<string?>> pick)
    {
        _path = path;
        _pick = pick;
        InitializeComponent();
        XamlRoot = root;
        Adapt();
        Opened += async (_, _) =>
        {
            root.Changed += OnRootSize;
            if (Path.IsPathFullyQualified(_path)) await ScanAsync(_path);
            else Empty.Text = "Choose a folder or drive to explore.";
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _scan?.Cancel();
            root.Changed -= OnRootSize;
        };
    }

    private void OnRootSize(XamlRoot sender, XamlRootChangedEventArgs args) => Adapt();
    private void OnToggle(object sender, RoutedEventArgs e) => Adapt();

    private void Adapt()
    {
        Body.Width = Math.Clamp(XamlRoot.Size.Width - 124, 340, 1000);
        Body.Height = Math.Clamp(XamlRoot.Size.Height - 230, 300, 600);
        var narrow = Body.Width < 710;
        var showMap = !narrow || Toggle.IsChecked != true;
        Toggle.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        Toggle.Content = showMap ? "List" : "Map";
        Display.ColumnSpacing = narrow ? 0 : 12;
        MapWidth.Width = showMap ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ListWidth.Width = narrow ? showMap ? new GridLength(0) : new GridLength(1, GridUnitType.Star)
            : new GridLength(Math.Min(338, Body.Width * 0.38));
        Surface.Visibility = showMap ? Visibility.Visible : Visibility.Collapsed;
        Rows.Visibility = narrow && showMap ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ScanAsync(string path, bool push = false)
    {
        if (_scan is not null || _closed) return;
        using var scan = new CancellationTokenSource();
        _scan = scan;
        Busy.Visibility = Visibility.Visible;
        Rescan.Content = "Stop";
        Choose.IsEnabled = Rows.IsEnabled = Display.IsHitTestVisible = Back.IsEnabled = Start.IsEnabled = false;
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        Detail.Text = $"Scanning {path}";
        if (_folder is null) { Empty.Text = "Measuring folders…"; SetPath(path); }
        try
        {
            var progress = new Progress<SpaceProgress>(p =>
            {
                if (scan != _scan || _closed || scan.IsCancellationRequested) return;
                Detail.Text = $"{p.Files:N0} files  ·  {EntryPresentation.FormatFileSize(p.Bytes)}  ·  {p.Path}";
            });
            var result = await Task.Run(() => SpaceMap.Scan(path, progress, scan.Token), scan.Token);
            if (_closed) return;
            scan.Token.ThrowIfCancellationRequested();
            if (push && _folder != null) _history.Push((_path, _folder));
            else _history.Clear();
            WarningText.Text = $"First {result.Warnings.Count} skipped in this scan\n\n" + string.Join("\n\n", result.Warnings);
            Warnings.Visibility = result.Root.Skipped > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowFolder(result.Path, result.Root);
        }
        catch (OperationCanceledException) { Status("Scan stopped."); }
        catch (Exception ex) { Status(ex.Message); }
        finally
        {
            _scan = null;
            if (!_closed)
            {
                Rescan.Content = "Rescan";
                Choose.IsEnabled = Rows.IsEnabled = Display.IsHitTestVisible = true;
                Busy.Visibility = Visibility.Collapsed;
                Buttons();
            }
        }

        void Status(string text)
        {
            if (_closed) return;
            if (_folder is null) Empty.Text = text;
            Detail.Text = text;
            ToolTipService.SetToolTip(Detail, text);
        }
    }

    private async void OnChoose(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _pick(_path) is { } folder && !_closed) await ScanAsync(folder);
        }
        catch (Exception ex) { Detail.Text = ex.Message; }
    }

    private async void OnRescan(object sender, RoutedEventArgs e)
    {
        if (_scan is not null) { _scan.Cancel(); return; }
        await ScanAsync(_path);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_history.TryPop(out var previous)) ShowFolder(previous.Path, previous.Folder);
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        while (_history.Count > 1) _history.Pop();
        OnBack(sender, e);
    }

    private void OnZoom(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (Selected is { } item) _ = ZoomAsync(item);
    }

    private async void OnDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Selected is { } item) await ZoomAsync(item);
    }

    private async Task ZoomAsync(SpaceItem item)
    {
        if (_folder is null || _scan is not null || item.Kind != SpaceKind.Folder) return;
        var path = Path.Combine(_path, item.Name);
        if (item.Children is null) { await ScanAsync(path, true); return; }
        _history.Push((_path, _folder));
        ShowFolder(path, item);
    }

    private void SetPath(string path)
    {
        Location.Text = path;
        ToolTipService.SetToolTip(Location, path);
    }

    private void ShowFolder(string path, SpaceItem folder)
    {
        _folder = folder;
        _path = path;
        SetPath(path);
        Total.Text = folder.Size;
        Counts.Text = folder.Description;
        ToolTipService.SetToolTip(Counts, Counts.Text);
        Empty.Text = folder.Bytes != 0 ? "" : folder.Files + folder.Folders == 0 && folder.Skipped == 0
            ? "This folder is empty." : "No measurable files here. Check the list for details.";
        _rows = (folder.Children ?? []).Select((item, i) =>
        {
            var share = folder.Bytes == 0 || item.Bytes == 0 ? 0.0 : item.Bytes / (double)folder.Bytes;
            var color = item.Kind == SpaceKind.Group ? 0x525E71 : Palette[i % Palette.Length];
            return new SpaceMapRow(item, share is > 0 and < 0.001 ? "<0.1%" : share.ToString("P1"),
                new SolidColorBrush(Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color)));
        }).ToArray();
        Rows.ItemsSource = _rows;
        Rows.SelectedIndex = -1;
        if (_rows.Count != 0) Rows.ScrollIntoView(_rows[0]);
        Describe();
        Draw();
    }

    private void OnSelection(object sender, SelectionChangedEventArgs e) => Describe();

    private void Buttons()
    {
        Start.IsEnabled = Back.IsEnabled = _scan is null && _history.Count > 0;
        IsPrimaryButtonEnabled = _folder != null && _scan is null;
        IsSecondaryButtonEnabled = Selected?.Kind == SpaceKind.Folder && _scan is null;
        PrimaryButtonText = ShowFile ? "Show in folder" : "Open folder";
    }

    private void Describe()
    {
        Buttons();
        Detail.Text = Selected switch
        {
            { Kind: SpaceKind.Group } => "Open this folder in the file pane to see all the smaller items.",
            { } child => $"{child.Name}  ·  {child.Size}  ·  {child.Description}",
            _ => "Click a folder to zoom in. Select a file to show it in its folder.",
        };
        ToolTipService.SetToolTip(Detail, Detail.Text);
    }

    private void OnChartSize(object sender, SizeChangedEventArgs e) => Draw();

    private void Draw()
    {
        Chart.Children.Clear();
        if (_folder?.Children is not { } items) return;
        foreach (var tile in TreemapLayout.Fit(items, Chart.ActualWidth, Chart.ActualHeight))
        {
            if (tile.Width < 5 || tile.Height < 5) continue;
            var row = _rows[tile.Index];
            var item = row.Item;
            var label = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
            void Line(string value, int size, bool strong)
            {
                label.Children.Add(new TextBlock
                {
                    Text = value, FontSize = size, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            var big = tile.Width > 148 && tile.Height > 100;
            if (tile.Width > 54 && tile.Height > 30)
            {
                if (big) Line(item.Kind == SpaceKind.Folder ? "Folder" : item.Kind == SpaceKind.File ? "File" : "Group", 12, false);
                Line(item.Name, big ? 18 : 13, true);
                if (tile.Height > 52) Line(tile.Width > 132 ? $"{item.Size}  ·  {row.Share}" : item.Size, big ? 15 : 12, false);
            }
            var button = new Button
            {
                Padding = new Thickness(big ? 15 : 6), Background = row.Color, BorderThickness = new Thickness(0),
                MinWidth = 0, MinHeight = 0, Width = tile.Width - 2, Height = tile.Height - 2, CornerRadius = new CornerRadius(5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                Content = label, IsTabStop = tile.Width >= 25 && tile.Height >= 25,
            };
            button.Resources["ButtonBackgroundPointerOver"] = row.Color;
            button.Resources["ButtonBackgroundPressed"] = row.Color;
            button.PointerEntered += (_, _) => button.Opacity = .85;
            button.PointerExited += (_, _) => button.Opacity = 1;
            button.Click += async (_, _) =>
            {
                if (item.Kind == SpaceKind.Folder) { await ZoomAsync(item); return; }
                Rows.SelectedItem = row;
                Rows.ScrollIntoView(row);
            };
            AutomationProperties.SetName(button, $"{item.Name} · {row.RowInfo} · {item.Size}");
            ToolTipService.SetToolTip(button, row.Tip);
            Canvas.SetLeft(button, tile.X + 1);
            Canvas.SetTop(button, tile.Y + 1);
            Chart.Children.Add(button);
        }
    }
}

public sealed partial class MainWindow
{
    private async Task ShowSpaceMapAsync()
    {
        if (_workspace is not { } workspace) return;
        var dialog = new SpaceMapDialog(Content.XamlRoot, workspace.Active.Path, PickFolderAsync);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || _workspace != workspace) return;
        var target = dialog.Target;
        var pane = workspace.ActivePane;
        var folder = dialog.ShowFile ? Path.GetDirectoryName(target)! : target;
        ClearSearchState();
        workspace.SetFilterQuery(pane, "");
        await workspace.NavigatePaneAsync(pane, folder);
        if (!dialog.ShowFile || !PathRules.PathsEqual(workspace.Pane(pane).Path, folder)) return;
        await RevealListedPathAsync(workspace, pane, target);
    }
}
