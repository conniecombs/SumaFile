namespace SimpleFile.Core;

/// <summary>
/// Queues the loads of plugin-provided bodies (sidebar sections and panels), so plugin code never runs inline
/// inside the host method that asked for it, such as a layout pass or a workspace sync (carry-over #82). A key is
/// queued at most once while it waits; keys carry their slot (<c>sidebar:</c>, <c>panel:</c>), so two slots never drop
/// each other's load.
/// </summary>
public sealed class PluginBodyLoadQueue
{
    private readonly Func<Action, bool> _enqueue;
    private readonly Action<Exception>? _report;

    /// <param name="enqueue">Runs a callback later on the UI thread, for example at low dispatcher priority.</param>
    public PluginBodyLoadQueue(Action<Action> enqueue)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        _enqueue = callback => { enqueue(callback); return true; };
    }

    private PluginBodyLoadQueue(Func<Action, bool> enqueue, Action<Exception> report)
    {
        _enqueue = enqueue;
        _report = report;
    }

    // WinUI may reject a dispatch during window shutdown.
    internal static PluginBodyLoadQueue ForDispatcher(Func<Action, bool> enqueue, Action<Exception> report) =>
        new(enqueue, report);

    private readonly object _lock = new();
    // The ticket of each waiting key; a queued callback whose ticket is no longer the key's does nothing.
    private readonly Dictionary<string, long> _pending = new(StringComparer.Ordinal);
    private long _tickets;

    /// <summary>
    /// Queues <paramref name="load"/> under <paramref name="key"/>. False, and nothing queued, when that key is already
    /// waiting or dispatch is refused. Never runs <paramref name="load"/> inline; the queued callback clears the pending mark before it starts it.
    /// </summary>
    public bool Request(string key, Func<Task> load)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(load);
        long ticket;
        lock (_lock)
        {
            if (_pending.ContainsKey(key))
            {
                return false;
            }

            ticket = ++_tickets;
            _pending[key] = ticket;
        }

        var accepted = false;
        try
        {
            accepted = _enqueue(() => Run(key, ticket, load));
            return accepted;
        }
        finally
        {
            // Forget and a newer request can race a rejection. Remove only our own ticket.
            if (!accepted) Take(key, ticket);
        }
    }

    /// <summary>Drops the waiting load of <paramref name="key"/>, if any; its queued callback then does nothing.</summary>
    public void Forget(string key)
    {
        lock (_lock)
        {
            _pending.Remove(key);
        }
    }

    public bool IsPending(string key)
    {
        lock (_lock)
        {
            return _pending.ContainsKey(key);
        }
    }

    private bool Take(string key, long ticket)
    {
        lock (_lock)
        {
            return _pending.TryGetValue(key, out var current) && current == ticket && _pending.Remove(key);
        }
    }

    private void Run(string key, long ticket, Func<Task> load)
    {
        if (Take(key, ticket)) _ = ObserveAsync(load);
    }

    private async Task ObserveAsync(Func<Task> load)
    {
        try { await load().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // A provider or its error reporter must never take down the dispatcher.
            try { _report?.Invoke(error); }
            catch (Exception reportingError) { System.Diagnostics.Debug.WriteLine(reportingError.GetType().Name); }
        }
    }
}
