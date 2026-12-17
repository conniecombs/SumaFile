#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeTransferResultsAsync(string root, string destination, int total, List<object> results)
    {
        var operation = _transfers.Transfer!.Operations.Single(row => row.Destination == destination);
        SmokeAssert(operation.CanReviewResults && operation.CanExportReport, "The resumed transfer lost its report.");
        _transfers.ShowTransferProgressWindow();
        var view = (FrameworkElement)_transfers.TransferProgressWindow!.Content;
        await SmokeExpandTransferDetailsAsync(view);
        Button? Review() => SmokeDescendants<Button>(view).FirstOrDefault(button => button.Tag == operation
            && Equals(button.Content, "Review results…") && button.Visibility == Visibility.Visible);
        await SmokeWaitAsync(() => Review() is { IsEnabled: true, ActualWidth: > 0 }, "completed transfer review");
        SmokeInvoke(Review()!);
        var dialog = await SmokeOpenDialogAsync(view.XamlRoot, "Copy results");
        T Field<T>(string name) where T : class => (T)dialog.FindName(name);
        var files = Field<ListView>("Files");
        var scope = Field<ComboBox>("Scope");
        var next = Field<Button>("Next");
        var previous = Field<Button>("Previous");
        var search = Field<TextBox>("Search");
        var copy = Field<Button>("CopyPaths");
        var path = Field<TextBlock>("SelectedPath");
        try
        {
            await SmokeWaitAsync(() => files.Items.Count == TransferReview.PageSize && next.IsEnabled && !previous.IsEnabled,
                "first page of copied files");
            var count = Field<TextBlock>("Count");
            SmokeAssert(count.Text == $"1–{TransferReview.PageSize:N0} of {total:N0}", "Incorrect transfer page total.");
            await Task.Delay(180);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "copy-results.png"));
            SmokeInvoke(next);
            await SmokeWaitAsync(() => files.Items.Count == total - TransferReview.PageSize && !next.IsEnabled && previous.IsEnabled,
                "last page of copied files");
            SmokeAssert(count.Text == $"{TransferReview.PageSize + 1:N0}–{total:N0} of {total:N0}",
                "The last transfer page did not preserve its range.");
            var selected = (FileActionRow)files.Items.Last();
            SmokeAssert(File.Exists(selected.Path) && Path.GetDirectoryName(selected.Path) == destination,
                "A result did not point at the copied file.");
            search.Text = "p1";
            search.Text = selected.Name.ToUpperInvariant();
            await SmokeWaitAsync(() => files.Items.Count == 1 && path.Text == selected.Path && copy.IsEnabled,
                "a matching copied filename");
            SmokeAssert(Equals(copy.Content, "Copy path") && !next.IsEnabled && !previous.IsEnabled,
                "Filtered transfer controls still refer to a different page.");
            scope.SelectedIndex = (int)TransferReviewScope.Failed;
            await SmokeWaitAsync(() => files.Items.Count == 0 && !copy.IsEnabled && path.Text.Length == 0,
                "no failures without stale details");
            scope.SelectedIndex = (int)TransferReviewScope.Completed;
            search.Text = "";
            await SmokeWaitAsync(() => files.Items.Count == TransferReview.PageSize && next.IsEnabled, "reset result paging");
            SmokeAssert(Equals(copy.Content, "Copy listed paths") && !previous.IsEnabled,
                "The reset transfer page retained filtered controls.");
            results.Add(new { scenario = "transfer-results", count = total, last = total - TransferReview.PageSize, filtered = 1 });
        }
        finally
        {
            SmokeCloseDialog(dialog);
            await SmokeWaitAsync(() => !dialog.IsLoaded, "close transfer results");
        }
    }
}
#endif
