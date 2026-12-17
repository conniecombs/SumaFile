#if DEBUG
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSyncResultsAsync(string root, FileOperationService service, List<object> results)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "run-" + Guid.NewGuid().ToString("N"))).FullName;
        var left = Directory.CreateDirectory(Path.Combine(folder, "Studio")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(folder, "Archive")).FullName;
        var pair = new SyncPair { Name = "Exhibition prints", Left = left, Right = right, CompareContents = true };
        foreach (var name in new[] { "Retouch notes.txt", "Cover photo.tif", "Contact sheet.jpg", "Print order.csv" })
            await File.WriteAllTextAsync(Path.Combine(left, name), "studio file");
        await File.WriteAllTextAsync(Path.Combine(right, "Retouch notes.txt"), "other edits");
        using var plan = await SyncPlan.PreviewAsync(pair, oneOff: true);
        var rows = await plan.PageAsync();
        await plan.DecideAsync(rows.Single(row => row.Path == "Retouch notes.txt").Id, SyncAction.KeepBoth);
        await plan.DecideAsync(rows.Single(row => row.Path == "Contact sheet.jpg").Id, SyncAction.Skip);
        await File.WriteAllTextAsync(Path.Combine(left, "Print order.csv"), "edited after the preview");
        var queue = _transfers.Transfer ?? throw new InvalidOperationException("Missing transfer manager.");
        var job = _transfers.QueueSync(_session.Workspace!, service, queue, plan, new(), false);
        try
        {
            var state = await job.CompletionTask;
            SmokeAssert(state == TransferOperationStatus.Failed && job.CanExportReport && job.CanReviewResults
                && job.SyncResults?.Totals is { Completed: 2, Failed: 1, Skipped: 1 },
                $"Unexpected sync results in Transfers. {state} {job.ErrorMessage} {job.SummaryText}");
            var path = await job.SaveReportAsync(folder);
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            var json = doc.RootElement;
            SmokeAssert(json.GetProperty("status").GetString() == "Failed" && json.GetProperty("items").GetArrayLength() == 4
                && !File.Exists(Path.Combine(right, "Print order.csv")) && !File.Exists(Path.Combine(right, "Contact sheet.jpg")),
                "Exported sync results did not match the actual files.");

            _transfers.ShowTransferProgressWindow();
            var view = (FrameworkElement)_transfers.TransferProgressWindow!.Content;
            await SmokeExpandTransferDetailsAsync(view);
            Button? Find(string caption) => SmokeDescendants<Button>(view)
                .FirstOrDefault(b => b.Tag == job && Equals(b.Content, caption) && b.Visibility == Visibility.Visible);
            await SmokeWaitAsync(() => Find("Review results…") is { IsEnabled: true, ActualWidth: > 0 }
                && Find("Save report…") is { IsEnabled: true } && Find("Options") is null, "sync result buttons");
            SmokeInvoke(Find("Review results…")!);
            var dialog = await SmokeOpenDialogAsync(view.XamlRoot, "Sync results");
            var list = (ListView)dialog.FindName("Files");
            var search = (TextBox)dialog.FindName("Search");
            var scope = (ComboBox)dialog.FindName("Scope");
            var reason = (TextBlock)dialog.FindName("Reason");
            var copy = (Button)dialog.FindName("CopyPaths");
            await SmokeWaitAsync(() => list.Items.Count == 1 && list.SelectedItem is FileActionRow { Path: "Print order.csv" }
                && reason.Text.Contains("preview"), "failed sync item and reason");
            scope.SelectedIndex = 2;
            await SmokeWaitAsync(() => list.Items.Count == 4, "all sync results");
            list.SelectedItem = list.Items.OfType<FileActionRow>().Single(row => row.Path == "Retouch notes.txt");
            list.ScrollIntoView(list.SelectedItem);
            await Task.Delay(240);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-results.png"));
            search.Text = "photo";
            search.Text = "CONFLICT";
            await SmokeWaitAsync(() => list.Items.Count == 1 && list.SelectedItem is FileActionRow { Path: "Retouch notes.txt" }
                && reason.Text.Contains("(conflict ") && copy.IsEnabled, "saved conflict name");
            scope.SelectedIndex = 3;
            await SmokeWaitAsync(() => list.Items.Count == 0 && !copy.IsEnabled, "a fresh empty sync results filter");
            search.Text = "";
            await SmokeWaitAsync(() => list.Items.Count == 1 && list.SelectedItem is FileActionRow { Path: "Contact sheet.jpg" },
                "skipped sync results");
            SmokeCloseDialog(dialog);
            await SmokeWaitAsync(() => !dialog.IsLoaded, "close sync results");
            results.Add(new { scenario = "sync-results", completed = 2, failed = 1, skipped = 1, exported = 4 });
        }
        finally
        {
            if (job.IsTerminal) queue.Remove(job);
            _transfers.CloseTransferProgressWindow();
        }
    }
}
#endif
