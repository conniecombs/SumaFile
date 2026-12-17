using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class ArchiveViewerDialog : ContentDialog
{
    private ArchiveReview? _review;
    private CancellationTokenSource? _filter;

    internal ArchiveViewerDialog(XamlRoot root, ArchiveReview review, string? destination = null)
    {
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 125, 335, 790);
        Body.Height = Math.Clamp(root.Size.Height - 240, 310, 540);
        var info = review.Info;
        ArchiveNameText.Text = System.IO.Path.GetFileName(info.Path);
        ToolTipService.SetToolTip(ArchiveNameText, info.Path);
        FormatBadgeText.Text = info.Format.ToUpperInvariant();
        SummaryText.Text = $"{review.Contents}  ·  {review.Packed}";
        IsPrimaryButtonEnabled = review.CanExtract;
        IsSecondaryButtonEnabled = info.Entries.Count > 0 && ArchivePaths.IsBrowsableArchive(info.Path);
        Changes.Visibility = info.UnsafeEntries.Count != 0 || info.SkippedEntries.Count != 0
            ? Visibility.Visible : Visibility.Collapsed;
        if (review.NeedsReview)
        {
            WarningBar.IsOpen = true;
            var notice = review.Notice;
            WarningBar.Message = notice.Length > 180 ? notice[..180] + "…" : notice;
            ToolTipService.SetToolTip(WarningBar, notice);
            WarningBar.Severity = review.CanExtract ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
            Order.SelectedIndex = (int)ArchiveOrder.Changes;
        }
        if (destination is not null)
        {
            Title = "Review extraction";
            PrimaryButtonText = "Extract";
            SecondaryButtonText = "";
            CloseButtonText = "Cancel";
            SummaryText.Text = $"{review.Contents}  →  {destination}";
            ToolTipService.SetToolTip(SummaryText, destination);
            SummaryText.MaxLines = 2;
            SummaryText.TextTrimming = TextTrimming.CharacterEllipsis;
        }

        _review = review;
        Loaded += (_, _) => RefreshEntries();
        Closed += (_, _) => _filter?.Cancel();
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => RefreshEntries(delay: true);
    private void OnSort(object sender, SelectionChangedEventArgs e) => RefreshEntries();
    private void OnChanges(object sender, RoutedEventArgs e) => RefreshEntries();

    private async void RefreshEntries(bool delay = false)
    {
        if (_review is not { } review) return;
        _filter?.Cancel();
        using var filter = new CancellationTokenSource();
        _filter = filter;
        try
        {
            if (delay) await Task.Delay(110, filter.Token);
            var query = Search.Text;
            var order = (ArchiveOrder)Order.SelectedIndex;
            var changes = Changes.IsChecked == true;
            var rows = await Task.Run(() => review.Members(query, order, changes, filter.Token), filter.Token);
            if (filter.IsCancellationRequested) return;
            EntriesList.ItemsSource = rows;
            Status.Text = rows.Count == 0 ? "No matching paths" : $"{rows.Count:N0} of {review.TotalCount:N0} entries";
            CopyNames.IsEnabled = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!filter.IsCancellationRequested) Status.Text = e.Message;
        }
        finally
        {
            if (ReferenceEquals(filter, _filter)) _filter = null;
        }
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CopyNames is not null) CopyNames.IsEnabled = EntriesList.SelectedItems.Count != 0;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            var selected = EntriesList.SelectedItems.OfType<ArchiveMember>().ToArray();
            if (selected.Length == 0) return;
            var package = new DataPackage();
            package.SetText(string.Join(Environment.NewLine, selected.Select(x => x.StoredName)));
            Clipboard.SetContent(package);
            Status.Text = $"{selected.Length:N0} copied";
        }
        catch (Exception failure) { Status.Text = failure.Message; }
    }
}
