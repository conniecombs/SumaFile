using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<string> PrepareManagedSnapshot(ManagedSetup setup, int catalog,
        bool acknowledge = true, bool mixed = false)
    {
        const string name = @"nested\sample.txt";
        var kept = "";
        var ct = setup.Ct;
        await setup.StartAsync(beforeLaunch: async f =>
        {
            Directory.CreateDirectory(f.Input("nested"));
            Directory.CreateDirectory(f.Output("nested"));
            var id = f.Reserve(name);
            kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
            await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var before = await client.GetLocalCopyAdmissionAsync(ct);
                await client.SetLocalCopyAdmissionAsync(before.Epoch, HistoryCommand(), before.Version, false, ct);
                var receipt = acknowledge ? await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct)
                    : await f.Submit(client, id, name, ct);
                if (catalog is 2 or 4)
                    await ApplyHistory(client, before.Epoch, receipt, HistoryCommand(), 0, "undo", ct);
                if (mixed) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve("plain.bin"), ct);
            }, ct, shared: true);
            await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var before = await client.GetLocalCopyAdmissionAsync(ct);
                await client.SetLocalCopyAdmissionAsync(before.Epoch, HistoryCommand(), before.Version, true, ct);
            }, ct, shared: true, compact: catalog >= 3);
        });
        return kept;
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public async Task ManagedTransactionSnapshotPreservesNestedAndRetainedWork(int catalog, bool mixed)
    {
        using var setup = new ManagedSetup();
        var kept = await PrepareManagedSnapshot(setup, catalog, mixed: mixed);
        var f = setup.Profiles.Single();
        var path = catalog is 2 or 4 ? kept : f.Output(@"nested\sample.txt");
        var revision = FileRevision.Read(path);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        var proof = Assert.Single(result.Evidence);
        Assert.Equal(catalog, proof.CatalogVersion);
        Assert.Equal(mixed ? 4 : 5, proof.MinTicketVersion);
        Assert.Equal(5, proof.MaxTicketVersion);
        Assert.Equal(revision, FileRevision.Read(path));
        Assert.Equal(Hash(f.Input(@"nested\sample.txt")), Hash(path));
    }

    [Fact]
    public async Task ManagedTransactionSnapshotDefersUnacknowledgedNestedWork()
    {
        using var setup = new ManagedSetup();
        await PrepareManagedSnapshot(setup, 1, acknowledge: false);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.Equal(PilotPhase.Deferred, result.Phase);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.False(File.Exists(Path.Combine(setup.Profiles.Single().Profile, "copy-history.db")));
    }

    [Fact]
    public async Task ManagedTransactionSnapshotRefusesRollbackAfterUndoFileReplacement()
    {
        using var setup = new ManagedSetup();
        var kept = await PrepareManagedSnapshot(setup, 4, mixed: true);
        await InterruptAsync(setup, setup.Request(), "Committed");
        File.WriteAllText(kept, "replacement");
        var result = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, result.Phase);
        Assert.False(result.AllowsLaunch);
        Assert.Equal("replacement", File.ReadAllText(kept));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("lagging")]
    [InlineData("unread")]
    [InlineData("view")]
    [InlineData("missing")]
    [InlineData("operation")]
    [InlineData("phase")]
    [InlineData("trailing")]
    [InlineData("schema")]
    [InlineData("cursor")]
    [InlineData("event")]
    [InlineData("gap")]
    [InlineData("trigger")]
    public async Task ManagedTransactionSnapshotChecksPartialReplay(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        await setup.SubmitAsync(f);
        // The desktop projects two events, then sends the ACK outside that scan.
        // The cursor can legitimately lag the catalog, including on a v1 profile.
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct))
        {
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(session.Client, f.Profile, 1, setup.Ct));
            if (fault == "unread")
                await f.Submit(session.Client, f.Reserve("second.txt"), "second.txt", setup.Ct);
        }
        var path = Path.Combine(f.Profile, "copy-history.db");
        using (var db = new LocalDatabase(path, setup.Ct))
        {
            Assert.Equal(2, db.Scalar("SELECT through_sequence FROM copy_replay_cursor"));
            db.Execute(fault switch
            {
                "valid" or "unread" => "SELECT 1",
                "lagging" => "UPDATE copy_replay_cursor SET through_sequence=1, epoch='previous'",
                "missing" => "DELETE FROM copy_history",
                "operation" => "UPDATE copy_replay_events SET operation_id='other' WHERE phase=1",
                "phase" => "UPDATE copy_replay_events SET phase=3 WHERE phase=2",
                "trailing" => "UPDATE copy_replay_events SET state=state||char(0)||'x' WHERE phase=1",
                "schema" => "DROP TABLE copy_replay_events",
                "view" => "ALTER TABLE copy_history RENAME TO saved; CREATE VIEW copy_history AS SELECT * FROM saved",
                "cursor" => "UPDATE copy_replay_cursor SET through_sequence=3",
                "event" => "UPDATE copy_replay_events SET state='failed' WHERE phase=2",
                "gap" => "DELETE FROM copy_replay_events WHERE phase=1",
                "trigger" => "CREATE TRIGGER drift AFTER UPDATE ON copy_replay_cursor BEGIN DELETE FROM copy_history; END",
                _ => throw new ArgumentOutOfRangeException(nameof(fault)),
            });
        }
        var original = Hash(path);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        var valid = fault is "valid" or "unread" or "lagging";
        Assert.Equal(valid ? PilotPhase.Stable : PilotPhase.Deferred, result.Phase);
        Assert.Equal((valid ? setup.Candidate : setup.Baseline).Digest, result.Selected.Digest);
        Assert.Equal(original, Hash(path));
    }

    [Theory]
    [InlineData("orphan")]
    [InlineData("projection")]
    [InlineData("extra-receipt")]
    [InlineData("ticket-trigger")]
    [InlineData("history-trigger")]
    [InlineData("catalog-trigger")]
    public async Task ManagedTransactionSnapshotDefersInconsistentHistory(string fault)
    {
        using var setup = new ManagedSetup();
        var kept = await PrepareManagedSnapshot(setup, 4, mixed: true);
        var profile = setup.Profiles.Single().Profile;
        var path = Path.Combine(profile, "copy-history.db");
        if (fault == "orphan")
        {
            path = Path.Combine(profile, $"undo-{Guid.NewGuid():N}.kept");
            File.WriteAllText(path, "unclassified");
        }
        else if (fault.EndsWith("-trigger", StringComparison.Ordinal))
        {
            var queue = Path.Combine(profile, "transfer-queue");
            var operation = Path.GetFileNameWithoutExtension(kept)["undo-".Length..];
            if (fault == "ticket-trigger") path = Path.Combine(queue, operation + ".queue");
            if (fault == "catalog-trigger") path = Path.Combine(queue, "copy-index.db");
            using var db = new LocalDatabase(path, setup.Ct);
            db.Execute(fault switch
            {
                "ticket-trigger" => "CREATE TRIGGER drift AFTER UPDATE ON copy_attempt BEGIN DELETE FROM copy_stage; END",
                "history-trigger" => "CREATE TRIGGER drift AFTER INSERT ON copy_history BEGIN DELETE FROM copy_history; END",
                "catalog-trigger" => "CREATE TRIGGER drift AFTER INSERT ON changes BEGIN DELETE FROM changes; END",
                _ => throw new ArgumentOutOfRangeException(nameof(fault)),
            });
        }
        else
        {
            using var db = new LocalDatabase(path, setup.Ct);
            db.Execute(fault == "projection" ? "UPDATE copy_history SET reason='unexpected' WHERE source LIKE '%plain.bin'" :
                """
                INSERT INTO copy_history
                SELECT 'extra', 'unregistered', attempt_id, intent_digest, status, source, destination,
                       revision, source_revision, sequence, reason, undo_eligible
                FROM copy_history LIMIT 1
                """);
            Assert.Equal(1, db.Changes);
        }
        var damaged = Hash(path);
        var revision = FileRevision.Read(kept);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.Equal(PilotPhase.Deferred, result.Phase);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(damaged, Hash(path));
        Assert.Equal(revision, FileRevision.Read(kept));
    }
}
