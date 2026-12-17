namespace SimpleFile.Core;

/// <summary>
/// Bounded, read-only filesystem queries made by the shell. A redirector may leave the
/// native call blocked after the caller gives up. Keep that slot until the work actually
/// exits, and isolate each drive from the thread pool and from other drives.
/// </summary>
internal sealed class PathProbe
{
    public static PathProbe Shared { get; } = new();
    private readonly SemaphoreSlim[] _volumes = Enumerable.Range(0, 27).Select(_ => new SemaphoreSlim(2, 2)).ToArray();
    private readonly SemaphoreSlim _remote = new(16, 16);
    private readonly Dictionary<string, Share> _shares = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Share
    {
        public readonly SemaphoreSlim Slots = new(2, 2);
        public int Users;
    }

    // Do not resolve or open the share to choose a slot. Two independent
    // providers must not share a pair of workers just because their hashes collide.
    private (SemaphoreSlim Slot, string? ShareKey) Rent(string path)
    {
        var normal = path.Replace('/', '\\');
        if (normal.StartsWith(@"\\?\", StringComparison.Ordinal) || normal.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            normal = normal[4..];
            if (normal.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) normal = @"\\" + normal[4..];
        }
        if (normal.Length >= 2 && normal[1] == ':' && char.IsAsciiLetter(normal[0]))
            return (_volumes[char.ToUpperInvariant(normal[0]) - 'A'], null);
        if (!normal.StartsWith(@"\\", StringComparison.Ordinal)) return (_volumes[26], null);

        var key = (Path.GetPathRoot(normal) ?? normal).TrimEnd('\\');
        lock (_shares)
        {
            if (!_shares.TryGetValue(key, out var share))
            {
                if (_shares.Count >= 64) throw new TimeoutException("Too many shares are waiting to respond.");
                _shares[key] = share = new();
            }
            share.Users++;
            return (share.Slots, key);
        }
    }

    internal int ActiveShares { get { lock (_shares) return _shares.Count; } }

    internal Task<T> ReadAsync<T>(string path, Func<T> read, TimeSpan timeout, CancellationToken token = default) =>
        RunAsync(path, _ => Task.FromResult(read()), timeout, token);

    internal async Task<T> RunAsync<T>(string path, Func<CancellationToken, Task<T>> read, TimeSpan timeout,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        var (slot, key) = Rent(path);
        bool acquired = false, shared = false, running = false;
        void Release()
        {
            if (shared) _remote.Release();
            if (acquired) slot.Release();
            if (key is not null)
            {
                lock (_shares)
                {
                    if (--_shares[key].Users == 0) _shares.Remove(key);
                }
            }
        }
        try
        {
            await slot.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            // Wait behind earlier calls to this share before using any of
            // the global allowance for remote reads.
            if (key is not null)
            {
                await _remote.WaitAsync(ct).ConfigureAwait(false);
                shared = true;
            }
            var work = Task.Factory.StartNew(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    return await read(ct).ConfigureAwait(false);
                }
                finally { Release(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            running = true;
            _ = work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await work.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("This location didn’t respond in time. Check the drive and try again.");
        }
        finally
        {
            // Once launched, the worker owns its permits even after a timeout.
            if (!running) Release();
        }
    }
}
