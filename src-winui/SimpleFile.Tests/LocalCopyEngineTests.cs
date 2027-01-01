using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(1, false)]
    [InlineData(64, true)]
    public async Task FrozenHandoffRetainsOneEngineAndBothClientsSeeTheSameReceipts(int pageSize, bool adopt)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        const string oldName = "adapter.bin";
        const string newName = "engine.bin";
        var oldId = f.Reserve(oldName);
        var newId = f.Reserve(newName);
        var owner = Path.Combine(f.Profile, "local-copy.owner");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        // Only the test owns this outer job. It contains every supervisor and engine even
        // when a supervisor dies without terminating its healthy child.
        using var job = JobObject.CreateKillOnCloseOnly();
        LocalCopyReceipt? saved = null;
        LocalCopyAdmission? handoff = null;
        var published = await WithServiceAsync(f.Profile, oldId, null, async client =>
        {
            saved = await f.Submit(client, oldId, oldName, ct);
            Assert.Equal("completed", saved.Status);
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            handoff = await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"),
                state.Version, true, ct);
            Assert.True(handoff.Frozen && handoff.Drained);
            // Drain alone cannot hand ownership to another process while the adapter is alive.
            using var refused = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
            await refused.WaitForExitAsync(ct);
            Assert.NotEqual(0, refused.ExitCode);
            Assert.Equal(handoff, await client.GetLocalCopyAdmissionAsync(ct));
            var original = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, oldId, ct);
            Assert.False(original.Acknowledged);
            Assert.Equal(saved, original.Receipt);
        }, ct, shared: true);
        Assert.Equal(1, published);
        Assert.Equal("shared-v1", File.ReadAllText(owner));
        var prior = Assert.IsType<LocalCopyAdmission>(handoff);
        var originalReceipt = Assert.IsType<LocalCopyReceipt>(saved);

        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var first = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            using var engine = Process.GetProcessById(first.EngineId);
            Assert.NotEqual(supervisor.Id, first.EngineId);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "sumafile-engine.exe")),
                engine.MainModule!.FileName, ignoreCase: true);
            Assert.NotEqual(prior.Epoch, first.Epoch);
            var frozen = await first.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.Equal(first.Epoch, frozen.Epoch);
            Assert.True(frozen.Frozen && frozen.Drained);
            Assert.Equal(prior.Version, frozen.Version);

            await using (var second = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
            {
                Assert.Equal(first.EngineId, second.EngineId);
                Assert.Equal(first.Epoch, second.Epoch);
                using var duplicate = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
                await duplicate.WaitForExitAsync(ct);
                Assert.NotEqual(0, duplicate.ExitCode);
                Assert.False(supervisor.HasExited);
                Assert.False(engine.HasExited);
                await Assert.ThrowsAsync<IpcException>(() => f.Submit(second.Client, newId, newName, ct));
                Assert.False(File.Exists(f.Output(newName)));
                var snapshots = await Task.WhenAll(
                    LocalCopyPilot.ReadSnapshotAsync(first.Client, f.Profile, oldId, ct),
                    LocalCopyPilot.ReadSnapshotAsync(second.Client, f.Profile, oldId, ct));
                Assert.Equal(snapshots[0], snapshots[1]);
                Assert.False(snapshots[0].Acknowledged);
                Assert.Equal(originalReceipt, snapshots[0].Receipt);
                Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(second.Client, f.Profile, pageSize, ct));
                Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(first.Client, f.Profile, pageSize, ct));
                f.CheckHistory(1, 1);
            }

            // A normal detach leaves the other connection usable. Losing the supervisor
            // must not end that connection or grant permission to launch a second writer.
            if (adopt)
            {
                supervisor.Kill(entireProcessTree: false);
                await supervisor.WaitForExitAsync(ct);
                Assert.False(engine.HasExited);
            }
            Assert.Equal(frozen, await first.Client.GetLocalCopyAdmissionAsync(ct));
            using var replacement = adopt ? await PilotRuntime.StartAsync(root, f.Profile, ct, job) : null;
            if (replacement is not null)
                await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, replacement, ct);
            var current = replacement ?? supervisor;
            await using (var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
            {
                Assert.Equal(first.EngineId, peer.EngineId);
                Assert.Equal(first.Epoch, peer.Epoch);
                Assert.False(engine.HasExited);
                var open = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                    frozen.Version, false, ct);
                Assert.False(open.Frozen);
                Assert.Equal(open, await first.Client.GetLocalCopyAdmissionAsync(ct));
                var copied = await f.Submit(first.Client, newId, newName, ct);
                Assert.Equal("completed", copied.Status);
                Assert.Equal(copied, await f.Submit(peer.Client, newId, newName, ct));
                Assert.Equal(originalReceipt, await f.Submit(peer.Client, oldId, oldName, ct));
                Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(peer.Client, f.Profile, pageSize, ct));
                Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(first.Client, f.Profile, pageSize, ct));
                var page = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
                Assert.Equal(["accepted", "completed", "acknowledged", "accepted", "completed", "acknowledged"],
                    page.Entries.Select(entry => entry.State));
                Assert.Equal(originalReceipt, page.Entries[1].Receipt);
                Assert.Equal(copied, page.Entries[4].Receipt);
                var closing = await first.Client.SetLocalCopyAdmissionAsync(first.Epoch, Guid.NewGuid().ToString("N"),
                    open.Version, true, ct);
                Assert.True(closing.Frozen && closing.Drained);
                Assert.Equal(closing, await peer.Client.GetLocalCopyAdmissionAsync(ct));
            }
            await first.Client.ShutdownAsync(ct);
            await engine.WaitForExitAsync(ct);
            await current.WaitForExitAsync(ct);
            Assert.Equal(0, engine.ExitCode);
            Assert.Equal(0, current.ExitCode);
        }

        Assert.Matches(@"^engine-v1:[0-9a-fA-F]{64}\z", File.ReadAllText(owner));
        // Once the live lease is gone, the durable binding must still fence the old adapter.
        var start = StartInfo(f.Profile, oldId, null, $"SumaFile.OldAdapter.{Guid.NewGuid():N}");
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        using var old = Process.Start(start)!;
        job.Assign(old);
        old.StandardInput.Close();
        await old.WaitForExitAsync(ct);
        Assert.Equal(1, old.ExitCode);
        Assert.Contains("Mismatched local copy profile", await old.StandardError.ReadToEndAsync(ct));
        f.CheckHistory(2, 2);
        Assert.Equal(Hash(f.Input(oldName)), Hash(f.Output(oldName)));
        Assert.Equal(Hash(f.Input(newName)), Hash(f.Output(newName)));
        Directory.Delete(f.Root, recursive: true);
    }
}
