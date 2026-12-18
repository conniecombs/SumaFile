using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class WorkspaceNavigationTests
{
    [Fact]
    public void ResolveStartPath_UsesHomeLastCustomAndPrimaryFallback()
    {
        Assert.Equal(
            @"C:\Users\test",
            WorkspaceNavigation.ResolveStartPath(
                new UiSettings { StartLocation = "home" },
                @"C:\Users\test",
                @"C:\Primary"));
        Assert.Equal(
            @"D:\Work",
            WorkspaceNavigation.ResolveStartPath(
                new UiSettings { StartLocation = "custom", CustomPath = "  D:\\Work  " },
                @"C:\Users\test",
                @"C:\Primary"));
        Assert.Equal(
            @"D:\Last",
            WorkspaceNavigation.ResolveStartPath(
                new UiSettings { StartLocation = "last", LastPath = "  D:\\Last  " },
                @"C:\Users\test",
                @"C:\Primary"));
        Assert.Equal(
            @"C:\Primary",
            WorkspaceNavigation.ResolveStartPath(
                new UiSettings { StartLocation = "home" },
                "",
                @"C:\Primary"));
    }

    [Fact]
    public void BuildStreamedListingOptions_UsesLightChunkOnlyShape()
    {
        var pane = new ExplorerPane(PaneId.Primary)
        {
            PathIsNetwork = true,
            SortBy = "date",
            SortAscending = false,
        };

        var options = WorkspaceNavigation.BuildStreamedListingOptions(pane);
        Assert.NotNull(options);
        Assert.Equal("light", options.Mode);
        Assert.False(options.FinalEntries);
        Assert.Equal("date", options.SortBy);
        Assert.False(options.SortAscending);
        Assert.True(options.IncludeHidden);
    }

    [Fact]
    public void ApplyListingChunk_UpdatesPaneWithProgressiveEntries()
    {
        var pane = new ExplorerPane(PaneId.Primary)
        {
            IsNavigating = true,
            Path = @"C:\Old",
        };
        var progressive = new List<FileEntry>();
        var chunk = new DirectoryListingChunk
        {
            Path = @"C:\Next",
            IsNetwork = true,
            Entries =
            [
                new FileEntry { Name = "a.txt", Path = @"C:\Next\a.txt" },
            ],
        };

        WorkspaceNavigation.ApplyListingChunk(pane, chunk, progressive);

        Assert.Equal(@"C:\Next", pane.Path);
        Assert.True(pane.PathIsNetwork);
        Assert.False(pane.IsNavigating);
        Assert.Equal(["a.txt"], pane.Entries.Select(entry => entry.Name));
        Assert.Single(progressive);
    }

    [Fact]
    public async Task PaneNavigator_NavigateAsyncKeepsStreamedChunksWhenFinalResultIsTooLarge()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.ThrowTooLargeAfterChunks = true;
        var pane = new ExplorerPane(PaneId.Primary);
        var changes = 0;
        var navigator = new PaneNavigator(backend, new object(), () => changes++);
        var token = pane.NextNavigationToken();

        var result = await navigator.NavigateAsync(pane, @"C:\Users\test", token, CancellationToken.None);

        Assert.False(result.IsAbandoned);
        Assert.Null(result.Listing);
        Assert.Contains("RESULT_TOO_LARGE", result.PartialResultMessage, StringComparison.Ordinal);
        Assert.Equal(["Desktop", "notes.txt"], pane.Entries.Select(entry => entry.Name));
        Assert.True(changes > 0);
    }

    /// <summary>
    /// A chunk of a folder arrives while a newer navigation takes the pane: the newer one has counted the
    /// pane's token on and waits for nothing but the gate to clear the pane. The chunk must find that out under
    /// the gate. Looking before it took the gate, it went on to write the old folder's path and rows into the
    /// pane after the newer navigation had begun.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaneNavigator_AChunkThatLostToANewerNavigationIsNotApplied(bool refresh)
    {
        var backend = FakeExplorerBackend.Typical();
        backend.EmitChunks = true;
        var gate = new object();
        var pane = new ExplorerPane(PaneId.Primary) { Path = @"C:\Users\test" };
        var navigator = new PaneNavigator(backend, gate, () => { });
        var token = pane.NextNavigationToken();
        Task<PaneNavigationResult> listing;

        lock (gate)
        {
            // The chunk arrives on another thread and has to wait for the gate, which is held here.
            listing = Task.Run(() => refresh
                ? navigator.RefreshAsync(pane, @"C:\Users\test", token, CancellationToken.None)
                : navigator.NavigateAsync(pane, @"C:\Users\test", token, CancellationToken.None));
            Thread.Sleep(300);
            // The newer navigation: the token first, then the pane under the gate.
            pane.NextNavigationToken();
            pane.Path = @"C:\Other";
            pane.Entries = [];
        }

        var result = await listing;

        Assert.True(result.IsAbandoned);
        Assert.Equal(@"C:\Other", pane.Path);
        Assert.Empty(pane.Entries);
    }

    [Fact]
    public async Task PaneNavigator_RefreshAsyncIgnoresStaleFinalListing()
    {
        var backend = FakeExplorerBackend.Typical();
        var release = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending[@"C:\Users\test"] = release.Task;
        var pane = new ExplorerPane(PaneId.Primary)
        {
            Path = @"C:\Users\test",
        };
        var navigator = new PaneNavigator(backend, new object(), () => { });
        var token = pane.NextNavigationToken();

        var refresh = navigator.RefreshAsync(pane, @"C:\Users\test", token, CancellationToken.None);
        pane.Path = @"C:\Other";
        release.SetResult(new DirectoryListing
        {
            Path = @"C:\Users\test",
            Entries = [new FileEntry { Name = "stale.txt", Path = @"C:\Users\test\stale.txt" }],
        });

        var result = await refresh;

        Assert.True(result.IsAbandoned);
        Assert.Equal(@"C:\Other", pane.Path);
        Assert.Empty(pane.Entries);
    }

    [Fact]
    public async Task StoppingDuringPreviewPreventsALatePartialResultFromRestoringDiscardedRows()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.ThrowTooLargeAfterChunks = true;
        using var stop = new CancellationTokenSource();
        var pane = new ExplorerPane(PaneId.Primary);
        var token = pane.NextNavigationToken();
        var navigator = new PaneNavigator(backend, new object(), () =>
        {
            Assert.NotEmpty(pane.Entries);
            // Stop removes provisional rows without assigning another navigation token.
            stop.Cancel();
            pane.Entries = [];
        });

        var result = await navigator.NavigateAsync(pane, backend.Home, token, stop.Token);

        Assert.True(stop.IsCancellationRequested);
        Assert.True(result.IsAbandoned);
        Assert.Empty(pane.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkFailureCleanupCannotFinishOrReplaceANewerListing(bool finishAfterNewListing)
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Add(new() { Name = "Share", Path = @"Z:\", DriveType = "Network", DriveStatus = "available" });
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        var pane = workspace.Primary;
        var tab = pane.ActiveTabId;
        var driveReply = new TaskCompletionSource<IReadOnlyList<SimpleFile.Ipc.DriveInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ListDriveHandler = (_, _) => driveReply.Task; // A network status check that ignores cancellation.
        var old = workspace.NavigateToAsync(@"Z:\missing");
        Assert.NotNull(pane.OpenProblem);
        Assert.False(old.IsCompleted);

        var next = backend.Home + @"\Desktop";
        var listing = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending[next] = listing.Task;
        var current = workspace.NavigateToAsync(next);
        if (!finishAfterNewListing)
        {
            driveReply.SetResult([]);
            await old;
            Assert.True(pane.CanStopOpening);
            Assert.True(pane.ListingInProgress);
            Assert.True(pane.IsNavigating);
            Assert.Equal(next, pane.Path);
        }

        listing.SetResult(backend.Listings[next]);
        await current;
        var selected = next + @"\shot.png";
        workspace.SelectPath(selected);
        if (finishAfterNewListing)
        {
            driveReply.SetException(new IOException("Old drive disappeared"));
            await old;
        }

        Assert.Null(workspace.ErrorMessage);
        Assert.True(pane.HasCompleteSnapshot);
        Assert.Equal(next, pane.Path);
        Assert.Equal(selected, pane.SelectedPath);
        Assert.Equal("shot.png", Assert.Single(pane.Entries).Name);
        Assert.Equal([backend.Home, next], pane.History);
        Assert.Equal(tab, pane.ActiveTabId);
        Assert.Equal(next, Assert.Single(pane.Tabs, item => item.Id == tab).Path);
    }
}
