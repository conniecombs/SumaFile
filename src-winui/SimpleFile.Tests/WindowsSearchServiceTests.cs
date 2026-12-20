using System.Runtime.Versioning;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// xUnit 2 decides skips at discovery. Never probe Documents or change the machine's indexing settings.
public sealed class IndexedSearchFactAttribute : FactAttribute
{
    internal static string Root => Environment.GetEnvironmentVariable("SUMAFILE_TEST_INDEXED_ROOT") ?? Path.GetTempPath();

    public IndexedSearchFactAttribute()
    {
        Skip = SkipReason(Root, Directory.Exists, WindowsSearchService.IsPathIndexed);
    }

    internal static string? SkipReason(string root, Func<string, bool> exists, Func<string, bool> indexed)
    {
        const string setup = "Set SUMAFILE_TEST_INDEXED_ROOT to an existing, indexed local test directory.";
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\") || root.StartsWith("//") || !exists(root))
            return "No local Windows Search fixture directory. " + setup;
        return indexed(root) ? null : "Windows Search is unavailable or the test directory is outside its scope. " + setup;
    }
}

/// <summary>
/// Tests for the Windows Search Index integration.
/// These tests run on any Windows machine. Tests that need the indexer
/// verify conditions up front and skip gracefully if unavailable.
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsSearchServiceTests(WindowsSearchServiceTests.IndexedFolder fixture)
    : IClassFixture<WindowsSearchServiceTests.IndexedFolder>
{
    // ────────────────────────────────────────────────────────────────
    //  IsPathIndexed
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void IsPathIndexed_NullOrEmpty_ReturnsFalse()
    {
        Assert.False(WindowsSearchService.IsPathIndexed(null!));
        Assert.False(WindowsSearchService.IsPathIndexed(""));
        Assert.False(WindowsSearchService.IsPathIndexed("   "));
    }

    [Fact]
    public void IsPathIndexed_NonexistentPath_ReturnsFalse()
    {
        Assert.False(WindowsSearchService.IsPathIndexed(@"Z:\NonexistentPath_12345"));
    }

    [Fact]
    public void IsPathIndexed_NetworkUncPath_ReturnsFalse()
    {
        Assert.False(WindowsSearchService.IsPathIndexed(@"\\nonexistent\share\folder"));
    }

    [Fact]
    public void IsPathIndexed_DoesNotThrow_ForAnyPath()
    {
        // Validate graceful handling regardless of indexer state.
        var _ = WindowsSearchService.IsPathIndexed(@"C:\Windows");
        var _2 = WindowsSearchService.IsPathIndexed(@"C:\Users");
        var _3 = WindowsSearchService.IsPathIndexed(@"D:\");
    }

    // ────────────────────────────────────────────────────────────────
    //  SearchIndexAsync — edge cases (always runnable)
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SearchIndexAsync_NonexistentPath_ReturnsEmpty()
    {
        var options = new SearchOptions
        {
            Query = "test",
            SearchPath = @"Z:\NonexistentPath_12345",
            CaseSensitive = false,
            IncludeHidden = false,
            MaxResults = 10,
        };

        // Where the index cannot be asked at all (no Windows Search on the machine), that is said, and is not
        // reported as a search that found nothing.
        try
        {
            var results = await WindowsSearchService.SearchIndexAsync(
                "test", @"Z:\NonexistentPath_12345", options);

            Assert.Empty(results);
        }
        catch (IndexSearchUnavailableException)
        {
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SearchIndexAsync_EmptyQuery_ReturnsGracefully(string query)
    {
        var options = new SearchOptions
        {
            Query = "",
            SearchPath = @"C:\Windows",
            CaseSensitive = false,
            IncludeHidden = false,
            MaxResults = 5,
        };

        var results = await WindowsSearchService.SearchIndexAsync(
            query, @"C:\Windows", options, _ => throw new InvalidOperationException("Unexpected batch"));

        Assert.Empty(results);
    }

    [Fact]
    public async Task SearchIndexAsync_EmptyQuery_PreCancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsSearchService.SearchIndexAsync("", @"C:\Windows", new SearchOptions(), ct: cancellation.Token));
    }

    // ────────────────────────────────────────────────────────────────
    //  SearchIndexAsync — live indexer tests (skip if indexer is off)
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void IndexedSearch_ReportsMissingAndUnindexedDirectoriesSeparately()
    {
        const string folder = @"C:\test-fixtures";
        Assert.Contains("No local", IndexedSearchFactAttribute.SkipReason(folder, _ => false, _ => throw new InvalidOperationException()));
        Assert.Contains("outside its scope", IndexedSearchFactAttribute.SkipReason(folder, _ => true, _ => false));
        Assert.Null(IndexedSearchFactAttribute.SkipReason(folder, _ => true, _ => true));
    }

    // One crawl per class. Defer creation so discovery, skips and the ordinary unit tests never write a fixture.
    public sealed class IndexedFolder : IDisposable
    {
        private readonly string _token = Guid.NewGuid().ToString("N");
        private Task? _ready;
        public string Folder { get; } = Path.Combine(IndexedSearchFactAttribute.Root, $"sumafile-search-{Guid.NewGuid():N}");
        public string TextFile => Path.Combine(Folder, $"notes{_token}.txt");
        public string OtherFile => Path.Combine(Folder, $"table{_token}.csv");

        public Task WaitForIndexAsync() => _ready ??= CreateAsync();

        private async Task CreateAsync()
        {
            Directory.CreateDirectory(Folder);
            await File.WriteAllTextAsync(TextFile, "Sample text");
            await File.WriteAllTextAsync(OtherFile, $"Name,Value\r\nnotes{_token},1\r\n");

            // Wait for both files independently of the scoped query and its extension filter. Once the
            // environment was advertised as indexed, an empty result or lost provider is a real failure.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var options = new SearchOptions { MaxResults = 6 };
            try
            {
                while (true)
                {
                    var hits = await WindowsSearchService.SearchFileNamesAsync(_token, options, deadline.Token)
                        .WaitAsync(deadline.Token);
                    if (hits.Any(hit => PathRules.PathsEqual(hit.Path, TextFile)) &&
                        hits.Any(hit => PathRules.PathsEqual(hit.Path, OtherFile))) break;
                    await Task.Delay(500, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Assert.Fail("Windows Search did not return both fixture files within 60 seconds.");
            }
        }

        public void Dispose()
        {
            if (_ready is null || !Directory.Exists(Folder)) return;
            File.Delete(TextFile);
            File.Delete(OtherFile);
            Directory.Delete(Folder);
        }
    }

    [IndexedSearchFact]
    public async Task SearchIndexAsync_IndexedPath_ReturnsResults_WithCorrectMatchType()
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions { Query = "*", SearchPath = fixture.Folder, MaxResults = 5 };
        var results = await WindowsSearchService.SearchIndexAsync("*", fixture.Folder, options);

        Assert.Contains(results, result => PathRules.PathsEqual(result.Path, fixture.TextFile));
        Assert.Contains(results, result => PathRules.PathsEqual(result.Path, fixture.OtherFile));
        foreach (var result in results)
        {
            Assert.False(string.IsNullOrEmpty(result.Name));
            Assert.False(string.IsNullOrEmpty(result.Path));
            Assert.Equal("index", result.MatchType);
        }
    }

    [IndexedSearchFact]
    public async Task SearchIndexAsync_BatchCallback_IsInvoked()
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions { Query = "*", SearchPath = fixture.Folder, MaxResults = 100 };
        var streamed = new List<string>();
        var results = await WindowsSearchService.SearchIndexAsync(
            "*", fixture.Folder, options,
            onBatch: batch => streamed.AddRange(batch.Select(result => result.Path)));

        Assert.Contains(fixture.TextFile, streamed, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.OtherFile, streamed, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(results.Select(result => result.Path).Order(), streamed.Order());
    }

    [Fact]
    public async Task SearchIndexAsync_CancellationToken_ThrowsWhenPreCancelled()
    {
        var options = new SearchOptions
        {
            Query = "*",
            SearchPath = @"C:\Windows",
            CaseSensitive = false,
            IncludeHidden = false,
            MaxResults = 10,
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsSearchService.SearchIndexAsync("*", @"C:\Windows", options, ct: cts.Token));
    }

    [IndexedSearchFact]
    public async Task SearchIndexAsync_FileTypeFilter_OnlyReturnsMatchingExtensions()
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions
        {
            Query = "*",
            SearchPath = fixture.Folder,
            CaseSensitive = false,
            IncludeHidden = false,
            MaxResults = 50,
            FileTypes = ["txt"],
        };

        var results = await WindowsSearchService.SearchIndexAsync("*", fixture.Folder, options);
        var match = Assert.Single(results);
        Assert.False(match.IsDir);
        Assert.Equal(fixture.TextFile, match.Path, ignoreCase: true);
        Assert.Equal("txt", match.Extension);
    }

    // ────────────────────────────────────────────────────────────────
    //  FileOperationService integration
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void FileOperationService_IsPathIndexed_DoesNotThrow()
    {
        var _ = FileOperationService.IsPathIndexed(@"C:\Windows");
        var _2 = FileOperationService.IsPathIndexed(@"Z:\Nonexistent");
    }

    // A quote in a smart-folder value ended the SQL string it was put into, and the query
    // came back empty.
    [Fact]
    public void WhereRestrictions_EscapeQuotesInEveryValue()
    {
        var options = new SearchOptions
        {
            FileTypes = ["txt", ".it's", "a' OR 'b"],
            DateAfter = "2026-01-01' OR '1'='1",
            DateBefore = "2026-12-31'",
        };

        var where = WindowsSearchService.BuildWhereRestrictions(@"C:\Users\O'Brien\Docs", options);

        Assert.Contains(@"SCOPE='file:C:\Users\O''Brien\Docs'", where);
        Assert.Contains("System.FileExtension = '.txt'", where);
        Assert.Contains("System.FileExtension = '.it''s'", where);
        Assert.Contains("System.FileExtension = '.a'' OR ''b'", where);
        Assert.Contains("System.DateModified >= '2026-01-01'' OR ''1''=''1'", where);
        Assert.Contains("System.DateModified <= '2026-12-31'''", where);
        // Every quote that is not a delimiter is doubled, so the delimiters pair up.
        var delimiters = 0;
        foreach (var character in where.Replace("''", ""))
        {
            if (character == '\'')
            {
                delimiters++;
            }
        }

        Assert.Equal(0, delimiters % 2);
    }

    [Fact]
    public void WhereRestrictions_LeaveOutWhatIsNotSet()
    {
        Assert.Equal("", WindowsSearchService.BuildWhereRestrictions("", new SearchOptions()));
        Assert.Equal(
            "AND System.Size >= 10 AND System.Size <= 20",
            WindowsSearchService.BuildWhereRestrictions(" ", new SearchOptions { MinSize = 10, MaxSize = 20 }));
    }

    /// <summary>
    /// The index searches a folder with everything below it, to any depth, and the walk of a folder that is not
    /// indexed stops at the depth asked for. A result is kept when the walk would have found it: the folder's
    /// own entries are at depth 0, and the walk goes into a folder only while it is above the depth asked for.
    /// </summary>
    [Theory]
    [InlineData(@"C:\Work\a.txt", 0, true)]
    [InlineData(@"C:\Work\one", 0, true)]
    [InlineData(@"C:\Work\one\a.txt", 0, false)]
    [InlineData(@"C:\Work\one\a.txt", 1, true)]
    [InlineData(@"C:\Work\one\two\a.txt", 1, false)]
    [InlineData(@"C:\Work\one\two\three\a.txt", 3, true)]
    [InlineData(@"C:\Work\one\two\three\a.txt", null, true)]
    [InlineData(@"c:\work\One\a.txt", 1, true)]
    public void AResultDeeperThanTheWalkWouldGoIsNotKept(string path, int? maxDepth, bool kept) =>
        Assert.Equal(kept, WindowsSearchService.WithinDepth(@"C:\Work\", path, maxDepth));

    [Fact]
    public void ADriveRootIsADepthLikeAnyOther()
    {
        Assert.True(WindowsSearchService.WithinDepth(@"C:\", @"C:\a.txt", 0));
        Assert.False(WindowsSearchService.WithinDepth(@"C:\", @"C:\one\a.txt", 0));
    }

    /// <summary>Rows dropped for their depth do not count as results, so more rows are asked for.</summary>
    [Fact]
    public void WithADepthLimitMoreRowsAreAskedForThanResultsAreWanted()
    {
        Assert.Equal(1000, WindowsSearchService.QueryRows(new SearchOptions { MaxResults = 1000 }));
        Assert.Equal(10_000, WindowsSearchService.QueryRows(new SearchOptions { MaxResults = 1000, MaxDepth = 10 }));
        Assert.Equal(50_000, WindowsSearchService.QueryRows(new SearchOptions { MaxResults = 5000, MaxDepth = 2 }));
    }

    [Fact]
    public async Task LiteralFilenameSearch_EscapesSqlAndIgnoresBlankQueries()
    {
        var options = new SearchOptions { MaxResults = 6 };
        var sql = WindowsSearchService.FilenameSql("x' OR '1'='1", options);
        Assert.Contains("TOP 6", sql);
        Assert.Contains("System.FileName LIKE '%x'' OR ''1''=''1%'", sql);
        Assert.Empty(await WindowsSearchService.SearchFileNamesAsync(" ", options));
    }

    [IndexedSearchFact]
    public async Task LiteralFilenameSearch_DoesNotReturnContentOnlyMatches()
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions { MaxResults = 6 };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var hits = await WindowsSearchService.SearchFileNamesAsync(
            Path.GetFileNameWithoutExtension(fixture.TextFile), options, limit.Token);
        var match = Assert.Single(hits);
        Assert.Equal(fixture.TextFile, match.Path, ignoreCase: true);
        Assert.Equal(Path.GetFileName(fixture.TextFile), match.Name, ignoreCase: true);
        Assert.NotNull(options.Coverage);
    }
}
