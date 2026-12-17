using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>What the comparison of two text files says above its rows.</summary>
public sealed class FileComparisonTextTests
{
    [Fact]
    public void IdenticalFilesAreCalledIdentical() =>
        Assert.Equal("Files are identical.", FileComparisonText.TextSummary(new FileComparison { Identical = true }));

    [Fact]
    public void DifferingLinesAreCounted() =>
        Assert.Equal(
            "2 added, 1 removed, 3 changed",
            FileComparisonText.TextSummary(new FileComparison { Added = 2, Removed = 1, Changed = 3 }));

    /// <summary>
    /// The lines are the same and the files are not: "0 added, 0 removed, 0 changed" would read as identical.
    /// </summary>
    [Fact]
    public void FilesWhoseLinesAreTheSameButWhichDifferSaySo() =>
        Assert.Equal(
            "The lines are the same. The files differ only in line endings, a final newline or encoding.",
            FileComparisonText.TextSummary(new FileComparison()));
}
