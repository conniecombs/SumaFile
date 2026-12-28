using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData("history-trigger")]
    [InlineData("cursor-trigger")]
    [InlineData("replay-view")]
    [InlineData("duplicate-receipt")]
    [InlineData("duplicate-operation")]
    [InlineData("folded-path")]
    public async Task CopyRetentionRequiresUnambiguousProjection(string fault)
    {
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        try
        {
            const string name = "preserved.bin";
            var id = f.Reserve(name);
            LocalCopyReceipt? original = null;
            Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                original = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
                Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            }, ct, shared: true, expectedAcks: 1));
            var body = TerminalBody(f, id, 1, 0, false);
            var history = Path.Combine(f.Profile, "copy-history.db");
            var intact = File.ReadAllBytes(history);
            using (var db = new LocalDatabase(history, ct)) ChangeProjection(db, fault);
            var damaged = Hash(history);

            // Compaction is optional. The original receipt must remain
            // readable without writing to the desktop database.
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                Assert.Equal(body, TerminalBody(f, id, 1, 0, false));
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct);
                Assert.True(snapshot.Acknowledged);
                Assert.Equal(original, snapshot.Receipt);
            }, ct, shared: true, compact: true, expectedAcks: 0));
            Assert.Equal(damaged, Hash(history));

            File.WriteAllBytes(history, intact);
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                TerminalBody(f, id, 3, 1, true);
                Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
                Assert.Equal(original, (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct)).Receipt);
            }, ct, shared: true, compact: true, expectedAcks: 0));
            Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    private static void ChangeProjection(LocalDatabase db, string fault)
    {
        if (fault is "duplicate-receipt" or "duplicate-operation")
        {
            db.Execute("""
                ALTER TABLE copy_history RENAME TO original;
                CREATE TABLE copy_history AS SELECT * FROM original;
                INSERT INTO copy_history SELECT * FROM original
                """);
            db.Execute(fault == "duplicate-receipt"
                ? "UPDATE copy_history SET operation_id='other' WHERE rowid=2"
                : "UPDATE copy_history SET receipt_id='other' WHERE rowid=2");
            return;
        }
        db.Execute(fault switch
        {
            "history-trigger" => "CREATE TRIGGER drift AFTER INSERT ON copy_history BEGIN DELETE FROM copy_history; END",
            "cursor-trigger" => "CREATE TRIGGER drift AFTER UPDATE ON copy_replay_cursor BEGIN DELETE FROM copy_history; END",
            "replay-view" => "ALTER TABLE copy_replay_events RENAME TO saved; CREATE VIEW copy_replay_events AS SELECT * FROM saved",
            "folded-path" => """
                ALTER TABLE copy_history RENAME COLUMN source TO saved;
                ALTER TABLE copy_history ADD COLUMN source TEXT COLLATE NOCASE;
                UPDATE copy_history SET source=upper(saved)
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        });
    }
}
