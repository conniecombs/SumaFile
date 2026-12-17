using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    private static Task<TransferOperationStatus> Finished(TransferOperationViewModel _, CancellationToken __) =>
        Task.FromResult(TransferOperationStatus.Completed);

    private static TransferOperationRunner UntilCancelled() => async (_, token) =>
    {
        await Task.Delay(Timeout.Infinite, token);
        return TransferOperationStatus.Completed;
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AnActiveSyncOwnsBothTreesWhilePausedAndReleasesThemOnCancellation(bool leftSide) =>
        FakeUiThread.Run(async () =>
        {
            Write(Left("a"));
            using var plan = await Preview();
            var manager = new TransferManagerViewModel();
            var control = new SyncControl();
            var sync = manager.EnqueueSync(plan, control, UntilCancelled());
            Assert.Equal(TransferOperationStatus.Running, sync.Status);
            Assert.True(sync.CanPause);
            await manager.TogglePauseAsync(sync, (_, _) => throw new InvalidOperationException(),
                (_, _) => throw new InvalidOperationException());
            Assert.True(control.IsPaused);
            Assert.True(sync.IsPaused);
            var source = leftSide ? Left("a") : Right("a");
            var destination = leftSide ? Right("out") : Left("out");
            var reading = manager.Enqueue([source], Path.Combine(_root, "archive"), false, Finished);
            var writing = manager.Enqueue([Path.Combine(_root, "scan")], destination, true, Finished);
            Assert.True(reading.IsWaitingForDestination);
            Assert.True(writing.IsWaitingForDestination);
            var unrelated = manager.Enqueue([Path.Combine(_root, "outside")], _pair.Left + "-copy", false, Finished);
            Assert.Equal(TransferOperationStatus.Completed, await unrelated.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, manager.QueuedCount);
            manager.Cancel(sync);
            Assert.Equal(TransferOperationStatus.Cancelled, await sync.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(TransferOperationStatus.Completed, await reading.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(TransferOperationStatus.Completed, await writing.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, manager.QueuedCount);
            using var again = await Preview();
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("reset")]
    [InlineData("restart")]
    public Task AnUnstartedSyncAbandonsTheReviewAndReleasesItsLease(string action) => FakeUiThread.Run(async () =>
    {
        Write(Left("a"));
        using var plan = await Preview();
        var manager = new TransferManagerViewModel();
        var writing = manager.Enqueue([Path.Combine(_root, "photo")], Right("library"), false, UntilCancelled());
        var sync = manager.EnqueueSync(plan, new(), (_, _) => throw new InvalidOperationException("Must not start."));
        Assert.True(sync.IsWaitingForDestination);
        Assert.True(sync.CanPause);
        Assert.False(sync.CanChangeOptions);
        if (action == "cancel") manager.Cancel(sync);
        else if (action == "reset") manager.Reset();
        else
        {
            Assert.Equal(1, manager.ResetForServiceRestart());
            Assert.Contains("Compare", sync.ErrorMessage);
        }
        Assert.Equal(action == "restart" ? TransferOperationStatus.Failed : TransferOperationStatus.Cancelled,
            await sync.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(sync.CanRetry);
        Assert.False(sync.CanExportReport);
        Assert.False(File.Exists(Right("a")));
        using var next = await Preview();
        manager.Cancel(writing);
        await writing.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task AQueuedSyncRechecksTheSourcesAfterAnotherJobFinishes() => FakeUiThread.Run(async () =>
    {
        Write(Left("notes.txt"), "reviewed");
        using var plan = await Preview();
        var manager = new TransferManagerViewModel();
        var read = manager.Enqueue([Left("notes.txt")], Path.Combine(_root, "delivery"), false, UntilCancelled());
        var control = new SyncControl();
        var sync = manager.EnqueueSync(plan, control, async (_, token) =>
        {
            var report = await plan.ExecuteAsync(_copies, Approved, control, token: token);
            return report.Failed == 0 ? TransferOperationStatus.Completed : TransferOperationStatus.Failed;
        });
        Assert.True(sync.IsWaitingForDestination);
        manager.SetPaused(sync, true);
        manager.Cancel(read);
        await read.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, manager.HeldCount);
        Assert.False(control.IsPaused);
        Write(Left("notes.txt"), "later edit");
        manager.SetPaused(sync, false);
        Assert.Equal(TransferOperationStatus.Failed, await sync.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(sync.CanReviewResults);
        Assert.Equal("notes.txt", Assert.Single(sync.SyncResults!.Items).Path);
        Assert.False(File.Exists(Right("notes.txt")));
    });

    [Fact]
    public Task DifferentSyncPairsWithACommonTreeAreSerialized() => FakeUiThread.Run(async () =>
    {
        Write(Left("a"));
        using var plan = await Preview();
        using var other = await Preview(_pair with
        {
            Id = Guid.NewGuid(), Left = _pair.Right, Right = Directory.CreateDirectory(Left("sub")).FullName
        });
        var manager = new TransferManagerViewModel();
        var first = manager.EnqueueSync(plan, new(), UntilCancelled());
        var second = manager.EnqueueSync(other, new(), Finished);
        Assert.Equal(TransferOperationStatus.Running, first.Status);
        Assert.True(second.IsWaitingForDestination);
        manager.Cancel(first);
        Assert.Equal(TransferOperationStatus.Completed, await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
    });

    [Fact]
    public Task ASyncOnARemovableDriveWaitsForAReaderWithoutBlockingOtherDrives() => FakeUiThread.Run(async () =>
    {
        using var plan = await Preview();
        var manager = new TransferManagerViewModel();
        manager.DriveResolver = (_, destination, _) => Task.FromResult<TransferDrive[]>(
            [new() { Id = destination == "other" ? "another" : "card", Name = "Photos", Kind = "removable" }]);
        var first = manager.Enqueue(["camera"], "private", false, UntilCancelled());
        var sync = manager.EnqueueSync(plan, new(), Finished);
        Assert.Equal(TransferOperationStatus.Queued, sync.Status);
        Assert.False(sync.IsWaitingForDestination);
        Assert.Contains("Photos", sync.SummaryText);
        var unrelated = manager.Enqueue(["review"], "other", false, Finished);
        Assert.Equal(TransferOperationStatus.Completed, await unrelated.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        manager.Cancel(first);
        Assert.Equal(TransferOperationStatus.Completed, await sync.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
    });

    [Fact]
    public Task TheSyncQueueUsesRealRootsForDriveLimitsAndCanCancelASlowLookup() => FakeUiThread.Run(async () =>
    {
        using var plan = await Preview();
        var lookup = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new TransferManagerViewModel();
        string[]? sources = null;
        string? target = null;
        CancellationToken got = default;
        manager.DriveResolver = (from, to, token) =>
        {
            sources = from;
            target = to;
            got = token;
            return lookup.Task;
        };
        var sync = manager.EnqueueSync(plan, new(), Finished);
        Assert.NotNull(sources);
        Assert.Equal([_pair.Left], sources);
        Assert.Equal(_pair.Right, target);
        Assert.Equal(TransferOperationStatus.Queued, sync.Status);
        manager.Cancel(sync);
        Assert.True(got.IsCancellationRequested);
        lookup.SetResult([]);
        Assert.Equal(0, manager.ActiveCount);
        Assert.Equal(TransferOperationStatus.Cancelled, sync.Status);
        using var next = await Preview();
    });
}
