#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// The check before a transfer starts: the real file service counts a small tree and describes the drive, a
    /// move within the drive needs no room, and the dialog for what a full FAT32 stick would give is opened,
    /// cancelled and continued.
    /// </summary>
    private async Task SmokeTransferPreflightAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("The workspace has no file service");
        var place = Path.Combine(root, "preflight");
        var album = Path.Combine(place, "album");
        var destination = Path.Combine(place, "out");
        Directory.CreateDirectory(Path.Combine(album, "disc 2"));
        Directory.CreateDirectory(destination);
        await File.WriteAllBytesAsync(Path.Combine(album, "a.bin"), new byte[300]);
        await File.WriteAllBytesAsync(Path.Combine(album, "disc 2", "film.bin"), new byte[2000]);

        var clear = await fileOps.PreflightTransferAsync([album], destination, move: false);
        SmokeAssert(
            clear is { Files: 2, Bytes: 2300, NeededBytes: 2300, Complete: true },
            $"The check counted {clear.Files} files, {clear.Bytes} bytes, {clear.NeededBytes} needed, complete {clear.Complete}");
        SmokeAssert(clear.Findings.Length == 0 && !TransferPreflightText.HasFindings(clear), "The check found something in the way of a small copy");
        SmokeAssert(clear.FreeBytes is > 0 && clear.FileSystem.Length > 0, $"The drive said {clear.FreeBytes} bytes free on '{clear.FileSystem}'");
        SmokeAssert(!Directory.EnumerateFileSystemEntries(destination).Any(), "The check left something in the destination");

        var unit = clear.AllocationUnit ?? 0;
        SmokeAssert(unit > 0 && clear.NeededSpace == ((299 / unit) + (1999 / unit) + 2) * unit,
            $"Expected individual file allocations, got {unit} and {clear.NeededSpace}");
        var actual = await fileOps.PreflightRetryAsync(
            [new RetryFile { Source = Path.Combine(album, "disc 2", "film.bin"), Saved = 1000 }], destination, false);
        SmokeAssert(actual.NeededBytes == 1000 && actual.Files == 1 && actual.FreeBytes > 0,
            "Retry did not credit the saved prefix.");

        var moved = await fileOps.PreflightTransferAsync([album], destination, move: true);
        SmokeAssert(moved is { Files: 0, Bytes: 0, NeededBytes: 0, Complete: true },
            $"Free-name rename preflight counted {moved.Files} descendants, {moved.Bytes} bytes and {moved.NeededBytes} required bytes");

        // What only a full FAT32 stick would answer here: the dialog for it.
        const ulong gib = 1024UL * 1024 * 1024;
        var stick = new TransferPreflight
        {
            FileSystem = "FAT32", MaxFileBytes = 4 * gib - 1, NeededBytes = 9 * gib, FreeBytes = gib, Complete = true,
            Findings =
            [
                new TransferFinding { Kind = "no_space", Count = 2, Bytes = 9 * gib },
                new TransferFinding { Kind = "too_large", Count = 1, Bytes = 5 * gib, Examples = [@"D:\Films\holiday.mkv"] },
            ],
        };
        var lines = TransferPreflightText.Lines(stick, @"E:\", move: false);

        var asking = _prompts.AskAboutPreflightAsync(lines, move: false, CancellationToken.None);
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot!, TransferPreflightText.Title(false));
        var shown = SmokeDescendants<TextBlock>(dialog).Select(text => text.Text).ToArray();
        SmokeAssert(lines.All(line => shown.Contains(line)), "The dialog does not show every finding: " + string.Join(" | ", shown));
        SmokeAssert(dialog.DefaultButton == ContentDialogButton.Close, "Cancel is not the dialog's default button");
        await SmokeCaptureAsync(dialog, Path.Combine(root, "transfer-preflight.png"));
        await SmokeGuideShotAsync("before-copying", dialog, SmokeDialogCard(dialog), 24);
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "CloseButton"));
        SmokeAssert(!await asking, "Cancel did not end the transfer");

        asking = _prompts.AskAboutPreflightAsync(lines, move: false, CancellationToken.None);
        dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot!, TransferPreflightText.Title(false));
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        SmokeAssert(await asking, "\"Continue anyway\" did not go on");

        // Cancel while another window or command owns the shared dialog gate.
        var blocker = new ContentDialog { XamlRoot = _window.Content.XamlRoot, Title = "Hold transfer prompt", CloseButtonText = "Close" };
        var blocking = DialogHost.ShowAsync(blocker);
        try
        {
            await SmokeOpenDialogAsync(_window.Content.XamlRoot!, "Hold transfer prompt");
            using var queued = new CancellationTokenSource();
            var waiting = _prompts.AskAboutPreflightAsync(lines, false, queued.Token);
            queued.Cancel();
            await ExpectCancellationAsync(waiting);
            SmokeAssert(!blocking.IsCompleted, "Cancelling a queued transfer closed the wrong dialog");
        }
        finally
        {
            blocker.Hide();
            await blocking;
        }

        using var visible = new CancellationTokenSource();
        var showing = _prompts.AskAboutPreflightAsync(lines, false, visible.Token);
        await SmokeOpenDialogAsync(_window.Content.XamlRoot!, TransferPreflightText.Title(false));
        visible.Cancel();
        await ExpectCancellationAsync(showing);
        SmokeAssert(!DialogHost.TryGetCurrent(out _), "A cancelled prompt still owns the dialog gate");

        static async Task ExpectCancellationAsync(Task request)
        {
            try { await request.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("The transfer prompt ignored cancellation");
        }

        results.Add(new { scenario = "transfer-preflight", clear.AllocationUnit, clear.NeededSpace, retryBytes = actual.NeededBytes, findings = lines, fileSystem = clear.FileSystem, passed = true });
    }
}
#endif
