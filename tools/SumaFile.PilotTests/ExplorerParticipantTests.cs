using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public async Task ManagedTransactionRejectsLiveExplorerAndRequiresConsentAfterItsExit()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(count: 2);
        var profile = setup.Profiles[1].Profile;
        var endpoint = PilotEndpoint.Read(profile, setup.Build.Digest)!;
        var prior = setup.Request();
        using var window = new PilotGeneration(setup.Build.Root);
        using (PilotExplorerParticipant.Join(profile, window, endpoint))
        {
            Assert.Throws<IOException>(() => setup.Request());
            await Assert.ThrowsAsync<IOException>(() =>
                setup.Install.ActivateAsync(setup.Build, setup.Candidate, prior, setup.Ct));
            Assert.Equal(PilotPhase.Stable, setup.Install.Read().Phase);
            Assert.All(setup.Supervisors, supervisor => Assert.False(supervisor.HasExited));
        }
        await Assert.ThrowsAsync<IOException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, prior, setup.Ct));
        var fresh = setup.Request();
        Assert.NotEqual(prior.Participants, fresh.Participants);
        var observed = false;
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, fresh, setup.Ct, phase =>
        {
            if (phase != PilotPhase.Quiescing) return;
            observed = true;
            using var late = new PilotGeneration(setup.Build.Root);
            Assert.Throws<IOException>(() => PilotExplorerParticipant.Join(profile, late, endpoint));
        });
        Assert.True(observed);
        Assert.Equal(PilotPhase.Stable, result.Phase);
        Assert.Equal(setup.Candidate.Digest, result.Selected.Digest);
        foreach (var proof in result.Evidence)
        {
            var f = setup.Profiles.Single(item => PilotEndpoint.Identity(item.Profile) == proof.ProfileId);
            using var barrier = PilotExplorerParticipant.Fence(f.Profile);
            Assert.True(proof.Exited);
            Assert.Equal(PilotExplorerParticipant.Proof(barrier), proof.ExplorerFence);
        }
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("replaced")]
    public async Task ManagedTransactionRejectsChangedExplorerFenceDuringRecovery(string scenario)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var path = Path.Combine(setup.Profiles.Single().Profile, PilotExplorerParticipant.Gate);
        await InterruptAsync(setup, setup.Request(), "Committed");
        File.Delete(path);
        if (scenario == "replaced") File.WriteAllBytes(path, new byte[16]);
        var recovered = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, recovered.Phase);
        Assert.False(recovered.AllowsLaunch);
        Assert.Equal(scenario == "replaced", File.Exists(path));
    }
}
