#if DEBUG
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeOverlappingSyncAsync(string root, FileOperationService service, List<object> results)
    {
        var queue = _transfers.Transfer ?? throw new InvalidOperationException("Missing transfer manager.");
        var folder = Directory.CreateDirectory(Path.Combine(root, "busy-" + Guid.NewGuid().ToString("N"))).FullName;
        var left = Directory.CreateDirectory(Path.Combine(folder, "Originals")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(folder, "Backup")).FullName;
        var export = Directory.CreateDirectory(Path.Combine(folder, "Print shop")).FullName;
        var photo = Path.Combine(left, "Proof.raw");
        var invoice = Path.Combine(left, "Order.csv");
        var pixels = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(pixels);
        await File.WriteAllBytesAsync(photo, pixels);
        await File.WriteAllTextAsync(invoice, "one");
        var pair = new SyncPair { Name = "Print shop", Left = left, Right = right, CompareContents = true };
        using var review = await SyncPlan.PreviewAsync(pair, oneOff: true);
        var before = await TransferPolicyStore.LoadAsync(service);
        TransferOperationViewModel? copy = null, sync = null;
        try
        {
            await TransferPolicyStore.SaveAsync(service, before with { BandwidthMib = 2, BufferSizeKib = 64 });
            var sending = _transfers.TransferWithConflictAsync([photo], export, false);
            await SmokeWaitAsync(() => queue.Operations.Any(op => op.Destination == export && op.CanPause
                && op.ProgressPercent is > 0 and < 100), "file transfer in a reviewed sync folder");
            copy = queue.Operations.Single(op => op.Destination == export);
            await queue.TogglePauseAsync(copy, service.PauseOperationAsync, service.ResumeOperationAsync);
            await SmokeWaitAsync(() => copy.IsPaused, "paused transfer inside the sync pair");
            await TransferPolicyStore.SaveAsync(service, before);
            sync = _transfers.QueueSync(_session.Workspace!, service, queue, review, new(AllowEmpty: true), false);
            await SmokeWaitAsync(() => sync.IsWaitingForDestination, "sync waiting for the paused transfer");
            SmokeAssert(sync.Status == TransferOperationStatus.Queued && !Directory.EnumerateFileSystemEntries(right).Any(),
                "A queued sync changed the destination while its source was busy.");
            await File.WriteAllTextAsync(invoice, "later edit");
            await queue.TogglePauseAsync(copy, service.PauseOperationAsync, service.ResumeOperationAsync);
            var status = await sending;
            var finished = await sync.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));
            SmokeAssert(status == TransferOperationStatus.Completed && finished == TransferOperationStatus.Failed
                && sync.SyncResults?.Totals is { Completed: 1, Failed: 1 }
                && !File.Exists(Path.Combine(right, "Order.csv"))
                && File.ReadAllBytes(Path.Combine(export, "Proof.raw")).SequenceEqual(pixels)
                && File.ReadAllBytes(Path.Combine(right, "Proof.raw")).SequenceEqual(pixels),
                $"The sync did not recheck its inputs after waiting. {status} {finished} {sync.ErrorMessage}");
            results.Add(new { scenario = "sync-queue-hold", waited = true, verifiedBytes = pixels.Length, editsPreserved = 1 });
        }
        finally
        {
            foreach (var operation in new[] { sync, copy }.OfType<TransferOperationViewModel>())
            {
                if (!operation.IsTerminal) queue.Cancel(operation);
                if (operation.IsTerminal) queue.Remove(operation);
            }
            await TransferPolicyStore.SaveAsync(service, before);
            _transfers.CloseTransferProgressWindow();
        }
    }
}
#endif
