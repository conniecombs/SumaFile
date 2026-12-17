using System.IO.Pipes;
using System.Text.Json.Serialization;
using SimpleFile.Ipc;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Manifest;

namespace SimpleFile.PluginHost.Backend;

public sealed class PluginBackendException : Exception
{
    public PluginBackendException(string message) : base(message) { }

    public PluginBackendException(string message, Exception inner) : base(message, inner) { }
}

public sealed record PluginHandshakeResult(
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("pluginVersion")] string PluginVersion,
    [property: JsonPropertyName("sdkVersion")] string SdkVersion);

public sealed class PluginBackendHost
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    private readonly IPluginProcessLauncher _launcher;
    private readonly Func<string, string> _pipeNameFor;
    private readonly string _dataRoot;
    private readonly Action<string, string> _log;
    private readonly TimeSpan _connectTimeout;

    public PluginBackendHost(
        IPluginProcessLauncher launcher,
        Func<string, string> pipeNameFor,
        string dataRoot,
        Action<string, string> log)
        : this(launcher, pipeNameFor, dataRoot, log, DefaultConnectTimeout)
    {
    }

    internal PluginBackendHost(
        IPluginProcessLauncher launcher,
        Func<string, string> pipeNameFor,
        string dataRoot,
        Action<string, string> log,
        TimeSpan connectTimeout)
    {
        _launcher = launcher;
        _pipeNameFor = pipeNameFor;
        _dataRoot = dataRoot;
        _log = log;
        _connectTimeout = connectTimeout;
    }

    /// <summary>
    /// Which process serves a connected pipe (<see cref="PipeServerIdentity.ServerProcessId"/>); null skips the check.
    /// A seam: the tests' backends serve their pipe from the test process, which a fake process id cannot match.
    /// </summary>
    internal Func<NamedPipeClientStream, int?> ServerProcessId { get; init; } = PipeServerIdentity.ServerProcessId;

    public async Task<PluginBackendConnection> StartAsync(
        DiscoveredPlugin plugin,
        CancellationToken ct,
        Action<PluginBackendConnection>? configure = null)
    {
        var backend = plugin.Manifest?.Backend
            ?? throw new PluginBackendException($"Plugin '{plugin.Id}' declares no backend.");

        var pipeName = _pipeNameFor(plugin.Id);
        var dataDir = Path.Combine(_dataRoot, plugin.Id);
        var tempDir = CreateDataFolders(plugin.Id, dataDir);

        var args = new List<string> { "--pipe-name", pipeName, "--data-dir", dataDir };
        args.AddRange(backend.Args);

        // The backend's own temporary files, and those of every process it starts (7za, git and its helpers), stay in
        // its data folder, inside the installation folder. The backend owns the folder's contents: it is never emptied.
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TMP"] = tempDir,
            ["TEMP"] = tempDir,
        };

        // A new secret for every launch. The backend reads it from its standard input and answers no handshake
        // without it, so another process of the same user that reaches the pipe cannot speak to the backend.
        var launchToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .ToLowerInvariant();

        IPluginProcess process;
        try
        {
            process = _launcher.Launch(
                Path.Combine(plugin.Folder, backend.Executable),
                args,
                plugin.Folder,
                environment,
                line => _log(plugin.Id, line),
                launchToken);
        }
        catch (Exception ex)
        {
            throw new PluginBackendException($"Could not start the backend of plugin '{plugin.Id}'.", ex);
        }

        NamedPipeJsonClient? client = null;
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_connectTimeout);
                try
                {
                    // Only a pipe the current user created, and (on Windows) only one the launched backend serves:
                    // another process that took the name first never sees the handshake or a host.* reply.
                    client = await NamedPipeJsonClient.ConnectAsync(
                            pipeName,
                            _connectTimeout,
                            PipeOptions.CurrentUserOnly,
                            pipe => RequireServedBy(pipe, process, plugin.Id),
                            connectCts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not PluginBackendException && !ct.IsCancellationRequested)
                {
                    throw new PluginBackendException(
                        $"Could not connect to the backend of plugin '{plugin.Id}'.", ex);
                }
            }

            // Built before the handshake so host.* handlers registered by `configure` are in place
            // before the backend can send its first request.
            var connection = new PluginBackendConnection(client, process)
            {
                PipeName = pipeName,
                AuthToken = launchToken,
            };
            configure?.Invoke(connection);

            PluginHandshakeResult handshake;
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                handshakeCts.CancelAfter(_connectTimeout);
                try
                {
                    handshake = await client.InvokeAsync<PluginHandshakeResult>(
                        "plugin.handshake",
                        new
                        {
                            pluginId = plugin.Id,
                            hostVersion = Protocol.HostVersion,
                            sdkVersion = SimpleFile.PluginSdk.PluginSdk.Version,
                            authToken = launchToken,
                        },
                        handshakeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    throw new PluginBackendException(
                        $"Handshake with the backend of plugin '{plugin.Id}' failed.", ex);
                }
            }

            if (handshake is null || !string.Equals(handshake.PluginId, plugin.Id, StringComparison.Ordinal))
            {
                throw new PluginBackendException(
                    $"Backend of plugin '{plugin.Id}' identified itself as '{handshake?.PluginId}'.");
            }

            if (!SupportsBackend(handshake.SdkVersion))
            {
                throw new PluginBackendException(
                    $"Backend of plugin '{plugin.Id}' targets SDK {PluginManifestReader.Echo(handshake.SdkVersion ?? "")}, " +
                    $"host provides {SimpleFile.PluginSdk.PluginSdk.Version}.");
            }

            connection.Handshake = handshake;
            if (process.HasExited)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw new PluginBackendException($"Backend of plugin '{plugin.Id}' exited during startup.");
            }

            return connection;
        }
        catch
        {
            try { process.Kill(); } catch { }
            if (client is not null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            process.Dispose();
            throw;
        }
    }

    private void RequireServedBy(NamedPipeClientStream pipe, IPluginProcess process, string pluginId)
    {
        int? server;
        try
        {
            server = ServerProcessId(pipe);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            throw new PluginBackendException(
                $"SumaFile could not tell which process serves the pipe of plugin '{pluginId}', so it did not connect to it.", ex);
        }

        if (server is { } id && id != process.Id)
        {
            throw new PluginBackendException(
                $"The pipe of plugin '{pluginId}' is served by process {id}, not by the backend SumaFile started "
                + $"(process {process.Id}); SumaFile did not connect to it.");
        }
    }

    /// <summary>
    /// Creates <paramref name="dataDir"/> and its <c>tmp</c> folder and returns the latter. An unwritable data root
    /// (an install folder the user cannot write to) fails the start before anything is launched; nothing falls back
    /// to another folder.
    /// </summary>
    private static string CreateDataFolders(string pluginId, string dataDir)
    {
        var tempDir = Path.Combine(dataDir, "tmp");
        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(tempDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new PluginBackendException(
                $"SumaFile cannot create the data folder of plugin '{pluginId}' at {dataDir}: {ex.Message}", ex);
        }

        return tempDir;
    }

    // Keep this wire format aligned with the service's archive client.
    private static bool SupportsBackend(string? version) =>
        version is { Length: >= 5 and <= 32 }
        && Version.TryParse(version, out var parts) && parts.Build >= 0 && parts.Revision < 0
        && parts.ToString(3) == version && PluginManifestReader.IsSdkCompatible(version);
}
