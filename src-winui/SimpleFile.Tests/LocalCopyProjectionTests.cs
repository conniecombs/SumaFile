using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Use a real committed receipt. The first projection, replay and ACK
    // must all refer to that result, including on an older local database.
    private static async Task WithUnacknowledgedCopyAsync(
        Func<ProfileFixture, Guid, NamedPipeJsonClient, LocalCopyReceipt, CancellationToken, Task> check,
        bool shared = true)
    {
        var files = new ProfileFixture(shared);
        try
        {
            const string name = "project.bin";
            File.WriteAllText(files.Input(name), "original bytes");
            var id = shared ? files.Reserve(name)
                : LocalCopyPilot.Reserve(files.Profile, files.Input(name), files.Output(name));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            var publications = await WithServiceAsync(files.Profile, id, null, async client =>
            {
                var receipt = await files.Submit(client, id, name, ct);
                Assert.Equal("published", receipt.Reason);
                await check(files, id, client, receipt, ct);
                Assert.True((await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct)).Acknowledged);
                Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(client, files.Profile, id, ct));
                Assert.True(LocalCopyPilot.HasProjectedCopy(files.Profile, id, receipt, ct));
                Assert.Equal(receipt.Revision, FileRevision.Read(receipt.Destination));
            }, ct, shared, expectedAcks: 1);
            Assert.Equal(1, publications);
            files.CheckHistory(1, 1);
        }
        finally { Directory.Delete(files.Root, recursive: true); }
    }

    private static async Task ProjectFirstAsync(bool replay, NamedPipeJsonClient client, string profile, Guid id,
        CancellationToken ct)
    {
        if (replay) Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, profile, 64, ct));
        else await LocalCopyPilot.GetReceiptAsync(client, profile, id, ct);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SharedProjectionBindsColumnsByNameBeforeAcknowledging(bool replay) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            using (var db = new LocalDatabase(Path.Combine(files.Profile, "copy-history.db"), ct))
                db.Execute("""
                    CREATE TABLE copy_history(
                        receipt_id TEXT PRIMARY KEY, operation_id TEXT NOT NULL UNIQUE, attempt_id TEXT NOT NULL,
                        intent_digest TEXT NOT NULL, status TEXT NOT NULL, destination TEXT NOT NULL,
                        source TEXT NOT NULL, revision TEXT, source_revision TEXT NOT NULL,
                        sequence INTEGER NOT NULL, reason TEXT NOT NULL, undo_eligible INTEGER NOT NULL);
                    """);
            await ProjectFirstAsync(replay, client, files.Profile, id, ct);
            Assert.True(LocalCopyPilot.HasProjectedCopy(files.Profile, id, receipt, ct));
        });

    [LocalCopyServiceTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task AcknowledgementRefusesAnInconsistentWriter(bool shared, bool catalog) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            LocalCopyPilot.Project(files.Profile, id, receipt, ct);
            var ticket = new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue";
            var index = Path.Combine(files.Profile, "transfer-queue", "copy-index.db");
            var path = catalog ? index : ticket;
            using (var db = new LocalDatabase(path, ct))
                db.Execute(catalog
                    ? "CREATE TRIGGER drift AFTER INSERT ON changes BEGIN DELETE FROM changes WHERE seq=NEW.seq; END"
                    : """
                      CREATE TRIGGER drift AFTER UPDATE OF acknowledged ON copy_attempt
                      WHEN NEW.acknowledged=1 BEGIN UPDATE copy_attempt SET acknowledged=0; END
                      """);
            var error = await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.AcknowledgeAsync(client, receipt, ct));
            Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
            using (var db = new LocalDatabase(path, ct)) db.Execute("DROP TRIGGER drift");
            var snapshot = await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct);
            Assert.False(snapshot.Acknowledged);
            Assert.Equal(receipt, snapshot.Receipt);
            await LocalCopyPilot.AcknowledgeAsync(client, receipt, ct);
        }, shared);

    [LocalCopyServiceTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task SharedProjectionDoesNotAcknowledgeAlteredHistory(bool replay, bool remove) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            var path = Path.Combine(files.Profile, "copy-history.db");
            using (var db = new LocalDatabase(path, ct))
            {
                LocalCopyPilot.EnsureHistory(db);
                db.Execute(remove
                    ? "CREATE TRIGGER drift AFTER INSERT ON copy_history BEGIN DELETE FROM copy_history; END"
                    : "CREATE TRIGGER drift AFTER INSERT ON copy_history BEGIN UPDATE copy_history SET reason='changed'; END");
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => ProjectFirstAsync(replay, client, files.Profile, id, ct));
            Assert.False((await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct)).Acknowledged);
            files.CheckHistory(0, 0);
            using (var db = new LocalDatabase(path, ct))
            {
                if (replay) Assert.Equal(0, db.Scalar("SELECT count(*) FROM copy_replay_events"));
                db.Execute("DROP TRIGGER drift");
            }
            await ProjectFirstAsync(replay, client, files.Profile, id, ct);
        });

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SharedProjectionRefusesAnotherOutcomeForTheSameIntent(bool review) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            var other = review
                ? receipt with { Status = "needsReview", Reason = "interrupted", Revision = null, UndoEligible = false }
                : receipt with { Revision = receipt.SourceRevision };
            Assert.NotEqual(receipt, other);
            LocalCopyPilot.ValidateReceiptShape(id, other);
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.Project(files.Profile, id, other, ct));
            Assert.False(File.Exists(Path.Combine(files.Profile, "copy-history.db")));
            await ProjectFirstAsync(false, client, files.Profile, id, ct);
        });

    [LocalCopyServiceTheory]
    [InlineData("checksum")]
    [InlineData("revision")]
    public Task SharedProjectionRechecksTheTicketAfterReadingAPage(string field) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            var scan = await LocalCopyScan.StartAsync(client, 64, ct);
            Assert.Equal(2, scan.First.HighWater);
            var path = new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue";
            using (var db = new LocalDatabase(path, ct))
                db.Execute($"UPDATE copy_attempt SET {field}='!'||{field}");
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
                files.CheckHistory(0, 0);
            }
            finally
            {
                using var db = new LocalDatabase(path, ct);
                db.Execute($"UPDATE copy_attempt SET {field}=substr({field},2)");
            }
            Assert.False((await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct)).Acknowledged);
            await ProjectFirstAsync(true, client, files.Profile, id, ct);
        });

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SharedProjectionRefusesAnAckMissingFromTheTicket(bool separatePage) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            // When replay sends the ACK itself it saves a cursor through
            // completion. The next refresh will contain just the ACK.
            await ProjectFirstAsync(separatePage, client, files.Profile, id, ct);
            var scan = await LocalCopyScan.StartAsync(client, 64, ct);
            Assert.Equal(3, scan.First.HighWater);
            var ticket = new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue";
            using (var db = new LocalDatabase(ticket, ct))
                db.Execute("UPDATE copy_attempt SET acknowledged=0");
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
                using var history = new LocalDatabase(Path.Combine(files.Profile, "copy-history.db"), ct, readOnly: true);
                Assert.Equal(separatePage ? 2 : 0, history.Scalar("SELECT count(*) FROM copy_replay_events"));
                Assert.Equal(separatePage ? 2 : 0,
                    history.Scalar("SELECT coalesce(max(through_sequence),0) FROM copy_replay_cursor"));
            }
            finally
            {
                using var db = new LocalDatabase(ticket, ct);
                db.Execute("UPDATE copy_attempt SET acknowledged=1");
            }
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
        });

    [LocalCopyServiceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SharedProjectionChecksBothRevisionsOnAnAckOnlyPage(bool changeTicket) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            await ProjectFirstAsync(true, client, files.Profile, id, ct);
            var scan = await LocalCopyScan.StartAsync(client, 64, ct);
            var history = Path.Combine(files.Profile, "copy-history.db");
            var path = changeTicket ? new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue" : history;
            var table = changeTicket ? "copy_attempt" : "copy_history";
            using (var db = new LocalDatabase(path, ct))
                db.Execute($"UPDATE {table} SET revision='!'||revision");
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
                using var db = new LocalDatabase(history, ct, readOnly: true);
                Assert.Equal(2, db.Scalar("SELECT count(*) FROM copy_replay_events"));
                Assert.Equal(2, db.Scalar("SELECT through_sequence FROM copy_replay_cursor"));
            }
            finally
            {
                using var db = new LocalDatabase(path, ct);
                db.Execute($"UPDATE {table} SET revision=substr(revision,2)");
            }
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
        });

    [LocalCopyServiceTheory]
    [InlineData("ticket", false)]
    [InlineData("trigger", false)]
    [InlineData("history-view", false)]
    [InlineData("trigger", true)]
    [InlineData("cursor-view", true)]
    [InlineData("accepted-id", true)]
    [InlineData("receipt-path", true)]
    [InlineData("ack-phase", true)]
    [InlineData("ack-state", true)]
    public Task SharedProjectionRechecksSettledHistory(string fault, bool replay) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            await ProjectFirstAsync(true, client, files.Profile, id, ct);
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, files.Profile, 1, ct));
            Assert.NotNull(LocalCopyPilot.UndoCandidate(files.Profile, id, receipt, ct));

            // The monitor can cache the terminal response and the cursor can
            // already be current. Neither makes the underlying files immutable.
            var path = fault == "ticket" ? new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue"
                : Path.Combine(files.Profile, "copy-history.db");
            var (change, restore) = fault switch
            {
                "ticket" => ("UPDATE copy_attempt SET acknowledged=0", "UPDATE copy_attempt SET acknowledged=1"),
                "trigger" => ("CREATE TRIGGER drift AFTER UPDATE ON copy_replay_cursor BEGIN DELETE FROM copy_history; END",
                    "DROP TRIGGER drift"),
                "history-view" => ("ALTER TABLE copy_history RENAME TO saved; CREATE VIEW copy_history AS SELECT * FROM saved",
                    "DROP VIEW copy_history; ALTER TABLE saved RENAME TO copy_history"),
                "cursor-view" => ("ALTER TABLE copy_replay_cursor RENAME TO saved; CREATE VIEW copy_replay_cursor AS SELECT * FROM saved",
                    "DROP VIEW copy_replay_cursor; ALTER TABLE saved RENAME TO copy_replay_cursor"),
                "accepted-id" => ("UPDATE copy_replay_events SET operation_id='!'||operation_id WHERE sequence=1",
                    "UPDATE copy_replay_events SET operation_id=substr(operation_id,2) WHERE sequence=1"),
                "receipt-path" => ("UPDATE copy_history SET destination=destination||'!'",
                    "UPDATE copy_history SET destination=substr(destination,1,length(destination)-1)"),
                "ack-phase" => ("UPDATE copy_replay_events SET phase=4 WHERE sequence=3",
                    "UPDATE copy_replay_events SET phase=3 WHERE sequence=3"),
                "ack-state" => ("UPDATE copy_replay_events SET state=state||char(0)||'!' WHERE sequence=3",
                    "UPDATE copy_replay_events SET state='acknowledged' WHERE sequence=3"),
                _ => throw new ArgumentOutOfRangeException(nameof(fault)),
            };
            using (var db = new LocalDatabase(path, ct)) db.Execute(change);
            try
            {
                if (replay)
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        // Receipt and acknowledgement are on later pages of the same engine epoch.
                        LocalCopyReplay.CatchUpAsync(client, files.Profile, 1, ct));
                else
                    Assert.Throws<InvalidDataException>(() => LocalCopyPilot.UndoCandidate(files.Profile, id, receipt, ct));
            }
            finally
            {
                using var db = new LocalDatabase(path, ct);
                db.Execute(restore);
            }
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, files.Profile, 1, ct));
            Assert.NotNull(LocalCopyPilot.UndoCandidate(files.Profile, id, receipt, ct));
        });

    [LocalCopyServiceTheory]
    [InlineData(1)]
    [InlineData(64)]
    public Task ReattachmentChecksTheTicketWhenTheCursorCoversAnUnconfirmedReceipt(int limit) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            var scan = await LocalCopyScan.StartAsync(client, limit, ct);
            Assert.Equal(2, scan.First.HighWater);
            LocalCopyPilot.Project(files.Profile, id, receipt, ct);
            // Even a complete projection and a matching cursor cannot prove
            // that the worker received the acknowledgement.
            using (var db = new LocalDatabase(Path.Combine(files.Profile, "copy-history.db"), ct))
            {
                db.Execute("""
                    CREATE TABLE copy_replay_events(sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL,
                        phase INTEGER NOT NULL, state TEXT NOT NULL, UNIQUE(operation_id,phase));
                    CREATE TABLE copy_replay_cursor(id INTEGER PRIMARY KEY CHECK(id=1), epoch TEXT NOT NULL,
                        through_sequence INTEGER NOT NULL);
                    INSERT INTO copy_replay_events SELECT 1,operation_id,1,'accepted' FROM copy_history;
                    INSERT INTO copy_replay_events SELECT 2,operation_id,2,status FROM copy_history;
                    """);
                using var cursor = db.Prepare("INSERT INTO copy_replay_cursor VALUES(1,?,2)");
                cursor.Bind(1, scan.First.Epoch).Run();
            }
            Assert.False((await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct)).Acknowledged);
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
            Assert.True((await client.GetLocalCopySnapshotAsync(receipt.OperationId, ct)).Acknowledged);
            // Another reader still sees the original watermark. It must
            // recognize the ACK already received and leave the worker alone.
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(scan, files.Profile, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, files.Profile, limit, ct));
        });

    [LocalCopyServiceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SharedProjectionBindsReplayColumnsByName(bool events) =>
        WithUnacknowledgedCopyAsync(async (files, id, client, receipt, ct) =>
        {
            var path = Path.Combine(files.Profile, "copy-history.db");
            using (var db = new LocalDatabase(path, ct))
                db.Execute(events
                    ? """
                      CREATE TABLE copy_replay_events(
                          sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL, state TEXT NOT NULL,
                          phase INTEGER NOT NULL, UNIQUE(operation_id,phase));
                      """
                    : """
                      CREATE TABLE copy_replay_cursor(
                          id INTEGER PRIMARY KEY CHECK(id=1), through_sequence INTEGER NOT NULL, epoch TEXT NOT NULL);
                      """);
            await ProjectFirstAsync(true, client, files.Profile, id, ct);
            using var saved = new LocalDatabase(path, ct, readOnly: true);
            Assert.Equal(2, saved.Scalar("SELECT count(*) FROM copy_replay_events"));
            Assert.Equal(2, saved.Scalar("SELECT through_sequence FROM copy_replay_cursor"));
            Assert.Equal(1, saved.Scalar("SELECT count(*) FROM copy_replay_events WHERE phase=2 AND state='completed'"));
        });
}
