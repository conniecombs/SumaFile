using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Pin the launch chain from measurement through launch/adoption. The product
// always uses adjacent files. Only an isolated fixture can select a test root.
internal sealed class PilotGeneration : IDisposable
{
    internal const string Launcher = "SumaFile.PilotSupervisor.exe";
    internal const string Engine = "sumafile-engine.exe";
    private readonly List<IDisposable> _pins = [];
    private readonly List<(string Name, string Revision)> _inventory = [];
    private readonly string _installation;
    private readonly bool _background;
    private bool _disposed;
    internal string Root { get; }
    internal string Digest { get; }
    internal bool HasDelta { get; private set; }
    internal string? NextWorkerDigest { get; private set; }

    internal static PilotGeneration ForProfile(string root, string profile) =>
        new(root, BackgroundTransfers.IsProfile(profile));

    internal PilotGeneration(string root, bool background = false) : this(root, background, null) { }

    // Explorer holds the original read-only pins for its lifetime. Reopen
    // every name with the same checks for each connection, but hash the
    // runtime only once. The two sets of pins must overlap without a gap.
    internal PilotGeneration Reopen(string profile)
    {
        lock (_pins)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (BackgroundTransfers.IsProfile(profile) != _background)
                throw new InvalidOperationException("The transfer profile requires a different runtime.");
            return new(Root, _background, this);
        }
    }

    private PilotGeneration(string root, bool background, PilotGeneration? pinned)
    {
        _background = background;
        // Both launchers inherit the caller's token. Check it again inside
        // the supervisor before opening a profile or starting an engine.
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        const int tokenElevation = 20;
        if (!GetTokenInformation(identity.AccessToken, tokenElevation, out var elevated, sizeof(uint),
                out var size) || size != sizeof(uint))
            throw new UnauthorizedAccessException("Windows could not verify the transfer process token.");
        if (elevated != 0)
            throw new UnauthorizedAccessException("Open SumaFile without administrator privileges for background transfers.");
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var expected = background ? BackgroundTransfers.Install : Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT");
        if (!string.Equals(Root, expected,
            StringComparison.OrdinalIgnoreCase) || Root.StartsWith(@"\\", StringComparison.Ordinal)
            || new System.IO.DriveInfo(Path.GetPathRoot(Root)!).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("The transfer runtime requires its original local installation.");
        SyncPaths.VerifyRoot(Root);
        _installation = FileRevision.InstallationKey(Root);
        if (pinned is not null && pinned._installation != _installation)
            throw new IOException("The installation folder changed. Reopen Explorer.");
        try
        {
            using var hash = pinned is null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            hash?.AppendData(Encoding.UTF8.GetBytes(Root.ToUpperInvariant() + "\0"));
            var files = background ? BackgroundTransfers.RuntimeFiles.ToList()
                : new List<string> { Launcher, "SumaFile.PilotSupervisor.dll", "SumaFile.PilotSupervisor.deps.json",
                "SumaFile.PilotSupervisor.runtimeconfig.json", "SumaFile.PilotClient.exe", "SumaFile.PilotClient.dll",
                "SumaFile.PilotClient.deps.json", "SumaFile.PilotClient.runtimeconfig.json",
                "SimpleFile.Core.dll", "SimpleFile.Ipc.dll",
                Engine, "simplefile-service.exe" };
            if (!background && File.Exists(Path.Combine(Root, PilotDeltaWorker.Executable)))
                files.Add(PilotDeltaWorker.Executable);
            if (!background && Directory.Exists(Path.Combine(Root, "desktop")))
            {
                SyncPaths.VerifyRoot(Path.Combine(Root, "desktop"));
                foreach (var name in new[] { "SumaFile.exe", "SumaFile.dll", "SimpleFile.Core.dll", "SimpleFile.Ipc.dll",
                    "SumaFile.deps.json", "SumaFile.runtimeconfig.json" })
                    files.Add(Path.Combine("desktop", name));
            }
            foreach (var name in files)
            {
                var file = FileRevision.OpenOrdinaryFile(Path.Combine(Root, name));
                _pins.Add(file);
                if ((background || name == PilotDeltaWorker.Executable) && !FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
                    throw new InvalidDataException("A runtime component is not an ordinary file.");
                var revision = FileRevision.ViewerVersion(file);
                if (revision.Length == 0) throw new IOException("Cannot identify a transfer runtime component.");
                _inventory.Add((name, revision));
                if (hash is not null)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
                    hash.AppendData(SHA256.HashData(file));
                }
            }
            if (pinned is not null && !_inventory.SequenceEqual(pinned._inventory))
                throw new IOException("The transfer runtime changed. Reopen Explorer.");
            Digest = pinned?.Digest ?? Convert.ToHexStringLower(hash!.GetHashAndReset());
            HasDelta = files.Contains(PilotDeltaWorker.Executable);
            // Optional second worker is separately authenticated. Merely staging
            // it must not change the identity of a running engine or launcher.
            var next = Path.Combine(Root, "worker-next");
            if (HasDelta && Directory.Exists(next))
            {
                PilotInventory.CheckDirectory(next);
                _pins.Add(PilotInventory.PinFolder(next));
                var worker = FileRevision.OpenOrdinaryFile(Path.Combine(next, PilotDeltaWorker.Executable));
                _pins.Add(worker);
                if (!FileRevision.IsPlainInventoryFile(worker.SafeFileHandle) || worker.Length is <= 0 or > 64 * 1024 * 1024)
                    throw new InvalidDataException("Invalid staged worker.");
                NextWorkerDigest = Convert.ToHexStringLower(SHA256.HashData(worker));
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        lock (_pins)
        {
            if (_disposed) return;
            _disposed = true;
            HasDelta = false;
            NextWorkerDigest = null;
            foreach (var pin in _pins) pin.Dispose();
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint value,
        uint length, out uint size);
}

internal static partial class FileRevision
{
    // Publish the same handle we wrote, even during a concurrent reattachment.
    // On failure, discard only that handle and preserve the last good record.
    internal static void PublishPilotRecord(string path, byte[] data, bool overwrite = true) =>
        WritePilotRecord(path, data, overwrite, requirePrior: null, identify: false);

    // Enrollment may only create. Subsequent updates must replace precisely
    // the record observed under the selection lock and confirm the new file.
    internal static string PublishSelectionRecord(string path, byte[] data, Action? requirePrior) =>
        WritePilotRecord(path, data, overwrite: requirePrior is not null, requirePrior, identify: true);

    private static string WritePilotRecord(string path, byte[] data, bool overwrite, Action? requirePrior, bool identify)
    {
        var pending = path + "." + Guid.NewGuid().ToString("N");
        using var file = CreateReport(pending);
        try
        {
            file.Write(data);
            file.Flush(flushToDisk: true);
            var identity = identify ? ReadIdentity(file) : "";
            if (identify && identity.Length == 0) throw new IOException("Cannot identify the staged selection.");
            for (var attempt = 0; ; attempt++)
            {
                // A conflicting reader may keep us here for several attempts.
                // A changed or missing selection is never a retryable error.
                requirePrior?.Invoke();
                try { RenameHeld(file.SafeFileHandle, pending, path, overwrite); return identity; }
                catch (IOException e) when (attempt < 25 &&
                    e.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 or 32 })
                {
                    // Avoid repeatedly colliding with a periodic Settings read.
                    // The 25 delays from 8 through 32 ms still total 500 ms.
                    Thread.Sleep(8 + attempt);
                }
            }
        }
        catch { DiscardReport(file.SafeFileHandle, pending); throw; }
    }

    // Ownership lasts only for this exclusive handle. A power loss may leave
    // an empty lock file behind. Reopen it without following links or deleting it.
    internal static SafeFileHandle AcquirePilotSupervisorLock(string profile, bool desktop = false) =>
        AcquirePilotTransitionLock(profile, desktop ? "desktop-supervisor.lock" : "engine-supervisor.lock");

    internal static SafeFileHandle AcquirePilotTransitionLock(string profile, string name)
    {
        if (name is not ("desktop-supervisor.lock" or "engine-supervisor.lock" or "selection.lock" or "launch.lock"
            or "drain.lock" or "background-initialize.lock" or "background-start.lock"))
            throw new InvalidDataException("Unknown pilot lock.");
        var path = NativePath.Win32Path(Path.Combine(profile, name))
            ?? throw new InvalidDataException("Invalid supervisor lock path.");
        // Selection and launch locks belong to enrollment. A missing or
        // reassigned root must never gain either file during recovery.
        const uint readWrite = 0xc0000000, openExisting = 3, openAlways = 4, openReparsePoint = 0x00200000;
        var disposition = name is "selection.lock" or "launch.lock" ? openExisting : openAlways;
        var handle = CreateFileW(path, readWrite, 0, IntPtr.Zero, disposition, openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info)
            && info.Links == 1 && info.LengthHigh == 0 && info.LengthLow == 0
            && ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
            return handle;
        handle.Dispose();
        throw new IOException("The supervisor lock is busy or invalid.");
    }
}

// DPAPI limits discovery to this Windows user. Entropy binds a record to the
// actual profile directory and build. The credential never appears in argv.
internal sealed class PilotEndpoint
{
    internal const string RecordName = "engine-session.bin";
    internal const int CrashLimit = 3;
    internal const int CrashWindowSeconds = 300;
    public required string Generation { get; init; }
    public required string ProfileId { get; init; }
    public required string Pipe { get; init; }
    public required string Token { get; init; }
    public required int Session { get; init; }
    public required int Pid { get; init; }
    public required long Created { get; init; }
    public int Supervisor { get; set; }
    public long SupervisorCreated { get; set; }
    public string Epoch { get; set; } = "";
    public long[] Failures { get; set; } = [];
    public bool Retired { get; set; }
    public int? LastExitCode { get; set; }
    private bool _background;

    internal long[] RecentFailures(long now) => Failures.Where(t => t > now - CrashWindowSeconds).ToArray();

    internal static string Identity(string profile)
    {
        LocalCopyPilot.RequireProfile(profile);
        var stamp = FileRevision.Read(profile).Split('.');
        if (stamp.Length != 6) throw new IOException("Missing pilot profile identity.");
        return $"{stamp[0]}.{stamp[1]}";
    }

    private static byte[] Entropy(string profile, string generation) =>
        Encoding.UTF8.GetBytes(BackgroundTransfers.IsProfile(profile)
            ? $"SumaFile.background.v1\0{profile}\0{Identity(profile)}"
            : $"SumaFile.engine.v1\0{generation}\0{profile}\0{Identity(profile)}");

    internal void Save(string profile)
    {
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(this),
            Entropy(profile, Generation), DataProtectionScope.CurrentUser);
        FileRevision.PublishPilotRecord(Path.Combine(profile, RecordName), data);
    }

    internal static PilotEndpoint? Read(string profile, string generation)
    {
        var path = Path.Combine(profile, RecordName);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        byte[] data;
        using (var file = FileRevision.OpenForViewing(path))
        {
            if (file.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid engine registration.");
            data = new byte[(int)file.Length];
            file.ReadExactly(data);
        }
        var registration = JsonSerializer.Deserialize<PilotEndpoint>(
            ProtectedData.Unprotect(data, Entropy(profile, generation), DataProtectionScope.CurrentUser));
        using var current = Process.GetCurrentProcess();
        if (registration is not { Token.Length: 64, Pipe.Length: 32, Epoch.Length: <= 128, Failures.Length: <= CrashLimit }
            || registration.Failures.Any(t => t <= 0)
            || registration.Generation is not { Length: 64 } || !registration.Generation.All(char.IsAsciiHexDigit)
            || registration.ProfileId != Identity(profile)
            || registration.Session < 0 || registration.Supervisor < 0 || registration.SupervisorCreated < 0
            || (registration.Supervisor == 0) != (registration.SupervisorCreated == 0)
            || registration.Pid <= 0 || registration.Created <= 0
            || !Guid.TryParseExact(registration.Pipe, "N", out _)
            || !registration.Token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Incompatible engine registration.");
        registration._background = BackgroundTransfers.IsProfile(profile);
        if (registration.Generation != generation ||
            (!registration.Retired && registration.Session != current.SessionId))
        {
            // A reboot can change both the session and the occupant of a PID.
            // Never adopt across a session/build boundary. Only a protected
            // background record with no surviving participant can be retired.
            if (!registration._background || !registration.Retired && registration.HasParticipant())
                throw new InvalidDataException("Incompatible engine registration.");
        }
        return registration;
    }

    private bool HasParticipant()
    {
        using var engine = OpenProcess(Pid, Created);
        using var supervisor = OpenProcess(Supervisor, SupervisorCreated);
        return engine is not null || supervisor is not null;
    }

    // Never terminate or send credentials to a new occupant of a saved PID.
    // A later creation time proves reuse. An inaccessible process, an older
    // creation time or a live identity in the wrong session is ambiguous.
    private Process? OpenProcess(int id, long created)
    {
        if (id == 0) return null;
        Process process;
        try { process = Process.GetProcessById(id); }
        catch (ArgumentException) { return null; }
        try
        {
            _ = process.SafeHandle;
            if (process.HasExited) { process.Dispose(); return null; }
            var observed = process.StartTime.ToFileTimeUtc();
            if (_background && observed > created) { process.Dispose(); return null; }
            if (observed != created || process.SessionId != Session)
                throw new InvalidDataException("The transfer process identity has changed.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    internal bool HasBackgroundSupervisor()
    {
        using var supervisor = OpenBackgroundSupervisor();
        return supervisor is not null;
    }

    internal Process? OpenBackgroundSupervisor()
    {
        var supervisor = OpenProcess(Supervisor, SupervisorCreated);
        if (supervisor is null) return null;
        try
        {
            if (_background && string.Equals(supervisor.MainModule?.FileName,
                Path.Combine(BackgroundTransfers.Install, BackgroundTransfers.Supervisor), StringComparison.OrdinalIgnoreCase))
                return supervisor;
            throw new InvalidDataException("Unexpected transfer supervisor.");
        }
        catch { supervisor.Dispose(); throw; }
    }

    internal Process? OpenEngine(string root)
    {
        var process = OpenProcess(Pid, Created);
        if (process is null) return null;
        try
        {
            if (string.Equals(process.MainModule?.FileName, Path.Combine(root, PilotGeneration.Engine),
                StringComparison.OrdinalIgnoreCase)) return process;
            throw new InvalidDataException("The engine identity has changed.");
        }
        catch { process.Dispose(); throw; }
    }

    internal async Task<NamedPipeJsonClient> AttachAsync(Process engine, CancellationToken ct)
    {
        var client = await NamedPipeJsonClient.ConnectAsync("SumaFile.Engine." + Pipe, TimeSpan.FromMilliseconds(500),
            PipeOptions.CurrentUserOnly, pipe =>
            {
                BackendSession.RequireServer(BackendSession.ServerProcessId(pipe), engine.Id);
                if (engine.HasExited) throw new IOException("The original engine exited.");
            }, ct).ConfigureAwait(false);
        try
        {
            var hello = await client.HandshakeAsync(Token, ct).ConfigureAwait(false);
            if (hello.MethodCount != Protocol.PilotDomainMethodCount || hello.TransferRequestFrames)
                throw new InvalidDataException("The endpoint is not the selected pilot engine.");
            var admission = await client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(admission.Epoch) || (Epoch.Length != 0 && admission.Epoch != Epoch))
                throw new InvalidDataException("The engine epoch has changed.");
            Epoch = admission.Epoch;
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

internal sealed record PilotSession(NamedPipeJsonClient Client, int EngineId, string Epoch,
    IDisposable? Registration = null) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync().ConfigureAwait(false); }
        finally { Registration?.Dispose(); }
    }
}

internal sealed record PilotLaunch(string Profile, string Generation, string ProfileId, string? Hold);

// Use monotonic observations, not process age or wall time since startup.
// A failed probe or a long sleep breaks the run of confirmed readiness.
internal sealed class PilotReadiness
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private TimeSpan? _first;
    private TimeSpan _last;

    internal bool Observe(TimeSpan elapsed, bool ready)
    {
        if (!ready || elapsed < _last || elapsed - _last > 2 * Interval) _first = null;
        _last = elapsed;
        if (!ready) return false;
        _first ??= elapsed;
        return elapsed - _first.Value >= TimeSpan.FromMinutes(2);
    }
}

internal sealed class PilotRestartLimitException(int? exitCode)
    : IOException("The copy engine stopped after repeated failures. Browsing is still available.")
{
    internal int? LastExitCode { get; } = exitCode;
}

internal static class PilotRuntime
{
    internal static async Task<Process> StartAsync(string root, string profile, CancellationToken ct,
        JobObject? job = null, string? hold = null)
    {
        ct.ThrowIfCancellationRequested();
        var background = BackgroundTransfers.IsProfile(profile);
        if (background)
        {
            if (hold is not null) throw new InvalidDataException("Test barriers are disabled.");
            BackgroundTransfers.RequireProfile(profile);
        }
        using var build = PilotGeneration.ForProfile(root, profile);
        var launch = new PilotLaunch(profile, build.Digest, PilotEndpoint.Identity(profile), hold);
        var start = new ProcessStartInfo(Path.Combine(build.Root, background ? BackgroundTransfers.Supervisor : PilotGeneration.Launcher))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            WorkingDirectory = build.Root,
        };
        WindowsSession.RequireLaunch();
        var process = Process.Start(start) ?? throw new IOException("Cannot launch the transfer supervisor.");
        try
        {
            // A test may enclose the whole graph in a cleanup job. The client
            // itself never owns a kill-on-close job for a continuing engine.
            job?.Assign(process);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(launch).AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            return process;
        }
        catch { process.StandardInput.Close(); process.Dispose(); throw; }
    }

    internal static async Task WaitForSupervisorAsync(string root, string profile, Process supervisor, CancellationToken ct)
    {
        using var build = PilotGeneration.ForProfile(root, profile);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var created = supervisor.StartTime.ToFileTimeUtc();
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (supervisor.HasExited) throw new IOException($"Supervisor exited with code {supervisor.ExitCode}.");
            var record = PilotEndpoint.Read(profile, build.Digest);
            if (record is { Retired: false, Epoch.Length: > 0 } && record.Supervisor == supervisor.Id &&
                record.SupervisorCreated == created)
            {
                using var engine = record.OpenEngine(build.Root);
                if (engine is not null) return;
            }
            await Task.Delay(40, timeout.Token).ConfigureAwait(false);
        }
    }

    internal static async Task<PilotSession> ConnectAsync(string root, string profile, CancellationToken ct)
    {
        using var build = PilotGeneration.ForProfile(root, profile);
        return await AttachAsync(build, profile, ct).ConfigureAwait(false);
    }

    internal static async Task<PilotSession> ConnectPinnedAsync(PilotGeneration pinned, string profile, CancellationToken ct)
    {
        using var build = pinned.Reopen(profile);
        return await AttachAsync(build, profile, ct).ConfigureAwait(false);
    }

    private static async Task<PilotSession> AttachAsync(PilotGeneration build, string profile, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var record = PilotEndpoint.Read(profile, build.Digest);
            if (record is { Retired: true } &&
                record.RecentFailures(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Length >= PilotEndpoint.CrashLimit)
                throw new PilotRestartLimitException(record.LastExitCode);
            if (record is { Retired: false, Epoch.Length: > 0 })
            {
                using var engine = record.OpenEngine(build.Root);
                if (engine is not null)
                {
                    try
                    {
                        var registration = PilotInstallation.Enter(profile, build.Digest);
                        try
                        {
                            var client = await record.AttachAsync(engine, timeout.Token).ConfigureAwait(false);
                            return new(client, record.Pid, record.Epoch, registration);
                        }
                        catch { registration?.Dispose(); throw; }
                    }
                    catch (TimeoutException) { }
                }
            }
            await Task.Delay(40, timeout.Token).ConfigureAwait(false);
        }
    }
}
