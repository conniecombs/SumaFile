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
    // One crawl per class. Discovery and skips never write a fixture.
    public sealed class IndexedFolder : IDisposable
    {
        private readonly string _token = Guid.NewGuid().ToString("N");
        private Task? _ready;
        private bool _created;
        public string Folder { get; } = Path.Combine(IndexedSearchFactAttribute.Root, $"sumafile-search-{Guid.NewGuid():N}");
        public string TextFile => Path.Combine(Folder, $"notes{_token}.txt");
        public string OtherFile => Path.Combine(Folder, $"table{_token}.csv");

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
            if (!_created) return;
            if (!IndexedSearchFactAttribute.IsLocalDirectory(Folder))
                throw new IOException("Search fixture moved or was redirected. Cleanup stopped.");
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
