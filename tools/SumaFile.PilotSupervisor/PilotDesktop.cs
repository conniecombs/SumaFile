using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Ipc;

// The desktop launcher observes only its UI child. The ordinary engine
// supervisor remains the sole authority for engine restart and adoption.
internal static class PilotDesktop
{
    internal static async Task<int> RunAsync(string mode)
    {
        var smoke = mode == "--desktop-smoke";
        var stop = mode == "--stop-desktop";
        using var build = new PilotGeneration(AppContext.BaseDirectory);
        var workspace = Path.Combine(build.Root, smoke ? $"smoke-{Guid.NewGuid():N}" : "workspace");
        if (stop && !Directory.Exists(workspace)) return 0;
        Directory.CreateDirectory(workspace);
        SyncPaths.VerifyRoot(workspace);
        using var pin = FileRevision.HoldFolder(workspace, FileRevision.Read(workspace));
        using var lease = FileRevision.AcquirePilotSupervisorLock(workspace, desktop: true);
        var profile = Path.Combine(workspace, "profile");
        var fresh = !Directory.Exists(profile);
        if (stop && fresh) return 0;
        if (fresh)
        {
            Directory.CreateDirectory(Path.Combine(workspace, "input"));
            Directory.CreateDirectory(Path.Combine(workspace, "output"));
            Directory.CreateDirectory(profile);
            LocalCopyPilot.CreateSharedProfile(profile);
        }
        LocalCopyPilot.RequireProfile(profile);
        using var directory = FileRevision.HoldFolder(profile, FileRevision.Read(profile));
        var status = PilotUiLifetime.Status(profile);
        if (status.Running) return 3;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        if (stop) return await StopWhenIdle(build, profile, deadline.Token) ? 0 : 5;
        bool available;
        try
        {
            if (File.Exists(Path.Combine(profile, "local-copy.new")) || NeedsHandoff(profile))
                await PrepareAdapter(build.Root, profile, deadline.Token);
            await EnsureEngine(build, profile, deadline.Token);
            available = true;
        }
        catch (Exception e) when (!smoke && e is IOException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or CryptographicException or IpcException)
        {
            Console.Error.WriteLine("Engine unavailable. Opening a read-only pilot desktop.");
            available = false;
        }
        var result = await RunWindow(build, profile, status, !available, smoke);
        if (available && !ShuttingDown() && result == 0)
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await StopWhenIdle(build, profile, close.Token))
            {
                Console.WriteLine("Pending work remains in the engine. Reopen this workspace to review it.");
                if (smoke) return 5;
            }
        }
        return result;
    }

    private static bool NeedsHandoff(string profile)
    {
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
        return owner.Length == 9;
    }

    private static async Task PrepareAdapter(string root, string profile, CancellationToken ct)
    {
        var pipe = $"SumaFile.DesktopAdapter.{Guid.NewGuid():N}";
        var start = new ProcessStartInfo(Path.Combine(root, "simplefile-service.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, WorkingDirectory = root,
            ArgumentList = { "--pipe-name", pipe, "--parent-pid", Environment.ProcessId.ToString() },
        };
        start.Environment["SIMPLEFILE_APP_DATA_DIR"] = profile;
        start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(profile, "metadata.db");
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        foreach (var key in new[] { "SUMAFILE_COPY_MIGRATE_FROM", "SUMAFILE_COPY_PILOT_CUT",
            "SUMAFILE_COPY_PILOT_CUT_ID", "SUMAFILE_COPY_TEST_TRACE" })
            start.Environment.Remove(key);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start) ?? throw new IOException("Cannot launch the copy adapter.");
        try
        {
            job.Assign(process);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await process.StandardInput.WriteLineAsync(token);
            process.StandardInput.Close();
            await using var client = await NamedPipeJsonClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10),
                PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                    BackendSession.ServerProcessId(stream), process.Id), ct);
            if ((await client.HandshakeAsync(token, ct)).MethodCount != Protocol.PilotDomainMethodCount)
                throw new InvalidDataException("The copy adapter is incompatible.");
            var admission = await SetFrozen(client, true, ct);
            if (!admission.Frozen || !admission.Drained) throw new IOException("Adapter still owns pending work.");
            await client.ShutdownAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new IOException("Adapter did not exit normally.");
        }
        finally { process.StandardInput.Close(); }
    }

    private static async Task EnsureEngine(PilotGeneration build, string profile, CancellationToken ct)
    {
        var record = PilotEndpoint.Read(profile, build.Digest);
        var running = false;
        if (record is { Retired: false, Supervisor: > 0 })
        {
            try
            {
                using var supervisor = Process.GetProcessById(record.Supervisor);
                running = !supervisor.HasExited && supervisor.StartTime.ToFileTimeUtc() == record.SupervisorCreated &&
                    string.Equals(supervisor.MainModule?.FileName, Path.Combine(build.Root, PilotGeneration.Launcher),
                        StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { }
        }
        if (!running)
        {
            using var supervisor = await PilotRuntime.StartAsync(build.Root, profile, ct);
            await PilotRuntime.WaitForSupervisorAsync(build.Root, profile, supervisor, ct);
        }
        await using var session = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        await SetFrozen(session.Client, false, ct);
    }

    private static async Task<bool> StopWhenIdle(PilotGeneration build, string profile, CancellationToken ct)
    {
        using var stopped = await PilotMaintenance.TryAcquireAsync(build, profile, ct);
        return stopped is not null;
    }

    private static async Task<LocalCopyAdmission> SetFrozen(NamedPipeJsonClient client, bool value, CancellationToken ct)
    {
        var state = await client.GetLocalCopyAdmissionAsync(ct);
        if (state.Frozen == value) return state;
        return await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"), state.Version, value, ct);
    }

    private static async Task<int> RunWindow(PilotGeneration build, string profile, PilotUiStatus status,
        bool unavailable, bool smoke)
    {
        while (true)
        {
            var nonce = Guid.NewGuid().ToString("N");
            using var pulse = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SumaFile.PilotReady." + nonce);
            var desktop = Path.Combine(build.Root, "desktop");
            var start = new ProcessStartInfo(Path.Combine(desktop, "SumaFile.exe"))
            {
                UseShellExecute = false, WorkingDirectory = desktop, ArgumentList = { "--copy-pilot" },
            };
            start.Environment["SUMAFILE_PILOT_READY"] = nonce;
            start.Environment["SUMAFILE_PILOT_SAFE"] = unavailable ? "offline" : status.SafeMode ? "1" : "0";
            start.Environment["SUMAFILE_PILOT_SMOKE"] = smoke ? "1" : "0";
            start.Environment["SIMPLEFILE_APP_DATA_DIR"] = profile;
            start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(profile, "metadata.db");
            using var window = Process.Start(start) ?? throw new IOException("Cannot start the desktop.");
            _ = window.SafeHandle;
            try { PilotUiLifetime.RecordLaunch(profile, window); }
            catch
            {
                // Preserve exclusive ownership until the unregistered UI has really exited.
                await window.WaitForExitAsync();
                throw;
            }
            var exited = window.WaitForExitAsync();
            var ready = false;
            while (await Task.WhenAny(exited, Task.Delay(PilotReadiness.Interval)) != exited)
            {
                var tick = pulse.WaitOne(0);
                ready |= tick;
                if (!window.HasExited) PilotUiLifetime.Observe(profile, window, tick);
            }
            await exited;
            status = PilotUiLifetime.RecordExit(profile, window, logout: ShuttingDown());
            if (smoke) return window.ExitCode == 0 && (ready || pulse.WaitOne(0)) ? 0 : 6;
            if (!status.CanRestart || status.ManualOnly || ShuttingDown()) return window.ExitCode;
            await Task.Delay(status.RetryAfter);
            if (ShuttingDown()) return 0;
        }
    }

    private static bool ShuttingDown() => GetSystemMetrics(0x2000) != 0; // SM_SHUTTINGDOWN

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
}
