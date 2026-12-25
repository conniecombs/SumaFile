using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyMonitorTests
{
    private const string Id = "a123456789abcdef0123456789abcdef";
    private static readonly LocalCopySnapshot Accepted = new()
    {
        OperationId = Id, Epoch = "service", State = "accepted", HighWater = 1,
        ReceiptCount = 0, Receipt = null, Acknowledged = false,
    };
    private static readonly LocalCopyProgress Active = new()
    {
        OperationId = Id, Epoch = "service", Active = true, Sample = 3, BytesTransferred = 40, TotalBytes = 100,
    };
    private static readonly LocalCopyProgress Inactive = Active with
    {
        Active = false, Sample = 0, BytesTransferred = 0, TotalBytes = 0,
    };

    [Fact]
    public void ProgressCannotAcceptAProposalOrFinishAnAcceptedCopy()
    {
        var monitor = new LocalCopyMonitor(Guid.Parse(Id));
        var proposed = Accepted with { HighWater = 0, State = "proposed" };
        monitor.ApplySnapshot(proposed);
        Assert.False(monitor.ApplyProgress(Active));
        Assert.Null(monitor.Progress);
        Assert.Equal(proposed, monitor.Snapshot);

        monitor.ApplySnapshot(Accepted);
        Assert.True(monitor.ApplyProgress(Active));
        Assert.False(monitor.ApplyProgress(Active));
        Assert.False(monitor.ApplyProgress(Active with { Sample = 1, BytesTransferred = 0 }));
        Assert.Equal(Active, monitor.Progress);
        Assert.True(monitor.ApplyProgress(Active with { Sample = 9, BytesTransferred = 100 }));
        Assert.Equal(100, monitor.Progress?.BytesTransferred);
        Assert.Equal(Accepted, monitor.Snapshot);
    }

    [Fact]
    public void InactivityRequestsReconciliationWithoutAssumingAnOutcome()
    {
        var monitor = new LocalCopyMonitor(Guid.Parse(Id));
        monitor.ApplySnapshot(Accepted);
        Assert.True(monitor.ApplyProgress(Active));
        Assert.False(monitor.ApplyProgress(Inactive));
        Assert.Null(monitor.Progress);
        Assert.Equal(Accepted, monitor.Snapshot);
        monitor.ApplySnapshot(Accepted);
        Assert.False(monitor.ApplyProgress(Active));
        Assert.Null(monitor.Progress);
        Assert.True(monitor.ApplyProgress(Active with { Sample = 5 }));
    }

    [Fact]
    public void InvalidSamplesCannotReplaceTheLastObservation()
    {
        var monitor = new LocalCopyMonitor(Guid.Parse(Id));
        Assert.Throws<InvalidDataException>(() => monitor.ApplyProgress(Active));
        monitor.ApplySnapshot(Accepted);
        Assert.True(monitor.ApplyProgress(Active));
        LocalCopyProgress[] invalid =
        [
            Active with { Epoch = "other" }, Inactive with { OperationId = Guid.NewGuid().ToString("N") },
            Active with { Sample = 0 }, Active with { BytesTransferred = -1 },
            Active with { BytesTransferred = 101 }, Active with { Sample = 4, BytesTransferred = 39 },
            Active with { Sample = 4, TotalBytes = 200 }, Inactive with { Sample = 1 },
            Inactive with { BytesTransferred = 1 }, Inactive with { TotalBytes = 1 },
        ];
        foreach (var sample in invalid)
            Assert.Throws<InvalidDataException>(() => monitor.ApplyProgress(sample));
        Assert.Throws<InvalidDataException>(() => monitor.ApplySnapshot(Accepted with { Epoch = "other" }));
        Assert.Equal(Accepted, monitor.Snapshot);
        Assert.Equal(Active, monitor.Progress);
    }

    [Theory]
    [InlineData("completed", "published")]
    [InlineData("failed", "destinationExists")]
    [InlineData("needsReview", "interrupted")]
    public void TerminalSnapshotsAndAcknowledgementsWinOverLateSamples(string state, string reason)
    {
        var monitor = new LocalCopyMonitor(Guid.Parse(Id));
        monitor.ApplySnapshot(Accepted);
        Assert.True(monitor.ApplyProgress(Active));
        var receipt = new LocalCopyReceipt
        {
            OperationId = Id, AttemptId = Id + "-1", ReceiptId = Id + "-1-terminal",
            IntentDigest = new string('a', 64), Sequence = 2, Status = state, Reason = reason,
            Source = @"C:\input\one", Destination = @"C:\output\one", SourceRevision = "source",
            Revision = state == "completed" ? "published" : null, UndoEligible = state == "completed",
        };
        var terminal = Accepted with { State = state, HighWater = 2, Receipt = receipt, ReceiptCount = 1 };
        monitor.ApplySnapshot(terminal);
        Assert.Null(monitor.Progress);
        Assert.False(monitor.ApplyProgress(Active with { Sample = 10, BytesTransferred = 100 }));
        var acknowledged = terminal with { Acknowledged = true, HighWater = 3 };
        monitor.ApplySnapshot(acknowledged);
        Assert.False(monitor.ApplyProgress(Inactive));
        Assert.Throws<InvalidDataException>(() => monitor.ApplySnapshot(terminal));
        Assert.Equal(acknowledged, monitor.Snapshot);
        Assert.Null(monitor.Progress);
    }
}
