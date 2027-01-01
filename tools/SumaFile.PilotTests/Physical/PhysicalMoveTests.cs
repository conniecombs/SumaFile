using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1_048_583, true, false)]
    [InlineData(8_388_609, false, true)]
    [InlineData(131_073, true, true)]
    public async Task PhysicalVerifiedMoveSurvivesHandoff(int bytes, bool undo, bool rollback)
    {
        using var roots = new PhysicalMoveRoots();
        var install = Directory.CreateDirectory(Path.Combine(roots.Source, "pilot-install"));
        using var setup = new ManagedSetup(install.FullName);
        await setup.StartAsync();
        var files = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var payload = new byte[bytes];
        new Random(713).NextBytes(payload);
        var move = new EnrolledMove(files, nested: true, verified: true, roots.Output(files.Root), payload);
        LocalCopyReceipt receipt;
        await using (var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, files.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(peer.Client, ct);
            receipt = await move.Submit(peer.Client, epoch, ct);
            move.CheckVerified(receipt, undone: false);
            Assert.NotEqual(move.Original.Split('.')[0], FileRevision.Read(move.Target).Split('.')[0]);
            Assert.Equal(receipt, await move.Submit(peer.Client, epoch, ct));
            if (undo) await ApplyHistory(peer.Client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
        }

        move.CheckVerified(receipt, undo);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Equal(10, evidence.MaxTicketVersion);
        Assert.Equal(64, evidence.TrialProof?.Length);
        Assert.Equal(64, (rollback ? evidence.RollbackProof : evidence.StartupProof)?.Length);
        move.CheckVerified(receipt, undo);
        await CheckVerifiedRelaunchAsync(setup, move, receipt, undo ? 1 : 0);
        files.CheckHistory(1, 1);
    }

    [Theory]
    [InlineData("after-promotion", true)]
    [InlineData("before-source-retirement", true)]
    [InlineData("after-source-retirement", false)]
    [InlineData("after-receipt", false)]
    public async Task PhysicalVerifiedMoveReplaysInterruptedPublication(string cut, bool sourceVisible)
    {
        using var roots = new PhysicalMoveRoots();
        var files = new ProfileFixture(stage: roots.Source);
        using var move = new VerifiedMoveFixture(true, files, roots.Output(files.Root));
        await AssertVerifiedMoveInterruptionAsync(move, cut, sourceVisible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalVerifiedMoveKeepsLateOccupants(bool retention)
    {
        using var roots = new PhysicalMoveRoots();
        var files = new ProfileFixture(stage: roots.Source);
        using var move = new VerifiedMoveFixture(true, files, roots.Output(files.Root));
        await AssertVerifiedMoveCollisionAsync(move, retention);
    }
}
