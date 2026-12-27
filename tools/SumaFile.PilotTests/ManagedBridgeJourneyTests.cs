using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [BridgeTheory]
    [InlineData("0.8.0")]
    [InlineData("0.8.5")]
    public async Task ManagedTransactionJourneyJ6BridgeRepairAndUpgradeProtectUserData(string version)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(hold: true, incremental: true);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var original = setup.PrepareLegacy(version, alternate: true);
        var files = PilotBridge.Files(original).Select(name => Path.Combine(setup.Legacy, name))
            .Append(setup.Registry).ToDictionary(path => path, Hash);
        var source = Hash(f.Input("active.txt"));

        await DisconnectDuringCopyAsync(setup, f, (client, _) => OpenManagedAdmission(client, ct));
        var failed = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.ApproveBridge(), ct,
            cut: phase =>
            {
                if (phase != PilotPhase.Draining) return;
                // Model a competing uninstall by requesting its exclusive handles.
                // The inert legacy fixture never executes an uninstaller.
                Assert.False(File.Exists(f.Output("active.txt")));
                Assert.Throws<IOException>(() => File.Open(Path.Combine(setup.Legacy, "uninstall.exe"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                Assert.Throws<IOException>(() => FileRevision.AcquirePilotTransitionLock(setup.Root, "selection.lock"));
                File.Delete(Path.Combine(f.Profile, "acceptance.ready"));
            }, trialMode: "fail");
        Assert.True(failed.Phase == PilotPhase.RolledBack, failed.Result);
        Assert.Equal(setup.Baseline.Digest, failed.Selected.Digest);
        Assert.Null(failed.Registration);
        var owner = Assert.Single(failed.Evidence);
        Assert.Equal(setup.Held.ToString("N"), Assert.Single(owner.InFlight!));
        Assert.Equal(2, owner.ReceiptWatermark);
        Assert.True(owner.Exited);
        Assert.Equal(source, Hash(f.Output("active.txt")));

        await setup.LaunchAsync(f);
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(session.Client, f.Profile, 1, ct));
        f.CheckHistory(1, 1);
        Assert.Equal(0, await setup.LaunchBridgeAsync(setup.ApproveBridge()));
        var registration = Assert.IsType<PilotManagedRegistration>(setup.Install.Read().Registration);
        Assert.Equal(original, registration.Original);

        // Exercise manual repair from the staged fixture. A damaged selection
        // must stay closed until the restored bytes pass the signed inventory.
        var selected = Path.Combine(setup.Root, "generations", setup.Candidate.Digest, PilotInventory.DataFile);
        File.WriteAllText(selected, "damaged");
        Assert.Empty(await setup.ResolveAsync(registration.DesktopShortcut, expectedExit: 3));
        File.Copy(Path.Combine(setup.Build.Root, "trial-source", PilotInventory.DataFile), selected, overwrite: true);
        Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(registration.StartMenuShortcut));

        await setup.LaunchAsync(f);
        var upgrade = setup.Stage(3);
        var consent = setup.Install.Consent(upgrade, DateTimeOffset.UtcNow.AddMinutes(2));
        var result = await setup.Install.ActivateAsync(setup.Build, upgrade, consent, ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        Assert.Equal(registration, result.Registration);
        Assert.Equal(upgrade.Digest, await setup.ResolveAsync(registration.DesktopShortcut));
        Assert.All(setup.Supervisors, supervisor => Assert.True(supervisor.HasExited));

        // Withdraw only this disposable root. Neither a stale launch nor a
        // shortcut may recreate it. Restore the same tree to check its data.
        var offline = setup.Root + "-offline";
        Directory.Move(setup.Root, offline);
        Assert.Empty(await setup.ResolveAsync(registration.StartMenuShortcut, expectedExit: 3));
        var error = await Record.ExceptionAsync(() => setup.LaunchAsync(f));
        Assert.True(error is IOException or InvalidDataException, error?.ToString());
        Assert.False(Directory.Exists(setup.Root));
        Directory.Move(offline, setup.Root);
        Assert.Equal(upgrade.Digest, await setup.ResolveAsync(registration.StartMenuShortcut));
        foreach (var (path, digest) in files) Assert.Equal(digest, Hash(path));
        Assert.Equal(source, Hash(f.Input("active.txt")));
        Assert.Equal(source, Hash(f.Output("active.txt")));
        f.CheckHistory(1, 1);
    }
}
