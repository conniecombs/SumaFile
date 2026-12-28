using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Core;

public sealed class BackendDisconnectedEventArgs(ISimpleFileIpc failedClient, Exception? error) : EventArgs
{
    public ISimpleFileIpc FailedClient { get; } = failedClient;
    public Exception? Error { get; } = error;
}

public sealed class BackendSession : IExplorerBackend, IListingViewBackend, IEntryFactsBackend, IWorkspaceService, IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Process? _service;
    private volatile NamedPipeJsonClient? _client;
    private readonly object _recoveryGate = new();
    private ProcessRestartBudget? _browserRestarts;
    private Task? _recovery;
    private JobObject? _job;
    private string _authToken = "";
    private int _generation;
    private volatile bool _started;
    private volatile bool _disposed;

    public string PipeName { get; private set; } = "";
    public HandshakeResult? Handshake { get; private set; }
    public HealthResult? Health { get; private set; }
    public string? AppVersion { get; private set; }
    public string? HomeDir { get; private set; }
    public IReadOnlyList<DriveInfo>? Drives { get; private set; }
    public string? ServicePath { get; private set; }
    public int ReconnectCount { get; private set; }
    internal bool EngineExplorer { get; init; }
    internal bool PreloadShellLocations { get; init; } = true;
    internal BackgroundBrowser? BackgroundBrowser { get; init; }

    /// <summary>The running service's process id, or null before a start and after a stop. The UI smoke kills it.</summary>
    public int? ServiceProcessId => _service?.Id;

    public string? CachedHomeDir => HomeDir;
    public IReadOnlyList<DriveInfo>? CachedDrives => Drives;
    public ISimpleFileIpc? Client => _client;

    public event EventHandler<BackendDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// The file service was started again and <see cref="Client"/> is a new client. Raised for every restart,
    /// whoever asked for it: a request made through this session restarts a dead service by itself, and what
    /// holds the old client (the file operations, the event subscriptions) learns of the new one only here.
    /// Raised on the thread that restarted, after the new client is initialized.
    /// </summary>
    public event EventHandler? ClientChanged;
    internal int GracefulExitCount { get; private set; }
    internal int ExitTimeoutCount { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true })
            {
                return;
            }

            await StartUnlockedAsync(cancellationToken).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Whether a caller that asked for a restart when it saw <paramref name="observed"/> still gets one, now that
    /// its turn has come and <paramref name="current"/> is the client there is. Not when another caller has put a
    /// working client in the place of the one this caller saw: restarting again would stop a service that has
    /// just been started, under the requests already sent to it.
    /// </summary>
    internal static bool StillNeedsRestart(object? observed, object? current, bool currentConnected) =>
        !currentConnected || ReferenceEquals(observed, current);

    Task IWorkspaceService.RecoverAsync(ISimpleFileIpc failed) => RecoverAsync(failed);

    /// <summary>An explicit restart may replace a healthy client.</summary>
    public Task ReconnectAsync(CancellationToken cancellationToken = default) =>
        RestartAsync(_client, cancellationToken);

    /// <summary>
    /// A delayed disconnect callback still names the client that failed. Waiters share recovery
    /// and cancel only their own wait. A new client is usable only after initialization finishes.
    /// </summary>
    internal Task RecoverAsync(ISimpleFileIpc? failedClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task ready;
        lock (_recoveryGate)
        {
            if (_recovery is null || _recovery.IsCompleted)
                _recovery = RestartAsync(failedClient, CancellationToken.None);
            ready = _recovery;
        }
        return ready.WaitAsync(cancellationToken);
    }

    private async Task RestartAsync(ISimpleFileIpc? observed, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!StillNeedsRestart(observed, _client, _client is { IsConnected: true }))
            {
                return;
            }

            WindowsSession.RequireLaunch();
            if (EngineExplorer)
                (_browserRestarts ??= new("The folder service keeps stopping. Close and reopen Explorer."))
                    .Reserve(Environment.TickCount64);
            await StopUnlockedAsync(sendShutdown: false).ConfigureAwait(false);
            _generation++;
            ReconnectCount++;
            await StartUnlockedAsync(cancellationToken).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _lifecycle.Release();
        }

        // Outside the lock: a handler may call back into the session.
        ClientChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<HealthResult> HealthAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.HealthAsync(cancellationToken), cancellationToken);
    }

    public Task<string> GetAppVersionAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.GetAppVersionAsync(cancellationToken), cancellationToken);
    }

    public Task<string> GetHomeDirAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.GetHomeDirAsync(cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<DriveInfo>> ListDrivesAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.ListDrivesAsync(cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<DriveInfo>> ListDrivesLightAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.ListDrivesLightAsync(cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<DriveInfo>> ListDriveAsync(string path, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.ListDriveAsync(path, cancellationToken), cancellationToken);
    }

    public Task<DirectoryListing> ListDirectoryAsync(
        string path,
        Action<DirectoryListingChunk>? onChunk = null,
        CancellationToken cancellationToken = default,
        ListDirectoryOptions? options = null)
    {
        return UseClientAsync(
            client => client.ListDirectoryAsync(path, onChunk, cancellationToken, options),
            cancellationToken);
    }

    public IListingViewBackend? ListingViews => this;

    public event Action<ListingViewDelta>? ListingViewChanged;

    public Task<ListingViewPage> OpenListingViewAsync(
        ListingViewRequest request,
        Action<DirectoryListingChunk>? onPreview = null,
        CancellationToken cancellationToken = default)
    {
        return UseClientAsync(
            client => client.OpenListingViewAsync(request, onPreview, cancellationToken),
            cancellationToken);
    }

    public Task<ListingViewPage> GetListingViewRangeAsync(
        string viewId,
        uint offset,
        uint count,
        CancellationToken cancellationToken = default)
    {
        return UseClientAsync(
            client => client.GetListingViewRangeAsync(viewId, offset, count, cancellationToken),
            cancellationToken);
    }

    public Task<ListingPositions> GetListingPositionsAsync(string viewId, string[] names, CancellationToken ct = default) =>
        UseClientAsync(client => client.GetListingPositionsAsync(viewId, names, ct), ct);

    public Task<ListingViewPage> LocateListingEntryAsync(
        string viewId, string name, bool prefix, CancellationToken cancellationToken = default) =>
        UseClientAsync(client => client.LocateListingEntryAsync(viewId, name, prefix, cancellationToken), cancellationToken);

    public Task<ListingViewDelta> RefreshListingViewAsync(string viewId, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.RefreshListingViewAsync(viewId, cancellationToken), cancellationToken);
    }

    public Task CloseListingViewAsync(string viewId, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.CloseListingViewAsync(viewId, cancellationToken), cancellationToken);
    }

    public IEntryFactsBackend? EntryFacts => this;

    public event Action<EntryFactsBatch>? EntryFactsReceived;

    public async Task<int> GetEntryFactsAsync(
        string requestId,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> kinds,
        CancellationToken cancellationToken = default)
    {
        var result = await UseClientAsync(
                client => client.GetEntryFactsAsync(requestId, [.. paths], [.. kinds], cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return (int)Math.Min(result.Settled, int.MaxValue);
    }

    public Task CancelEntryFactsAsync(string requestId, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.CancelEntryFactsAsync(requestId, cancellationToken), cancellationToken);
    }

    public Task PutEntryFactsAsync(IReadOnlyList<EntryFact> facts, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.PutEntryFactsAsync([.. facts], cancellationToken), cancellationToken);
    }

    public Task SelectDirectoryAsync(string? defaultPath = null, CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.SelectDirectoryAsync(defaultPath, cancellationToken), cancellationToken);
    }

    public Task ShowMainWindowAsync(CancellationToken cancellationToken = default)
    {
        return UseClientAsync(client => client.ShowMainWindowAsync(cancellationToken), cancellationToken);
    }

    internal void KillServiceForTests()
    {
        if (_service is { HasExited: false })
        {
            try
            {
                _service.Kill(entireProcessTree: false);
                _service.WaitForExit(2000);
            }
            catch
            {
            }
        }
    }

    private async Task<T> UseClientAsync<T>(
        Func<NamedPipeJsonClient, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var client = await RequireClientAsync(cancellationToken).ConfigureAwait(false);
        return await action(client).ConfigureAwait(false);
    }

    private async Task UseClientAsync(Func<NamedPipeJsonClient, Task> action, CancellationToken cancellationToken)
    {
        await UseClientAsync(
                async client =>
                {
                    await action(client).ConfigureAwait(false);
                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<NamedPipeJsonClient> RequireClientAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var observed = _client;
        if (observed is { IsConnected: true })
        {
            return observed;
        }

        if (!_started)
        {
            throw new InvalidOperationException("BackendSession has not been started.");
        }

        await RecoverAsync(observed, cancellationToken).ConfigureAwait(false);
        return _client ?? throw IpcException.Transport("Reconnecting to SumaFile's file service did not produce a client.");
    }

    /// <summary>
    /// Refuses a pipe served by any process but the file service this session launched. Its name can be guessed
    /// by another user on the PC, who could create it first and receive the auth token and every request.
    /// <paramref name="serverProcessId"/> is null where Windows cannot say (not Windows): CurrentUserOnly alone
    /// guards the pipe there.
    /// </summary>
    internal static void RequireServer(int? serverProcessId, int launchedProcessId)
    {
        if (serverProcessId is { } server && server != launchedProcessId)
        {
            throw new ServiceIdentityException(
                $"The file service's pipe is served by process {server}, not by the file service SumaFile started "
                + $"({launchedProcessId}).");
        }
    }

    internal sealed class ServiceIdentityException(string message) : UnauthorizedAccessException(message);

    /// <summary>The process serving <paramref name="pipe"/>; null where Windows cannot be asked.</summary>
    internal static int? ServerProcessId(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        return checked((int)processId);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(
        Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
        out uint serverProcessId);

    private async Task StartUnlockedAsync(CancellationToken cancellationToken)
    {
        var timer = new StartupTimer("BackendSession.Start");
        timer.Mark("begin");
        ServicePath = BackgroundBrowser?.Service ?? ServiceLocator.FindServiceExecutable()
            ?? throw new FileNotFoundException("SumaFile could not find its file service.", ServiceLocator.ExecutableName);
        timer.Mark("service-located", ServicePath);

        _authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId);
        PipeName = _generation == 0
            ? $"SumaFile.{sessionId}.{Environment.ProcessId}"
            : $"SumaFile.{sessionId}.{Environment.ProcessId}.{_generation}";

        // Job-object attach is required so the service dies with the host. Silent
        // fallback to PID polling risks orphaned services if the PID is reused.
        _job ??= JobObject.Create();

        var start = new ProcessStartInfo
        {
            FileName = ServicePath,
            Arguments = $"--pipe-name {PipeName} --parent-pid {Environment.ProcessId}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        // StartUnlockedAsync is shared by the initial start and every reconnect.
        // Both peers reject a dropped role before the shell can open its views.
        BackgroundBrowser?.Configure(start);
        if (EngineExplorer != start.Environment.ContainsKey("SUMAFILE_ENGINE_EXPLORER_SESSION"))
            throw new InvalidOperationException("The Explorer browser session changed. Reopen Explorer.");
        if (EngineExplorer) start.Arguments += " --explorer-browser";

        WindowsSession.RequireLaunch();
        _service = Process.Start(start)
            ?? throw new InvalidOperationException("Failed to start simplefile-service.");
        timer.Mark("process-started", $"pid={_service.Id}");
        _service.EnableRaisingEvents = true;
        _service.OutputDataReceived += (_, _) => { };
        _service.ErrorDataReceived += OnServiceStderr;
        _service.BeginOutputReadLine();
        _service.BeginErrorReadLine();
        try
        {
            _job!.Assign(_service);
        }
        catch
        {
            try
            {
                if (!_service.HasExited)
                {
                    _service.Kill(entireProcessTree: false);
                    _service.WaitForExit(1500);
                }
            }
            catch
            {
                // Best-effort: do not mask the job-object failure.
            }

            _service.Dispose();
            _service = null;
            throw;
        }

        _service.StandardInput.WriteLine(_authToken);
        _service.StandardInput.Close();
        timer.Mark("auth-token-written");

        try
        {
            var launched = _service.Id;
            var candidate = await NamedPipeJsonClient.ConnectAsync(
                    PipeName,
                    Protocol.ConnectTimeout,
                    PipeOptions.CurrentUserOnly,
                    pipe => RequireServer(ServerProcessId(pipe), launched),
                    cancellationToken,
                    EngineExplorer ? PilotRoutes.AllowsExplorerBrowser : null)
                .ConfigureAwait(false);
            timer.Mark("pipe-connected", PipeName);
            await InitializeClientAsync(candidate, _authToken, timer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            timer.Mark("failed");
            await StopUnlockedAsync(sendShutdown: false).ConfigureAwait(false);
            throw;
        }
    }

    // The UI and the private service ship together. Detect a partially
    // replaced install before it can reopen views or continue saved jobs.
    internal void RequireCompatibleService(HandshakeResult handshake)
    {
        string? problem = handshake switch
        {
            { Identifier: not Protocol.Identifier } => "Unexpected file service identity.",
            { ProtocolVersion: not Protocol.Version } =>
                $"Protocol version {handshake.ProtocolVersion}, expected {Protocol.Version}.",
            _ when EngineExplorer && !MatchesExplorerBrowser(handshake) ||
                !EngineExplorer && handshake.ExplorerBrowserMethods is not null =>
                "The file service returned a different Explorer browser policy.",
            { MethodCount: not Protocol.DomainMethodCount } when !EngineExplorer =>
                $"The service supports {handshake.MethodCount} methods, expected {Protocol.DomainMethodCount}.",
            { BinaryHotFrames: true, BinaryFrameVersion: not Protocol.BinaryFrameVersion } =>
                $"Binary frame version {handshake.BinaryFrameVersion}, expected {Protocol.BinaryFrameVersion}.",
            _ when handshake.AppVersion != Protocol.HostVersion =>
                $"Different application versions. This window requires SumaFile {Protocol.HostVersion}.",
            _ => null,
        };
        if (problem is not null)
            throw new IpcException(Protocol.ErrHandshake, $"{problem} Restore the app and file service from the same SumaFile package.");
    }

    private static bool MatchesExplorerBrowser(HandshakeResult handshake) =>
        !handshake.TransferRequestFrames && handshake.ExplorerBrowserMethods is { } actual &&
        handshake.MethodCount == actual.Length && actual.Length <= Protocol.DomainMethodCount &&
        actual.Order(StringComparer.Ordinal).SequenceEqual(Protocol.DomainMethods
            .Where(PilotRoutes.AllowsExplorerBrowser).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    internal async Task InitializeClientAsync(
        NamedPipeJsonClient candidate, string authToken, StartupTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            // A restarted service has no views: the subscription belongs to this client, and the workspace opens
            // its views again when a page or refresh of the old ones fails.
            _ = candidate.On<ListingViewDelta>(Protocol.ListingViewChangedEvent, delta => ListingViewChanged?.Invoke(delta));
            _ = candidate.On<EntryFactsBatch>(Protocol.EntryFactsEvent, batch => EntryFactsReceived?.Invoke(batch));
            var handshake = await candidate.HandshakeAsync(authToken, cancellationToken).ConfigureAwait(false);
            timer.Mark("handshake", $"methods={handshake.MethodCount}");
            RequireCompatibleService(handshake);
            var health = await candidate.HealthAsync(cancellationToken).ConfigureAwait(false);
            if (!health.Ok || health.ProtocolVersion != Protocol.Version)
                throw new IpcException(Protocol.ErrHandshake, "The file service failed its startup health check. Restart SumaFile.");
            timer.Mark("health");
            var appVersion = await candidate.GetAppVersionAsync(cancellationToken).ConfigureAwait(false);
            timer.Mark("app-version", appVersion);
            string? homeDir = null;
            IReadOnlyList<DriveInfo> drives = [];
            if (!EngineExplorer && PreloadShellLocations)
            {
                homeDir = await candidate.GetHomeDirAsync(cancellationToken).ConfigureAwait(false);
                timer.Mark("home-dir", homeDir);
                drives = await candidate.ListDrivesLightAsync(cancellationToken).ConfigureAwait(false);
                timer.Mark("drives-light", $"count={drives.Count}");
            }
            candidate.Disconnected += OnClientDisconnected;
            if (!candidate.IsConnected) throw IpcException.Transport("The file service disconnected during startup.");
            Handshake = handshake;
            Health = health;
            AppVersion = appVersion;
            HomeDir = homeDir;
            Drives = drives;
            _client = candidate;
            timer.Mark("ready");
        }
        catch
        {
            candidate.Disconnected -= OnClientDisconnected;
            await candidate.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void OnClientDisconnected(object? sender, Exception? error)
    {
        if (sender is NamedPipeJsonClient failed)
            Disconnected?.Invoke(this, new BackendDisconnectedEventArgs(failed, error));
    }

    private async Task StopUnlockedAsync(bool sendShutdown)
    {
        if (_client is not null)
        {
            _client.Disconnected -= OnClientDisconnected;
            if (sendShutdown && _client.IsConnected)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await _client.ShutdownAsync(timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    // The process may already be gone.
                }
            }

            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        if (_service is not null)
        {
            try
            {
                if (!_service.WaitForExit(1500))
                {
                    ExitTimeoutCount++;
                    Trace.WriteLine("SumaFile service timed out during shutdown.");
                    _service.Kill(entireProcessTree: false);
                    _service.WaitForExit(1500);
                }
                else if (_service.ExitCode == 0)
                {
                    GracefulExitCount++;
                    Trace.WriteLine("SumaFile service exited cleanly.");
                }
            }
            catch
            {
                // Best-effort teardown.
            }
        }

        _service?.Dispose();
        _service = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopUnlockedAsync(sendShutdown: true).ConfigureAwait(false);
            _job?.Dispose();
            _job = null;
        }
        finally
        {
            _lifecycle.Release();
            _lifecycle.Dispose();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    private static void OnServiceStderr(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data))
        {
            return;
        }

        try
        {
            var logPath = ServiceLogPath();
            RotateLogIfNeeded(logPath);
            File.AppendAllText(logPath, $"[{DateTime.Now:O}] {e.Data}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort: stderr logging must never crash the host.
        }
    }

    private static string ServiceLogPath()
    {
        var directory = SimpleFile.Core.SumaFilePaths.DataDirectory;
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "service.log");
    }

    private static void RotateLogIfNeeded(string logPath)
    {
        try
        {
            var info = new FileInfo(logPath);
            if (!info.Exists || info.Length < 1_048_576) // 1 MB
            {
                return;
            }

            var backup = logPath + ".1";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }

            File.Move(logPath, backup);
        }
        catch
        {
            // Best-effort rotation.
        }
    }
}
