namespace SimpleFile.Core;

/// <summary>One review or version list, used on the UI thread. A cancelled database
/// read can finish after the next page has already been published.</summary>
internal sealed class SyncReviewPager
{
    internal const int PageSize = 100;
    private CancellationTokenSource? _current;
    private int _readers;
    private TaskCompletionSource? _drained;
    private bool _closed;
    private IDisposable? _retiringPlan;

    internal bool Busy => _current is not null;
    // A current page can be usable while older reads are still closing SQLite handles.
    // Saving moves the database, and accepting hands disposal to the runner.
    internal Task ReadersFinished => _readers == 0 ? Task.CompletedTask
        : (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    internal bool HasPage { get; private set; }
    internal bool HasNext { get; private set; }
    internal long Offset { get; private set; }
    internal long Number => Offset / PageSize + 1;
    internal static long Pages(long count) => count > 0 ? (count - 1) / PageSize + 1 : 0;

    internal bool TryJump(string text, long count, out long offset)
    {
        offset = Offset;
        if (_closed || Busy || !long.TryParse(text, out var number)
            || number < 1 || number > Pages(count) || (HasPage && number == Number)) return false;
        offset = (number - 1) * PageSize;
        return true;
    }

    internal async Task<bool> LoadAsync<T>(long offset, Func<CancellationToken, Task<IReadOnlyList<T>>> read,
        Action<IReadOnlyList<T>> publish, Action<Exception> fail, Action finish, CancellationToken work = default)
    {
        if (_closed) return false;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(work);
        var previous = _current;
        _current = pending;
        _readers++;
        HasNext = HasPage = false;
        try
        {
            previous?.Cancel();
            pending.Token.ThrowIfCancellationRequested();
            var rows = await read(pending.Token);
            if (_current != pending || pending.IsCancellationRequested) return false;
            Offset = offset;
            HasNext = rows.Count > PageSize;
            publish(rows.Take(PageSize).ToList());
            if (_current != pending) return false;
            HasPage = true;
            return true;
        }
        catch (Exception error)
        {
            if (_current == pending && !pending.IsCancellationRequested)
            {
                // Previous and Go still refer to the requested page after a read failure.
                Offset = offset;
                HasNext = false;
                fail(error);
            }
            return false;
        }
        finally
        {
            if (--_readers == 0)
            {
                _drained?.TrySetResult();
                _drained = null;
                ReleasePlan();
            }
            if (_current == pending)
            {
                _current = null;
                finish();
            }
        }
    }

    // Detach before cancellation so even a synchronous completion leaves the controls alone.
    internal void Close(IDisposable? plan)
    {
        if (_closed) return;
        _closed = true;
        var current = _current;
        _current = null;
        _retiringPlan = plan;
        try { current?.Cancel(); }
        finally { if (_readers == 0) ReleasePlan(); }
    }

    private void ReleasePlan()
    {
        var plan = _retiringPlan;
        _retiringPlan = null;
        plan?.Dispose();
    }
}
