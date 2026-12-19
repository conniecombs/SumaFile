using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Turns the lazy columns a pane shows into <c>get_entry_facts</c> requests: the rows on screen and a look-ahead
/// behind them for every visible lazy column in Automatic mode, one fact for a clicked cell, or a whole folder
/// for a sort. Values land on each <see cref="FileEntry.Facts"/>; folder size and item count also set
/// <see cref="FileEntry.Size"/> and <see cref="FileEntry.ItemCount"/>.
/// </summary>
internal sealed class LazyColumnController
{
    /// <summary>Paths in one viewport request: the rows on screen and the look-ahead.</summary>
    public const int MaxPathsPerRequest = 64;

    /// <summary>Rows past the last visible one that are read ahead of a scroll.</summary>
    public const int LookAhead = 24;

    // A status refresh can re-sort the entire pane. Don't do one per service batch in a large folder.
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(350);

    private readonly Dictionary<PaneId, Request> _viewportRequests = new();
    private readonly Dictionary<PaneId, CancellationTokenSource> _fills = new();
    private readonly Dictionary<string, Request> _requests = new(StringComparer.Ordinal);
    private int _sequence;

    private sealed class Request
    {
        public required string Id { get; init; }
        public required ExplorerPane Pane { get; init; }
        public required int NavigationToken { get; init; }
        public required int ListingEpoch { get; init; }
        public bool Filling { get; init; }
        public List<(FileEntry Entry, EntryFact Fact)> Fallbacks { get; } = [];
        public bool Current => NavigationToken == Pane.NavigationToken && ListingEpoch == Pane.ListingEpoch;
        public required Dictionary<string, FileEntry> Entries { get; init; }
        public required IReadOnlyList<string> Kinds { get; init; }
        public CancellationTokenSource Cancellation { get; } = new();
    }

    /// <summary>The Details list shows rows <paramref name="first"/> to <paramref name="last"/> of <paramref name="pane"/>.</summary>
    public void ReportViewport(ExplorerWorkspace workspace, PaneId pane, int first, int last)
    {
        var backend = workspace.Backend.EntryFacts;
        if (backend is null)
        {
            return;
        }

        Request? replaced;
        Request request;
        lock (workspace.Gate)
        {
            var id = workspace.Normalize(pane);
            var state = workspace.Pane(id);
            var kinds = AutomaticKinds(workspace, id);
            if (state.Listing?.Window?.Snapshot is { } snapshot)
            {
                first = Array.FindIndex(snapshot.Indices, index => index >= first);
                last = Array.FindLastIndex(snapshot.Indices, index => index <= last);
                if (first < 0 || last < first) return;
            }
            var wanted = state.PathIsNetwork ? [] : MissingFacts(workspace.VisibleEntriesFor(id), first, last, kinds);
            if (wanted.Count == 0)
            {
                // Everything on screen is known: the request under way (for an earlier range) may finish.
                return;
            }

            replaced = _viewportRequests.GetValueOrDefault(id);
            request = Register(state, wanted);
            _viewportRequests[id] = request;
        }

        if (replaced is not null && !replaced.Cancellation.IsCancellationRequested)
        {
            Cancel(backend, replaced);
        }

        _ = RunAsync(workspace, backend, request);
    }

    /// <summary>Reads one fact for one row (a click on a "…" cell), whatever the column's mode; a settled fact is read again.</summary>
    public void RequestFact(ExplorerWorkspace workspace, PaneId pane, string path, string kind)
    {
        var backend = workspace.Backend.EntryFacts;
        if (backend is null || !LazyColumns.Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return;
        }

        Request request;
        lock (workspace.Gate)
        {
            var state = workspace.Pane(workspace.Normalize(pane));
            var entry = state.Entries.FirstOrDefault(candidate => PathRules.PathsEqual(candidate.Path, path));
            if (entry is null || !LazyColumns.CanHaveValue(kind, entry))
            {
                return;
            }

            Forget(entry, kind);
            request = Register(state, [(entry, kind)]);
        }

        _ = RunAsync(workspace, backend, request);
    }

    /// <summary>
    /// Reads a whole listing in bounded requests. A sort can replace the listing's first page asynchronously.
    /// Capture the rows only once that page and the rest of its revision are ready.
    /// </summary>
    public async Task<LazyColumnFill> FillFolderFactsAsync(
        ExplorerWorkspace workspace,
        PaneId pane,
        string kind,
        IProgress<LazyColumnFill>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var backend = workspace.Backend.EntryFacts;
        if (backend is null || !LazyColumns.Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return new LazyColumnFill(0, 0, 0);
        }

        var id = workspace.Normalize(pane);
        var state = workspace.Pane(id);
        var navigationToken = state.NavigationToken;
        var snapshot = await SnapshotAsync(workspace, id, state, navigationToken, cancellationToken).ConfigureAwait(false);
        if (snapshot is not { } listing) return new LazyColumnFill(0, 0, 0);

        var candidates = await Task.Run(() =>
        {
            var result = new List<FileEntry>();
            foreach (var entry in listing.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (LazyColumns.CanHaveValue(kind, entry) && entry.FactFor(kind) is null) result.Add(entry);
            }
            return result;
        }, cancellationToken).ConfigureAwait(false);

        var total = candidates.Count;
        var done = 0;
        progress?.Report(new LazyColumnFill(total, done, 0));
        while (done < total)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(MaxPathsPerRequest, total - done);
            Request request;
            lock (workspace.Gate)
            {
                if (state.NavigationToken != navigationToken || workspace.Normalize(id) != id
                    || state.ListingEpoch != listing.Epoch || state.Listing?.Pending is not null)
                {
                    return new LazyColumnFill(total, done, total - done);
                }

                request = Register(state, candidates.GetRange(done, count).Select(entry => (entry, kind)).ToList(), filling: true);
            }

            using var registration = cancellationToken.Register(() => Cancel(backend, request));
            var completed = await RunAsync(workspace, backend, request).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) break;
            if (!completed) return new LazyColumnFill(total, done, total - done);

            done += count;
            progress?.Report(new LazyColumnFill(total, done, 0));
        }

        return new LazyColumnFill(total, done, 0);
    }

    private static async Task<(FileEntry[] Rows, int Epoch)?> SnapshotAsync(
        ExplorerWorkspace workspace, PaneId id, ExplorerPane state, int navigation, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TaskCompletionSource? changed = null;
            void OnChanged(object? sender, EventArgs args) => changed!.TrySetResult();

            lock (workspace.Gate)
            {
                if (workspace.Normalize(id) != id || state.NavigationToken != navigation) return null;
                if (state.Listing?.Pending is not null || state.ListingInProgress || state.IsNavigating)
                {
                    changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    workspace.Changed += OnChanged;
                }
                else if (state.Listing?.Window is null)
                {
                    if (state.Listing?.NeedsReload == true) return null;
                    return (state.Entries.ToArray(), state.ListingEpoch);
                }
            }

            if (changed is not null)
            {
                try { await changed.Task.WaitAsync(ct).ConfigureAwait(false); }
                finally { workspace.Changed -= OnChanged; }
            }
            else if (!await workspace.MaterializeAsync(id).WaitAsync(ct).ConfigureAwait(false))
            {
                return null;
            }
        }
    }

    public void StartFill(ExplorerWorkspace workspace, PaneId pane, string kind)
    {
        var id = workspace.Normalize(pane);
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (workspace.Gate)
        {
            _fills.TryGetValue(id, out previous);
            _fills[id] = cts;
            workspace.SetLazyColumnFillCore(new(id, kind, new(0, 0, 0), Done: false, Cancelled: false));
        }
        TryCancel(previous);
        _ = RunFillAsync(workspace, id, kind, cts);
        workspace.NotifyChanged();
    }

    public bool IsFilling(ExplorerWorkspace workspace, PaneId pane)
    {
        lock (workspace.Gate) return _fills.ContainsKey(workspace.Normalize(pane));
    }

    public void CancelFill(ExplorerWorkspace workspace, PaneId pane)
    {
        CancellationTokenSource? current;
        lock (workspace.Gate) _fills.TryGetValue(workspace.Normalize(pane), out current);
        TryCancel(current);
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { } // The worker just finished.
    }

    private async Task RunFillAsync(ExplorerWorkspace workspace, PaneId pane, string kind, CancellationTokenSource cts)
    {
        using var lifetime = cts;
        var progress = new FillProgress(this, workspace, pane, kind, cts);
        LazyColumnFill result;
        try
        {
            result = await FillFolderFactsAsync(workspace, pane, kind, progress, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = progress.Last ?? new LazyColumnFill(0, 0, 0);
        }

        lock (workspace.Gate)
        {
            // A replacement sort owns the status now. Its predecessor must not hide the Stop command.
            if (_fills.GetValueOrDefault(pane) != cts) return;
            _fills.Remove(pane);
            workspace.SetLazyColumnFillCore(new(pane, kind, result, Done: true, Cancelled: cts.IsCancellationRequested));
        }

        workspace.NotifyChanged();
    }

    private sealed class FillProgress(LazyColumnController owner, ExplorerWorkspace workspace, PaneId pane, string kind, CancellationTokenSource cts)
        : IProgress<LazyColumnFill>
    {
        private long _lastUpdate;
        public LazyColumnFill? Last { get; private set; }

        public void Report(LazyColumnFill value)
        {
            Last = value;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (value.Done == value.Total || (_lastUpdate != 0
                && System.Diagnostics.Stopwatch.GetElapsedTime(_lastUpdate, now) < UpdateInterval)) return;
            _lastUpdate = now;
            lock (workspace.Gate)
            {
                if (cts.IsCancellationRequested || owner._fills.GetValueOrDefault(pane) != cts) return;
                workspace.SetLazyColumnFillCore(new(pane, kind, value, Done: false, Cancelled: false));
            }

            workspace.NotifyChanged();
        }
    }

    /// <summary>A batch of values arrived; they belong to a request this controller issued, or are dropped.</summary>
    public void OnBatch(ExplorerWorkspace workspace, EntryFactsBatch batch)
    {
        var publish = false;
        var changed = false;
        lock (workspace.Gate)
        {
            if (!_requests.TryGetValue(batch.RequestId, out var request)
                || !request.Current || request.Cancellation.IsCancellationRequested)
            {
                return;
            }

            foreach (var fact in batch.Facts)
            {
                if (!request.Entries.TryGetValue(fact.Path, out var entry) || !request.Kinds.Contains(fact.Kind))
                {
                    continue;
                }

                Apply(entry, fact);
                changed = true;
                if (fact.State == EntryFact.Unsupported && workspace.FactFallback is not null)
                {
                    request.Fallbacks.Add((entry, fact));
                }
            }

            if (changed && !request.Filling)
            {
                request.Pane.BumpContentVersion();
                publish = true;
            }
        }

        if (publish) workspace.NotifyChanged();
    }

    /// <summary>The fact kinds of the pane's visible lazy columns that read as rows come into view.</summary>
    private static List<string> AutomaticKinds(ExplorerWorkspace workspace, PaneId pane) =>
        workspace.ColumnsFor(pane).VisibleColumns
            .Where(column => column.IsLazy && workspace.LazyColumnModeFor(column.FactKind!) == LazyColumns.Automatic)
            .Select(column => column.FactKind!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>The (row, kind) pairs in the visible range and the look-ahead that can have a value and have none.</summary>
    private static List<(FileEntry Entry, string Kind)> MissingFacts(
        IReadOnlyList<FileEntry> rows,
        int first,
        int last,
        IReadOnlyList<string> kinds)
    {
        var wanted = new List<(FileEntry, string)>();
        if (kinds.Count == 0 || rows.Count == 0)
        {
            return wanted;
        }

        var start = Math.Clamp(first, 0, rows.Count - 1);
        var end = Math.Clamp(Math.Max(last, start) + LookAhead, start, rows.Count - 1);
        var paths = 0;
        for (var index = start; index <= end && paths < MaxPathsPerRequest; index++)
        {
            var entry = rows[index];
            var added = false;
            foreach (var kind in kinds)
            {
                if (LazyColumns.CanHaveValue(kind, entry) && entry.FactFor(kind) is null)
                {
                    wanted.Add((entry, kind));
                    added = true;
                }
            }

            if (added)
            {
                paths++;
            }
        }

        return wanted;
    }

    private Request Register(ExplorerPane pane, IReadOnlyList<(FileEntry Entry, string Kind)> wanted, bool filling = false)
    {
        var entries = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var kinds = new List<string>();
        foreach (var (entry, kind) in wanted)
        {
            entries.TryAdd(entry.Path, entry);
            if (!kinds.Contains(kind, StringComparer.Ordinal))
            {
                kinds.Add(kind);
            }
        }

        var request = new Request
        {
            Id = $"{pane.ListingViewId}:facts:{Interlocked.Increment(ref _sequence)}",
            Pane = pane,
            NavigationToken = pane.NavigationToken,
            ListingEpoch = pane.ListingEpoch,
            Filling = filling,
            Entries = entries,
            Kinds = kinds,
        };
        _requests[request.Id] = request;
        return request;
    }

    private async Task<bool> RunAsync(ExplorerWorkspace workspace, IEntryFactsBackend backend, Request request)
    {
        var paths = request.Entries.Values.Select(entry => entry.Path).ToList();
        var completed = false;
        try
        {
            await backend.GetEntryFactsAsync(request.Id, paths, request.Kinds, request.Cancellation.Token).ConfigureAwait(false);
            // Hold at most one batch of fallbacks per worker. Waiting here bounds the queue for folders
            // with thousands of unsupported videos and makes Stop cancel the Windows property reads too.
            (FileEntry Entry, EntryFact Fact)[] fallbacks;
            lock (workspace.Gate) fallbacks = request.Fallbacks.ToArray();
            if (fallbacks.Length > 0 && request.Current)
            {
                await Parallel.ForEachAsync(fallbacks,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = MediaDurationReader.MaxConcurrentReads,
                        CancellationToken = request.Cancellation.Token,
                    },
                    async (item, ct) => await RunFallbackAsync(workspace, request, item.Entry, item.Fact, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }
            completed = !request.Cancellation.IsCancellationRequested;
        }
        catch
        {
            // Cancelled, or the service is gone: the rows keep showing "…" and are asked again when they come into view.
        }

        lock (workspace.Gate)
        {
            _requests.Remove(request.Id);
            // Late completion of an old range must leave its replacement cancellable.
            if (ReferenceEquals(_viewportRequests.GetValueOrDefault(request.Pane.Id), request))
                _viewportRequests.Remove(request.Pane.Id);

            if (completed && request.Current)
            {
                // The request ended without a word about these: they are not asked for again and again.
                foreach (var entry in request.Entries.Values)
                {
                    foreach (var kind in request.Kinds)
                    {
                        if (LazyColumns.CanHaveValue(kind, entry) && entry.FactFor(kind) is null)
                        {
                            Apply(entry, new EntryFact { Path = entry.Path, Kind = kind, State = EntryFact.Failed });
                        }
                    }
                }
            }

            if (request.Current && request.Filling) request.Pane.BumpContentVersion();
        }

        request.Cancellation.Dispose();
        return completed && request.Current;
    }

    private static void Cancel(IEntryFactsBackend backend, Request request)
    {
        try
        {
            request.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await backend.CancelEntryFactsAsync(request.Id).ConfigureAwait(false);
            }
            catch
            {
                // The request ended on its own.
            }
        });
    }

    private static async Task RunFallbackAsync(ExplorerWorkspace workspace, Request request, FileEntry entry, EntryFact original, CancellationToken ct)
    {
        var fallback = workspace.FactFallback;
        var backend = workspace.Backend.EntryFacts;
        if (fallback is null || backend is null)
        {
            return;
        }

        EntryFact? found;
        try
        {
            if (!request.Current) return;
            found = await fallback(entry.Path, original.Kind, ct).ConfigureAwait(false);
        }
        catch
        {
            found = null;
        }

        if (found is null || found.Path != entry.Path || found.Kind != original.Kind) return;

        lock (workspace.Gate)
        {
            if (ct.IsCancellationRequested || !request.Current || !ReferenceEquals(entry.FactFor(original.Kind), original)) return;
            Apply(entry, found);
            if (!request.Filling) request.Pane.BumpContentVersion();
        }

        if (!request.Filling) workspace.NotifyChanged();
        if (found.State == EntryFact.Ready)
        {
            try
            {
                await backend.PutEntryFactsAsync([found]).ConfigureAwait(false);
            }
            catch
            {
                // Not cached: it is read again next time.
            }
        }
    }

    private static void Apply(FileEntry entry, EntryFact fact)
    {
        var facts = entry.Facts is { } existing
            ? new Dictionary<string, EntryFact>(existing, StringComparer.Ordinal)
            : new Dictionary<string, EntryFact>(StringComparer.Ordinal);
        facts[fact.Kind] = fact;
        entry.Facts = facts;
        if (fact.State != EntryFact.Ready || fact.Sort is not { } sort || sort < 0)
        {
            return;
        }

        switch (fact.Kind)
        {
            case LazyColumns.FolderSize:
                entry.Size = (ulong)sort;
                break;
            case LazyColumns.ItemCount:
                entry.ItemCount = (ulong)sort;
                break;
        }
    }

    private static void Forget(FileEntry entry, string kind)
    {
        if (entry.Facts is not { } existing || !existing.ContainsKey(kind))
        {
            return;
        }

        var facts = new Dictionary<string, EntryFact>(existing, StringComparer.Ordinal);
        facts.Remove(kind);
        entry.Facts = facts;
    }
}

/// <summary>Progress of a sort's fill: rows it reads, rows done, and rows left unread after a changed listing or a failed request.</summary>
public sealed record LazyColumnFill(int Total, int Done, int Skipped);

/// <summary>The fill under way, or just finished, for a pane: what it reads and how far it is.</summary>
public sealed record LazyColumnFillStatus(PaneId Pane, string Kind, LazyColumnFill Fill, bool Done, bool Cancelled)
{
    internal string StatusText
    {
        get
        {
            var label = LazyColumns.Label(Kind);
            if (!Done)
                return Fill.Total == 0
                    ? $"Preparing to read {label}…"
                    : $"Reading {label}… {Fill.Done:N0} of {Fill.Total:N0}";
            if (Cancelled) return $"Stopped reading {label} after {Fill.Done:N0} of {Fill.Total:N0}";
            if (Fill.Skipped > 0)
                return $"Read {label} for {Fill.Done:N0} of {Fill.Total:N0}. {Fill.Skipped:N0} left. Use Calculate to retry.";
            return Fill.Done switch
            {
                0 => $"No {label} to read",
                1 => $"Read {label} for 1 item",
                _ => $"Read {label} for {Fill.Done:N0} items",
            };
        }
    }
}
