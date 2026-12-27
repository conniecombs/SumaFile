using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("Trial", 1)]
    [InlineData("Committed", 2)]
    [InlineData("RollingBack", 2)]
    public async Task ManagedTransactionRecoversAroundAnAbandonedProbeShadow(string phase, long floor)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var profile = setup.Profiles.Single();
        await setup.SubmitAsync(profile);
        var consent = setup.Request();
        await InterruptAsync(setup, consent, phase + "Shadow");
        var pending = setup.Install.Read();
        Assert.Equal(phase, pending.Phase.ToString());
        Assert.False(pending.AllowsLaunch);

        var directory = Path.Combine(setup.Root, "shadows");
        var abandoned = Assert.Single(Directory.EnumerateFiles(directory));
        var original = FileRevision.Read(abandoned);
        var digest = Hash(abandoned);
        // Old versions named shadows after the consent. A file at either
        // location must never be mistaken for this rollback's evidence.
        var legacy = Path.Combine(directory, consent.Transaction + ".json");
        Assert.NotEqual(legacy, abandoned);
        File.WriteAllText(legacy, "previous run");

        var result = await setup.Install.RecoverAsync(setup.Build);
        Assert.True(result.Phase == PilotPhase.RolledBack, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(floor, result.SequenceFloor);
        var proof = Assert.Single(result.Evidence).RollbackProof;
        Assert.Equal(64, proof?.Length);
        var replay = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(proof, Assert.Single(replay.Evidence).RollbackProof);
        Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
        Assert.Equal(original, FileRevision.Read(abandoned));
        Assert.Equal(digest, Hash(abandoned));
        Assert.Equal("previous run", File.ReadAllText(legacy));
        Assert.Equal(Hash(profile.Input("example.txt")), Hash(profile.Output("example.txt")));
        await setup.LaunchAsync(profile);
    }

    [Theory]
    [InlineData("Trial", 1)]
    [InlineData("Committed", 2)]
    public async Task ManagedTransactionRequiresIntactPredecessorUntilAdmissionReopens(string phase, long floor)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var extra = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, "unrecognized.txt");
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
            cut: at =>
            {
                if (at.ToString() == phase) File.WriteAllText(extra, "keep this file");
            });
        Assert.Equal(PilotPhase.Rescue, result.Phase);
        Assert.False(result.AllowsLaunch);
        Assert.Equal(floor, result.SequenceFloor);
        Assert.Equal("keep this file", File.ReadAllText(extra));
        Assert.Equal(PilotPhase.Rescue, (await setup.Install.RecoverAsync(setup.Build)).Phase);
    }
}
