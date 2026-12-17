#if DEBUG
using Microsoft.UI.Xaml;
using SimpleFile.Core;

namespace SimpleFile.App;

// A drag-select in a folder longer than the pane, made with the real mouse, so only in a run started with
// -PointerInput (see UiSmokeDriver.Pointer.cs). Excluded from release builds.
internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// In the Details view of a folder of 300 files: a click on the empty part of a row selects the row; a drag
    /// from there is a marquee; held at the pane's bottom edge it scrolls the list, and the rows that scroll out of
    /// view stay selected; the wheel scrolls the list while a marquee is dragged, and the marquee follows.
    /// </summary>
    private async Task SmokeMarqueeScrollAsync(List<object> results, string root)
    {
        var workspace = _session.Workspace!;
        var folder = Path.Combine(root, "marquee-scroll");
        Directory.CreateDirectory(folder);
        const int count = 300;
        for (var index = 0; index < count; index++)
        {
            File.WriteAllText(Path.Combine(folder, $"row-{index:000}.txt"), "x");
        }

        FileRowView? RowView(int index) =>
            index >= 0 && index < _panes.PrimaryFiles.Count ? _panes.PrimaryDetailsFileList.RealizedRowView(_panes.PrimaryFiles[index]) : null;
        int[] Selected() => _panes.PrimaryDetailsFileList.SelectedRows
            .Select(row => _panes.PrimaryFiles.IndexOf(row))
            .Order()
            .ToArray();
        string Range() => Selected() is { Length: > 0 } rows ? $"{rows[0]}..{rows[^1]} ({rows.Length} rows)" : "none";
        static bool Unbroken(int[] rows) => rows.Length > 0 && rows[^1] - rows[0] + 1 == rows.Length;
        // How far across a row its empty part is pressed: past the name, and well short of the list's scroll bar.
        const double Empty = 0.85;
        int Top() => _panes.PrimaryDetailsFileList.VisibleRange()?.First ?? -1;

        workspace.SetFileListView(PaneId.Primary, "details");
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        _session.SyncFromWorkspace();
        await SmokeRemoteWaitAsync(
            () => _panes.PrimaryFiles.Count == count && _panes.PrimaryDetailsFileList.Visibility == Visibility.Visible && RowView(5) is { ActualHeight: > 0 },
            () => $"the marquee-scroll folder in the Details view, {_panes.PrimaryFiles.Count} rows are listed");
        await Task.Delay(300);
        var onScreen = _panes.PrimaryDetailsFileList.VisibleRange() ?? throw new InvalidOperationException("The Details list reports no rows on screen");
        SmokeAssert(onScreen.First == 0 && onScreen.Last < count - 60, $"The folder is to be longer than the pane: rows {onScreen.First} to {onScreen.Last} of {count} are on screen");

        // 1. A click on the empty part of a row, far from its icon and name, still selects the row.
        await SmokeClickAsync(RowView(5)!, acrossFraction: Empty, downFraction: 0.5);
        await SmokeRemoteWaitAsync(() => Selected() is [5], () => $"a click on the empty part of row 5 to select it, selected: {Range()}");

        // 2. A drag from the empty part of row 2 is a marquee. Held just inside the pane's bottom edge, the list
        // scrolls by itself until row 2 is far out of view, and row 2 is still selected.
        // The drag begins slowly, as a hand begins one: the row holds the pointer until the list takes the press for
        // a drag, and a marquee that only started when the pointer jumped would not start for a person.
        await SmokeDragAsync(RowView(2)!, Empty, 0.5, _panes.PrimaryDetailsFileList, Empty, 0.985, async () =>
        {
            SmokeAssert(_panes.PrimaryMarqueeRect.Visibility == Visibility.Visible, "A drag from the empty part of a row did not start a marquee");
            await SmokeRemoteWaitAsync(
                () => Top() > onScreen.Last + 5,
                () => $"the list to scroll by itself while the marquee is held at its bottom edge, row {Top()} is at the top");
        }, slowStart: true);
        await SmokeRemoteWaitAsync(
            () => Selected() is { Length: > 0 } rows && rows[0] == 2 && Unbroken(rows) && rows.Length > onScreen.Last + 5,
            () => $"the marquee to have selected every row from 2 to where it ended, selected: {Range()}");
        SmokeAssert(_panes.PrimaryMarqueeRect.Visibility == Visibility.Collapsed, "The marquee rectangle is still shown after the drag ended");

        // 3. The wheel while a marquee is dragged scrolls the list, and the marquee grows over the rows that come.
        var start = Top() + 3;
        var topBefore = Top();
        await SmokeDragAsync(RowView(start)!, Empty, 0.5, _panes.PrimaryDetailsFileList, Empty, 0.5, async () =>
        {
            var before = Selected().Length;
            for (var notch = 0; notch < 6; notch++)
            {
                SmokeMouseWheel(-120);
                await Task.Delay(60);
            }

            await SmokeRemoteWaitAsync(
                () => Top() > topBefore + 10 && Selected().Length > before + 10,
                () => $"the wheel to scroll the list under the marquee, row {Top()} is at the top (was {topBefore}), selected: {Range()}");
        }, slowStart: true);
        await SmokeRemoteWaitAsync(
            () => Selected() is { Length: > 0 } rows && rows[0] == start && Unbroken(rows),
            () => $"the marquee to have selected every row from {start}, selected: {Range()}");
        SmokeAssert(_panes.PrimaryMarqueeRect.Visibility == Visibility.Collapsed, "The marquee rectangle is still shown after the wheel drag ended");

        results.Add(new { scenario = "marquee-scroll", passed = true, rows = count });
    }
}
#endif
