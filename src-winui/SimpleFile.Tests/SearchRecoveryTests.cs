using System.Runtime.InteropServices;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class SearchRecoveryTests
{
    [Fact]
    public void APartialSearchNamesTheSkippedFileAndFolder()
    {
        var options = new SearchOptions { Coverage = new SearchCompleteEvent { ContentSkipped = 1, DepthExcluded = 1 } };
        Assert.Equal("1 deeper folder skipped · Skipped text in 1 file", SearchViewModel.CoverageText(options, 1, false));
        Assert.Equal("1 deeper result excluded · Skipped text in 1 file", SearchViewModel.CoverageText(options, 1, true));
        Assert.Equal("1 result", SearchViewModel.FormatResultCount(1));
        Assert.Equal("0 results", SearchViewModel.FormatResultCount(0));
    }

    [Fact]
    public async Task CappedSearchShowsCoverageAndRefinesOnlyTheOriginalCriteria()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", IsPathIndexedCheck = _ => false };
        var seen = new List<SearchOptions>();
        ipc.SearchFilesHandler = (options, _, _, _) =>
        {
            seen.Add(options);
            options.Coverage = new SearchCompleteEvent { DepthExcluded = 2, Unreadable = 1, ContentSkipped = 7 };
            return Task.FromResult(Enumerable.Range(0, 1000).Select(i => new SearchResult { Name = $"report{i}" }).ToArray());
        };
        await view.StartAsync(PaneId.Primary, callback => callback());
        Assert.DoesNotContain("complete", view.StatusText);
        Assert.Contains("limit reached", view.StatusText);
        Assert.Contains("2 deeper folders", view.CoverageNote);
        Assert.Contains("1 unreadable", view.CoverageNote);
        Assert.Contains("Skipped text in 7 files", view.CoverageNote);
        view.Query = "new query";
        var criteria = view.OptionsToSave();
        criteria.MaxResults = 2000;
        criteria.MaxDepth = 123;
        criteria.SearchPath = "wrong";
        await view.RefineAsync(criteria, true, callback => callback());
        Assert.Equal(2, seen.Count);
        Assert.NotEqual(seen[0].SearchId, seen[1].SearchId);
        Assert.Equal(seen[0].SearchPath, seen[1].SearchPath);
        Assert.Equal("report", seen[1].Query);
        Assert.Equal(123, seen[1].MaxDepth);
        Assert.DoesNotContain("limit reached", view.StatusText);
        Assert.Null(view.OptionsToSave().Coverage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnavailableIndexFallsBackOnceAndRejectsQueuedRowsAndCounts(bool afterBatch)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", IsPathIndexedCheck = _ => true };
        var calls = 0;
        var queued = new List<Action>();
        var enqueue = false;
        view.IndexSearch = (_, batch, complete, token) => WindowsSearchService.WithProviderRecoveryAsync(() =>
        {
            if (afterBatch)
            {
                batch!([new() { Name = "partial" }]);
                Assert.Equal("partial", Assert.Single(view.Results).Name);
                enqueue = true;
                batch!([new() { Name = "late" }]);
                complete!(90);
                enqueue = false;
            }

            throw new COMException("Provider disconnected", unchecked((int)0x80010108));
        }, token);
        ipc.SearchFilesHandler = (_, batch, _, _) =>
        {
            calls++;
            Assert.Empty(view.Results);
            SearchResult[] walk = [new() { Name = "live" }];
            batch!(walk);
            foreach (var update in queued)
            {
                update();
            }

            Assert.Equal("live", Assert.Single(view.Results).Name);
            Assert.DoesNotContain("90", view.StatusText);
            return Task.FromResult(walk);
        };
        var errors = new List<string>();
        view.MessageRequested += (_, error) => errors.Add(error.Message);
        await view.StartAsync(PaneId.Primary, action =>
        {
            if (enqueue)
            {
                queued.Add(action);
            }
            else
            {
                action();
            }
        });
        Assert.Empty(errors);
        Assert.Equal(1, calls);
        Assert.False(view.UseIndex);
        Assert.Equal("Search complete · 1 result", view.StatusText);
    }

    [Fact]
    public async Task SyntaxErrorsAndCancelledProviderCallsDoNotTriggerAWalk()
    {
        var syntax = new COMException("bad query", unchecked((int)0x80040E14));
        var error = await Assert.ThrowsAsync<COMException>(() =>
            WindowsSearchService.WithProviderRecoveryAsync(() => throw syntax, CancellationToken.None));
        Assert.Same(syntax, error);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsSearchService.WithProviderRecoveryAsync(() =>
            {
                cancellation.Cancel();
                throw new TimeoutException();
            }, cancellation.Token));

        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", IsPathIndexedCheck = _ => true };
        view.IndexSearch = (_, _, _, _) =>
        {
            view.ClearState();
            throw new IndexSearchUnavailableException("lost", new TimeoutException());
        };
        await view.StartAsync(PaneId.Primary, action => action());
        Assert.Null(ipc.LastSearchOptions);
        Assert.Empty(view.Results);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingTheDisplayedRunPreservesDepthAndIgnoresLaterToolbarEdits(bool indexed)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = " report ", IsPathIndexedCheck = _ => indexed };
        var requests = new List<SearchOptions>();
        Task<SearchResult[]> Run(SearchOptions options, Action<SearchResult[]>? batch, Action<int>? complete, CancellationToken ct)
        {
            requests.Add(options);
            return Task.FromResult(Array.Empty<SearchResult>());
        }

        ipc.SearchFilesHandler = Run;
        view.IndexSearch = Run;
        await view.StartAsync(PaneId.Primary, action => action());
        view.Query = "another query";
        view.ContentSearch = true;
        workspace.SetShowHidden(true);
        var snapshot = view.OptionsToSave();
        Assert.Null(snapshot.SearchId);
        Assert.Equal("report", snapshot.Query);
        Assert.False(snapshot.IncludeHidden);
        Assert.False(snapshot.ContentSearch);
        Assert.Equal(1000, snapshot.MaxResults);
        Assert.Equal(10, snapshot.MaxDepth);
        await view.StartSmartFolderAsync(snapshot, PaneId.Primary, action => action());
        Assert.Equal(2, requests.Count);
        Assert.NotEqual(requests[0].SearchId, requests[1].SearchId);
        var root = requests[1].SearchPath;
        var ten = root + string.Concat(Enumerable.Repeat(@"\sub", 10));
        Assert.True(WindowsSearchService.WithinDepth(root, ten + @"\report.txt", requests[1].MaxDepth));
        Assert.False(WindowsSearchService.WithinDepth(root, ten + @"\sub\report.txt", requests[1].MaxDepth));
        view.ClearState();
        Assert.Equal("another query", view.OptionsToSave().Query);
    }

    [Fact]
    public async Task ResavingASmartFolderCopiesAllCriteriaAndDoesNotExposeTheStoredArray()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace);
        var options = new SearchOptions
        {
            SearchPath = @"D:\Reports", Query = "Invoice", CaseSensitive = true, ContentSearch = true,
            FileTypes = ["txt", "csv"], MinSize = 1, MaxSize = 900, MaxDepth = 3, MaxResults = 35,
            DateAfter = "2025-01-20", DateBefore = "2026-11-20", IncludeHidden = true,
        };
        var expected = System.Text.Json.JsonSerializer.Serialize(options);
        await view.StartSmartFolderAsync(options, PaneId.Primary, action => action());
        options.FileTypes[0] = "pdf";
        ipc.LastSearchOptions!.FileTypes![1] = "pdf";
        view.OptionsToSave().FileTypes![0] = "doc";
        Assert.Equal(expected, System.Text.Json.JsonSerializer.Serialize(view.OptionsToSave()));
    }

    [Fact]
    public async Task CancellingWhileWindowsChecksScopeDoesNotStartEitherSearch()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var searches = 0;
        var view = new SearchViewModel(workspace)
        {
            Query = "blocked", ScopeTimeout = TimeSpan.FromSeconds(30),
            IsPathIndexedCheck = _ =>
            {
                started.TrySetResult();
                try { return release.Wait(TimeSpan.FromSeconds(5)); }
                finally { ended.TrySetResult(); }
            },
        };
        ipc.SearchFilesHandler = view.IndexSearch = (_, _, _, _) =>
        {
            Interlocked.Increment(ref searches);
            return Task.FromResult<SearchResult[]>([]);
        };
        try
        {
            var running = view.StartAsync(PaneId.Primary, action => action());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(view.CanCancel);
            Assert.False(ended.Task.IsCompleted);
            await view.CancelActiveAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(view.CanCancel);
            Assert.Equal(0, searches);
        }
        finally
        {
            release.Set();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStalledScopeCheckOrQueryFallsBackWithoutStaleRowsOrCoverage(bool scope)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        using var release = new ManualResetEventSlim();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new SearchViewModel(workspace)
        {
            Query = "network",
            ScopeTimeout = scope ? TimeSpan.FromMilliseconds(90) : TimeSpan.FromSeconds(3),
            ProviderTimeout = TimeSpan.FromMilliseconds(90),
            IsPathIndexedCheck = _ =>
            {
                if (!scope) return true;
                try { return release.Wait(TimeSpan.FromSeconds(5)); }
                finally { ended.TrySetResult(); }
            },
        };
        var lateQuery = new TaskCompletionSource<SearchResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        SearchOptions? lateOptions = null;
        Action<SearchResult[]>? lateBatch = null;
        view.IndexSearch = (options, batch, _, _) =>
        {
            lateOptions = options;
            lateBatch = batch;
            return lateQuery.Task;
        };
        var walks = 0;
        ipc.SearchFilesHandler = (options, _, _, _) =>
        {
            walks++;
            Assert.NotSame(lateOptions, options);
            options.Coverage = new SearchCompleteEvent { Unreadable = 7 };
            return Task.FromResult<SearchResult[]>([new() { Name = "live" }]);
        };
        try
        {
            await view.StartAsync(PaneId.Primary, action => action()).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(!scope, lateOptions is not null);
            if (lateOptions is not null)
            {
                lateOptions.Coverage = new SearchCompleteEvent { Limited = true };
                lateBatch!([new() { Name = "stale" }]);
            }
            lateQuery.TrySetResult([new() { Name = "stale" }]);
            Assert.Equal(1, walks);
            Assert.Equal("live", Assert.Single(view.Results).Name);
            Assert.False(view.UseIndex);
            Assert.Equal("7 unreadable", view.CoverageNote);
        }
        finally
        {
            release.Set();
            lateQuery.TrySetResult([]);
            if (scope) await ended.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalPublicationFlushesPendingBatchesWithoutChangingPriorSnapshots(bool cancel)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "r", IsPathIndexedCheck = _ => false };
        var snapshots = new List<IReadOnlyList<SearchResult>>();
        view.ResultsChanged += (_, change) =>
        {
            Assert.Same(view.Results, change.Results);
            Assert.Equal(change.Results.Count, view.ResultCount);
            snapshots.Add(change.Results);
        };
        ipc.SearchFilesHandler = (_, batch, _, _) =>
        {
            batch!([new() { Name = "red" }]);
            batch!([new() { Name = "rose" }]);
            return cancel
                ? Task.FromCanceled<SearchResult[]>(new CancellationToken(canceled: true))
                : Task.FromException<SearchResult[]>(new IOException("Lost access"));
        };
        await view.StartAsync(PaneId.Primary, action => action());
        Assert.False(view.CanCancel);
        Assert.Equal(cancel ? "Search cancelled" : "Search failed", view.StatusText);
        Assert.Empty(snapshots[0]);
        Assert.Equal("red", Assert.Single(snapshots[1]).Name);
        Assert.Equal(["red", "rose"], view.Results.Select(hit => hit.Name));
        Assert.Same(view.Results, snapshots[^1]);
        view.ClearState();
        Assert.Empty(view.Results);
        Assert.Equal(2, snapshots[^1].Count);
        Assert.Single(snapshots[1]);
    }

    [Fact]
    public async Task ASlowDispatcherQueuesOnlyOneFlushForAStreamAndIgnoresStaleWork()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", IsPathIndexedCheck = _ => false };
        var queue = new Queue<Action>();
        var hits = Enumerable.Range(0, 1000).Select(i => new SearchResult { Name = $"report{i}" }).ToArray();
        ipc.SearchFilesHandler = (_, batch, _, _) =>
        {
            foreach (var hit in hits) batch!([hit]);
            Assert.Single(queue);
            queue.Dequeue()();
            Assert.Equal(hits, view.Results);
            batch!([new() { Name = "stale" }]);
            return Task.FromResult(hits.Reverse().ToArray());
        };
        await view.StartAsync(PaneId.Primary, queue.Enqueue);
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(hits.Reverse(), view.Results);
        Assert.Contains("limit reached", view.StatusText);
    }
}
