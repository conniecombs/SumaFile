using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData("resume")]
    [InlineData("cancel")]
    [InlineData("restart")]
    public async Task EnginePilotPauseRequiresTheWorkerAndSurvivesControllerLoss(string action)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        const string name = "paused.bin";
        var id = f.Reserve(name);
        var operation = id.ToString("N");
        var hash = Hash(f.Input(name));
        var pauseId = Guid.NewGuid().ToString("N");
        var resumeId = Guid.NewGuid().ToString("N");
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, operation);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var first = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        using var engine = Process.GetProcessById(first.EngineId);
        _ = engine.SafeHandle;
        var initial = await first.Client.GetLocalCopyAdmissionAsync(ct);
        var open = await first.Client.SetLocalCopyAdmissionAsync(first.Epoch, Guid.NewGuid().ToString("N"),
            initial.Version, false, ct);
        var pending = f.Submit(first.Client, id, name, ct);
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        if (pending.IsCompleted) await pending;
        Assert.False(pending.IsCompleted);

        LocalCopyPause requested;
        await using (var controller = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            var client = controller.Client;
            var ready = await client.GetLocalCopyPauseAsync(first.Epoch, operation, ct);
            Assert.True(ready.Active && !ready.Requested && !ready.Paused);
            Assert.Equal(0, ready.Version);
            await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyPauseAsync("stale", operation, pauseId, 0, true, ct));
            requested = await client.SetLocalCopyPauseAsync(first.Epoch, operation, pauseId, 0, true, ct);
            // The worker is still on the fixture barrier. The durable request alone cannot report a pause.
            Assert.Equal(ready with { Version = 1, Requested = true }, requested);
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(first.Epoch, operation, pauseId, 1, ct));
        }
        File.Delete(marker);
        await using var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        LocalCopyPause parked;
        while (!(parked = await peer.Client.GetLocalCopyPauseAsync(first.Epoch, operation, ct)).Paused)
        {
            Assert.True(parked.Requested && !pending.IsCompleted);
            await Task.Delay(10, ct);
        }
        Assert.Equal(requested with { Paused = true }, parked);
        Assert.Equal(parked, await peer.Client.SetLocalCopyPauseAsync(first.Epoch, operation, pauseId, 0, true, ct));
        await Assert.ThrowsAsync<IpcException>(() => peer.Client.SetLocalCopyPauseAsync(first.Epoch, operation, pauseId, 1, false, ct));
        await Assert.ThrowsAsync<IpcException>(() => peer.Client.SetLocalCopyPauseAsync(first.Epoch, operation, resumeId, 0, false, ct));
        using (var build = new PilotGeneration(root))
        {
            Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
            var restoredAdmission = await peer.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.Equal(open.Version + 2, restoredAdmission.Version);
            Assert.False(restoredAdmission.Frozen || restoredAdmission.Drained);
            open = restoredAdmission;
        }
        var frozen = await peer.Client.SetLocalCopyAdmissionAsync(first.Epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(frozen.Frozen && !frozen.Drained);
        using (var build = new PilotGeneration(root))
        {
            Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
            Assert.Equal(frozen, await peer.Client.GetLocalCopyAdmissionAsync(ct));
        }
        await Assert.ThrowsAsync<IpcException>(() => peer.Client.ShutdownAsync(ct));
        var accepted = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
        Assert.Equal("accepted", accepted.State);
        Assert.Single((await peer.Client.GetLocalCopyPageAsync(first.Epoch, 0, 0, 64, ct)).Entries);
        Assert.False(pending.IsCompleted);
        Assert.False(File.Exists(f.Output(name)));
        if (action == "restart")
        {
            engine.Kill(entireProcessTree: false);
            await engine.WaitForExitAsync(ct);
            Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => pending)).Kind);
        }
        else if (action == "cancel")
        {
            Assert.True(await peer.Client.CancelLocalCopyAsync(first.Epoch, operation, Guid.NewGuid().ToString("N"), 1, ct));
            Assert.Equal("cancelledBeforeStart", (await pending).Reason);
        }
        else
        {
            var resumed = await peer.Client.SetLocalCopyPauseAsync(first.Epoch, operation, resumeId, 1, false, ct);
            Assert.Equal(parked with { Requested = false, Paused = false, Version = 2 }, resumed);
            Assert.Equal("published", (await pending).Reason);
        }

        await using var restored = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var current = restored.Client;
        Assert.Equal(action == "restart", restored.Epoch != first.Epoch);
        var inactive = await current.GetLocalCopyPauseAsync(restored.Epoch, operation, ct);
        Assert.False(inactive.Active || inactive.Requested || inactive.Paused);
        Assert.Equal(action == "resume" ? 2 : 1, inactive.Version);
        if (action == "restart")
        {
            await Assert.ThrowsAsync<IpcException>(() => current.SetLocalCopyPauseAsync(first.Epoch,
                operation, pauseId, 0, true, ct));
            await Assert.ThrowsAsync<IpcException>(() => current.SetLocalCopyPauseAsync(restored.Epoch,
                Guid.NewGuid().ToString("N"), pauseId, 0, true, ct));
        }
        Assert.Equal(inactive, await current.SetLocalCopyPauseAsync(restored.Epoch, operation, pauseId, 0, true, ct));
        await Assert.ThrowsAsync<IpcException>(() => current.SetLocalCopyPauseAsync(restored.Epoch, operation,
            Guid.NewGuid().ToString("N"), inactive.Version, false, ct));
        var terminal = await LocalCopyPilot.ReadSnapshotAsync(current, f.Profile, id, ct);
        Assert.Equal(action switch { "resume" => "completed", "cancel" => "failed", _ => "needsReview" }, terminal.State);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(current, f.Profile, 1, ct));
        f.CheckHistory(1, action == "resume" ? 1 : 0);
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.Equal(action == "resume", File.Exists(f.Output(name)));
        if (action == "resume") Assert.Equal(hash, Hash(f.Output(name)));
        if (action == "restart")
        {
            // An interrupted attempt keeps its review claim. Only the test job can retire this fixture.
            Assert.Equal("interrupted", terminal.Receipt?.Reason);
            using var recovered = Process.GetProcessById(restored.EngineId);
            _ = recovered.SafeHandle;
            job.Dispose();
            await recovered.WaitForExitAsync(ct);
        }
        else
        {
            Assert.True((await current.GetLocalCopyAdmissionAsync(ct)).Drained);
            await current.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(f.Root, recursive: true); break; }
            catch (IOException) when (attempt < 40) { await Task.Delay(50, ct); }
        }
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotLastAllowedResumeLeavesCancellationAvailable(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        const string name = "bounded.bin";
        var id = f.Reserve(name);
        var operation = id.ToString("N");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, operation);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var client = session.Client;
        var epoch = session.Epoch;
        var initial = await client.GetLocalCopyAdmissionAsync(ct);
        var open = await client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"), initial.Version, false, ct);
        var pending = LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        Assert.False(pending.IsCompleted);
        for (var version = 0; version < 64; version++)
        {
            var state = await client.SetLocalCopyPauseAsync(epoch, operation, Guid.NewGuid().ToString("N"),
                version, version % 2 == 0, ct);
            Assert.Equal(version + 1, state.Version);
            Assert.False(state.Paused);
        }
        await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyPauseAsync(epoch, operation,
            Guid.NewGuid().ToString("N"), 64, true, ct));
        var ready = await client.GetLocalCopyPauseAsync(epoch, operation, ct);
        Assert.True(ready.Active && !ready.Requested);
        if (cancel)
            Assert.True(await client.CancelLocalCopyAsync(epoch, operation, Guid.NewGuid().ToString("N"), 1, ct));
        File.Delete(marker);
        Assert.Equal(cancel ? "cancelledBeforeStart" : "published", (await pending).Reason);
        Assert.Equal(!cancel, File.Exists(f.Output(name)));
        f.CheckHistory(1, cancel ? 0 : 1);
        var frozen = await client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"), open.Version, true, ct);
        Assert.True(frozen.Frozen && frozen.Drained);
        await client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("hold-after-acceptance")]
    [InlineData("hold-before-promotion")]
    public async Task SingleConnectionAdapterCannotParkAWorkerWithoutAReconnectPath(string cut)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var f = new ProfileFixture();
        const string name = "adapter.bin";
        var id = f.Reserve(name);
        var operation = id.ToString("N");
        var marker = Path.Combine(f.Profile, cut == "hold-before-promotion" ? "promotion.ready" : "acceptance.ready");
        var publications = await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var pending = f.Submit(client, id, name, ct);
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.False((await client.GetLocalCopyPauseAsync(epoch, operation, ct)).Active);
            await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyPauseAsync(epoch, operation,
                Guid.NewGuid().ToString("N"), 0, true, ct));
            File.Delete(marker);
            Assert.Equal("completed", (await pending).Status);
        }, ct, shared: true);
        Assert.Equal(1, publications);
        Directory.Delete(f.Root, recursive: true);
    }
}
