using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    private sealed class ReceiptTransport(CopyTransport inner, Func<int, TransferResult[], TransferResult[]> finish) : ISyncTransport
    {
        public void Checkpoint(SyncCheckpoint step) => inner.Checkpoint(step);

        public async Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root,
            SyncControl control, IProgress<ProgressUpdate>? progress, CancellationToken token)
        {
            var receipts = await inner.CopyAsync(files, root, control, progress, token);
            return finish(inner.Copies, receipts.ToArray());
        }

        public Task<string?> RecycleAsync(string path) => throw new NotSupportedException();
    }

    private async Task<SyncPlan> TwoEditsAsync(bool compareContents = true, string name = "notes.txt")
    {
        Write(Left(name), "left");
        Write(Right(name), "right");
        var plan = await Preview(_pair with { CompareContents = compareContents });
        await plan.DecideAsync(Assert.Single(await plan.PageAsync()).Id, SyncAction.KeepBoth);
        return plan;
    }

    private void AssertOnlyOriginals()
    {
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Equal("right", File.ReadAllText(Right("notes.txt")));
        Assert.Single(Directory.GetFiles(_pair.Left));
        Assert.Single(Directory.GetFiles(_pair.Right));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task KeepBothCancellationLeavesNoPublishedCopyOrTemporaryFile(int cancelAfter, bool contents)
    {
        using var plan = await TwoEditsAsync(contents);
        using var stop = new CancellationTokenSource();
        _copies.After = () => { if (_copies.Copies == cancelAfter) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.ExecuteAsync(_copies, Approved, new(), token: stop.Token));
        AssertOnlyOriginals();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task KeepBothFailureHonorsTheLastReceiptOnEitherSide(int failAt, bool cancel)
    {
        using var plan = await TwoEditsAsync();
        var transport = new ReceiptTransport(_copies, (count, receipts) =>
        {
            if (count != failAt) return receipts;
            if (cancel) throw new TransferCanceledException("late", receipts, [], default);
            throw new TransferOperationException("Failed after writing", new() { Committed = receipts }, new IOException());
        });
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.ExecuteAsync(transport, Approved, new()));
        else
            Assert.Equal(1, (await plan.ExecuteAsync(transport, Approved, new())).Failed);
        AssertOnlyOriginals();
    }

    [Fact]
    public async Task KeepBothDoesNotPublishUntilTheSecondCopyIsVerified()
    {
        using var plan = await TwoEditsAsync();
        var visible = new List<string>();
        _copies.After = () =>
        {
            visible.AddRange(Directory.GetFiles(_pair.Left, "*conflict*"));
            visible.AddRange(Directory.GetFiles(_pair.Right, "*conflict*"));
        };
        var result = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, result.Completed);
        Assert.Empty(visible);
        var conflict = Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"));
        Assert.Equal("right", File.ReadAllText(conflict));
        Assert.Equal("right", File.ReadAllText(Right(Path.GetFileName(conflict))));
        Assert.Equal("left", File.ReadAllText(Right("notes.txt")));
    }

    [Fact]
    public async Task ACancelledRetirementCleansTheWholeBatchAndDropsTheUnusedVersionReceipt()
    {
        foreach (var name in new[] { "A", "B", "C" })
        {
            Write(Left(name), "photo");
            Write(Right(name), "old");
        }
        using var stop = new CancellationTokenSource();
        var pair = StrongPair with { Mode = SyncMode.MirrorToRight };
        _copies.OnCheckpoint = step => { if (step == SyncCheckpoint.BeforeRetire) stop.Cancel(); };
        using (var plan = await Preview(pair))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                plan.ExecuteAsync(_copies, Approved, new(), token: stop.Token));

        Assert.Equal(3, _copies.Copies);
        foreach (var name in new[] { "A", "B", "C" })
            Assert.Equal("old", File.ReadAllText(Right(name)));
        Assert.Empty(Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp"));
        Assert.Empty(await SyncPlan.VersionsAsync(pair, profile: _root));
    }

    [Fact]
    public async Task ServiceCancellationWithCommittedStagesCannotReplaceAnOriginal()
    {
        Write(Left("notes.txt"), "left");
        Write(Right("notes.txt"), "right");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        var transport = new ReceiptTransport(_copies, (_, receipts) =>
            throw new TransferCanceledException("stop", receipts, [], default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.ExecuteAsync(transport, Approved, new()));
        AssertOnlyOriginals();
    }

    [Theory]
    [InlineData("missing-revision")]
    [InlineData("omitted-streams")]
    [InlineData("duplicate")]
    public async Task AnIncompleteOrAmbiguousReceiptCannotAuthorizePermanentReplacement(string kind)
    {
        Write(Left("notes.txt"), "left");
        Write(Right("notes.txt"), "right");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight, Permanent = true });
        var transport = new ReceiptTransport(_copies, (_, receipts) =>
        {
            var receipt = Assert.Single(receipts);
            if (kind == "missing-revision") receipt.Revision = null;
            if (kind == "omitted-streams") receipt.StreamsOmitted = true;
            return kind == "duplicate" ? [receipt, receipt] : receipts;
        });
        var result = await plan.ExecuteAsync(transport, Approved with { AllowPermanent = true }, new());
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Completed);
        Assert.Equal("right", File.ReadAllText(Right("notes.txt")));
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
    }

    [Fact]
    public async Task KeepBothAllowsAFullLengthWindowsFilenameAndPreservesItsExtension()
    {
        var name = new string('x', 251) + ".txt";
        using var plan = await TwoEditsAsync(name: name);
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(0, report.Failed);
        var other = Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*.txt"));
        Assert.True(Path.GetFileName(other).Length <= 255);
        Assert.Equal("right", File.ReadAllText(other));
        Assert.Equal("right", File.ReadAllText(Right(Path.GetFileName(other))));
        Assert.Equal("left", File.ReadAllText(Right(name)));
    }
}
