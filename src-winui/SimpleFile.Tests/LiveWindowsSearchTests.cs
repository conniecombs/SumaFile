using System.Runtime.Versioning;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// xUnit 2 decides skips at discovery. Never probe Documents or change the machine's indexing settings.
public sealed class IndexedSearchFactAttribute : FactAttribute
{
    internal static string Root { get; } = Environment.GetEnvironmentVariable("SUMAFILE_TEST_INDEXED_ROOT") ?? Path.GetTempPath();

    public IndexedSearchFactAttribute()
    {
        Skip = CheckRoot();
    }

    internal static string? CheckRoot() => SkipReason(Root, IsLocalDirectory, WindowsSearchService.IsPathIndexed);

    internal static string? SkipReason(string root, Func<string, bool> localDirectory, Func<string, bool> indexed)
    {
        const string setup = "Set SUMAFILE_TEST_INDEXED_ROOT to an existing, indexed local test directory.";
        if (root is not [_, ':', ..] || !Path.IsPathFullyQualified(root) || !localDirectory(root))
            return "No local Windows Search fixture directory. " + setup;
        return indexed(root) ? null : "Windows Search is unavailable or the test directory is outside its scope. " + setup;
    }

    internal static bool IsLocalDirectory(string path) =>
        IsLocalDirectory(path, drive => new System.IO.DriveInfo(drive).DriveType, File.GetAttributes);

    internal static bool IsLocalDirectory(string path, Func<string, DriveType> driveType, Func<string, FileAttributes> attributes)
    {
        // Check parents first so a mapped drive or junction cannot redirect even discovery to a share.
        try
        {
            var directory = new DirectoryInfo(path);
            if (driveType(directory.Root.FullName) is not (DriveType.Fixed or DriveType.Ram or DriveType.Removable))
                return false;
            var parts = new Stack<string>();
            for (var part = directory; part != null; part = part.Parent) parts.Push(part.FullName);
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline;
            return parts.All(part => (attributes(part) & mask) == FileAttributes.Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveWindowsSearchTests(LiveWindowsSearchTests.IndexedFolder fixture)
    : IClassFixture<LiveWindowsSearchTests.IndexedFolder>
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(12);

    // One crawl per class. Discovery and skips never write a fixture.
    public sealed class IndexedFolder : IDisposable
    {
        private readonly string _token = Guid.NewGuid().ToString("N");
        private Task? _ready;
        private bool _created;
        private string Root { get; } = Path.Combine(IndexedSearchFactAttribute.Root, $"sumafile-search-{Guid.NewGuid():N}");
        public string Folder => Path.Combine(Root, "selected");
        public string TextFile => Path.Combine(Folder, $"notes{_token}.txt");
        public string OtherFile => Path.Combine(Folder, $"table{_token}.csv");
        private string OutsideFile => Path.Combine(Root, $"outside{_token}.txt");

        public Task WaitForIndexAsync() => _ready ??= CreateAsync();

        private async Task CreateAsync()
        {
            // Discovery and execution can run in different processes.
            Assert.Null(IndexedSearchFactAttribute.CheckRoot());
            Directory.CreateDirectory(Folder);
            Assert.True(IndexedSearchFactAttribute.IsLocalDirectory(Folder), "The Search fixture was redirected.");
            _created = true;
            await File.WriteAllTextAsync(TextFile, "Sample text");
            await File.WriteAllTextAsync(OtherFile, $"Name,Value\r\nnotes{_token},1\r\n");
            await File.WriteAllTextAsync(OutsideFile, "Same extension, outside the selected folder.");

            // Prove the outside control is visible before testing scope and extension filters.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var options = new SearchOptions { MaxResults = 6 };
            try
            {
                await WaitForCatalogAsync(async ct =>
                {
                    var hits = await WindowsSearchService.SearchFileNamesAsync(_token, options, ct);
                    return hits.Any(hit => PathRules.PathsEqual(hit.Path, TextFile)) &&
                        hits.Any(hit => PathRules.PathsEqual(hit.Path, OtherFile)) &&
                        hits.Any(hit => PathRules.PathsEqual(hit.Path, OutsideFile));
                }, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Assert.Fail("Windows Search did not return all three fixture files within 60 seconds.");
            }
        }

        // The initial crawl can time out while the provider is warming up.
        // Retry only this readiness probe within its original deadline. The
        // four queries under test must each succeed on their first attempt.
        internal static async Task WaitForCatalogAsync(Func<CancellationToken, Task<bool>> probe, CancellationToken ct)
        {
            const int queryTimedOut = unchecked((int)0x80041607); // QUERY_E_TIMEDOUT
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await probe(ct).WaitAsync(ct)) return;
                }
                catch (IndexSearchUnavailableException ex) when (ex.InnerException?.HResult == queryTimedOut) { }
                await Task.Delay(500, ct);
            }
        }

        public void Dispose()
        {
            if (!_created) return;
            if (!IndexedSearchFactAttribute.IsLocalDirectory(Folder))
                throw new IOException("Search fixture moved or was redirected. Cleanup stopped.");
            File.Delete(TextFile);
            File.Delete(OtherFile);
            Directory.Delete(Folder);
            File.Delete(OutsideFile);
            Directory.Delete(Root);
        }
    }

    private async Task<SearchResult[]> SearchFolderAsync(string[]? fileTypes = null, Action<SearchResult[]>? onBatch = null)
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions { Query = "*", SearchPath = fixture.Folder, MaxResults = 5, FileTypes = fileTypes };
        using var limit = new CancellationTokenSource(QueryTimeout);
        var results = await WindowsSearchService.SearchIndexAsync("*", fixture.Folder, options, onBatch, limit.Token)
            .WaitAsync(limit.Token);
        Assert.NotNull(options.Coverage);
        Assert.Equal(results.Length, options.Coverage.Count);
        Assert.False(options.Coverage.Limited);
        return results;
    }

    private void AssertBothFiles(IEnumerable<string> paths)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        Assert.Equal(new[] { fixture.TextFile, fixture.OtherFile }.Order(comparer), paths.Order(comparer), comparer);
    }

    [IndexedSearchFact]
    public async Task SearchIndexAsync_IndexedPath_ReturnsResults_WithCorrectMatchType()
    {
        var results = await SearchFolderAsync();
        AssertBothFiles(results.Select(result => result.Path));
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
        var streamed = new List<string>();
        var results = await SearchFolderAsync(onBatch: batch => streamed.AddRange(batch.Select(result => result.Path)));

        AssertBothFiles(streamed);
        AssertBothFiles(results.Select(result => result.Path));
    }

    [IndexedSearchFact]
    public async Task SearchIndexAsync_FileTypeFilter_OnlyReturnsMatchingExtensions()
    {
        var match = Assert.Single(await SearchFolderAsync(fileTypes: ["txt"]));
        Assert.False(match.IsDir);
        Assert.Equal(fixture.TextFile, match.Path, ignoreCase: true);
        Assert.Equal("txt", match.Extension);
    }

    [IndexedSearchFact]
    public async Task LiteralFilenameSearch_DoesNotReturnContentOnlyMatches()
    {
        await fixture.WaitForIndexAsync();
        var options = new SearchOptions { MaxResults = 6 };
        using var limit = new CancellationTokenSource(QueryTimeout);
        var hits = await WindowsSearchService.SearchFileNamesAsync(
            Path.GetFileNameWithoutExtension(fixture.TextFile), options, limit.Token).WaitAsync(limit.Token);
        var match = Assert.Single(hits);
        Assert.Equal(fixture.TextFile, match.Path, ignoreCase: true);
        Assert.Equal(Path.GetFileName(fixture.TextFile), match.Name, ignoreCase: true);
        Assert.NotNull(options.Coverage);
        Assert.Equal(1, options.Coverage.Count);
        Assert.False(options.Coverage.Limited);
    }
}
