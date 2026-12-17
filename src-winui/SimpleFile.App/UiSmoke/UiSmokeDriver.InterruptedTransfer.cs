#if DEBUG
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// What a copy leaves when it is cut short between creating a partial file and writing its line: the list
    /// of the task in the file service's data folder, and the partial file in the destination folder. Both
    /// are planted here as the service writes them. Then the window asks as it does after a start, and the
    /// message bar must say that one leftover was removed. The file the copy was at is still at its source, so the
    /// message offers to continue: its Continue button is pressed, and the copy must then finish that file.
    /// <para>
    /// The file service cleans up once in its life, and the smoke leaves the app before the start-up step
    /// that asks: this scenario is the one that asks in a smoke run, and it runs before any transfer.
    /// </para>
    /// </summary>
    private async Task SmokeInterruptedTransferAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        const string task = "ui-smoke-interrupted-copy";
        var lists = Path.Combine(root, "state", "transfers");
        var folder = Path.Combine(root, "interrupted");
        Directory.CreateDirectory(lists);
        Directory.CreateDirectory(folder);
        var kept = Path.Combine(folder, "finished.txt");
        await File.WriteAllTextAsync(kept, "a file an earlier transfer finished");

        // .<name>.<16 hex digits>.sumafile-partial: the digits are a hash of the final path and the task, which
        // is how the service knows the file is this task's and nobody else's.
        var final = Path.Combine(folder, "report.bin");
        var partial = Path.Combine(folder, $".report.bin.{SmokePartialHash(final, task):x16}.sumafile-partial");
        await File.WriteAllBytesAsync(partial, new byte[64 * 1024]);
        // The file that was being copied is still where it was copied from.
        var source = Path.Combine(root, "elsewhere", "report.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var contents = new byte[200 * 1024];
        Random.Shared.NextBytes(contents);
        await File.WriteAllBytesAsync(source, contents);
        var list = Path.Combine(lists, task + ".open");
        var firstLine = JsonSerializer.Serialize(new
        {
            version = 1,
            task,
            kind = "copy",
            destination = folder,
            sources = new[] { source },
            pairs = Array.Empty<string[]>(),
            started = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120,
        });
        await File.WriteAllTextAsync(list, firstLine + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _layout.MessageBar.IsOpen = false;
        await _transfers.ReportInterruptedTransfersAsync(workspace);
        await SmokeWaitAsync(
            () => _layout.MessageBar.IsOpen && _layout.MessageBar.Title == "Transfers",
            "the message about the interrupted transfer");

        var message = _layout.MessageBar.Message;
        SmokeAssert(
            message == $"An interrupted transfer was cleaned up: 1 leftover removed. The copy into {folder} was cut short and can be continued.",
            $"The message bar says: {message}");
        SmokeAssert(_layout.MessageBar.Severity == InfoBarSeverity.Informational, "Nothing was kept, so the message is no warning");
        SmokeAssert(!File.Exists(partial), "The partial file of the interrupted copy is still there");
        SmokeAssert(!File.Exists(list), "The list of the interrupted copy is still there");
        SmokeAssert(File.Exists(kept), "A file the transfer did not make was removed");

        // Continue: the transfer is started again through the queue, and copies what was left.
        SmokeAssert(!File.Exists(final), "The file the copy was at is there before it was continued");
        await SmokeWaitAsync(() => _layout.MessageBar.ActionButton is Button { Content: "Continue" }, "the Continue button of the message");
        await SmokeGuideShotAsync("interrupted", _layout.RootGrid);
        SmokeInvoke((Button)_layout.MessageBar.ActionButton);
        var review = (RecoveryDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Continue an interrupted transfer");
        await SmokeWaitAsync(() => review.IsPrimaryButtonEnabled, "review of interrupted copy");
        SmokeAssert(review.Selected?.Sources.Single() == source && !File.Exists(final), "A job ran before review.");
        SmokeInvoke(SmokeDialogButton(review, "PrimaryButton"));
        await SmokeWaitAsync(
            () => _transfers.Transfer!.Operations.Any(operation => operation.Sources.Contains(source) && operation.IsTerminal),
            "the continued copy");
        var continued = _transfers.Transfer!.Operations.First(operation => operation.Sources.Contains(source));
        SmokeAssert(
            continued.Status == TransferOperationStatus.Completed,
            $"The continued copy ended as {continued.Status}: {continued.ErrorMessage}");
        SmokeAssert(File.Exists(final) && (await File.ReadAllBytesAsync(final)).SequenceEqual(contents), "The continued copy did not bring the file");
        SmokeAssert(continued.CanExportReport && continued.Evidence is { PassCount: > 0 }, "A recovered transfer needs a report.");
        var reportFolder = Directory.CreateDirectory(Path.Combine(root, "Transfer evidence")).FullName;
        var exported = await continued.Evidence!.ExportAsync(reportFolder, continued);
        using (var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(exported)))
        {
            var job = evidence.RootElement;
            SmokeAssert(job.GetProperty("job").GetProperty("status").GetString() == "Completed" &&
                job.GetProperty("passes")[0].GetProperty("summary").GetProperty("operationId").GetString() is { Length: > 0 } reportId &&
                reportId == continued.OperationId &&
                job.GetProperty("passes")[0].GetProperty("committed")[0].GetProperty("destination").GetString() == final,
                "The saved transfer report is missing the real committed path.");
        }
        // The bar may be open again by now, with the receipt of the copy and its Undo button: only the offer's
        // own button must be gone.
        SmokeAssert(
            _layout.MessageBar.ActionButton is not Button { Content: "Continue" } && _layout.MessageBar.Message != message,
            $"The offer to continue stayed after it was used; the bar says: {_layout.MessageBar.Message}");
        SmokeAssert(File.Exists(kept), "The continued copy touched a file that was there");
        // Left as the scenarios after this one expect to find things: no row, and no Transfers window yet.
        _transfers.Transfer.ClearCompleted();
        _transfers.CloseTransferProgressWindow();

        results.Add(new { scenario = "interrupted-transfer", message, continued = true, exportedReport = true, passed = true });
        _layout.MessageBar.IsOpen = false;
    }

    /// <summary>
    /// The FNV-1a hash the transfer engine puts in a partial file's name: of the final path, a 0xff byte and
    /// the task (crates/sumafile-transfer/src/staging.rs).
    /// </summary>
    private static ulong SmokePartialHash(string finalPath, string task)
    {
        var hash = 0xcbf29ce484222325UL;
        void Mix(byte value)
        {
            hash ^= value;
            hash = unchecked(hash * 0x100000001b3UL);
        }

        foreach (var value in Encoding.UTF8.GetBytes(finalPath)) Mix(value);
        Mix(0xff);
        foreach (var value in Encoding.UTF8.GetBytes(task)) Mix(value);
        return hash;
    }
}
#endif
