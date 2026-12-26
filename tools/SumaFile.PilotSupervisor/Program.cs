using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;

// Fixture-only, unelevated runtime supervisor. Never reads or writes a ticket,
// opens a user's desktop profile or terminates a process on a timeout.
try
{
    try { WriterModeGate.ProtectProcess(engine: true); }
    catch (IOException)
    {
        Console.Error.WriteLine("Cannot join SumaFile writer mode. Close ordinary SumaFile windows and running tasks.");
        return 3;
    }
    if (args is ["--update-trial"])
        return await PilotUpdate.RunAsync();
    if (args is ["--bridge-trial", var legacyRoot])
        return await PilotUpdate.RunBridgeAsync(legacyRoot);
    if (args is ["--resolve-bridge", var install] && Console.IsOutputRedirected)
    {
        _ = PilotBridge.LegacyRoot(install);
        using var resolver = new PilotGeneration(AppContext.BaseDirectory);
        Console.WriteLine(new PilotInstallation(install).ResolveBridge(resolver));
        return 0;
    }
    if (args is ["--desktop" or "--desktop-smoke" or "--stop-desktop"])
        return await PilotDesktop.RunAsync(args[0]);
    if (!Console.IsInputRedirected || args.Length != 0) return 2;
    // Console.In can block synchronously even on ReadLineAsync. The caller
    // writes one bounded launch and closes stdin before waiting for readiness.
    var launch = await Task.Run(ReadLaunch).WaitAsync(TimeSpan.FromSeconds(15));
    using var build = new PilotGeneration(AppContext.BaseDirectory);
    if (launch is null || launch.Generation != build.Digest ||
        launch.Hold is not null && !Guid.TryParseExact(launch.Hold, "N", out _))
        return 2;
    LocalCopyPilot.RequireProfile(launch.Profile);
    using var directory = FileRevision.HoldFolder(launch.Profile, FileRevision.Read(launch.Profile));
    if (launch.ProfileId != PilotEndpoint.Identity(launch.Profile)) return 2;
    using var startup = PilotInstallation.Enter(launch.Profile, build.Digest);
    using var owner = FileRevision.AcquirePilotSupervisorLock(launch.Profile);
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
            if (prior is null)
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
            start.Environment.Remove(variable);
        start.Environment["SIMPLEFILE_APP_DATA_DIR"] = launch.Profile;
        start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(launch.Profile, "metadata.db");
        using var registration = PilotInstallation.Enter(launch.Profile, build.Digest);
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
catch (Exception e)
{
    // Never include the descriptor, login secret or profile paths in diagnostics.
    Console.Error.WriteLine($"Pilot supervisor refused startup or adoption ({e.GetType().Name}).");
    return 3;
}

static PilotLaunch? ReadLaunch()
{
    var buffer = new char[16384];
    var length = Console.In.ReadBlock(buffer, 0, buffer.Length);
    return length > 0 && length < buffer.Length
        ? JsonSerializer.Deserialize<PilotLaunch>(buffer.AsSpan(0, length)) : null;
}

static void Retire(PilotEndpoint record, string profile, int? exitCode)
{
    // Persist the failure and retirement atomically, even when the budget is
    // exhausted. Restarting the supervisor cannot charge the same death again.
    if (exitCode != 0)
        record.Failures = record.Failures.Append(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            .TakeLast(PilotEndpoint.CrashLimit).ToArray();
    record.LastExitCode = exitCode;
    record.Retired = true;
    record.Save(profile);
}

static async Task<int> Observe(Process engine, PilotEndpoint record, string profile, Process supervisor)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    try
    {
        while (true)
        {
            if (engine.HasExited) throw new IOException("Engine refused startup.");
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
    finally
    {
        // A timeout or failed handshake with a live owner leaves its original
        // registration available for a later verified adoption.
        if (engine.HasExited) Retire(record, profile, engine.ExitCode);
    }
}

static async Task MonitorRecovery(Process engine, PilotEndpoint record, string profile, Task exited)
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
