using System;
using System.Linq;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The rules of a drag-select that can scroll: the rows it touches are worked out from where rows lie in the list,
/// not from the rows on screen, so a row that has scrolled out of view stays selected.
/// </summary>
public class MarqueeGeometryTests
{
    private static string Runs(IndexRanges ranges) => string.Join(" ", ranges.Runs.Select(run => $"{run.Start}+{run.Length}"));

    [Fact]
    public void IndexRanges_KeepSortedRunsThatNeitherTouchNorOverlap()
    {
        Assert.Equal("", Runs(IndexRanges.Empty));
        Assert.Equal("2+3", Runs(IndexRanges.Of((2, 3))));
        // Runs that touch or overlap become one; an empty run is nothing.
        Assert.Equal("0+6 9+1", Runs(IndexRanges.Of((3, 3), (0, 3), (9, 1), (4, 1), (7, 0))));
        Assert.Equal("1+1 3+2", Runs(IndexRanges.FromIndexes([4, 1, 3, 3])));
        Assert.Equal(3, IndexRanges.Of((1, 1), (3, 2)).Count);
        Assert.True(IndexRanges.Of((1, 1), (3, 2)).Contains(4));
        Assert.False(IndexRanges.Of((1, 1), (3, 2)).Contains(2));
        Assert.False(IndexRanges.Of((1, 1), (3, 2)).Contains(5));
    }

    [Fact]
    public void IndexRanges_SetArithmetic()
    {
        var left = IndexRanges.Of((0, 5), (10, 5));
        var right = IndexRanges.Of((3, 9));

        Assert.Equal("0+15", Runs(left.Union(right)));
        Assert.Equal("0+3 12+3", Runs(left.Except(right)));
        Assert.Equal("5+5", Runs(right.Except(left)));
        Assert.Equal("0+3 5+5 12+3", Runs(left.SymmetricExcept(right)));
        Assert.Equal(Runs(left), Runs(left.Except(IndexRanges.Empty)));
        Assert.Equal("", Runs(left.Except(left)));
        Assert.Equal("", Runs(left.SymmetricExcept(left)));
        Assert.Equal(Runs(left), Runs(IndexRanges.Empty.Union(left)));
    }

    [Fact]
    public void IndexRanges_AreEqualByTheirRows()
    {
        Assert.Equal(IndexRanges.Of((0, 2), (2, 2)), IndexRanges.Of((0, 4)));
        Assert.NotEqual(IndexRanges.Of((0, 4)), IndexRanges.Of((0, 3)));
    }

    // A Details or List view: one row under another, 28 high, 400 wide.
    private static MarqueeLayout Rows(int count) => new(count, Columns: 1, PitchX: 400, PitchY: 28, ItemWidth: 400, ItemHeight: 28);

    [Fact]
    public void Rows_AMarqueeTouchesEveryRowItReaches_OnScreenOrNot()
    {
        var layout = Rows(10_000);

        // From the middle of row 2 down to the middle of row 5.
        Assert.Equal("2+4", Runs(layout.Touched(50, 70, 20, 80)));
        // A marquee that was scrolled a long way: 9,000 rows, none of which need be on screen.
        Assert.Equal("500+9000", Runs(layout.Touched(50, 500 * 28 + 1, 20, 9000 * 28 - 2)));
        // Touching a row's edge counts, as it always has.
        Assert.Equal("1+2", Runs(layout.Touched(50, 56, 20, 0)));
    }

    [Fact]
    public void Rows_AMarqueeBesideOrBelowTheRowsTouchesNone()
    {
        var layout = Rows(3);

        Assert.Equal("", Runs(layout.Touched(450, 0, 20, 500)));
        Assert.Equal("", Runs(layout.Touched(50, 100, 20, 500)));
        Assert.Equal("", Runs(layout.Touched(50, -300, 20, 200)));
        // From the blank space below the last row up into it.
        Assert.Equal("1+2", Runs(layout.Touched(50, 40, 20, 400)));
        // From above the first row down into it: nothing before row 0.
        Assert.Equal("0+2", Runs(layout.Touched(50, -400, 20, 440)));
    }

    // A Tiles view: 4 tiles to a row, each 100 by 120 in a cell 110 by 130.
    private static MarqueeLayout Tiles(int count) => new(count, Columns: 4, PitchX: 110, PitchY: 130, ItemWidth: 100, ItemHeight: 120);

    [Fact]
    public void Tiles_AMarqueeTouchesTheTilesInItsColumnsOfEveryRowItCrosses()
    {
        var layout = Tiles(22);

        // Columns 1 and 2 of rows 0 to 2.
        Assert.Equal("1+2 5+2 9+2", Runs(layout.Touched(150, 50, 120, 300)));
        // Every column: one run through the rows.
        Assert.Equal("4+8", Runs(layout.Touched(0, 140, 440, 200)));
        // The last row is short: tiles 20 and 21 only.
        Assert.Equal("17+3 21+1", Runs(layout.Touched(120, 530, 400, 200)));
    }

    [Fact]
    public void Tiles_TheGapBetweenTilesIsNotATile()
    {
        var layout = Tiles(22);

        // Inside the gap right of column 0 and inside the gap below row 0.
        Assert.Equal("", Runs(layout.Touched(102, 10, 6, 50)));
        Assert.Equal("", Runs(layout.Touched(10, 122, 50, 6)));
        // Right of the last column.
        Assert.Equal("", Runs(layout.Touched(445, 0, 50, 500)));
    }

    [Fact]
    public void Layout_IsReadFromTheRowsOnScreen_Rows()
    {
        // Rows 40 to 43 of 500, as the pane's canvas sees them: scrolled, with a 10-wide margin.
        var samples = Enumerable.Range(40, 4).Select(index => new MarqueeSample(index, 10, -6 + (index - 40) * 28, 380, 28)).ToArray();

        var layout = MarqueeLayout.FromSamples(500, samples)!;

        Assert.Equal(new MarqueeLayout(500, 1, 380, 28, 380, 28), layout);
        // Row 0 lies 40 rows above the first sample.
        Assert.Equal((10, -6 - 40 * 28), layout.Origin(samples[2]));
    }

    [Fact]
    public void Layout_IsReadFromTheRowsOnScreen_Tiles()
    {
        // Rows of 4: tiles 8 to 19 of 100, scrolled so that tile 8 is at (6, -40).
        var samples = Enumerable.Range(8, 12)
            .Select(index => new MarqueeSample(index, 6 + index % 4 * 110, -40 + (index / 4 - 2) * 130, 100, 120))
            .ToArray();

        var layout = MarqueeLayout.FromSamples(100, samples)!;

        Assert.Equal(new MarqueeLayout(100, 4, 110, 130, 100, 120), layout);
        Assert.Equal((6, -40 - 2 * 130), layout.Origin(samples[5]));
    }

    [Fact]
    public void Layout_OfAFolderThatFitsOnOneLineOrHasOneRow()
    {
        // Three tiles, all on one line: there is no second line to measure, and none is needed.
        var line = Enumerable.Range(0, 3).Select(index => new MarqueeSample(index, index * 110, 0, 100, 120)).ToArray();
        Assert.Equal(new MarqueeLayout(3, 3, 110, 120, 100, 120), MarqueeLayout.FromSamples(3, line));
        // One row alone.
        Assert.Equal(new MarqueeLayout(1, 1, 380, 28, 380, 28), MarqueeLayout.FromSamples(1, [new MarqueeSample(0, 0, 4, 380, 28)]));
    }

    [Fact]
    public void Layout_OfOneLineOfALongerFolder_TakesFromThePanelWhatTheLineCannotTell()
    {
        // Large tiles in a short pane: tiles 8 to 11 of 100 are all that shows.
        var line = Enumerable.Range(8, 4).Select(index => new MarqueeSample(index, 6 + index % 4 * 110, 20, 100, 120)).ToArray();

        // The line is as long as lines are; the panel says how far apart lines are.
        Assert.Equal(new MarqueeLayout(100, 4, 110, 130, 100, 120), MarqueeLayout.FromSamples(100, line, pitchX: 110, pitchY: 130));
        // One tile alone on screen: the panel says how many fit on a line too.
        Assert.Equal(new MarqueeLayout(100, 4, 110, 130, 100, 120), MarqueeLayout.FromSamples(100, [line[0]], 110, 130, columns: 4));
        // What the rows on screen do tell wins over what the panel says.
        var two = Enumerable.Range(8, 8).Select(index => new MarqueeSample(index, 6 + index % 4 * 110, 20 + (index / 4 - 2) * 130, 100, 120)).ToArray();
        Assert.Equal(new MarqueeLayout(100, 4, 110, 130, 100, 120), MarqueeLayout.FromSamples(100, two, pitchX: 999, pitchY: 999, columns: 9));
    }

    [Fact]
    public void Layout_NoLongerFitsOnceTheRowsMovedAgainstEachOther()
    {
        var layout = Tiles(100);
        MarqueeSample At(int index, int perLine) => new(index, 6 + index % perLine * 110, -40 + index / perLine * 130, 100, 120);

        Assert.True(layout.Fits([At(8, 4), At(9, 4), At(13, 4)]));
        Assert.True(layout.Fits([]));
        // The pane was widened: five tiles to a line now.
        Assert.False(layout.Fits([At(8, 5), At(9, 5), At(13, 5)]));
        // The folder lost rows: a row past its end.
        Assert.False(Tiles(10).Fits([At(8, 4), At(12, 4)]));
    }

    [Fact]
    public void Start_ANameIsAsWideAsItsText_NotAsItsColumn()
    {
        Assert.Equal((0, 80), MarqueeStart.TextSpan(blockWidth: 300, textWidth: 80, TextSide.Left));
        Assert.Equal((110, 190), MarqueeStart.TextSpan(300, 80, TextSide.Center));
        Assert.Equal((220, 300), MarqueeStart.TextSpan(300, 80, TextSide.Right));
        // A name too long for its column fills it.
        Assert.Equal((0, 300), MarqueeStart.TextSpan(300, 500, TextSide.Left));
    }

    [Fact]
    public void Layout_CannotBeReadFromNothing()
    {
        Assert.Null(MarqueeLayout.FromSamples(0, []));
        Assert.Null(MarqueeLayout.FromSamples(5, []));
        Assert.Null(MarqueeLayout.FromSamples(5, [new MarqueeSample(0, 0, 0, 0, 0)]));
    }

    [Fact]
    public void Resolve_ByRanges_SelectsWhatIsTouched_OrReversesItWithCtrl()
    {
        var initial = IndexRanges.Of((0, 3));
        var touched = IndexRanges.Of((2, 3));

        Assert.Equal("2+3", Runs(MarqueeSelection.Resolve(initial, touched, toggle: false)));
        Assert.Equal("0+2 3+2", Runs(MarqueeSelection.Resolve(initial, touched, toggle: true)));
        Assert.Equal("0+3", Runs(MarqueeSelection.Resolve(initial, IndexRanges.Empty, toggle: true)));
    }

    [Fact]
    public void Change_IsOnlyWhatDiffersFromTheSelectionAlreadyMade()
    {
        // The marquee grew by two rows and let one go.
        var (select, deselect) = MarqueeSelection.Change(applied: IndexRanges.Of((10, 5)), desired: IndexRanges.Of((11, 6)));

        Assert.Equal("15+2", Runs(select));
        Assert.Equal("10+1", Runs(deselect));
        var (none, nothing) = MarqueeSelection.Change(IndexRanges.Of((1, 9000)), IndexRanges.Of((1, 9000)));
        Assert.Equal(0, none.Count + nothing.Count);
    }

    [Fact]
    public void Scroll_NothingMovesWhileThePointerIsWellInsideThePane()
    {
        Assert.Equal(0, MarqueeScroll.Speed(pointerY: 200, viewportHeight: 600));
        Assert.Equal(0, MarqueeScroll.Speed(MarqueeScroll.EdgeBand, 600));
        Assert.Equal(0, MarqueeScroll.Speed(600 - MarqueeScroll.EdgeBand, 600));
    }

    [Fact]
    public void Scroll_StartsNearAnEdgeAndIsFasterTheFurtherThePointerGoes()
    {
        var nearBottom = MarqueeScroll.Speed(590, 600);
        var atBottom = MarqueeScroll.Speed(600, 600);
        var below = MarqueeScroll.Speed(700, 600);
        var farBelow = MarqueeScroll.Speed(5000, 600);

        Assert.True(nearBottom > 0 && atBottom > nearBottom && below > atBottom, $"{nearBottom} {atBottom} {below}");
        Assert.Equal(MarqueeScroll.MaxSpeed, farBelow);
        // Upwards is the same, the other way.
        Assert.Equal(-nearBottom, MarqueeScroll.Speed(10, 600));
        Assert.Equal(-below, MarqueeScroll.Speed(-100, 600));
        Assert.Equal(-MarqueeScroll.MaxSpeed, MarqueeScroll.Speed(-5000, 600));
    }

    [Fact]
    public void Scroll_AStepIsTheSpeedOverTheTimeSinceTheLast_AndAPaneTooSmallForBandsDoesNotScroll()
    {
        Assert.Equal(MarqueeScroll.Speed(700, 600) * 0.016, MarqueeScroll.Step(700, 600, seconds: 0.016), 6);
        // A long pause between ticks does not throw the list a whole second's worth at once.
        Assert.Equal(MarqueeScroll.Step(700, 600, 0.1), MarqueeScroll.Step(700, 600, 3));
        Assert.Equal(0, MarqueeScroll.Speed(20, viewportHeight: 40));
    }

    [Fact]
    public void Scroll_TheWheelMovesThreeRowsANotch()
    {
        // Towards the user (negative) scrolls down, as everywhere.
        Assert.Equal(3 * 28, MarqueeScroll.WheelStep(wheelDelta: -120, rowPitch: 28));
        Assert.Equal(-6 * 28, MarqueeScroll.WheelStep(240, 28));
        Assert.Equal(0.5 * 3 * 130, MarqueeScroll.WheelStep(-60, 130));
    }

    [Fact]
    public void Start_APressOnARowsEmptyPartMayBecomeAMarquee_ItsIconAndNameNever()
    {
        Assert.True(MarqueeStart.FromRow(mouseOrPen: true, leftButton: true, onIconOrName: false, renaming: false));
        Assert.False(MarqueeStart.FromRow(mouseOrPen: true, leftButton: true, onIconOrName: true, renaming: false));
        // A finger on a row scrolls the list; the right button opens the menu; a rename box is being typed in.
        Assert.False(MarqueeStart.FromRow(mouseOrPen: false, leftButton: true, onIconOrName: false, renaming: false));
        Assert.False(MarqueeStart.FromRow(mouseOrPen: true, leftButton: false, onIconOrName: false, renaming: false));
        Assert.False(MarqueeStart.FromRow(mouseOrPen: true, leftButton: true, onIconOrName: false, renaming: true));
    }

    // A list that gets its first selected row scrolls to it. The first row a marquee selects is therefore one that
    // is on screen: the list was scrolled to where the pointer is, and must not jump back to where the marquee began.
    [Fact]
    public void FirstToSelect_IsARowOnScreenNearestThePointer_NotTheFarEndOfTheMarquee()
    {
        var select = IndexRanges.Of((10, 500));

        // Rows 480 to 520 are on screen and the pointer is at 505.
        Assert.Equal(505, MarqueeSelection.FirstToSelect(select, Enumerable.Range(480, 41), nearest: 505));
        // The pointer is past the last row touched: the nearest touched row on screen.
        Assert.Equal(509, MarqueeSelection.FirstToSelect(select, Enumerable.Range(480, 41), nearest: 518));
        Assert.Equal(480, MarqueeSelection.FirstToSelect(select, Enumerable.Range(480, 41), nearest: 3));
        // Tiles: only some of the rows on screen are touched.
        Assert.Equal(22, MarqueeSelection.FirstToSelect(IndexRanges.Of((1, 2), (21, 2)), Enumerable.Range(16, 12), nearest: 26));
        // Nothing touched is on screen: there is no better row to start with.
        Assert.Null(MarqueeSelection.FirstToSelect(select, Enumerable.Range(600, 20), nearest: 610));
        Assert.Null(MarqueeSelection.FirstToSelect(IndexRanges.Empty, Enumerable.Range(0, 20), nearest: 5));
    }

    // In a row the icon and the name are one handle, as high as the row: a file is not grabbed pixel-exactly.
    [Fact]
    public void Handle_OfARow_ReachesFromTheIconToTheEndOfTheNameAndIsAsHighAsTheRow()
    {
        var icon = new MarqueeBox(10, 9, 16, 16);
        var name = new MarqueeBox(35, 8, 80, 17);

        // The gap between the icon and the name, and above and below the name's line, belong to the handle.
        Assert.True(MarqueeStart.OnHandle(30, 17, icon, name, rowHeight: 34));
        Assert.True(MarqueeStart.OnHandle(60, 2, icon, name, 34));
        Assert.True(MarqueeStart.OnHandle(60, 32, icon, name, 34));
        Assert.True(MarqueeStart.OnHandle(12, 30, icon, name, 34));
        // A little slack beside it, and no more.
        Assert.True(MarqueeStart.OnHandle(117, 17, icon, name, 34));
        Assert.False(MarqueeStart.OnHandle(125, 17, icon, name, 34));
        Assert.False(MarqueeStart.OnHandle(2, 17, icon, name, 34));
    }

    [Fact]
    public void Handle_OfATile_IsTheIconAndTheNameBelowIt_NotTheWholeCell()
    {
        // A tile 100 by 120: the icon above, the name below it.
        var icon = new MarqueeBox(26, 6, 48, 48);
        var name = new MarqueeBox(20, 60, 60, 34);

        Assert.True(MarqueeStart.OnHandle(50, 30, icon, name, rowHeight: 120));
        Assert.True(MarqueeStart.OnHandle(50, 80, icon, name, 120));
        // Between the icon and the name.
        Assert.True(MarqueeStart.OnHandle(50, 57, icon, name, 120));
        // The cell's corners and its lower part are empty space.
        Assert.False(MarqueeStart.OnHandle(5, 5, icon, name, 120));
        Assert.False(MarqueeStart.OnHandle(50, 110, icon, name, 120));
        Assert.False(MarqueeStart.OnHandle(95, 80, icon, name, 120));
    }

    [Fact]
    public void Handle_WithoutAnIconOrWithoutAName()
    {
        var name = new MarqueeBox(35, 8, 80, 17);

        Assert.True(MarqueeStart.OnHandle(60, 12, icon: null, name, rowHeight: 34));
        Assert.False(MarqueeStart.OnHandle(200, 12, null, name, 34));
        Assert.False(MarqueeStart.OnHandle(60, 12, null, null, 34));
    }

    [Fact]
    public void Start_APressBecomesADragOnlyOnceThePointerHasMoved()
    {
        Assert.False(MarqueeStart.HasMoved(100, 100, 100, 100));
        Assert.False(MarqueeStart.HasMoved(100, 100, 102, 103));
        Assert.True(MarqueeStart.HasMoved(100, 100, 100, 100 + MarqueeStart.DragThreshold));
        Assert.True(MarqueeStart.HasMoved(100, 100, 95, 100));
    }
}
