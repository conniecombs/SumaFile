using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DesktopSmoke]
    public async Task ManagedTransactionSettingsWindowClosesAndReopensOnTheSameDrain()
    {
        using var setup = new ManagedSetup();
        await PauseManagedCopyAsync(setup);
        var session = StageSettings(setup);
        await DriveUpdateWindowAsync(setup);
        var pending = session.Read();
        Assert.Equal(PilotPhase.Draining, pending.Phase);
        Assert.Equal(setup.Held, Assert.Single(pending.Transfers).Operation);
        Assert.NotNull(pending.Transaction);
        await DriveUpdateWindowAsync(setup, SettingsAction.Resume, pending.Transaction);
        var result = session.Read();
        Assert.Equal(pending.Transaction, result.Transaction);
        Assert.Equal(PilotPhase.Stable, result.Phase);
        Assert.Equal(setup.Candidate.Digest, setup.Install.Read().Selected.Digest);
        var profile = Assert.Single(setup.Profiles);
        Assert.Equal(Hash(profile.Input("active.txt")), Hash(profile.Output("active.txt")));
    }

    private sealed partial class ManagedSetup
    {
        internal async Task<ProfileFixture> StartPreparationJourneyAsync()
        {
            Deadline.CancelAfter(TimeSpan.FromSeconds(90));
            _ = await EnrollBundlesAsync(from: 2);
            var profile = Assert.Single(Profiles);
            var payload = new byte[16 * 1024 * 1024];
            new Random(5912).NextBytes(payload);
            File.WriteAllBytes(profile.Input("active.txt"), payload);
            Held = profile.Reserve("active.txt");
            await LaunchAsync(profile, Held.ToString("N"));
            return profile;
        }
    }

    [DesktopSmoke(delta: true)]
    public async Task ManagedTransactionSettingsSurvivesWindowLossDuringSignedPreparationAndCopy()
    {
        using var setup = new ManagedSetup();
        var f = await setup.StartPreparationJourneyAsync();
        var settings = setup.SettingsFeed();
        var ct = setup.Ct;
        var conflict = f.Reserve("occupied.txt");
        var occupied = f.Output("occupied.txt");
        File.WriteAllText(occupied, "existing contents");
        LocalCopyConflict? abandoned = null;
        string? epoch = null;
        await DisconnectDuringCopyAsync(setup, f, async (client, owner) =>
        {
            epoch = owner;
            await OpenManagedAdmission(client, ct);
            abandoned = await client.GetLocalCopyConflictAsync(owner, conflict.ToString("N"), ct);
        });
        Assert.NotNull(abandoned);
        var index = Path.Combine(setup.SettingsSource, setup.Candidate.Digest + ".json");
        // A sharing conflict holds the worker after authentication and
        // before any payload. No lock is taken on the transfer profile.
        using (File.Open(index, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await DriveUpdateWindowAsync(setup, SettingsAction.Prepare);
            Assert.True(settings.Read().Preparing);
            Assert.False(settings.Read().CanReview);
            File.WriteAllText(occupied, "edited during download");
            File.Delete(Path.Combine(f.Profile, "acceptance.ready"));
            await using var observer = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
            Assert.Equal(epoch, observer.Epoch);
            var id = setup.Held.ToString("N");
            while ((await observer.Client.GetLocalCopySnapshotAsync(id, ct)).Receipt is null)
                await Task.Delay(10, ct);
            var published = await observer.Client.GetLocalCopySnapshotAsync(id, ct);
            Assert.Equal(1, published.ReceiptCount);
            Assert.False(published.Acknowledged);
            Assert.Equal(Hash(f.Input("active.txt")), Hash(f.Output("active.txt")));
            Assert.True(settings.Read().Preparing);
        }
        while (settings.Read().Preparing) await Task.Delay(50, ct);
        Assert.True(settings.Read().CanReview);
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
        var (copied, skipped) = await SettleLostCopyAsync(setup, f, conflict, abandoned);
        await DriveUpdateWindowAsync(setup, SettingsAction.Install);
        var state = setup.Install.Read();
        Assert.Equal(PilotPhase.Stable, state.Phase);
        Assert.Equal(setup.Candidate.Digest, state.Selected.Digest);
        await VerifyReactivatedCopyAsync(setup, f, state, conflict, copied, skipped);
    }

    private enum SettingsAction { Drain, Resume, Prepare, Install }

    private static async Task DriveUpdateWindowAsync(ManagedSetup setup, SettingsAction step = SettingsAction.Drain,
        string? transaction = null)
    {
        var start = WindowStart(setup.Build.Root, "--copy-pilot");
        start.ArgumentList.Add("--update-settings");
        start.Environment["SUMAFILE_PILOT_UPDATE_ROOT"] = setup.Root;
        using var window = Process.Start(start)!;
        setup.Job.Assign(window);
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            WorkingDirectory = setup.Build.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(AppContext.BaseDirectory, "smoke-update-settings.ps1"), "-OwnerId", window.Id.ToString(),
                "-Created", window.StartTime.ToFileTimeUtc().ToString(), "-Step", step.ToString() },
        };
        if (transaction is not null)
        {
            command.ArgumentList.Add("-Transaction");
            command.ArgumentList.Add(transaction);
        }
        using var probe = Process.Start(command)!;
        setup.Job.Assign(probe);
        var error = probe.StandardError.ReadToEndAsync(setup.Ct);
        await probe.WaitForExitAsync(setup.Ct);
        Assert.True(probe.ExitCode == 0, await error);
        if (step == SettingsAction.Prepare)
        {
            while (setup.Install.Read().Feed is null) await Task.Delay(10, setup.Ct);
            window.Kill();
            await window.WaitForExitAsync(setup.Ct);
            return;
        }
        Assert.True(window.CloseMainWindow());
        await window.WaitForExitAsync(setup.Ct);
        Assert.Equal(0, window.ExitCode);
    }
}
