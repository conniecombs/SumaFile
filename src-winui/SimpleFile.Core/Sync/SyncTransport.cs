using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed record SyncConflictDecision(SyncAction Action, bool ApplyToRemaining = false);

/// <summary>Pause between batches and ask the transfer engine to pause an active large copy too.</summary>
public sealed class SyncControl
{
    internal TransferQueueStore? ReviewStore { get; init; }
    public Func<SyncRow, CancellationToken, Task<SyncConflictDecision>>? ReviewConflict { get; init; }
    private readonly object _gate = new();
    private TaskCompletionSource? _resume;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private CopyProgress? _active;
    public bool IsPaused { get { lock (_gate) return _resume is not null; } }

    internal Task ReadyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate) return _resume?.Task.WaitAsync(token) ?? Task.CompletedTask;
    }

    private void Release()
    {
        lock (_gate)
        {
            _resume?.TrySetResult();
            _resume = null;
        }
    }

    public async Task SetPausedAsync(bool paused, CancellationToken token = default)
    {
        await _changes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CopyProgress? copy;
            lock (_gate)
            {
                if (paused == (_resume is not null)) return;
                if (paused) _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                copy = _active;
            }
            // Hold the local gate until the backend has processed Resume.
            // A failed request leaves the control in its previous state.
            if (copy?.Running == true)
            {
                try { await copy.ChangeAsync(paused, token).ConfigureAwait(false); }
                catch
                {
                    if (paused) Release();
                    throw;
                }
            }
            if (!paused) Release();
        }
        finally { _changes.Release(); }
    }

    internal CopyProgress Track(Func<string, bool, CancellationToken, Task<bool>> change, IProgress<ProgressUpdate>? downstream)
    {
        var copy = new CopyProgress(this, change, downstream);
        lock (_gate) _active = copy;
        return copy;
    }

    // The client allocates an ID before the service registers it. Only the
    // first progress event proves that the task can receive a Pause request.
    // Serialize that handoff with Resume, including a rapid double click.
    internal sealed class CopyProgress(SyncControl owner,
        Func<string, bool, CancellationToken, Task<bool>> change, IProgress<ProgressUpdate>? downstream)
        : IProgress<ProgressUpdate>, IDisposable
    {
        private string? _id;
        internal bool Running { get; private set; }
        internal Task<bool> ChangeAsync(bool pause, CancellationToken token) => change(_id!, pause, token);

        public void Report(ProgressUpdate value)
        {
            if (Interlocked.CompareExchange(ref _id, value.OperationId, null) is null)
                _ = StartedAsync();
            downstream?.Report(value);
        }

        private async Task StartedAsync()
        {
            await owner._changes.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (owner._gate)
                {
                    if (owner._active != this) return;
                    Running = true;
                    if (owner._resume is null) return;
                }
                try { await ChangeAsync(true, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or IpcException or InvalidOperationException or OperationCanceledException)
                {
                    // The service may have finished the batch. The local gate
                    // still protects publication and the following batches.
                }
            }
            finally { owner._changes.Release(); }
        }

        public void Dispose()
        {
            lock (owner._gate)
                if (owner._active == this) owner._active = null;
        }
    }
}

internal enum SyncCheckpoint
{
    Staged, BeforeRetire, MovedToVersions, Retired, Published, Recorded,
    ConflictFirstStaged, ConflictBothStaged, ConflictCopyPublished, ConflictRenamed
}

internal interface ISyncTransport
{
    // A test transport can end a disposable child process at each boundary.
    void Checkpoint(SyncCheckpoint step) { }
    Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root, SyncControl control,
        IProgress<ProgressUpdate>? progress, CancellationToken token);
    Task<string?> RecycleAsync(string path);
}

internal sealed class ServiceSyncTransport(FileOperationService service, TransferPolicy policy) : ISyncTransport
{
    public async Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root, SyncControl control,
        IProgress<ProgressUpdate>? progress, CancellationToken token)
    {
        using var tracked = control.Track((id, pause, ct) => pause
            ? service.PauseOperationAsync(id, ct) : service.ResumeOperationAsync(id, ct), progress);
        await control.ReadyAsync(token).ConfigureAwait(false);
        return await service.WithoutJournal().CopyItemsAsync(files, root, tracked,
            ct: token, policy: policy).ConfigureAwait(false);
    }

    public async Task<string?> RecycleAsync(string path) =>
        (await service.TrashAsync([path]).ConfigureAwait(false)).FirstOrDefault();
}
