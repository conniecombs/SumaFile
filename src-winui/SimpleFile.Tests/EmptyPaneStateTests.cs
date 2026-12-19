using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class EmptyPaneStateTests
{
    [Fact]
    public void HiddenWhenVisibleItemsExist()
    {
        var state = EmptyPaneState.Resolve(3, 3, false, false, null, "", true, @"C:\");
        Assert.False(state.Visible);
        Assert.False(EmptyPaneState.Hidden.Visible);
    }

    [Fact]
    public void DistinguishesLoadingSearchErrorFilterHiddenAndEmpty()
    {
        var loading = EmptyPaneState.Resolve(0, 0, listingInProgress: true, searching: false, null, "", true, @"C:\");
        Assert.Equal("Loading…", loading.Title);

        var search = EmptyPaneState.Resolve(0, 0, false, searching: true, null, "", true, @"C:\");
        Assert.Equal("No search results", search.Title);

        var error = EmptyPaneState.Resolve(0, 0, false, false, "Access is denied.", "", true, @"C:\Windows\System32");
        Assert.Equal("Can't open this folder", error.Title);
        Assert.Equal("Access is denied.", error.Hint);

        var filter = EmptyPaneState.Resolve(0, 8, false, false, null, "xyz", true, @"C:\");
        Assert.Equal("No items match this filter", filter.Title);

        var hiddenOnly = EmptyPaneState.Resolve(0, 4, false, false, null, "", showHidden: false, @"C:\");
        Assert.Equal("Only hidden items here", hiddenOnly.Title);
        Assert.Contains("Ctrl+H", hiddenOnly.Hint, StringComparison.Ordinal);

        var empty = EmptyPaneState.Resolve(0, 0, false, false, null, "", true, @"C:\Empty");
        Assert.Equal("This folder is empty", empty.Title);
        Assert.Contains("Ctrl+Shift+N", empty.Hint, StringComparison.Ordinal);

        var noPath = EmptyPaneState.Resolve(0, 0, false, false, null, "", true, "");
        Assert.Equal("Select a folder", noPath.Title);
    }

    [Fact]
    public void RecycleBinDoesNotSuggestCreationOrOverrideErrorsAndFilters()
    {
        var bin = PathRules.RecycleBinPath;
        var empty = EmptyPaneState.Resolve(0, 0, false, false, null, "", true, bin);
        Assert.True(empty.Visible);
        Assert.Equal("The Recycle Bin is empty", empty.Title);
        Assert.Empty(empty.Hint);
        Assert.Equal("Can't open this folder", EmptyPaneState.Resolve(0, 0, false, false, "Denied", "", true, bin).Title);
        Assert.Equal("No items match this filter", EmptyPaneState.Resolve(0, 1, false, false, null, "xyz", true, bin).Title);
    }

    [Theory]
    [InlineData(false, "Searching…", "No search results")]
    [InlineData(true, "Reading subfolders…", "No items in Flat view")]
    public async Task EmptyResultsLeaveTheBusyStateOnCompletionAndWhenRefreshIsCancelled(
        bool flat, string pending, string settled)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", ContentSearch = true };
        var done = new TaskCompletionSource<SearchResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.SearchFilesHandler = (_, _, _, _) => done.Task;

        var run = flat ? view.StartFlatViewAsync(PaneId.Primary, action => action())
            : view.StartAsync(PaneId.Primary, action => action());
        Assert.Equal(pending, ResultsState(view).Title);
        done.SetResult([]);
        await run;
        Assert.Equal(settled, ResultsState(view).Title);
        Assert.Equal(settled, ResultsState(view, loadingFolder: true).Title);

        done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = view.RefreshResultsAsync(action => action());
        Assert.Equal(pending, ResultsState(view).Title);
        await view.CancelActiveAsync();
        Assert.Equal(settled, ResultsState(view).Title);
        done.SetResult([new() { Name = "late" }]);
        await refresh;
        Assert.Equal(settled, ResultsState(view).Title);
    }

    [Fact]
    public async Task AnUnavailableCollectionAndFilteredResultsHaveDistinctEmptyStates()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        var view = new SearchViewModel(workspace);
        var collection = FileCollection.Create("Files", [@"C:\missing.txt"]);
        var titles = new List<string>();
        view.ResultsChanged += (_, _) => titles.Add(ResultsState(view).Title);
        await view.OpenCollectionAsync(PaneId.Primary, collection, reader: new CollectionReader
        {
            Probe = _ => throw new FileNotFoundException(),
        });
        Assert.Equal("Opening collection…", titles[0]);
        Assert.Equal("No items to show in this collection", ResultsState(view).Title);

        await view.OpenCollectionAsync(PaneId.Primary, collection, reader: new CollectionReader
        {
            Probe = path => new SearchResult { Name = "missing.txt", Path = path },
        });
        Assert.False(ResultsState(view).Visible);
        await view.ApplyProjectionAsync(new(ResultKind.Folders));
        Assert.Equal("No items match these filters", ResultsState(view).Title);
    }

    private static EmptyPaneState ResultsState(SearchViewModel view, bool loadingFolder = false) => EmptyPaneState.Resolve(
        view.ResultCount, 0, loadingFolder, view.IsActiveForPane(PaneId.Primary), null, "", true, @"C:\", resultView: view);

    [Fact]
    public void NoPathHintSaysSidebar()
    {
        var noPath = EmptyPaneState.Resolve(0, 0, false, false, null, "", true, "");
        Assert.Contains("sidebar", noPath.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("side menu", noPath.Hint, StringComparison.Ordinal);
    }
}
