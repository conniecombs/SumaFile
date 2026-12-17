using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The label map is looked up by a path however its case is written, as Windows names a file. Two paths the
/// label store keeps apart are two files in a case-sensitive folder, and each has its own labels.
/// </summary>
public sealed class LabelPathComparerTests
{
    [Fact]
    public void APathIsFoundHoweverItsCaseIsWritten()
    {
        var map = new Dictionary<string, int>(LabelPathComparer.For([@"C:\Work\Report.txt"]))
        {
            [@"C:\Work\Report.txt"] = 1,
        };

        Assert.Equal(1, map[@"c:\work\REPORT.TXT"]);
    }

    [Fact]
    public void TwoStoredSpellingsOfAPathAreTwoEntries()
    {
        string[] stored = [@"C:\Work\Report", @"C:\Work\report", @"C:\Work\Other"];
        var map = new Dictionary<string, int>(LabelPathComparer.For(stored))
        {
            [@"C:\Work\Report"] = 1,
            [@"C:\Work\report"] = 2,
            [@"C:\Work\Other"] = 3,
        };

        Assert.Equal(3, map.Count);
        Assert.Equal(1, map[@"C:\Work\Report"]);
        Assert.Equal(2, map[@"C:\Work\report"]);
        Assert.False(map.ContainsKey(@"C:\Work\REPORT"));
        // A path with one stored spelling is still found in any case.
        Assert.Equal(3, map[@"c:\work\other"]);
    }
}
