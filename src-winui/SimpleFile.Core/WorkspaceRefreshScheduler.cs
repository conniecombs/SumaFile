namespace SimpleFile.Core;

/// <summary>One UI-thread timer per window. A new start replaces the previous tick.</summary>
internal interface IWorkspaceRefreshTimer
{
    void Start(TimeSpan interval, Action tick);
    void Stop();
}

/// <summary>
/// Workspace notifications can come from any thread. Only the dispatcher touches
/// the timer, reads the panes or applies the update. During a listing the first
/// change sets a deadline. Each additional change shares it, so a continuous
/// stream of chunks cannot postpone the next frame indefinitely.
/// </summary>
internal sealed class WorkspaceRefreshScheduler(
    Func<Action, bool> enqueue, IWorkspaceRefreshTimer timer, Func<bool> listing, Func<bool> applying, Action sync)
{
    private static readonly TimeSpan ListingInterval = TimeSpan.FromMilliseconds(75);
    private const int Idle = 0, Queued = 1, Closed = 2;
    private int _state;
    private bool _delayed;

    internal void Request()
    {
        if (Interlocked.CompareExchange(ref _state, Queued, Idle) != Idle) return;
        if (!enqueue(Dispatch)) Interlocked.CompareExchange(ref _state, Idle, Queued);
    }

    private void Dispatch()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, Queued) != Queued) return;
        if (listing()) Delay();
        else Flush();
    }

    private void Delay()
    {
        if (_delayed) return;
        _delayed = true;
        timer.Start(ListingInterval, Tick);
    }

    private void Tick()
    {
        if (!_delayed) return;
        _delayed = false;
        Flush();
    }

    private void Flush()
    {
        if (applying())
        {
            Delay();
            return;
        }
        if (_delayed)
        {
            _delayed = false;
            timer.Stop();
        }
        sync();
    }

    internal void Close()
    {
        if (Interlocked.Exchange(ref _state, Closed) == Closed) return;
        _delayed = false;
        timer.Stop();
    }
}
