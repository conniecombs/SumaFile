using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// A snapshot of a service-sorted view. Only resident entries have FileEntry objects.
/// Indices are absolute offsets into the view and are in the same order as Entries.
/// </summary>
internal sealed record ListingWindowSnapshot(int Total, int[] Indices, IReadOnlyList<FileEntry> Entries)
{
    // The same slot in another folder or sort order may refer to a completely
    // different file, even when the two views have the same number of rows.
    public object Identity { get; init; } = new();
}

/// <summary>
/// All state belongs to one view revision and is accessed under the workspace gate.
/// Keep the first page, the last few viewports and any pages with a selected row.
/// Only the current viewport and one page ahead can request more data.
/// </summary>
internal sealed class ListingWindow
{
    public const int Threshold = 16_384;
    // A filter edit may be superseded by the very next keystroke. Avoid retrieving
    // thousands of transient matches before the user has finished typing.
    internal const int FilterThreshold = 2_048;
    internal static bool ShouldPage(PaneListing listing) =>
        listing.Total >= Threshold || listing.Total >= FilterThreshold && !string.IsNullOrWhiteSpace(listing.Request.Filter);
    public const int PageRows = 256;
    private const int CachePages = 8;
    private readonly SortedDictionary<int, IReadOnlyList<FileEntry>> _pages = [];
    private readonly Dictionary<int, long> _lastUsed = [];
    private readonly HashSet<int> _pinned = [];
    private int _seekPage = -1;
    private int[] _wanted = [];
    private long _clock;
    private int _first;
    private bool _forward = true;
    public int WorkerEpoch { get; set; } = -1;
    public ListingWindowSnapshot Snapshot { get; private set; }

    public ListingWindow(int total, IReadOnlyList<FileEntry> entries)
    {
        Snapshot = new(total, Enumerable.Range(0, entries.Count).ToArray(), entries);
        for (var offset = 0; offset < entries.Count; offset += PageRows)
        {
            _pages[offset] = entries.Skip(offset).Take(PageRows).ToArray();
            _lastUsed[offset] = ++_clock;
        }
    }

    public void Request(int first, int last, bool prefetch)
    {
        first = Math.Clamp(first, 0, Snapshot.Total - 1);
        last = Math.Clamp(last, first, (int)Math.Min(Snapshot.Total - 1L, first + PageRows * 3L));
        if (first != _first) _forward = first > _first;
        _first = first;
        var start = first / PageRows;
        var end = last / PageRows;
        List<int> wanted = [];
        for (var page = start; page <= end; page++) wanted.Add(page * PageRows);
        var next = _forward ? end + 1 : start - 1;
        // Opening a folder usually shows only the first few dozen rows.
        // Wait for movement through that first page before reading its neighbour.
        if (prefetch && last >= PageRows / 2 && next >= 0 && next * (long)PageRows < Snapshot.Total)
            wanted.Add(next * PageRows);
        _wanted = [.. wanted];
        foreach (var offset in _wanted)
        {
            if (_pages.ContainsKey(offset)) _lastUsed[offset] = ++_clock;
        }
    }

    public int NextOffset() => Array.FindIndex(_wanted, offset => !_pages.ContainsKey(offset)) is var i && i >= 0
        ? _wanted[i] : -1;

    public bool Add(int offset, IReadOnlyList<FileEntry> entries, ExplorerPane pane)
    {
        if (!_wanted.Contains(offset)) return false;
        _pages[offset] = entries;
        _lastUsed[offset] = ++_clock;
        Publish(pane);
        return true;
    }

    // No index moved. Keep the viewport and selection in place. Copy only the
    // pages that changed because a selection worker can still hold an older page.
    public bool TryUpdate(ListingViewDelta delta, ExplorerPane pane, out bool changed)
    {
        changed = false;
        if (delta.Total != Snapshot.Total) return false;
        Dictionary<int, FileEntry[]>? edits = null;
        foreach (var change in delta.Changes)
        {
            if (change.Kind != ListingViewChange.Update || change.Entry is not { } entry
                || change.Index >= delta.Total || !string.IsNullOrEmpty(change.RenamedFrom)) return false;
            var index = (int)change.Index;
            var start = index / PageRows * PageRows;
            if (!_pages.TryGetValue(start, out var page)) continue;
            if (page[index - start].Path != entry.Path) return false;
            edits ??= [];
            if (!edits.TryGetValue(start, out var copy)) edits[start] = copy = [.. page];
            copy[index - start] = entry;
        }
        if (edits is null) return true;
        foreach (var (start, rows) in edits) _pages[start] = rows;
        Publish(pane);
        changed = true;
        return true;
    }

    public Dictionary<int, IReadOnlyList<FileEntry>> ResidentPages() => new(_pages);

    /// <summary>Publish every row in an explicit multi-page selection in one change.
    /// Keep the pages until the next selection change, even when the viewport moves.</summary>
    public void PinSelection(Dictionary<int, IReadOnlyList<FileEntry>> selected, ExplorerPane pane, bool replacePins)
    {
        if (replacePins)
        {
            _pinned.Clear();
            _pinned.UnionWith(selected.Keys);
            _seekPage = -1;
        }
        else
        {
            // Only the most recent seek can be awaiting a UI commit.
            _seekPage = selected.Keys.Single();
        }
        foreach (var (offset, rows) in selected)
        {
            _pages[offset] = rows;
            _lastUsed[offset] = ++_clock;
        }
        Publish(pane);
    }

    public bool KeepSelectedRows(IndexRanges ranges, ExplorerPane pane)
    {
        _pinned.Clear();
        _seekPage = -1;
        foreach (var range in ranges.Runs)
            for (long start = range.Start / PageRows * PageRows; start < range.End; start += PageRows)
                _pinned.Add((int)start);
        // A deselection may release many pages even if the viewport never moves.
        if (!Trim()) return false;
        Publish(pane);
        return true;
    }

    private bool Trim()
    {
        if (_pages.Count <= CachePages) return false;
        var released = _lastUsed.Where(pair => pair.Key >= ListingViewController.FirstPageRows
                && !_wanted.Contains(pair.Key) && !_pinned.Contains(pair.Key) && pair.Key != _seekPage)
            .OrderBy(pair => pair.Value).Take(_pages.Count - CachePages).Select(pair => pair.Key).ToArray();
        foreach (var offset in released)
        {
            _pages.Remove(offset);
            _lastUsed.Remove(offset);
        }
        return released.Length != 0;
    }

    private void Publish(ExplorerPane pane)
    {
        Trim();

        var rows = new List<FileEntry>(_pages.Values.Sum(batch => batch.Count));
        var indices = new int[rows.Capacity];
        foreach (var (start, batch) in _pages)
        {
            for (var i = 0; i < batch.Count; i++)
            {
                indices[rows.Count] = start + i;
                rows.Add(batch[i]);
            }
        }

        Snapshot = Snapshot with { Indices = indices, Entries = rows };
        pane.Entries = rows;
        pane.BumpContentVersion();
    }
}

internal sealed partial class ListingViewController
{
    private static bool CanPage(ExplorerWorkspace workspace, ExplorerPane pane) =>
        workspace.ActiveTagFilter is null && PaneListing.IsServiceSortColumn(pane.SortBy, workspace.Settings.ShowFolderSizes);

    private static bool NeedsFill(ExplorerWorkspace workspace, ExplorerPane pane, PaneListing listing)
    {
        listing.Window = null;
        if (!listing.NeedsReload && ListingWindow.ShouldPage(listing)
            && pane.Entries.Count == FirstPageRows && CanPage(workspace, pane))
        {
            listing.Window = new ListingWindow(listing.Total, pane.Entries);
            return false;
        }

        return pane.Entries.Count < listing.Total || listing.NeedsReload;
    }

    public void RequestRows(ExplorerWorkspace workspace, PaneId id, int first, int last)
    {
        var pane = Bound(workspace, id);
        lock (workspace.Gate)
        {
            if (pane.Listing is not { Window: { } window, Pending: null, NeedsReload: false } listing
                || pane.IsNavigating) return;
            var epoch = pane.ListingEpoch;
            window.Request(first, last, !pane.PathIsNetwork);
            if (window.NextOffset() < 0 || window.WorkerEpoch == epoch) return;
            window.WorkerEpoch = epoch;
            _ = Task.Run(() => LoadRowsAsync(workspace, pane, listing, window, epoch));
        }
    }

    private async Task LoadRowsAsync(ExplorerWorkspace workspace, ExplorerPane pane, PaneListing listing,
        ListingWindow window, int epoch)
    {
        bool Current() => pane.ListingEpoch == epoch && pane.Listing == listing
            && listing.Window == window && listing.Pending is null && !listing.NeedsReload;
        var retries = 0;
        try
        {
            while (true)
            {
                int offset;
                lock (workspace.Gate)
                {
                    if (!Current()) return;
                    offset = window.NextOffset();
                    if (offset < 0)
                    {
                        window.WorkerEpoch = -1;
                        return;
                    }
                }

                var page = await workspace.Backend.ListingViews!.GetListingViewRangeAsync(
                    listing.ViewId, (uint)offset, ListingWindow.PageRows).ConfigureAwait(false);
                lock (workspace.Gate)
                {
                    if (!Current()) return;
                    // A watcher update may arrive just after the service sent
                    // this page. Ask for the new revision without moving the view.
                    if (page.Revision < listing.Revision && ++retries <= MaxFillRetries) continue;
                    if (page.Revision != listing.Revision || page.Offset != offset || page.Total != listing.Total
                        || page.Entries.Count != Math.Min(ListingWindow.PageRows, listing.Total - offset))
                    {
                        listing.NeedsReload = true;
                        break;
                    }

                    retries = 0;
                    if (!window.Add(offset, page.Entries, pane)) continue;
                }

                workspace.NotifyChanged();
                workspace.StartDecorationRefresh(pane.Id);
            }

            await ReloadAsync(workspace, pane.Id, epoch).ConfigureAwait(false);
        }
        catch (Exception)
        {
            lock (workspace.Gate)
            {
                if (!Current()) return;
            }

            await FallBackAsync(workspace, pane.Id, epoch).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shift-select, select-range and the marquee may span rows WinUI has not realized.
    /// Keep the resident pages by reference, ask only for missing runs, and discard the
    /// whole request if the folder or its sort order changed while the service was busy.
    /// </summary>
    internal async Task<bool> LoadSelectionAsync(ExplorerWorkspace workspace, PaneId id, IndexRanges ranges, CancellationToken ct, bool replacePins = true)
    {
        var pane = Bound(workspace, id);
        ListingWindow window;
        PaneListing listing;
        int epoch;
        ulong revision;
        Dictionary<int, IReadOnlyList<FileEntry>> resident;
        lock (workspace.Gate)
        {
            if (pane.Listing is not { Window: { } current, NeedsReload: false, Pending: null } live || pane.IsNavigating)
                return false;
            window = current;
            listing = live;
            epoch = pane.ListingEpoch;
            revision = live.Revision;
            resident = current.ResidentPages();
        }

        bool Current() => pane.ListingEpoch == epoch && pane.Listing == listing && listing.Revision == revision
            && listing.Window == window && !listing.NeedsReload && listing.Pending is null;
        var views = workspace.Backend.ListingViews!;
        const int size = ListingWindow.PageRows;
        var required = new SortedSet<int>();
        foreach (var run in ranges.Runs)
        {
            ct.ThrowIfCancellationRequested();
            if (run.Start < 0 || run.Length > window.Snapshot.Total - run.Start) return false;
            for (long offset = run.Start / size * size; offset < run.End; offset += size) required.Add((int)offset);
        }

        var selected = new Dictionary<int, IReadOnlyList<FileEntry>>();
        while (required.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var start = required.Min;
            required.Remove(start);
            if (resident.TryGetValue(start, out var loaded))
            {
                selected.Add(start, loaded);
                continue;
            }

            var count = size;
            while (count < FillPageRows && start <= int.MaxValue - count && !resident.ContainsKey(start + count)
                && required.Remove(start + count)) count += size;
            lock (workspace.Gate) if (!Current()) return false;
            var page = await views.GetListingViewRangeAsync(listing.ViewId, (uint)start, (uint)count, ct).ConfigureAwait(false);
            if (page.Revision != revision || page.Offset != start || page.Total != window.Snapshot.Total
                || page.Entries.Count != Math.Min(count, window.Snapshot.Total - start)) return false;
            for (var i = 0; i < page.Entries.Count; i += size)
                selected.Add(start + i, page.Entries.Skip(i).Take(size).ToArray());
        }

        lock (workspace.Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) return false;
            window.PinSelection(selected, pane, replacePins);
        }
        workspace.NotifyChanged();
        workspace.StartDecorationRefresh(id);
        return true;
    }

    /// <summary>Operations over the entire listing explicitly request a complete revision.</summary>
    public Task<bool> MaterializeAsync(ExplorerWorkspace workspace, PaneId id)
    {
        var pane = Bound(workspace, id);
        lock (workspace.Gate)
        {
            if (pane.Listing is not { } listing) return Task.FromResult(!pane.IsNavigating && !pane.ListingInProgress);
            if (listing.Materializing is { IsCompleted: false } running) return running;
            if (pane.IsNavigating || listing.NeedsReload || listing.Pending is not null) return Task.FromResult(false);
            if (listing.Window is null) return Task.FromResult(!pane.ListingInProgress);
            listing.Window = null;
            pane.Entries = [.. pane.Entries.Take((int)FirstPageRows)];
            pane.ListingInProgress = true;
            var epoch = ++pane.ListingEpoch;
            return listing.Materializing = Task.Run(async () =>
            {
                await FillAsync(workspace, id, epoch).ConfigureAwait(false);
                lock (workspace.Gate)
                {
                    return pane.ListingEpoch == epoch && pane.Listing == listing && listing.Pending is null
                        && !listing.NeedsReload && !pane.ListingInProgress && pane.Entries.Count == listing.Total;
                }
            });
        }
    }
}

public sealed partial class ExplorerWorkspace
{
    internal ListingWindowSnapshot? WindowFor(PaneId id)
    {
        lock (Gate) return Pane(id).Listing?.Window?.Snapshot;
    }

    internal void RequestRows(PaneId pane, int first, int last) =>
        ListingViewsController.RequestRows(this, pane, first, last);

    internal void KeepSelectedRows(PaneId id, IndexRanges ranges)
    {
        lock (Gate)
        {
            var pane = Pane(id);
            if (pane.Listing?.Window is not { } window || !window.KeepSelectedRows(ranges, pane)) return;
        }
        NotifyChanged();
    }

    internal Task<bool> LoadSelectionAsync(PaneId id, IndexRanges ranges, CancellationToken ct = default, bool replacePins = true) =>
        ListingViewsController.LoadSelectionAsync(this, id, ranges, ct, replacePins);

    internal Task<bool> MaterializeAsync(PaneId pane) => ListingViewsController.MaterializeAsync(this, pane);
}
