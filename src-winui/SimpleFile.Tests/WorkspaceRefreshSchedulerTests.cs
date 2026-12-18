using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class WorkspaceRefreshSchedulerTests
{
    private sealed class Window : IWorkspaceRefreshTimer
    {
        private int _now;
        private int _due;
        private Action? _tick;
        private readonly Queue<Action> _queue = new();
        public bool Listing { get; set; }
        public bool Applying { get; set; }
        public bool Reject { get; set; }
        public int Updates { get; private set; }
        public Action? DuringUpdate { get; set; }
        public WorkspaceRefreshScheduler Scheduler { get; }

        public Window() => Scheduler = new WorkspaceRefreshScheduler(
            Enqueue, this, () => Listing, () => Applying, () =>
            {
                Updates++;
                Applying = true;
                try { DuringUpdate?.Invoke(); }
                finally { Applying = false; }
            });

        private bool Enqueue(Action action)
        {
            if (Reject) return false;
            lock (_queue) _queue.Enqueue(action);
            return true;
        }

        public void DispatchOne() => _queue.Dequeue()();
        public void DispatchAll() { while (_queue.Count > 0) DispatchOne(); }

        public void Start(TimeSpan interval, Action tick)
        {
            _due = _now + (int)interval.TotalMilliseconds;
            _tick = tick;
        }

        public void Stop() => _tick = null;

        public void Advance(int milliseconds)
        {
            _now += milliseconds;
            if (_tick is null || _now < _due) return;
            var tick = _tick;
            _tick = null;
            tick();
        }
    }

    [Fact]
    public void ConcurrentRequestsShareOneEnqueueAndARejectedEnqueueCanRetry()
    {
        var window = new Window { Reject = true };
        window.Scheduler.Request();
        window.Reject = false;
        Parallel.For(0, 128, _ => window.Scheduler.Request());
        window.DispatchAll();
        Assert.Equal(1, window.Updates);
    }

    [Fact]
    public void ListingChunksShareADeadlineAndTheLastChunkFlushesImmediately()
    {
        var window = new Window { Listing = true };
        window.Scheduler.Request();
        window.DispatchOne();
        window.Advance(74);
        window.Scheduler.Request();
        window.DispatchOne();
        Assert.Equal(0, window.Updates);
        window.Advance(1);
        Assert.Equal(1, window.Updates);

        window.Scheduler.Request();
        window.DispatchOne();
        window.Listing = false;
        window.Scheduler.Request();
        window.DispatchOne();
        Assert.Equal(2, window.Updates);
        window.Advance(75);
        Assert.Equal(2, window.Updates);
    }

    [Fact]
    public void AReentrantUpdateWaitsForThePreviousLayoutEvenAcrossTicks()
    {
        var window = new Window();
        window.DuringUpdate = () =>
        {
            window.DuringUpdate = null;
            window.Scheduler.Request();
            window.DispatchOne();
            window.Advance(75);
            Assert.Equal(1, window.Updates);
        };
        window.Scheduler.Request();
        window.DispatchOne();
        window.Advance(75);
        Assert.Equal(2, window.Updates);
    }

    [Fact]
    public void CloseDiscardsQueuedAndTimedUpdatesWithoutAffectingAnotherWindow()
    {
        var first = new Window { Listing = true };
        var second = new Window();
        first.Scheduler.Request();
        first.DispatchOne();
        first.Scheduler.Request();
        second.Scheduler.Request();
        first.Scheduler.Close();
        first.Listing = false;
        first.DispatchAll();
        first.Advance(75);
        first.Scheduler.Request();
        first.DispatchAll();
        second.DispatchAll();
        Assert.Equal(0, first.Updates);
        Assert.Equal(1, second.Updates);
    }
}
