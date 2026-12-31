using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyReplayTests
{
    private const string Id = "a123456789abcdef0123456789abcdef";
    private const string Other = "b123456789abcdef0123456789abcdef";
    private static readonly LocalCopyReceipt Receipt = new()
    {
        OperationId = Id, AttemptId = Id + "-1", ReceiptId = Id + "-1-terminal",
        IntentDigest = new string('a', 64), Sequence = 2, Status = "completed", Reason = "published",
        Source = @"C:\input\one", Destination = @"C:\output\one", SourceRevision = "source",
        Revision = "published", UndoEligible = true,
    };

    private static readonly LocalCopyChange Accepted = new()
    {
        Sequence = 1, OperationId = Id, State = "accepted", Receipt = null,
    };

    private static readonly LocalCopyChange Completed = new()
    {
        Sequence = 2, OperationId = Id, State = "completed", Receipt = Receipt,
    };

    private static readonly LocalCopyChange Acknowledged = new()
    {
        Sequence = 3, OperationId = Id, State = "acknowledged", Receipt = null,
    };

    private static readonly LocalCopyPage Page = new()
    {
        Epoch = "service", HighWater = 3, NextSequence = 2, HasMore = true, Entries = [Accepted, Completed],
    };

    [Fact]
    public void ReusedReplayStatementsRecheckPredecessorsAndDuplicateEventsAcrossPages()
    {
        var folder = Directory.CreateTempSubdirectory("sumafile-events-");
        try
        {
            using var db = new LocalDatabase(Path.Combine(folder.FullName, "history.db"));
            db.Execute("""
                CREATE TABLE copy_replay_events(
                    sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL, phase INTEGER NOT NULL,
                    state TEXT NOT NULL, UNIQUE(operation_id,phase));
                """);
            using var projection = new LocalCopyProjection(db);
            var second = Accepted with { OperationId = Other, Sequence = 4 };
            var prematureAck = Acknowledged with { OperationId = Other, Sequence = 5 };
            using (var first = db.Begin())
            {
                projection.RecordChange(Accepted);
                projection.RecordChange(Completed);
                first.Commit();
            }
            using var next = db.Begin();
            projection.RecordChange(Acknowledged);
            projection.RecordChange(second);
            Assert.Throws<InvalidDataException>(() => projection.RecordChange(prematureAck));
            projection.RecordChange(Accepted);
            projection.RecordChange(Completed);
            projection.RecordChange(second);
            Assert.Throws<InvalidDataException>(() => projection.RecordChange(Completed with { Sequence = 5 }));
            next.Commit();
            Assert.Equal(4, db.Scalar("SELECT count(*) FROM copy_replay_events"));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ActiveListBelongsOnlyToTheInitialSnapshotAndExcludesCompletedWork()
    {
        var active = Page with { HighWater = 1, NextSequence = 1, HasMore = false, Entries = [Accepted], ActiveOperations = [Id] };
        LocalCopyReplay.ValidatePage(active, "", 0, 0, 64);
        LocalCopyReplay.ValidatePage(Page with { ActiveOperations = [] }, "", 0, 0, 2);
        foreach (var list in new string[][] { [], [Other], [Id, Id], [Id.ToUpperInvariant()], [new string('0', 32)] })
            Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(active with { ActiveOperations = list }, "", 0, 0, 64));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(Page with { ActiveOperations = [Id] }, "", 0, 0, 2));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(active, "service", 0, 1, 64));
        var overflow = Page with { HighWater = 66, ActiveOperations = Enumerable.Range(0, 65).Select(_ => Guid.NewGuid().ToString("N")).ToArray() };
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(overflow, "", 0, 0, 2));
    }

    [Fact]
    public void AcceptsContiguousFrozenPagesAndEmptyScans()
    {
        LocalCopyReplay.ValidatePage(Page, "", 0, 0, 2);
        var last = Page with { NextSequence = 3, HasMore = false, Entries = [Acknowledged] };
        LocalCopyReplay.ValidatePage(last, "service", 2, 3, 2);
        LocalCopyReplay.ValidatePage(last with { Entries = [] }, "service", 3, 3, 2);
        LocalCopyReplay.ValidatePage(last with { Entries = [], NextSequence = 0, HighWater = 0 }, "", 0, 0, 64);
        // Event 3 and the second operation may interleave. The immutable receipt still has sequence 2.
        var interleaved = last with
        {
            Entries = [Accepted, Accepted with { Sequence = 2, OperationId = Other }, Completed with { Sequence = 3 }],
        };
        LocalCopyReplay.ValidatePage(interleaved, "", 0, 0, 3);
    }

    [Fact]
    public void RejectsTruncationGapsStaleEpochAndMovingHighWater()
    {
        LocalCopyPage[] damaged =
        [
            Page with { Epoch = "" }, Page with { Epoch = "another" }, Page with { HighWater = 4 },
            Page with { HighWater = -1 }, Page with { NextSequence = 1 }, Page with { NextSequence = 3 },
            Page with { HasMore = false }, Page with { Entries = null! }, Page with { Entries = [] },
            Page with { Entries = [Accepted], NextSequence = 1 },
            Page with { Entries = [Accepted, Completed, Acknowledged], NextSequence = 3, HasMore = false },
            Page with { Entries = [Accepted, null!] },
            Page with { Entries = [Accepted, Completed with { Sequence = 3 }] },
            Page with { Entries = [Accepted, Completed with { Sequence = 1 }] },
        ];
        foreach (var page in damaged)
            Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(page, "service", 0, 3, 2));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(Page, "", 0, 0, 0));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(Page, "", 0, 0, 65));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(Page, "", -1, 0, 2));
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(Page, "", 0, 3, 2));
        Assert.Throws<InvalidDataException>(() =>
            LocalCopyReplay.ValidatePage(Page with { HighWater = long.MaxValue }, "", 0, 0, 2));
    }

    [Fact]
    public void RejectsUnknownMismatchedOrIncompleteChanges()
    {
        LocalCopyChange[] damaged =
        [
            Completed with { State = "unknown" }, Completed with { State = "failed" },
            Completed with { State = "acknowledged", Receipt = null },
            Completed with { Receipt = null }, Completed with { OperationId = Other },
            Completed with { OperationId = Id.ToUpperInvariant() },
            Completed with { OperationId = Guid.Empty.ToString("N") },
            Completed with { Receipt = Receipt with { OperationId = Other } },
            Completed with { Receipt = Receipt with { Sequence = 3 } },
            Completed with { Receipt = Receipt with { ReceiptId = Other + "-1-terminal" } },
            Completed with { Receipt = Receipt with { Revision = null } },
            Completed with { Receipt = Receipt with { IntentDigest = "broken" } },
            Completed with { Receipt = Receipt with { UndoEligible = false } },
            Accepted with { Sequence = 2 }, Accepted with { Sequence = 2, OperationId = Other, Receipt = Receipt },
        ];
        foreach (var change in damaged)
            Assert.Throws<InvalidDataException>(() =>
                LocalCopyReplay.ValidatePage(Page with { Entries = [Accepted, change] }, "", 0, 0, 2));
        var badAck = Page with { NextSequence = 3, HasMore = false, Entries = [Acknowledged with { Receipt = Receipt }] };
        Assert.Throws<InvalidDataException>(() => LocalCopyReplay.ValidatePage(badAck, "service", 2, 3, 2));
    }
}
