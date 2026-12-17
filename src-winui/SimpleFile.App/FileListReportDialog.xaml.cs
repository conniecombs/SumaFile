using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class FileListReportDialog : ContentDialog
{
    private readonly SelectionSource _source;
    private readonly IndexRanges _selected;
    private readonly DateTimeOffset _now = DateTimeOffset.Now;
    private readonly ReportColumn[] _available;
    private readonly List<ReportColumn> _chosen = [];
    private readonly string[] _visible;
    private readonly Func<string?, Task<string?>> _pickFolder;
    private readonly Func<Action<string>> _beginCopy;
    private ReportColumn[] _choices = [];
    private bool _ready, _reviewed;
    private CancellationTokenSource? _preview, _writing;
    private FileListReport? _report;
    internal SavedDocument? Saved { get; private set; }
    internal ReportTotals? Totals { get; private set; }

    internal FileListReportDialog(XamlRoot root, SelectionSource source, IndexRanges selected, ColumnLayout layout,
        string folder, Func<string?, Task<string?>> pickFolder, Func<Action<string>> beginCopy)
    {
        _source = source;
        _selected = selected;
        _available = ReportColumn.Available(layout);
        _visible = layout.VisibleIds.ToArray();
        _pickFolder = pickFolder;
        _beginCopy = beginCopy;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 130, 430, 790);
        Viewport.MaxHeight = Math.Max(230, root.Size.Height - 262);
        SetDestination(folder);
        Scope.Items.Add($"All {source.Count:N0} listed");
        if (selected.Count > 0) Scope.Items.Add($"{selected.Count:N0} selected");
        Scope.SelectedIndex = Scope.Items.Count - 1;
        Format.SelectedIndex = 0;
        FileName.Text = $"File list {_now:yyyy-MM-dd HHmmss}.csv";
        Closing += (_, args) =>
        {
            if (_writing != null)
            {
                args.Cancel = true;
                _writing.Cancel();
                Status.Text = "Stopping…";
            }
        };
        Closed += (_, _) => { _ready = false; _preview?.Cancel(); };
        _ready = true;
        Preset.SelectedIndex = 0;
    }

    private ListFormat Output => (ListFormat)Format.SelectedIndex;
    private IndexRanges Rows => Scope.SelectedIndex == 1 ? _selected : IndexRanges.Of((0, _source.Count));

    private void LoadPreset(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || Preset.SelectedIndex < 0) return;
        string[] ids = Preset.SelectedIndex switch
        {
            1 => _visible,
            2 => ["path"],
            3 => ["name", "rating", "labels", "note", "path"],
            _ => ["name", "type", "size", "date"],
        };
        _chosen.Clear();
        foreach (var id in ids)
            if (_available.FirstOrDefault(c => c.Id == id) is { } column) _chosen.Add(column);
        Headers.IsChecked = Preset.SelectedIndex != 2;
        RefreshColumns(0, preset: true);
    }

    private void RefreshColumns(int index, bool preset = false)
    {
        if (!preset) Preset.SelectedIndex = -1;
        _choices = _available.Except(_chosen).ToArray();
        static string TitleFor(ReportColumn c) => c.Label + (c.Formula != null ? "  ·  ƒ" : "");
        Choices.ItemsSource = _choices.Select(TitleFor).ToArray();
        Included.ItemsSource = _chosen.Select(TitleFor).ToArray();
        Included.SelectedIndex = Math.Min(index, _chosen.Count - 1);
        if (Included.SelectedItem is { } selected) Included.ScrollIntoView(selected);
        UpdateButtons();
        Preview();
    }

    private void Selection(object sender, SelectionChangedEventArgs e) { if (_ready) UpdateButtons(); }

    private void UpdateButtons()
    {
        Add.IsEnabled = Choices.SelectedIndex >= 0;
        Remove.IsEnabled = Included.SelectedIndex >= 0;
        Up.IsEnabled = Included.SelectedIndex > 0;
        Down.IsEnabled = Included.SelectedIndex >= 0 && Included.SelectedIndex < _chosen.Count - 1;
    }

    private void AddColumn(object sender, RoutedEventArgs e)
    {
        if (Choices.SelectedIndex < 0) return;
        _chosen.Add(_choices[Choices.SelectedIndex]);
        RefreshColumns(_chosen.Count - 1);
    }

    private void RemoveColumn(object sender, RoutedEventArgs e)
    {
        var i = Included.SelectedIndex;
        if (i < 0) return;
        _chosen.RemoveAt(i);
        RefreshColumns(i);
    }

    private void Move(object sender, RoutedEventArgs e)
    {
        var i = Included.SelectedIndex;
        var target = ReferenceEquals(sender, Up) ? i - 1 : i + 1;
        if (i < 0 || target < 0 || target >= _chosen.Count) return;
        (_chosen[i], _chosen[target]) = (_chosen[target], _chosen[i]);
        RefreshColumns(target);
    }

    private void ChangeFormat(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || Format.SelectedIndex < 0) return;
        FileName.Text = Path.ChangeExtension(FileName.Text, FileListReport.Extension(Output));
        Headers.Content = Output is ListFormat.Json or ListFormat.Html ? "Headings in copied table" : "Include headings";
        Preview();
    }

    private void Changed(object sender, RoutedEventArgs e) { if (_ready) Preview(); }

    private async void Preview()
    {
        _preview?.Cancel();
        using var cancel = new CancellationTokenSource();
        _preview = cancel;
        _reviewed = false;
        _report = null;
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        Sample.Children.Clear();
        Sample.RowDefinitions.Clear();
        Sample.ColumnDefinitions.Clear();
        Status.Text = "Reading a sample…";
        Hint.Text = "The report follows the current sort and filter. Folder sizes and on-demand details are omitted.";
        if (Preset.SelectedIndex == 1 && _visible.Length > _chosen.Count)
            Hint.Text = "The report omits on-demand columns and plugin status. Check the included columns above.";
        try
        {
            var report = new FileListReport(_source, Rows, _chosen, Headers.IsChecked == true, _now);
            var sample = await report.PreviewAsync(cancel.Token);
            if (!_ready || cancel.IsCancellationRequested) return;
            var heading = Output is ListFormat.Json or ListFormat.Html || Headers.IsChecked == true;
            for (int row = 0; row < sample.Count + (heading ? 1 : 0); row++)
                Sample.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < _chosen.Count; i++)
            {
                Sample.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                if (heading) Cell(0, i, Output == ListFormat.Json ? _chosen[i].Key : _chosen[i].Label, true);
                for (int j = 0; j < sample.Count; j++)
                {
                    var value = sample[j][i];
                    if (Output is ListFormat.Csv or ListFormat.Tsv && value.Length > 0 && _chosen[i].Formula?.IsNumber != true
                        && DelimitedText.Field(value).TrimStart('"').StartsWith('\'') && !value.StartsWith('\''))
                        value = "'" + value;
                    Cell(j + (heading ? 1 : 0), i, value, false);
                }
            }
            _report = report;
            _reviewed = true;
            Validate();
        }
        catch (Exception error) { if (!cancel.IsCancellationRequested) Status.Text = error.Message; }
        finally { if (_preview == cancel) _preview = null; }
    }

    private void Cell(int row, int column, string value, bool heading)
    {
        var cell = new TextBlock
        {
            Text = value.ReplaceLineEndings("  "), MaxWidth = 245, MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13,
        };
        if (heading) cell.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (value.Length > 20) ToolTipService.SetToolTip(cell, value.Length <= 1024 ? value : value[..1024] + "…");
        Grid.SetColumn(cell, column);
        Grid.SetRow(cell, row);
        Sample.Children.Add(cell);
    }

    private void NameChanged(object sender, TextChangedEventArgs e) { if (_ready) Validate(); }

    private void Validate()
    {
        if (!_reviewed || _writing != null) return;
        var extension = FileListReport.Extension(Output);
        var name = FileName.Text;
        IsSecondaryButtonEnabled = true;
        IsPrimaryButtonEnabled = Folder.Text.Length > 0 && AdvancedRename.IsValidFileName(name)
            && SyncPaths.ValidPart(name) && name.Length > extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        Status.Text = IsPrimaryButtonEnabled ? $"{Rows.Count:N0} rows   ·   {_chosen.Count} columns   ·   Existing files will be kept."
            : Folder.Text.Length == 0 ? "Choose a folder to save the report." : $"Enter a file name ending in {extension}.";
    }

    private void SetDestination(string path)
    {
        Folder.Text = path;
        Folder.Select(path.Length, 0);
        ToolTipService.SetToolTip(Folder, path);
    }

    private async void ChooseFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _pickFolder(Folder.Text) is { } folder && _ready)
            {
                SetDestination(folder);
                Validate();
            }
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    private async void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await WriteAsync(copy: false);
    }

    private async void Copy(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await WriteAsync(copy: true);
    }

    private async Task WriteAsync(bool copy)
    {
        if (_writing != null || _report is not { } report) return;
        using var cancel = new CancellationTokenSource();
        _writing = cancel;
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = Viewport.IsEnabled = false;
        CloseButtonText = "Stop";
        Progress.Value = 0;
        Progress.Maximum = Rows.Count;
        Progress.Visibility = Visibility.Visible;
        Status.Text = $"Preparing {Rows.Count:N0} rows…";
        string? message = null;
        try
        {
            var progress = new Progress<int>(i => { if (_writing == cancel) Progress.Value = i; });
            if (copy)
            {
                var publish = _beginCopy();
                var table = await report.CopyTableAsync(progress, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                publish(table);
                message = $"Copied {Rows.Count:N0} rows as a tab-separated table.";
            }
            else
            {
                var path = Path.Combine(Folder.Text, FileName.Text);
                (Saved, Totals) = await report.SaveAsync(path, Output, progress, cancel.Token);
            }
        }
        catch (OperationCanceledException) { message = "Stopped. No report was saved or copied."; }
        catch (Exception error) { message = error.Message; }
        finally
        {
            _writing = null;
            Progress.Visibility = Visibility.Collapsed;
            Viewport.IsEnabled = true;
            CloseButtonText = "Cancel";
            Validate();
            if (message != null) Status.Text = message;
            if (Saved != null) Hide();
        }
    }
}
