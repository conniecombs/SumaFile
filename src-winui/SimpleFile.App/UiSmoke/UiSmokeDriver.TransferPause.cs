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
    /// A copy is paused and resumed with its row's own button in the Transfers window, through the real file
    /// service: the row says Paused, its readout stands still and no further file arrives, and after Resume
    /// the copy finishes with the bytes of the source.
    /// </summary>
    /// <remarks>
    /// Runs while the bandwidth limit of the scenarios before it (4 MB/s, four files at once) is still set: 24 MB
    /// take six seconds, which is time enough to pause part-way. For its own copy the buffer is made small. A
    /// transfer stops between two buffers, and a 4 MB file in the usual 4 MB buffer is one buffer: a file that was
    /// waiting for its share of the 4 MB/s when Pause came would be written seconds later, with the row paused.
    /// </remarks>
    private async Task SmokeTransferPauseAsync(string root, FrameworkElement view, List<object> results)
    {
        var source = Path.Combine(root, "pause-source");
        var destination = Path.Combine(root, "pause-destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        var block = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(block);
        for (var i = 0; i < 6; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, $"part-{i}.bin"), block);
        }

        var backend = _session.Workspace!.FileOps!;
        var policy = await TransferPolicyStore.LoadAsync(backend);
        await TransferPolicyStore.SaveAsync(backend, policy with { BufferSizeKib = 64 });
        try
        {
            await SmokePauseAndResumeAsync(root, source, destination, block, view, results);
        }
        finally
        {
            await TransferPolicyStore.SaveAsync(backend, policy);
        }
    }

    // The service tests remove a simulated volume mid-copy. Replay its progress
    // states in a real Transfers row without disconnecting the desktop's drive.
    private async Task SmokeTransferDriveWaitAsync(string root, FrameworkElement view, List<object> results)
    {
        var manager = _transfers.Transfer!;
        manager.ClearCompleted();
        var source = Path.Combine(root, "pause-source", "part-0.bin");
        var destination = Path.Combine(root, "pause-destination");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.Enqueue([source], destination, false, async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return TransferOperationStatus.Completed;
        });
        bool Shows(string text) => SmokeDescendants<TextBlock>(view).Any(line =>
            ReferenceEquals(line.DataContext, row) && line.IsLoaded && SmokeShown(line, view)
            && !string.IsNullOrEmpty(line.Text)
            && (line.Text == text || (line.Text.Contains(TextFit.Ellipsis, StringComparison.Ordinal)
                && AutomationProperties.GetName(line) == text)));
        void Progress(string status, string item) => row.ApplyProgress(new ProgressUpdate
        {
            OperationId = "drive-wait", OperationType = "copy", Status = status, CurrentItem = item,
            Current = 1024, Transferred = 1024, Total = 4096,
        });

        try
        {
            await SmokeWaitAsync(() => row.Status == TransferOperationStatus.Running, "a running transfer for the drive wait");
            row.SetOperationId("drive-wait");
            Progress("running", source);
            await SmokeWaitAsync(() => Shows("Running") && Shows("part-0.bin"), "the initial file and status");
            Progress("waiting", @"E:\");
            await SmokeWaitAsync(() => Shows("Waiting for drive") && Shows(@"Waiting for E:\ to come back"),
                "the waiting badge and the missing drive in the same row");
            Progress("running", source);
            await SmokeWaitAsync(() => Shows("Running") && Shows("part-0.bin") && !Shows("Waiting for drive"),
                "the resumed row with its file in place of the missing drive");
        }
        finally
        {
            release.TrySetResult();
        }
        await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
        results.Add(new { scenario = "transfer-drive-wait", waitingRendered = true, resumedRendered = true, passed = true });
    }

    private async Task SmokePauseAndResumeAsync(
        string root,
        string source,
        string destination,
        byte[] block,
        FrameworkElement view,
        List<object> results)
    {
        _transfers.Transfer!.ClearCompleted();
        var transfer = _transfers.TransferWithConflictAsync([source], destination, move: false);
        // Part-way: once bytes have arrived. Before the first byte a readout that stands still says nothing.
        await SmokeWaitAsync(
            () => _transfers.Transfer.Operations.Any(o => o.Sources.Contains(source) && ((o.CanPause && o.ProgressPercent > 0) || o.IsTerminal)),
            "a transfer that has copied something and can be paused");
        var operation = _transfers.Transfer.Operations.First(o => o.Sources.Contains(source));
        SmokeAssert(!operation.IsTerminal, "The copy ended before it could be paused");
        SmokeAssert(operation.PauseLabel == "Pause" && operation.StatusLabel == "Running", $"A running row reads {operation.StatusLabel} / {operation.PauseLabel}");

        // The row's button, found by the name a screen reader reads, and pressed.
        Button? RowButton() => SmokeDescendants<Button>(view)
            .FirstOrDefault(button => AutomationProperties.GetName(button) == operation.PauseAutomationName);
        await SmokeWaitAsync(() => RowButton() is { IsEnabled: true }, "the row's Pause button");
        SmokeInvoke(RowButton()!);
        await SmokeWaitAsync(() => operation.IsPaused || operation.IsTerminal, "the paused row");
        SmokeAssert(operation.IsPaused && operation.StatusLabel == "Paused" && operation.PauseLabel == "Resume",
            $"After Pause the row reads {operation.StatusLabel} / {operation.PauseLabel}, status {operation.Status}");
        await SmokeWaitAsync(
            () => SmokeDescendants<TextBlock>(view).Any(text => text.Text == "Paused")
                && SmokeDescendants<TextBlock>(view).Any(text => text.Text == "Resume"),
            "the row's Paused badge and Resume button");

        // The files in flight stop before their next buffer: what was past that point when Pause came is written
        // out first, one small buffer of each file. The readout is taken once it has stood for half a second.
        int Arrived() => Directory.Exists(Path.Combine(destination, "pause-source"))
            ? Directory.GetFiles(Path.Combine(destination, "pause-source"), "part-*.bin").Length
            : 0;
        double percent;
        int arrived;
        var settling = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            percent = operation.ProgressPercent;
            arrived = Arrived();
            await Task.Delay(500);
        }
        while ((Math.Abs(operation.ProgressPercent - percent) >= 0.01 || Arrived() != arrived)
            && settling.Elapsed < TimeSpan.FromSeconds(10));

        // After that nothing moves: at 4 MB/s the readout would be a quarter further after a second and a half.
        SmokeAssert(percent > 0 && percent < 100, $"The copy was paused at {percent:0.##}%, not part-way");
        await SmokeCaptureAsync(view, Path.Combine(root, "transfer-paused.png"));
        await SmokeGuideShotAsync("transfers-paused", view);
        await Task.Delay(1500);
        SmokeAssert(operation.IsPaused && !operation.IsTerminal, $"A paused transfer became {operation.Status}");
        SmokeAssert(Math.Abs(operation.ProgressPercent - percent) < 0.01, $"A paused transfer went from {percent:0.##}% to {operation.ProgressPercent:0.##}%");
        SmokeAssert(Arrived() == arrived && arrived < 6, $"{Arrived()} files arrived while paused; {arrived} were there");
        SmokeAssert(string.IsNullOrEmpty(operation.SpeedText) && string.IsNullOrEmpty(operation.EtaText), "A paused row shows a speed or a time left");

        SmokeInvoke(RowButton()!);
        await SmokeWaitAsync(() => !operation.IsPaused, "the resumed row");
        await transfer.WaitAsync(TimeSpan.FromSeconds(90));
        SmokeAssert(operation.Status == TransferOperationStatus.Completed, $"After Resume the copy ended as {operation.Status}: {operation.ErrorMessage}");
        SmokeAssert(Arrived() == 6, $"{Arrived()} of 6 files were copied");
        foreach (var file in Directory.GetFiles(Path.Combine(destination, "pause-source")))
        {
            SmokeAssert((await File.ReadAllBytesAsync(file)).SequenceEqual(block), $"{Path.GetFileName(file)} differs from its source");
        }

        results.Add(new { scenario = "transfer-pause", pausedAtPercent = percent, filesThereWhilePaused = arrived, resumed = true, contentsMatch = true, passed = true });
    }
}
#endif
