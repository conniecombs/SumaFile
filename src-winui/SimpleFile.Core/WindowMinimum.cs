namespace SimpleFile.Core;

/// <summary>
/// The smallest a window may be for its content: the content's minimum, in the display's pixels, with the
/// window's frame around it, and never more than the display's work area holds.
/// </summary>
public static class WindowMinimum
{
    /// <summary>
    /// A window's minimum size in pixels, and the size in DIPs its content has in a window of that size.
    /// </summary>
    public readonly record struct Fitted(int WindowWidth, int WindowHeight, double ContentWidth, double ContentHeight);

    /// <summary>
    /// <paramref name="contentWidth"/> and <paramref name="contentHeight"/> are the content's minimum in DIPs;
    /// <paramref name="scale"/> is pixels per DIP; the frame is what the window is larger than its client
    /// area, and the work area what the display has for windows, all in pixels. A work area or scale that is
    /// not known (zero or less) is left out of the sum.
    /// </summary>
    public static Fitted Fit(
        int contentWidth,
        int contentHeight,
        double scale,
        int frameWidth,
        int frameHeight,
        int workWidth,
        int workHeight)
    {
        if (!(scale > 0) || !double.IsFinite(scale))
        {
            scale = 1.0;
        }

        var (windowWidth, width) = Side(contentWidth, scale, Math.Max(0, frameWidth), workWidth);
        var (windowHeight, height) = Side(contentHeight, scale, Math.Max(0, frameHeight), workHeight);
        return new Fitted(windowWidth, windowHeight, width, height);
    }

    private static (int Window, double Content) Side(int content, double scale, int frame, int work)
    {
        var wanted = (int)Math.Clamp(Math.Round(Math.Max(0, content) * scale) + frame, 0, int.MaxValue);
        if (work <= 0 || wanted <= work)
        {
            return (wanted, Math.Max(0, content));
        }

        return (work, Math.Max(0, Math.Floor((work - frame) / scale)));
    }
}
