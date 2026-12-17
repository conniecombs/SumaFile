using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferActivityTests
{
    [Fact]
    public void MeasuresBytesWrittenExcludesSkipsAndDoesNotDoubleCountSameDrive()
    {
        var tracker = new TransferActivity();
        var manager = new TransferManagerViewModel();
        var row = manager.Enqueue([@"C:\a"], @"C:\other", false,
            (_, token) => Task.Delay(Timeout.Infinite, token).ContinueWith(_ => TransferOperationStatus.Cancelled, TaskScheduler.Default));
        TransferDrive c = new() { Id = "c", Name = @"C:\", Kind = "ssd" };
        row.Drives = [c, c];
        tracker.Sample(0, [row]);
        row.ApplyProgress(new() { Status = "running", OperationId = "one", Current = 900, Transferred = 200, Total = 1000 });
        tracker.Sample(.5, [row]);
        Assert.Equal(400, tracker.Series()[^1].BytesPerSecond);
        Assert.Equal(400, tracker.Series("c")[^1].BytesPerSecond);
        Assert.Equal(1, tracker.Drives[1].Running);
        row.SetPaused(true);
        tracker.Sample(1, [row]);
        Assert.Equal(0, tracker.Series()[^1].BytesPerSecond);
        Assert.Equal(1, tracker.Drives[1].Paused);
        manager.Reset();
        tracker.Sample(61.5, []);
        Assert.Single(tracker.Series());
        Assert.Single(tracker.Drives);
    }

    [Fact]
    public void ImmediateJobsAfterIdleCountOnceAndHistoryCanGoQuietAgain()
    {
        var manager = new TransferManagerViewModel();
        var tracker = new TransferActivity();
        void QuickCopy(ulong bytes) => manager.Enqueue([@"C:\a"], @"D:\b", false, (row, _) =>
        {
            row.ApplyProgress(new() { Status = "running", OperationId = "fast", Transferred = bytes });
            return Task.FromResult(TransferOperationStatus.Completed);
        });

        QuickCopy(9_000);
        tracker.Sample(0, manager.Operations);
        Assert.False(tracker.NeedsSamples);
        Assert.Equal(0, tracker.Series()[^1].BytesPerSecond);
        manager.Operations.CollectionChanged += (_, change) =>
        {
            foreach (TransferOperationViewModel row in change.NewItems!) tracker.ObserveAdded(300, row);
        };
        QuickCopy(300);
        QuickCopy(100);
        Assert.True(tracker.NeedsSamples);
        tracker.Sample(300.5, manager.Operations);
        Assert.Equal(800, tracker.Series()[^1].BytesPerSecond);
        Assert.Equal(0, tracker.Drives[0].Running);
        tracker.Sample(301, manager.Operations);
        Assert.Equal(0, tracker.Series()[^1].BytesPerSecond);
        tracker.Sample(360.5, manager.Operations);
        Assert.True(tracker.NeedsSamples);
        tracker.Sample(361, manager.Operations);
        Assert.False(tracker.NeedsSamples);
    }

    [Fact]
    public void ResolvedDrivesRemainSelectableUntilTheirLastSampleExpires()
    {
        var manager = new TransferManagerViewModel();
        var tracker = new TransferActivity();
        var finished = new TaskCompletionSource<TransferOperationStatus>();
        var job = manager.Enqueue([@"C:\in"], @"D:\out", false, (_, _) => finished.Task);
        job.Drives = [new() { Id = "local", Name = "Data", Kind = "ssd" }];
        tracker.Sample(0, manager.Operations);
        Assert.True(tracker.NeedsSamples);
        finished.SetResult(TransferOperationStatus.Completed);
        tracker.Sample(1, manager.Operations);
        Assert.Equal("local", tracker.Drives[1].Id);
        Assert.True(tracker.NeedsSamples);
        tracker.Sample(62, manager.Operations);
        Assert.Single(tracker.Drives);
        Assert.False(tracker.NeedsSamples);
    }

    [Fact]
    public void SyncAndRemoteCountPayloadBytesAcrossBatchesWhileOtherToolsHaveNoDriveActivity()
    {
        var drive = new TransferDrive { Id = "photos", Name = @"P:\", Kind = "network" };
        var manager = new TransferManagerViewModel
        {
            DriveResolver = (sources, destination, _) => Task.FromResult(new[] { drive, drive }),
        };
        var done = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = manager.EnqueueExternal("Sync", "photos", (_, _) => done.Task, new SyncControl());
        var remote = manager.EnqueueExternal("Download", "photos", (_, _) => done.Task);
        var unrelated = manager.EnqueueExternal("Plugin", "", (_, _) => done.Task);
        manager.TrackExternalTransfer(sync, [@"P:\Photos"], @"P:\Backup");
        manager.TrackExternalTransfer(remote, [], @"P:\Backup");
        var tracker = new TransferActivity();
        tracker.Sample(0, manager.Operations);
        sync.ApplyExternalProgress(1, 3, "two.jpg", 300);
        remote.ApplyExternalProgress(50000, 60000, "skipped", 0);
        unrelated.ApplyExternalProgress(20, 100, "Checking");
        tracker.Sample(1, manager.Operations);
        Assert.Equal(2, tracker.Drives.Single(d => d.Id == "photos").Running);
        Assert.Equal(300, tracker.Series()[^1].BytesPerSecond);
        sync.ApplyExternalProgress(2, 3, "three.jpg", 420);
        remote.ApplyExternalProgress(50010, 60000, "readme", 10);
        tracker.Sample(2, manager.Operations);
        Assert.Equal(130, tracker.Series("photos")[^1].BytesPerSecond);
        Assert.Equal(130, tracker.Series()[^1].BytesPerSecond);
        done.TrySetResult(TransferOperationStatus.Completed);
    }

    [Fact]
    public void ASingleSyncCopyShowsPartialProgressAndWaitsForPublication()
    {
        var manager = new TransferManagerViewModel();
        var done = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.EnqueueExternal("Sync", "photos", (_, _) => done.Task, new SyncControl());
        var update = new SyncProgress(0, 1, "clip.mp4", 303) { CopiedBytes = 225, PlannedBytes = 900 };
        row.ApplySyncProgress(update);
        Assert.Equal(25, row.ProgressPercent);
        Assert.Equal("25%", row.PercentText);
        Assert.Equal(303UL, row.BytesWritten);
        row.ApplySyncProgress(update with { CopiedBytes = 900 });
        Assert.Equal(99, row.ProgressPercent);
        row.ApplySyncProgress(update with { CopiedBytes = 900, Done = 1 });
        Assert.Equal(100, row.ProgressPercent);
        done.TrySetResult(TransferOperationStatus.Completed);
    }
}
