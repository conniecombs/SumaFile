using SimpleFile.Core;
using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private static async Task<PilotEndpoint> LoseSupervisorAsync(PilotGeneration build, CancellationToken ct)
    {
        var before = PilotEndpoint.Read(BackgroundTransfers.Profile, build.Digest)!;
        using var supervisor = before.OpenBackgroundSupervisor()!;
        Assert.False(supervisor.HasExited);
        supervisor.Kill();
        await supervisor.WaitForExitAsync(ct);
        return before;
    }

    [StagedFact]
    public async Task MonitorAdoptsTheFrozenEngineWithoutReopeningAdmission()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "monitor-adoption");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        var profile = BackgroundTransfers.Profile;
        var input = Directory.CreateDirectory(Path.Combine(root, "adopt-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "adopt-output")).FullName;
        var source = Path.Combine(input, "observed.bin");
        var target = Path.Combine(output, "observed.bin");
        WriteSample(source);
        using var original = File.OpenRead(source);
        var hash = SHA256.HashData(original);
        await using var sender = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var peer = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        var id = LocalCopyPilot.ReserveShared(profile, source, target);
        var key = id.ToString("N");
        var send = sender.Client.SubmitLocalCopyAsync(key, source, target, ct);
        await ParkAsync(peer, key, send, ct);
        var admission = await peer.Client.GetLocalCopyAdmissionAsync(ct);
        var frozen = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
            admission.Version, true, ct);
        Assert.True(frozen.Frozen && !frozen.Drained);

        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            using var window = await LaunchWindowAsync(build.Root, input, output, WindowProbe.Frozen, containment, ct);
            var before = await LoseSupervisorAsync(build, ct);
            // No second launcher or explicit refresh. Only the original
            // desktop can observe this exit and start the adopting process.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (PilotEndpoint.Read(profile, build.Digest)!.Supervisor == before.Supervisor)
                await Task.Delay(50, timeout.Token);
            var adopted = PilotEndpoint.Read(profile, build.Digest)!;
            Assert.Equal(peer.EngineId, adopted.Pid);
            Assert.Equal(peer.Epoch, adopted.Epoch);
            Assert.True(adopted.HasBackgroundSupervisor());
            await VerifyWindowAsync(window, build.Root, containment, "-ResumeFrozen", ct);
            await send.WaitAsync(ct);
            Assert.True(window.CloseMainWindow());
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
            Checked("desktop adoption");
        }
        else
        {
            await using var monitor = new BackgroundMonitor(false, containment);
            var first = await monitor.UpdateAsync(true, null, ct);
            await LoseSupervisorAsync(build, ct);
            var next = await monitor.UpdateAsync(false, null, ct);
            Assert.Equal(first.Epoch, next.Epoch);
            var paused = Assert.Single(next.Copies);
            Assert.True(next.Frozen && paused.CanPauseOrResume);
            await monitor.UpdateAsync(true, (owner, token) => owner.ControlAsync(paused, false, token), ct);
        }
        var result = await send.WaitAsync(ct);
        Assert.Equal("published", result.Reason);
        Assert.Equal(result, await LocalCopyPilot.GetReceiptAsync(peer.Client, profile, id, ct));
        var settled = await peer.Client.GetLocalCopyAdmissionAsync(ct);
        Assert.True(settled.Frozen && settled.Drained);
        Assert.Equal(frozen.Version, settled.Version);
        using var published = File.OpenRead(target);
        Assert.Equal(hash, SHA256.HashData(published));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    [StagedFact]
    public async Task MonitorWaitsForTheSameSupervisorAfterOnlyTheEngineDies()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "engine-only");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        var profile = BackgroundTransfers.Profile;
        await using var monitor = new BackgroundMonitor(false, containment);
        var first = await monitor.UpdateAsync(true, null, ct);
        await using (var peer = await PilotRuntime.ConnectAsync(build.Root, profile, ct))
        {
            var open = await peer.Client.GetLocalCopyAdmissionAsync(ct);
            await peer.Client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"), open.Version, true, ct);
        }
        var before = PilotEndpoint.Read(profile, build.Digest)!;
        using var supervisor = before.OpenBackgroundSupervisor()!;
        using var engine = before.OpenEngine(build.Root)!;
        engine.Kill();
        await engine.WaitForExitAsync(ct);

        // Even an action that performs work before its first RPC must be fenced.
        await Assert.ThrowsAsync<IOException>(() => monitor.UpdateAsync(true,
            (_, _) => throw new InvalidOperationException("Stale command executed."), ct));
        var recovered = await monitor.UpdateAsync(false, null, ct);
        Assert.True(recovered.Frozen);
        Assert.NotEqual(first.Epoch, recovered.Epoch);
        Assert.NotEqual(first.EngineId, recovered.EngineId);
        Assert.False(supervisor.HasExited);
        var after = PilotEndpoint.Read(profile, build.Digest)!;
        Assert.Equal(before.Supervisor, after.Supervisor);
        Assert.Equal(before.SupervisorCreated, after.SupervisorCreated);
        Assert.Equal(recovered.Epoch, after.Epoch);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    [StagedFact]
    public async Task MonitorRecoversBothDeathsOnceWithoutReplayingCommands()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "both-lost");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        var profile = BackgroundTransfers.Profile;
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "lost-input")).FullName, "both.bin");
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "lost-output")).FullName, "both.bin");
        WriteSample(source);
        var revision = FileRevision.Read(source);
        await using var monitor = new BackgroundMonitor(false, containment);
        var first = await monitor.UpdateAsync(true, null, ct);
        await using var sender = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        await using var peer = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        var id = LocalCopyPilot.ReserveShared(profile, source, target);
        var key = id.ToString("N");
        var send = sender.Client.SubmitLocalCopyAsync(key, source, target, ct);
        await ParkAsync(peer, key, send, ct);
        var before = await LoseSupervisorAsync(build, ct);
        using var engine = before.OpenEngine(build.Root)!;
        engine.Kill();
        await engine.WaitForExitAsync(ct);
        Assert.NotNull(await Record.ExceptionAsync(() => send.WaitAsync(ct)));
        await Assert.ThrowsAsync<IOException>(() => monitor.UpdateAsync(true,
            (_, _) => throw new InvalidOperationException("Stale command executed."), ct));
        var recovered = await monitor.UpdateAsync(false, null, ct);
        Assert.NotEqual(first.Epoch, recovered.Epoch);
        var review = Assert.Single(recovered.Copies);
        Assert.Equal(id, review.Id);
        Assert.True(review.RequiresReview && !review.UndoEligible && !review.Active);
        var acknowledged = await monitor.UpdateAsync(true, (owner, token) => owner.PreserveAsync(review, token), ct);
        Assert.False(Assert.Single(acknowledged.Copies).RequiresReview);
        await using var check = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        var snapshot = await LocalCopyPilot.ReadSnapshotAsync(check.Client, profile, id, ct);
        Assert.Equal(1, snapshot.ReceiptCount);
        Assert.Equal("needsReview", snapshot.State);
        Assert.True(snapshot.Acknowledged);
        Assert.False(File.Exists(target));
        Assert.Equal(revision, FileRevision.Read(source));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    [StagedFact]
    public async Task InterruptedStopCannotThawFromTheExitCodeOrAnOlderRelease()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "interrupted-stop");
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        foreach (var previousRelease in new[] { false, true })
        {
            using (WriterModeGate.EnterBackground())
            {
                await using var active = await BackgroundRuntime.OpenAsync(ct, containment);
                Assert.False((await active.Client.GetLocalCopyAdmissionAsync(ct)).Frozen);
                // Lose the caller after both processes retire, immediately
                // before it can publish the new ordinary release.
                using var transition = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
                using var certificate = await PilotMaintenance.TryAcquireAsync(build, profile, ct);
                Assert.NotNull(certificate);
                Assert.Equal(0, PilotEndpoint.Read(profile, build.Digest)!.LastExitCode);
                Assert.Equal(previousRelease, File.Exists(Path.Combine(profile, "ordinary-release.sha256")));
            }
            Assert.Throws<IOException>(WriterModeGate.EnterOrdinary);
            using (WriterModeGate.EnterBackground())
            {
                await using var monitor = new BackgroundMonitor(false, containment);
                var frozen = await monitor.UpdateAsync(false, null, ct);
                Assert.True(frozen.Frozen, "A clean exit alone cannot confirm the previous stop.");
                var resumed = await monitor.UpdateAsync(true, (owner, token) => owner.ResumeAdmissionAsync(frozen, token), ct);
                Assert.False(resumed.Frozen);
                Assert.True(await BackgroundRuntime.StopAsync(ct));
            }
            using var ordinary = WriterModeGate.EnterOrdinary();
        }
    }

    [StagedFact]
    public async Task MonitorLimitsSupervisorLossAndRespectsCleanStops()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "monitor-budget");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        await using var monitor = new BackgroundMonitor(false, containment);
        var original = await monitor.UpdateAsync(true, null, ct);
        for (var i = 0; i < 2; ++i)
        {
            await LoseSupervisorAsync(build, ct);
            Assert.Equal(original.Epoch, (await monitor.UpdateAsync(false, null, ct)).Epoch);
        }
        var lost = await LoseSupervisorAsync(build, ct);
        await Assert.ThrowsAsync<IOException>(() => monitor.UpdateAsync(false, null, ct));
        Assert.False(PilotEndpoint.Read(BackgroundTransfers.Profile, build.Digest)!.HasBackgroundSupervisor());
        using var survivor = lost.OpenEngine(build.Root)!;
        Assert.False(survivor.HasExited);
        await using var manual = new BackgroundMonitor(false, containment);
        Assert.Equal(original.Epoch, (await manual.UpdateAsync(true, null, ct)).Epoch);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await Assert.ThrowsAsync<IOException>(() => manual.UpdateAsync(false, null, ct));
        BackgroundRelease.RequireOrdinary();
        Assert.True(PilotEndpoint.Read(BackgroundTransfers.Profile, build.Digest)!.Retired);
    }
}
