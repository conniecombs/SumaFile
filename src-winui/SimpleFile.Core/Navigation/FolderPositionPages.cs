namespace SimpleFile.Core;

public sealed partial class ExplorerWorkspace
{
    // Returning to a scattered selection must not turn into a full-folder read.
    // Include the viewport in the same lookup when possible. Missing entries
    // can still leave an intact selection or a usable viewport anchor.
    internal async Task LoadPositionRowsAsync(PaneId pane, FolderVisit visit, ListingWindowSnapshot window,
        FolderPosition position, CancellationToken token)
    {
        const int maxPages = 16;
        var paths = position.Paths();
        var required = new HashSet<string>(paths, StringComparer.Ordinal);
        foreach (var resident in window.Entries) required.Remove(resident.Path);
        if (required.Count == 0) return;

        bool Current() => ReferenceEquals(Pane(pane).Visit, visit)
            && ReferenceEquals(WindowFor(pane)?.Identity, window.Identity)
            && Pane(pane).SelectedPath is null && Pane(pane).HasCompleteSnapshot;
        if (!Current()) return;

        var ranges = await LocateSelectionAsync(pane, window.Identity, paths, token).ConfigureAwait(false);
        if (ranges is null && position.Top is not null && position.Selection.Length != 0 && Current())
            ranges = await LocateSelectionAsync(pane, window.Identity,
                Array.ConvertAll(position.Selection, mark => mark.Path), token).ConfigureAwait(false);
        if (ranges is not null)
        {
            var pages = new HashSet<int>();
            foreach (var run in ranges.Runs)
                for (var index = run.Start; index < run.End; index++)
                    pages.Add(index / ListingWindow.PageRows);
            if (pages.Count > maxPages) ranges = null;
        }
        if (ranges is null && position.Top is { } anchor && paths.Length > 1 && Current())
            ranges = await LocateSelectionAsync(pane, window.Identity, [anchor], token).ConfigureAwait(false);
        if (ranges is not null && Current())
            await LoadSelectionAsync(pane, ranges, token).ConfigureAwait(false);
    }
}
