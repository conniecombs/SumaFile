using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MaintenanceRequiresLiveEvidenceAndExcludesRestartsUntilReleased(bool beginFrozen)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var build = new PilotGeneration(root);
        var f = await FrozenAdapterAsync(ct);
        Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var state = await session.Client.GetLocalCopyAdmissionAsync(ct);
        if (!beginFrozen)
            state = await session.Client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
                state.Version, false, ct);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => PilotMaintenance.TryAcquireAsync(build, f.Profile, cancelled.Token));
            Assert.Equal(state, await session.Client.GetLocalCopyAdmissionAsync(ct));
        }

        using (var stopped = await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct))
        {
            Assert.NotNull(stopped);
            await supervisor.WaitForExitAsync(ct);
            Assert.Equal(0, supervisor.ExitCode);
            using var contender = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
            await contender.WaitForExitAsync(ct);
            Assert.NotEqual(0, contender.ExitCode);
            Assert.True(PilotEndpoint.Read(f.Profile, build.Digest) is { Retired: true, LastExitCode: 0 });
        }
        // An old clean-exit record is not fresh approval for another maintenance attempt.
        Assert.Null(await PilotMaintenance.TryAcquireAsync(build, f.Profile, ct));
        using var next = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, next, ct);
        await using var restored = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        Assert.NotEqual(session.Epoch, restored.Epoch);
        var frozen = await restored.Client.GetLocalCopyAdmissionAsync(ct);
        Assert.True(frozen.Frozen && frozen.Drained);
        Assert.Equal(state.Version + (beginFrozen ? 0 : 1), frozen.Version);
        await restored.Client.ShutdownAsync(ct);
        await next.WaitForExitAsync(ct);
        Assert.Equal(0, next.ExitCode);
    }
}
