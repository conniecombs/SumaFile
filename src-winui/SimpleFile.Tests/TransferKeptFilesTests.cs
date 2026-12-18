using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A large file that stops is kept to be continued. A row of the Transfers window knows what its task kept:
/// it says so, offers Retry, and says what removing it deletes.
/// </summary>
public class TransferKeptFilesTests
{
    private const ulong GiB = 1024UL * 1024 * 1024;

    private static TransferKept Kept(string name, ulong bytes, string folder = @"E:\Backup") =>
        new() { Source = $@"D:\Films\{name}", Destination = $@"{folder}\{name}", Bytes = bytes, RecordId = name, Generation = 42 };

    /// <summary>The exact item a pass has for <paramref name="name"/>.</summary>
    private static TransferItemRequest Item(string name) =>
        new() { Source = $@"D:\Films\{name}", Destination = $@"E:\Backup\{name}", Action = "error" };

    /// <summary>A row whose task ended with <paramref name="status"/>.</summary>
    private static async Task<(TransferManagerViewModel Manager, TransferOperationViewModel Row)> EndedAsync(
        TransferOperationStatus status,
        params TransferKept[] kept)
    {
        var manager = new TransferManagerViewModel();
        var row = manager.Enqueue(
            [@"D:\Films\a.mkv", @"D:\Films\b.mkv"],
            @"E:\Backup",
            move: false,
            (operation, _) =>
            {
                operation.NoteKept(kept);
                return Task.FromResult(status);
            });
        Assert.Equal(status, await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        return (manager, row);
    }

    [Fact]
    public Task InterruptedQueueWaitsForItsWriterAndKeepsUnsavedExactTargets() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var drives = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.DriveResolver = (_, _, _) => drives.Task;
        var first = Item("a.mkv");
        first.Destination = @"E:\Backup\a (2).mkv";
        first.Action = "replace";
        first.AllowStreamLoss = true;
        var second = Item("b.mkv");
        var row = manager.Enqueue([first.Source, second.Source], @"E:\Backup", false,
            (_, _) => throw new InvalidOperationException("The queued transfer ran."));
        row.RetryPending = true;
        row.NoteKept([Kept("b.mkv", GiB)]);
        Assert.Equal(1, manager.ResetForServiceRestart());
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask);
        Assert.False(row.CanRetry);
        row.RememberInterruptedJob(null, [first, second]);
        row.RetryPending = false;
        drives.SetResult([]);

        Assert.True(row.CanRetry);
        Assert.Null(row.SavedRetry);
        var items = TransferKeptFiles.RetryItems(row, row.LeftFailed, row.LeftPending);
        Assert.NotNull(items);
        Assert.Equal([first.Destination, second.Destination], items.Select(item => item.Destination));
        Assert.All(items, item =>
        {
            Assert.Equal("error", item.Action);
            Assert.False(item.AllowStreamLoss);
        });
    });

    [Fact]
    public void ARowSaysWhatCanBeContinued()
    {
        Assert.Equal("2 files can be continued (3 GB kept)", TransferKeptFiles.Summary(2, 3 * GiB));
        Assert.Equal("1 file can be continued (512 MB kept)", TransferKeptFiles.Summary(1, GiB / 2));
        Assert.Equal("", TransferKeptFiles.Summary(0, 0));
    }

    [Fact]
    public Task TheRowAddsUpWhatItsPassesKept() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed, Kept("a.mkv", GiB), Kept("b.mkv", 2 * GiB));

        Assert.Equal("2 files can be continued (3 GB kept)", row.KeptText);
        Assert.Equal([@"E:\Backup\a.mkv", @"E:\Backup\b.mkv"], row.KeptFiles.Select(kept => kept.Destination));

        // A later pass kept more of the same file: it is the same file, with what it has now.
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.NoteKept([Kept("a.mkv", 4 * GiB)]);

        Assert.Equal("2 files can be continued (6 GB kept)", row.KeptText);
        Assert.Contains(nameof(TransferOperationViewModel.KeptText), changed);
    });

    [Fact]
    public Task AFailedRowOffersRetryAndACancelledOneDoesNot() => FakeUiThread.Run(async () =>
    {
        var (_, failed) = await EndedAsync(TransferOperationStatus.Failed);
        var (_, cancelled) = await EndedAsync(TransferOperationStatus.Cancelled);
        var (_, complete) = await EndedAsync(TransferOperationStatus.Completed);

        Assert.True(failed.CanRetry);
        Assert.Equal(@"Retry: Copy 2 items to E:\Backup", failed.RetryLabel);
        Assert.False(cancelled.CanRetry);
        Assert.False(complete.CanRetry);

        // Not while it runs, and never for a plugin's own work.
        var manager = new TransferManagerViewModel();
        var hold = new TaskCompletionSource<TransferOperationStatus>();
        var running = manager.Enqueue([@"D:\a"], @"E:\out", move: false, (_, _) => hold.Task);
        var upload = manager.EnqueueExternal("Uploading", "", (_, _) => Task.FromResult(TransferOperationStatus.Failed));
        Assert.False(running.CanRetry);
        Assert.Equal(TransferOperationStatus.Failed, await upload.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(upload.CanRetry);
        hold.SetResult(TransferOperationStatus.Cancelled);
    });

    /// <summary>The user let failed files go (Skip): the task finished, and what it kept can still be continued.</summary>
    [Fact]
    public Task AFinishedRowWithKeptFilesOffersRetry() => FakeUiThread.Run(async () =>
    {
        var (_, complete) = await EndedAsync(TransferOperationStatus.Completed, Kept("a.mkv", GiB));
        var (_, skipped) = await EndedAsync(TransferOperationStatus.Skipped, Kept("a.mkv", GiB));
        var (_, cancelled) = await EndedAsync(TransferOperationStatus.Cancelled, Kept("a.mkv", GiB));

        Assert.True(complete.CanRetry);
        Assert.True(skipped.CanRetry);
        // Cancel deletes what was kept: there is nothing to go on with.
        Assert.False(cancelled.CanRetry);

        var changed = new List<string?>();
        complete.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        complete.ForgetKept([@"E:\Backup\a.mkv"]);
        Assert.False(complete.CanRetry);
        Assert.Contains(nameof(TransferOperationViewModel.CanRetry), changed);
    });

    [Fact]
    public Task ClearCompletedLeavesRowsWithKeptFiles() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        TransferOperationRunner Ends(params TransferKept[] kept) => (operation, _) =>
        {
            operation.NoteKept(kept);
            return Task.FromResult(TransferOperationStatus.Failed);
        };
        var keeps = manager.Enqueue([@"D:\Films\a.mkv"], @"E:\Backup", move: false, Ends(Kept("a.mkv", GiB)));
        var plain = manager.Enqueue([@"D:\Films\b.mkv"], @"F:\Other", move: false, Ends());
        await Task.WhenAll(keeps.CompletionTask, plain.CompletionTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.HasTerminalOperations);

        manager.ClearCompleted();

        Assert.Equal([keeps], manager.Operations);
        // Nothing is left that Clear completed takes out: its button is off.
        Assert.False(manager.HasTerminalOperations);

        keeps.ForgetKept([@"E:\Backup\a.mkv"]);
        Assert.True(manager.HasTerminalOperations);
        manager.ClearCompleted();
        Assert.Empty(manager.Operations);
    });

    [Fact]
    public Task RemovingARowAnswersWhatItKept() => FakeUiThread.Run(async () =>
    {
        var (manager, row) = await EndedAsync(TransferOperationStatus.Failed, Kept("a.mkv", GiB), Kept("b.mkv", GiB));
        var (_, plain) = await EndedAsync(TransferOperationStatus.Failed);

        Assert.Equal(@"Remove from the list and delete the kept files: Copy 2 items to E:\Backup", row.RemoveLabel);
        Assert.Equal(@"Remove from the list: Copy 2 items to E:\Backup", plain.RemoveLabel);

        Assert.True(manager.Remove(row, out var kept));
        Assert.Equal([@"E:\Backup\a.mkv", @"E:\Backup\b.mkv"], kept.Select(file => file.Destination));
        Assert.Equal("a.mkv", kept[0].RecordId);
        Assert.Equal(42UL, kept[0].Generation);
        Assert.Empty(manager.Operations);
        // A row that is not in the list answers nothing.
        Assert.False(manager.Remove(row, out kept));
        Assert.Empty(kept);
    });

    [Fact]
    public Task RetryStartsTheFilesThatAreLeft() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed, Kept("a.mkv", GiB));
        TransferFailure[] failed =
        [
            // The kept file failed too: it is one file, and goes to the name its record has.
            new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv", Error = "in use" },
            new() { Source = @"D:\Films\b.mkv", Destination = @"E:\Backup\b.mkv", Error = "in use" },
        ];
        string[] pending = [@"D:\Films\Series"];

        var items = TransferKeptFiles.RetryItems(row, failed, pending);

        Assert.NotNull(items);
        Assert.Equal(
            [
                (@"D:\Films\a.mkv", @"E:\Backup\a.mkv", "error"),
                (@"D:\Films\b.mkv", @"E:\Backup\b.mkv", "error"),
                (@"D:\Films\Series", @"E:\Backup\Series", "error"),
            ],
            items.Select(item => (item.Source, item.Destination, item.Action)));
    });

    /// <summary>
    /// A file that took another name because its own was taken (Keep both) is kept for that name. Retry sends
    /// it there, not to the name the failure reports, which is the one that was taken.
    /// </summary>
    [Fact]
    public Task RetryContinuesAKeptFileUnderTheNameOfItsRecord() => FakeUiThread.Run(async () =>
    {
        var kept = new TransferKept { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a (2).mkv", Bytes = GiB };
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed, kept);
        TransferFailure[] failed = [new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv", Error = "in use" }];

        var items = TransferKeptFiles.RetryItems(row, failed, []);

        var item = Assert.Single(items!);
        Assert.Equal(@"E:\Backup\a (2).mkv", item.Destination);
    });

    /// <summary>A task that failed before it reported any file is started again over its whole selection.</summary>
    [Fact]
    public Task WithNothingKnownRetryStartsTheSelectionAgain() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed);

        Assert.Null(TransferKeptFiles.RetryItems(row, [], []));
    });

    [Fact]
    public Task TheRowRemembersWhatItsLastPassLeft() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed);
        Assert.Empty(row.LeftFailed);
        Assert.Empty(row.LeftPending);

        TransferFailure[] failed = [new() { Source = @"D:\Films\b.mkv", Destination = @"E:\Backup\b.mkv" }];
        row.NoteLeft(failed, [@"D:\Films\Series"]);

        Assert.Equal(failed, row.LeftFailed);
        Assert.Equal([@"D:\Films\Series"], row.LeftPending);
    });

    [Fact]
    public Task AFileThatWasContinuedIsNoLongerKept() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(
            TransferOperationStatus.Failed,
            Kept("a.mkv", GiB),
            Kept("b.mkv", GiB),
            Kept("c.mkv", GiB, @"E:\Backup\Series"));

        // The file itself arrived, and a folder with everything in it.
        row.ForgetKept([@"e:\backup\A.mkv", @"E:\Backup\Series"]);

        Assert.Equal([@"E:\Backup\b.mkv"], row.KeptFiles.Select(kept => kept.Destination));
        Assert.Equal("1 file can be continued (1 GB kept)", row.KeptText);
        row.ForgetKept([@"E:\Backup\b.mkv"]);
        Assert.Equal("", row.KeptText);
        Assert.False(row.HasKeptFiles);
    });

    [Fact]
    public async Task DiscardNamesTheDestinations()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var service = new FileOperationService(client);

        var call = service.DiscardKeptFilesAsync([Kept("a.mkv", 1024)], CancellationToken.None);
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, new { files = 1, bytes = 1024 });
        var result = await call;

        Assert.Equal("discard_kept_files", request.Method);
        var checkpoint = Assert.Single(Assert.IsType<JsonElement>(request.Params).GetProperty("checkpoints").EnumerateArray());
        Assert.Equal(@"E:\Backup\a.mkv", checkpoint.GetProperty("destination").GetString());
        Assert.Equal("a.mkv", checkpoint.GetProperty("recordId").GetString());
        Assert.Equal(42UL, checkpoint.GetProperty("generation").GetUInt64());
        Assert.Equal(1, result.Files);
        Assert.Equal(1024UL, result.Bytes);
    }

    /// <summary>Nothing to delete is no request: a row without kept files is removed without one.</summary>
    [Fact]
    public async Task DiscardOfNothingAsksNothing()
    {
        var service = new FileOperationService(new ConfigurableIpc());

        var result = await service.DiscardKeptFilesAsync([], CancellationToken.None);

        Assert.Equal(0, result.Files);
    }

    /// <summary>
    /// Closing SumaFile cancels the token of every transfer, which told the file service to cancel it, and a
    /// cancelled transfer deletes what it wrote. After <c>StopTransfersOnClose</c> nothing is sent: the service
    /// then sees the app go, stops its transfers and keeps the large files they were copying.
    /// </summary>
    [Fact]
    public async Task AfterStopOnCloseACancelSendsNothing()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalls = 0;
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = async (_, _, _, _, _) =>
            {
                started.SetResult();
                await release.Task;
                return [];
            },
            CancelOperationHandler = (_, _) =>
            {
                Interlocked.Increment(ref cancelCalls);
                return Task.CompletedTask;
            },
        };
        var service = new FileOperationService(stub);
        using var cts = new CancellationTokenSource();
        var copy = service.CopyAsync([@"C:\a.bin"], @"C:\dest", "skip", ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.StopTransfersOnClose();
        cts.Cancel();
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        Assert.Equal(0, Volatile.Read(ref cancelCalls));
    }

    /// <summary>
    /// A row that ended says what it kept beside how it ended, in the line that named the file while it ran.
    /// The words stay whole when the line is shortened, as "and 7 more files" does.
    /// </summary>
    [Fact]
    public Task AFinishedRowSaysWhatItKeptBesideHowItEnded() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed, Kept("a.mkv", GiB), Kept("b.mkv", 2 * GiB));

        Assert.Equal("Transfer failed", row.CurrentItemText);
        Assert.Equal(" · 2 files can be continued (3 GB kept)", row.CurrentItemSuffix);
        Assert.Equal("Transfer failed · 2 files can be continued (3 GB kept)", row.CurrentItemLine);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.ForgetKept([@"E:\Backup"]);
        Assert.Equal("", row.CurrentItemSuffix);
        Assert.Contains(nameof(TransferOperationViewModel.CurrentItemSuffix), changed);
        Assert.Contains(nameof(TransferOperationViewModel.CurrentItemLine), changed);
    });

    /// <summary>While a task runs, the line names the file being copied and the count of the others.</summary>
    [Fact]
    public void ARunningRowDoesNotSayWhatAnEarlierPassKept()
    {
        var manager = new TransferManagerViewModel();
        var hold = new TaskCompletionSource<TransferOperationStatus>();
        var row = manager.Enqueue([@"D:\Films\a.mkv"], @"E:\Backup", move: false, (_, _) => hold.Task);

        row.NoteKept([Kept("a.mkv", GiB)]);

        Assert.Equal(TransferOperationStatus.Running, row.Status);
        Assert.Equal("", row.CurrentItemSuffix);
        hold.SetResult(TransferOperationStatus.Cancelled);
    }

    /// <summary>A pass that ran to its end transferred everything it was given: nothing of that is kept any more.</summary>
    [Fact]
    public Task APassThatFinishedForgetsWhatItTransferred() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(
            TransferOperationStatus.Failed,
            Kept("a.mkv", GiB),
            Kept("c.mkv", GiB, @"E:\Backup\Series"),
            Kept("other.mkv", GiB, @"E:\Elsewhere"));
        row.NoteLeft([new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv" }], [@"D:\Films\Series"]);

        row.NotePassDone(
        [
            new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv" },
            new() { Source = @"D:\Films\Series", Destination = @"E:\Backup\Series" },
        ]);

        Assert.Equal([@"E:\Elsewhere\other.mkv"], row.KeptFiles.Select(kept => kept.Destination));
        Assert.Empty(row.LeftFailed);
        Assert.Empty(row.LeftPending);
    });

    /// <summary>
    /// A pass that did not finish: what it was given and no longer names as kept is done or gone, what it kept
    /// is kept with what it has now, and what it left is remembered for Retry.
    /// </summary>
    [Fact]
    public Task APassThatStoppedNotesWhatItLeft() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(
            TransferOperationStatus.Failed,
            Kept("a.mkv", GiB),
            Kept("b.mkv", GiB),
            Kept("untouched.mkv", GiB));
        var outcome = new TransferBatchOutcome
        {
            Committed = [new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv" }],
            KeptFiles = [Kept("b.mkv", 2 * GiB), Kept("new.mkv", GiB)],
            Failed =
            [
                new() { Source = @"D:\Films\b.mkv", Destination = @"E:\Backup\b.mkv", Error = "in use" },
                new() { Source = @"D:\Films\stopped.mkv", Destination = @"E:\Backup\stopped.mkv", Kind = "cancelled" },
            ],
            Pending = [@"D:\Films\Series"],
        };

        // The pass was given a.mkv and b.mkv: a.mkv arrived.
        row.NotePassLeft([Item("a.mkv"), Item("b.mkv")], outcome);

        Assert.Equal(
            [(@"E:\Backup\untouched.mkv", GiB), (@"E:\Backup\b.mkv", 2 * GiB), (@"E:\Backup\new.mkv", GiB)],
            row.KeptFiles.Select(kept => (kept.Destination, kept.Bytes)));
        // A file the stop interrupted is not a failed file: it comes back with what was not started.
        Assert.Equal([@"D:\Films\b.mkv"], row.LeftFailed.Select(failure => failure.Source));
        Assert.Equal([@"D:\Films\Series"], row.LeftPending);

        // A first pass over a selection was given no exact items: nothing is forgotten on its word.
        row.NotePassLeft(null, new TransferBatchOutcome());
        Assert.Equal(3, row.KeptFiles.Count);
        Assert.Empty(row.LeftFailed);
    });

    /// <summary>
    /// A pass was given kept files and stopped before it reached some of them: the drive was full, or a
    /// source could not be opened. Those are on the drive as they were, and the pass does not name them. The
    /// row goes on knowing them: it says so, Cancel and Remove delete them, and Clear completed leaves the row.
    /// </summary>
    [Fact]
    public Task APassThatStoppedStillKnowsTheKeptFilesItNeverReached() => FakeUiThread.Run(async () =>
    {
        var (manager, row) = await EndedAsync(
            TransferOperationStatus.Failed,
            Kept("a.mkv", GiB),
            Kept("b.mkv", GiB),
            Kept("c.mkv", GiB));
        var outcome = new TransferBatchOutcome
        {
            Committed = [new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv" }],
            // b.mkv failed before the pass had taken its kept file up, and c.mkv was never started.
            Failed = [new() { Source = @"D:\Films\b.mkv", Destination = @"E:\Backup\b.mkv", Error = "The network path was not found" }],
            Pending = [@"D:\Films\c.mkv"],
        };

        row.NotePassLeft([Item("a.mkv"), Item("b.mkv"), Item("c.mkv")], outcome);

        Assert.Equal([@"E:\Backup\b.mkv", @"E:\Backup\c.mkv"], row.KeptFiles.Select(kept => kept.Destination));
        Assert.Equal("2 files can be continued (2 GB kept)", row.KeptText);
        manager.ClearCompleted();
        Assert.Same(row, Assert.Single(manager.Operations));
        Assert.True(manager.Remove(row, out var deleted));
        Assert.Equal([@"E:\Backup\b.mkv", @"E:\Backup\c.mkv"], deleted.Select(file => file.Destination));
    });

    /// <summary>
    /// A folder that a pass merged in part is reported with the files it put there. Only those are done: a kept
    /// file elsewhere in the folder, which the pass never reached, is still on the drive. Forgotten with the whole
    /// folder, it was left behind by Cancel and Remove, which delete what the row knows.
    /// </summary>
    [Fact]
    public Task AFolderMergedInPartForgetsOnlyTheFilesItFinished() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(
            TransferOperationStatus.Failed,
            Kept("a.mkv", GiB, @"E:\Backup\Films"),
            Kept("b.mkv", GiB, @"E:\Backup\Films\Later"));
        var outcome = new TransferBatchOutcome
        {
            Committed =
            [
                new()
                {
                    Source = @"D:\Films",
                    Destination = @"E:\Backup\Films",
                    Changes = new TransferChanges { Files = ["a.mkv"] },
                },
            ],
            Pending = [@"D:\Films"],
        };

        row.NotePassLeft(null, outcome);

        Assert.Equal([@"E:\Backup\Films\Later\b.mkv"], row.KeptFiles.Select(kept => kept.Destination));
    });

    /// <summary>
    /// The pass that stopped was one of exact items: files deep in folders, each with the destination and the
    /// answer it was given. What it never started goes where that pass was sending it. It used to go into the
    /// top of the destination under its bare name, with the answer forgotten.
    /// </summary>
    [Fact]
    public Task RetryKeepsTheDestinationsOfThePassThatStopped() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed);
        TransferItemRequest[] items =
        [
            new() { Source = @"D:\Films\Series\S1\e1.mkv", Destination = @"E:\Backup\Series\S1\e1.mkv", Action = "error" },
            new() { Source = @"D:\Films\Series\S1\e2.mkv", Destination = @"E:\Backup\Series\S1\e2.mkv", Action = "replace" },
        ];
        var outcome = new TransferBatchOutcome
        {
            Failed = [new() { Source = items[0].Source, Destination = items[0].Destination, Error = "There is not enough space on the disk" }],
            Pending = [items[1].Source],
        };

        row.NotePassLeft(items, outcome);
        var retry = TransferKeptFiles.RetryItems(row, row.LeftFailed, row.LeftPending);

        Assert.Equal(
            [
                (@"D:\Films\Series\S1\e1.mkv", @"E:\Backup\Series\S1\e1.mkv", "error"),
                (@"D:\Films\Series\S1\e2.mkv", @"E:\Backup\Series\S1\e2.mkv", "replace"),
            ],
            retry!.Select(item => (item.Source, item.Destination, item.Action)));

        // A pass that ran to its end leaves no items to go by.
        row.NotePassDone([]);
        Assert.Null(row.LeftItems);
    });

    /// <summary>
    /// Remove deletes what the row kept. The button says so where it is seen, in its tooltip, and not only in
    /// the name a screen reader reads.
    /// </summary>
    [Fact]
    public Task TheRemoveTooltipSaysWhatIsDeleted() => FakeUiThread.Run(async () =>
    {
        var (_, row) = await EndedAsync(TransferOperationStatus.Failed, Kept("a.mkv", GiB), Kept("b.mkv", 2 * GiB));
        var (_, plain) = await EndedAsync(TransferOperationStatus.Failed);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal("Remove this transfer from the list and delete the 2 files it kept (3 GB)", row.RemoveTip);
        Assert.Equal("Remove this finished transfer from the list", plain.RemoveTip);

        row.ForgetKept([@"E:\Backup\b.mkv"]);
        Assert.Equal("Remove this transfer from the list and delete the file it kept (1 GB)", row.RemoveTip);
        Assert.Contains(nameof(TransferOperationViewModel.RemoveTip), changed);

        var xaml = App("TransferProgressWindow.xaml");
        Assert.Contains("ToolTipService.ToolTip=\"{Binding RemoveTip}\"", xaml);
        Assert.DoesNotContain("ToolTipService.ToolTip=\"Remove this finished transfer from the list\"", xaml);
    });

    [Fact]
    public void TheQuestionSaysWhichFailedFilesCanBeContinued()
    {
        TransferFailure[] errors =
        [
            new() { Source = @"D:\Films\a.mkv", Destination = @"E:\Backup\a.mkv" },
            new() { Source = @"D:\Films\b.mkv", Destination = @"E:\Backup\b.mkv" },
            new() { Source = @"D:\Films\small.txt", Destination = @"E:\Backup\small.txt" },
        ];
        TransferKept[] kept = [Kept("a.mkv", GiB), Kept("b.mkv", 2 * GiB), Kept("not-in-the-question.mkv", GiB)];

        Assert.True(TransferKeptFiles.IsKept(errors[0], kept));
        Assert.False(TransferKeptFiles.IsKept(errors[2], kept));
        Assert.Equal(
            "2 of these files can be continued (3 GB kept). Retry goes on where they stopped, Skip keeps them for "
            + "later, and Cancel deletes them.",
            TransferKeptFiles.PromptLine(errors, kept));
        Assert.Equal(
            "1 of these files can be continued (1 GB kept). Retry goes on where it stopped, Skip keeps it for "
            + "later, and Cancel deletes it.",
            TransferKeptFiles.PromptLine(errors, [kept[0]]));
        Assert.Equal(
            "This file can be continued (1 GB kept). Retry goes on where it stopped, Skip keeps it for later, and "
            + "Cancel deletes it.",
            TransferKeptFiles.PromptLine([errors[0]], kept));
        Assert.Null(TransferKeptFiles.PromptLine(errors, []));
        Assert.Null(TransferKeptFiles.PromptLine([errors[2]], kept));
    }

    /// <summary>
    /// While SumaFile closes, every task ends as cancelled, and a cancelled task deletes what it kept. Closing
    /// keeps it: nothing is deleted once the app said it is closing.
    /// </summary>
    [Fact]
    public async Task AfterStopOnCloseNothingIsDeleted()
    {
        var service = new FileOperationService(new ConfigurableIpc());
        service.StopTransfersOnClose();

        // A request would throw: this double answers none.
        var result = await service.DiscardKeptFilesAsync([Kept("a.mkv", 1024)], CancellationToken.None);

        Assert.Equal(0, result.Files);
    }

    /// <summary>
    /// A task ends as cancelled when the user cancels it, and also when the queue is reset: SumaFile is
    /// closing, or its file service went away. Only the first is the user's word, and only that deletes what
    /// the task kept.
    /// </summary>
    [Fact]
    public Task ARowThatEndedWithTheQueueSaysSo() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        TransferOperationRunner untilCancelled = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            return TransferOperationStatus.Cancelled;
        };
        var cancelled = manager.Enqueue([@"D:\a"], @"E:\one", move: false, untilCancelled);
        manager.Cancel(cancelled);
        Assert.Equal(TransferOperationStatus.Cancelled, await cancelled.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(cancelled.EndedByReset);

        var running = manager.Enqueue([@"D:\b"], @"E:\two", move: false, untilCancelled);
        var queued = manager.Enqueue([@"D:\c"], @"E:\two", move: false, untilCancelled);
        Assert.Equal(TransferOperationStatus.Running, running.Status);
        Assert.Equal(TransferOperationStatus.Queued, queued.Status);

        manager.Reset();

        Assert.Equal(TransferOperationStatus.Cancelled, await queued.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(TransferOperationStatus.Cancelled, await running.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(queued.EndedByReset);
        Assert.True(running.EndedByReset);
    });

    private static InterruptedTransfers AtStart(params ResumableTransfer[] transfers) => new() { Resumable = transfers };

    private static ResumableTransfer Transfer(string destination, bool ended, int kept, ulong bytes, bool move = false) => new()
    {
        Operation = move ? "move" : "copy",
        Destination = destination,
        Items = ended ? [] : [new() { Source = @"D:\Films", Destination = $@"{destination}\Films" }],
        KeptFiles = Enumerable.Range(0, kept)
            .Select(index => new TransferKept
            {
                Source = $@"D:\Films\{index}.mkv",
                Destination = $@"{destination}\{index}.mkv",
                Bytes = bytes / (ulong)kept,
            })
            .ToArray(),
        KeptBytes = bytes,
        Ended = ended,
    };

    [Fact]
    public void TheMessageAtStartNamesKeptFilesAndTheirLimit()
    {
        Assert.Equal(
            @"The copy into E:\Backup left 2 files that can be continued (3 GB kept). Kept files are deleted after 7 days.",
            InterruptedTransfersText.Message(AtStart(Transfer(@"E:\Backup", ended: true, kept: 2, 3 * GiB))));
        Assert.Equal(
            @"The move into E:\Backup was cut short and can be continued: 1 file goes on where it stopped (1 GB kept). "
            + "Kept files are deleted after 7 days.",
            InterruptedTransfersText.Message(AtStart(Transfer(@"E:\Backup", ended: false, kept: 1, GiB, move: true))));
        // Without kept files the message is the one it was.
        Assert.Equal(
            @"The copy into E:\Backup was cut short and can be continued.",
            InterruptedTransfersText.Message(AtStart(Transfer(@"E:\Backup", ended: false, kept: 0, 0))));
    }

    [Fact]
    public void SeveralTransfersAtStartAddUpWhatTheyKept()
    {
        var text = InterruptedTransfersText.Message(AtStart(
            Transfer(@"E:\Backup", ended: true, kept: 2, 3 * GiB),
            Transfer(@"F:\Other", ended: false, kept: 1, GiB)));

        Assert.Equal(
            @"2 transfers can be continued (into E:\Backup, F:\Other): 3 files go on where they stopped (4 GB kept). "
            + "Kept files are deleted after 7 days.",
            text);
    }

    [Fact]
    public void AnEndedTransferIsContinuedForItsKeptFilesOnly()
    {
        var result = AtStart(
            Transfer(@"E:\Backup", ended: true, kept: 2, 3 * GiB),
            Transfer(@"F:\Other", ended: false, kept: 1, GiB));

        var plans = InterruptedTransfersText.Continuations(result);

        Assert.Equal(2, plans.Count);
        Assert.Equal(
            [(@"D:\Films\0.mkv", @"E:\Backup\0.mkv", "error"), (@"D:\Films\1.mkv", @"E:\Backup\1.mkv", "error")],
            plans[0].Items.Select(item => (item.Source, item.Destination, item.Action)));
        Assert.Equal([@"D:\Films\0.mkv", @"D:\Films\1.mkv"], plans[0].Sources);
        Assert.True(plans[0].Ended);
        // What a row that continues the transfer starts out knowing it has on the drive.
        Assert.Equal(
            [(@"E:\Backup\0.mkv", 3 * GiB / 2), (@"E:\Backup\1.mkv", 3 * GiB / 2)],
            plans[0].Kept.Select(kept => (kept.Destination, kept.Bytes)));
        Assert.Equal([@"F:\Other\0.mkv"], plans[1].Kept.Select(kept => kept.Destination));
        // One that was cut short goes over what was selected, and takes its kept file over on the way.
        Assert.Equal([(@"D:\Films", @"F:\Other\Films")], plans[1].Items.Select(item => (item.Source, item.Destination)));
        Assert.True(InterruptedTransfersText.CanContinue(result));
    }

    [Fact]
    public void DeleteKeptFilesNamesEveryKeptDestination()
    {
        var result = AtStart(
            Transfer(@"E:\Backup", ended: true, kept: 2, 3 * GiB),
            Transfer(@"F:\Other", ended: false, kept: 1, GiB),
            Transfer(@"G:\None", ended: false, kept: 0, 0));

        Assert.Equal(
            [@"E:\Backup\0.mkv", @"E:\Backup\1.mkv", @"F:\Other\0.mkv"],
            InterruptedTransfersText.KeptDestinations(result));
        Assert.Empty(InterruptedTransfersText.KeptDestinations(AtStart(Transfer(@"G:\None", ended: false, kept: 0, 0))));
    }

    /// <summary>
    /// "Delete kept files" deletes the kept files and nothing else. A transfer in the same message that was cut
    /// short is still offered, over what was selected. One that was offered for its kept files alone has
    /// nothing left to continue.
    /// </summary>
    [Fact]
    public void DeletingTheKeptFilesLeavesTheTransfersThatWereCutShort()
    {
        var plans = InterruptedTransfersText.Continuations(AtStart(
            Transfer(@"E:\Backup", ended: true, kept: 2, 3 * GiB),
            Transfer(@"F:\Other", ended: false, kept: 1, GiB, move: true),
            Transfer(@"G:\None", ended: false, kept: 0, 0)));

        var left = InterruptedTransfersText.WithoutKeptFiles(plans);

        Assert.Equal([@"F:\Other", @"G:\None"], left.Select(plan => plan.Destination));
        Assert.All(left, plan =>
        {
            Assert.Empty(plan.Kept);
            Assert.False(plan.Ended);
        });
        // Over what was selected, as before: the file that had been kept is copied from its first byte.
        Assert.Equal(
            [(@"D:\Films", @"F:\Other\Films", "error")],
            left[0].Items.Select(item => (item.Source, item.Destination, item.Action)));
        Assert.True(left[0].Move);
        Assert.Equal(
            @"2 transfers were cut short and can be continued (into F:\Other, G:\None).",
            InterruptedTransfersText.ContinueMessage(left));
        Assert.Equal(
            @"The move into F:\Other was cut short and can be continued.",
            InterruptedTransfersText.ContinueMessage([left[0]]));
        Assert.Empty(InterruptedTransfersText.WithoutKeptFiles([plans[0]]));
        Assert.Null(InterruptedTransfersText.ContinueMessage([]));
    }

    /// <summary>
    /// The message at start says the same of the transfers it offers as the message that is left when their
    /// kept files were deleted says of what remains: one wording, made in one place.
    /// </summary>
    [Fact]
    public void TheMessageAtStartAndTheOneAfterDeletingSayTheSameOfATransfer()
    {
        var result = AtStart(Transfer(@"G:\None", ended: false, kept: 0, 0));

        Assert.Equal(
            InterruptedTransfersText.Message(result),
            InterruptedTransfersText.ContinueMessage(InterruptedTransfersText.Continuations(result)));
    }

    [Fact]
    public void DeleteKeptFilesLeavesTheOfferOfWhatWasCutShort()
    {
        var code = App("MainWindow.Transfer.cs");
        var offer = UiAuditSprint3Tests.Slice(code, "private void ShowContinueOffer(", "\n    }\n");
        var delete = offer[offer.IndexOf("delete.Click += ", StringComparison.Ordinal)..];

        Assert.Contains("if (_continueOffer.Use() is not { } continuations)", delete);
        Assert.Contains("ReviewRecoveryAsync(offer, discard: true)", delete);
        Assert.Contains("var settled = await DiscardKeptFilesAsync(transfer.Kept);", delete);
        // What was only cut short stays on offer, with a message that no longer speaks of kept files.
        Assert.Contains("var left = settled ? RecoveryReview.Remaining(continuations, transfer, discard: true) : continuations;", delete);
        Assert.Contains("InterruptedTransfersText.ContinueMessage(left)", delete);
        Assert.Contains("ShowContinueOffer(_continueOffer.Offer(", delete);
        // The bar is closed only when nothing is left to offer.
        Assert.True(
            delete.IndexOf("MessageBar.IsOpen = false;", StringComparison.Ordinal)
            < delete.IndexOf("ShowContinueOffer(_continueOffer.Offer(", StringComparison.Ordinal));
        Assert.Contains("if (left.Count == 0", delete);
    }

    // The window itself is WinUI code, which runs in the Windows UI smoke. These read its source: the row has
    // the button, the main window answers it, and the two ends of a task (Skip and Cancel) do what the
    // question says they do.

    // With "\n" line ends whatever the checkout has: Windows checks the files out with "\r\n", and the anchors
    // these tests cut the source at are written with "\n".
    private static string App(string file) => UiAuditSprint3Tests.Read(file).ReplaceLineEndings("\n");

    [Fact]
    public void TheRowHasARetryButtonBoundToCanRetry()
    {
        var xaml = App("TransferProgressWindow.xaml");
        var retry = UiAuditSprint3Tests.Slice(xaml, "Click=\"OnRetryOperationClicked\"", "</Button>");
        var button = xaml[xaml.LastIndexOf("<Button", xaml.IndexOf("Click=\"OnRetryOperationClicked\"", StringComparison.Ordinal), StringComparison.Ordinal)..];

        Assert.Contains("AutomationProperties.Name=\"{Binding RetryLabel}\"", button[..button.IndexOf("</Button>", StringComparison.Ordinal)]);
        Assert.Contains("IsEnabled=\"{Binding CanRetry}\"", retry);
        Assert.Contains("Tag=\"{Binding}\"", retry);
        Assert.Contains("<TextBlock Text=\"{Binding RetryText}\" />", retry);
        Assert.Contains("ToolTipService.ToolTip=\"{Binding RetryTip}\"", retry);
        Assert.DoesNotContain("ReviewHoldLabel", xaml);
        // Between Cancel and Remove: a row is tabbed in the order it reads.
        var cancel = xaml.IndexOf("Click=\"OnCancelOperationClicked\"", StringComparison.Ordinal);
        var remove = xaml.IndexOf("Click=\"OnRemoveOperationClicked\"", StringComparison.Ordinal);
        var at = xaml.IndexOf("Click=\"OnRetryOperationClicked\"", StringComparison.Ordinal);
        Assert.True(cancel < at && at < remove);

        var code = App("TransferProgressWindow.xaml.cs");
        Assert.Contains("public event Action<TransferOperationViewModel>? RetryRequested;", code);
        Assert.Contains("RetryRequested?.Invoke(operation);", code);
    }

    [Fact]
    public void TheMainWindowWiresRetryAndRemove()
    {
        var code = App("MainWindow.FileOperations.cs");

        Assert.Contains("window.RetryRequested += OnTransferRetryRequested;", code);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(code, "window\\.RetryRequested -= OnTransferRetryRequested;").Count);
        var retry = UiAuditSprint3Tests.Slice(code, "private void OnTransferRetryRequested(", "\n    }\n");
        Assert.Contains("TransferKeptFiles.RetryItems(operation, operation.LeftFailed, operation.LeftPending)", retry);
        Assert.Contains("operation.FailedRetryItems ?? TransferKeptFiles.RetryItems", retry);
        Assert.Contains("operation.RetireFailedRetry();", retry);
        Assert.Contains("targets.Contains(file.Destination)", retry);
        Assert.Contains("else if (!_transfer.Remove(operation)) return;", retry);
        Assert.DoesNotContain("DiscardKeptFilesAsync", retry);
        Assert.Contains("operation.KeptFiles", retry);

        var remove = UiAuditSprint3Tests.Slice(code, "private void OnTransferRemoveRequested(", "\n    }\n");
        Assert.Contains("_transfer?.Remove(operation, out var kept) == true", remove);
        Assert.Contains("DiscardKeptFilesAsync(kept)", remove);
    }

    [Fact]
    public void TheQuestionSaysWhichFilesCanBeContinued()
    {
        var prompt = UiAuditSprint3Tests.Slice(App("WinUiTransferPrompts.cs"), "public async Task<TransferRetryChoice> PromptRetryFailedTransfersAsync(", "\n    }\n");
        Assert.Contains("TransferKeptFiles.IsKept(failure, kept)", prompt);
        Assert.Contains("TransferKeptFiles.PromptLine(errors, kept)", prompt);
    }

    /// <summary>
    /// Skip lets the failed files go and ends the task with what it kept still on the row, which then offers
    /// Retry. Cancel ends the task as cancelled, and a cancelled task's kept files are deleted: in one place,
    /// for a task that ran and for one that was cancelled while it waited in the queue.
    /// </summary>
    [Fact]
    public void SkipKeepsAndCancelDiscards()
    {
        var code = App("MainWindow.Transfer.cs");
        var start = UiAuditSprint3Tests.Slice(code, "private async Task<TransferRunStatus> TransferWithConflictAsync(", "\n    }\n");

        Assert.Contains("operation.NoteKept(kept);", start);
        var ended = start[start.IndexOf("var status = await operation.CompletionTask;", StringComparison.Ordinal)..];
        // Not when the queue was reset: closing, and a file service that went away, keep what was kept.
        Assert.Contains("if (status == TransferOperationStatus.Cancelled && !operation.EndedByReset)", ended);
        Assert.Contains("await DiscardKeptFilesOfAsync(operation);", ended);
        // Nothing else deletes kept files when a task ends.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(code, "DiscardKeptFilesOfAsync\\(operation\\)"));
    }

    [Fact]
    public void TheMessageAtStartHasContinueAndDeleteKeptFiles()
    {
        var code = App("MainWindow.Transfer.cs");
        var offer = UiAuditSprint3Tests.Slice(code, "private void ShowContinueOffer(", "\n    }\n");

        Assert.Contains("new Button { Content = \"Continue\" }", offer);
        Assert.Contains("new Button { Content = \"Delete kept files\" }", offer);
        Assert.Contains("MessageBar.Content = ", offer);
        // The row that continues a transfer starts out with what the transfer kept.
        Assert.Contains("TransferWithConflictAsync(transfer.Sources, transfer.Destination, transfer.Move, transfer.Items, transfer.Kept)", offer);
        // The second button goes when the message is another one, as the first does.
        var hooked = UiAuditSprint3Tests.Slice(code, "MessageBar.RegisterPropertyChangedCallback(InfoBar.MessageProperty", "});");
        Assert.Contains("MessageBar.ActionButton = null;", hooked);
        Assert.Contains("MessageBar.Content = null;", hooked);
    }

    [Fact]
    public void ClosingStopsTransfersInsteadOfCancellingThem()
    {
        var closed = UiAuditSprint3Tests.Slice(App("MainWindow.xaml.cs"), "private async void OnClosed(", "ClosePluginWindows();");

        var stop = closed.IndexOf("StopTransfersOnClose();", StringComparison.Ordinal);
        var reset = closed.IndexOf("_transfer?.Reset();", StringComparison.Ordinal);
        Assert.True(stop > 0 && stop < reset, "Stopped before the rows are cancelled, which cancels their tokens.");
    }
}
