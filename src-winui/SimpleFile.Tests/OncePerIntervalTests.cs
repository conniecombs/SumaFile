using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// F78 of the audit of 2026-12-09. The app asks Windows whether a contrast theme is on at most once a second. The
/// time of the last asking started at the smallest number there is, and "now minus then" overflowed to a negative
/// number: the question was never asked, and everything coloured from code kept the Light or Dark colours in a
/// contrast theme.
/// </summary>
public class OncePerIntervalTests
{
    [Fact]
    public void TheFirstAskingIsAlwaysDue()
    {
        Assert.True(OncePerInterval.IsDue(now: 0, last: null, interval: 1000));
        Assert.True(OncePerInterval.IsDue(now: 5, last: null, interval: 1000));
        Assert.True(OncePerInterval.IsDue(now: long.MaxValue, last: null, interval: 1000));
    }

    [Fact]
    public void WithinTheIntervalNothingIsAskedAndAfterItItIs()
    {
        Assert.False(OncePerInterval.IsDue(now: 1500, last: 1000, interval: 1000));
        Assert.False(OncePerInterval.IsDue(now: 2000, last: 1000, interval: 1000));
        Assert.True(OncePerInterval.IsDue(now: 2001, last: 1000, interval: 1000));
    }

    [Fact]
    public void AClockThatWentBackOrATimeThatCannotBeSubtractedIsDue()
    {
        Assert.True(OncePerInterval.IsDue(now: 10, last: 5000, interval: 1000));
        // The subtraction that went wrong: it must not wrap into "not yet".
        Assert.True(OncePerInterval.IsDue(now: 123_456, last: long.MinValue, interval: 1000));
        Assert.True(OncePerInterval.IsDue(now: long.MaxValue, last: long.MinValue, interval: 1000));
    }

    [Fact]
    public void TheContrastThemeIsAskedForThroughThisRule()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src-winui")))
        {
            root = root.Parent;
        }

        var lookup = File.ReadAllText(Path.Combine(root!.FullName, "src-winui", "SimpleFile.App", "ThemeResourceLookup.cs"));
        Assert.Contains("private static long? _highContrastCheckedAt;", lookup);
        Assert.Contains("OncePerInterval.IsDue(now, _highContrastCheckedAt, 1000)", lookup);
        Assert.DoesNotContain("long.MinValue", lookup);
    }
}
