using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The smallest size a window may be dragged to, so that its content is never larger than its client area:
/// the Settings window's content is at least 920 by 640, and made smaller its Save and Cancel left the window.
/// </summary>
public sealed class WindowMinimumTests
{
    [Fact]
    public void TheWindowIsAtLeastItsContentAndItsFrame()
    {
        // 920 by 640 at 150 %, with a frame of 16 by 39 pixels, on a 2560 by 1400 work area.
        var fitted = WindowMinimum.Fit(920, 640, 1.5, frameWidth: 16, frameHeight: 39, workWidth: 2560, workHeight: 1400);

        Assert.Equal((1396, 999), (fitted.WindowWidth, fitted.WindowHeight));
        Assert.Equal((920d, 640d), (fitted.ContentWidth, fitted.ContentHeight));
    }

    /// <summary>
    /// On a display smaller than the content's minimum the window cannot be that large. The minimum is the
    /// display's work area then, and the content is told how much it has, so that it scrolls and is not cut.
    /// </summary>
    [Fact]
    public void OnASmallDisplayTheMinimumIsTheWorkArea_AndTheContentIsToldWhatItHas()
    {
        // A 1366 by 768 laptop at 150 %: 1366 by 728 of work area.
        var fitted = WindowMinimum.Fit(920, 640, 1.5, frameWidth: 16, frameHeight: 39, workWidth: 1366, workHeight: 728);

        Assert.Equal((1366, 728), (fitted.WindowWidth, fitted.WindowHeight));
        Assert.Equal(900d, fitted.ContentWidth);
        Assert.Equal(459d, fitted.ContentHeight);
    }

    [Fact]
    public void AnUnknownWorkAreaOrScaleLeavesTheContentsMinimum()
    {
        var unknownArea = WindowMinimum.Fit(920, 640, 1.0, 16, 39, workWidth: 0, workHeight: 0);
        Assert.Equal((936, 679), (unknownArea.WindowWidth, unknownArea.WindowHeight));

        var unknownScale = WindowMinimum.Fit(920, 640, 0, 16, 39, 4000, 3000);
        Assert.Equal((936, 679), (unknownScale.WindowWidth, unknownScale.WindowHeight));
        Assert.Equal((920d, 640d), (unknownScale.ContentWidth, unknownScale.ContentHeight));
    }
}
