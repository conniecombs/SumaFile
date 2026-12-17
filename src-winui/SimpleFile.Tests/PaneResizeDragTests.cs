using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class PaneResizeDragTests
{
    [Fact]
    public void GripOffsetIsPreservedAndPreviewUsesTheOppositeEdge()
    {
        var sidebar = new PaneResizeDrag(ResizeEdge.Sidebar, 7, 309, 303);
        var preview = new PaneResizeDrag(ResizeEdge.Preview, 7, 772, 340);
        Assert.True(sidebar.TryMove(7, 309, 0, out var unchanged));
        Assert.Equal(303, unchanged);
        Assert.False(sidebar.Changed);
        Assert.True(sidebar.TryMove(7, 321, 0, out var wider));
        Assert.True(preview.TryMove(7, 784, 0, out var narrower));
        Assert.Equal(315, wider);
        Assert.Equal(328, narrower);
        Assert.True(preview.Changed);
        Assert.True(preview.TryMove(7, 772, 0, out _));
        Assert.False(preview.Changed);
    }

    [Fact]
    public void AnotherPointerCannotResizeOrEndTheDragAndCaptureLossEndsOnlyOnce()
    {
        var drag = new PaneResizeDrag(ResizeEdge.Column, 3, 420, 165);
        Assert.False(drag.TryMove(4, 410, 0, out _));
        Assert.False(drag.TryEnd(4));
        Assert.False(drag.Changed);
        Assert.True(drag.TryMove(3, 447, 0, out var width));
        Assert.Equal(192, width);
        Assert.True(drag.Changed);
        Assert.True(drag.TryEnd(3));
        Assert.False(drag.TryMove(3, 410, 0, out _));
        Assert.False(drag.TryEnd(3));
    }

    [Fact]
    public void DividerClampsAtBothEndsWithoutJumpingBackToAHalfSplit()
    {
        var drag = new PaneResizeDrag(ResizeEdge.Pane, 1, 504, 500);
        Assert.False(drag.TryMove(1, 500, 0, out _));
        Assert.True(drag.TryMove(1, -50, 1100, out var left));
        Assert.Equal(UiSettings.FilePaneMinWidth, left);
        Assert.True(drag.TryMove(1, 1800, 1100, out var right));
        Assert.Equal(1100 - UiSettings.FilePaneMinWidth - UiSettings.DualPaneDividerWidth, right);
        Assert.True(drag.TryMove(1, 520, 1100, out var middle));
        Assert.Equal(516, middle);
    }
}
