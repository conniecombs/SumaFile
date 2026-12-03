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
        new() { Source = $@"D:\Films\{name}", Destination = $@"{folder}\{name}", Bytes = bytes };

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
        Assert.Equal([@"E:\Backup\a.mkv", @"E:\Backup\b.mkv"], kept);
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

        var call = service.DiscardKeptFilesAsync([@"E:\Backup\a.mkv"], CancellationToken.None);
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, new { files = 1, bytes = 1024 });
        var result = await call;

        Assert.Equal("discard_kept_files", request.Method);
        var destinations = Assert.IsType<JsonElement>(request.Params).GetProperty("destinations");
        Assert.Equal([@"E:\Backup\a.mkv"], destinations.EnumerateArray().Select(path => path.GetString()));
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

    private static InterruptedTransfers AtStart(params ResumableTransfer[] transfers) => new() { Resumable = transfers };

    private static ResumableTransfer Transfer(string destination, bool ended, int kept, ulong bytes, bool move = false) => new()
    {
        Operation = move ? "move" : "copy",
        Destination = destination,
        Items = ended ? [] : [new() { Source = @"D:\Films", Destination = $@"{destination}\Films" }],
        KeptFiles = Enumerable.Range(0, kept)
            .Select(index => new TransferItemRequest { Source = $@"D:\Films\{index}.mkv", Destination = $@"{destination}\{index}.mkv" })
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
}
