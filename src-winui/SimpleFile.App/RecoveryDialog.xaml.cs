using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record RecoveryLine(string Source, string Destination, string Target);

public sealed partial class RecoveryDialog : ContentDialog
{
    private const int PageSize = 120;
    private readonly InterruptedTransferContinuation[] _plans;
    private readonly bool _discard;
    private int[] _visible = [];
    private int _offset;
    private CancellationTokenSource? _filter;
    private bool _ready;
    private RecoveryReview? _review;

    internal InterruptedTransferContinuation? Selected =>
        Jobs.SelectedIndex >= 0 && IsPrimaryButtonEnabled ? _plans[Jobs.SelectedIndex] : null;

    internal RecoveryDialog(XamlRoot root, IReadOnlyList<InterruptedTransferContinuation> plans, bool discard)
    {
        _plans = plans.Where(p => !discard || p.Kept.Length != 0).ToArray();
        _discard = discard;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 350, 785);
        Body.Height = Math.Clamp(root.Size.Height - 228, 280, 540);
        Title = discard ? "Delete kept files" : "Continue an interrupted transfer";
        PrimaryButtonText = discard ? "Delete kept files" : "Continue this job";
        Jobs.ItemsSource = _plans.Select((plan, i) => new RecoveryReview(plan, discard).Label(i + 1)).ToArray();
        _ready = true;
        Closed += (_, _) => { _ready = false; _filter?.Cancel(); };
        Jobs.SelectedIndex = 0;
    }

    private void JobChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || Jobs.SelectedIndex < 0) return;
        _review = new RecoveryReview(_plans[Jobs.SelectedIndex], _discard);
        _ready = false;
        Search.Text = "";
        _ready = true;
        Refresh();
    }

    private void SearchChanged(TextBox sender, TextBoxTextChangingEventArgs args) => Refresh();

    private async void Refresh()
    {
        if (!_ready || _review is not { } review) return;
        _filter?.Cancel();
        using var filter = new CancellationTokenSource();
        _filter = filter;
        var query = Search.Text;
        IsPrimaryButtonEnabled = Previous.IsEnabled = Next.IsEnabled = false;
        Page.Text = "Finding…";
        Paths.ItemsSource = null;
        _offset = 0;
        Warning.Text = review.Consequence;
        var items = review.Count == 1 ? "1 item" : $"all {review.Count:N0} items";
        Scope.Text = (_discard ? $"Delete kept data for {items}" : $"Continue {items}") +
            (query.Length == 0 ? " in this job" : " in this job. Clear the search to proceed.");
        try
        {
            var token = filter.Token;
            if (query.Length > 0 && review.Count > 2000) await Task.Delay(140, token);
            var matches = await Task.Run(() => review.Filter(query, token), token);
            if (token.IsCancellationRequested) return;
            _visible = matches;
            ShowPage();
            IsPrimaryButtonEnabled = matches.Length > 0 && query.Length == 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!filter.IsCancellationRequested) Warning.Text = error.Message;
        }
        finally { if (ReferenceEquals(_filter, filter)) _filter = null; }
    }

    private void Back(object sender, RoutedEventArgs args) { _offset = Math.Max(0, _offset - PageSize); ShowPage(); }
    private void Forward(object sender, RoutedEventArgs args) { if (_offset + PageSize < _visible.Length) _offset += PageSize; ShowPage(); }
    private void ShowPage()
    {
        if (_review is not { } review) return;
        var last = Math.Min(_visible.Length, _offset + PageSize);
        Page.Text = _visible.Length == 0 ? "No matches" : $"{_offset + 1:N0}–{last:N0} of {_visible.Length:N0}";
        Previous.IsEnabled = _offset > 0;
        Next.IsEnabled = last < _visible.Length;
        var lines = _visible[_offset..last].Select(index =>
        {
            var item = review.At(index);
            return new RecoveryLine(item.Source, item.Destination, item.Bytes.HasValue
                ? TransferProgressFormatter.FormatBytes(item.Bytes.Value) : "To");
        }).ToArray();
        Paths.ItemsSource = lines;
        if (lines.Length > 0) Paths.ScrollIntoView(lines[0]);
    }
}
