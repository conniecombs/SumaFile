namespace SimpleFile.Core;

/// <summary>
/// Collects watcher changes on the window's dispatcher. New events extend the
/// quiet period or start the next batch. Only closing the window cancels a
/// refresh already handed to the workspace.
/// </summary>
internal sealed class FolderRefreshQueue(
    Func<string[], CancellationToken, Task> refresh, Action<string> reportError, int quietMilliseconds = 350)
{
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _running;
    private bool _closed;
    private long _deadline;
    private long _due;

    public void Close()
    {
        _closed = true;
        _pending.Clear();
        _running?.Cancel();
    }

    public Task EnqueueAsync(IReadOnlyList<string> paths)
    {
        if (_closed || paths.Count == 0) return Task.CompletedTask;
        var now = Environment.TickCount64;
        // A continuous stream must still make progress. A single waiting
        // task checks the updated deadline instead of restarting per event.
        if (_pending.Count == 0) _deadline = now + 4L * quietMilliseconds;
        _due = Math.Min(_deadline, now + quietMilliseconds);
        _pending.UnionWith(paths);
        return _running is null ? DrainAsync() : Task.CompletedTask;
    }

    private async Task DrainAsync()
    {
        using var request = new CancellationTokenSource();
        _running = request;
        try
        {
            while (!_closed && _pending.Count != 0)
            {
                var remaining = _due - Environment.TickCount64;
                if (remaining > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), request.Token);
                    continue;
                }

                string[] batch = [.. _pending];
                _pending.Clear();
                try
                {
                    await refresh(batch, request.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    if (!_closed) reportError(exception.Message);
                }
            }
        }
        catch (OperationCanceledException) when (_closed) { }
        finally
        {
            _running = null;
        }
    }
}
