namespace SimpleFile.Core;

public sealed record TransferDriveActivity(string Id, string Label, int Running, int Paused, int Queued)
{
    public override string ToString() => Label;
}

public readonly record struct TransferRatePoint(double SecondsAgo, double BytesPerSecond);

/// <summary>60 seconds of local writes and provider transfer payloads. A drive view includes jobs that use that drive, each counted once.</summary>
public sealed class TransferActivity
{
    public const int Seconds = 60;
    private readonly Dictionary<string, ulong> _previous = [];
    private readonly Queue<(double At, Dictionary<string, double> Rates)> _samples = new();
    private readonly Dictionary<string, string> _names = [];
    private double? _last;
    public IReadOnlyList<TransferDriveActivity> Drives { get; private set; } = [];

    // A drive stays selectable until its last sample leaves the graph. Jobs
    // with no resolved drive can still have a nonzero combined rate.
    internal bool NeedsSamples => _previous.Count != 0 || _names.Count != 0
        || _samples.Any(sample => sample.Rates[""] > 0);

    internal void ObserveAdded(double at, TransferOperationViewModel operation)
    {
        if (operation.IsTerminal) return;
        if (!NeedsSamples)
        {
            // Restart the clock after an idle period. The first burst should
            // not be averaged over the time the window spent at rest.
            _last = at;
            _samples.Clear();
            _samples.Enqueue((at, new() { [""] = 0 }));
        }
        // Keep fast jobs that finish between two timer ticks. Rows already
        // complete when the window opens are history and must stay excluded.
        _previous.TryAdd(operation.Id, 0);
    }

    public void Sample(double at, IEnumerable<TransferOperationViewModel> operations)
    {
        if (_last is { } last && at - last < .1) return;
        var elapsed = at - (_last ?? at);
        var rates = new Dictionary<string, double> { [""] = 0 };
        var current = new Dictionary<string, ulong>();
        var counts = new Dictionary<string, (int Running, int Paused, int Queued)> { [""] = default };
        foreach (var op in operations)
        {
            if (op.IsExternal && !op.HasTransferActivity || op.IsTerminal && !_previous.ContainsKey(op.Id)) continue;
            if (!op.IsTerminal) current[op.Id] = op.BytesWritten;
            var before = _previous.GetValueOrDefault(op.Id);
            var rate = elapsed > 0 && op.BytesWritten >= before ? (op.BytesWritten - before) / elapsed : 0;
            void Add(string id)
            {
                rates[id] = rates.GetValueOrDefault(id) + rate;
                var status = counts.GetValueOrDefault(id);
                if (op.IsPaused) status.Paused++;
                else if (op.Status == TransferOperationStatus.Queued) status.Queued++;
                else if (!op.IsTerminal) status.Running++;
                counts[id] = status;
            }
            Add("");
            foreach (var drive in (op.Drives ?? []).DistinctBy(d => d.Id))
            {
                if (string.IsNullOrEmpty(drive.Id)) continue;
                _names[drive.Id] = string.IsNullOrWhiteSpace(drive.Name) ? drive.Kind : $"{drive.Name} · {drive.Kind.ToUpperInvariant()}";
                Add(drive.Id);
            }
        }
        _previous.Clear();
        foreach (var pair in current) _previous[pair.Key] = pair.Value;
        _last = at;
        _samples.Enqueue((at, rates));
        while (_samples.TryPeek(out var point) && at - point.At > Seconds) _samples.Dequeue();
        foreach (var key in _names.Keys.Where(k => !_samples.Any(s => s.Rates.ContainsKey(k))).ToList()) _names.Remove(key);
        Drives = new[] { KeyValuePair.Create("", "All drives") }.Concat(_names.OrderBy(n => n.Value))
            .Select(n => new TransferDriveActivity(n.Key, n.Value, counts.GetValueOrDefault(n.Key).Running,
                counts.GetValueOrDefault(n.Key).Paused, counts.GetValueOrDefault(n.Key).Queued)).ToArray();
    }

    public IReadOnlyList<TransferRatePoint> Series(string id = "") =>
        _samples.Select(s => new TransferRatePoint(_last.GetValueOrDefault() - s.At, s.Rates.GetValueOrDefault(id))).ToArray();
}
