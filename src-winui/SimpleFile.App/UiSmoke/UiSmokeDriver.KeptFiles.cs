#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// A row whose task failed and kept a large file to be continued: the row says how much can be continued,
    /// its Retry button is on and named for a screen reader, Clear completed leaves the row in the list, and
    /// its Remove button, whose name says that the kept files are deleted, takes it out.
    /// </summary>
    /// <remarks>
    /// The row is told what its task kept the way the outcome of a pass tells it. Keeping a real file takes a
    /// file of 64 MiB that stops after its first checkpoint, which the engine's own tests do with a megabyte.
    /// </remarks>
    private async Task SmokeTransferKeptFilesAsync(string root, FrameworkElement view, List<object> results)
    {
        var destination = Path.Combine(root, "kept-destination");
        Directory.CreateDirectory(destination);
        var source = Path.Combine(root, "kept-source", "film.bin");
        var kept = new TransferKept
        {
            Source = source,
            Destination = Path.Combine(destination, "film.bin"),
            Bytes = 3UL * 1024 * 1024 * 1024,
        };

        _transfers.Transfer!.ClearCompleted();
        var operation = _transfers.Transfer.Enqueue([source], destination, false, (row, _) =>
        {
            row.NoteKept([kept]);
            row.SetErrorMessage("The file is in use by another program");
            return Task.FromResult(TransferOperationStatus.Failed);
        });
        await SmokeWaitAsync(() => operation.IsTerminal, "the row of a task that failed");
        const string text = "1 file can be continued (3 GB kept)";
        SmokeAssert(operation.Status == TransferOperationStatus.Failed && operation.CanRetry && operation.KeptText == text,
            $"The row is {operation.Status}, Retry {operation.CanRetry}, and reads \"{operation.KeptText}\"");

        // The buttons, found by the names a screen reader reads.
        Button? RowButton(string name) => SmokeDescendants<Button>(view)
            .FirstOrDefault(button => AutomationProperties.GetName(button) == name);
        await SmokeWaitAsync(() => RowButton(operation.RetryLabel) is { IsEnabled: true }, "the row's Retry button");
        await SmokeWaitAsync(
            () => SmokeDescendants<TextBlock>(view).Any(line => line.Text.EndsWith(text, StringComparison.Ordinal)),
            "what the row kept, said in the row");
        SmokeAssert(operation.RemoveLabel.Contains("delete the kept files", StringComparison.Ordinal),
            $"The Remove button is named \"{operation.RemoveLabel}\"");
        SmokeAssert(RowButton(operation.RemoveLabel) is { IsEnabled: true }, "The row's Remove button is not there under its name");

        // Binding completes before the ListView entrance animation and the next activity sample.
        var counts = SmokeDescendants<TextBlock>(view).Single(line => line.Name == "DriveCounts");
        await SmokeWaitAsync(() => counts.Text == "0 active · 0 paused · 0 queued"
            && RowButton(operation.RetryLabel) is { IsLoaded: true, ActualHeight: > 0 },
            "the failed row and idle transfer meter");
        await Task.Delay(350); // Let the row finish fading in, even when the meter was already idle.
        var driveCounts = counts.Text;
        await SmokeCaptureAsync(view, Path.Combine(root, "transfer-kept-files.png"));
        await SmokeGuideShotAsync("transfers-kept", view);

        // Clear completed leaves the row: it is where the kept file is continued or deleted.
        _transfers.Transfer.ClearCompleted();
        SmokeAssert(_transfers.Transfer.Operations.Contains(operation), "Clear completed took out a row with kept files");
        SmokeAssert(!_transfers.Transfer.HasTerminalOperations, "Clear completed stays on with nothing it would take out");

        // Remove takes it out, and asks the file service to delete what was kept: nothing here, which is no error.
        SmokeInvoke(RowButton(operation.RemoveLabel)!);
        await SmokeWaitAsync(() => !_transfers.Transfer.Operations.Contains(operation), "the removed row");

        results.Add(new { scenario = "transfer-kept-files", rowText = text, driveCounts,
            retryOffered = true, clearCompletedLeftIt = true, removed = true, passed = true });
    }
}
#endif
