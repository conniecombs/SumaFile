using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Keep the managed owner alive while the unmanaged service restarts on
    // each volume. Both the visible and the parked output must be protected.
    [Fact]
    public async Task FixedNtfsPilotRemount()
    {
        var run = new FixedRemountRun();
        using var stage = FileRevision.HoldCopyFolder(run.Stage, exactLeaf: true);
        var install = Directory.CreateDirectory(Path.Combine(run.Stage, "pilot-install"));
        using var setup = new ManagedSetup(install.FullName);
        setup.Deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = setup.Ct;
        await setup.StartAsync();
        var managed = Assert.Single(setup.Profiles);
        var unmanaged = new ProfileFixture(stage: run.Stage);
        string original;
        EnrolledMove live;
        VerifiedMoveFixture parked;
        LocalCopyReceipt moved, undone;
        using (var image = run.PinImage())
        {
            original = image.Revision;
            Assert.NotEqual(FileRevision.Read(run.Stage).Split('.')[0], original.Split('.')[0]);
            live = new EnrolledMove(managed, nested: true, verified: true, output: run.Output(managed.Root));
            await using var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, managed.Profile, ct);
            var epoch = await OpenManagedAdmission(peer.Client, ct);
            moved = await live.Submit(peer.Client, epoch, ct);
            live.CheckVerified(moved, undone: false);
            parked = new VerifiedMoveFixture(true, unmanaged, run.Output(unmanaged.Root));
            undone = await parked.PublishAsync(undo: true);
            Assert.Equal(original.Split('.')[0], FileRevision.Read(live.Target).Split('.')[0]);
            Assert.Equal(original.Split('.')[0], FileRevision.Read(parked.Parked).Split('.')[0]);
        }
        using var fixture = parked;

        static (string, string) Snapshot(string path) => (FileRevision.Read(path), Hash(path));
        var retained = Snapshot(live.Retained);
        var restored = Snapshot(parked.Source);
        async Task RefuseBothAsync()
        {
            var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
            Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
            Assert.False(Assert.Single(state.Evidence).Exited);
            Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
            await parked.RunAsync(async (client, epoch, token) =>
            {
                var history = await client.GetLocalCopyHistoryAsync(epoch, parked.Operation, token);
                Assert.Equal("undone", history.State);
                await RefuseVerifiedMoveAsync(() => ApplyHistory(client, epoch, undone, HistoryCommand(), 1, "redo", token));
                Assert.Equal(history, await client.GetLocalCopyHistoryAsync(epoch, parked.Operation, token));
            });
            Assert.Equal(retained, Snapshot(live.Retained));
            Assert.Equal(restored, Snapshot(parked.Source));
            Assert.False(File.Exists(live.Source));
            Assert.False(File.Exists(parked.Retained));
        }

        await run.ExchangeAsync("prepared", "absent", ct);
        run.CheckAbsent();
        await RefuseBothAsync();
        run.CheckAbsent();

        await run.ExchangeAsync("checked-absent", "replacement", ct);
        using (var replacement = run.PinImage())
        {
            Assert.NotEqual(original.Split('.')[0], replacement.Revision.Split('.')[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(live.Target)!);
            Directory.CreateDirectory(Path.GetDirectoryName(parked.Parked)!);
            File.Copy(live.Retained, live.Target);
            File.Copy(parked.Source, parked.Parked);
            var visible = Snapshot(live.Target);
            var hidden = Snapshot(parked.Parked);
            await RefuseBothAsync();
            Assert.Equal(visible, Snapshot(live.Target));
            Assert.Equal(hidden, Snapshot(parked.Parked));
            Assert.False(File.Exists(live.Parked));
            Assert.False(File.Exists(parked.Target));
        }

        await run.ExchangeAsync("checked-replacement", "returned", ct);
        using var returned = run.PinImage(original);
        live.CheckVerified(moved, undone: false);
        parked.CheckFiles(true, true, undone.Revision);
        var accepted = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(accepted.Phase == PilotPhase.Stable, accepted.Result);
        Assert.Equal(setup.Candidate.Digest, accepted.Selected.Digest);
        await CheckVerifiedRelaunchAsync(setup, live, moved, 0);
        await parked.RunAsync(async (client, epoch, token) =>
        {
            Assert.Equal(undone, await LocalCopyPilot.GetReceiptAsync(client, parked.Profile, parked.Id, token));
            var history = await ApplyHistory(client, epoch, undone, HistoryCommand(), 1, "redo", token);
            Assert.Equal("restored", history.State);
            parked.CheckFiles(false, false, undone.Revision);
        });
        managed.CheckHistory(1, 1);
        unmanaged.CheckHistory(1, 1);
    }
}
