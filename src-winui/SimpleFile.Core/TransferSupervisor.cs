using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Own the process registration and recovery budget only. Queue leases,
// admission, reconciliation and all file mutation stay in the engine.
internal static class TransferSupervisor
{
    internal static async Task<int> RunAsync(bool background)
    {
        // Console.In can block synchronously even on ReadLineAsync. The caller
        // writes one bounded launch and closes stdin before waiting for readiness.
        var launch = await Task.Run(ReadLaunch).WaitAsync(TimeSpan.FromSeconds(15));
        using var build = new PilotGeneration(AppContext.BaseDirectory, background);
        if (launch is null || launch.Generation != build.Digest ||
            BackgroundTransfers.IsProfile(launch.Profile) != background ||
            launch.Hold is not null && (background || !Guid.TryParseExact(launch.Hold, "N", out _)))
            return 2;
        if (background) BackgroundTransfers.RequireProfile(launch.Profile);
        else LocalCopyPilot.RequireProfile(launch.Profile);
        using var directory = FileRevision.HoldFolder(launch.Profile, FileRevision.Read(launch.Profile));
        if (launch.ProfileId != PilotEndpoint.Identity(launch.Profile)) return 2;
        using var startup = PilotInstallation.Enter(launch.Profile, build.Digest);
        using var owner = FileRevision.AcquirePilotSupervisorLock(launch.Profile);
        await using var windows = background ? new BackgroundWindowWatch(launch.Profile, build.Root) : null;
        using var supervisor = Process.GetCurrentProcess();
        var prior = PilotEndpoint.Read(launch.Profile, build.Digest);
        using var adopted = prior is { Retired: false } ? prior.OpenEngine(build.Root) : null;
        if (adopted is not null)
        {
            startup?.Dispose();
            // Never spawn a replacement on a failed handshake or missed heartbeat.
            if (await Observe(adopted, prior!, launch.Profile, supervisor) == 0) return 0;
        }
        else if (prior is { Retired: false })
        {
            // The last supervisor disappeared before recording this process's exit.
            Retire(prior, launch.Profile, exitCode: null);
        }
        startup?.Dispose();
        while (true)
        {
            if (WindowsSession.Ending) return 3;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var failures = prior?.RecentFailures(now) ?? [];
            if (failures.Length >= PilotEndpoint.CrashLimit) return 4;
            if (failures.Length > 0)
            {
                var backoff = 1 << (failures.Length - 1);
                var elapsed = Math.Clamp(now - failures[^1], 0, backoff);
                await Task.Delay(TimeSpan.FromSeconds(backoff - elapsed));
            }
            // The engine alone handles queue ownership and the actual handoff.
            // The supervisor must never replace the registration of a live owner.
            using (var binding = FileRevision.OpenOrdinaryFile(Path.Combine(launch.Profile, "local-copy.owner")))
            {
                // A missing registration is valid only for the initial G2 handoff.
                // No existing engine can then lose its crash budget or identity.
                if (prior is null && background)
                {
                    if (!File.Exists(Path.Combine(launch.Profile, "local-copy.new"))) return 3;
                }
                else if (prior is null)
                {
                    var marker = new byte[9];
                    if (binding.Length != marker.Length) return 3;
                    binding.ReadExactly(marker);
                    if (!marker.AsSpan().SequenceEqual("shared-v1"u8)) return 3;
                }
            }
            var start = new ProcessStartInfo(Path.Combine(build.Root, PilotGeneration.Engine))
            {
                WorkingDirectory = build.Root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true,
            };
            foreach (var variable in new[] { "SUMAFILE_COPY_PILOT_ID", "SUMAFILE_COPY_PILOT_CUT",
                "SUMAFILE_COPY_PILOT_CUT_ID", "SUMAFILE_COPY_TEST_TRACE", "SUMAFILE_COPY_MIGRATE_FROM" })
            {
                // An isolated pilot may interrupt the first handoff once.
                // Replacement engines always start without fault injection.
                if (!background && prior is null && variable == "SUMAFILE_COPY_PILOT_CUT" &&
                    start.Environment.TryGetValue(variable, out var point) &&
                    point is "handoff-before-extend" or "handoff-before-bind" or "handoff-bound")
                    continue;
                start.Environment.Remove(variable);
            }
            start.Environment["SIMPLEFILE_APP_DATA_DIR"] = launch.Profile;
            start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(launch.Profile, "metadata.db");
            using var registration = PilotInstallation.Enter(launch.Profile, build.Digest);
            if (WindowsSession.Ending) return 3;
            using var engine = Process.Start(start) ?? throw new IOException("Engine startup failed.");
            var record = new PilotEndpoint
            {
                ProfileId = launch.ProfileId, Generation = build.Digest, Session = supervisor.SessionId,
                Pid = engine.Id, Created = engine.StartTime.ToFileTimeUtc(), Pipe = Guid.NewGuid().ToString("N"),
                Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Failures = failures,
            };
            try
            {
                // Registration precedes delivery of the one startup secret. If we
                // die here, the child either sees EOF or is already discoverable.
                record.Save(launch.Profile);
                await engine.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    record.Pipe, record.Token, record.Generation, record.ProfileId, launch.Hold
                }));
            }
            finally { engine.StandardInput.Close(); }
            registration?.Dispose();
            if (await Observe(engine, record, launch.Profile, supervisor) == 0) return 0;
            prior = record;
        }
    }

    private static PilotLaunch? ReadLaunch()
    {
        var buffer = new char[16384];
        var length = Console.In.ReadBlock(buffer, 0, buffer.Length);
        return length > 0 && length < buffer.Length
            ? JsonSerializer.Deserialize<PilotLaunch>(buffer.AsSpan(0, length)) : null;
    }

    private static void Retire(PilotEndpoint record, string profile, int? exitCode)
    {
        // Persist the failure and retirement atomically, even when the budget is
        // exhausted. Restarting the supervisor cannot charge the same death again.
        RecordExit(record, exitCode, WindowsSession.Ending, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        record.Save(profile);
    }

    internal static void RecordExit(PilotEndpoint record, int? exitCode, bool sessionEnding, long now)
    {
        // A witnessed sign-out is neither a crash nor a confirmed handoff.
        // Keep earlier failures and require normal recovery at the next login.
        if (!sessionEnding && exitCode != 0)
            record.Failures = record.Failures.Append(now).TakeLast(PilotEndpoint.CrashLimit).ToArray();
        record.LastExitCode = sessionEnding ? null : exitCode;
        record.Retired = true;
    }

    private static async Task<int> Observe(Process engine, PilotEndpoint record, string profile, Process supervisor)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                if (engine.HasExited) return engine.ExitCode;
                try
                {
                    await using var client = await record.AttachAsync(engine, deadline.Token);
                    break;
                }
                catch (TimeoutException) when (!deadline.IsCancellationRequested) { }
            }
            record.Supervisor = supervisor.Id;
            record.SupervisorCreated = supervisor.StartTime.ToFileTimeUtc();
            record.Save(profile);
            var exited = engine.WaitForExitAsync();
            if (record.Failures.Length != 0)
                await MonitorRecovery(engine, record, profile, exited);
            await exited;
            return engine.ExitCode;
        }
        catch (Exception e) when (engine.HasExited &&
            e is TimeoutException or OperationCanceledException or IOException or IpcException)
        {
            // Losing a process during its handshake uses the same persisted
            // failure budget as a crash after readiness. Never replace a live
            // process on a failed handshake or a missed heartbeat.
            return engine.ExitCode;
        }
        finally
        {
            // A timeout or failed handshake with a live owner leaves its original
            // registration available for a later verified adoption.
            if (engine.HasExited) Retire(record, profile, engine.ExitCode);
        }
    }

    private static async Task MonitorRecovery(Process engine, PilotEndpoint record, string profile, Task exited)
    {
        var clock = Stopwatch.StartNew();
        var health = new PilotReadiness();
        health.Observe(clock.Elapsed, ready: true);
        while (await Task.WhenAny(exited, Task.Delay(PilotReadiness.Interval)) != exited)
        {
            // Probe only while there is a prior failure to clear. A full pipe or
            // slow disk can delay the reset, never trigger a kill or relaunch.
            bool ready;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await using var client = await record.AttachAsync(engine, deadline.Token);
                ready = true;
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException or IpcException)
            {
                ready = false;
            }
            if (engine.HasExited) return;
            if (!health.Observe(clock.Elapsed, ready)) continue;
            record.Failures = [];
            record.Save(profile);
            return;
        }
    }
}
