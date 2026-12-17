#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>Present service refusal records to the real prompt without needing an external volume.</summary>
    private async Task SmokeTransferMetadataAsync(string root, List<object> results)
    {
        var items = Enumerable.Range(1, 245).Select(i => new TransferFailure
        {
            Source = $@"D:\Source\Project {i:D3}\Report.pdf",
            Destination = $@"E:\Archive\Project {i:D3}\Report.pdf",
            Kind = "streams_unsupported",
        }).ToArray();
        const string title = "Some Windows metadata won’t transfer";
        foreach (bool move in new[] { false, true })
        {
            var response = _prompts.ReviewMetadataLossAsync(items, move, default);
            var dialog = (TransferMetadataDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            try
            {
                var rows = (ListView)dialog.FindName("Paths");
                var filter = (TextBox)dialog.FindName("Search");
                await SmokeWaitAsync(() => rows.Items.Count == 120, "initial metadata review");
                SmokeAssert(!dialog.IsPrimaryButtonEnabled && dialog.DefaultButton == ContentDialogButton.Close, "Consent must be explicit.");
                if (move)
                {
                    SmokeCloseDialog(dialog);
                    SmokeAssert((await response).Length == 0, "Closing the prompt must skip every item.");
                    continue;
                }
                rows.SelectedItems.Add(rows.Items[0]);
                SmokeInvoke((Button)dialog.FindName("Next"));
                SmokeInvoke((Button)dialog.FindName("Next"));
                SmokeAssert(rows.Items.Count == 5, "Last metadata page must contain five items.");
                rows.SelectedItems.Add(rows.Items[4]);
                filter.Text = "Project 245";
                await SmokeWaitAsync(() => rows.Items.Count == 1 && !dialog.IsPrimaryButtonEnabled, "hidden selection blocks approval");
                filter.Text = "";
                await SmokeWaitAsync(() => rows.Items.Count == 120 && rows.SelectedItems.Count == 1 && dialog.IsPrimaryButtonEnabled,
                    "metadata selections preserved across pages");
                await Task.Delay(150);
                await SmokeCaptureAsync(dialog, Path.Combine(root, "transfer-metadata.png"));
                SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
                var accepted = await response;
                SmokeAssert(accepted.Length == 2 && accepted[0].Source == items[0].Source && accepted[1].Destination == items[^1].Destination
                    && accepted.All(item => item.AllowStreamLoss), "The accepted path pairs must be exact.");
            }
            finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        }
        results.Add(new { scenario = "transfer-metadata", reviewOnly = true, files = 245, copyApproved = 2, moveApproved = 0 });
    }
}
#endif
