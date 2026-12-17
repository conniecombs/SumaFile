#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeRecoveryReviewAsync(string root, List<object> results)
    {
        // Deliberately non-existent jobs. No transfer may run when the dialog is cancelled.
        var items = Enumerable.Range(1, 266).Select(i => new TransferItemRequest
        {
            Source = Path.Combine(root, "Review", $"Negative {i:000}.tif"),
            Destination = Path.Combine(root, "Prints", $"Print {i:000}.tif"),
        }).ToArray();
        var plan = new InterruptedTransferContinuation(true, Path.Combine(root, "Prints"),
            items.Select(i => i.Source).ToArray(), items);
        var copy = plan with { Move = false, Kept = [new TransferKept
            { Source = items[0].Source, Destination = items[0].Destination, Bytes = 64UL * 1024 * 1024 }] };
        _transfers.OfferToContinue("Transfers", "Choose one job to continue.", InfoBarSeverity.Informational, [copy, plan]);
        var offers = _transfers.ContinueOffer.Current;
        var before = _transfers.Transfer!.Operations.Count;
        SmokeInvoke((Button)_layout.MessageBar.ActionButton);
        var dialog = (RecoveryDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Continue an interrupted transfer");
        var jobs = (ComboBox)dialog.FindName("Jobs");
        var search = (TextBox)dialog.FindName("Search");
        var list = (ListView)dialog.FindName("Paths");
        jobs.SelectedIndex = 1;
        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && list.Items.Count == 120, "120 paths on the first page");
        SmokeInvoke((Button)dialog.FindName("Next"));
        SmokeInvoke((Button)dialog.FindName("Next"));
        SmokeAssert(list.Items.Count == 26 && dialog.Selected == plan, "Wrong last page or job.");
        search.Text = "Negative 105";
        await SmokeWaitAsync(() => list.Items.Count == 1 && !dialog.IsPrimaryButtonEnabled, "path filter without partial resume");
        search.Text = "";
        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && list.Items.Count == 120, "clear review search");
        await Task.Delay(150);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "recovery-review.png"));
        SmokeCloseDialog(dialog);
        await SmokeWaitAsync(() => !dialog.IsLoaded, "cancel recovery review");
        SmokeAssert(ReferenceEquals(offers, _transfers.ContinueOffer.Current), "Cancel consumed the transfer offer.");
        SmokeInvoke((Button)_layout.MessageBar.Content);
        var deletion = (RecoveryDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Delete kept files");
        await SmokeWaitAsync(() => deletion.IsPrimaryButtonEnabled, "kept file review");
        SmokeAssert(deletion.Selected == copy && ((ComboBox)deletion.FindName("Jobs")).Items.Count == 1 &&
            ((ListView)deletion.FindName("Paths")).Items.Count == 1, "Discard offered unrelated files.");
        SmokeCloseDialog(deletion);
        await SmokeWaitAsync(() => !deletion.IsLoaded, "cancel deleting kept files");
        SmokeAssert(_transfers.Transfer.Operations.Count == before && ReferenceEquals(offers, _transfers.ContinueOffer.Current), "Review executed work.");
        _transfers.ContinueOffer.Use();
        _layout.MessageBar.IsOpen = false;
        _layout.MessageBar.Content = null;
        _layout.MessageBar.ActionButton = null;
        results.Add(new { scenario = "recovery-review", jobs = 2, pages = 3, paths = 266, checkedCancel = true });
    }
}
#endif
