using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Count limits alone would still retain hundreds of MB of long paths. Keep a
// separate text allowance for each outcome so a large copy cannot hide errors.
internal sealed class SyncResultCapture
{
    internal const int DetailLimit = 1_000;
    internal const int CompletedLimit = 5_000;
    private readonly List<SyncResultItem> _items = [];
    private sealed class Budget(int slots, int chars)
    {
        internal int Slots = slots;
        internal int Characters = chars;
    }
    private readonly Budget _completed = new(CompletedLimit, 1024 * 1024);
    private readonly Budget _failed = new(DetailLimit, 512 * 1024);
    private readonly Budget _skipped = new(DetailLimit, 256 * 1024);
    private readonly Budget _protected = new(DetailLimit, 256 * 1024);
    internal IEnumerable<SyncResultItem> Items => _items;

    internal void Add(SyncRow row, SyncItemOutcome outcome, SyncPreviousItem? previous = null,
        string? detail = null, long bytes = 0, string? conflictPath = null)
    {
        var budget = outcome switch
        {
            SyncItemOutcome.Completed => _completed,
            SyncItemOutcome.Failed => _failed,
            SyncItemOutcome.Skipped => _skipped,
            _ => _protected,
        };
        if (budget.Slots == 0) return;
        var length = (long)row.Path.Length + (detail?.Length ?? 0) + (conflictPath?.Length ?? 0)
            + (row.LeftHash?.Length ?? 0) + (row.RightHash?.Length ?? 0);
        if (length > budget.Characters) return;
        budget.Slots--;
        budget.Characters -= (int)length;
        _items.Add(new(row.Path, row.Action, outcome, row.Replace, bytes, previous, conflictPath, detail,
            row.LeftHash, row.RightHash));
    }
}

public sealed partial class SyncPlan
{
    internal SyncRunResults? Results { get; private set; }

    private sealed partial class Execution
    {
        private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
        private readonly SyncResultCapture _results = new();

        private void CaptureDecisions(LocalDatabase db)
        {
            void Capture(SyncAction action, SyncItemOutcome outcome)
            {
                using var rows = db.Prepare($"SELECT {Columns}{Joined}WHERE c.action=? ORDER BY c.id LIMIT ?");
                rows.Bind(1, (int)action).Bind(2, SyncResultCapture.DetailLimit);
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var row = ReadRow(rows);
                    _results.Add(row, outcome, detail: row.Note);
                }
            }
            if (plan.Summary.Blocked > 0) Capture(SyncAction.Blocked, SyncItemOutcome.Protected);
            if (plan.Summary.Skipped > 0) Capture(SyncAction.Skip, SyncItemOutcome.Skipped);
        }

        private void Complete(SyncRow row, long bytes = 0, string? conflictPath = null)
        {
            Completed++;
            Bytes += bytes;
            _results.Add(row, SyncItemOutcome.Completed, _versions.Previous(row.Path), bytes: bytes, conflictPath: conflictPath);
        }

        internal SyncRunResults Finish(SyncRunStatus status, string? error)
        {
            var summary = plan.Summary;
            var history = JournalSummary;
            var unconfirmed = Math.Max(0, summary.Actions - Completed - Failed - _conflictsSkipped);
            var totals = new SyncResultTotals(summary.Actions, Completed, Failed, summary.Skipped + _conflictsSkipped,
                summary.Blocked, unconfirmed, summary.SameSize, Bytes, history.Versioned, history.Recycled, history.Permanent);
            return new(Pair, plan._resolvedLeft, plan._resolvedRight, _run, _startedUtc, status, error, totals, _results.Items);
        }
    }
}
