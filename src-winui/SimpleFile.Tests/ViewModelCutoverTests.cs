using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class ViewModelCutoverTests
{
    [Fact]
    public async Task SearchViewModel_StartAsyncOwnsResultsAndStatus()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();

        ipc.SearchFilesHandler = (options, onBatch, onComplete, ct) =>
        {
            onBatch?.Invoke(
            [
                new SearchResult
                {
                    Name = "batch.txt",
                    Path = @"C:\Users\test\batch.txt",
                    MatchType = "name",
                },
            ]);
            onComplete?.Invoke(2);
            return Task.FromResult(
                new[]
                {
                    new SearchResult
                    {
                        Name = "final-a.txt",
                        Path = @"C:\Users\test\final-a.txt",
                        MatchType = "name",
                    },
                    new SearchResult
                    {
                        Name = "final-b.txt",
                        Path = @"C:\Users\test\final-b.txt",
                        MatchType = "name",
                    },
                });
        };

        var viewModel = new SearchViewModel(workspace)
        {
            Query = "  final  ",
            IsPathIndexedCheck = _ => false,
        };
        var resultCounts = new List<int>();
        viewModel.ResultsChanged += (_, args) => resultCounts.Add(args.Results.Count);

        await viewModel.StartAsync(PaneId.Primary, action => action());

        Assert.True(viewModel.IsActive);
        Assert.False(viewModel.CanCancel);
        Assert.Equal(PaneId.Primary, viewModel.Pane);
        Assert.Equal(@"C:\Users\test", viewModel.Root);
        Assert.Equal(2, viewModel.ResultCount);
        Assert.Equal(["final-a.txt", "final-b.txt"], viewModel.Results.Select(result => result.Name));
        Assert.Equal("final", ipc.LastSearchOptions?.Query);
        Assert.Equal(@"C:\Users\test", ipc.LastSearchOptions?.SearchPath);
        Assert.False(ipc.LastSearchOptions?.IncludeHidden);
        Assert.False(ipc.LastSearchOptions?.ContentSearch);
        Assert.Equal("Search complete: 2 result(s)", viewModel.StatusText);
        Assert.Contains(1, resultCounts);
        Assert.Contains(2, resultCounts);

        workspace.SetShowHidden(true);
        viewModel.ContentSearch = true;
        await viewModel.StartAsync(PaneId.Primary, action => action());
        Assert.True(ipc.LastSearchOptions?.IncludeHidden);
        Assert.True(ipc.LastSearchOptions?.ContentSearch);
    }

    [Fact]
    public async Task SearchViewModel_CancelActiveAsyncCancelsBackendSearch()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();

        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.SearchFilesHandler = async (options, onBatch, onComplete, ct) =>
        {
            started.SetResult(options.SearchId ?? "");
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        };

        var viewModel = new SearchViewModel(workspace)
        {
            Query = "notes",
            IsPathIndexedCheck = _ => false,
        };

        var searchTask = viewModel.StartAsync(PaneId.Primary, action => action());
        var searchId = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await viewModel.CancelActiveAsync();
        await searchTask;

        Assert.Equal(searchId, ipc.LastCancelledSearchId);
        Assert.False(viewModel.CanCancel);
    }

    /// <summary>
    /// A smart folder searches its saved folder without taking the pane there. The results stood only until the next
    /// workspace sync, which compared the pane's folder with the search's and cleared them. They now go only when the
    /// pane moves.
    /// </summary>
    [Fact]
    public async Task SearchViewModel_ASmartFolderFromAnotherFolderKeepsItsResults()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        ipc.SearchFilesHandler = (options, onBatch, onComplete, ct) => Task.FromResult(
            new[] { new SearchResult { Name = "found.txt", Path = @"C:\found.txt", MatchType = "name" } });
        var viewModel = new SearchViewModel(workspace) { IsPathIndexedCheck = _ => false };

        await viewModel.StartSmartFolderAsync(new SearchOptions { Query = "found", SearchPath = @"C:\" }, PaneId.Primary, action => action());

        Assert.Equal(@"C:\Users\test", workspace.Pane(PaneId.Primary).Path);
        Assert.False(viewModel.CheckSearchRootDrift());
        Assert.True(viewModel.IsActive);
        Assert.Equal(1, viewModel.ResultCount);

        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");

        Assert.True(viewModel.CheckSearchRootDrift());
        Assert.False(viewModel.IsActive);
    }

    /// <summary>
    /// A cancel whose backend answer comes after the next search started must leave that search alone. It cleared
    /// the active search's ID when it ended, and the new search's results were then dropped.
    /// </summary>
    [Fact]
    public async Task SearchViewModel_ALateCancelLeavesTheNextSearchAlone()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searches = 0;
        ipc.SearchFilesHandler = async (options, onBatch, onComplete, ct) =>
        {
            if (Interlocked.Increment(ref searches) == 1)
            {
                firstStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            }

            secondStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        };
        var cancels = 0;
        ipc.CancelSearchHandler = (id, ct) => Interlocked.Increment(ref cancels) == 1 ? cancelAnswered.Task : Task.CompletedTask;
        var viewModel = new SearchViewModel(workspace) { Query = "first", IsPathIndexedCheck = _ => false };

        var first = viewModel.StartAsync(PaneId.Primary, action => action());
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var cancel = viewModel.CancelActiveAsync();
        viewModel.Query = "second";
        var second = viewModel.StartAsync(PaneId.Primary, action => action());
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancelAnswered.SetResult();
        await cancel;
        await first;

        Assert.True(viewModel.CanCancel, "the second search lost its cancel");
        await viewModel.CancelActiveAsync();
        await second;
        Assert.False(viewModel.CanCancel);
    }

    /// <summary>
    /// The index cannot be asked (its service is stopped, or the query could not be made). That is no search
    /// that found nothing: the folder is searched by walking it instead, as a folder that is not indexed is.
    /// </summary>
    [Fact]
    public async Task SearchViewModel_WhenTheIndexCannotBeAsked_TheFolderIsWalkedInstead()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        ipc.SearchFilesHandler = (options, onBatch, onComplete, ct) => Task.FromResult(new[]
        {
            new SearchResult { Name = "found.txt", Path = @"C:\Users\test\found.txt", MatchType = "name" },
        });
        var asked = 0;
        var viewModel = new SearchViewModel(workspace)
        {
            Query = "found",
            IsPathIndexedCheck = _ => true,
            IndexSearch = (options, onBatch, onComplete, ct) =>
            {
                asked++;
                throw new IndexSearchUnavailableException("The search service is stopped.", new InvalidOperationException());
            },
        };
        var messages = new List<string>();
        viewModel.MessageRequested += (_, args) => messages.Add(args.Message);

        await viewModel.StartAsync(PaneId.Primary, action => action());

        Assert.Equal(1, asked);
        Assert.Equal(["found.txt"], viewModel.Results.Select(result => result.Name));
        Assert.Equal("Search complete: 1 result(s)", viewModel.StatusText);
        Assert.Empty(messages);
    }

    /// <summary>
    /// Leaving a search (the pane navigated away) drops its results here. The file service must be told too:
    /// untold, it went on walking the tree and held the search's place until it ended by itself.
    /// </summary>
    [Fact]
    public async Task SearchViewModel_ClearingASearchThatRunsTellsTheServiceToStopIt()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.SearchFilesHandler = async (options, onBatch, onComplete, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        };
        var cancelled = new List<string>();
        ipc.CancelSearchHandler = (id, ct) =>
        {
            lock (cancelled) cancelled.Add(id);
            // A service that has gone away must not turn leaving a search into an error.
            throw new IpcException(Protocol.ErrApplication, "the service is gone");
        };
        var viewModel = new SearchViewModel(workspace) { Query = "first", IsPathIndexedCheck = _ => false };
        var search = viewModel.StartAsync(PaneId.Primary, action => action());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        viewModel.ClearState();
        await search;

        Assert.Single(cancelled);
        Assert.False(string.IsNullOrEmpty(cancelled[0]));

        // With no search running there is nothing to stop.
        viewModel.ClearState();
        Assert.Single(cancelled);
    }

    /// <summary>
    /// "Save as smart folder" saves the query that was run. Once the search is left there is none: the query
    /// of the search before was kept, and was saved for whatever folder was shown by then.
    /// </summary>
    [Fact]
    public async Task SearchViewModel_ASearchThatWasLeftHasNoExecutedQuery()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        ipc.SearchFilesHandler = (options, onBatch, onComplete, ct) => Task.FromResult(Array.Empty<SearchResult>());
        var viewModel = new SearchViewModel(workspace) { Query = "old query", IsPathIndexedCheck = _ => false };
        await viewModel.StartAsync(PaneId.Primary, action => action());
        Assert.Equal("old query", viewModel.ExecutedQuery);

        viewModel.ClearState();

        Assert.Equal("", viewModel.ExecutedQuery);
    }

    [Fact]
    public async Task ToolbarViewModel_OwnsNavigationAndStatusSnapshots()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        var viewModel = new ToolbarViewModel(workspace);
        viewModel.SyncFromWorkspace();
        viewModel.UpdateStatusBar(
            visibleCount: 2,
            selectedEntries:
            [
                new FileEntry
                {
                    Name = "notes.txt",
                    Path = @"C:\Users\test\notes.txt",
                    Size = 12,
                },
            ],
            searchResultCount: null,
            searchQuery: null);

        Assert.True(viewModel.CanGoUp);
        Assert.False(viewModel.CanGoBack);
        Assert.Equal(@"C:\Users\test", viewModel.PrimaryPath);
        Assert.Equal("2 items · 1 selected (12 B)", viewModel.CountText);
        Assert.Equal(@"C:\Users\test", viewModel.StatusText);

        viewModel.UpdateStatusBar(
            visibleCount: 2,
            selectedEntries: [],
            searchResultCount: 1,
            searchQuery: "notes");

        Assert.Equal("1 search result", viewModel.CountText);
        Assert.Equal("Search results for \"notes\"", viewModel.StatusText);
    }
}
