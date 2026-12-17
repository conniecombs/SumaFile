using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record MetadataLine(int Index, string Source, string Destination);

public sealed partial class TransferMetadataDialog : ContentDialog
{
    private const int PageSize = 120;
    private readonly TransferMetadataReview _review;
    private readonly bool _move;
    private bool _ready;
    private bool _loading;
    private int _offset;
    private int[] _matches = [];
    private CancellationTokenSource? _search;

    internal TransferMetadataDialog(XamlRoot root, TransferMetadataReview review, bool move)
    {
        _review = review;
        _move = move;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 128, 370, 785);
        Body.Height = Math.Clamp(root.Size.Height - 232, 360, 555);
        Message.Text = "The destination cannot store some alternate data streams or extended attributes. " +
            "They may include Windows download warnings and data saved by other applications. " +
            (move ? "Moving will permanently discard that information." : "The originals will keep that information.");
        PrimaryButtonText = move ? "Move selected" : "Copy selected";
        _ready = true;
        Closed += (_, _) => { _ready = false; _search?.Cancel(); };
        Filter();
    }

    private void SearchChanged(TextBox sender, TextBoxTextChangingEventArgs args) => Filter();

    private async void Filter()
    {
        if (!_ready) return;
        _search?.Cancel();
        using var source = new CancellationTokenSource();
        _search = source;
        var filter = Search.Text;
        var token = source.Token;
        _loading = true;
        Include.IsEnabled = Clear.IsEnabled = Previous.IsEnabled = Next.IsEnabled = IsPrimaryButtonEnabled = false;
        Paths.ItemsSource = null;
        Page.Text = "Finding…";
        try
        {
            if (_review.Count >= 2000 && filter.Length > 0) await Task.Delay(130, token);
            var results = await Task.Run(() => _review.Matches(filter, token), token);
            if (token.IsCancellationRequested) return;
            _matches = results;
            _offset = 0;
            ShowPage();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!token.IsCancellationRequested) Page.Text = error.Message; }
        finally { if (_search == source) _search = null; }
    }

    private void SelectMatches(object sender, RoutedEventArgs args)
    {
        foreach (int i in _matches) _review.Set(i, true);
        ShowPage();
    }
    private void ClearSelected(object sender, RoutedEventArgs args) { _review.Clear(); ShowPage(); }
    private void Back(object sender, RoutedEventArgs args) { _offset = Math.Max(0, _offset - PageSize); ShowPage(); }
    private void Forward(object sender, RoutedEventArgs args)
    {
        if (_offset + PageSize < _matches.Length) _offset += PageSize;
        ShowPage();
    }

    private void ShowPage()
    {
        _loading = true;
        try
        {
            int end = Math.Min(_offset + PageSize, _matches.Length);
            var lines = _matches[_offset..end].Select(index =>
            {
                var item = _review.At(index);
                return new MetadataLine(index, item.Source, item.Destination);
            }).ToArray();
            Paths.ItemsSource = lines;
            foreach (var line in lines.Where(line => _review.Includes(line.Index))) Paths.SelectedItems.Add(line);
            if (lines.Length != 0) Paths.ScrollIntoView(lines[0]);
            Page.Text = _matches.Length == 0 ? "No matches" : $"{_offset + 1:N0}–{end:N0} of {_matches.Length:N0}";
            Previous.IsEnabled = _offset > 0;
            Next.IsEnabled = end < _matches.Length;
            Include.IsEnabled = _matches.Length != 0;
        }
        finally { _loading = false; }
        UpdateSummary();
    }

    private void Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || _loading) return;
        foreach (var line in args.RemovedItems.OfType<MetadataLine>()) _review.Set(line.Index, false);
        foreach (var line in args.AddedItems.OfType<MetadataLine>()) _review.Set(line.Index, true);
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var count = _review.Selected;
        var hidden = count - _matches.Count(_review.Includes);
        var action = _move ? "Move" : "Copy";
        Summary.Text = count > 0 ? $"{action} {count:N0} of {_review.Count:N0} without unsupported metadata · Skip {_review.Count - count:N0}"
            : $"Select the items to {action.ToLowerInvariant()} without unsupported metadata.";
        Notice.Text = hidden > 0 ? $"{hidden:N0} selected outside this filter. Clear the filter to review the full list."
            : "All unselected items stay at the source. A folder selection does not approve its children.";
        Clear.IsEnabled = count > 0;
        IsPrimaryButtonEnabled = count > 0 && hidden == 0;
    }
}
