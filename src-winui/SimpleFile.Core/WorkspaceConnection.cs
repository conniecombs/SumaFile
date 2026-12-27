using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal interface IWorkspaceService
{
    event EventHandler<BackendDisconnectedEventArgs>? Disconnected;
    event EventHandler? ClientChanged;
    ISimpleFileIpc? Client { get; }
    Task RecoverAsync(ISimpleFileIpc failed);
}

internal interface IWorkspaceConnectionHost
{
    bool WatchFiles => true;
    void Dispatch(Action action);
    void FileChanged(FileChangeEvent change);
    void Disconnected(Exception? error);
    void ClientReplaced();
    Task RefreshDrivesAsync();
    Task RestorePanesAsync();
    void Reconnected();
    void RecoveryFailed(Exception error);
}

/// <summary>
/// One binding between a window and its service session. The service can replace
/// its client either on demand or in response to an explicit recovery. Both paths
/// must leave one live file watcher and the same client in the file operations.
/// </summary>
internal sealed class WorkspaceConnection : IDisposable
{
    private readonly IWorkspaceService _service;
    private readonly IWorkspaceConnectionHost _host;
    private FileOperationService? _operations;
    private IDisposable? _subscription;
    private int _generation;
    private bool _closed;

    internal WorkspaceConnection(IWorkspaceService service, IWorkspaceConnectionHost host)
    {
        _service = service;
        _host = host;
        service.Disconnected += OnDisconnected;
        service.ClientChanged += OnClientChanged;
    }

    internal ISimpleFileIpc? Client { get; private set; }

    internal void Attach(FileOperationService operations, ISimpleFileIpc initial)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _operations = operations;
        // A restart during asynchronous plugin initialization may have already
        // replaced the client that was passed to FileOperationService.
        var current = _service.Client ?? initial;
        Bind(current, initial: ReferenceEquals(initial, current));
    }

    private bool Current(int generation) =>
        !_closed && _operations is not null && generation == Volatile.Read(ref _generation);

    private void OnDisconnected(object? sender, BackendDisconnectedEventArgs failure)
    {
        var generation = Interlocked.Increment(ref _generation);
        _host.Dispatch(() => _ = RecoverAsync(failure, generation));
    }

    private async Task RecoverAsync(BackendDisconnectedEventArgs failure, int generation)
    {
        if (!Current(generation)) return;
        ISimpleFileIpc? replacement = null;
        try
        {
            // On-demand recovery can win the race with this dispatched callback.
            if (ReferenceEquals(Client, failure.FailedClient)) Unbind();
            _host.Disconnected(failure.Error);
            await _service.RecoverAsync(failure.FailedClient);
            if (!Current(generation)) return;
            replacement = _service.Client ?? throw new IOException("The file service returned no client.");
            Bind(replacement);
            bool StillCurrent() => Current(generation) && ReferenceEquals(replacement, _service.Client);
            if (!StillCurrent()) return;
            await _host.RefreshDrivesAsync();
            if (!StillCurrent()) return;
            await _host.RestorePanesAsync();
            if (StillCurrent()) _host.Reconnected();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!Current(generation)) return;
            // ClientChanged can install a working client before the failed restart resumes on the UI thread.
            var current = _service.Client;
            var stillFailed = replacement is null
                ? current is null || ReferenceEquals(current, failure.FailedClient)
                : ReferenceEquals(current, replacement);
            if (stillFailed) _host.RecoveryFailed(error);
        }
    }

    private void OnClientChanged(object? sender, EventArgs args)
    {
        var generation = Volatile.Read(ref _generation);
        _host.Dispatch(() =>
        {
            if (!Current(generation) || _service.Client is not { } client) return;
            try { Bind(client); }
            catch (Exception error) { _host.RecoveryFailed(error); }
        });
    }

    private void Bind(ISimpleFileIpc client, bool initial = false)
    {
        if (ReferenceEquals(Client, client)) return;
        Unbind();
        if (_host.WatchFiles) _subscription = client.On<FileChangeEvent>(Protocol.FileChangeEvent, change =>
            _host.Dispatch(() =>
            {
                // The old watcher may already have an event on the UI queue.
                if (ReferenceEquals(client, Client) && ReferenceEquals(client, _service.Client))
                    _host.FileChanged(change);
            }));
        Client = client;
        if (initial) return;
        _operations!.ReplaceIpc(client);
        _host.ClientReplaced();
    }

    private void Unbind()
    {
        Client = null;
        _subscription?.Dispose();
        _subscription = null;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _service.Disconnected -= OnDisconnected;
        _service.ClientChanged -= OnClientChanged;
        _operations = null;
        Unbind();
    }
}
