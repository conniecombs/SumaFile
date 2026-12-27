using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DeltaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionDeltaFeedRequiresFreshConsent(bool withdraw)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync(from: 2);
        using var feed = handler.Open();
        await setup.LaunchAsync(setup.Profiles.Single());
        var stage = await setup.FetchPackagesAsync(feed);
        Assert.Equal("delta", stage.Kind);
        var consent = setup.Install.Consent(stage.Release, DateTimeOffset.UtcNow.AddMinutes(2));
        Task<PilotSelection> Activate() =>
            setup.Install.ActivateFeedAsync(setup.Build, feed, stage.Release, consent, setup.Ct);
        if (withdraw)
        {
            handler.Offer = handler.Offer with { Held = true };
            await Assert.ThrowsAsync<InvalidDataException>(Activate);
            Assert.True(setup.Install.Read().Feed!.Held);
            Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
            handler.Offer = handler.Offer with { Held = false };
            await Assert.ThrowsAsync<InvalidDataException>(Activate);
            return;
        }

        var selected = await Activate();
        Assert.True(selected.Phase == PilotPhase.Stable, selected.Result);
        Assert.Equal(stage.Release.Digest, selected.Selected.Digest);
        Assert.Equal(setup.Baseline.Digest, selected.Predecessor?.Digest);
        var bytes = handler.ResponseBytes;
        var replay = await Activate();
        Assert.Equal(selected.Revision, replay.Revision);
        Assert.Equal(bytes, handler.ResponseBytes);
        Assert.Single(handler.Requested);
    }

    [DeltaTheory]
    [InlineData("Quiescing", PilotInventory.DataFile)]
    [InlineData("Draining", PilotInventory.Executable)]
    [InlineData("Ready", PilotInventory.DataFile)]
    [InlineData("Trial", PilotInventory.Executable)]
    [InlineData("Committed", PilotInventory.DataFile)]
    [InlineData("RollingBack", PilotInventory.Executable)]
    public async Task ManagedTransactionJourneyJ5RepairsBaseBeforeRecoveringActivation(string at, string component)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync(from: 2);
        using var feed = handler.Open();
        var profile = setup.Profiles.Single();
        await setup.LaunchAsync(profile);
        await setup.SubmitAsync(profile);
        var output = FileRevision.Read(profile.Output("example.txt"));
        var damaged = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, component);
        var original = File.ReadAllBytes(damaged);
        File.WriteAllBytes(damaged, new byte[original.Length]);

        var stage = await setup.FetchPackagesAsync(feed);
        Assert.Equal("full", stage.Kind);
        Assert.Equal("No verified base", stage.FallbackReason);
        Assert.Equal(setup.Plans.Plans.Single(p => p.Kind == "full").Sha256, Assert.Single(handler.Requested));
        using (var candidate = stage.Release.Verify(setup.Root, setup.Publisher, 2)) setup.AssertTarget(candidate);
        PilotConsent Consent() => setup.Install.Consent(stage.Release, DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Throws<InvalidDataException>(() => Consent());

        // A full payload repairs only the candidate. Restore the fixture's
        // exact predecessor independently before allowing rollback or consent.
        File.WriteAllBytes(damaged, original);
        var consent = Consent();
        // The fresh coordinator rereads the signed head, persists the phase
        // and exits without running its finally blocks or returning a result.
        var settings = setup.SettingsFeed();
        await InterruptAsync(setup, consent, at, stage.Release);
        var pending = setup.Install.Read();
        Assert.Equal(at, pending.Phase.ToString());
        Assert.False(pending.AllowsLaunch);
        Assert.Throws<IOException>(() => profile.Reserve("late.txt"));

        var recovery = settings.ReviewRecovery(consent.Transaction);
        var status = await settings.ExecuteAsync(recovery, setup.Job);
        var recovered = setup.Install.Read();
        Assert.Equal(recovered.Phase, status.Phase);
        Assert.Equal(consent.Transaction, status.Transaction);
        Assert.False(status.CanRecover);
        Assert.Equal(at is "Quiescing" or "Draining" ? PilotPhase.Deferred : PilotPhase.RolledBack, recovered.Phase);
        Assert.True(recovered.AllowsLaunch);
        Assert.Equal(setup.Baseline.Digest, recovered.Selected.Digest);
        Assert.Equal(at is "Committed" or "RollingBack" ? 5 : 2, recovered.SequenceFloor);
        Assert.Equal(pending.Feed, recovered.Feed);
        Assert.Equal(output, FileRevision.Read(profile.Output("example.txt")));
        using var previous = recovered.Selected.Verify(setup.Root, setup.Publisher, 1);
        using var target = stage.Release.Verify(setup.Root, setup.Publisher, 2);
        setup.AssertTarget(target);
        Assert.Equal(original, File.ReadAllBytes(damaged));
    }
}
