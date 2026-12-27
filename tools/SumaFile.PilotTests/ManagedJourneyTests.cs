using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Lose the submitting connection after durable acceptance, before a reply.
    // The caller releases the engine at the desired point in the update.
    private static async Task DisconnectDuringCopyAsync(ManagedSetup setup, ProfileFixture f,
        Func<NamedPipeJsonClient, string, Task> prepare)
    {
        var ct = setup.Ct;
        Task<LocalCopyReceipt> pending;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            await prepare(session.Client, session.Epoch);
            pending = f.Submit(session.Client, setup.Held, "active.txt", ct);
            var ready = Path.Combine(f.Profile, "acceptance.ready");
            while (!File.Exists(ready) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
    }

    [Fact]
    public async Task ManagedTransactionJourneySignedPreparationSurvivesLostCopyAndConflictClient()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(hold: true);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var conflict = f.Reserve("occupied.txt");
        var operation = conflict.ToString("N");
        var occupied = f.Output("occupied.txt");
        File.WriteAllText(occupied, "existing contents");
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        LocalCopyConflict? abandoned = null;
        handler.OnSecondObject = async bytes =>
        {
            await DisconnectDuringCopyAsync(setup, f, async (client, epoch) =>
            {
                await OpenManagedAdmission(client, ct);
                abandoned = await client.GetLocalCopyConflictAsync(epoch, operation, ct);
            });
            File.WriteAllText(occupied, "edited during download");
            File.Delete(Path.Combine(f.Profile, "acceptance.ready"));
            return bytes;
        };
        var release = await setup.Install.StageFeedAsync(setup.Build, feed, true, ct);
        Assert.NotNull(abandoned);
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);

        var (copied, skipped) = await SettleLostCopyAsync(setup, f, conflict, abandoned);
        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var state = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(release.Digest, state.Selected.Digest);
        await VerifyReactivatedCopyAsync(setup, f, state, conflict, copied, skipped);
    }

    private static async Task<(LocalCopyReceipt, LocalCopyReceipt)> SettleLostCopyAsync(
        ManagedSetup setup, ProfileFixture f, Guid conflict, LocalCopyConflict abandoned)
    {
        var ct = setup.Ct;
        var operation = conflict.ToString("N");
        LocalCopyReceipt copied, skipped;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var client = session.Client;
            var epoch = session.Epoch;
            while ((await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, setup.Held, ct)).Receipt is null)
                await Task.Delay(10, ct);
            copied = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, setup.Held, ct);
            Assert.Equal("published", copied.Reason);
            Assert.Equal(copied, await f.Submit(client, setup.Held, "active.txt", ct));

            Task<LocalCopyReceipt> Skip(LocalCopyConflict review) => client.ResolveLocalCopyConflictAsync(
                epoch, operation, HistoryCommand(), review.ConflictId, review.Version, "skip", ct);
            var stale = await Assert.ThrowsAsync<IpcException>(() => Skip(abandoned));
            Assert.Contains("files changed", stale.Message, StringComparison.OrdinalIgnoreCase);
            var fresh = await client.GetLocalCopyConflictAsync(epoch, operation, ct);
            Assert.NotEqual(abandoned.DestinationRevision, fresh.DestinationRevision);
            skipped = await Skip(fresh);
            Assert.Equal("destinationExists", skipped.Reason);
            Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }
        return (copied, skipped);
    }

    private static async Task VerifyReactivatedCopyAsync(ManagedSetup setup, ProfileFixture f,
        PilotSelection state, Guid conflict, LocalCopyReceipt copied, LocalCopyReceipt skipped)
    {
        var ct = setup.Ct;
        var owner = Assert.Single(state.Evidence);
        Assert.True(owner.Exited);
        Assert.Equal(6, owner.FrozenThrough);
        Assert.Equal(6, owner.CatalogWatermark);
        Assert.Equal(5, owner.ReceiptWatermark);
        Assert.Equal(64, owner.StartupProof?.Length);

        await setup.LaunchAsync(f);
        await using var next = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        Assert.NotEqual(owner.Epoch, next.Epoch);
        Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(next.Client, f.Profile, 1, ct));
        Assert.Equal(copied, await LocalCopyPilot.GetReceiptAsync(next.Client, f.Profile, setup.Held, ct));
        Assert.Equal(skipped, await LocalCopyPilot.GetReceiptAsync(next.Client, f.Profile, conflict, ct));
        f.CheckHistory(2, 1);
        Assert.Equal(copied.Revision, FileRevision.Read(f.Output("active.txt")));
        Assert.Equal(Hash(f.Input("active.txt")), Hash(f.Output("active.txt")));
        Assert.Equal("edited during download", File.ReadAllText(f.Output("occupied.txt")));
    }

    [Fact]
    public async Task ManagedTransactionJourneyProtectsUnfinishedWorkUndoAndWorkspaceAcrossFailedTrial()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(hold: true);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var (pair, replacement, receipt) = await PublishReplacementAsync(setup);
        var commands = new SavedCommands(f);
        var unacknowledged = f.Reserve("unread.txt");
        Guid[] jobs = [replacement, unacknowledged, setup.Held];
        PilotWorkspaceCheckpoint.Save(f.Profile, new WorkspaceLayout
        {
            DualPaneEnabled = true, ActivePane = PaneId.Secondary,
            Primary = new() { Path = Path.Combine(f.Root, "input"), View = "tiles" },
            Secondary = new() { Path = Path.Combine(f.Root, "output") },
        }, jobs);
        var workspace = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName);
        var saved = Hash(workspace);

        await DisconnectDuringCopyAsync(setup, f, async (client, _) =>
        {
            var unread = await f.Submit(client, unacknowledged, "unread.txt", ct);
            Assert.Equal("published", unread.Reason);
            LocalCopyPilot.Project(f.Profile, unacknowledged, unread, ct);
        });
        // Settle the outstanding copy inside the fence. A newer ticket in this
        // profile requires all receipts to be projected and acknowledged.
        var deferred = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            cut: phase =>
            {
                if (phase == PilotPhase.Draining) File.Delete(Path.Combine(f.Profile, "acceptance.ready"));
            });
        Assert.True(deferred.Phase == PilotPhase.Deferred, deferred.Result);
        Assert.Equal(setup.Held.ToString("N"), Assert.Single(Assert.Single(deferred.Evidence).InFlight!));
        await using (var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            foreach (var id in jobs.Skip(1))
            {
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                Assert.Equal("published", snapshot.Receipt?.Reason);
                Assert.False(snapshot.Acknowledged);
            }
            Assert.Equal(7, await LocalCopyReplay.CatchUpAsync(peer.Client, f.Profile, 1, ct));
        }
        f.CheckHistory(3, 3);

        // Freeze legitimately updates the catalog. Compare bytes starting at
        // Ready, after every owner has exited and before the candidate runs.
        var queue = Path.Combine(f.Profile, "transfer-queue");
        var catalog = Path.Combine(queue, "copy-index.db");
        string[] Snapshot() => Directory.GetFiles(queue, "*.queue").Order(StringComparer.Ordinal)
            .Concat([catalog, Path.Combine(f.Profile, "copy-history.db"), workspace, commands.Database,
                pair.Retained(replacement, false), pair.Occupied, f.Output("unread.txt"), f.Output("active.txt")])
            .Select(Hash).ToArray();
        string[]? ready = null;
        var rollback = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            cut: phase => { if (phase == PilotPhase.Ready) ready = Snapshot(); }, trialMode: "fail");
        Assert.True(rollback.Phase == PilotPhase.RolledBack, rollback.Result);
        Assert.Equal(setup.Baseline.Digest, rollback.Selected.Digest);
        Assert.Equal(64, Assert.Single(rollback.Evidence).RollbackProof?.Length);
        Assert.NotNull(ready);
        Assert.Equal(ready, Snapshot());
        Assert.Equal(saved, Hash(workspace));
        var restored = PilotWorkspaceCheckpoint.Load(f.Profile);
        Assert.Equal(jobs, restored.OperationIds);
        Assert.Equal(PaneId.Secondary, restored.Layout?.ActivePane);
        Assert.Equal("tiles", restored.Layout?.Primary.View);
        commands.Check();

        await setup.LaunchAsync(f);
        await using (var next = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(next.Client, ct);
            Assert.Equal(9, await LocalCopyReplay.CatchUpAsync(next.Client, f.Profile, 1, ct));
            await ApplyHistory(next.Client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            pair.CheckReplacement(receipt, undone: true);
        }
        await AssertRescueAfterCatalogUpgradeAsync(setup, catalog);
        commands.Check();
        pair.CheckReplacement(receipt, undone: true);
        Assert.Equal(saved, Hash(workspace));
    }

    private static async Task AssertRescueAfterCatalogUpgradeAsync(ManagedSetup setup, string catalog)
    {
        await InterruptAsync(setup, setup.Request(), "Committed");
        Assert.Equal(PilotPhase.Committed, setup.Install.Read().Phase);
        // Simulate a future writer in the disposable catalog. No trial tool
        // has write access to the live profile.
        using (var writer = new LocalDatabase(catalog, setup.Ct))
            writer.Execute("CREATE TABLE future_jobs(id INTEGER PRIMARY KEY); INSERT INTO future_jobs VALUES(1); PRAGMA user_version=999;");
        var future = Hash(catalog);
        var rescue = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, rescue.Phase);
        Assert.False(rescue.AllowsLaunch);
        Assert.Equal(setup.Candidate.Digest, rescue.Selected.Digest);
        Assert.Equal(future, Hash(catalog));
    }
}
