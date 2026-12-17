using System.Globalization;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class FindFilesTests
{
    [Theory]
    [InlineData("2 KB", 2000)]
    [InlineData("1.5 mib", 1572864)]
    [InlineData("1000", 1000)]
    [InlineData("2.25 GB", 2250000000)]
    [InlineData("0 B", 0)]
    public void SizesDistinguishDecimalAndBinaryUnits(string text, long bytes) =>
        Assert.Equal((ulong)bytes, FindCriteria.Bytes(text));

    [Theory]
    [InlineData("1billion")]
    [InlineData("-1")]
    [InlineData("0.1 B")]
    [InlineData("18446744073709551616")]
    [InlineData("100000000000000000000 TB")]
    public void MalformedSizesAreNeverSilentlyIgnored(string value) =>
        Assert.Throws<FormatException>(() => FindCriteria.Bytes(value));

    [Fact]
    public void RejectsInconsistentSearchBounds()
    {
        FindCriteria[] impossible =
        [
            new() { Minimum = "10", Maximum = "9" }, new() { Depth = double.NaN },
            new() { Limit = 999.3 }, new() { Kind = "folders", Text = "word" }, new() { Kind = "folders", Minimum = "0" },
            new() { From = "2025-02-29" }, new() { From = "2026-01-01", Through = "2025-12-31" },
        ];
        foreach (var criteria in impossible) Assert.Throws<FormatException>(() => criteria.Build("folder"));
    }

    [Fact]
    public void SavedRulesRoundTripInclusiveLocalDatesAndUnicodeWithoutARunIdentifier()
    {
        var criteria = new FindCriteria
        {
            Mode = "regex", Name = @"^\p{L}+\d$", Text = "你好", WholeWords = true, LineSearch = true, CaseSensitive = true, Exclude = "**/obj/",
            From = "2026-03-08", Through = "2026-03-08", Minimum = "12", Maximum = "4096", Kind = "files",
        };
        var options = criteria.Build(@"D:\root");
        Assert.Equal(new DateTime(2026,3,8), DateTimeOffset.Parse(options.DateAfter!, CultureInfo.InvariantCulture).LocalDateTime);
        Assert.Equal(new DateTime(2026,3,9).AddTicks(-1), DateTimeOffset.Parse(options.DateBefore!, CultureInfo.InvariantCulture).LocalDateTime);
        var copy = JsonSerializer.Deserialize<SearchOptions>(JsonSerializer.Serialize(options))!;
        Assert.Equal(criteria, FindCriteria.Restore(copy));
        Assert.DoesNotContain("rules", JsonSerializer.Serialize(new SearchOptions()));
    }

    [Fact]
    public async Task LiveAndSavedMatchesBypassTheIndexAndKeepTheExactOptionsAndFirstMatchingLine()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var indexChecks = 0;
        var search = new SearchViewModel(workspace) { IsPathIndexedCheck = _ => { indexChecks++; return true; } };
        var requests = new List<SearchOptions>();
        var row = new SearchResult { Name = "log.txt", Path = @"D:\logs\log.txt",
            Hit = new() { Line = 7, Matched = "שלום" } };
        ipc.SearchFilesHandler = (options, batch, _, _) =>
        {
            requests.Add(options);
            batch?.Invoke([row]);
            return Task.FromResult(new[] { row });
        };
        var first = new FindCriteria { Name = "*.txt;*.log", Exclude = "cache/", Text = "שלום" }.Build(@"D:\logs");
        await search.FindFilesAsync(first, PaneId.Primary, action => action());
        var saved = search.OptionsToSave();
        Assert.Null(saved.SearchId);
        Assert.Contains("שלום", search.SearchSummary);
        Assert.Equal(7u, Assert.Single(search.Results).Hit!.Line);
        first.Query = "changed";
        first.Rules = null;
        await search.RefreshResultsAsync(action => action());
        await search.StartSmartFolderAsync(saved, PaneId.Primary, action => action());
        var nameOnly = new FindCriteria { Name = "r*.txt", Exclude = "build/" }.Build(@"D:\logs");
        await search.StartSmartFolderAsync(nameOnly, PaneId.Primary, action => action());
        Assert.Equal(0, indexChecks);
        Assert.Equal(4, requests.Select(r => r.SearchId).Distinct().Count());
        Assert.All(requests.Take(3), r =>
        {
            Assert.Equal(@"D:\logs", r.SearchPath);
            Assert.Equal("*.txt;*.log", r.Query);
            Assert.Equal(saved.Rules, r.Rules);
        });
        Assert.Equal(nameOnly.Rules, requests.Last().Rules);
    }
}
