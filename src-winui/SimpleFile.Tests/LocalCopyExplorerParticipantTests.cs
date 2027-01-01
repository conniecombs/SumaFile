using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplorerParticipantBlocksMaintenanceAfterOriginalWindowExits(bool killClient)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var build = new PilotGeneration(root);
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var frozen = await peer.Client.GetLocalCopyAdmissionAsync(ct);
        var open = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
            frozen.Version, false, ct);
        var endpoint = PilotEndpoint.Read(f.Profile, build.Digest)!;
        using var primary = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        job.Assign(primary);
        PilotUiLifetime.RecordLaunch(f.Profile, primary);
        Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
        using var client = Process.Start(new ProcessStartInfo(Path.Combine(root, "SumaFile.PilotClient.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--explorer-lease", f.Profile, peer.Epoch },
        })!;
        job.Assign(client);
        await client.StandardInput.WriteLineAsync("register");
        Assert.Equal("registered", await client.StandardOutput.ReadLineAsync(ct));
        var path = Assert.Single(Directory.GetFiles(f.Profile, PilotExplorerParticipant.Pattern));
        using (var registration = FileRevision.OpenForViewing(path))
        {
            var identity = JsonSerializer.Deserialize<PilotExplorerParticipant.Identity>(registration)!;
            Assert.Equal(client.Id, identity.Pid);
            Assert.Equal(client.StartTime.ToFileTimeUtc(), identity.Created);
            Assert.Equal(client.SessionId, identity.Session);
            Assert.Equal(endpoint.ProfileId, identity.ProfileId);
            Assert.Equal(build.Digest, identity.Runtime);
            Assert.Equal(peer.Epoch, identity.Epoch);
            Assert.Equal(endpoint.Pid, identity.Engine);
            Assert.Equal(endpoint.Created, identity.EngineCreated);
            Assert.Equal($"pilot-explorer-{identity.Client}.lease", Path.GetFileName(path));
        }
        // Closing one Explorer must not release the other registration.
        using (var extra = new ExplorerEngineRoute(root, f.Profile))
            Assert.Equal(2, Directory.GetFiles(f.Profile, PilotExplorerParticipant.Pattern).Length);
        await primary.StandardInput.WriteLineAsync("exit 0");
        await primary.WaitForExitAsync(ct);
        Assert.False(PilotUiLifetime.RecordExit(f.Profile, primary).Running);
        Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
        Assert.Equal(open, await peer.Client.GetLocalCopyAdmissionAsync(ct));

        if (killClient) client.Kill();
        else await client.StandardInput.WriteLineAsync("close");
        await client.WaitForExitAsync(ct);
        if (!killClient) Assert.Equal(0, client.ExitCode);
        // A terminated process can signal before NTFS finishes removing its
        // delete-on-close entry. Do not accept a stale participant as proof
        // of exit, and never clean up the child's file by name.
        for (int i = 0; i < 100 && Directory.EnumerateFiles(f.Profile, PilotExplorerParticipant.Pattern).Any(); i++)
            await Task.Delay(20, ct);
        Assert.Empty(Directory.GetFiles(f.Profile, PilotExplorerParticipant.Pattern));
        using (var stopped = await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct))
        {
            Assert.NotNull(stopped);
            Assert.Throws<IOException>(() => PilotExplorerParticipant.Fence(f.Profile));
            await supervisor.WaitForExitAsync(ct);
            Assert.Equal(0, supervisor.ExitCode);
        }
        using (PilotExplorerParticipant.Fence(f.Profile)) { }
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData("open")]
    [InlineData("orphan")]
    [InlineData("damaged")]
    public async Task ExplorerParticipantRechecksLateLaunchAndRetainsInFlightWork(string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var build = new PilotGeneration(root);
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        var endpoint = PilotEndpoint.Read(f.Profile, build.Digest)!;
        using var window = new PilotGeneration(root);
        using (PilotExplorerParticipant.Fence(f.Profile, create: true))
            Assert.Throws<IOException>(() => PilotExplorerParticipant.Join(f.Profile, window, endpoint));
        using var participant = PilotExplorerParticipant.Join(f.Profile, window, endpoint);
        using (participant.Hold())
        {
            participant.Dispose();
            Assert.Throws<ObjectDisposedException>(() => participant.Hold());
            // Closing the window must leave a queued worker's original
            // measurements pinned, without permitting a different runtime.
            using (var reopened = window.Reopen(f.Profile))
                Assert.Same(window.Digest, reopened.Digest);
            var other = Path.Combine(f.Root, BackgroundTransfers.Workspace, "profile");
            Assert.Throws<InvalidOperationException>(() => window.Reopen(other));
            await using (var attached = await PilotRuntime.ConnectPinnedAsync(window, f.Profile, ct))
            {
                Assert.Equal(endpoint.Pid, attached.EngineId);
                Assert.Equal(endpoint.Epoch, attached.Epoch);
            }
            Assert.Single(Directory.GetFiles(f.Profile, PilotExplorerParticipant.Pattern));
            Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
        }
        Assert.Throws<ObjectDisposedException>(() => window.Reopen(f.Profile));
        Assert.Empty(Directory.GetFiles(f.Profile, PilotExplorerParticipant.Pattern));
        if (scenario != "open")
        {
            var path = Path.Combine(f.Profile, scenario == "orphan" ? "pilot-explorer-unknown.lease" : PilotExplorerParticipant.Gate);
            File.WriteAllText(path, "damaged");
            Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
            Assert.Equal("damaged", File.ReadAllText(path));
            Assert.False(supervisor.HasExited);
            // Explicitly restore this deliberately damaged test fixture.
            File.Delete(path);
        }
        using var stopped = await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct);
        Assert.NotNull(stopped);
        await supervisor.WaitForExitAsync(ct);
        stopped.Dispose();
        Directory.Delete(f.Root, recursive: true);
    }
}
