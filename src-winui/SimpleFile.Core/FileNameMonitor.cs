namespace SimpleFile.Core;

/// <summary>
/// One writer across independent windows. No watcher, lease file or recurring work when all
/// roots are manual. A bounded list of changed paths falls back to a full pass on overflow.
/// </summary>
internal sealed class FileNameMonitor(FileNameCatalog catalog) : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _run;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;
    private volatile string? _status;
    private volatile bool _transferring;

    internal string? Status => _status;
    internal bool Transferring { set => _transferring = value; }

    // Only a worker touches these handles. When editing a location the next
    // worker waits for the previous writer, keeping other live roots subscribed.
    private readonly Dictionary<string, Watch> _active = new(StringComparer.OrdinalIgnoreCase);

    internal void Start() => Schedule(null, default);

    internal Task RefreshAsync(string path, IProgress<IndexProgress>? progress, CancellationToken token,
        bool live, string exclusions) =>
        Schedule(ct =>
        {
            // Watch before the first read. Edits during a long scan are replayed
            // afterwards. Overflow still requires one full reconciliation.
            Watch? prepared = null;
            if (live)
            {
                try { prepared = new Watch(path, catalog.DatabasePath, rescan: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // A manual snapshot is still useful. The live loop retries.
                }
            }
            try
            {
                catalog.Refresh(path, progress, ct, live, exclusions);
                if (prepared is null) return;
                if (_active.Remove(prepared.Root, out var old)) old.Dispose();
                _active.Add(prepared.Root, prepared);
                prepared = null;
            }
            finally { prepared?.Dispose(); }
        }, token);

    internal Task RemoveAsync(string path, CancellationToken token) =>
        Schedule(ct => catalog.Remove(path, ct), token);

    internal Task SetLiveAsync(string path, bool live, CancellationToken token) =>
        Schedule(ct => catalog.SetLive(path, live, ct), token);

    private Task Schedule(Action<CancellationToken>? edit, CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed)
                return edit is null ? Task.CompletedTask : Task.FromException(new ObjectDisposedException(nameof(FileNameMonitor)));
            if (edit is null && _run is { IsCancellationRequested: false }) return Task.CompletedTask;
            var previous = _worker;
            var old = _run;
            var cts = _run = new CancellationTokenSource();
            old?.Cancel();
            var ready = edit is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _worker = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    if (edit is not null)
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, token);
                        try
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            edit(linked.Token);
                            ready!.SetResult();
                        }
                        catch (OperationCanceledException) { ready!.SetCanceled(linked.Token); }
                        catch (Exception error) { ready!.SetException(error); }
                    }
                    await RunAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception error) { _status = "Updates stopped. " + error.Message; }
                finally
                {
                    ready?.TrySetCanceled();
                    lock (_gate)
                    {
                        if (_run == cts)
                        {
                            ClearWatches();
                            _run = null;
                        }
                        cts.Dispose();
                    }
                }
            });
            return ready?.Task ?? Task.CompletedTask;
        }
    }

    private void ClearWatches()
    {
        foreach (var watch in _active.Values) watch.Dispose();
        _active.Clear();
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            _run?.Cancel();
            return _worker;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _run?.Cancel();
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            _status = null;
            var roots = catalog.Locations().Where(root => root.Live).ToArray();
            if (roots.Length == 0) return;
            using var lease = TryAcquire();
            if (lease is null)
            {
                ClearWatches();
                _status = "Updates are running in another window.";
                await Task.Delay(5000, token).ConfigureAwait(false);
                continue;
            }

            var checkAt = 0L;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= checkAt)
                {
                    var current = catalog.Locations().Where(root => root.Live).Select(root => root.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (current.Count == 0) return;
                    foreach (var (path, watch) in _active.ToArray())
                    {
                        if (current.Contains(path) && watch.Attached()) continue;
                        _active.Remove(path);
                        watch.Dispose();
                    }
                    foreach (var path in current)
                    {
                        if (_active.ContainsKey(path)) continue;
                        try { _active[path] = new Watch(path, catalog.DatabasePath); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            _status = "Could not watch " + path + ". " + e.Message;
                        }
                    }
                    checkAt = Environment.TickCount64 + 5000;
                }
                if (!_transferring && !ForegroundTaskScheduler.Shared.IsForegroundActive)
                {
                    foreach (var watch in _active.Values)
                    {
                        if (watch.Failed || !watch.Take(out var changes) || !watch.Attached()) continue;
                        try
                        {
                            _status = "Updating " + watch.Root;
                            var location = catalog.UpdateLive(watch.Root, changes, YieldToUser, token);
                            _status = location is null ? null : "Live updates on";
                        }
                        catch (OperationCanceledException)
                        {
                            // Take consumed the batch. An interrupted transaction
                            // must be reconciled by the successor too.
                            watch.Rescan();
                            token.ThrowIfCancellationRequested();
                            _status = "Waiting for file transfers to finish.";
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            watch.Failed = true;
                            _status = "Keeping the last index. " + error.Message;
                        }
                    }
                }
                await Task.Delay(600, token).ConfigureAwait(false);
            }
        }
    }

    private FileStream? TryAcquire()
    {
        try
        {
            return new FileStream(catalog.LeasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException) { return null; }
    }

    private void YieldToUser(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_transferring) throw new OperationCanceledException();
        if (ForegroundTaskScheduler.Shared.IsForegroundActive)
            ForegroundTaskScheduler.Shared.YieldOrThrottleAsync(token).GetAwaiter().GetResult();
    }

    private sealed class Watch : IDisposable
    {
        private readonly object _gate = new();
        private readonly FileSystemWatcher _watcher;
        private readonly string _profile = SumaFilePaths.IndexExclusion;
        private readonly string _identity;
        private readonly string _db;
        private Dictionary<string, bool> _changes = new(StringComparer.Ordinal);
        private bool _rescan;
        internal string Root { get; }
        internal volatile bool Failed;

        internal Watch(string root, string database, bool rescan = true)
        {
            _rescan = rescan;
            _db = database;
            Root = FileNameCatalog.CheckRoot(root);
            _identity = SyncPaths.RootIdentity(Root);
            _watcher = new FileSystemWatcher(Root)
            {
                IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite
                    | NotifyFilters.Attributes | NotifyFilters.Size,
            };
            _watcher.Created += (_, e) => Record(e.FullPath, true);
            _watcher.Deleted += (_, e) => Record(e.FullPath, true);
            _watcher.Changed += (_, e) => Record(e.FullPath, false);
            _watcher.Renamed += (_, e) => { Record(e.OldFullPath, true); Record(e.FullPath, true); };
            _watcher.Error += (_, e) =>
            {
                if (e.GetException() is not InternalBufferOverflowException) Failed = true;
                Rescan();
            };
            try { _watcher.EnableRaisingEvents = true; }
            catch { _watcher.Dispose(); throw; }
        }

        // FileSystemWatcher can silently follow a renamed directory by its
        // handle. Reattach to the configured path even if no changes arrive.
        internal bool Attached()
        {
            if (Failed) return false;
            try
            {
                FileNameCatalog.CheckRoot(Root);
                if (_identity.Length == 0 || _identity == SyncPaths.RootIdentity(Root)) return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Failed = true;
            return false;
        }

        private void Record(string path, bool structural)
        {
            if (SyncPaths.Under(path, _profile) || FileNameCatalog.IsDatabaseFile(_db, path)) return;
            lock (_gate)
            {
                if (_rescan) return;
                if (_changes.Count >= 4096) { Rescan(); return; }
                _changes[path] = structural || _changes.GetValueOrDefault(path);
            }
        }

        internal void Rescan()
        {
            lock (_gate) { _changes.Clear(); _rescan = true; }
        }

        internal bool Take(out IReadOnlyDictionary<string, bool>? batch)
        {
            lock (_gate)
            {
                batch = _rescan ? null : _changes;
                if (!_rescan && _changes.Count == 0) return false;
                _changes = new(StringComparer.Ordinal);
                _rescan = false;
                return true;
            }
        }

        public void Dispose() => _watcher.Dispose();
    }
}
