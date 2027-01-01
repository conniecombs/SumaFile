using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class UpdateTransferCheckpointTests
{
    private const string Revision = "a.3.0.3.0.4";
    private string History => Path.Combine(Profile, "copy-history.db");

    private string Accept(Guid id, string path, string tag = LocalCopyPilot.CopyIntentTag)
    {
        using var ticket = new LocalDatabase(path);
        var proposal = LocalCopyPilot.ReadStoredIntent(ticket, Profile, id);
        var digest = LocalCopyPilot.Checksum(tag, Profile, proposal.Digest, Revision);
        ticket.Execute($"""
            UPDATE proposal SET accepted=1;
            CREATE TABLE copy_attempt(source_revision TEXT, intent_digest TEXT, status TEXT, reason TEXT,
                revision TEXT, checksum TEXT, sequence INTEGER, acknowledged INTEGER);
            CREATE TABLE copy_stage(intent_digest TEXT PRIMARY KEY, path TEXT, file_id TEXT);
            INSERT INTO copy_attempt VALUES('{Revision}', '{digest}', 'accepted', '', NULL,
                '{LocalCopyPilot.Checksum(digest, "accepted", "", "")}', 1, 0);
            """);
        using var db = new LocalDatabase(Catalog);
        db.Execute($"""
            UPDATE profile SET jobs=1;
            INSERT INTO pending VALUES('{id:N}','{Target}','{LocalCopyPilot.Checksum(id.ToString("N"), Target)}');
            """);
        Append(db, id.ToString("N"), digest, 1, "accepted");
        return digest;
    }

    private static void Append(LocalDatabase db, string operationId, string digest, int sequence,
        string state, object? receipt = null, string? compact = null)
    {
        var body = JsonSerializer.Serialize(new { sequence, operationId, state, receipt });
        using var add = db.Prepare("INSERT INTO changes VALUES(?,?,?,?,?,?)");
        add.Bind(1, sequence).Bind(2, operationId).Bind(3, sequence).Bind(4, digest)
            .Bind(5, compact ?? body).Bind(6, LocalCopyPilot.Checksum(body)).Run();
        db.Execute($"UPDATE profile SET high_water={sequence}");
    }

    // Use the engine's field order. Retention stores a smaller body with the
    // checksum of the same original terminal event, including its paths.
    private (string Ticket, LocalCopyReceipt Receipt) Complete(bool ack, bool compact = false, int layout = 5)
    {
        var (id, path) = Proposal();
        var digest = layout == 5 ? Accept(id, path) : AcceptExchange(id, path, layout);
        var operation = id.ToString("N");
        var leaf = layout == 9 ? $".sumafile-{operation}.ready" : "child";
        var terminal = new
        {
            operationId = operation, attemptId = operation + "-1", receiptId = operation + "-1-terminal",
            intentDigest = digest, sequence = 2, sourceRevision = Revision, undoEligible = true,
            reason = layout == 10 ? "verifiedMove" : "published",
            status = "completed", source = Source, destination = Target, revision = layout == 10 ? Verified : "b.4.0.4.0.5",
        };
        using var db = new LocalDatabase(Catalog);
        db.Execute("DELETE FROM pending");
        string? small = null;
        if (compact)
        {
            db.Execute("ALTER TABLE profile ADD COLUMN compacted INTEGER DEFAULT 1; PRAGMA user_version=3;");
            small = JsonSerializer.Serialize(new
            {
                state = terminal.status,
                retained = new { terminal.source, terminal.destination, source_revision = Revision, terminal.revision, terminal.reason },
            });
        }
        Append(db, operation, digest, 2, terminal.status, terminal, small);
        if (ack) Append(db, operation, digest, 3, "acknowledged");
        using var ticket = new LocalDatabase(path);
        ticket.Execute($"""
            INSERT INTO copy_stage VALUES('{digest}', 'Z:\offline\.{leaf}.abcd0123456789ef.sumafile-partial', 'b.4');
            UPDATE copy_attempt SET status='completed', reason='{terminal.reason}', revision='{terminal.revision}',
                checksum='{LocalCopyPilot.Checksum(digest, terminal.status, terminal.reason, terminal.revision)}',
                sequence=2, acknowledged={(ack ? 1 : 0)}
            """);
        var receipt = JsonSerializer.Deserialize<LocalCopyReceipt>(JsonSerializer.Serialize(terminal))!;
        if (ack) Project(receipt);
        return (path, receipt);
    }

    private void Project(LocalCopyReceipt receipt)
    {
        using var history = new LocalDatabase(History);
        LocalCopyPilot.EnsureHistory(history);
        using var projection = new LocalCopyProjection(history);
        projection.Write(receipt);
        history.Execute($"""
            CREATE TABLE copy_replay_events(sequence INTEGER PRIMARY KEY, operation_id TEXT, phase INTEGER, state TEXT);
            CREATE TABLE copy_replay_cursor(id INTEGER PRIMARY KEY, epoch TEXT, through_sequence INTEGER);
            INSERT INTO copy_replay_events VALUES(1,'{receipt.OperationId}',1,'accepted'),(2,'{receipt.OperationId}',2,'completed');
            INSERT INTO copy_replay_cursor VALUES(1,'older-epoch',2);
            """);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AHistoryHeadMustAgreeWithItsAcknowledgedTransferAndReview(bool compact, bool reviewed)
    {
        var (_, receipt) = Complete(ack: true, compact);
        var command = Guid.NewGuid().ToString("N");
        var revision = reviewed ? null : "b.4.0.4.0.7";
        var stamp = LocalCopyPilot.Checksum("copy-history-v1", receipt.ReceiptId, receipt.IntentDigest, command,
            "1", revision ?? "");
        var view = """
            DROP VIEW used_commands;
            CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL SELECT id FROM cancellations
                UNION ALL SELECT id FROM skips UNION ALL SELECT id FROM pauses UNION ALL SELECT id FROM history_actions
            """;
        using (var db = new LocalDatabase(Catalog))
        {
            db.Execute($"""
                PRAGMA user_version={(compact ? 4 : 2)};
                CREATE TABLE history_heads(operation TEXT PRIMARY KEY, version INTEGER, checksum TEXT, pending INTEGER);
                CREATE TABLE history_actions(id TEXT PRIMARY KEY, operation TEXT, version INTEGER, digest TEXT,
                    revision TEXT, checksum TEXT, UNIQUE(operation,version));
                INSERT INTO history_heads VALUES('{receipt.OperationId}',1,'{stamp}',{(reviewed ? 1 : 0)});
                INSERT INTO history_actions VALUES('{command}','{receipt.OperationId}',1,'{receipt.IntentDigest}',
                    {(revision is null ? "NULL" : $"'{revision}'")},'{stamp}');
                {view};
                """);
        }
        if (reviewed)
        {
            // A pending Undo must go back to its owner unless explicitly preserved.
            Assert.Throws<InvalidDataException>(Verify);
            var review = Guid.NewGuid().ToString("N");
            var guard = LocalCopyPilot.Checksum("preserve-v1", receipt.OperationId, receipt.ReceiptId,
                receipt.IntentDigest, review, "1");
            using var db = new LocalDatabase(Catalog);
            db.Execute($"""
                PRAGMA user_version={(compact ? 8 : 6)};
                CREATE TABLE reviews(id TEXT PRIMARY KEY, operation TEXT UNIQUE, version INTEGER, checksum TEXT);
                INSERT INTO reviews VALUES('{review}','{receipt.OperationId}',1,'{guard}');
                {view} UNION ALL SELECT id FROM reviews;
                """);
        }
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        using (var db = new LocalDatabase(Catalog))
            db.Execute((compact, reviewed) switch
            {
                (true, true) => "UPDATE reviews SET checksum='changed'",
                (false, true) => "UPDATE history_heads SET pending=0",
                (true, false) => "UPDATE history_actions SET revision='b.5.0.4.0.7'",
                _ => "UPDATE history_heads SET checksum='damaged'; UPDATE history_actions SET checksum='damaged'",
            });
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Theory]
    [InlineData("UPDATE profile SET frozen=1")]
    [InlineData("UPDATE commands SET expected=2 WHERE expected=1")]
    [InlineData("UPDATE pauses SET expected=5")]
    [InlineData("UPDATE pauses SET id=(SELECT id FROM commands LIMIT 1)")]
    [InlineData("UPDATE cancellations SET operation='missing'")]
    [InlineData("UPDATE pending SET destination=destination||char(0)||'wrong'")]
    [InlineData("DROP VIEW used_commands; CREATE VIEW used_commands AS SELECT id FROM commands")]
    public void CommandRetriesCannotChangeOwnerOrLoseTransitionsDuringAnUpdate(string damage)
    {
        var (id, ticket) = Proposal();
        Accept(id, ticket);
        using (var db = new LocalDatabase(Catalog))
            db.Execute($"""
                INSERT INTO commands VALUES('{Guid.NewGuid():N}',0,1),('{Guid.NewGuid():N}',1,0);
                UPDATE profile SET version=2;
                INSERT INTO pauses VALUES('{Guid.NewGuid():N}','{id:N}',0,1);
                INSERT INTO cancellations VALUES('{Guid.NewGuid():N}','{id:N}',1);
                """);
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        using (var db = new LocalDatabase(Catalog)) db.Execute(damage);
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Fact]
    public void OlderCatalogWithoutPauseCommandsIsNeverUpgradedInPlace()
    {
        Proposal();
        using (var db = new LocalDatabase(Catalog))
            db.Execute("""
                DROP VIEW used_commands;
                DROP TABLE pauses;
                CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL SELECT id FROM cancellations
                    UNION ALL SELECT id FROM skips;
                """);
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void ADesktopMayLagButTheUpdateMustNeverProjectOrAcknowledgeWork()
    {
        var (_, receipt) = Complete(ack: false);
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        Project(receipt);
        before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("phase")]
    [InlineData("digest")]
    [InlineData("ticket")]
    [InlineData("lost-stage")]
    [InlineData("stage-name")]
    [InlineData("stage-identity")]
    [InlineData("stage-intent")]
    [InlineData("stage-parent")]
    [InlineData("extra-ledger")]
    [InlineData("lost-pause-view")]
    [InlineData("phantom-skip")]
    [InlineData("ack")]
    [InlineData("projection")]
    [InlineData("cursor")]
    [InlineData("events")]
    [InlineData("missing")]
    [InlineData("journal")]
    [InlineData("compacted-count")]
    [InlineData("retained")]
    public void SetupRejectsDivergenceEvenWhenMembershipAndCountsStillAgree(string fault)
    {
        var (ticket, _) = Complete(ack: true, compact: fault is "retained" or "compacted-count");
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        if (fault == "missing") File.Delete(History);
        else if (fault == "journal") File.WriteAllBytes(History + "-wal", [1]);
        else
        {
            var (path, sql) = fault switch
            {
                "checksum" => (Catalog, "UPDATE changes SET checksum=zeroblob(32) WHERE seq=2"),
                "phase" => (Catalog, "UPDATE changes SET phase=4 WHERE seq=2"),
                "digest" => (Catalog, "UPDATE changes SET digest=lower(hex(zeroblob(32))) WHERE seq=3"),
                "ticket" => (ticket, "UPDATE copy_attempt SET revision='unrelated'"),
                "lost-stage" => (ticket, "DELETE FROM copy_stage"),
                "stage-name" => (ticket, "UPDATE copy_stage SET path=replace(path,'child','other')"),
                "stage-identity" => (ticket, "UPDATE copy_stage SET file_id='b.8'"),
                "stage-intent" => (ticket, "UPDATE copy_stage SET intent_digest='unrelated'"),
                "stage-parent" => (ticket, "UPDATE copy_stage SET path=replace(path,'offline','other')"),
                "extra-ledger" => (ticket, "CREATE TABLE replacement_steps(version INTEGER)"),
                "lost-pause-view" => (Catalog, "DROP VIEW used_commands; CREATE VIEW used_commands AS " +
                    "SELECT id FROM commands UNION ALL SELECT id FROM cancellations UNION ALL SELECT id FROM skips"),
                "phantom-skip" => (Catalog, $"INSERT INTO skips SELECT '{Guid.NewGuid():N}',operation,digest FROM changes WHERE seq=2"),
                "ack" => (ticket, "UPDATE copy_attempt SET acknowledged=0"),
                "projection" => (History, "UPDATE copy_history SET destination='unrelated'"),
                "cursor" => (History, "UPDATE copy_replay_cursor SET through_sequence=3"),
                "events" => (History, "UPDATE copy_replay_events SET phase=3 WHERE sequence=2"),
                "compacted-count" => (Catalog, "UPDATE profile SET compacted=0"),
                "retained" => (Catalog, "UPDATE changes SET body=replace(body,'published','moved') WHERE seq=2"),
                _ => throw new ArgumentException(fault),
            };
            using var db = new LocalDatabase(path);
            db.Execute(sql);
        }
        before = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(before, Snapshot());
    }
}
