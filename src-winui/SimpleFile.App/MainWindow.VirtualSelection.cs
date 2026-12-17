using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<PaneId, CancellationTokenSource> _rangeLoads = [];

    // A WinUI range can include unloaded positions. Never treat the visible fraction
    // as the whole selection, including for a copy, move, delete or plugin command.
    private bool CompleteVirtualSelection(PaneId pane, ListViewBase list, string[]? restore = null)
    {
        if (_rangeLoads.Remove(pane, out var older)) older.Cancel();
        if (list.ItemsSource is not VirtualFileRows source || _workspace is not { } workspace) return false;
        var ranges = IndexRanges.FromRuns(list.SelectedRanges
            .Select(range => new IndexRange(range.FirstIndex, checked((int)range.Length))));
        if (restore is null && (ranges.Count == 0 || source.Covers(ranges)))
        {
            workspace.KeepSelectedRows(pane, ranges);
            return false;
        }
        var work = new CancellationTokenSource();
        _rangeLoads[pane] = work;
        var state = workspace.Pane(pane);
        var token = state.NavigationToken;
        var identity = source.Identity;
        var listing = state.Listing;
        var revision = listing?.Revision;
        if (workspace.ActivePane == pane)
        {
            ClearPreview();
            SetStatusText($"Reading {restore?.Length ?? ranges.Count:N0} selected rows…");
        }
        _ = RunUiActionAsync("Select range", ReadAsync);
        return true;

        bool Current() => _workspace == workspace && state.NavigationToken == token && !work.IsCancellationRequested
            && ReferenceEquals(workspace.WindowFor(pane)?.Identity, identity) && ReferenceEquals(source.Identity, identity)
            && ReferenceEquals(list.ItemsSource, source) && ReferenceEquals(MarqueeParts(pane).List, list)
            && _search?.IsActiveForPane(pane) != true;

        void Clear()
        {
            _applyingWorkspace = true;
            try { list.SelectedItems.Clear(); }
            finally { _applyingWorkspace = false; }
        }

        async Task ReadAsync()
        {
            try
            {
                // Finish WinUI's selection notification before touching the selection again.
                await Task.Yield();
                if (!Current()) return;
                if (restore is not null)
                {
                    ranges = await workspace.LocateSelectionAsync(pane, identity, restore, work.Token) ?? IndexRanges.Empty;
                    if (!Current()) return;
                }
                var complete = ranges.Count != 0 && await workspace.LoadSelectionAsync(pane, ranges, work.Token);
                if (!Current()) return;
                if (!complete || state.Listing != listing || listing?.Revision != revision)
                {
                    Clear();
                    workspace.SelectPath(null, pane);
                    ShowMessage("Select range", "The folder changed. Select the range again.", InfoBarSeverity.Warning);
                    return;
                }
                SyncFromWorkspace();
                if (!Current()) return;
                Clear();
                if (!source.Covers(ranges))
                    throw new IOException("The selection changed while loading. Select the range again.");
                if (restore is not null)
                {
                    var expected = new HashSet<string>(restore, StringComparer.Ordinal);
                    foreach (var run in ranges.Runs)
                        for (var i = run.Start; i < run.End; i++)
                            if (source[i] is not FileRow row || !expected.Remove(row.Path))
                                throw new IOException("The selected files changed. Select them again.");
                    if (expected.Count > 0) throw new IOException("Some selected files are no longer visible.");
                }
                _applyingWorkspace = true;
                try
                {
                    if (MarqueeDetails(pane) is { } details)
                        details.ChangeSelection([], ranges.Runs, null);
                    else
                        foreach (var range in ranges.Runs)
                            list.SelectRange(new ItemIndexRange(range.Start, (uint)range.Length));
                }
                finally { _applyingWorkspace = false; }
                if (list.SelectedItems.Count != ranges.Count)
                    throw new IOException("The entire range could not be selected. Try selecting a smaller range.");
                _rangeLoads.Remove(pane);
                SelectionChangedTo(pane, source[ranges.Runs[^1].End - 1] as FileRow, workspace.ActivePane == pane);
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            catch
            {
                if (Current())
                {
                    Clear();
                    workspace.SelectPath(null, pane);
                }
                throw;
            }
            finally
            {
                if (_rangeLoads.GetValueOrDefault(pane) == work) _rangeLoads.Remove(pane);
                work.Dispose();
            }
        }
    }

    private async Task RevealListedPathAsync(ExplorerWorkspace workspace, PaneId pane, string target)
    {
        var match = await workspace.LocateRowAsync(pane, Path.GetFileName(target), prefix: false);
        if (_workspace != workspace || workspace.ActivePane != pane || _search?.IsActiveForPane(pane) == true) return;
        if (match is null || !PathRules.SameListedPath(match, target))
        {
            ShowMessage("Show in folder", "The item is no longer visible in this folder.", InfoBarSeverity.Warning);
            return;
        }
        workspace.SelectPath(target, pane);
        SyncFromWorkspace();
        SelectRow(pane, target, replaceSelection: true);
    }
}
