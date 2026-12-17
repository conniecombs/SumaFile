using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

public sealed partial class FileComparisonView : UserControl
{
    private readonly ComparisonDocument _document;
    private IReadOnlyList<ComparisonLine> _rows = [];
    private int _revision;

    internal FileComparisonView(FileComparison files)
    {
        _document = new(files);
        InitializeComponent();
        LeftTitle.Text = $"Left   {files.LeftName}   ·   {EntryPresentation.FormatFileSize(files.LeftSize)}";
        RightTitle.Text = $"Right   {files.RightName}   ·   {EntryPresentation.FormatFileSize(files.RightSize)}";
        void FitPaths()
        {
            if (LeftPath.ActualWidth < 5 || RightPath.ActualWidth < 5) return;
            var (left, right) = PathCaption.Pair(files.LeftPath, files.RightPath,
                LeftPath.ActualWidth - 3, RightPath.ActualWidth - 3, PathCaptionView.Measure(LeftPath.FontSize));
            LeftPath.Text = left;
            RightPath.Text = right;
        }
        LeftPath.Text = files.LeftPath;
        RightPath.Text = files.RightPath;
        LeftPath.SizeChanged += (_, _) => FitPaths();
        RightPath.SizeChanged += (_, _) => FitPaths();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LeftPath, files.LeftPath);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RightPath, files.RightPath);
        ToolTipService.SetToolTip(LeftPath, files.LeftPath);
        ToolTipService.SetToolTip(RightPath, files.RightPath);
        Summary.Text = _document.Summary;
        if (_document.IsBinary)
        {
            OnlyChanges.Visibility = Visibility.Collapsed;
            Find.PlaceholderText = "Find hex or text in the displayed rows";
        }
        Empty.Text = _document.Lines.Count > 0 ? "No matching rows" : "No differing rows";
        Loaded += (_, _) => { FitPaths(); Reveal(); };
        Unloaded += (_, _) => _revision++;
        SizeChanged += (_, e) => DetailViewer.MaxHeight = Math.Clamp(e.NewSize.Height * 0.22, 44, 160);
        Refresh();
    }

    private void Refresh()
    {
        var index = (Lines.SelectedItem as ComparisonLine)?.Index;
        _rows = _document.Filter(Find.Text, OnlyChanges.IsChecked == true);
        Lines.ItemsSource = _rows;
        Empty.Visibility = _rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        var first = ComparisonDocument.FindChange(_rows, -1, 1);
        PreviousEdit.IsEnabled = NextEdit.IsEnabled = first >= 0;
        var current = _rows.FirstOrDefault(row => row.Index == index);
        if (current is not null) Lines.SelectedItem = current;
        else if (_rows.Count > 0) Lines.SelectedIndex = Math.Max(0, first);
        RenderSelection();
        Reveal();
    }

    private void Reveal()
    {
        if (Lines.SelectedItem is not null) Lines.ScrollIntoView(Lines.SelectedItem);
    }

    private void RenderSelection()
    {
        var line = Lines.SelectedItem as ComparisonLine;
        LeftDetail.Text = line?.Left ?? "";
        RightDetail.Text = line?.Right ?? "";
        DetailViewer.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        DetailViewer.ChangeView(null, 0, null, true);
        Position.Text = line is null ? "" : $"{Lines.SelectedIndex + 1:N0} of {_rows.Count:N0}   ·   "
            + (_document.IsBinary ? $"Offset 0x{line.LeftNumber}" : line.Kind switch
            {
                "added" => $"Added on right, line {line.RightNumber}",
                "removed" => $"Removed on right, left line {line.LeftNumber}",
                "modified" => $"Changed   ·   Left {line.LeftNumber}   ·   Right {line.RightNumber}",
                _ => $"Unchanged   ·   Left {line.LeftNumber}   ·   Right {line.RightNumber}",
            });
    }

    private void Step(int direction)
    {
        var next = ComparisonDocument.FindChange(_rows, Lines.SelectedIndex, direction);
        if (next < 0) return;
        Lines.SelectedIndex = next;
        Reveal();
    }

    private async void OnFilter(object sender, TextChangedEventArgs e)
    {
        var mine = ++_revision;
        await Task.Delay(100);
        if (mine == _revision && IsLoaded) Refresh();
    }

    private void OnOnlyChanges(object sender, RoutedEventArgs e) => Refresh();
    private void OnLine(object sender, SelectionChangedEventArgs e) => RenderSelection();
    private void OnPrevious(object sender, RoutedEventArgs e) => Step(-1);
    private void OnNext(object sender, RoutedEventArgs e) => Step(1);

    private void OnComparisonKey(object sender, KeyRoutedEventArgs e)
    {
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.F7)
        {
            Step(Down(VirtualKey.Shift) ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.F && Down(VirtualKey.Control))
        {
            Find.Focus(FocusState.Keyboard);
            Find.SelectAll();
            e.Handled = true;
        }
    }
}
