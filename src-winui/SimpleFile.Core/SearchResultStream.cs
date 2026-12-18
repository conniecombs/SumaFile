using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// One provider attempt. Rows and counts share a dispatcher slot. Only immutable snapshots cross
/// into the pane, and only the provider's final reply determines the order of a successful search.
/// </summary>
internal sealed class SearchResultStream(
    Action<Action> dispatch,
    Func<SearchResultStream, bool> isCurrent,
    Action<int> reportCount,
    Action<SearchResult[]> publish,
    CancellationToken token,
    Func<long>? milliseconds = null)
{
    private readonly object _gate = new();
    private List<SearchResult>? _rows = [];
    private int? _count;
    private Action? _flush;
    private bool _queued;
    private long _lastPublication;
    private int _published;

    internal void Add(SearchResult[] batch) => Queue(batch, null);
    internal void ReportCount(int count) => Queue(null, count);

    private void Queue(SearchResult[]? batch, int? count)
    {
        lock (_gate)
        {
            if (_rows is null || token.IsCancellationRequested) return;
            if (batch is not null) _rows.AddRange(batch);
            _count = count;
            if (_queued) return;
            _queued = true;
        }
        dispatch(_flush ??= Flush);
    }

    private void Flush()
    {
        if (!isCurrent(this)) return;
        SearchResult[]? snapshot = null;
        int? count;
        lock (_gate)
        {
            if (_rows is null || token.IsCancellationRequested) return;
            _queued = false;
            var now = milliseconds?.Invoke() ?? Environment.TickCount64;
            if (_rows.Count > _published && (_published == 0 || now - _lastPublication >= 90))
            {
                _lastPublication = now;
                _published = _rows.Count;
                snapshot = _rows.ToArray();
            }
            count = _count ?? snapshot?.Length;
            _count = null;
        }

        if (count is { } value) reportCount(value);
        if (snapshot is not null && isCurrent(this)) publish(snapshot);
    }

    // Cancellation and failure keep the rows already received, including a batch waiting for the UI.
    // A fallback, a cleared pane or a successful final snapshot supersedes the entire stream.
    internal SearchResult[]? Close(bool keepPartial = false)
    {
        lock (_gate)
        {
            var rows = _rows;
            _rows = null;
            return keepPartial && rows is not null && rows.Count > _published ? rows.ToArray() : null;
        }
    }
}
