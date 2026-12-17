using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ResultProjectionTests
{
    private static SearchResult Hit(string path, ulong size = 0, bool dir = false) =>
        new() { Path = path, Name = PathRules.Basename(path), Extension = dir ? "" : Path.GetExtension(path).TrimStart('.'),
            IsDir = dir, Size = size, Modified = size == 0 ? "2025-04-13 09:15" : "2026-04-13 09:15" };

    private static readonly SearchResult[] Hits =
    [
        Hit(@"C:\Studio\Archive", dir: true),
        Hit(@"C:\Studio\Project\frame10.png", 100),
        Hit(@"C:\Studio\Archive\Frame2.png", 300),
        Hit(@"C:\Studio\Project\clip.mov", ulong.MaxValue),
        Hit(@"C:\Studio\Archive\frame10.png", 5),
        Hit(@"C:\Studio\Archive\more.txt"),
    ];

    [Theory]
    [InlineData("*.png", 3)]
    [InlineData("FRAME?", 0)]
    [InlineData("*.mov", 1)]
    [InlineData("o/Archive/", 3)]
    [InlineData(@"*\Project\*.png", 1)]
    [InlineData("Frame1", 2)]
    [InlineData("", 5)]
    public void NameAndPathFiltersStayWithinTheSnapshot(string filter, int expected)
    {
        var items = new ResultProjection(ResultKind.Files, filter).Apply(Hits, true, true, default);
        Assert.Equal(expected, items.Length);
        Assert.All(items, row => Assert.False(row.IsDir));
    }

    [Theory]
    [InlineData(@"*\Project*\*.png")]
    [InlineData("C:/*/***/*10.png")]
    [InlineData("*/Project/clip.???")]
    [InlineData(@"*\*\Frame*.PNG")]
    [InlineData("*/*o*o*")]
    [InlineData(@"*\shared\*\s*")]
    [InlineData(@"*\shared\*\ſ*")]
    [InlineData(@"*\Archive\**.*")]
    [InlineData(@"*/Archive/")]
    public void PathMasksAgreeWithWindowsMatchingOnLongMixedAndUnicodePaths(string filter)
    {
        SearchResult[] rows = [.. Hits, Hit(@"\\host\shared\Résumé/ſtart.txt"),
            Hit(@"D:\Project\" + new string('a', 750) + @"\frame10.png"), Hit("C:/Studio/Archive/frame10.png")];
        var expected = rows.Where(row => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
            filter.Replace('\\', '/'), row.Path.Replace('\\', '/'), ignoreCase: true)).ToArray();
        var actual = new ResultProjection(Filter: filter).Apply(rows, true, true, default);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void AnUnchangedViewReusesTheSnapshotAndACancelledOneStopsBeforeReturningIt()
    {
        Assert.Same(Hits, new ResultProjection(Filter: "*").Apply(Hits, true, true, default));
        Assert.Throws<OperationCanceledException>(() => new ResultProjection().Apply(Hits, true, true, new(true)));
    }

    [Fact]
    public void NaturalAndNumericSortKeepEveryPathAndLeaveTheFolderFirst()
    {
        var byName = new ResultProjection(ResultKind.Files, "*.png", "name").Apply(Hits, true, true, default);
        Assert.Equal("Frame2.png", byName[0].Name);
        Assert.NotEqual(byName[1].Path, byName[2].Path);
        var bySize = new ResultProjection(Sort: "size", Ascending: false).Apply(Hits, true, true, default);
        Assert.True(bySize[0].IsDir);
        Assert.Equal(ulong.MaxValue, bySize[1].Size);
        Assert.Equal(Hits.Length, bySize.Length);
        var byDate = new ResultProjection(ResultKind.Files, Sort: "modified").Apply(Hits, true, true, default);
        Assert.Equal("more.txt", byDate[0].Name);
        var byParent = new ResultProjection(ResultKind.Files, Sort: "parent").Apply(Hits, true, true, default);
        Assert.All(byParent.Take(3), row => Assert.Contains(@"\Archive\", row.Path));
        Assert.Equal(100UL, Hits[1].Size);
    }

    [Fact]
    public async Task FlatViewIsLiveEvenIfIndexedAndReusesOneWalkForEveryFilter()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var initial = workspace.Primary.Path;
        var view = new SearchViewModel(workspace) { IsPathIndexedCheck = _ => throw new InvalidOperationException("index queried") };
        var calls = 0;
        SearchOptions? request = null;
        ipc.SearchFilesHandler = (options, batch, _, _) =>
        {
            calls++;
            request = options;
            batch?.Invoke(Hits);
            options.Coverage = new SearchCompleteEvent { Count = Hits.Length, Unreadable = 2 };
            return Task.FromResult(Hits);
        };
        await view.StartFlatViewAsync(PaneId.Primary, action => action());
        Assert.Equal(ResultSource.FlatView, view.Source);
        Assert.Equal(initial, request?.SearchPath);
        Assert.Equal("*", request?.Query);
        Assert.Equal(250_000, request?.MaxResults);
        Assert.Equal(1024, request?.MaxDepth);
        Assert.Equal(5, view.ResultCount);
        Assert.Equal(6, view.SourceCount);
        Assert.Contains("2 unreadable", view.CoverageNote);
        await view.ApplyProjectionAsync(new(Filter: "size:>1XB"));
        Assert.Empty(view.Results);
        Assert.Contains("Check the size range", view.ResultNotice);
        Assert.Contains("2 unreadable", view.ResultNotice);
        await view.ApplyProjectionAsync(new(ResultKind.Folders));
        Assert.Equal(view.CoverageNote, view.ResultNotice);
        Assert.Equal("Archive", Assert.Single(view.Results).Name);
        await view.ApplyProjectionAsync(new(ResultKind.Files, "*.png", "size"));
        Assert.Equal([5UL, 100UL, 300UL], view.Results.Select(row => row.Size));
        Assert.Equal(1, calls);
        await view.RefreshResultsAsync(action => action());
        Assert.Equal(2, calls);
        Assert.Equal("*.png", view.Projection.Filter);
        Assert.Equal([5UL, 100UL, 300UL], view.Results.Select(row => row.Size));
        Assert.Equal(initial, workspace.Primary.Path);
        view.ClearState();
        Assert.Empty(view.Results);
        Assert.Equal(ResultSource.Search, view.Source);
    }

    [Fact]
    public async Task ANewCollectionCannotBeReplacedByAnOldFilter()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        var view = new SearchViewModel(workspace);
        var first = FileCollection.Create("First", Hits.Select(row => row.Path));
        var reader = new CollectionReader { Probe = path => Hits.First(row => row.Path == path) };
        await view.OpenCollectionAsync(PaneId.Primary, first, reader: reader);
        var filtering = view.ApplyProjectionAsync(new(ResultKind.Files, "frame"));
        var second = FileCollection.Create("Second", [Hits[3].Path, @"C:\missing"]);
        await view.OpenCollectionAsync(PaneId.Primary, second, reader: new CollectionReader
        {
            Probe = path => path == Hits[3].Path ? Hits[3] : throw new FileNotFoundException(),
        });
        await filtering;
        Assert.Equal(second.Id.ToString("N"), view.CollectionId);
        Assert.Equal("Second", view.CollectionName);
        Assert.Contains("1 unavailable", view.CoverageNote);
        Assert.Equal("clip.mov", Assert.Single(view.Results).Name);
        Assert.Equal("", view.Projection.Filter);
    }

    [Fact]
    public async Task NavigatingAwayCancelsEvenWhenACollectionProbeIsBlocked()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        var view = new SearchViewModel(workspace) { Query = "a stale query" };
        using var hold = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new CollectionReader { Probe = _ =>
        {
            started.TrySetResult();
            hold.Wait(TimeSpan.FromSeconds(5));
            return Hits[0];
        }};
        try
        {
            var pending = view.OpenCollectionAsync(PaneId.Primary, FileCollection.Create("Files", [Hits[0].Path]), reader: reader);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(view.CanCancel);
            Assert.Equal("", view.OptionsToSave().Query);
            view.ClearState();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(view.IsActive);
            Assert.Empty(view.Results);
            Assert.Null(view.CollectionId);
        }
        finally { hold.Set(); }
    }

    [Fact]
    public void ProjectionCancellationIsObservedDuringLargeSelections()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var filter = new ResultProjection(ResultKind.Files, "*.png", "size");
        Assert.Throws<OperationCanceledException>(() => filter.Apply(Hits, false, true, cancel.Token));
    }
}
