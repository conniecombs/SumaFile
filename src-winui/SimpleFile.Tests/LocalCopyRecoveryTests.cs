using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public void PilotReadinessRequiresTwoMinutesOfConfirmedHealthAfterTheLastGap()
    {
        var health = new PilotReadiness();
        bool Observe(int seconds, bool ready = true) => health.Observe(TimeSpan.FromSeconds(seconds), ready);
        for (var t = 0; t < 120; t += 15) Assert.False(Observe(t));
        Assert.False(Observe(120, ready: false));
        Assert.False(Observe(135));
        Assert.False(Observe(255)); // A suspended machine cannot supply readiness observations.
        for (var t = 270; t < 375; t += 15) Assert.False(Observe(t));
        Assert.True(Observe(375));
    }

    private static async Task<ProfileFixture> FrozenAdapterAsync(CancellationToken ct, string? stage = null, bool managed = false)
    {
        var f = new ProfileFixture(stage: stage, managed: managed);
        await WithServiceAsync(f.Profile, Guid.NewGuid(), null, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(frozen.Frozen && frozen.Drained);
        }, ct, shared: true);
        return f;
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotReconcilesAnAcceptedTicketBeforeServingClients(bool loseSupervisor)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        const string name = "interrupted.bin";
        var id = f.Reserve(name);
        var rival = f.Reserve(name);
        var hash = Hash(f.Input(name));
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, id.ToString("N"));
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var first = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        using var original = Process.GetProcessById(first.EngineId);
        _ = original.SafeHandle;
        var frozen = await first.Client.GetLocalCopyAdmissionAsync(ct);
        var open = await first.Client.SetLocalCopyAdmissionAsync(first.Epoch, Guid.NewGuid().ToString("N"),
            frozen.Version, false, ct);
        await Assert.ThrowsAsync<IpcException>(() => first.Client.ShutdownAsync(ct));
        var pending = f.Submit(first.Client, id, name, ct);
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        Assert.False(pending.IsCompleted);
        if (loseSupervisor)
        {
            supervisor.Kill(entireProcessTree: false);
            await supervisor.WaitForExitAsync(ct);
        }
        original.Kill(entireProcessTree: false);
        await original.WaitForExitAsync(ct);
        Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => pending)).Kind);
        File.Delete(marker);
        using var replacement = loseSupervisor ? await PilotRuntime.StartAsync(root, f.Profile, ct, job) : null;
        if (replacement != null)
            await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, replacement, ct);
        await using var restored = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        using var recovered = Process.GetProcessById(restored.EngineId);
        _ = recovered.SafeHandle;
        Assert.NotEqual(first.EngineId, restored.EngineId);
        Assert.NotEqual(first.Epoch, restored.Epoch);
        var client = restored.Client;
        // Read the stream first. A receipt lookup must not be needed to finish recovery.
        var page = await client.GetLocalCopyPageAsync(restored.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "needsReview"], page.Entries.Select(e => e.State));
        var receipt = Assert.IsType<LocalCopyReceipt>(page.Entries[1].Receipt);
        Assert.Equal("interrupted", receipt.Reason);
        Assert.Equal(receipt, await f.Submit(client, id, name, ct));
        await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyAdmissionAsync(first.Epoch,
            Guid.NewGuid().ToString("N"), open.Version, true, ct));
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        f.CheckHistory(1, 0);
        await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, name, ct));
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.False(File.Exists(f.Output(name)));
        var independent = f.Reserve("independent.bin");
        Assert.Equal("completed", (await f.Submit(client, independent, "independent.bin", ct)).Status);
        Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
        f.CheckHistory(2, 1);
        var closed = await client.SetLocalCopyAdmissionAsync(restored.Epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(closed.Frozen);
        Assert.False(closed.Drained);
        await Assert.ThrowsAsync<IpcException>(() => client.ShutdownAsync(ct));
        // The unresolved claim prevents graceful retirement. Only the test job owns these processes.
        job.Dispose();
        await recovered.WaitForExitAsync(ct);
        await (replacement ?? supervisor).WaitForExitAsync(ct);
        // Kill-on-close can signal exit just before the kernel finishes
        // closing the engine's no-delete directory and SQLite handles.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(f.Root, recursive: true); break; }
            catch (IOException) when (attempt < 40) { await Task.Delay(50, ct); }
        }
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotRefusesUnfrozenOrUnsettledAdapterAndPreservesItsOwner(bool unsettled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        const string name = "handoff.bin";
        var id = f.Reserve(name);
        if (unsettled)
        {
            await WithServiceAsync(f.Profile, id, "after-acceptance", async client =>
            {
                await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, id, name, ct));
            }, ct, shared: true);
        }
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            if (unsettled)
            {
                state = await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"),
                    state.Version, true, ct);
                Assert.False(state.Drained);
            }
            Assert.Equal(unsettled, state.Frozen);
        }, ct, shared: true);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var refused = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await refused.WaitForExitAsync(ct);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Equal("shared-v1", File.ReadAllText(Path.Combine(f.Profile, "local-copy.owner")));
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var snapshot = await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct);
            Assert.Equal(unsettled ? "accepted" : "proposed", snapshot.State);
        }, ct, shared: true);
        Assert.False(File.Exists(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(3)]
    public async Task EnginePilotStopsAfterRepeatedCrashesAndPersistsTheBudget(int limit)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        var epochs = new HashSet<string>();
        var lastExit = 0;
        for (var i = 0; i < limit; i++)
        {
            await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
            Assert.True(epochs.Add(session.Epoch));
            using var engine = Process.GetProcessById(session.EngineId);
            _ = engine.SafeHandle; // Retain the handle through exit to read this process's status.
            engine.Kill(entireProcessTree: false);
            await engine.WaitForExitAsync(ct);
            lastExit = engine.ExitCode;
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(4, supervisor.ExitCode);
        using var build = new PilotGeneration(root);
        var record = PilotEndpoint.Read(f.Profile, build.Digest)!;
        Assert.Equal(limit, record.Failures.Length);
        using var retry = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await retry.WaitForExitAsync(ct);
        Assert.Equal(4, retry.ExitCode);
        var after = PilotEndpoint.Read(f.Profile, build.Digest)!;
        Assert.Equal(record.Failures, after.Failures);
        Assert.Equal(record.Pid, after.Pid);
        Assert.Equal(record.Created, after.Created);
        var blocked = await Assert.ThrowsAsync<PilotRestartLimitException>(
            () => PilotRuntime.ConnectAsync(root, f.Profile, ct));
        Assert.Equal(lastExit, blocked.LastExitCode);
        // The independent browsing service can still show the source without
        // reviving the engine, accepting a new transfer or replaying a proposal.
        const string name = "browse.bin";
        File.WriteAllText(f.Input(name), "still available");
        await using (var browser = new SurvivalBrowser(root, f, job, ct))
        {
            await browser.ConnectAndBrowseAsync(Path.Combine(f.Root, "input"),
                Path.Combine(f.Root, "output"), name, ct);
            await browser.StopAsync(crash: false, ct);
        }
        Assert.Equal(record.Failures, PilotEndpoint.Read(f.Profile, build.Digest)!.Failures);
        Assert.False(File.Exists(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(7)]
    public async Task EnginePilotExpiresIncompleteLoginsWithoutReplacingTheOwner(int count)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        using var build = new PilotGeneration(root);
        await using var owner = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var record = PilotEndpoint.Read(f.Profile, build.Digest)!;
        var name = "SumaFile.Engine." + record.Pipe;
        var waiting = new List<NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                waiting.Add(pipe);
                await pipe.ConnectAsync(5000, ct);
                BackendSession.RequireServer(BackendSession.ServerProcessId(pipe), owner.EngineId);
                await pipe.WriteAsync(new byte[] { 1 }, ct); // Incomplete frame length, no credentials.
            }
            Assert.Equal(owner.Epoch, (await owner.Client.GetLocalCopyAdmissionAsync(ct)).Epoch);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            await Task.WhenAll(waiting.Select(async pipe =>
            {
                Assert.Equal(0, await pipe.ReadAsync(new byte[1], limit.Token));
            }));
            await using var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
            Assert.Equal(owner.EngineId, peer.EngineId);
            Assert.Equal(owner.Epoch, peer.Epoch);
        }
        finally { foreach (var pipe in waiting) pipe.Dispose(); }
        await owner.Client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotOneLauncherWinsAndRejectsForgedOrStalePeers(bool adopt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var build = new PilotGeneration(root);
        using var prior = adopt ? await PilotRuntime.StartAsync(root, f.Profile, ct, job) : null;
        PilotEndpoint? original = null;
        if (prior is not null)
        {
            await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, prior, ct);
            original = PilotEndpoint.Read(f.Profile, build.Digest);
            Assert.NotNull(original);
            prior.Kill(entireProcessTree: false);
            await prior.WaitForExitAsync(ct);
        }
        var processes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            PilotRuntime.StartAsync(root, f.Profile, ct, job)));
        using var first = processes[0];
        using var second = processes[1];
        await Task.WhenAny(first.WaitForExitAsync(ct), second.WaitForExitAsync(ct));
        var winner = Assert.Single(processes, p => !p.HasExited);
        Assert.NotEqual(0, Assert.Single(processes, p => p.HasExited).ExitCode);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, winner, ct);
        await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var record = PilotEndpoint.Read(f.Profile, build.Digest)!;
        Assert.Equal(session.EngineId, record.Pid);
        if (original is not null)
        {
            Assert.Equal(original.Pid, record.Pid);
            Assert.Equal(original.Created, record.Created);
            Assert.Equal(original.Epoch, record.Epoch);
            Assert.Empty(record.Failures);
        }
        Assert.ThrowsAny<CryptographicException>(() => PilotEndpoint.Read(f.Profile, new string('0', 64)));
        var stale = new PilotEndpoint
        {
            Generation = record.Generation, ProfileId = record.ProfileId, Pipe = record.Pipe, Token = record.Token,
            Session = record.Session, Pid = record.Pid, Created = record.Created + 1,
        };
        Assert.Throws<InvalidDataException>(() => stale.OpenEngine(root));
        await using (var bad = await NamedPipeJsonClient.ConnectAsync("SumaFile.Engine." + record.Pipe,
            TimeSpan.FromSeconds(3), PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                BackendSession.ServerProcessId(stream), session.EngineId), ct))
        {
            await Assert.ThrowsAsync<IpcException>(() => bad.HandshakeAsync(new string('0', 64), ct));
        }
        Assert.Equal(session.Epoch, (await session.Client.GetLocalCopyAdmissionAsync(ct)).Epoch);
        await Assert.ThrowsAsync<IpcException>(() => session.Client.ListDirectoryAsync(f.Root, cancellationToken: ct));
        await session.Client.ShutdownAsync(ct);
        await winner.WaitForExitAsync(ct);
        Assert.Equal(0, winner.ExitCode);
        Assert.True(PilotEndpoint.Read(f.Profile, build.Digest)!.Retired);
        using var next = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, next, ct);
        await using var restarted = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        Assert.NotEqual(session.Epoch, restarted.Epoch);
        await restarted.Client.ShutdownAsync(ct);
        await next.WaitForExitAsync(ct);
        Assert.Equal(0, next.ExitCode);
        var path = Path.Combine(f.Profile, PilotEndpoint.RecordName);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        using var refused = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await refused.WaitForExitAsync(ct);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        File.Delete(path);
        using var missing = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await missing.WaitForExitAsync(ct);
        Assert.Equal(3, missing.ExitCode);
        Assert.False(File.Exists(path));
        Directory.Delete(f.Root, recursive: true);
    }
}
