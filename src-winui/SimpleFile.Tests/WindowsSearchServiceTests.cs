using System.Runtime.Versioning;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

[SupportedOSPlatform("windows")]
public class WindowsSearchServiceTests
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

    [Fact]
    public async Task IndexedSearch_ReadinessRetriesOnlyProviderQueryTimeouts()
    {
        static IndexSearchUnavailableException Failure(uint code) =>
            new("Provider error", new System.Runtime.InteropServices.COMException("Index", unchecked((int)code)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var calls = 0;
        await LiveWindowsSearchTests.IndexedFolder.WaitForCatalogAsync(
            _ => ++calls == 1 ? throw Failure(0x80041607) : Task.FromResult(true), deadline.Token);
        Assert.Equal(2, calls);

        var unavailable = Failure(0x800706BA);
        Assert.Same(unavailable, await Assert.ThrowsAsync<IndexSearchUnavailableException>(() =>
            LiveWindowsSearchTests.IndexedFolder.WaitForCatalogAsync(_ => throw unavailable, deadline.Token)));
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LiveWindowsSearchTests.IndexedFolder.WaitForCatalogAsync(_ => throw new InvalidOperationException(), deadline.Token));
    }

    [Fact]
    public void IndexedSearch_ReportsMissingAndUnindexedDirectoriesSeparately()
    {
        const string folder = @"C:\test-fixtures";
        Assert.Contains("No local", IndexedSearchFactAttribute.SkipReason(folder, _ => false, _ => throw new InvalidOperationException()));
        Assert.Contains("outside its scope", IndexedSearchFactAttribute.SkipReason(folder, _ => true, _ => false));
        Assert.Null(IndexedSearchFactAttribute.SkipReason(folder, _ => true, _ => true));
    }

    [Theory]
    [InlineData(@"\\server\share\tests")]
    [InlineData(@"\\?\UNC\server\share")]
    [InlineData("//server/share")]
    [InlineData(@"C:relative")]
    [InlineData("")]
    public void IndexedSearch_DoesNotProbeNonLocalOrRelativePaths(string path)
    {
        static bool Unexpected(string _) => throw new InvalidOperationException("Unexpected fixture probe.");
        Assert.Contains("No local", IndexedSearchFactAttribute.SkipReason(path, Unexpected, Unexpected));
    }

    [Fact]
    public void IndexedSearch_StopsBeforeReadingMappedOrRedirectedChildren()
    {
        const string path = @"C:\parent\test";
        Assert.False(IndexedSearchFactAttribute.IsLocalDirectory(path, _ => DriveType.Network,
            _ => throw new InvalidOperationException("Unexpected network probe.")));
        Assert.False(IndexedSearchFactAttribute.IsLocalDirectory(path, _ => DriveType.Fixed, part => part switch
        {
            @"C:\" => FileAttributes.Directory,
            @"C:\parent" => FileAttributes.Directory | FileAttributes.ReparsePoint,
            _ => throw new InvalidOperationException("Followed a link."),
        }));
        Assert.True(IndexedSearchFactAttribute.IsLocalDirectory(path, _ => DriveType.Fixed, _ => FileAttributes.Directory));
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
        Assert.DoesNotContain("System.Search.Contents", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)\b(?:CONTAINS|FREETEXT)\s*\(", sql);
        Assert.Empty(await WindowsSearchService.SearchFileNamesAsync(" ", options));
    }
}
