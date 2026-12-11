namespace SimpleFile.Tests;

/// <summary>
/// One dedicated thread with its own synchronization context, as a window's dispatcher has: every await in the
/// code it runs resumes on it, one continuation at a time. The app calls the transfer queue only from its window's
/// thread, and the queue counts on that; xUnit's own context resumes awaits on several threads at once.
/// </summary>
internal sealed class FakeUiThread : IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;

    public FakeUiThread()
    {
        _thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new Context(this));
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        })
        {
            IsBackground = true,
            Name = "Fake UI thread",
        };
        _thread.Start();
    }

    public int ThreadId => _thread.ManagedThreadId;

    /// <summary>Runs <paramref name="work"/> on a thread of its own, as on a window's thread.</summary>
    public static async Task Run(Func<Task> work)
    {
        using var ui = new FakeUiThread();
        await ui.RunAsync(work);
    }

    public Task RunAsync(Func<Task> work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try
            {
                await work();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }, null);
        return completion.Task;
    }

    public void Dispose() => _queue.CompleteAdding();

    private void Post(SendOrPostCallback callback, object? state)
    {
        try
        {
            _queue.Add((callback, state));
        }
        catch (InvalidOperationException)
        {
            // Disposed: nothing runs any more.
        }
    }

    private sealed class Context(FakeUiThread owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => owner.Post(d, state);

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public override SynchronizationContext CreateCopy() => this;
    }
}
