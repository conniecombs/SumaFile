#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFileActionResultsAsync(string root, List<object> results)
    {
        SmokeAssert(FileOperationDialogService.IsScanCancellation(new IpcException(Protocol.ErrApplication, "cancelled"))
            && !FileOperationDialogService.IsScanCancellation(new IpcException(Protocol.ErrApplication,
                @"C:\Cancelled orders\Draft.docx is in use")), "A path was mistaken for cancellation");

        // Model a mixed shell response without touching the user's Recycle Bin or clipboard.
        const string folder = @"C:\Work\Photo catalog\December\";
        PathOutcome[] replies =
        [
            new() { Path = folder + "Cover.jpg", Result = "private location" },
            new() { Path = folder + "Print proofs.tif", Error = "This file is open in another program." },
            new() { Path = folder + "Schedule.xlsx", Error = "Access denied. Check this file’s permissions." },
            new() { Path = folder + "Contact sheet.pdf", Error = "cancelled" },
            new() { Path = folder + "Review notes.md", Result = "private location" },
            new() { Path = folder + "Selections.csv", Result = "private location" },
        ];
        string? copied = null;
        var dialog = new FileActionResultsDialog(_window.Content.XamlRoot, FileActionKind.Recycle, replies, text => copied = text);
        var opening = DialogHost.ShowAsync(dialog);
        try
        {
            await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Recycle Bin results");
            var files = (ListView)dialog.FindName("Files");
            var search = (TextBox)dialog.FindName("Search");
            var scope = (ComboBox)dialog.FindName("Scope");
            var copy = (Button)dialog.FindName("CopyPaths");
            var path = (TextBlock)dialog.FindName("SelectedPath");
            var detail = (TextBlock)dialog.FindName("Reason");
            await SmokeWaitAsync(() => files.Items.Count == 3 && path.Text == replies[1].Path, "the three incomplete items");
            files.SelectedIndex = 1;
            SmokeAssert(detail.Text == replies[2].Error, "The selected error was not shown in full.");
            await Task.Delay(260);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "file-results.png"));
            search.Text = "program";
            search.Text = "PERMISSIONS";
            await SmokeWaitAsync(() => files.Items.Count == 1 && path.Text == replies[2].Path && copy.IsEnabled,
                "the newest filter by failure reason");
            SmokeInvoke(copy);
            await SmokeWaitAsync(() => copied is not null, "copy matching file paths");
            SmokeAssert(copied == replies[2].Path, "Copy included a hidden path.");
            scope.SelectedIndex = 1;
            await SmokeWaitAsync(() => files.Items.Count == 0 && !copy.IsEnabled && path.Text.Length == 0,
                "an empty result without stale details");
            search.Text = "";
            await SmokeWaitAsync(() => files.Items.Count == 3 && path.Text == replies[0].Path && copy.IsEnabled,
                "the completed items");
            SmokeInvoke(copy);
            await SmokeWaitAsync(() => copied == string.Join(Environment.NewLine, replies.Where(row => row.Done).Select(row => row.Path)),
                "copy the original paths in order");
            scope.SelectedIndex = 2;
            await SmokeWaitAsync(() => files.Items.Count == replies.Length, "all file results");
            results.Add(new { scenario = "file-results", reported = replies.Length, incomplete = 3, copied = 3, passed = true });
        }
        finally
        {
            if (dialog.IsLoaded) SmokeCloseDialog(dialog);
            await opening;
        }
    }
}
#endif
