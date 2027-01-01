using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [BridgeTheory]
    [InlineData("missing-marker")]
    [InlineData("changed-marker")]
    [InlineData("selected-file")]
    public async Task ManagedTransactionBridgeReplayRequiresAUsableSelection(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(count: 2);
        setup.PrepareLegacy();
        var approval = setup.ApproveBridge();
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        var state = setup.Install.Read();
        var registration = Assert.IsType<PilotManagedRegistration>(state.Registration);
        var before = setup.SelectionBytes();
        // A shortcut has no preferred profile. Damage the last roster entry
        // to prove the resolver checks more than just the first one.
        var path = fault == "selected-file"
            ? Path.Combine(setup.Root, "generations", state.Selected.Digest, PilotInventory.DataFile)
            : Path.Combine(setup.Root, "profiles", state.Members[^1].Name, "profile", "pilot-member.bin");
        var original = File.ReadAllBytes(path);
        if (fault == "missing-marker") File.Delete(path);
        else
        {
            var damaged = original.ToArray();
            damaged[^1] ^= 1;
            File.WriteAllBytes(path, damaged);
        }

        Assert.Empty(await setup.ResolveAsync(registration.DesktopShortcut, expectedExit: 3));
        Assert.Empty(await setup.ResolveAsync(registration.StartMenuShortcut, expectedExit: 3));
        Assert.Equal(3, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(before, setup.SelectionBytes());

        File.WriteAllBytes(path, original);
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(state.Selected.Digest, await setup.ResolveAsync(registration.DesktopShortcut));
        Assert.Equal(before, setup.SelectionBytes());
    }

    [BridgeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionBridgeShortcutsFollowFeedSelectionAndRollback(bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(incremental: true);
        var profile = setup.Profiles.Single();
        var original = setup.PrepareLegacy(alternate: true);
        var approval = setup.ApproveBridge();
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        var registration = Assert.IsType<PilotManagedRegistration>(setup.Install.Read().Registration);
        Assert.Equal(original, registration.Original);

        await setup.LaunchAsync(profile);
        await setup.SubmitAsync(profile);
        var notes = Path.Combine(setup.Legacy, "plugins-data", "user.fixture", "notes.txt");
        File.WriteAllText(notes, "edited after the bridge");
        Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(registration.DesktopShortcut));
        Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(registration.StartMenuShortcut));

        var handler = setup.OfferUpdate();
        handler.Offer = handler.Offer with
        {
            Version = 2, DirectBases = [setup.Candidate.ManifestHash()],
        };
        using var feed = handler.Open();
        var report = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, true, setup.Ct);
        Assert.Equal("whole", report.Kind);
        Assert.Empty(handler.Requested);
        var release = report.Release;
        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var result = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(result.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), result.Result);
        var expected = rollback ? setup.Candidate.Digest : release.Digest;
        var recovered = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(release.Sequence, recovered.SequenceFloor);
        Assert.Equal(expected, recovered.Selected.Digest);
        Assert.Equal(registration, recovered.Registration);
        Assert.Equal(2, recovered.Evidence.Single().ReceiptWatermark);
        Assert.Equal(expected, await setup.ResolveAsync(registration.DesktopShortcut));
        Assert.Equal(expected, await setup.ResolveAsync(registration.StartMenuShortcut));

        // Even after rollback to the same target, the old bridge approval
        // must not authorize another install or overwrite current user data.
        var settled = setup.SelectionBytes();
        Assert.NotEqual(0, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(settled, setup.SelectionBytes());
        Assert.Equal("edited after the bridge", File.ReadAllText(notes));
        Assert.Equal(Hash(profile.Input("example.txt")), Hash(profile.Output("example.txt")));
    }
}
