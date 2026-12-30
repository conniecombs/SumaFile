using System.Diagnostics;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Progress observed by the journal during one transfer pass.</summary>
internal sealed class TransferJournalProgress(string operationId)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly object _gate = new();
    private ProgressUpdate? _last;
    private ulong _peak;

    public void Observe(ProgressUpdate update)
    {
        if (update.OperationId != operationId) return;
        lock (_gate)
        {
            _peak = Math.Max(_peak, update.Current);
            _last = update;
        }
    }

    public OperationSummary Summary(
        IReadOnlyCollection<TransferResult>? committed,
        IReadOnlyCollection<TransferResult>? skipped = null,
        IReadOnlyList<TransferFailure>? failures = null)
    {
        // A stopped pass can withdraw in-flight progress. Preserve the
        // highest reading separately from the authoritative last report.
        lock (_gate)
        {
            return new()
            {
                Duration = Stopwatch.GetElapsedTime(_started),
                Bytes = _last?.Current,
                PeakBytes = _peak > _last?.Current ? _peak : null,
                TransferredBytes = _last?.Transferred,
                TotalBytes = _last?.Total,
                Files = _last?.CurrentFiles,
                TotalFiles = _last?.TotalFiles,
                Items = committed?.Count,
                Skipped = skipped is { Count: > 0 } ? skipped.Count : null,
                Failures = failures,
            };
        }
    }
}
