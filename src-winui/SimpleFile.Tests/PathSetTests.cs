using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A set of paths that are compared as <see cref="PathRules.PathsEqual"/> compares them, each made comparable
/// once: asking a list of ten thousand paths about ten thousand others took fifty million comparisons, each of
/// which made both paths comparable again.
/// </summary>
public sealed class PathSetTests
{
    [Fact]
    public void APathIsFoundAsPathsEqualFindsIt()
    {
        var set = new PathSet([@"C:\Work\Report.txt", @"C:\Work\Album\"]);

        Assert.True(set.Contains(@"c:/work/report.txt"));
        Assert.True(set.Contains(@"C:\Work\Album"));
        Assert.False(set.Contains(@"C:\Work\Report.txt.bak"));
        Assert.Equal(2, set.Count);
    }

    [Fact]
    public void AddSaysWhetherThePathWasNew_AndTheFirstSpellingIsKept()
    {
        var set = new PathSet();

        Assert.True(set.Add(@"C:\Work\Report.txt"));
        Assert.False(set.Add(@"c:/work/REPORT.txt"));

        Assert.True(set.TryGetWritten(@"C:/WORK/report.txt", out var written));
        Assert.Equal(@"C:\Work\Report.txt", written);
        Assert.False(set.TryGetWritten(@"C:\Work\other.txt", out _));
    }

    /// <summary>The same answers as the comparison it replaces, for every pair of a mixed list.</summary>
    [Fact]
    public void ItAgreesWithPathsEqualForEveryPair()
    {
        string[] paths =
        [
            @"C:\a", @"c:\A\", @"C:/a/b", @"C:\a\b\", @"C:\ab", @"D:\a", @"\\nas\share\x", @"//NAS/share/x/", @"C:\a b", "",
        ];
        foreach (var held in paths)
        {
            var set = new PathSet([held]);
            foreach (var asked in paths)
            {
                Assert.Equal(PathRules.PathsEqual(held, asked), set.Contains(asked));
            }
        }
    }
}
