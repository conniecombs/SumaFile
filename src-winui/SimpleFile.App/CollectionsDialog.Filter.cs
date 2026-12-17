using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SimpleFile.App;

public sealed partial class CollectionsDialog
{
    private const int PageSize = 160;
    private int[] _indices = [];
    private int _offset;
    private CancellationTokenSource? _filter;

    private void FilterChanged(TextBox sender, TextBoxTextChangingEventArgs args) => Filter();
    private void OnlyMissing(object sender, RoutedEventArgs args) => Filter();

    private async void Filter()
    {
        if (!_ready) return;
        _filter?.Cancel();
        using var source = new CancellationTokenSource();
        _filter = source;
        var token = source.Token;
        var paths = Paths;
        var query = Find.Text.Trim();
        var problems = Problems.IsChecked == true ? _check?.Unavailable : null;
        _offset = 0;
        References.ItemsSource = null;
        Empty.Text = "";
        Next.IsEnabled = Previous.IsEnabled = false;
        Page.Text = "Filtering…";
        try
        {
            if (paths.Length > 5000 && query.Length > 0) await Task.Delay(125, token);
            var matches = await Task.Run(() =>
            {
                if (query.Length == 0 && problems is null) return Enumerable.Range(0, paths.Length).ToArray();
                var found = new List<int>();
                for (int i = 0; i < paths.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (problems != null && !problems.ContainsKey(paths[i])) continue;
                    if (paths[i].Contains(query, StringComparison.OrdinalIgnoreCase)) found.Add(i);
                }
                return found.ToArray();
            }, token);
            if (token.IsCancellationRequested) return;
            _indices = matches;
            ShowPage();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!token.IsCancellationRequested) Say(error.Message); }
        finally { if (_filter == source) _filter = null; }
    }

    private void Back(object sender, RoutedEventArgs args) { _offset = Math.Max(0, _offset - PageSize); ShowPage(); }
    private void Forward(object sender, RoutedEventArgs args)
    {
        if (_offset + PageSize < _indices.Length) _offset += PageSize;
        ShowPage();
    }

    private void ShowPage()
    {
        var paths = Paths;
        var end = Math.Min(_indices.Length, _offset + PageSize);
        Previous.IsEnabled = _offset > 0;
        Next.IsEnabled = end < _indices.Length;
        Page.Text = _indices.Length <= PageSize ? $"{_indices.Length:N0} items" : $"{_offset + 1:N0}–{end:N0} of {_indices.Length:N0}";
        Empty.Text = _indices.Length > 0 ? "" : paths.Length > 0 ? "No matching paths"
            : "Select files in a pane, then choose Add to collection.";
        var lines = _indices[_offset..end].Select(i =>
        {
            var path = paths[i];
            var status = _check is null ? "" : _check.Unavailable.GetValueOrDefault(path, "Available");
            return new CollectionLine(Path.GetFileName(path), Path.GetDirectoryName(path) ?? "", path, status);
        }).ToArray();
        References.ItemsSource = lines;
        if (lines.Length > 0) References.ScrollIntoView(lines[0]);
        UpdateButtons();
    }
}
