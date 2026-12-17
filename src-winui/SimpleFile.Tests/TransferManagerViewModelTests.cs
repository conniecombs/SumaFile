using System.Collections.Concurrent;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class TransferManagerViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AReviewRowSurvivesBulkClearAndNeverReturnsCleanupReceipts(bool hasCheckpoint) => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var row = manager.Enqueue(["file"], @"D:\out", false, (operation, _) =>
        {
            if (hasCheckpoint)
                operation.NoteKept([new() { Source = "file", Destination = "target", RecordId = "receipt" }]);
            operation.RequireReview();
            return Task.FromResult(TransferOperationStatus.Failed);
        });
        await row.CompletionTask;
        manager.ClearCompleted();
        Assert.Same(row, Assert.Single(manager.Operations));
        Assert.False(manager.Remove(row, out var cleanup));
        Assert.Empty(cleanup);
        Assert.False(manager.HasTerminalOperations);
        row.RetryPending = true;
        Assert.False(row.CanReviewHold);
        row.RetryPending = false;
        Assert.True(row.CanReviewHold);
        Assert.Equal(hasCheckpoint ? " · Checkpoints kept for review" : "", row.CurrentItemSuffix);
        manager.DismissReviewed(row);
        Assert.Empty(manager.Operations);
        Assert.Equal(hasCheckpoint, row.HasKeptFiles);
    });

    [Fact]
    public Task ImmediateCompletionsDrainInOrderAtConstantStackDepth() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var gate = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = manager.Enqueue([@"C:\files\first"], @"D:\out", false, (_, _) => gate.Task);
        const int count = 1024;
        var order = new List<int>();
        var depths = new List<int>();
        var jobs = new List<TransferOperationViewModel>();
        for (var i = 0; i < count; i++)
        {
            var n = i;
            jobs.Add(manager.Enqueue([@$"C:\files\{i}"], @"D:\out", false, (_, _) =>
            {
                order.Add(n);
                if (n % 64 == 0 || n == count - 1) depths.Add(new System.Diagnostics.StackTrace(false).FrameCount);
                if (n == 100) throw new IOException("unavailable");
                return Task.FromResult(n == 200 ? TransferOperationStatus.Skipped : TransferOperationStatus.Completed);
            }));
        }
        Assert.Equal(count, manager.QueuedCount);
        Assert.Empty(order);
        gate.SetResult(TransferOperationStatus.Completed);
        await jobs[^1].CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(first.IsTerminal);
        Assert.Equal(Enumerable.Range(0, count), order);
        Assert.InRange(depths.Max() - depths.Min(), 0, 12);
        Assert.Equal(TransferOperationStatus.Failed, jobs[100].Status);
        Assert.Equal(TransferOperationStatus.Skipped, jobs[200].Status);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal(0, manager.ActiveCount);
        Assert.All(jobs, job => Assert.True(job.IsTerminal));

        var notifications = 0;
        manager.Operations.CollectionChanged += (_, _) => notifications++;
        manager.ClearCompleted();
        Assert.Empty(manager.Operations);
        Assert.False(manager.HasTerminalOperations);
        Assert.Equal(1, notifications);
        manager.ClearCompleted();
        Assert.Equal(1, notifications);
    });

    [Fact]
    public Task ClearingHistoryKeepsRunningQueuedAndResumableRowsInOrder() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        TransferOperationViewModel Finish(string name) =>
            manager.Enqueue([name], @"D:\out", false, (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        Finish("first");
        var kept = Finish("kept");
        kept.NoteKept([new() { Source = "kept", Destination = "partial", RecordId = "checkpoint", Bytes = 2 }]);
        Finish("third");
        var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = manager.Enqueue(["active"], @"D:\out", false, (_, _) => release.Task);
        var queued = Finish("queued");
        manager.ClearCompleted();
        Assert.Equal([queued, running, kept], manager.Operations);
        Assert.Equal(1, manager.ActiveCount);
        Assert.Equal(1, manager.QueuedCount);
        Assert.False(manager.HasTerminalOperations);
        release.SetResult(TransferOperationStatus.Completed);
        await queued.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        manager.ClearCompleted();
        Assert.Equal(kept, Assert.Single(manager.Operations));
        Assert.Equal("checkpoint", Assert.Single(kept.KeptFiles).RecordId);
    });

    [Fact]
    public Task Remove_TakesOneFinishedRowOutAndLeavesARunningOneAlone() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 2 };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = manager.Enqueue([@"C:\src\done.txt"], @"D:\out", move: false, (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        var running = manager.Enqueue([@"C:\src\slow.txt"], @"D:\out", move: false, async (_, _) =>
        {
            await release.Task;
            return TransferOperationStatus.Completed;
        });
        await WaitUntilAsync(() => done.IsTerminal && running.Status == TransferOperationStatus.Running);
        Assert.True(done.CanRemove);
        Assert.False(running.CanRemove);

        // A transfer under way is cancelled, not removed.
        Assert.False(manager.Remove(running));
        // The list has the newest row first.
        Assert.Equal([running, done], manager.Operations);

        Assert.True(manager.Remove(done));
        Assert.Equal([running], manager.Operations);
        Assert.False(manager.Remove(done));
        Assert.False(manager.HasTerminalOperations);

        release.SetResult();
        await WaitUntilAsync(() => running.IsTerminal);
        Assert.True(running.CanRemove);
        Assert.True(manager.Remove(running));
        Assert.Empty(manager.Operations);
    });

    [Fact]
    public Task AServiceRestartKeepsTheListAndEndsOnlyItsOwnWaitingTransfers() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var finished = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = manager.Enqueue([@"C:\src\done.txt"], @"D:\done", move: false, (_, _) => finished.Task);
        finished.SetResult(TransferOperationStatus.Completed);
        await WaitUntilAsync(() => done.IsTerminal);
        var runningHold = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = manager.Enqueue([@"C:\src\one.txt"], @"D:\one", move: false, (_, _) => runningHold.Task);
        var waiting = manager.Enqueue([@"C:\src\two.txt"], @"E:\two", move: false, (_, _) => runningHold.Task);
        var uploadHold = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = manager.EnqueueExternal("Uploading 1 item to example.com:/srv", "", (_, _) => uploadHold.Task);
        Assert.Equal(TransferOperationStatus.Running, running.Status);
        Assert.Equal(TransferOperationStatus.Queued, waiting.Status);
        Assert.Equal(TransferOperationStatus.Running, upload.Status);

        Assert.Equal(1, manager.ResetForServiceRestart());

        // Newest first, and nothing gone.
        Assert.Equal([upload, waiting, running, done], manager.Operations);
        Assert.Equal(TransferOperationStatus.Completed, done.Status);
        // The running transfer of the service ends when its own request fails; nobody cancels it here.
        Assert.Equal(TransferOperationStatus.Running, running.Status);
        Assert.False(running.CancellationToken.IsCancellationRequested);
        Assert.Equal(TransferOperationStatus.Failed, waiting.Status);
        Assert.Equal(TransferManagerViewModel.ServiceRestartedBeforeStart, waiting.ErrorMessage);
        Assert.True(waiting.CanRetry);
        Assert.True(waiting.InterruptedBeforeStart);
        Assert.False(running.InterruptedBeforeStart);
        Assert.False(upload.InterruptedBeforeStart);
        Assert.False(waiting.EndedByReset);
        // The plugin's upload is not the file service's and goes on.
        Assert.Equal(TransferOperationStatus.Running, upload.Status);
        Assert.False(upload.CancellationToken.IsCancellationRequested);
        Assert.Equal(0, manager.QueuedCount);

        runningHold.SetResult(TransferOperationStatus.Failed);
        uploadHold.SetResult(TransferOperationStatus.Completed);
        await WaitUntilAsync(() => running.IsTerminal && upload.IsTerminal);
        Assert.Equal(TransferOperationStatus.Completed, upload.Status);
    });

    [Fact]
    public void ARowsButtons_SayWhichTransferTheyActOn()
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var hold = new TaskCompletionSource<TransferOperationStatus>();
        var copy = manager.Enqueue([@"C:\src\one.txt", @"C:\src	wo.txt"], @"D:\Backup", move: false, (_, _) => hold.Task);
        var upload = manager.EnqueueExternal("Uploading 1 item to example.com:/srv", "", (_, _) => hold.Task);

        Assert.Equal(@"Cancel: Copy 2 items to D:\Backup", copy.CancelLabel);
        Assert.Equal(@"Remove from the list: Copy 2 items to D:\Backup", copy.RemoveLabel);
        Assert.Equal(@"Transfer options for: Copy 2 items to D:\Backup", copy.OptionsLabel);
        // A plugin's row has its whole route in its title.
        Assert.Equal("Cancel: Uploading 1 item to example.com:/srv", upload.CancelLabel);
        hold.SetResult(TransferOperationStatus.Cancelled);
    }

    /// <summary>
    /// Four tasks at most, and two on drives the queue knows nothing about, which is every task of a queue
    /// that has nobody to ask: such a queue runs two at a time, as it always did.
    /// </summary>
    [Fact]
    public void DefaultMaxConcurrentTransfers_IsFourAndTwoShareAnUnknownDrive()
    {
        var manager = new TransferManagerViewModel();
        var hold = new TaskCompletionSource<TransferOperationStatus>();

        Assert.Equal(4, manager.MaxConcurrentTransfers);
        var tasks = Enumerable.Range(0, 3)
            .Select(index => manager.Enqueue([$@"C:\src\{index}.txt"], $@"{"DEF"[index]}:\out", move: false, (_, _) => hold.Task))
            .ToArray();
        Assert.Equal(2, tasks.Count(task => task.Status == TransferOperationStatus.Running));
        hold.SetResult(TransferOperationStatus.Cancelled);
    }

    [Fact]
    public Task Enqueue_StartsTwoIndependentTransfersAndLeavesThirdQueued() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 2 };
        var started = new ConcurrentQueue<string>();
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = manager.Enqueue([@"C:\src\one.txt"], @"D:\one", move: false, Runner("one", started, firstRelease));
        var second = manager.Enqueue([@"C:\src\two.txt"], @"E:\two", move: false, Runner("two", started, secondRelease));
        var third = manager.Enqueue([@"C:\src\three.txt"], @"F:\three", move: false, Runner("three", started, thirdRelease));

        await WaitUntilAsync(() => Started(started, "one") && Started(started, "two"));
        Assert.False(Started(started, "three"));
        Assert.Equal(TransferOperationStatus.Queued, third.Status);
        Assert.Equal(2, manager.ActiveCount);
        Assert.Equal(1, manager.QueuedCount);

        firstRelease.SetResult();

        await WaitUntilAsync(() => Started(started, "three"));
        Assert.Equal(TransferOperationStatus.Running, third.Status);

        secondRelease.SetResult();
        thirdRelease.SetResult();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await third.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task Enqueue_SerializesSameDestinationTreeButStartsUnrelatedTransfer() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 2 };
        var started = new ConcurrentQueue<string>();
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrelatedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = manager.Enqueue([@"C:\src\one.txt"], @"R:\Dest", move: false, Runner("one", started, firstRelease));
        var blocked = manager.Enqueue([@"C:\src\two.txt"], @"r:\dest\Sub", move: false, Runner("blocked", started, blockedRelease));
        var unrelated = manager.Enqueue([@"C:\src\three.txt"], @"V:\Other", move: false, Runner("unrelated", started, unrelatedRelease));

        await WaitUntilAsync(() => Started(started, "one") && Started(started, "unrelated"));
        Assert.False(Started(started, "blocked"));
        Assert.Equal(TransferOperationStatus.Queued, blocked.Status);
        Assert.True(blocked.IsWaitingForDestination);
        Assert.Equal(TransferOperationStatus.Running, unrelated.Status);

        firstRelease.SetResult();

        await WaitUntilAsync(() => Started(started, "blocked"));
        Assert.Equal(TransferOperationStatus.Running, blocked.Status);

        blockedRelease.SetResult();
        unrelatedRelease.SetResult();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await blocked.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await unrelated.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task Cancel_QueuedTransferCompletesWithoutStartingRunner() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var started = new ConcurrentQueue<string>();
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = manager.Enqueue([@"C:\src\one.txt"], @"D:\one", move: false, Runner("one", started, firstRelease));
        var queued = manager.Enqueue(
            [@"C:\src\two.txt"],
            @"E:\two",
            move: false,
            Runner("queued", started, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));

        manager.Cancel(queued);

        var status = await queued.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TransferOperationStatus.Cancelled, status);
        Assert.Equal(TransferOperationStatus.Cancelled, queued.Status);
        Assert.False(Started(started, "queued"));
        Assert.False(queued.CanCancel);

        firstRelease.SetResult();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task ApplyProgress_IgnoresUpdatesForOtherOperationIds() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = manager.Enqueue(
            [@"C:\src\one.txt"],
            @"D:\one",
            move: false,
            Runner("one", new ConcurrentQueue<string>(), release));

        operation.SetOperationId("op-current");
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "op-other",
            OperationType = "copy",
            Current = 10,
            Total = 10,
            Status = "running",
        });
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "op-current",
            OperationType = "copy",
            Current = 5,
            Total = 10,
            Status = "running",
        });

        Assert.Equal(50, operation.ProgressPercent);
        Assert.Equal("50%", operation.PercentText);

        release.SetResult();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task ApplyProgress_DropsLateUpdatesAfterTransferCompletes() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = manager.Enqueue(
            [@"C:\src\one.txt"],
            @"D:\one",
            move: false,
            Runner("one", new ConcurrentQueue<string>(), release));

        release.SetResult();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));

        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = operation.OperationId ?? "op-late",
            OperationType = "copy",
            Current = 1,
            Total = 10,
            Status = "running",
        });

        Assert.Equal(TransferOperationStatus.Completed, operation.Status);
        Assert.Equal("100%", operation.PercentText);
        Assert.Equal("Transfer complete", operation.SummaryText);
    });

    [Fact]
    public Task SummaryText_NotifiesDerivedStatusDetailText() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = manager.Enqueue(
            [@"C:\src\one.txt"],
            @"D:\one",
            move: false,
            Runner("one", new ConcurrentQueue<string>(), release));
        var changed = new ConcurrentQueue<string>();
        operation.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changed.Enqueue(args.PropertyName);
            }
        };

        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = operation.OperationId ?? "op-current",
            OperationType = "copy",
            Current = 5,
            Total = 10,
            Status = "running",
        });

        Assert.Contains(nameof(TransferOperationViewModel.SummaryText), changed);
        Assert.Contains(nameof(TransferOperationViewModel.StatusDetailText), changed);

        release.SetResult();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task ApplyProgress_AddsLiveSpeedAndEtaToStatusDetail() => FakeUiThread.Run(async () =>
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var manager = new TransferManagerViewModel(() => now);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = manager.Enqueue(
            [@"V:\Movies\movie.mkv"],
            @"R:\Movies",
            move: false,
            Runner("copy", new ConcurrentQueue<string>(), release));

        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = operation.OperationId ?? "copy-1",
            OperationType = "copy",
            Current = 0,
            Transferred = 0,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\movie.mkv",
            Status = "running",
        });
        now = now.AddSeconds(1);
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = operation.OperationId ?? "copy-1",
            OperationType = "copy",
            Current = 50UL * 1024 * 1024,
            Transferred = 50UL * 1024 * 1024,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\movie.mkv",
            Status = "running",
        });

        Assert.Equal("50 MB of 100 MB · 50 MB/s · 1s remaining", operation.StatusDetailText);

        release.SetResult();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task SetOperationId_ForRetryPassResetsSpeedBaselineWithoutSpike() => FakeUiThread.Run(async () =>
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var manager = new TransferManagerViewModel(() => now);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = manager.Enqueue(
            [@"V:\Movies\a.mkv", @"V:\Movies\b.mkv"],
            @"R:\Movies",
            move: false,
            Runner("copy", new ConcurrentQueue<string>(), release));

        operation.SetOperationId("pass-1");
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "pass-1",
            OperationType = "copy",
            Current = 0,
            Transferred = 0,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\a.mkv",
            Status = "running",
        });
        now = now.AddSeconds(1);
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "pass-1",
            OperationType = "copy",
            Current = 20UL * 1024 * 1024,
            Transferred = 20UL * 1024 * 1024,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\a.mkv",
            Status = "running",
        });

        // Pass 2 carries forward 20 MB copied + 60 MB skipped = 80 MB without spiking speed.
        operation.SetOperationId("pass-2");
        now = now.AddSeconds(1);
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "pass-2",
            OperationType = "copy",
            Current = 80UL * 1024 * 1024,
            Transferred = 0,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\b.mkv",
            Status = "running",
        });
        Assert.Equal(80, operation.ProgressPercent);
        Assert.Equal("80%", operation.PercentText);
        Assert.Equal("Calculating speed", operation.SpeedText);

        now = now.AddSeconds(1);
        operation.ApplyProgress(new ProgressUpdate
        {
            OperationId = "pass-2",
            OperationType = "copy",
            Current = 90UL * 1024 * 1024,
            Transferred = 10UL * 1024 * 1024,
            Total = 100UL * 1024 * 1024,
            CurrentItem = @"V:\Movies\b.mkv",
            Status = "running",
        });
        Assert.Equal("90 MB of 100 MB · 10 MB/s · 1s remaining", operation.StatusDetailText);

        release.SetResult();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task SkippedTransfer_CompletesAtFullProgress() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var operation = manager.Enqueue(
            [@"C:\src\existing.bin"],
            @"D:\dst",
            move: false,
            (_, _) => Task.FromResult(TransferOperationStatus.Skipped));

        var status = await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TransferOperationStatus.Skipped, status);
        Assert.Equal(100, operation.ProgressPercent);
        Assert.Equal("100%", operation.PercentText);
        Assert.False(operation.IsIndeterminate);
    });

    [Fact]
    public Task EnqueueExternal_RunsAtOnceWithItsOwnTitleAndLeavesTransferSlotsFree() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var started = new ConcurrentQueue<string>();
        var externalRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transferRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var external = manager.EnqueueExternal("Hashing files", "Hello fixture", Runner("external", started, externalRelease));
        var transfer = manager.Enqueue([@"C:\src\one.txt"], @"D:\one", move: false, Runner("transfer", started, transferRelease));

        await WaitUntilAsync(() => Started(started, "external") && Started(started, "transfer"));
        Assert.Equal("Hashing files", external.Title);
        Assert.Equal("Hello fixture", external.RouteText);
        Assert.Equal(TransferOperationStatus.Running, external.Status);
        Assert.Equal(TransferOperationStatus.Running, transfer.Status);
        Assert.Same(external, manager.Operations[1]);

        externalRelease.SetResult();
        transferRelease.SetResult();
        Assert.Equal(TransferOperationStatus.Completed, await external.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await transfer.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task ApplyExternalProgress_ShowsCountsAndDetailInsteadOfBytes() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var external = manager.EnqueueExternal("Hashing files", "Hello fixture", Runner("external", new(), release));

        external.ApplyExternalProgress(3, 12, "photo.jpg");

        Assert.False(external.IsIndeterminate);
        Assert.Equal(25, external.ProgressPercent);
        Assert.Equal("25%", external.PercentText);
        Assert.Equal("3 of 12", external.SummaryText);
        Assert.Equal("photo.jpg", external.CurrentItemText);

        external.ApplyExternalProgress(0, 0, null);
        Assert.True(external.IsIndeterminate);

        release.SetResult();
        await external.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task ExternalRow_ApplyProgress_ShowsBytePercent() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var external = manager.EnqueueExternal("Extracting pack.7z", @"C:\out", Runner("external", new(), release));

        external.ApplyProgress(new ProgressUpdate
        {
            OperationId = "archive-0123",
            OperationType = "extract-archive",
            Current = 50,
            Total = 100,
            CurrentItem = @"C:\pack.7z",
            Status = "running",
        });

        Assert.Equal("archive-0123", external.OperationId);
        Assert.False(external.IsIndeterminate);
        Assert.Equal(50, external.ProgressPercent);
        Assert.Equal("50%", external.PercentText);
        Assert.Equal("Extracting pack.7z", external.Title);
        Assert.Equal(@"C:\out", external.RouteText);

        // A different operation's progress never moves this row.
        external.ApplyProgress(new ProgressUpdate
        {
            OperationId = "archive-other",
            Current = 90,
            Total = 100,
            Status = "running",
        });
        Assert.Equal(50, external.ProgressPercent);

        release.SetResult();
        await external.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task Cancel_ExternalOperationCancelsItsRunner() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var external = manager.EnqueueExternal(
            "Hashing files",
            "Hello fixture",
            Runner("external", new(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));

        manager.Cancel(external);

        Assert.Equal(TransferOperationStatus.Cancelled, await external.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
    });

    [Fact]
    public Task ExternalOperation_OffersNoPerTaskOptions() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var externalRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ConcurrentQueue<string>();
        var external = manager.EnqueueExternal("Uploading report.txt", "FTP/SFTP", Runner("external", started, externalRelease));
        var local = manager.Enqueue([@"C:\src\one.txt"], @"D:\one", move: false, Runner("local", started, localRelease));
        await WaitUntilAsync(() => Started(started, "external") && Started(started, "local"));

        // A plugin or archive-engine row never reads the local engine's per-task overrides.
        Assert.True(external.CanCancel);
        Assert.False(external.CanChangeOptions);
        Assert.True(local.CanCancel);
        Assert.True(local.CanChangeOptions);

        var raised = new List<string?>();
        local.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        manager.Cancel(local);
        Assert.False(local.CanChangeOptions);
        Assert.Contains(nameof(TransferOperationViewModel.CanCancel), raised);
        Assert.Contains(nameof(TransferOperationViewModel.CanChangeOptions), raised);

        externalRelease.SetResult();
        localRelease.SetResult();
        await external.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await local.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(external.CanChangeOptions);
    });

    [Fact]
    public Task PausedReaderBlocksMoveUntilCancelledButDoesNotBlockOtherReaders() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 4 };
        var started = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = manager.Enqueue([@"C:\input\book.pdf"], @"D:\library", false, Runner("read", started, release));
        await WaitUntilAsync(() => Started(started, "read"));
        manager.SetPaused(read, true);
        var move = manager.Enqueue([@"C:\Input"], @"E:\sorted", true, Runner("move", started, release));
        var copy = manager.Enqueue([@"C:\input\book.pdf"], @"F:\second", false, Runner("copy", started, release));
        await WaitUntilAsync(() => Started(started, "copy"));
        Assert.True(move.IsWaitingForDestination);
        Assert.False(Started(started, "move"));
        manager.Cancel(copy);
        await copy.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(move.IsWaitingForDestination);
        manager.Cancel(read);
        await WaitUntilAsync(() => Started(started, "move"));
        release.SetResult();
        Assert.Equal(TransferOperationStatus.Completed, await move.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
    });

    [Fact]
    public Task LargeJobCanBeCancelledBeforePathResolution() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var sources = Enumerable.Range(0, 20000).Select(i => $@"C:\input\{i}").ToArray();
        var job = manager.Enqueue(sources, @"D:\out", true, (_, _) => throw new InvalidOperationException());
        manager.Cancel(job);
        Assert.Equal(TransferOperationStatus.Cancelled, await job.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, manager.ActiveCount);
    });

    private static TransferOperationRunner Runner(
        string name,
        ConcurrentQueue<string> started,
        TaskCompletionSource release) =>
        async (_, cancellationToken) =>
        {
            started.Enqueue(name);
            await release.Task.WaitAsync(cancellationToken);
            return TransferOperationStatus.Completed;
        };

    private static bool Started(ConcurrentQueue<string> started, string name) =>
        started.Contains(name);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }
}
