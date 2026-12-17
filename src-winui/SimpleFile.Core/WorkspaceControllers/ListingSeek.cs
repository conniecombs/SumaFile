using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class ExplorerWorkspace
{
    /// <summary>
    /// Locate one visible row without changing the user's filter, sorting locally or loading the
    /// entire folder. Once a match is located, the surrounding page is checked at the same revision.
    /// Keep the original selection pinned until the UI commits the move.
    /// </summary>
    internal async Task<string?> LocateRowAsync(PaneId id, string name, bool prefix, CancellationToken ct = default)
    {
        if (name.Length == 0) return null;
        ct.ThrowIfCancellationRequested();
        var pane = Pane(id);
        var token = pane.NavigationToken;
        var listing = pane.Listing;
        var window = listing?.Window;
        if (window is null)
        {
            // Small folders may still be completing the first read after a reveal.
            if (pane.ListingInProgress)
            {
                var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Check(object? sender, EventArgs args)
                {
                    if (pane.NavigationToken != token || !pane.ListingInProgress)
                        settled.TrySetResult();
                }
                Changed += Check;
                try
                {
                    Check(null, EventArgs.Empty);
                    await settled.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }
                finally { Changed -= Check; }
            }
            if (pane.NavigationToken != token || pane.IsNavigating) return null;
            if (pane.Listing?.Window is null)
            {
                var rows = VisibleEntriesFor(id);
                return rows.FirstOrDefault(entry => Matches(entry.Name))?.Path;
            }
            listing = pane.Listing;
            window = listing.Window;
        }

        var epoch = pane.ListingEpoch;
        var revision = listing!.Revision;
        bool Current() => pane.NavigationToken == token && pane.ListingEpoch == epoch && !pane.IsNavigating
            && pane.Listing == listing && listing.Revision == revision && listing.Window == window
            && listing.Pending is null && !listing.NeedsReload;
        bool Matches(string candidate) => prefix ? candidate.StartsWith(name, StringComparison.OrdinalIgnoreCase) : candidate == name;

        if (!Current()) return null;
        var page = await Backend.ListingViews!.LocateListingEntryAsync(listing.ViewId, name, prefix, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!Current() || page.Revision != revision || page.Total != listing.Total || page.Offset >= page.Total
            || page.Entries.Count != 1 || !Matches(page.Entries[0].Name)) return null;
        var index = checked((int)page.Offset);
        var target = page.Entries[0].Path;
        if (!await ListingViewsController.LoadSelectionAsync(this, id, IndexRanges.Of((index, 1)), ct, replacePins: false)
            .ConfigureAwait(false)) return null;
        lock (Gate)
        {
            if (!Current()) return null;
            var found = Array.BinarySearch(window.Snapshot.Indices, index);
            return found >= 0 && window.Snapshot.Entries[found].Path == target ? target : null;
        }
    }

    /// <summary>Re-identify every file in a selection after a re-sort. An answer
    /// from another revision or a single missing file invalidates the whole set.</summary>
    internal async Task<IndexRanges?> LocateSelectionAsync(PaneId id, object identity, string[] paths, CancellationToken token)
    {
        var pane = Pane(id);
        var listing = pane.Listing;
        if (listing is null || Backend.ListingViews is not { } views) return null;
        var revision = listing.Revision;
        bool Current() => pane.Listing == listing && !pane.IsNavigating && !listing.NeedsReload && listing.Pending is null
            && listing.Revision == revision && ReferenceEquals(listing.Window?.Snapshot.Identity, identity);
        var indexes = new List<int>(paths.Length);
        foreach (var chunk in paths.Chunk(4096))
        {
            token.ThrowIfCancellationRequested();
            lock (Gate) if (!Current()) return null;
            var names = Array.ConvertAll(chunk, path => Path.GetFileName(path));
            var result = await views.GetListingPositionsAsync(listing.ViewId, names, token).ConfigureAwait(false);
            if (result.Revision != revision || result.Total != listing.Total || result.Positions.Length != chunk.Length
                || result.Positions.Any(i => i >= result.Total)) return null;
            indexes.AddRange(result.Positions.Select(i => checked((int)i)));
        }
        var ranges = IndexRanges.FromIndexes(indexes);
        if (ranges.Count != paths.Length) return null;
        lock (Gate) return Current() ? ranges : null;
    }
}
