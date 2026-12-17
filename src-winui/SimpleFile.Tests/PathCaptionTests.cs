using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class PathCaptionTests
{
    private static string Fit(string path, int width) => PathCaption.Fit(path, width, t => t.Length);

    [Fact]
    public void RootAndCurrentFolderOutrankMiddleSegments()
    {
        var longPath = @"R:\Work\Photography\Camera\Originals";
        Assert.Equal(longPath, Fit(longPath, 80));
        Assert.Equal(@"R:\…\Camera\Originals", Fit(longPath, 21));
        Assert.Equal(@"R:\…\Originals", Fit(longPath, 14));
        Assert.Equal(@"\\nas\home\…\Family", Fit(@"\\nas\home\personal\photos\Family", 20));
        Assert.Equal("Files and dates", Fit("Files and dates", 5));
    }

    [Fact]
    public void BothSidesOfAPairReceiveSpaceAndTheRealPathsAreNotChanged()
    {
        string pair = @"R:\one\pictures\library\Albums  ↔  S:\data\photos\Archive";
        var caption = Fit(pair, 31);
        Assert.Equal(@"R:\…\Albums  ↔  S:\…\Archive", caption);
        Assert.Equal(pair, Fit(pair, 80));
    }

    [Fact]
    public void IdenticalTailsRetainTheNearestDistinguishingFolder()
    {
        var left = @"R:\Catalog\Studio\Camera\Images";
        var right = @"R:\Catalog\Backup\Camera\Images";
        var shortNames = PathCaption.Pair(left, right, 16, 16, s => s.Length);
        Assert.Equal(@"R:\…\Studio\…", shortNames.Left);
        Assert.Equal(@"R:\…\Backup\…", shortNames.Right);
        Assert.Equal(shortNames.Left + "  ↔  " + shortNames.Right, Fit(left + "  ↔  " + right, 37));
        Assert.Equal((left, right), PathCaption.Pair(left, right, 100, 100, s => s.Length));
    }

    [Fact]
    public void LongNamesKeepBothEndsAndNeverSplitGraphemes()
    {
        var path = @"D:\2026📸Family👩‍👩‍👦Photos.jpg";
        for (var w = 6; w <= path.Length; w++)
        {
            var text = Fit(path, w);
            Assert.True(text.Length <= w);
            Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.DoesNotContain('\u200D', text.Replace("👩‍👩‍👦", ""));
        }
        Assert.EndsWith(".jpg", Fit(path, 18));
    }
}
