using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAfterKeepBothRenameNeverRollsBackOrDeletesByPath(bool second)
    {
        using var plan = await TwoEditsAsync();
        _copies.OnCheckpoint = point =>
        {
            if (point == (second ? SyncCheckpoint.ConflictRenamed : SyncCheckpoint.ConflictCopyPublished))
                throw new IOException("Network disconnected", new System.ComponentModel.Win32Exception(64));
        };
        var hold = await Assert.ThrowsAsync<SyncTransferHold>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.Equal(second ? _pair.Right : _pair.Left, hold.Destination);
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Equal("right", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"))));
        Assert.Equal("left", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp"))));
        var original = second ? Assert.Single(Directory.GetFiles(_pair.Right, "*conflict*")) : Right("notes.txt");
        Assert.Equal("right", File.ReadAllText(original));
    }

    [Fact]
    public async Task DisconnectDuringRetirementLeavesTheSavedVersionAndPrivateCopyIntact()
    {
        Write(Left("photo"), "source");
        Write(Right("photo"), "old");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        _copies.OnCheckpoint = point =>
        {
            if (point == SyncCheckpoint.MovedToVersions)
                throw new IOException("I/O error", unchecked((int)0x8007045d));
        };
        var hold = await Assert.ThrowsAsync<SyncTransferHold>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.Equal(_pair.Right, hold.Destination);
        Assert.Equal("source", File.ReadAllText(Left("photo")));
        Assert.False(File.Exists(Right("photo")));
        Assert.Equal("old", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Right, "photo", SearchOption.AllDirectories))));
        Assert.Equal("source", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncertainBatchRetainsStagesAndStopsBeforeReplacementOrNextBatch(bool pipeLost)
    {
        for (var i = 0; i < 130; i++)
        {
            Write(Left($"file-{i}"), "source");
            Write(Right($"file-{i}"), "original");
        }
        Write(Right("unrelated"), "keep");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        var transport = new ReceiptTransport(_copies, (_, receipts) =>
        {
            if (pipeLost) throw IpcException.Transport("Pipe disconnected.");
            throw new TransferOperationException("Interrupted", new()
            {
                Committed = receipts[..^1],
                Failed = [new() { Kind = "uncertain" }],
            }, new IOException());
        });
        var hold = await Assert.ThrowsAsync<SyncTransferHold>(() => plan.ExecuteAsync(transport, Approved, new()));
        Assert.Equal(_pair.Right, hold.Destination);
        Assert.Equal(128, _copies.Copies);
        Assert.Equal(_copies.Copies, hold.Items.Length);
        Assert.Equal(_copies.Copies, Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp").Length);
        Assert.All(hold.Items, item => Assert.Equal("original", File.ReadAllText(item.Destination)));
        Assert.Equal("keep", File.ReadAllText(Right("unrelated")));
        Assert.Equal(SyncRunStatus.Failed, plan.Results?.Status);
        Assert.True(plan.Results?.Totals is { Completed: 0, Versioned: 0, Recycled: 0, Permanent: 0 });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LostKeepBothReplyRetainsBothSidesAndNamesTheAffectedDestination(int failAt)
    {
        using var plan = await TwoEditsAsync();
        var transport = new ReceiptTransport(_copies, (count, receipts) => count == failAt
            ? throw new IpcException(Protocol.ErrApplication, "UNCERTAIN_DESTINATION: inspect the destination")
            : receipts);
        var hold = await Assert.ThrowsAsync<SyncTransferHold>(() => plan.ExecuteAsync(transport, Approved, new()));
        Assert.Equal(failAt == 1 ? _pair.Left : _pair.Right, hold.Destination);
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Equal("right", File.ReadAllText(Right("notes.txt")));
        Assert.Single(Directory.GetFiles(_pair.Left, ".sumafile-sync-*.tmp"));
        Assert.Equal(failAt - 1, Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp").Length);
        Assert.Empty(Directory.GetFiles(_pair.Left, "*conflict*"));
        Assert.Empty(Directory.GetFiles(_pair.Right, "*conflict*"));
    }

    [Fact]
    public Task LostSyncReplySavesReviewOnlyAndRequiresFreshComparison() => FakeUiThread.Run(async () =>
    {
        Write(Left("file"), "original");
        var store = new TransferQueueStore(_root);
        var ipc = new ConfigurableIpc
        {
            ReviewTransferHoldHandler = (_, _, _) => Task.FromResult(""),
            CopyItemsWithProgressHandler = (_, _, _, _) => throw IpcException.Transport("Disconnected."),
        };
        var service = new FileOperationService(ipc);
        var manager = new TransferManagerViewModel();
        using var plan = await Preview();
        var control = new SyncControl { ReviewStore = store };
        var row = manager.EnqueueSync(plan, control, async (_, token) =>
        {
            await plan.RunAsync(service, Approved, control, token: token);
            return TransferOperationStatus.Completed;
        });
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(row.CanReviewHold, row.ErrorMessage);
        Assert.False(row.CanRetry);
        Assert.False(row.CanRemove);
        Assert.Equal(_pair.Right, row.ReviewDestination);
        var saved = Assert.Single(new TransferQueueStore(_root).Available());
        Assert.Equal(SavedTransferState.SyncReview, saved.State);
        Assert.Equal(saved, row.SavedRetry);
        using (var ticket = store.Claim(saved.Id, saved))
        {
            Assert.Equal(Right("file"), Assert.Single(ticket.ReadItems()).Destination);
            Assert.Throws<IOException>(() => ticket.ReadResumeItems());
            Assert.Throws<IOException>(() => ticket.Mark(SavedTransferState.Running));
            Assert.Throws<IOException>(ticket.Forget);
            await Assert.ThrowsAsync<IOException>(() =>
                SyncTransferHold.CheckRootsAsync(_pair, store, service.ReviewTransferHoldAsync, default));
            ticket.FinishReview();
        }
        Assert.Empty(store.Available());
        Assert.Single(ipc.ItemRetries);
        Assert.False(File.Exists(Right("file")));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SyncCanReviewAPreexistingServiceHoldWithoutASavedJob(bool left) => FakeUiThread.Run(async () =>
    {
        Write(Left("file"));
        var destination = left ? _pair.Left : _pair.Right;
        var marker = "first";
        var store = new TransferQueueStore(_root);
        var ipc = new ConfigurableIpc
        {
            ReviewTransferHoldHandler = (path, expected, _) =>
            {
                if (path != destination) return Task.FromResult("");
                if (marker == expected) marker = "";
                return Task.FromResult(marker);
            },
        };
        var service = new FileOperationService(ipc);
        using var plan = await Preview();
        var manager = new TransferManagerViewModel();
        var control = new SyncControl { ReviewStore = store };
        var row = manager.EnqueueSync(plan, control, async (_, token) =>
        {
            await plan.RunAsync(service, Approved, control, token: token);
            return TransferOperationStatus.Completed;
        });
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(row.CanReviewHold, row.ErrorMessage);
        Assert.False(row.HasReviewItems);
        Assert.Equal(destination, row.ReviewDestination);
        Assert.Empty(store.Available());
        Assert.Equal("first", marker);
        Assert.True(await TransferHoldReview.ConfirmAsync(row.ReviewDestination,
            service.ReviewTransferHoldAsync, () => Task.FromResult(true)));
        Assert.Empty(marker);
        Assert.Empty(ipc.ItemRetries);
        Assert.False(File.Exists(Right("file")));
    });
}
