using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly FolderPositions _folderPositions = new();
    private readonly PresentedFolder _leftFolder = new(), _rightFolder = new();

    private sealed class PresentedFolder
    {
        internal FolderVisit? Visit;
        internal string Filter = "";
        internal bool CanRemember;
        internal CancellationTokenSource? Restore;
    }

    private PresentedFolder Presented(PaneId pane) => pane == PaneId.Primary ? _leftFolder : _rightFolder;

    private void CancelPosition(PaneId pane) => Presented(pane).Restore?.Cancel();

    private static int FirstFileIndex(ListViewBase view) => view.ItemsPanelRoot switch
    {
        ItemsStackPanel stack => stack.FirstVisibleIndex,
        ItemsWrapGrid grid => grid.FirstVisibleIndex,
        _ => -1,
    };

    private static double? VerticalPosition(ListViewBase list, int index)
    {
        if (index < 0 || list.ContainerFromIndex(index) is not ListViewItem { ActualHeight: > 0 } item) return null;
        var y = item.TransformToVisual(list).TransformPoint(default).Y;
        return double.IsFinite(y) ? y : null;
    }

    // ScrollIntoView can leave a single pixel of the preceding item visible.
    // Preserve the offset so repeated switches do not creep towards the top.
    private static async Task AlignPositionAsync(ListViewBase list, int index, double original, CancellationToken token)
    {
        if (list.ItemsPanelRoot is not ItemsStackPanel || FindDescendantScrollViewer(list) is not { } scroller) return;
        if ((uint)index >= list.Items.Count || list.Items[index] is not FileRow { IsPending: false } anchor) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void LaidOut(object? sender, object args)
        {
            if (VerticalPosition(list, index) is { } y && Math.Abs(y) <= 96) ready.TrySetResult();
        }
        list.LayoutUpdated += LaidOut;
        LaidOut(null, EventArgs.Empty);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(450), token);
            // The stack panel estimates the height of unrealized rows. As
            // the first page around a distant jump settles, it may correct
            // that estimate again even after the leading row was laid out.
            // Stop on user input, a new sort, or a change of anchor.
            int stable = 0;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if ((uint)index >= list.Items.Count || list.Items[index] is not FileRow row || row.Path != anchor.Path
                    || VerticalPosition(list, index) is not { } y || Math.Abs(y - original) > 96) return;
                var delta = y - original;
                if (Math.Abs(delta) < .5)
                {
                    if (++stable >= 3) return;
                }
                else
                {
                    stable = 0;
                    var target = Math.Clamp(scroller.VerticalOffset + delta, 0, scroller.ScrollableHeight);
                    if (Math.Abs(scroller.VerticalOffset - target) < .25) return;
                    scroller.ChangeView(null, target, null, disableAnimation: true);
                }
                if (attempt != 4) await Task.Delay(34, token);
            }
        }
        catch (TimeoutException) { }
        finally { list.LayoutUpdated -= LaidOut; }
    }

    // Capture both old lists before binding either new one. The workspace
    // already points at the next tab by the time the UI receives its first event.
    private void LeaveFolder(ExplorerWorkspace workspace, PaneId pane)
    {
        var shown = Presented(pane);
        if (shown.Visit is not { } previous || ReferenceEquals(previous, workspace.Pane(pane).Visit)
            && (pane == PaneId.Primary || workspace.DualPaneEnabled)) return;
        CancelPosition(pane);
        shown.Visit = null;
        var list = MarqueeParts(pane).List;
        if (shown.CanRemember && list.ItemsSource is not VirtualSearchRows)
        {
            var first = FirstFileIndex(list);
            // Prefer a mostly visible anchor. WinUI sometimes includes an
            // entirely clipped row in FirstVisibleIndex, especially after a jump.
            if (first > 0 && first + 1 < list.Items.Count && list.ItemsPanelRoot is ItemsStackPanel
                && list.ContainerFromIndex(first) is ListViewItem { ActualHeight: > 0 } clipped
                && VerticalPosition(list, first) < -clipped.ActualHeight * .5
                && list.Items[first + 1] is FileRow { IsPending: false }) first++;
            var count = list.SelectedItems.Count;
            var top = first >= 0 && first < list.Items.Count && (first > 0 || count > 0)
                && list.Items[first] is FileRow { IsPending: false, IsResult: false } anchor ? anchor.Path : null;
            SelectionMark[] selected = [];
            string? focus = null;
            if (count is > 0 and <= FolderPosition.MaxSelected && !_rangeLoads.ContainsKey(pane))
            {
                var rows = SelectedRowsForPane(pane);
                if (rows.Count == count && rows.All(row => row.Source is not null && !row.IsPending && !row.IsResult)
                    && rows.Select(row => row.Path).Distinct(StringComparer.Ordinal).Count() == count)
                {
                    selected = rows.Select(row => SelectionMark.Of(row.Source!)).ToArray();
                    focus = SelectedRowForPane(pane)?.Path;
                }
            }
            if (top is not null || selected.Length != 0)
                _folderPositions.Remember(previous, new(shown.Filter, top, selected, focus,
                    top is null ? null : VerticalPosition(list, first))
                {
                    Versions = PositionVersions.CaptureAsync(selected),
                });
        }

        // Two tabs can contain the very same rows. WinUI otherwise keeps the
        // old multi-selection even when no new row source is necessary.
        if (_rangeLoads.Remove(pane, out var pending)) pending.Cancel();
        (pane == PaneId.Primary ? PrimaryDetailsFileList : SecondaryDetailsFileList).ClearSelection();
        (pane == PaneId.Primary ? PrimaryFileList : SecondaryFileList).SelectedItems.Clear();
    }

    private void EnterFolder(ExplorerWorkspace workspace, PaneId pane)
    {
        if (pane == PaneId.Secondary && !workspace.DualPaneEnabled) return;
        var state = workspace.Pane(pane);
        if (state.Visit is not { } visit || !state.HasCompleteSnapshot) return;
        var shown = Presented(pane);
        shown.Filter = workspace.FilterQueryFor(pane);
        shown.CanRemember = _search?.IsActiveForPane(pane) != true && workspace.ActiveTagFilter is null
            && state.Path == visit.Path && !PathRules.IsRecycleBinPath(visit.Path);
        if (ReferenceEquals(shown.Visit, visit)) return;
        shown.Visit = visit;
        var position = _folderPositions.Take(visit, shown.Filter);
        if (position is null || !shown.CanRemember || state.SelectedPath is not null) return;
        var list = MarqueeParts(pane).List;
        if (list.SelectedItems.Count > 0) return;
        var work = new CancellationTokenSource();
        shown.Restore = work;
        var navigation = state.NavigationToken;
        var listing = state.Listing;
        var revision = listing?.Revision;
        bool Current() => !work.IsCancellationRequested && _workspace == workspace && state.NavigationToken == navigation
            && ReferenceEquals(state.Visit, visit) && ReferenceEquals(list, MarqueeParts(pane).List)
            && state.HasCompleteSnapshot && state.Listing == listing && listing?.Revision == revision
            && shown.CanRemember && workspace.FilterQueryFor(pane) == position.Filter
            && _search?.IsActiveForPane(pane) != true && workspace.ActiveTagFilter is null
            && !_rangeLoads.ContainsKey(pane) && state.SelectedPath is null && list.SelectedItems.Count == 0;

        _ = RestoreAsync();
        async Task RestoreAsync()
        {
            try
            {
                // Let WinUI settle the view template and any explicit reveal first.
                await Task.Yield();
                if (!Current()) return;
                if (!await PositionVersions.UnchangedAsync(position, work.Token))
                    position = position with { Selection = [], Focus = null };
                if (!Current()) return;
                if (workspace.WindowFor(pane) is { } window)
                {
                    await workspace.LoadPositionRowsAsync(pane, visit, window, position, work.Token);
                    if (!Current() || !ReferenceEquals(workspace.WindowFor(pane)?.Identity, window.Identity)) return;
                    SyncFromWorkspace();
                }
                if (!Current()) return;
                var source = list.ItemsSource as VirtualFileRows;
                IEnumerable<(int, FileEntry)> Resident()
                {
                    var rows = pane == PaneId.Primary ? PrimaryFiles : SecondaryFiles;
                    for (var i = 0; i < rows.Count; i++)
                        if (rows[i].Source is { } entry) yield return (source?.IndexOf(rows[i]) ?? i, entry);
                }
                var (ranges, top, focus) = position.Resolve(Resident(), position.Selection.Length == 0 ? visit.FromChild : null);
                if (!Current()) return;
                FileRow? selected = null;
                _applyingWorkspace = true;
                try
                {
                    if (focus >= 0 && list.Items[focus] is FileRow { IsPending: false } row)
                    {
                        if (MarqueeDetails(pane) is { } details)
                            details.ChangeSelection([], ranges.Runs, focus);
                        else
                            foreach (var range in ranges.Runs)
                                list.SelectRange(new ItemIndexRange(range.Start, (uint)range.Length));
                        if (list.SelectedItems.Count == ranges.Count)
                        {
                            selected = row;
                            // Do not activate a background pane or steal keyboard focus.
                            state.SelectedPath = row.Path;
                        }
                        else list.SelectedItems.Clear();
                    }
                    var scroll = top >= 0 ? top : focus;
                    if (scroll >= 0 && list.Items[scroll] is FileRow { IsPending: false } anchor)
                    {
                        if (source is not null) workspace.RequestRows(pane, scroll, Math.Min(scroll + 48, source.Count - 1));
                        list.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                    }
                }
                finally { _applyingWorkspace = false; }

                if (source is not null) workspace.KeepSelectedRows(pane, selected is null ? IndexRanges.Empty : ranges);
                if (workspace.ActivePane == pane)
                {
                    if (selected is not null) QueuePreview(selected);
                    UpdateSelectionStatus();
                }
                if (top >= 0 && position.Offset is { } offset)
                    await AlignPositionAsync(list, top, offset, work.Token);
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // A return visit is best effort. A failed lookup must leave navigation usable.
                System.Diagnostics.Debug.WriteLine($"Folder position was unavailable. {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(shown.Restore, work)) shown.Restore = null;
                work.Dispose();
            }
        }
    }
}
