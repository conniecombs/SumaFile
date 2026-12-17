using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A workspace on a backend with listing views: the service sorts and filters, the pane reads pages, and row
/// changes arrive as deltas. The pane lists nothing whole and sorts nothing itself.
/// </summary>
public class ListingViewWorkspaceTests
{
    private const string Work = @"C:\work";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static FileEntry File(string name, ulong size = 0, bool hidden = false) =>
        FakeListingViewBackend.Entry(Work, name, size: size, hidden: hidden);

    private static FileEntry Folder(string name) => FakeListingViewBackend.Entry(Work, name, isDir: true);

    private static async Task<(ExplorerWorkspace Workspace, FakeListingViewBackend Backend)> OpenAsync(params FileEntry[] entries)
    {
        var backend = new FakeListingViewBackend();
        backend.AddFolder(Work, entries);
        var workspace = new ExplorerWorkspace(backend);
        workspace.SetShowHidden(true);
        await workspace.NavigatePaneAsync(PaneId.Primary, Work);
        await SettledAsync(workspace);
        return (workspace, backend);
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}");
            await Task.Delay(5);
        }
    }

    private static Task SettledAsync(ExplorerWorkspace workspace) =>
        UntilAsync(() => !workspace.Primary.ListingInProgress && !workspace.Primary.IsNavigating, "the listing to finish");

    private static string[] Names(ExplorerWorkspace workspace) =>
        [.. workspace.VisibleEntriesFor(PaneId.Primary).Select(entry => entry.Name)];

    private static FileEntry[] ManyFiles(int count) =>
        [.. Enumerable.Range(0, count).Select(index => File($"file{index:D5}.txt", (ulong)index))];

    [Fact]
    public async Task SortedPageReplaysTheChangeReportedBeforeItCouldBeDisplayed()
    {
        var (workspace, backend) = await OpenAsync(File("album.txt", 30), File("image.txt", 10));
        backend.AfterFirstPage = () =>
        {
            backend.AfterFirstPage = null;
            backend.ChangeFolder(Work, rows => rows.Add(File("caption.txt", 20)));
        };

        workspace.SetSort("size");

        await UntilAsync(() => workspace.Primary.Listing is { Request.SortBy: "size", Pending: null }, "the size order");
        Assert.Equal(["image.txt", "caption.txt", "album.txt"], Names(workspace));
        Assert.Equal(backend.RevisionOf(workspace.Primary.ListingViewId), workspace.Primary.Listing!.Revision);
        Assert.Equal(1, backend.EnumerationCount);
    }

    [Fact]
    public async Task AFullQueueWhileOpeningCannotSilentlyLoseTheLastFiles()
    {
        var backend = new FakeListingViewBackend();
        backend.AddFolder(Work, File("archive.txt"));
        backend.AfterFirstPage = () =>
        {
            backend.AfterFirstPage = null;
            for (var i = 0; i < 75; i++) backend.ChangeFolder(Work, rows => rows.Add(File($"shot-{i:D2}.jpg")));
        };
        var workspace = new ExplorerWorkspace(backend);
        await workspace.NavigatePaneAsync(PaneId.Primary, Work);
        await SettledAsync(workspace);
        Assert.Equal(76, workspace.Primary.Entries.Count);
        Assert.Contains("shot-74.jpg", Names(workspace));
        Assert.Equal(backend.RevisionOf(workspace.Primary.ListingViewId), workspace.Primary.Listing!.Revision);
        Assert.Equal(1, backend.EnumerationCount);
        Assert.Empty(workspace.Primary.PendingListingDeltas);
    }

    [Fact]
    public async Task MetadataUpdatesPreserveTheViewportAndDoNotMutatePreviousSnapshots()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(20_000));
        var pane = workspace.Primary;
        const int at = 19_909;
        // Row 19,909 is on the penultimate page. Wait for both pages so
        // a pending prefetch cannot change the snapshot during the update.
        workspace.RequestRows(PaneId.Primary, at, 19_999);
        await UntilAsync(() => workspace.WindowFor(PaneId.Primary)!.Indices.Last() == 19_999, "the last page");
        var before = workspace.WindowFor(PaneId.Primary)!;
        var index = Array.IndexOf(before.Indices, at);
        var revision = pane.Listing!.Revision;
        var oldPages = pane.Listing.Window!.ResidentPages();
        var selected = before.Entries[index].Path;
        workspace.SelectPath(selected, PaneId.Primary);
        backend.Raise(new ListingViewDelta
        {
            ViewId = pane.ListingViewId, BaseRevision = revision, Revision = revision + 1, Total = 20_000,
            Changes = [
                new() { Kind = ListingViewChange.Update, Index = 9310, Entry = File("file09310.txt", 720) },
                new() { Kind = ListingViewChange.Update, Index = at, Entry = File("file19909.txt", 123) },
                new() { Kind = ListingViewChange.Update, Index = at, Entry = File("file19909.txt", 999) },
            ],
        });

        var after = workspace.WindowFor(PaneId.Primary)!;
        Assert.Equal(999ul, after.Entries[index].Size);
        Assert.Equal((ulong)at, before.Entries[index].Size);
        Assert.Same(before.Identity, after.Identity);
        Assert.Same(oldPages[0], pane.Listing.Window.ResidentPages()[0]);
        Assert.Equal((ulong)at, oldPages[at / 256 * 256][at % 256].Size);
        Assert.Equal(selected, pane.SelectedPath);
        Assert.Single(backend.OpenRequests);
        Assert.Equal(revision + 1, pane.Listing.Revision);
        Assert.Equal(before.Indices, after.Indices);

        backend.Raise(new ListingViewDelta
        {
            ViewId = pane.ListingViewId, BaseRevision = revision + 1, Revision = revision + 2, Total = 20_000,
            Changes = [new() { Kind = ListingViewChange.Update, Index = 8230, Entry = File("file08230.txt", 5) }],
        });
        Assert.Same(after, workspace.WindowFor(PaneId.Primary));
        Assert.Equal(revision + 2, pane.Listing.Revision);
    }

    [Fact]
    public async Task LargeFolderDefersPrefetchUntilMovingThroughTheFirstPage()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(20_000));
        var pane = PaneId.Primary;
        workspace.RequestRows(pane, 0, 24);
        Assert.Equal(256, workspace.WindowFor(pane)!.Entries.Count);
        Assert.Empty(backend.RangeRequests);
        workspace.RequestRows(pane, 112, 150);
        await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Last() == 511, "prefetched second page");
        Assert.Equal(256u, Assert.Single(backend.RangeRequests).Offset);
    }

    [Fact]
    public async Task LargeFolder_SeeksWithBoundedMemoryAndProtectsSelectedPages()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(100_000));
        var pane = PaneId.Primary;
        Assert.Equal(100_000, workspace.Primary.TotalEntryCount);
        Assert.Equal(ListingWindow.PageRows, workspace.Primary.Entries.Count);
        Assert.Empty(backend.RangeRequests);
        Assert.False(workspace.CanSelectAll(pane, workspace.Primary.Entries.Select(e => e.Path)));

        workspace.RequestRows(pane, 99_980, 99_999);
        await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Last() == 99_999, "the very last page");
        var selected = workspace.Primary.Entries.Last().Path;
        Assert.EndsWith("file99999.txt", selected);
        workspace.KeepSelectedRows(pane, IndexRanges.Of((99_999, 1)));
        for (var index = 15_000; index < 87_000; index += 9_000)
        {
            workspace.RequestRows(pane, index, index + 25);
            await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Contains(index) == true, $"row {index}");
            var snapshot = workspace.WindowFor(pane)!;
            Assert.InRange(snapshot.Entries.Count, 512, 2048);
            Assert.Equal(snapshot.Indices.Length, snapshot.Entries.Count);
            Assert.Equal(selected, snapshot.Entries.Last().Path);
            Assert.Equal($"file{index:D5}.txt", snapshot.Entries[Array.IndexOf(snapshot.Indices, index)].Name);
        }

        Assert.Equal(1, backend.EnumerationCount);
        Assert.All(backend.RangeRequests, page => Assert.Equal(256u, page.Count));
    }

    [Fact]
    public async Task SparseSelectionReusesLoadedRowsAndStagesOnlyTheMissingRanges()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(100_000));
        var pane = PaneId.Primary;
        var ranges = IndexRanges.Of((450, 2100), (75_000, 34), (99_990, 10));
        Assert.True(await workspace.LoadSelectionAsync(pane, ranges));
        var snapshot = workspace.WindowFor(pane)!;
        // First ten pages, two straddled by 75,000..75,033, and a 160-row tail.
        Assert.Equal(12 * ListingWindow.PageRows + 160, snapshot.Entries.Count);
        Assert.Equal(3, backend.RangeRequests.Count);
        Assert.All(backend.RangeRequests, request => Assert.InRange(request.Count, 256u, 4096u));
        foreach (var range in ranges.Runs)
            for (var i = range.Start; i < range.End; i++)
                Assert.Equal($"file{i:D5}.txt", snapshot.Entries[Array.IndexOf(snapshot.Indices, i)].Name);
        Assert.False(await workspace.LoadSelectionAsync(pane, IndexRanges.Of((99_999, 2))));
        Assert.False(await workspace.LoadSelectionAsync(pane, IndexRanges.Of((-1, 3))));
        workspace.RequestRows(pane, 95_000, 95_025);
        await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Contains(95_000) == true, "unrelated viewport");
        Assert.All(ranges.Runs, run => Assert.Contains(run.Start, workspace.WindowFor(pane)!.Indices));
        workspace.KeepSelectedRows(pane, IndexRanges.Of((99_999, 1)));
        var shrunk = workspace.WindowFor(pane)!;
        Assert.InRange(shrunk.Entries.Count, 512, 2048);
        Assert.Contains(95_000, shrunk.Indices);
        Assert.Contains(99_999, shrunk.Indices);
    }

    [Fact]
    public async Task LargeFolder_LocatesAndLoadsOnlyOnePageInTheExistingSort()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(100_000));
        var pane = PaneId.Primary;
        var path = await workspace.LocateRowAsync(pane, "FILE923", prefix: true);
        Assert.EndsWith("file92300.txt", path);
        var request = Assert.Single(backend.RangeRequests);
        Assert.Equal(92_300u / ListingWindow.PageRows * ListingWindow.PageRows, request.Offset);
        Assert.Equal(ListingWindow.PageRows, (int)request.Count);
        Assert.Equal(2 * ListingWindow.PageRows, workspace.Primary.Entries.Count);
        Assert.Equal(path, await workspace.LocateRowAsync(pane, "file92300.txt", prefix: false));
        Assert.Null(await workspace.LocateRowAsync(pane, "FILE92300.txt", prefix: false));
        Assert.Null(await workspace.LocateRowAsync(pane, "", prefix: true));
        Assert.Null(await workspace.LocateRowAsync(pane, "unknown", prefix: true));
        Assert.Single(backend.RangeRequests);
        Assert.Equal("", workspace.FilterQueryFor(pane));
        Assert.Equal(100_000, workspace.Primary.TotalEntryCount);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.LocateRowAsync(pane, "file1", true, cancellation.Token));
    }

    [Fact]
    public async Task SparseSelectionIsAtomicWhenCancelledOrWhenRowsMove()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(20_000));
        var pane = PaneId.Primary;
        var ranges = IndexRanges.Of((510, 2_000));
        backend.RangeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var request = new CancellationTokenSource())
        {
            var pending = workspace.LoadSelectionAsync(pane, ranges, request.Token);
            request.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(ListingWindow.PageRows, workspace.WindowFor(pane)!.Entries.Count);
        }
        var read = workspace.LoadSelectionAsync(pane, ranges);
        backend.ChangeFolder(Work, rows => rows.RemoveAt(8));
        await UntilAsync(() => workspace.WindowFor(pane)?.Total == 19_999, "updated count");
        backend.RangeGate.SetResult();
        Assert.False(await read);
        Assert.Equal(ListingWindow.PageRows, workspace.WindowFor(pane)!.Entries.Count);
    }

    [Fact]
    public async Task LargeFolder_ExplicitWholeFolderCommandResumesFromContiguousPrefixOnly()
    {
        var (workspace, _) = await OpenAsync(ManyFiles(20_000));
        var pane = PaneId.Primary;
        workspace.ReportViewport(pane, 19_985, 19_999);
        await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Last() == 19_999, "the last page");
        Assert.True(await workspace.MaterializeAsync(pane));
        Assert.Null(workspace.WindowFor(pane));
        Assert.True(workspace.CanSelectAll(pane, workspace.Primary.Entries.Select(e => e.Path)));
        Assert.Equal(20_000, workspace.Primary.Entries.Select(row => row.Path).Distinct().Count());
        Assert.Equal("file00512.txt", workspace.Primary.Entries[512].Name);
    }

    [Fact]
    public async Task ReorderedSelectionIsAllOrNothingAndRequiresTheCurrentWindow()
    {
        var files = ManyFiles(20_000);
        var (workspace, backend) = await OpenAsync(files);
        var pane = PaneId.Primary;
        var initial = workspace.WindowFor(pane)!.Identity;
        var paths = files[10_000..14_101].Select(row => row.Path).ToArray();
        workspace.SetSort(pane, "name");
        await UntilAsync(() => workspace.WindowFor(pane) is { } current && !ReferenceEquals(current.Identity, initial),
            "the re-sorted window");
        Assert.Null(await workspace.LocateSelectionAsync(pane, initial, paths, default));
        var changed = workspace.WindowFor(pane)!.Identity;
        var selected = await workspace.LocateSelectionAsync(pane, changed, paths, default);
        Assert.Equal(IndexRanges.Of((5899, 4101)), selected);
        Assert.Equal([4096, 5], backend.PositionRequests);
        Assert.Empty(backend.RangeRequests);
        Assert.Null(await workspace.LocateSelectionAsync(pane, changed, [paths[0], Path.Combine(Work, "gone.txt")], default));
        Assert.Null(await workspace.LocateSelectionAsync(pane, changed, [paths[0], paths[0]], default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.LocateSelectionAsync(pane, changed, paths, cancellation.Token));
    }

    [Fact]
    public async Task LargeFolder_ChangesInvalidatePagesIncludingThoseInFlight()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(20_000));
        var pane = PaneId.Primary;
        backend.RangeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.ReportViewport(pane, 18_080, 18_110);
        backend.ChangeFolder(Work, rows => rows.RemoveAt(10));
        await UntilAsync(() => workspace.WindowFor(pane)?.Total == 19_999, "the new revision");
        backend.RangeGate.SetResult();
        workspace.ReportViewport(pane, 10_010, 10_099);
        await UntilAsync(() => workspace.WindowFor(pane)?.Indices.Contains(10_010) == true, "new viewport");
        var current = workspace.WindowFor(pane)!;
        Assert.DoesNotContain(18_080, current.Indices);
        Assert.Equal("file10011.txt", current.Entries[Array.IndexOf(current.Indices, 10_010)].Name);
    }

    [Fact]
    public async Task Navigate_ShowsTheServicesOrderWithoutListingOrSortingTheFolderItself()
    {
        var (workspace, backend) = await OpenAsync(File("b.txt"), Folder("Zed"), File("A.txt"));

        Assert.Equal(["Zed", "A.txt", "b.txt"], Names(workspace));
        Assert.Equal(0, backend.ListDirectoryCalls);
        var request = Assert.Single(backend.OpenRequests);
        Assert.Equal(("name", true, true), (request.SortBy, request.SortAscending, request.FoldersFirst));
        // The pane hands the service's rows straight on: no copy, no second sort.
        Assert.Same(workspace.Primary.Entries, workspace.Primary.VisibleEntries(showHidden: true, "", keepFoldersOnTop: true));
        Assert.Equal(3, workspace.Primary.TotalEntryCount);
    }

    [Fact]
    public async Task Navigate_ShowsTheFirstPageAtOnceAndReadsTheRestBehindIt()
    {
        var backend = new FakeListingViewBackend { RangeGate = new TaskCompletionSource() };
        backend.AddFolder(Work, ManyFiles(9000));
        var workspace = new ExplorerWorkspace(backend);

        await workspace.NavigatePaneAsync(PaneId.Primary, Work);

        // Published with the first page only; the pane keeps listing until the rest is read.
        Assert.Equal((int)ListingViewController.FirstPageRows, workspace.Primary.Entries.Count);
        Assert.True(workspace.Primary.ListingInProgress);
        Assert.Equal(9000, workspace.Primary.TotalEntryCount);
        Assert.Equal("file00000.txt", workspace.Primary.Entries[0].Name);

        backend.RangeGate.SetResult();
        await SettledAsync(workspace);

        Assert.Equal(9000, workspace.Primary.Entries.Count);
        Assert.Equal(
            Enumerable.Range(0, 9000).Select(index => $"file{index:D5}.txt"),
            workspace.Primary.Entries.Select(entry => entry.Name));
        // 9000 rows after a 256-row first page, 4096 rows a request.
        Assert.Equal([256u, 4352u, 8448u], backend.RangeRequests.Select(range => range.Offset));
        Assert.Equal(0, backend.ListDirectoryCalls);
        Assert.Equal(1, backend.EnumerationCount);
    }

    [Fact]
    public async Task TypingAnIntermediateMaskDoesNotRetrieveEveryMatchBelowTheOrdinaryPagingThreshold()
    {
        var (workspace, backend) = await OpenAsync(ManyFiles(20_000));
        var pane = PaneId.Primary;
        workspace.SetFilterQuery(pane, "file0????.txt;!file00*;size:>=1000");
        await UntilAsync(() => workspace.WindowFor(pane)?.Total == 9000, "filter a large folder");
        Assert.Equal("file01000.txt", workspace.Primary.Entries[0].Name);
        Assert.Equal(ListingWindow.PageRows, workspace.Primary.Entries.Count);
        Assert.Empty(backend.RangeRequests);
        workspace.SetFilterQuery(pane, "file012??.txt");
        await UntilAsync(() => workspace.Primary.Entries.Count == 100, "narrow to a small set");
        Assert.Null(workspace.WindowFor(pane));
        Assert.Equal("file01200.txt", workspace.Primary.Entries[0].Name);
        workspace.SetFilterQuery(pane, "");
        await UntilAsync(() => workspace.WindowFor(pane)?.Total == 20_000, "return to all files");
        Assert.Equal("file00000.txt", workspace.Primary.Entries[0].Name);
        Assert.Equal(1, backend.EnumerationCount);
    }

    [Theory]
    [InlineData("details")]
    [InlineData("tiles")]
    public async Task SelectAllRequiresTheEntireCurrentFilteredView(string view)
    {
        var backend = new FakeListingViewBackend { RangeGate = new TaskCompletionSource() };
        backend.AddFolder(Work, ManyFiles(5000));
        var workspace = new ExplorerWorkspace(backend);
        var pane = PaneId.Primary;
        await workspace.NavigatePaneAsync(pane, Work);
        workspace.SetFileListView(pane, view);
        var preview = workspace.VisibleViewportEntriesFor(pane).Select(entry => entry.Path).ToArray();
        Assert.Equal(256, preview.Length);
        Assert.False(workspace.CanSelectAll(pane, preview));
        backend.RangeGate.SetResult();
        await SettledAsync(workspace);

        Assert.False(workspace.CanSelectAll(pane, preview));
        var complete = workspace.VisibleEntriesFor(pane).Select(entry => entry.Path).ToArray();
        Assert.True(workspace.CanSelectAll(pane, complete));
        backend.OpenGate = new TaskCompletionSource();
        workspace.SetFilterQuery(pane, "file012");
        Assert.False(workspace.CanSelectAll(pane, complete));
        backend.OpenGate.SetResult();
        await UntilAsync(() => Names(workspace).Length == 100, "the revised filter");
        Assert.False(workspace.CanSelectAll(pane, complete));
        Assert.True(workspace.CanSelectAll(pane, workspace.VisibleEntriesFor(pane).Select(row => row.Path)));
    }

    [Fact]
    public async Task ChangingTheSort_AsksTheServiceToReorderAndNeverEnumeratesAgain()
    {
        var (workspace, backend) = await OpenAsync(File("small.txt", 1), File("big.txt", 900), File("mid.txt", 50));

        workspace.SetSort("size");
        await UntilAsync(() => Names(workspace).SequenceEqual(["small.txt", "mid.txt", "big.txt"]), "the size order");
        workspace.SetSort("size");
        await UntilAsync(() => Names(workspace).SequenceEqual(["big.txt", "mid.txt", "small.txt"]), "the descending size order");

        Assert.Equal(["name", "size", "size"], backend.OpenRequests.Select(request => request.SortBy));
        Assert.Equal([true, true, false], backend.OpenRequests.Select(request => request.SortAscending));
        // The navigation may enumerate; a re-sort only ever reuses the view the pane has.
        Assert.Equal([false, true, true], backend.OpenRequests.Select(request => request.Reuse));
        Assert.Equal(1, backend.EnumerationCount);
        Assert.Equal(0, backend.ListDirectoryCalls);
        Assert.Null(workspace.Primary.Listing!.Pending);
    }

    [Fact]
    public async Task ChangingTheSortTwiceBeforeTheServiceAnswers_EndsOnTheLastOrder()
    {
        var (workspace, backend) = await OpenAsync(File("small.txt", 1), File("big.txt", 900), File("mid.txt", 50));
        backend.OpenGate = new TaskCompletionSource();

        // A second sort replaces the desired order while the first request is still in flight.
        workspace.SetSort("size");
        await UntilAsync(() => backend.OpenRequests.Count == 2, "the first re-sort request");
        workspace.SetSort("size");
        Assert.Equal(2, backend.OpenRequests.Count);
        backend.OpenGate.SetResult();

        await UntilAsync(
            () => workspace.Primary.Listing is { Pending: null } listing
                && listing.Request is { SortBy: "size", SortAscending: false }
                && Names(workspace).SequenceEqual(["big.txt", "mid.txt", "small.txt"]),
            "the descending size order");
        Assert.Equal(1, backend.EnumerationCount);
    }

    [Fact]
    public async Task OlderFiltersNeverReplaceANewerSelection_EvenWhenTheFilterIsCleared()
    {
        var (workspace, backend) = await OpenAsync(File("notes.txt"), File("photo.png"), File(".hidden.txt", hidden: true));
        await workspace.ToggleDualPaneAsync();
        var pane = PaneId.Secondary;
        var selected = File("photo.png").Path;
        workspace.SelectPath(selected, pane);
        var gate = backend.OpenGate = new TaskCompletionSource();
        var before = backend.OpenRequests.Count;
        workspace.SetFilterQuery(pane, "txt");
        Assert.Null(workspace.Secondary.SelectedPath);
        await UntilAsync(() => backend.OpenRequests.Count > before, "initial filter");
        workspace.SetFilterQuery(pane, "ph");
        workspace.SelectPath(selected, pane);
        workspace.SetFilterQuery(pane, "  PHO  ");
        workspace.SetFilterQuery(pane, "");
        Assert.Equal(selected, workspace.Secondary.SelectedPath);
        var sawOlderRows = false;
        workspace.Changed += (_, _) => sawOlderRows |= workspace.Secondary.Entries.All(entry => entry.Path != selected);
        gate.SetResult();
        await UntilAsync(() => workspace.Secondary.Listing is { Pending: null }, "the cleared filter");
        Assert.False(sawOlderRows);
        Assert.Equal(selected, workspace.Secondary.SelectedPath);
        Assert.Equal(["txt", ""], backend.OpenRequests.Skip(before).Select(request => request.Filter));
        Assert.Equal("", workspace.FilterQueryFor(PaneId.Primary));
    }

    [Fact]
    public void FilteringWithASelectionDoesNotAllocateASecondFolder()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        var rows = workspace.Primary.Entries = [.. ManyFiles(100_000)];
        workspace.SelectPath(rows[^1].Path);
        workspace.SetFilterQuery("f");
        var before = GC.GetAllocatedBytesForCurrentThread();
        workspace.SetFilterQuery("fi");
        workspace.SetFilterQuery("fil");
        workspace.SetFilterQuery("file");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(rows[^1].Path, workspace.Primary.SelectedPath);
        // Even one list of the matching references alone would require at least 400 KB.
        Assert.True(allocated < 128_000, $"Allocated {allocated} bytes during filter edits");
        rows[^1].IsHidden = true;
        workspace.SetShowHidden(false);
        workspace.SetFilterQuery("file9");
        Assert.Null(workspace.Primary.SelectedPath);
    }

    [Fact]
    public async Task ChangingTheFilterOrHiddenFiles_IsAppliedByTheService()
    {
        var (workspace, backend) = await OpenAsync(File("notes.txt"), File("photo.png"), File(".secret.txt", hidden: true));
        Assert.Equal([".secret.txt", "notes.txt", "photo.png"], Names(workspace));

        workspace.SetShowHidden(false);
        await UntilAsync(() => Names(workspace).SequenceEqual(["notes.txt", "photo.png"]), "hidden files to go");
        workspace.SetFilterQuery("txt");
        await UntilAsync(() => Names(workspace).SequenceEqual(["notes.txt"]), "the filter");
        workspace.SetFilterQuery("");
        await UntilAsync(() => Names(workspace).SequenceEqual(["notes.txt", "photo.png"]), "the filter to clear");

        Assert.Equal(1, backend.EnumerationCount);
        Assert.Equal(["", "", "txt", ""], backend.OpenRequests.Select(request => request.Filter));
        Assert.Equal([true, false, false, false], backend.OpenRequests.Select(request => request.IncludeHidden));
    }

    [Fact]
    public async Task AColumnTheServiceCannotSortBy_IsSortedByThePaneOverTheServicesNameOrder()
    {
        var (workspace, backend) = await OpenAsync(File("b.txt"), File("a.txt"));
        var before = backend.OpenRequests.Count;

        workspace.SetSort("path");
        workspace.SetSort("path");

        // Path descending, sorted here; the service was not asked for an order it does not have.
        Assert.Equal(["b.txt", "a.txt"], Names(workspace));
        Assert.Equal(before, backend.OpenRequests.Count);
        Assert.Equal("name", workspace.Primary.Listing!.Request.SortBy);
    }

    [Fact]
    public async Task AReportedChange_IsAppliedInPlaceAndKeepsTheSelection()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"), File("c.txt"));
        workspace.SelectPath(Work + @"\c.txt", PaneId.Primary);
        var kept = workspace.Primary.Entries[0];

        backend.ChangeFolder(Work, folder => folder.Add(File("b.txt")));

        Assert.Equal(["a.txt", "b.txt", "c.txt"], Names(workspace));
        // The rows that did not change are the same objects: nothing was listed or rebuilt.
        Assert.Same(kept, workspace.Primary.Entries[0]);
        Assert.Equal(Work + @"\c.txt", workspace.Primary.SelectedPath);
        Assert.Equal(1, backend.EnumerationCount);
        Assert.Equal(0, backend.ListDirectoryCalls);
        Assert.Equal(3, workspace.Primary.TotalEntryCount);
    }

    [Fact]
    public async Task CaseDistinctSiblings_AreKeptThroughRefreshClipboardAndTrashDispatch()
    {
        var upper = File("Report.txt");
        var lower = File("report.txt");
        var backend = new FakeListingViewBackend();
        backend.AddFolder(Work, upper, lower);
        string[]? submitted = null;
        var ipc = new ConfigurableIpc
        {
            MoveToTrashEachHandler = (paths, _) =>
            {
                submitted = paths;
                return Task.FromResult(paths.Select(path => new PathOutcome { Path = path, Result = "" }).ToArray());
            },
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.NavigatePaneAsync(PaneId.Primary, Work);
        workspace.SelectPath(lower.Path);
        backend.ChangeFolder(Work, rows => rows.Remove(upper));
        Assert.Equal(lower.Path, workspace.SelectedPath);
        backend.ChangeFolder(Work, rows => rows.Add(upper));
        var paths = workspace.VisibleEntriesFor(PaneId.Primary).Select(row => row.Path).Order(StringComparer.Ordinal).ToArray();
        workspace.Clipboard.SetCopy(paths);
        Assert.Equal([upper.Path, lower.Path], workspace.Clipboard.SourcePaths);
        await workspace.TrashSelectedAsync([workspace.SelectedPath!]);
        Assert.Equal([lower.Path], submitted!);
        backend.ChangeFolder(Work, rows => rows.Remove(lower));
        Assert.Null(workspace.SelectedPath);
        Assert.Equal(upper.Path, Assert.Single(workspace.Primary.Entries).Path);
    }

    [Fact]
    public async Task ARemovedRow_TakesItsSelectionWithIt()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"), File("b.txt"));
        workspace.SelectPath(Work + @"\b.txt", PaneId.Primary);

        backend.ChangeFolder(Work, folder => folder.RemoveAll(entry => entry.Name == "b.txt"));

        Assert.Equal(["a.txt"], Names(workspace));
        Assert.Null(workspace.Primary.SelectedPath);
    }

    [Fact]
    public async Task AChangeAlreadyReflected_IsIgnored()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"));
        var delta = Assert.Single(backend.ChangeFolder(Work, folder => folder.Add(File("b.txt"))));
        Assert.Equal(["a.txt", "b.txt"], Names(workspace));

        // The same change again (a refresh's reply and the watcher's event can both carry it).
        backend.Raise(delta);

        Assert.Equal(["a.txt", "b.txt"], Names(workspace));
    }

    [Fact]
    public async Task AChangeThatDoesNotFollowFromThePanesRows_ReadsTheRowsAgain()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"));
        // One change the pane never hears of, then one it does.
        backend.ChangeFolder(Work, folder => folder.Add(File("b.txt")), raise: false);
        var opens = backend.OpenRequests.Count;

        backend.ChangeFolder(Work, folder => folder.Add(File("c.txt")));

        await UntilAsync(() => Names(workspace).SequenceEqual(["a.txt", "b.txt", "c.txt"]), "the rows to be read again");
        Assert.Equal(opens + 1, backend.OpenRequests.Count);
        // Read again from the view the service holds: the folder itself was not enumerated again.
        Assert.Equal(1, backend.EnumerationCount);
    }

    [Fact]
    public async Task AChangeDuringTheFill_IsAppliedAndTheRestIsStillReadInOrder()
    {
        var backend = new FakeListingViewBackend { RangeGate = new TaskCompletionSource() };
        backend.AddFolder(Work, ManyFiles(2000));
        var workspace = new ExplorerWorkspace(backend);
        await workspace.NavigatePaneAsync(PaneId.Primary, Work);
        Assert.True(workspace.Primary.ListingInProgress);

        // A file that sorts first arrives while only the first page is in hand.
        backend.ChangeFolder(Work, folder => folder.Add(File("aaa-first.txt")));
        backend.RangeGate.SetResult();
        await SettledAsync(workspace);

        Assert.Equal(2001, workspace.Primary.Entries.Count);
        Assert.Equal("aaa-first.txt", workspace.Primary.Entries[0].Name);
        Assert.Equal("file01999.txt", workspace.Primary.Entries[^1].Name);
        Assert.Equal(workspace.Primary.Entries.Count, workspace.Primary.Entries.Select(entry => entry.Path).Distinct().Count());
    }

    [Fact]
    public async Task Refresh_AsksTheServiceWhatChangedInsteadOfListingTheFolder()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"), File("b.txt"));
        workspace.SelectPath(Work + @"\a.txt", PaneId.Primary);
        backend.Folders[Work].Add(File("c.txt"));
        backend.Folders[Work].RemoveAll(entry => entry.Name == "b.txt");

        await workspace.RefreshAsync(PaneId.Primary);

        Assert.Equal(["a.txt", "c.txt"], Names(workspace));
        Assert.Equal(Work + @"\a.txt", workspace.Primary.SelectedPath);
        Assert.Equal(1, backend.RefreshCalls);
        Assert.Equal(0, backend.ListDirectoryCalls);
        Assert.Single(backend.OpenRequests);
    }

    [Fact]
    public async Task RefreshStatusFollowsViewRevisionsEvenWhenNoRowsChanged()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"));
        var pane = workspace.Primary;
        var listing = pane.Listing!;
        var start = listing.Revision;
        var selection = workspace.CaptureSelectionSource(PaneId.Primary);
        var failed = new ListingViewDelta
        {
            ViewId = listing.ViewId, Total = 1, BaseRevision = start, Revision = start + 1, RefreshError = "offline",
        };
        backend.Raise(failed);
        Assert.Equal("offline", pane.RefreshError);
        Assert.Equal(["a.txt"], Names(workspace));
        Assert.Throws<IOException>(selection.EnsureCurrent);
        Assert.Throws<IOException>(() => workspace.CaptureSelectionSource(PaneId.Primary));
        backend.Raise(new ListingViewDelta
        {
            ViewId = listing.ViewId, Total = 1, BaseRevision = start + 1, Revision = start + 2,
        });
        backend.Raise(failed);
        Assert.Null(pane.RefreshError);
        Assert.Equal(1, workspace.CaptureSelectionSource(PaneId.Primary).Count);
        Assert.Single(backend.OpenRequests);
        Assert.False(listing.NeedsReload);
    }

    [Fact]
    public async Task Refresh_WhenTheViewIsGone_OpensItAgain()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"));
        backend.Folders[Work].Add(File("b.txt"));
        backend.RefreshFailure = "Listing view is not open";

        await workspace.RefreshAsync(PaneId.Primary);
        await SettledAsync(workspace);

        Assert.Equal(["a.txt", "b.txt"], Names(workspace));
        Assert.NotNull(workspace.Primary.Listing);
        // Opened again with a fresh enumeration.
        Assert.True(backend.OpenRequests[^1].Reload);
        Assert.Equal(0, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task AChangeReportedWhileANavigationIsPublishing_IsAppliedByThePublish()
    {
        var backend = new FakeListingViewBackend { OpenGate = new TaskCompletionSource() };
        backend.AddFolder(Work, File("a.txt"));
        var workspace = new ExplorerWorkspace(backend);
        var navigation = workspace.NavigatePaneAsync(PaneId.Primary, Work);
        await UntilAsync(() => backend.OpenRequests.Count == 1, "the open request");

        // The service will answer the open at revision 1; this change takes the view to revision 2 before the
        // pane has published the page.
        var early = new ListingViewDelta
        {
            ViewId = workspace.Primary.ListingViewId,
            BaseRevision = 1,
            Revision = 2,
            Total = 2,
            Changes = [new ListingViewChange { Kind = ListingViewChange.Insert, Index = 1, Entry = File("b.txt") }],
        };
        backend.Raise(early);
        backend.OpenGate.SetResult();
        await navigation;
        await SettledAsync(workspace);

        Assert.Equal(["a.txt", "b.txt"], Names(workspace));
        Assert.Equal(2ul, workspace.Primary.Listing!.Revision);
    }

    [Fact]
    public async Task AReSortTheServiceRefuses_FallsBackToListingTheFolderWhole()
    {
        var (workspace, backend) = await OpenAsync(File("b.txt", 1), File("a.txt", 2));
        // The service lost the view (it restarted): a re-sort of "the view shown" has nothing to work on.
        await backend.CloseListingViewAsync(workspace.Primary.ListingViewId);

        workspace.SetSort("size");

        await UntilAsync(() => workspace.Primary.Listing is null && backend.ListDirectoryCalls > 0, "the fallback listing");
        await SettledAsync(workspace);
        Assert.Equal(["b.txt", "a.txt"], Names(workspace));
        Assert.True(workspace.Primary.ListingViewUnavailable);

        // The next navigation tries the view again.
        await workspace.NavigatePaneAsync(PaneId.Primary, Work);
        await SettledAsync(workspace);
        Assert.NotNull(workspace.Primary.Listing);
        Assert.Equal(["b.txt", "a.txt"], Names(workspace));
    }

    /// <summary>
    /// A re-sort of the second pane fails after the pane was hidden. The fallback is the second pane's: taken
    /// by the pane's name, which stands for the first pane while only one is shown, it dropped the first pane's
    /// view and listed the first pane's folder instead. The hidden pane is listed when it is shown again.
    /// </summary>
    [Fact]
    public async Task AFailedReSortOfTheHiddenSecondPane_LeavesTheFirstPaneAlone()
    {
        var (workspace, backend) = await OpenAsync(File("b.txt", 1), File("a.txt", 2));
        await workspace.ToggleDualPaneAsync();
        await UntilAsync(
            () => workspace.Secondary is { Listing: not null, ListingInProgress: false, IsNavigating: false },
            "the second pane's view");
        // The service lost the second pane's view; its re-sort is held until the pane is hidden.
        await backend.CloseListingViewAsync(workspace.Secondary.ListingViewId);
        backend.OpenGate = new TaskCompletionSource();
        workspace.SetSort(PaneId.Secondary, "size");
        await workspace.ToggleDualPaneAsync();
        await SettledAsync(workspace);
        var shown = workspace.Primary.Listing;
        Assert.NotNull(shown);
        var listedWhole = backend.ListDirectoryCalls;

        backend.OpenGate.SetResult();
        backend.OpenGate = null;
        await UntilAsync(() => workspace.Secondary.Listing is null, "the second pane's view to be dropped");
        await Task.Delay(50);

        Assert.False(workspace.Primary.ListingViewUnavailable);
        Assert.NotNull(workspace.Primary.Listing);
        Assert.Equal(listedWhole, backend.ListDirectoryCalls);

        // Shown again, the second pane is listed anew and does not show the rows it was left with.
        await workspace.ToggleDualPaneAsync();
        await UntilAsync(
            () => backend.ListDirectoryCalls > listedWhole && !workspace.Secondary.IsNavigating,
            "the second pane to be listed when shown");
        Assert.Equal(["b.txt", "a.txt"], workspace.Secondary.Entries.Select(entry => entry.Name));
    }

    [Fact]
    public async Task AfterTheServiceIsBack_ARefreshOpensTheViewAgain()
    {
        var (workspace, backend) = await OpenAsync(File("b.txt", 1), File("a.txt", 2));
        await backend.CloseListingViewAsync(workspace.Primary.ListingViewId);
        workspace.SetSort("size");
        await UntilAsync(() => workspace.Primary.Listing is null && backend.ListDirectoryCalls > 0, "the fallback listing");
        await SettledAsync(workspace);

        // A refresh alone keeps listing the folder whole: the view just failed.
        await workspace.RefreshAsync(PaneId.Primary);
        await SettledAsync(workspace);
        Assert.Null(workspace.Primary.Listing);

        // The reconnect says the service is back; the refresh that follows it uses the view again.
        workspace.RestoreListingViews();
        await workspace.RefreshAsync(PaneId.Primary);
        await SettledAsync(workspace);
        Assert.NotNull(workspace.Primary.Listing);
        Assert.False(workspace.Primary.ListingViewUnavailable);
        Assert.Equal(["b.txt", "a.txt"], Names(workspace));
    }

    [Fact]
    public async Task NavigatingAway_StopsFollowingTheOldFoldersView()
    {
        var (workspace, backend) = await OpenAsync(File("a.txt"));
        backend.AddFolder(@"C:\other", FakeListingViewBackend.Entry(@"C:\other", "x.txt"));
        var stale = new ListingViewDelta
        {
            ViewId = workspace.Primary.ListingViewId,
            BaseRevision = workspace.Primary.Listing!.Revision,
            Revision = workspace.Primary.Listing.Revision + 100,
            Total = 2,
            Changes = [new ListingViewChange { Kind = ListingViewChange.Insert, Index = 0, Entry = File("ghost.txt") }],
        };

        await workspace.NavigatePaneAsync(PaneId.Primary, @"C:\other");
        await SettledAsync(workspace);
        backend.Raise(stale);

        // The delta named a revision the new view never had: the rows are read again, and ghost.txt is not in them.
        await UntilAsync(() => workspace.Primary.Listing is { NeedsReload: false }, "the reload");
        Assert.Equal(["x.txt"], Names(workspace));
    }

    [Fact]
    public async Task ABackendWithoutViews_StillListsAndSortsTheFolderItself()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);

        await workspace.NavigatePaneAsync(PaneId.Primary, @"C:\Users\test");

        Assert.Null(workspace.Primary.Listing);
        Assert.Equal(["Desktop", "notes.txt"], Names(workspace));
        Assert.True(backend.ListDirectoryCalls > 0);
    }

    [Fact]
    public void Apply_ChangesPastTheRowsHeldOnlyMoveTheTotal()
    {
        FileEntry[] held = [File("a.txt"), File("b.txt")];
        var delta = new ListingViewDelta
        {
            Changes =
            [
                new ListingViewChange { Kind = ListingViewChange.Remove, Index = 7 },
                new ListingViewChange { Kind = ListingViewChange.Insert, Index = 9, Entry = File("z.txt") },
                new ListingViewChange { Kind = ListingViewChange.Update, Index = 5, Entry = File("y.txt") },
                // The row right after the rows held is the next row of the view.
                new ListingViewChange { Kind = ListingViewChange.Insert, Index = 2, Entry = File("c.txt") },
                new ListingViewChange { Kind = ListingViewChange.Update, Index = 0, Entry = File("a.txt", size: 9) },
            ],
        };

        var rows = PaneListing.Apply(held, delta);

        Assert.Equal(["a.txt", "b.txt", "c.txt"], rows.Select(entry => entry.Name));
        Assert.Equal(9ul, rows[0].Size);
        Assert.Equal(2, held.Length);
    }

    [Fact]
    public void Apply_ARowThatOnlyMovedKeepsItsSelection()
    {
        FileEntry[] held = [File("a.txt"), File("b.txt"), File("c.txt")];
        var moved = new ListingViewDelta
        {
            Changes =
            [
                new ListingViewChange { Kind = ListingViewChange.Remove, Index = 0 },
                new ListingViewChange { Kind = ListingViewChange.Insert, Index = 2, Entry = File("a.txt", size: 500) },
            ],
        };
        var removed = new ListingViewDelta { Changes = [new ListingViewChange { Kind = ListingViewChange.Remove, Index = 0 }] };

        var rows = PaneListing.Apply(held, moved, Work + @"\a.txt", out var lostAfterMove);
        _ = PaneListing.Apply(held, removed, Work + @"\a.txt", out var lostAfterRemove);

        Assert.Equal(["b.txt", "c.txt", "a.txt"], rows.Select(entry => entry.Name));
        Assert.False(lostAfterMove);
        Assert.True(lostAfterRemove);
    }

    [Theory]
    [InlineData("name", false, true)]
    [InlineData("Modified", false, true)]
    [InlineData("date", true, true)]
    [InlineData("extension", true, true)]
    [InlineData("type", false, true)]
    [InlineData("size", false, true)]
    [InlineData("created", false, true)]
    [InlineData("Accessed", true, true)]
    [InlineData("attributes", false, true)]
    // Folder sizes are measured by the pane, so the size order is the pane's too.
    [InlineData("size", true, false)]
    [InlineData("items", false, false)]
    [InlineData("path", false, false)]
    [InlineData("decoration", false, false)]
    public void IsServiceSortColumn_NamesTheColumnsTheServiceOrders(string column, bool folderSizesShown, bool expected)
    {
        Assert.Equal(expected, PaneListing.IsServiceSortColumn(column, folderSizesShown));
    }

    [Fact]
    public void SameViewAs_ComparesTheOrderAndFilterNotThePageOrTheReload()
    {
        var request = new ListingViewRequest { ViewId = "v", Path = Work, SortBy = "name", Filter = " txt " };

        Assert.True(request.SameViewAs(new ListingViewRequest { ViewId = "other", Path = @"C:\x", SortBy = "NAME", Filter = "txt", PageSize = 9, Reload = true }));
        Assert.False(request.SameViewAs(new ListingViewRequest { ViewId = "v", Path = Work, SortBy = "name", Filter = "TXT" }));
        Assert.False(request.SameViewAs(new ListingViewRequest { ViewId = "v", Path = Work, SortBy = "name", Filter = "txt", IncludeHidden = false }));
        Assert.False(request.SameViewAs(new ListingViewRequest { ViewId = "v", Path = Work, SortBy = "name", Filter = "txt", FoldersFirst = false }));
        Assert.False(request.SameViewAs(null));
    }
}
