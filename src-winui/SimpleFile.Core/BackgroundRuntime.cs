namespace SimpleFile.Core;

// The desktop can disappear without owning or killing either process.
// Serialize a new launch with an explicit drained stop. A timed-out client
// may reconnect, but only the supervisor can replace a dead engine.
internal static class BackgroundRuntime
{
    internal static async Task<PilotSession> OpenAsync(CancellationToken ct, JobObject? containment = null)
    {
        var root = BackgroundTransfers.Install;
        using var build = new PilotGeneration(root, background: true);
        var profile = BackgroundTransfers.OpenOrCreate();
        using var startup = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
        var previous = PilotEndpoint.Read(profile, build.Digest);
        var resume = previous is { Retired: true, LastExitCode: 0 };
        if (previous is not { Retired: false } || !previous.HasBackgroundSupervisor())
        {
            // The supervisor lock closes the race with a process which is
            // still starting or already restarting its child.
            if (CanLaunch(profile))
            {
                using var supervisor = await PilotRuntime.StartAsync(root, profile, ct, containment).ConfigureAwait(false);
                try
                {
                    await PilotRuntime.WaitForSupervisorAsync(root, profile, supervisor, ct).ConfigureAwait(false);
                }
                catch (IOException) when (supervisor.HasExited && supervisor.ExitCode == 4)
                {
                    throw new PilotRestartLimitException(previous?.LastExitCode);
                }
            }
        }

        var session = await PilotRuntime.ConnectAsync(root, profile, ct).ConfigureAwait(false);
        try
        {
            // A deliberate, clean stop left a durable freeze. Do not thaw
            // after a crash or a reconnect to a live maintenance operation.
            if (resume)
            {
                var state = await session.Client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
                if (state.Frozen && state.Drained && state.Epoch == session.Epoch)
                    await session.Client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"),
                        state.Version, false, ct).ConfigureAwait(false);
            }
            return session;
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static bool CanLaunch(string profile)
    {
        try
        {
            using var lease = FileRevision.AcquirePilotSupervisorLock(profile);
            return true;
        }
        catch (IOException) { return false; }
    }

    internal static async Task<bool> StopAsync(CancellationToken ct)
    {
        var profile = BackgroundTransfers.Profile;
        BackgroundTransfers.RequireProfile(profile);
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        using var startup = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
        using var stopped = await PilotMaintenance.TryAcquireAsync(build, profile, ct).ConfigureAwait(false);
        if (stopped is null) return false;
        BackgroundRelease.Publish(profile, build.Digest);
        return true;
    }
}
