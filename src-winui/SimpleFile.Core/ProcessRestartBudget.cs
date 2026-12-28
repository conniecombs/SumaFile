namespace SimpleFile.Core;

// Each serialized owner has an independent budget. Count failed launches
// too, so a missing or broken executable cannot cause a restart loop.
internal sealed class ProcessRestartBudget(string exhausted)
{
    private readonly Queue<long> _attempts = new();

    internal void Reserve(long now)
    {
        while (_attempts.TryPeek(out var last) && now - last >= PilotEndpoint.CrashWindowSeconds * 1000L)
            _attempts.Dequeue();
        if (_attempts.Count >= PilotEndpoint.CrashLimit - 1)
            throw new IOException(exhausted);
        _attempts.Enqueue(now);
    }
}
