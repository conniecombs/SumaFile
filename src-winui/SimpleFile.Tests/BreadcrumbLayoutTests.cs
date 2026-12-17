using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class BreadcrumbLayoutTests
{
    [Fact]
    public void FitsWithoutHidingAncestorsWhenPossible()
    {
        var result = BreadcrumbLayout.Fit([36, 70, 150], 300);
        Assert.False(result.Collapsed);
        Assert.Equal(150, result.LastWidth);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(270)]
    [InlineData(590)]
    [InlineData(690)]
    public void FitsLongUncPathAndPrioritizesFinalFolder(double width)
    {
        double[] parts = [300, 130, 120, 110, 250];
        var result = BreadcrumbLayout.Fit(parts, width);
        Assert.True(result.Collapsed);
        Assert.True(result.RootWidth > 0 && result.LastWidth > 0);
        var total = result.RootWidth + result.LastWidth + BreadcrumbLayout.MoreWidth + 2 * BreadcrumbLayout.ArrowWidth
            + parts[result.FirstTail..^1].Sum(size => size + BreadcrumbLayout.ArrowWidth);
        Assert.True(total <= width + .01);
        if (width >= 590) Assert.Equal(250, result.LastWidth);
    }
}
