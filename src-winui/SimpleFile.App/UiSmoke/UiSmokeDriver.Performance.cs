#if DEBUG
using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokePagedFilterAsync(ExplorerWorkspace workspace, ListView list, int total, List<object> results)
    {
        var samples = new List<double>();
        foreach (var (filter, count, first) in new (string, int, string)[]
        {
            ("row-0?????.txt;!row-09????.txt", 90_000, "row-000000.txt"),
            ("ROW-08????.txt", 10_000, "row-080000.txt"),
            ("row-08????.txt;!row-080*;size:<1KiB", 9_000, "row-081000.txt"),
            ("kind:folder", 0, ""),
            ("row-09999?.txt;!row-099990.*", 9, "row-099991.txt"),
            ("", total, "row-000000.txt"),
        })
        {
            var watch = Stopwatch.StartNew();
            workspace.SetFilterQuery(PaneId.Primary, filter);
            await SmokeWaitWithinAsync(() => Task.FromResult(list.Items.Count == count &&
                    (count == 0 || _panes.PrimaryFiles.FirstOrDefault()?.Name == first)),
                TimeSpan.FromSeconds(12), () => $"Filter '{filter}' expected {count} rows beginning with {first}. " +
                    $"Received {list.Items.Count} beginning with {_panes.PrimaryFiles.FirstOrDefault()?.Name}.");
            samples.Add(watch.Elapsed.TotalMilliseconds);
            SmokeAssert(_panes.PrimaryFiles.Count <= 2048, $"Filter '{filter}' retained {_panes.PrimaryFiles.Count} of {count} rows.");
        }
        results.Add(new { scenario = "paged-filters", total, changes = samples.Count, samples });
    }

    // All timing is taken from the live host, including the UI dispatcher. The row check
    // ignores outgoing and placeholder rows. No mouse or keyboard injection is needed.
    private async Task SmokePerformanceAsync(string root, string folder, List<object> results, Func<string, Task> checkpoint)
    {
        var workspace = _session.Workspace!;
        var populatedPeer = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_POPULATED_PEER") == "1";
        var between = Path.Combine(root, populatedPeer ? "alternate" : "empty");
        var openingView = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WARM_VIEW") == "details" ? "details" : "list";
        workspace.SetFileListView(PaneId.Primary, openingView);
        var openingList = openingView == "details" ? _panes.PrimaryDetailsFileList.MarqueeList : _panes.PrimaryFileList;
        var total = int.Parse(Path.GetFileName(folder));
        using var host = Process.GetCurrentProcess();
        var readyMs = (DateTime.Now - host.StartTime).TotalMilliseconds;
        results.Add(new { scenario = "start-to-smoke", readyMs });
        var returns = new List<double>();
        var complete = new List<double>();
        var visits = int.TryParse(Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WARM_VISITS"), out var requested)
            ? Math.Clamp(requested, 5, 100) : 5;
        for (var run = 0; run <= visits; run++)
        {
            if (run != 0)
            {
                await workspace.NavigatePaneAsync(PaneId.Primary, between);
                await SmokeWaitAsync(() => !populatedPeer ? openingList.Items.Count == 0
                    : openingList.Items.Count == total && openingList.ContainerFromIndex(0) is ListViewItem
                        { ActualHeight: > 0, Content: FileRow { IsPending: false } top }
                        && SmokeIsUnder(top.Path, between) && top.Name.StartsWith("other-", StringComparison.Ordinal),
                    "showing the intervening folder");
                await Task.Delay(100);
            }
            var pauseAtStart = GC.GetTotalPauseDuration();
            var allocationsAtStart = GC.GetTotalAllocatedBytes();
            var collections = GC.CollectionCount(2);
            var rowViews = FileRowView.Created;
            var foreground = GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(_window);
            var timer = Stopwatch.StartNew();
            double? first = null, pauseBeforeFirst = null;
            var stages = new System.Collections.Concurrent.ConcurrentQueue<object>();
            double PauseMs() => (GC.GetTotalPauseDuration() - pauseAtStart).TotalMilliseconds;
            workspace.Navigator.Timing = name => stages.Enqueue(new { name, ms = timer.Elapsed.TotalMilliseconds, pauseMs = PauseMs(),
                allocated = GC.GetTotalAllocatedBytes() - allocationsAtStart });
            double? ready = null;
            void Paint(object? sender, object args)
            {
                if (openingList.ContainerFromIndex(0) is not ListViewItem { ActualHeight: > 0,
                    Content: FileRow { IsPending: false } row } || !SmokeIsUnder(row.Path, folder)) return;
                first ??= timer.Elapsed.TotalMilliseconds;
                pauseBeforeFirst ??= PauseMs();
                if (openingList.Items.Count == total && !workspace.Primary.IsNavigating)
                    ready ??= timer.Elapsed.TotalMilliseconds;
            }

            openingList.LayoutUpdated += Paint;
            try
            {
                await workspace.NavigatePaneAsync(PaneId.Primary, folder);
                var serviceMs = timer.Elapsed.TotalMilliseconds;
                await SmokeWaitAsync(() => ready != null, "first visible row of a complete listing");
                if (openingList.ContainerFromIndex(0) is not ListViewItem visible
                    || _panes.FindDescendant<FileRowView>(visible) is not { Row: { } bound } view
                    || !ReferenceEquals(bound, visible.Content)
                    || !SmokeDescendants<TextBlock>(view).Any(text => text.Text == bound.Name))
                    throw new InvalidOperationException("The first container displays a stale file.");
                var allocated = GC.GetTotalAllocatedBytes() - allocationsAtStart;
                var pauseMs = PauseMs();
                host.Refresh();
                results.Add(new { scenario = "measured-open", run, first, serviceMs, ready, total, foreground,
                    resident = _panes.PrimaryFiles.Count, stages = stages.ToArray(),
                    allocated, pauseBeforeFirst, pauseMs, managedBytes = GC.GetTotalMemory(false),
                    privateBytes = host.PrivateMemorySize64,
                    fullCollections = GC.CollectionCount(2) - collections, rowViews = FileRowView.Created - rowViews });
                if (run > 0) { returns.Add(first!.Value); complete.Add(ready!.Value); }
            }
            finally
            {
                workspace.Navigator.Timing = null;
                openingList.LayoutUpdated -= Paint;
            }
            await checkpoint($"{openingView}-open-{run}");
            await Task.Delay(250);
        }
        returns.Sort();
        complete.Sort();
        static double Median(List<double> samples) => (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
        double Percentile(int percentile) => returns[(visits * percentile + 99) / 100 - 1];
        results.Add(new { scenario = "warm-median", first = Median(returns), ready = Median(complete),
            visits, view = openingView, populatedPeer, p95 = Percentile(95), p99 = Percentile(99), maximum = returns[^1] });
        if (int.TryParse(Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_STRESS_SWITCHES"), out var switches)
            && switches > 0)
        {
            await StressFolderChangesAsync(folder, between, total, openingList, openingView, switches, results, checkpoint);
        }
        await checkpoint("paged-filters");
        await SmokePagedFilterAsync(workspace, openingList, total, results);
        if (openingView != "list")
        {
            workspace.SetFileListView(PaneId.Primary, "list");
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => _panes.PrimaryFileList.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 },
                "list before scroll");
        }
        // Rendering can be capped by the desktop when an application is
        // occluded. Record its idle cadence beside the scrolling samples.
        await MeasureCadenceAsync();
        await MeasureScrollAsync("list", _panes.PrimaryFileList);
        await MeasureLayoutAsync("list", _panes.PrimaryFileList);
        await checkpoint("list-scroll");
        workspace.SetFileListView(PaneId.Primary, "details");
        _session.SyncFromWorkspace();
        var details = await SmokeDetailsListAsync(_panes.PrimaryDetailsFileList);
        await MeasureScrollAsync("details", details);
        await MeasureLayoutAsync("details", details);
        await checkpoint("details-scroll");
        SmokeAssert(_panes.PrimaryFiles.Count <= 2048, "Viewport paging was lost while scrolling.");
        await CheckRangesAsync("details", details, 40_123);
        workspace.SetFileListView(PaneId.Primary, "list");
        _session.SyncFromWorkspace();
        await Task.Delay(300);
        await CheckRangesAsync("list", _panes.PrimaryFileList, 72_234);
        await checkpoint("selected-range");
        var seek = Stopwatch.StartNew();
        var nearest = await workspace.LocateRowAsync(PaneId.Primary, "ROW-088", prefix: true);
        var matched = seek.Elapsed.TotalMilliseconds;
        SmokeAssert(Path.GetFileName(nearest) == "row-088000.txt", "Prefix lookup missed a distant item.");
        var target = Path.Combine(folder, "row-052678.txt");
        seek.Restart();
        await _selection.RevealListedPathAsync(workspace, PaneId.Primary, target);
        await SmokeWaitAsync(() => _selection.SelectedPaths is [var selected] && selected == target
            && _panes.PrimaryFileList.ContainerFromIndex(52_678) is ListViewItem { ActualHeight: > 0 }, "revealing an indexed file");
        SmokeAssert(_panes.PrimaryFiles.Count <= 2048 && _panes.PrimaryFileList.Items.Count == total
            && string.IsNullOrEmpty(workspace.FilterQuery), "Revealing an item changed or materialized the view.");
        results.Add(new { scenario = "locate", prefixMs = matched, revealMs = seek.Elapsed.TotalMilliseconds, resident = _panes.PrimaryFiles.Count });
        await checkpoint("locate-row");

        await checkpoint("watched-row");
        await SmokeWaitAsync(() => string.Equals(_session.WatchedPath, folder, StringComparison.OrdinalIgnoreCase), "the large folder watch");
        var rowsBefore = ((VirtualFileRows)_panes.PrimaryFileList.ItemsSource).Identity;
        var metadata = Stopwatch.StartNew();
        await File.WriteAllBytesAsync(target, new byte[2431]);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Any(row => row.Path == target && row.Size == 2431), "live metadata in the distant page");
        await Task.Delay(150);
        SmokeAssert(ReferenceEquals(rowsBefore, (_panes.PrimaryFileList.ItemsSource as VirtualFileRows)?.Identity)
            && _panes.PrimaryFileList.ContainerFromIndex(52_678) is ListViewItem { ActualHeight: > 0, Content: FileRow { Size: 2431 } }
            && _selection.SelectedPaths is [var stillSelected] && stillSelected == target,
            $"An in-place file change moved the viewport or selection. Same view {ReferenceEquals(rowsBefore, (_panes.PrimaryFileList.ItemsSource as VirtualFileRows)?.Identity)}, " +
            $"selected {_selection.SelectedPaths?.Length}, visible {_panes.PrimaryFileList.ContainerFromIndex(52_678) is ListViewItem}.");
        results.Add(new { scenario = "watched-row", index = 52_678, size = 2431, settledMs = metadata.Elapsed.TotalMilliseconds });

        async Task CheckRangesAsync(string view, ListView list, int start)
        {
            const int length = 6_385;
            list.SelectedItems.Clear();
            list.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, length));
            SmokeAssert(_selection.SelectedPaths == null || _selection.SelectedPaths.Length == length,
                $"A command received a partial selection in {view}.");
            await SmokeWaitWithinAsync(() => Task.FromResult(_selection.SelectedPaths?.Length == length), TimeSpan.FromSeconds(10),
                () => $"Only {_selection.SelectedPaths?.Length} of {length} rows were available in {view}.");
            var full = Enumerable.Range(start, length).Select(i => ((FileRow)list.Items[i]).Path).ToHashSet();
            SmokeAssert(full.Count == length && full.SetEquals(_selection.SelectedPaths!), "The selected rows had gaps or duplicates.");
            var pinned = _panes.PrimaryFiles.Count;
            var scroll = SmokeDescendants<ScrollViewer>(list).First();
            var distant = view == "list" ? 0.15 : 0.93;
            scroll.ChangeView(null, scroll.ScrollableHeight * distant, null, true);
            await SmokeWaitAsync(() => workspace.WindowFor(PaneId.Primary)!.Indices.Any(i => Math.Abs(i - total * distant) < 2000), "unrelated rows");
            await Task.Delay(250);
            var selected = _selection.SelectedPaths ?? [];
            SmokeAssert(selected.Length == length && full.SetEquals(selected),
                $"Scrolling changed the selection in {view}, expected {length}, selected {selected.Length}, list {list.SelectedItems.Count}, " +
                $"loaded {_panes.PrimaryFiles.Count}, held {_panes.PrimaryFiles.Count(r => full.Contains(r.Path))}, selected ranges " +
                string.Join(", ", list.SelectedRanges.Take(5).Select(r => $"{r.FirstIndex}..{r.LastIndex}")));
            foreach (var descending in new[] { true, false })
            {
                var oldView = ((VirtualFileRows)list.ItemsSource).Identity;
                bool NewView() => list.ItemsSource is VirtualFileRows rows && !ReferenceEquals(oldView, rows.Identity)
                    && ReferenceEquals(rows.Identity, workspace.WindowFor(PaneId.Primary)?.Identity);
                var changed = Stopwatch.StartNew();
                workspace.SetSort(PaneId.Primary, "name");
                await SmokeWaitWithinAsync(() => Task.FromResult(NewView()
                    && !_panes.IsLoadingRange(PaneId.Primary) && _selection.SelectedPaths?.Length == length), TimeSpan.FromSeconds(12),
                    () => $"Sorting {view} left {_selection.SelectedPaths?.Length ?? 0} rows selected, {list.SelectedItems.Count} in the control, "
                        + $"new view {NewView()}, reading {_panes.IsLoadingRange(PaneId.Primary)}.");
                SmokeAssert(full.SetEquals(_selection.SelectedPaths!), $"Sorting {view} selected different files.");
                SmokeAssert(list.SelectedRanges.Count == 1 && list.SelectedRanges[0].FirstIndex ==
                    (descending ? total - start - length : start), "Selection indices did not reflect the new order.");
                results.Add(new { scenario = "sort-selection", view, descending, length, ms = changed.Elapsed.TotalMilliseconds });
            }
            list.SelectedItems.Clear();
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count <= 2048, "unpinning the selection");
            results.Add(new { scenario = "offscreen-selection", view, start, length, pinned, resident = _panes.PrimaryFiles.Count });
        }

        var names = new FileNameCatalog(Path.Combine(root, "state", "name-test.db"));
        var item = _panes.PrimaryFiles.First().Name;
        var query = Stopwatch.StartNew();
        var found = await Task.Run(() => names.Find(item));
        if (!found.Items.Any(result => result.Name == item))
        {
            await Task.Run(() => names.Refresh(folder));
            query.Restart();
            found = await Task.Run(() => names.Find(item));
        }
        SmokeAssert(found.Items.Any(result => result.Name == item), "No match in the name catalog.");
        results.Add(new { scenario = "lookup", ms = query.Elapsed.TotalMilliseconds });

        await checkpoint("paged-quick-look");
        await VerifyQuickLookAsync(52_678, total, Path.Combine(folder, "row-052679.txt"));

        await checkpoint("live-search");
        var live = new SimpleFile.Ipc.SearchOptions
        {
            Query = "row-", SearchPath = folder, MaxResults = 50_000, SearchId = Guid.NewGuid().ToString("N"),
        };
        var streamed = new HashSet<string>(StringComparer.Ordinal);
        var batches = 0;
        var elapsed = Stopwatch.StartNew();
        var resultsByName = await workspace.FileOps!.SearchAsync(live, batch =>
        {
            batches++;
            foreach (var hit in batch) streamed.Add(hit.Path);
        });
        var duration = elapsed.Elapsed.TotalMilliseconds;
        SmokeAssert(live.Coverage is { Count: 50_000, Limited: true, Unreadable: 0 } && batches > 700
            && resultsByName.Length == 50_000 && streamed.Count == 50_000
            && streamed.SetEquals(resultsByName.Select(row => row.Path))
            && resultsByName.Select(row => row.Name).SequenceEqual(resultsByName.Select(row => row.Name).Order(StringComparer.Ordinal)),
            $"Search lost hits or returned them out of order. Received {streamed.Count} streamed, {resultsByName.Length} final.");
        results.Add(new { scenario = "live-search", batches, count = streamed.Count, ms = duration });

        await checkpoint("live-search-rows");
        var scope = _searchUi.Search!.IsPathIndexedCheck;
        var provider = _searchUi.Search.IndexSearch;
        try
        {
            _searchUi.Search.IsPathIndexedCheck = _ => false;
            var active = Stopwatch.StartNew();
            var allocation = GC.GetTotalAllocatedBytes();
            await _searchUi.Search.StartSmartFolderAsync(live, PaneId.Primary, _session.DispatchToUi);
            var done = active.Elapsed.TotalMilliseconds;
            await Task.Delay(240);
            SmokeAssert(_searchUi.Search.ResultCount == 50_000 && _panes.PrimaryFileList.Items.Count == _searchUi.Search.ResultCount
                && _panes.PrimaryDetailsFileList.ItemCount == _searchUi.Search.ResultCount,
                $"Search rows after {done:N1} ms. Model {_searchUi.Search.ResultCount}, list {_panes.PrimaryFileList.Items.Count}, " +
                $"details {_panes.PrimaryDetailsFileList.ItemCount}, resident {_panes.PrimaryFiles.Count}, {_searchUi.Search.StatusText}.");
            var final = _searchUi.Search.Results[^1].Path;
            _panes.PrimaryFileList.ScrollIntoView(_panes.PrimaryFileList.Items[^1]);
            await SmokeWaitAsync(() => _panes.PrimaryFileList.ContainerFromIndex(49_999) is ListViewItem { Content: FileRow row }
                && row.Path == final, "last live search result");
            _panes.PrimaryFileList.SelectedIndex = 49_999;
            SmokeAssert(_selection.SelectedPaths is [var path] && path == final, "Selection did not match the last search result.");
            SmokeAssert(_panes.PrimaryFiles.Count <= VirtualSearchRows.SampleSize && _panes.PrimaryFileList.ItemsSource is VirtualSearchRows,
                "The search created display rows for every hit.");
            results.Add(new { scenario = "live-search-rows", count = _panes.PrimaryFileList.Items.Count,
                resident = _panes.PrimaryFiles.Count, ms = done, allocated = GC.GetTotalAllocatedBytes() - allocation });

            await checkpoint("search-selection");
            workspace.SetFileListView(PaneId.Primary, "details");
            _session.SyncFromWorkspace();
            var resultDetails = await SmokeDetailsListAsync(_panes.PrimaryDetailsFileList);
            await SmokeWaitAsync(() => _selection.SelectedPaths is [var selected] && selected == final
                && resultDetails.ContainerFromIndex(49_999) is ListViewItem { ActualHeight: > 0 }, "selected search result in Details");
            resultDetails.SelectedItems.Clear();
            resultDetails.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(44_000, 640));
            var expected = _searchUi.Search.Results.Skip(44_000).Take(640).Select(hit => hit.Path).ToHashSet(StringComparer.Ordinal);
            SmokeAssert(_selection.SelectedPaths is { Length: 640 } many && expected.SetEquals(many),
                "Details range selection used folder indexes instead of search hits.");
            var step = _searchUi.Search.Results[48_765].Path;
            workspace.SelectPath(step, PaneId.Primary);
            _selection.SelectRow(PaneId.Primary, step, replaceSelection: true);
            await SmokeWaitAsync(() => _selection.SelectedPaths is [var selected] && selected == step
                && resultDetails.ContainerFromIndex(48_765) is ListViewItem { ActualHeight: > 0 }, "selecting a distant result by path");
            results.Add(new { scenario = "search-selection", size = expected.Count, index = 48_765 });
            await checkpoint("search-quick-look");
            await VerifyQuickLookAsync(48_765, 50_000, _searchUi.Search.Results[48_766].Path);

            await checkpoint("search-order");
            _searchUi.Search.IsPathIndexedCheck = _ => true;
            foreach (var view in new[] { "details", "list" })
            {
                workspace.SetFileListView(PaneId.Primary, view);
                _session.SyncFromWorkspace();
                var currentList = view == "details" ? resultDetails : _panes.PrimaryFileList;
                foreach (var size in new[] { 4_000, 64 })
                {
                    // The provider returns the same rows in a different final order.
                    // Finish after the selection rather than relying on a timing race.
                    var sample = resultsByName.Take(size).ToArray();
                    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _searchUi.Search.IndexSearch = async (_, batch, _, token) =>
                    {
                        batch!(sample);
                        await finish.Task.WaitAsync(token);
                        return sample.Reverse().ToArray();
                    };
                    var run = _searchUi.Search.StartSmartFolderAsync(live, PaneId.Primary, _session.DispatchToUi);
                    var chosen = sample.Skip(size - 10).Take(4).Select(hit => hit.Path).ToHashSet(StringComparer.Ordinal);
                    try
                    {
                        await SmokeWaitAsync(() => currentList.Items.Count == size && _searchUi.Search.UseIndex, $"first {size} rows in {view}");
                        currentList.SelectedItems.Clear();
                        currentList.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(size - 10, 4));
                        SmokeAssert(_selection.SelectedPaths is { Length: 4 } before && chosen.SetEquals(before), $"Selecting {size} in {view}");
                    }
                    finally { finish.TrySetResult(); }
                    await run;
                    _session.SyncFromWorkspace();
                    SmokeAssert(currentList.Items[0] is FileRow first && first.Path == sample[^1].Path
                        && _selection.SelectedPaths is { Length: 4 } after && chosen.SetEquals(after),
                        $"Reordering {size} results in {view} changed the selection, selected {_selection.SelectedPaths?.Length}.");
                    if (size == 4_000)
                    {
                        var focus = currentList.Items.IndexOf(_selection.ActiveSelectedRow!);
                        SmokeAssert(focus >= 0 && focus < size - 1, "The active search selection has no displayed row.");
                        await VerifyQuickLookAsync(focus, size, ((FileRow)currentList.Items[focus + 1]).Path, chosen);
                    }
                    results.Add(new { scenario = "search-order", size, view });
                }
            }
        }
        finally
        {
            _searchUi.Search.IsPathIndexedCheck = scope;
            _searchUi.Search.IndexSearch = provider;
            await _navigation.ReturnToFolderAsync(PaneId.Primary);
        }
        await SmokeWaitAsync(() => _panes.PrimaryFileList.Items.Count == total && !_searchUi.Search.IsActive,
            "restoring the paged folder after live search");

        await checkpoint("flat-view-100k");
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        var full = Stopwatch.StartNew();
        await _searchUi.Search.StartFlatViewAsync(PaneId.Primary, _session.DispatchToUi);
        SmokeAssert(_searchUi.Search.ResultCount == total && _searchUi.Search.Results.All(hit => !hit.IsDir)
            && _searchUi.Search.CoverageNote == "" && _panes.PrimaryFileList.Items.Count == total && _panes.PrimaryFiles.Count <= VirtualSearchRows.SampleSize,
            $"Flat view did not retain exactly {total} files. {_searchUi.Search.StatusText}");
        var cachedSlots = ((VirtualSearchRows)_panes.PrimaryFileList.ItemsSource).AllocatedSlots;
        SmokeAssert(cachedSlots < total / 2, $"The first layout reserved {cachedSlots} result slots.");
        results.Add(new { scenario = "flat-view-100k", files = total, resident = _panes.PrimaryFiles.Count, cachedSlots, ms = full.Elapsed.TotalMilliseconds });
        _searchUi.Search.ClearState();
        await checkpoint("container-reuse");
        await SmokeFolderContainersAsync(root, results);

        async Task VerifyQuickLookAsync(int index, int count, string next, HashSet<string>? preserve = null)
        {
            var showing = _preview.ShowQuickLookAsync();
            ContentDialog? dialog = null;
            string? Position() => dialog is null ? null : SmokeFindById<TextBlock>(dialog, "QuickLook.Position")?.Text;
            try
            {
                await SmokeRemoteWaitAsync(() => (dialog = SmokeOpenDialog(_window.Content.XamlRoot!)) is { IsLoaded: true }
                    && Position() == QuickLookText.Position(index, count),
                    () => $"Quick Look at {index + 1} of {count}, read {Position()}, selection {_selection.ActiveSelectedRow?.Name}");
                await SmokePressKeyAsync(SmokeDialogButton(dialog!, "CloseButton"), SmokeVkRight, "Quick Look next");
                await SmokeRemoteWaitAsync(() => Position() == QuickLookText.Position(index + 1, count)
                    && (preserve is null ? _selection.SelectedPaths is [var hit] && hit == next
                        : _selection.SelectedPaths is { } held && preserve.SetEquals(held)),
                    () => $"Quick Look moved to {Position()}, selection {_selection.ActiveSelectedRow?.Name}, wanted {next}");
                results.Add(new { scenario = "quick-look-step", index, count, kept = preserve?.Count ?? 0 });
            }
            finally
            {
                dialog?.Hide();
                await showing.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        async Task MeasureCadenceAsync()
        {
            var timer = Stopwatch.StartNew();
            var ticks = new List<double>(300);
            void Draw(object? sender, object args) => ticks.Add(timer.Elapsed.TotalMilliseconds);
            CompositionTarget.Rendering += Draw;
            try { await Task.Delay(1100); }
            finally { CompositionTarget.Rendering -= Draw; }
            SmokeAssert(ticks.Count > 1, "The display did not deliver rendering events.");
            var gaps = ticks.Zip(ticks.Skip(1), (a, b) => b - a).Order().ToArray();
            results.Add(new
            {
                scenario = "idle-cadence", fps = 1000.0 / gaps.Average(), frames = gaps.Length,
                foreground = GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(_window),
                median = gaps[gaps.Length / 2], p95 = gaps[(int)(gaps.Length * .95)], max = gaps.Last(),
            });
        }

        // Measure the CPU work for a real, changing viewport separately from
        // the compositor's delivery cadence. This includes XAML layout and
        // item realization. It cannot measure when the GPU presents a frame.
        async Task MeasureLayoutAsync(string view, ListView list)
        {
            var samples = new List<double>(240);
            var misses = 0;
            var notLeading = 0;
            var deferred = 0;
            var delayedContent = 0;
            var missedBounds = 0;
            var positions = new HashSet<int>();
            var pending = 0;
            const int start = 20_000;
            list.ScrollIntoView(list.Items[start], ScrollIntoViewAlignment.Leading);
            await SmokeWaitWithinAsync(() => Task.FromResult(list.ContainerFromIndex(start) is ListViewItem
                { ActualHeight: > 0, Content: FileRow { IsPending: false } }), TimeSpan.FromSeconds(5),
                () => $"{view} did not realize row {start}. Current position " +
                    $"{(list.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex}, index {list.Items.IndexOf(list.Items[start])}.");
            await Task.Delay(400);
            var timer = Stopwatch.StartNew();
            for (var step = 1; step <= 240; step++)
            {
                var index = start + step * 5;
                var began = Stopwatch.GetTimestamp();
                list.ScrollIntoView(list.Items[index], ScrollIntoViewAlignment.Leading);
                list.UpdateLayout();
                if (list.ItemsPanelRoot is not ItemsStackPanel panel)
                    throw new InvalidOperationException("Expected a vertically stacked list.");
                positions.Add(panel.FirstVisibleIndex);
                if (Math.Abs(panel.FirstVisibleIndex - index) > 1) notLeading++;
                if (index < panel.FirstVisibleIndex || index > panel.LastVisibleIndex) missedBounds++;
                if (list.ContainerFromIndex(index) is not ListViewItem container) misses++;
                else if (container.ActualHeight <= 0) deferred++;
                else if (container.Content is not FileRow row) delayedContent++;
                else if (row.IsPending) pending++;
                samples.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                await Task.Yield();
            }
            var wallMs = timer.Elapsed.TotalMilliseconds;
            var lastIndex = start + samples.Count * 5;
            await SmokeWaitWithinAsync(() => Task.FromResult(list.ContainerFromIndex(lastIndex) is ListViewItem
                { ActualHeight: > 0, Content: FileRow { IsPending: false } item }
                && item.Name == $"row-{lastIndex:D6}.txt"), TimeSpan.FromSeconds(3),
                () => $"{view} did not show the correct row at {lastIndex} after rapid paging.");
            samples.Sort();
            results.Add(new
            {
                scenario = "measured-layout", view, steps = samples.Count, wallMs, pending, misses, notLeading, missedBounds, deferred, delayedContent, positions = positions.Count,
                first = positions.Min(), last = positions.Max(),
                median = samples[samples.Count / 2], p95 = samples[(int)(samples.Count * .95)], max = samples.Last(),
                overBudget = samples.Count(t => t > 1000.0 / 60),
            });
            SmokeAssert(misses == 0, $"Layout missed {misses} of {samples.Count} {view} viewports.");
            SmokeAssert(positions.Count >= 220, $"Only {positions.Count} distinct positions in {view}.");
        }

        async Task MeasureScrollAsync(string view, ListView list)
        {
            await SmokeWaitAsync(() => list.Items.Count == total && list.ActualHeight > 0, view + " rendering");
            var scroll = SmokeDescendants<ScrollViewer>(list).First();
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(450);
            var startBytes = GC.GetTotalAllocatedBytes();
            var timing = Stopwatch.StartNew();
            var gaps = new List<double>(1200);
            var previous = 0.0;
            var waiting = 0;
            var bounds = (first: 0, last: 0);
            var frames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Draw(object? sender, object args)
            {
                var now = timing.Elapsed.TotalMilliseconds;
                if (previous != 0) gaps.Add(now - previous);
                previous = now;
                bounds = list.ItemsPanelRoot switch
                {
                    ItemsStackPanel stack => (stack.FirstVisibleIndex, stack.LastVisibleIndex),
                    ItemsWrapGrid grid => (grid.FirstVisibleIndex, grid.LastVisibleIndex),
                    _ => (-1, -1),
                };
                if (bounds.first < 0 || bounds.last >= list.Items.Count || list.Items[bounds.first] is FileRow { IsPending: true }
                    || list.Items[bounds.last] is FileRow { IsPending: true }) waiting++;
                // Cross multiple service page boundaries, at the same rate on every display.
                if (now < 4800) scroll.ChangeView(null, scroll.ViewportHeight * now * .018, null, true);
                else frames.TrySetResult();
            }
            CompositionTarget.Rendering += Draw;
            try { await frames.Task.WaitAsync(TimeSpan.FromSeconds(12)); }
            finally { CompositionTarget.Rendering -= Draw; }
            var allocated = GC.GetTotalAllocatedBytes() - startBytes;
            SmokeAssert(gaps.Count > 1 && bounds.first > 30, $"No scroll in {view} at {bounds}.");
            gaps.Sort();
            results.Add(new
            {
                scenario = "measured-scroll", view, fps = 1000.0 / gaps.Average(), frames = gaps.Count,
                foreground = GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(_window),
                median = gaps[gaps.Count / 2], p95 = gaps[(int)(gaps.Count * .95)], max = gaps.Last(),
                over33ms = gaps.Count(t => t > 33.34), waiting, finalRow = bounds.last, allocated, resident = _panes.PrimaryFiles.Count,
            });
        }
    }

    // Stress the transitions in both directions, including rapid switches while
    // WinUI is still unloading rows from the previous folder. The two listing
    // sizes are deliberately equal. Only a fresh binding can satisfy the check.
    private async Task StressFolderChangesAsync(string folder, string other, int total, ListView list, string view,
        int visits, List<object> results, Func<string, Task> checkpoint)
    {
        var started = Stopwatch.StartNew();
        int initial = FileRowView.Created;
        int checkedRows = 0;
        using var host = Process.GetCurrentProcess();
        var samples = new List<object>();
        void Sample(int visit)
        {
            host.Refresh();
            samples.Add(new
            {
                visit, created = FileRowView.Created - initial, pool = _panes.FileContainers.Sample(list),
                managedBytes = GC.GetTotalMemory(false), privateBytes = host.PrivateMemorySize64, handles = host.HandleCount,
            });
        }
        Sample(0);
        var delays = new[] { 100, 250, 1, 1, 16, 40, 80, 150 };
        var workspace = _session.Workspace!;
        var previousTiming = workspace.Navigator.Timing;
        var visit = 0;
        var phase = "start";
        var navigation = "";
        // A dispatcher failure can bypass the awaited smoke task and its final
        // report. Keep the hot path in memory and log only on failure.
        void OnFailure(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs error)
        {
            App.LogCrash($"Folder stress {view} switch={visit} phase={phase} navigation={navigation} " +
                $"elapsedMs={started.ElapsedMilliseconds} rows={checkedRows} created={FileRowView.Created - initial} " +
                $"lastSample={samples[^1]} message={error.Message}", null);
        }
        var app = Microsoft.UI.Xaml.Application.Current;
        app.UnhandledException += OnFailure;
        try
        {
            workspace.Navigator.Timing = name => navigation = name;
            for (; visit < visits; visit++) await CheckSwitchAsync(visit);
        }
        finally
        {
            app.UnhandledException -= OnFailure;
            workspace.Navigator.Timing = previousTiming;
        }
        if (visits % 2 == 1) await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        results.Add(new { scenario = "stress-switch", view, visits, checkedRows,
            created = FileRowView.Created - initial, seconds = started.Elapsed.TotalSeconds, samples });

        async Task CheckSwitchAsync(int i)
        {
            phase = "checkpoint";
            navigation = "";
            var path = i % 2 == 0 ? other : folder;
            if (i % 20 == 0) await checkpoint($"{view}-switch-{i}");
            phase = "navigate";
            await workspace.NavigatePaneAsync(PaneId.Primary, path);
            phase = "first-row";
            var prefix = i % 2 == 0 ? "other-" : "row-";
            await SmokeWaitAsync(() => list.Items.Count == total && list.ContainerFromIndex(0)
                is ListViewItem { ActualHeight: > 0, Content: FileRow { IsPending: false } first }
                && SmokeIsUnder(first.Path, path) && first.Name.StartsWith(prefix, StringComparison.Ordinal),
                $"showing folder switch {i} in {view}");
            phase = "layout";
            await Task.Delay(delays[i % delays.Length]);
            phase = "verify";
            var visible = DetailsFileListView.RealizedContainers(list).ToArray();
            SmokeAssert(visible.Length > 0, $"No visible rows after folder switch {i}.");
            foreach (var (index, item) in visible)
            {
                var row = (FileRow)list.Items[index];
                var control = _panes.FindDescendant<FileRowView>(item);
                SmokeAssert(SmokeIsUnder(row.Path, path) && row.Name.StartsWith(prefix, StringComparison.Ordinal)
                    && ReferenceEquals(item.Content, row) && ReferenceEquals(control?.Row, row)
                    && SmokeDescendants<TextBlock>(control!).Any(text => text.Text == row.Name),
                    $"An earlier file remained in {view} at index {index} after folder switch {i}.");
                checkedRows++;
            }
            if ((i + 1) % 100 == 0 || i + 1 == visits) Sample(i + 1);
        }
    }

    private async Task SmokeFolderContainersAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var first = Directory.CreateDirectory(Path.Combine(root, "Early")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "Late")).FullName;
        foreach (var folder in new[] { first, second })
            for (var i = 0; i < 120; i++)
                File.WriteAllText(Path.Combine(folder, $"{Path.GetFileName(folder)} {i:000}.txt"), folder);
        foreach (var view in new[] { "details", "list", "content", "tiles", "list" })
        {
            workspace.SetFileListView(PaneId.Primary, view);
            _session.SyncFromWorkspace();
            var list = view == "details" ? _panes.PrimaryDetailsFileList.MarqueeList : _panes.PrimaryFileList;
            var checkedRows = 0;
            var created = FileRowView.Created;
            for (var visit = 0; visit < 6; visit++)
            {
                var folder = visit % 2 == 0 ? first : second;
                await workspace.NavigatePaneAsync(PaneId.Primary, folder);
                await SmokeWaitAsync(() => list.Items.Count == 120
                    && list.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0, Content: FileRow top }
                    && SmokeIsUnder(top.Path, folder), $"opening {folder} in {view}");
                await Task.Delay(70);
                var displayed = DetailsFileListView.RealizedContainers(list).ToArray();
                SmokeAssert(displayed.Length > 0, $"No visible containers in {view}.");
                foreach (var (index, item) in displayed)
                {
                    var row = (FileRow)list.Items[index];
                    var presentation = _panes.FindDescendant<FileRowView>(item);
                    SmokeAssert(SmokeIsUnder(row.Path, folder) && ReferenceEquals(item.Content, row)
                        && ReferenceEquals(presentation?.Row, row)
                        && SmokeDescendants<TextBlock>(presentation!).Any(text => text.Text == row.Name)
                        && item.IsSelected == list.SelectedItems.Contains(row),
                        $"{view} container {index} retained an earlier file or selection in {folder}.");
                    checkedRows++;
                }
                SmokeAssert(list.SelectedItems.Cast<FileRow>().All(row => SmokeIsUnder(row.Path, folder)),
                    $"Selection escaped the current folder in {view}.");
                list.SelectedItems.Clear();
                list.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(1, 4));
            }
            results.Add(new { scenario = "container-reuse", view, checkedRows, created = FileRowView.Created - created });
        }
    }
}
#endif
