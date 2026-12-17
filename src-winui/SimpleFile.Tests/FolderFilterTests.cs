using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FolderFilterTests
{
    [Fact]
    public void SharedFilterExamplesAgreeAcrossPreviewFolderSelectionAndFlatResults()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "folder-filters.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().Select(item => new FileEntry
        {
            Name = item[0].GetString()!, Path = @"C:\Work\" + item[0].GetString(),
            IsDir = item[1].GetBoolean(), Size = item[2].GetUInt64(),
        }).ToArray();
        var rows = entries.Select(row => new SearchResult
        {
            Path = row.Path, Name = row.Name, IsDir = row.IsDir, Size = row.Size,
        }).ToArray();
        foreach (var example in doc.RootElement.GetProperty("queries").EnumerateArray())
        {
            var query = example[0].GetString()!;
            var expected = example[1].EnumerateArray().Select(item => entries[item.GetInt32()]).ToArray();
            var filter = new FolderFilter(query);
            Assert.True(entries.Where(entry => filter.Matches(entry, true)).SequenceEqual(expected), $"Single row selection: {query}");
            Assert.Equal(expected, EntryPresentation.FilterEntries(entries, query));
            Assert.Equal(EntryPresentation.SortEntries(expected), EntryPresentation.VisibleViewportEntries(entries,
                query, listingInProgress: true));
            var projection = new ResultProjection(Filter: query).Apply(rows, true, true, CancellationToken.None);
            Assert.Equal(expected.Select(e => e.Path), projection.Select(item => item.Path));
        }
    }

    [Theory]
    [InlineData("size:>=30things")]
    [InlineData("size:>18446744073709551615")]
    [InlineData("kind:network")]
    [InlineData("kind:files;kind:folder")]
    [InlineData("size:>200;size:<=200")]
    [InlineData("*.txt;!")]
    public void AnInvalidConditionGivesFeedbackAndNeverBroadensTheMatches(string text)
    {
        var filter = new FolderFilter(text);
        Assert.NotNull(filter.Error);
        Assert.False(filter.Matches("readme.txt", false, 123));
    }

    [Theory]
    [InlineData("*.png", "file.PNG")]
    [InlineData("report*", "Report")]
    [InlineData("*sheet**", "Spreadsheet")]
    [InlineData("*s", "chartſ")]
    [InlineData("ſ*", "Schedule")]
    [InlineData("*𐐀*", "test𐐨.txt")]
    [InlineData("🌱?.*", "🌱🎞.txt")]
    public void CommonMasksAndUnicodeNamesKeepTheirOriginalCaseAndRuneRules(string query, string name)
    {
        Assert.True(new FolderFilter(query).Matches(name, false, 100));
    }

    [Fact]
    public void AFilterCannotExposeHiddenEntriesOrBypassTheResultType()
    {
        var row = new FileEntry { Name = "Report.txt", IsSystem = true, Size = 99 };
        var filter = new FolderFilter("*.TXT;size:>10");
        Assert.True(filter.Matches(row, true));
        Assert.False(filter.Matches(row, false));
        var results = new ResultProjection(ResultKind.Folders, "kind:files").Apply(
            [new SearchResult { Name = "Report.txt" }], true, true, CancellationToken.None);
        Assert.Empty(results);
    }

    [Fact]
    public void VeryLongMasksHaveFixedLimitsAndExistingResultPathSearchStillWorks()
    {
        Assert.NotNull(new FolderFilter(new string('?', 2049)).Error);
        Assert.NotNull(new FolderFilter(string.Join(";", Enumerable.Repeat("*.txt", 33))).Error);
        var match = new SearchResult { Name = "Report.txt", Path = @"C:\Review\Report.txt" };
        var projection = new ResultProjection(Filter: @"C:\Review\*.txt");
        Assert.Equal(match, Assert.Single(projection.Apply([match], true, true, CancellationToken.None)));
    }
}
