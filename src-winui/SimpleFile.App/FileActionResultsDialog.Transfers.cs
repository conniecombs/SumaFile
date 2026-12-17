using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class FileActionResultsDialog
{
    private readonly TransferReview? _transfer;
    private long _offset;

    internal FileActionResultsDialog(XamlRoot root, TransferReview transfer, Action<string>? copy = null)
        : this(root, [], copy)
    {
        _transfer = transfer;
        Title = transfer.Move ? "Move results" : "Copy results";
        Body.Height = Math.Clamp(root.Size.Height - 190, 300, 516);
        Body.RowSpacing = 8;
        Summary.MaxLines = 2;
        Summary.TextTrimming = TextTrimming.CharacterEllipsis;
        Search.PlaceholderText = "Search paths and errors";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Search, Search.PlaceholderText);
        Scope.Items.Clear();
        foreach (var name in new[] { "All items", "Completed", "Failed", "Skipped", "Pending", "Partial files", "Omitted streams" })
            Scope.Items.Add(name);
        Scope.SelectedIndex = (int)TransferReviewScope.All;
        Pass.Items.Add("All passes");
        for (var i = 1; i <= transfer.Counts.Count; i++) Pass.Items.Add($"Pass {i:N0}");
        Pass.SelectedIndex = 0;
        if (transfer.Counts.Count > 1) Pass.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(CopyPaths, "Copy the paths on this page. Completed copies and moves list their new locations.");
        Loaded += OpenTransferResults;
    }

    private void OpenTransferResults(object sender, RoutedEventArgs args)
    {
        Loaded -= OpenTransferResults;
        _active = true;
        LoadPage(0);
    }

    private string TransferSummary(int pass)
    {
        var counts = _transfer!.Counts;
        if (pass > 0 || counts.Count == 1)
        {
            var selected = counts[Math.Max(0, pass - 1)];
            return selected.Summary + (selected.CountOnly ? " · Counts only" : "");
        }
        var countOnly = counts.Count(p => p.CountOnly);
        return $"{counts.Count:N0} passes · Retried items may appear more than once." +
            (countOnly > 0 ? $" {countOnly:N0} with counts only." : "");
    }

    private void PreviousClicked(object sender, RoutedEventArgs args) => LoadPage(Math.Max(0, _offset - TransferReview.PageSize));
    private void NextClicked(object sender, RoutedEventArgs args) => LoadPage(_offset + TransferReview.PageSize);

    private async void LoadPage(long offset)
    {
        if (!_active || _transfer is null || Scope.SelectedIndex < 0 || Pass.SelectedIndex < 0) return;
        _filter?.Cancel();
        using var request = new CancellationTokenSource();
        _filter = request;
        var token = request.Token;
        var scope = (TransferReviewScope)Scope.SelectedIndex;
        var query = Search.Text.Trim();
        var pass = Pass.SelectedIndex;
        Previous.IsEnabled = Next.IsEnabled = CopyPaths.IsEnabled = false;
        try
        {
            Summary.Text = TransferSummary(pass);
            ToolTipService.SetToolTip(Summary, Summary.Text);
            Count.Text = "Searching…";
            if (query.Length > 0 && offset == 0) await Task.Delay(160, token);
            var page = await _transfer.FindAsync(scope, query, pass, offset, token);
            if (!_active || token.IsCancellationRequested) return;
            _offset = page.Offset;
            var onlyCounts = pass > 0 ? _transfer.Counts[pass - 1].CountOnly : _transfer.Counts.All(info => info.CountOnly);
            Empty.Text = onlyCounts ? "This report retained counts only." : "No matching items";
            ShowRows(page.Rows);
            CopyPaths.Content = page.Rows.Length == 1 ? "Copy path" : "Copy listed paths";
            Pager.Visibility = _offset > 0 || page.HasNext ? Visibility.Visible : Visibility.Collapsed;
            Previous.IsEnabled = _offset > 0;
            Next.IsEnabled = page.HasNext;
            Count.Text = _offset > 0 || page.HasNext
                ? $"{_offset + 1:N0}–{_offset + page.Rows.Length:N0} of {page.Matches:N0}"
                : $"{page.Matches:N0} listed";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (!_active || token.IsCancellationRequested) return;
            ShowRows([]);
            Pager.Visibility = Visibility.Collapsed;
            Empty.TextWrapping = TextWrapping.Wrap;
            Empty.Text = ex.Message;
            Count.Text = "Cannot display this pass.";
        }
        finally
        {
            if (_filter == request) _filter = null;
        }
    }
}
