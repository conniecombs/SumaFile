#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Trust;
using Windows.Foundation;
using Windows.Graphics;

namespace SimpleFile.App;

// Runs against the real XAML host and Rust service. Excluded from release builds.
internal sealed partial class UiSmokeDriver(IWindowProbe probes)
{
    private readonly Window _window = probes.Owner;
    private readonly ISessionSmokeProbe _session = probes.Session;
    private readonly ILayoutSmokeProbe _layout = probes.Layout;
    private readonly IPanesSmokeProbe _panes = probes.Panes;
    private readonly INavigationSmokeProbe _navigation = probes.Navigation;
    private readonly ISelectionSmokeProbe _selection = probes.Selection;
    private readonly ICommandsSmokeProbe _commands = probes.Commands;
    private readonly IFilesSmokeProbe _files = probes.Files;
    private readonly ITransfersSmokeProbe _transfers = probes.Transfers;
    private readonly IPromptsSmokeProbe _prompts = probes.Prompts;
    private readonly IPluginsSmokeProbe _pluginUi = probes.Plugins;
    private readonly IPreviewSmokeProbe _preview = probes.Preview;
    private readonly ISearchSmokeProbe _searchUi = probes.Search;
    private readonly IToolsSmokeProbe _tools = probes.Tools;

    internal static string? UiSmokeRoot()
    {
        var root = Environment.GetEnvironmentVariable("SIMPLEFILE_UI_SMOKE_ROOT");
        return !string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, ".sumafile-ui-smoke"))
            ? Path.GetFullPath(root) : null;
    }

    internal async Task<bool> RunUiSmokeIfRequestedAsync()
    {
        var root = UiSmokeRoot();
        if (root is null) return false;
        // ConnectAsync marked ready just before this call: the smoke's record of it.
        var readyAt = DateTimeOffset.UtcNow;
        var results = new List<object>();
        string? failure = null;
        var gaps = new List<double>();
        var clock = Stopwatch.StartNew();
        var currentStage = "initializing";
        async Task CheckpointAsync(string stage)
        {
            currentStage = stage;
            var path = Path.Combine(root, "progress.json");
            await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(new
            {
                stage, elapsedMs = clock.Elapsed.TotalMilliseconds, results
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        var lastTick = clock.Elapsed.TotalMilliseconds;
        var lastStage = currentStage;
        var longestGap = (Ms: 0.0, Start: currentStage, End: currentStage);
        var heartbeat = _window.DispatcherQueue.CreateTimer();
        heartbeat.Interval = TimeSpan.FromMilliseconds(30);
        heartbeat.Tick += (_, _) =>
        {
            var now = clock.Elapsed.TotalMilliseconds;
            var gap = now - lastTick;
            gaps.Add(gap);
            if (gap > longestGap.Ms) longestGap = (gap, lastStage, currentStage);
            lastStage = currentStage;
            lastTick = now;
        };
        heartbeat.Start();
        // Every dialog that is open while the scenarios run is looked at: none may cut a control off.
        var dialogLooks = _window.DispatcherQueue.CreateTimer();
        dialogLooks.Interval = TimeSpan.FromMilliseconds(250);
        dialogLooks.Tick += (_, _) => SmokeLookAtOpenDialogs();
        dialogLooks.Start();
        try
        {
            var workspace = _session.Workspace!;
            var theme = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_THEME");
            if (theme is "light" or "dark")
            {
                workspace.Settings.Theme = theme;
                _layout.ApplyTheme(theme);
                var expected = theme == "light" ? ElementTheme.Light : ElementTheme.Dark;
                await SmokeWaitAsync(() => _layout.RootGrid.ActualTheme == expected, $"main window in {theme} theme");
                results.Add(new { scenario = "window-theme", theme });
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_MENU") == "1")
            {
                await CheckpointAsync("classic-menu");
                await SmokeClassicMenuAsync(results, root);
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_CONNECTION") is "ftp" or "sftp")
            {
                await CheckpointAsync("connection-pane");
                await SmokeConnectionPaneAsync(root, results, CheckpointAsync);
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WATCH") == "1")
            {
                await CheckpointAsync("offline-preview");
                await SmokeOfflinePreviewAsync(results, root);
                await CheckpointAsync("preview-cache-identity");
                await SmokePreviewCacheIdentityAsync(root, results);
                await CheckpointAsync("watch-replacements");
                await SmokeLiveFolderChangesAsync(results, root, replacements: 24);
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_MEMORY") == "1")
            {
                await CheckpointAsync("session-memory");
                await SmokeSessionMemoryAsync(root, results);
                await CheckpointAsync("space-map");
                await SmokeSpaceMapAsync(root, results);
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_HELP") == "1")
            {
                await CheckpointAsync("help");
                await SmokeHelpAsync(root, results);
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PROFESSIONAL") == "1")
            {
                await CheckpointAsync("workflows");
                await SmokeWorkflowsAsync(root, results);
                await CheckpointAsync("review-diagnostics");
                await SmokeDiagnosticReportAsync(root, results);
                await CheckpointAsync("workflow-triggers");
                await SmokeWorkflowTriggersAsync(root, results);
                await CheckpointAsync("display-rules");
                await SmokeDisplayRulesAsync(root, results);
                await CheckpointAsync("profile-import");
                await SmokeImportProfileAsync(root, results);
                await CheckpointAsync("select-by-rule");
                await SmokeRuleSelectionAsync(root, results, large: false);
                await CheckpointAsync("folder-filters");
                await SmokeFolderFiltersAsync(root, results);
                await CheckpointAsync("inspect-archive");
                await SmokeArchiveReviewAsync(root, results);
                await CheckpointAsync("file-results");
                await SmokeFileActionResultsAsync(root, results);
                await CheckpointAsync("rename-presets");
                await SmokeRenamePresetsAsync(root, results);
                await CheckpointAsync("checksums");
                await SmokeChecksumsAsync(root, results);
                await SmokeMetadataAsync(root, results);
                await SmokeRecoveryReviewAsync(root, results);
                await CheckpointAsync("transfer-preflight");
                await SmokeTransferPreflightAsync(workspace, root, results);
                await CheckpointAsync("compare-to-pane");
                await SmokeCompareToPaneAsync(workspace, root, results);
                await CheckpointAsync("transfer-metadata");
                await SmokeTransferMetadataAsync(root, results);
                await CheckpointAsync("ratings-and-notes");
                await SmokeAnnotationsAsync(root, results);
                await CheckpointAsync("file-labels");
                await SmokeLabelsAsync(root, results);
                await CheckpointAsync("review-library");
                await SmokeReviewCatalogAsync(root, results);
                await CheckpointAsync("paste-as-file");
                await SmokePasteDocumentAsync(root, results);
                await CheckpointAsync("file-list-report");
                await SmokeFileListReportAsync(root, results);
                await CheckpointAsync("slow-folder");
                await SmokeSlowFolderAsync(root, results);
                await CheckpointAsync("find-files");
                await SmokeFindFilesAsync(root, results);
                await CheckpointAsync("whole-folder-sort");
                await SmokeWholeFolderSortAsync(root, results);
                await CheckpointAsync("folder-tree");
                await SmokeFolderTreeAsync(root, results);
                await CheckpointAsync("flat-view");
                await SmokeFlatViewAsync(root, results);
                await CheckpointAsync("collections");
                await SmokeCollectionsAsync(root, results);
                await CheckpointAsync("folder-position");
                await SmokeFolderPositionsAsync(root, results);
                await CheckpointAsync("tab-options");
                await SmokeTabOptionsAsync(root, results);
                await CheckpointAsync("file-viewer");
                await SmokeFileInspectorAsync(root, results);
                await CheckpointAsync("file-parts");
                await SmokeFilePartsAsync(root, results);
                await CheckpointAsync("transfer-destinations");
                await SmokeTransferDestinationsAsync(root, results);
                await CheckpointAsync("help");
                await SmokeHelpAsync(root, results);
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_SYNC") == "1")
            {
                await CheckpointAsync("sync-folders");
                await SmokeSyncFoldersAsync(root, results);
                await CheckpointAsync("sync-compact");
                await SmokeSyncCompactAsync(root, results);
                await CheckpointAsync("sync-save-review");
                await SmokeSaveReviewedPairAsync(root, results);
                await CheckpointAsync("sync-pause");
                await SmokeSyncPauseAsync(root, results);
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_INDEX") == "1")
            {
                await CheckpointAsync("indexed-search");
                await SmokeIndexedSearchAsync(root, results);
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_MARKETPLACE") == "1")
            {
                await CheckpointAsync("plugin-marketplace");
                await SmokeMarketplaceAsync(root, results);
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_QUEUE") is "start" or "resume")
            {
                await CheckpointAsync("restart-queue");
                await SmokeRestartQueueAsync(root, results);
                return true;
            }
            var baseline = Environment.GetEnvironmentVariable("SIMPLEFILE_UI_SMOKE_BASELINE") == "1";
            var settings = UiSettings.CreateDefault();
            if (theme is "light" or "dark") settings.Theme = theme;
            settings.PreviewVisible = false;
            settings.SidebarVisible = false;
            workspace.ApplyUiSettings(settings);
            _preview.ApplyPreviewVisibility();
            _session.SyncFromWorkspace();
            // The startup folder, the decoration gate's real path. Nothing has yielded since ConnectAsync queued the
            // Low-priority ready callback, so the gate must still be closed; the navigation starts now, before the first
            // await, and races that callback as a real startup navigation does. SmokePluginsAsync checks the result.
            SmokeStartupFolder? startupFolder = null;
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PLUGINS") == "with")
            {
                var gateOpen = workspace.RowDecorations.IsStartupReady;
                var folder = Path.Combine(root, "hello-decorated");
                var navigation = workspace.NavigatePaneAsync(PaneId.Primary, folder);
                startupFolder = new SmokeStartupFolder(gateOpen, folder, navigation, workspace.Primary.NavigationToken, readyAt);
            }
            await CheckpointAsync("plugins");
            await SmokePluginsAsync(results, CheckpointAsync, startupFolder);
            var empty = Path.Combine(root, "empty");
            var folders = Directory.GetDirectories(Path.Combine(root, "fixtures"))
                .OrderBy(path => int.Parse(Path.GetFileName(path))).ToArray();
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PERFORMANCE") == "1")
            {
                await CheckpointAsync("folder-performance");
                await SmokePerformanceAsync(root, folders.Last(), results, CheckpointAsync);
                return true;
            }
            foreach (var folder in folders)
            {
                await CheckpointAsync($"large-folder-{Path.GetFileName(folder)}");
                workspace.SetFileListView(PaneId.Primary, "list");
                var expected = Directory.GetFiles(folder).Length;
                double? firstPaint = null;
                var allocatedAtStart = GC.GetTotalAllocatedBytes();
                var timer = Stopwatch.StartNew();
                void OnLayout(object? sender, object args)
                {
                    if (firstPaint is null && _panes.PrimaryFiles.Count > 0 && _panes.PrimaryFileList.ContainerFromIndex(0) is not null)
                        firstPaint = timer.Elapsed.TotalMilliseconds;
                }
                _panes.PrimaryFileList.LayoutUpdated += OnLayout;
                try
                {
                    await workspace.NavigatePaneAsync(PaneId.Primary, folder);
                    await SmokeWaitAsync(() => _panes.PrimaryFileList.Items.Count == expected && firstPaint is not null, "listing and first painted row");
                    await Task.Delay(200);
                    var navigationMs = timer.Elapsed.TotalMilliseconds;
                    var allocatedBytes = GC.GetTotalAllocatedBytes() - allocatedAtStart;
                    var realized = SmokeDescendants<ListViewItem>(_panes.PrimaryFileList).Count();
                    if (!baseline) SmokeAssert(realized < 1000 && realized < expected / 2, $"List view realized {realized} of {expected} rows");
                    await SmokeCheckListAsync(_panes.PrimaryFileList, baseline);
                    if (expected >= ListingWindow.Threshold)
                    {
                        SmokeAssert(_panes.PrimaryFiles.Count <= 2048, $"Retained {_panes.PrimaryFiles.Count} rows of {expected}");
                        workspace.SetFileListView(PaneId.Primary, "details");
                        _session.SyncFromWorkspace();
                        var detailsList = await SmokeDetailsListAsync(_panes.PrimaryDetailsFileList);
                        await SmokeCheckListAsync(detailsList, baseline);
                        SmokeAssert(detailsList.Items.Count == expected && _panes.PrimaryFiles.Count <= 2048,
                            "Details did not retain a bounded window");
                        results.Add(new { scenario = "paged-list-and-details", total = expected, resident = _panes.PrimaryFiles.Count });
                        if (expected == 100000 && Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_DESKTOP") == "1")
                            await SmokeRuleSelectionAsync(root, results, large: true);
                    }
                    using var process = Process.GetCurrentProcess();
                    // managedBytes is the heap at this moment, garbage included: it moves with where the collector
                    // happens to be in its cycle, so two runs can differ by megabytes with nothing kept alive.
                    // liveManagedBytes (after a full collection) and allocatedBytes (process-wide, from navigating
                    // until the listing settled) are the figures to compare between runs.
                    var managedBytes = GC.GetTotalMemory(false);
                    results.Add(new { scenario = "large-folder", entries = expected, firstPaintMs = firstPaint,
                        navigationMs, realizedRows = realized, workingSetBytes = process.WorkingSet64,
                        managedBytes, liveManagedBytes = GC.GetTotalMemory(true), allocatedBytes });
                }
                finally { _panes.PrimaryFileList.LayoutUpdated -= OnLayout; }

                // Exercise the actual breadcrumb buttons in CI too, where the mouse is unavailable.
                var current = _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>()
                    .LastOrDefault(b => _navigation.PrimaryBreadcrumbPath(b.Tag) is not null);
                SmokeAssert(current is { AllowDrop: true } && _navigation.DropPathOf(current.Tag) is { } target
                    && PathRules.PathsEqual(target, folder), "The current breadcrumb is not a drop target for the primary folder.");

                // Start a second navigation while the first is pending; late chunks must not repaint it.
                await workspace.NavigatePaneAsync(PaneId.Primary, empty);
                var abandoned = workspace.NavigatePaneAsync(PaneId.Primary, folder);
                var replacement = workspace.NavigatePaneAsync(PaneId.Primary, empty);
                await Task.WhenAll(abandoned, replacement);
                await SmokeWaitAsync(() => !workspace.Primary.ListingInProgress && _panes.PrimaryFiles.Count == 0, "navigation replacement");
                await Task.Delay(200);
                SmokeAssert(workspace.Primary.Path == empty && _panes.PrimaryFiles.Count == 0, "Stale listing replaced the newer folder");
                results.Add(new { scenario = "navigate-during-loading", entries = expected, passed = true });
            }

            if (baseline && Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_DESKTOP") != "1"
                && Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WORKFLOW") != "1") return true;
            if (baseline)
            {
                await CheckpointAsync("thumbnail-queues");
                await SmokeThumbnailQueuesAsync(root, results);
                await CheckpointAsync("name-index");
                var catalog = new FileNameCatalog(Path.Combine(root, "state", "name-test.db"));
                var scanTime = Stopwatch.StartNew();
                var location = await Task.Run(() => catalog.Refresh(folders.Last()));
                var scanMs = scanTime.Elapsed.TotalMilliseconds;
                var query = Path.GetFileName(Directory.EnumerateFiles(folders.Last()).First());
                scanTime.Restart();
                var matches = await Task.Run(() => catalog.Find(query));
                var queryMs = scanTime.Elapsed.TotalMilliseconds;
                SmokeAssert(matches.Items.Any(match => match.Name == query), "Index missed an exact filename");
                results.Add(new { scenario = "persistent-names", location.Entries, scanMs, queryMs });

                var linkPasses = int.TryParse(Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_LINK_PASSES"), out var passes)
                    ? Math.Clamp(passes, 1, 100) : 1;
                for (var pass = 1; pass <= linkPasses; pass++)
                {
                    await CheckpointAsync(linkPasses == 1 ? "linked-panes" : $"linked-panes-{pass}");
                    await SmokeLinkedPanesAsync(root, results);
                }
                await CheckpointAsync("window-tabs");
                await SmokeWindowTabsAsync(root, results);
                await CheckpointAsync("windows-shell-menu");
                var shellFolder = Directory.CreateDirectory(Path.Combine(root, "shell-menu")).FullName;
                var shellPaths = new[] { Path.Combine(shellFolder, "Sample A.txt"), Path.Combine(shellFolder, "Sample B.txt") };
                foreach (var path in shellPaths) await File.WriteAllTextAsync(path, "sample");
                string[] requestedPaths = [shellFolder, .. shellPaths];
                var exported = await _files.ResolveStorageItemsAsync(requestedPaths, [true, false, false]);
                SmokeAssert(exported.Select(item => item.Path).SequenceEqual(requestedPaths),
                    "Resolving a mixed clipboard selection lost or reordered entries.");
                results.Add(new { scenario = "storage-items", resolved = exported.Count });
                var shellSelection = await _files.RunShellMenuAsync(new(shellFolder, shellPaths, 0, 0, false, true));
                var shellBackground = await _files.RunShellMenuAsync(new(shellFolder, [], 0, 0, false, true));
                SmokeAssert(shellSelection > 0 && shellBackground > 0 && shellPaths.All(File.Exists), "No Windows menu was built.");
                results.Add(new { scenario = "windows-shell-menu", shellSelection, shellBackground });
                await CheckpointAsync("details-menu");
                await SmokeDetailsMenuAsync(shellFolder, results);
                await CheckpointAsync("transfer-path-menus");
                await SmokeTransferPathMenusAsync(shellFolder, results);
                await CheckpointAsync("slow-conflict");
                await SmokeStalledConflictAsync(root, results);
                await CheckpointAsync("sync-folders");
                await SmokeSyncFoldersAsync(root, results);
                await CheckpointAsync("home");
                await SmokeHomeAsync(root, results);
                await CheckpointAsync("session-memory");
                await SmokeSessionMemoryAsync(root, results);
                await CheckpointAsync("space-map");
                await SmokeSpaceMapAsync(root, results);
                if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WORKFLOW") == "1")
                {
                    await CheckpointAsync("workflows");
                    await SmokeWorkflowsAsync(root, results);
                }
                await CheckpointAsync("undo-identity");
                var undoSource = Path.Combine(root, $"undo-{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(undoSource, "original");
                var undoDestination = Path.Combine(root, "destination");
                var copied = Path.Combine(undoDestination, Path.GetFileName(undoSource));
                var stamp = (await workspace.FileOps!.CopyAsync([undoSource], undoDestination, "error")).Single().Revision;
                SmokeAssert(!string.IsNullOrEmpty(stamp) && stamp == FileRevision.Read(copied),
                    $"Receipt {stamp} does not identify the committed file {FileRevision.Read(copied)}");
                File.Move(copied, copied + ".first");
                await File.WriteAllTextAsync(copied, "replaced");
                SmokeAssert(stamp != FileRevision.Read(copied), "Replaced undoDestination retained the old stamp");
                results.Add(new { scenario = "undo-identity", passed = true });
                if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_DESKTOP") == "1")
                {
                    await CheckpointAsync("duplicate-checker");
                    await SmokeDuplicateCheckerAsync(root, results);
                }
                dialogLooks.Stop();
                SmokeAssertDialogsShowTheirControls();
                return true;
            }

            // What a copy that was cut short left is cleaned up when the app asks, as it does after a start,
            // and the message bar says so. First of all: the file service does this once in its life, and no
            // scenario has transferred anything yet.
            await CheckpointAsync("interrupted-transfer");
            await SmokeInterruptedTransferAsync(workspace, root, results);

            // Several folders unpacked as one step, through the window's question and the file service.
            await CheckpointAsync("unpack-folders");
            await SmokeUnpackFoldersAsync(workspace, root, results);

            // What is in the way of a transfer is said before it starts.
            await CheckpointAsync("transfer-preflight");
            await SmokeTransferPreflightAsync(workspace, root, results);

            // A comparison copies nothing, and its result can start the copy of what is missing.
            await CheckpointAsync("compare-to-pane");
            await SmokeCompareToPaneAsync(workspace, root, results);

            // Links: Paste as, the Link column, Go to link target, the Create link dialog, and Undo.
            await CheckpointAsync("links");
            await SmokeLinksAsync(workspace, root, results);

            await CheckpointAsync("typing-and-columns");
            await SmokeTypingAndColumnsAsync(results, root);

            await CheckpointAsync("quick-look");
            await SmokeQuickLookAsync(results, root);

            await CheckpointAsync("live-folder-changes");
            await SmokeLiveFolderChangesAsync(results, root);

            // With -PointerInput, the panes' gestures that only a real mouse makes.
            if (SmokePointerInput)
            {
                await CheckpointAsync("marquee-scroll");
                await SmokeMarqueeScrollAsync(results, root);
                await CheckpointAsync("pane-pointer-gestures");
                await SmokePanePointerAsync(results, root);
            }

            // Thumbnails of a camera-like photo folder: viewport, cold and warm timings; portraits upright.
            await CheckpointAsync("thumbnails");
            var photos = Path.Combine(root, "photos");
            if (Directory.Exists(photos)) await SmokeThumbnailsAsync(workspace, root, photos, results);

            // Video thumbnails of generated videos: through the file service's video process, and again from
            // the cache.
            await CheckpointAsync("video-thumbnails");
            var videos = Path.Combine(root, "videos");
            if (Directory.Exists(videos)) await SmokeVideoThumbnailsAsync(workspace, root, videos, results);

            // Exercise narrow panes and repeated changes between virtualizing panel types.
            await CheckpointAsync("layout");
            await SmokeClassicMenuAsync(results);
            var sample = folders[0];
            await workspace.NavigatePaneAsync(PaneId.Primary, sample);
            if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
            await workspace.NavigatePaneAsync(PaneId.Secondary, sample);
            var sawDetails = false;
            var sawNarrowDetails = false;
            foreach (var width in new[] { 1000, 1280, 1920 })
            {
                var scale = _layout.RootGrid.XamlRoot.RasterizationScale;
                var appliedWidth = int.TryParse(Environment.GetEnvironmentVariable("SIMPLEFILE_UI_SMOKE_MAX_WIDTH"), out var maximum)
                    ? Math.Min(width, maximum) : width;
                _window.AppWindow.Resize(new SizeInt32((int)Math.Round(appliedWidth * scale), (int)Math.Round(840 * scale)));
                await Task.Delay(200);
                // The product preserves the primary pane's pixel width on resize.
                // Recenter the divider for each test size so both panes get tested.
                workspace.Settings.DualPanePrimaryWidth = 0;
                workspace.Settings.DualPanePrimaryPercent = UiSettings.DualPaneDefaultPercent;
                _layout.ApplyDualPaneLayout();
                await Task.Delay(200);
                foreach (var view in new[] { "list", "tiles", "details", "list" })
                {
                    workspace.SetFileListView(PaneId.Primary, view);
                    workspace.SetFileListView(PaneId.Secondary, view);
                    _panes.ApplyFileListViewPresentation();
                    await Task.Delay(200);
                    if (view == "details")
                    {
                        sawDetails |= _panes.EffectiveFileListViewForPane(PaneId.Primary) == "details";
                        SmokeAssert(_panes.EffectiveFileListViewForPane(PaneId.Primary) == "details", "Resizing changed the requested Details view");
                        sawNarrowDetails |= _panes.PrimaryFileViewport.ActualWidth < 720;
                    }
                    foreach (var list in new[] { _panes.PrimaryFileList, _panes.SecondaryFileList }.Where(list => list.Visibility == Visibility.Visible))
                        await SmokeCheckListAsync(list, baseline);
                    foreach (var details in new[] { _panes.PrimaryDetailsFileList, _panes.SecondaryDetailsFileList }.Where(list => list.Visibility == Visibility.Visible))
                    {
                        var inner = await SmokeDetailsListAsync(details);
                        await SmokeCheckListAsync(inner, baseline);
                    }
                    results.Add(new { scenario = "dual-pane-layout", width, appliedWidth, requestedView = view,
                        actualWindowWidth = _layout.RootGrid.ActualWidth,
                        primaryViewportWidth = _panes.PrimaryFileViewport.ActualWidth,
                        secondaryViewportWidth = _panes.SecondaryFileViewport.ActualWidth,
                        effectivePrimary = _panes.EffectiveFileListViewForPane(PaneId.Primary), passed = true });
                }
            }

            // Also exercise Details after switching back to a full-width pane.
            await workspace.ToggleDualPaneAsync();
            _layout.ApplyDualPaneLayout();
            await SmokeWaitAsync(() => _panes.SecondaryPaneRoot.Visibility == Visibility.Collapsed
                && _panes.PrimaryFileViewport.ActualWidth >= 400, "full-width pane for Details");
            foreach (var view in new[] { "list", "tiles", "details", "list" })
            {
                workspace.SetFileListView(PaneId.Primary, view);
                _panes.ApplyColumnWidths();
                _panes.ApplyFileListViewPresentation();
                await Task.Delay(200);
                if (view == "details")
                {
                    SmokeAssert(_panes.EffectiveFileListViewForPane(PaneId.Primary) == "details",
                        $"Full-width Details is unavailable at {_panes.PrimaryFileViewport.ActualWidth}px");
                    sawDetails = true;
                    await SmokeCheckListAsync(await SmokeDetailsListAsync(_panes.PrimaryDetailsFileList), baseline);
                }
                else await SmokeCheckListAsync(_panes.PrimaryFileList, baseline);
                results.Add(new { scenario = "single-pane-layout", requestedView = view,
                    primaryViewportWidth = _panes.PrimaryFileViewport.ActualWidth,
                    effectivePrimary = _panes.EffectiveFileListViewForPane(PaneId.Primary), passed = true });
            }
            SmokeAssert(sawDetails && sawNarrowDetails, "Layout scenarios must exercise Details in wide and narrow panes");
            await CheckpointAsync("ui-polish");
            await SmokeUiPolishAsync(root, sample, results);

            // Use the same transfer runner, progress model, and cancel route as the UI.
            var destination = Path.Combine(root, "destination");
            // Rendering covers every requested size. Keep transfer regressions
            // on the smallest fixture so the 100k listing gate does not also
            // become a 100k durable-copy stress test inside a ten-minute smoke.
            var source = folders[0];
            await CheckpointAsync("transfer-cancellation");
            var transfer = _transfers.TransferWithConflictAsync([source], destination, move: false);
            await SmokeWaitAsync(() => _transfers.Transfer!.Operations.Count > 0 && _transfers.Transfer.Operations[0].OperationId is not null, "transfer start");
            var operation = _transfers.Transfer!.Operations[0];
            await SmokeWaitAsync(() => operation.ProgressPercent > 0 || operation.IsTerminal, "transfer progress");
            SmokeAssert(!operation.IsTerminal, "Fixture completed before cancellation could be exercised");
            _transfers.Transfer.Cancel(operation);
            await transfer.WaitAsync(TimeSpan.FromSeconds(30));
            SmokeAssert(operation.Status == TransferOperationStatus.Cancelled, $"Unexpected transfer state: {operation.Status}");
            SmokeAssert(!operation.IsIndeterminate && operation.SummaryText == "Transfer cancelled", "Cancelled UI remained busy");
            var remainingStaging = Directory.EnumerateFileSystemEntries(destination, "*", SearchOption.AllDirectories)
                .Where(path => path.Contains(".sumafile-partial", StringComparison.Ordinal)).ToArray();
            SmokeAssert(remainingStaging.Length == 0, "Cancellation left staging files: " + string.Join(", ", remainingStaging.Take(4)));
            SmokeAssert(Directory.GetFiles(source).Length == int.Parse(Path.GetFileName(source)), "Cancellation changed the source files");
            results.Add(new { scenario = "transfer-cancellation", status = operation.Status.ToString(), passed = true });
            await SmokeAdaptiveTransfersAsync(root, source, results, CheckpointAsync);

            // The pictures of docs\TRANSFER_GUIDE.md that no scenario above has the screen for.
            await CheckpointAsync("transfer-guide");
            await SmokeTransferGuideAsync(root, results);
            _transfers.CloseTransferProgressWindow();
            // The duplicate checker: options, a scan, the results, the check before an action and hard links.
            await CheckpointAsync("duplicate-checker");
            await SmokeDuplicateCheckerAsync(root, results);
            // Settings: the Transfers, Backup & reset and Diagnostics pages, the file-list choices and a settings file.
            await CheckpointAsync("settings-pages");
            await SmokeSettingsPagesAsync(root, results);
            if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PLUGINS") == "with")
            {
                // Last, just before the report: the reconnect resets the Transfers rows and swaps the IPC client.
                await CheckpointAsync("service-reconnect");
                await SmokeServiceReconnectAsync(results);
            }

            // Last: what the looks at the dialogs of every scenario above found.
            await CheckpointAsync("dialog-visibility");
            dialogLooks.Stop();
            SmokeAssertDialogsShowTheirControls();
        }
        catch (Exception exception) { failure = exception.ToString(); }
        finally
        {
            _transfers.CloseTransferProgressWindow();
            heartbeat.Stop();
            dialogLooks.Stop();
            results.Add(SmokeDialogVisibilityResult());
            gaps.Sort();
            var report = new { passed = failure is null, failure, stage = currentStage, results,
                uiHeartbeat = new { samples = gaps.Count, maxGapMs = longestGap.Ms,
                    maxGapStartStage = longestGap.Start, maxGapEndStage = longestGap.End,
                    p95GapMs = gaps.Count == 0 ? 0 : gaps[(int)((gaps.Count - 1) * .95)] } };
            await File.WriteAllTextAsync(Path.Combine(root, "report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            await _session.CleanupSessionAsync(saveWorkspace: false, unwatchDirectory: true);
            _window.Close();
        }
        return true;
    }

    /// <summary>
    /// SUMAFILE_SMOKE_PLUGINS=with: the Hello fixture is discovered, pre-approved, on the palette, and its command
    /// runs through the normal command path. =none: no plugin is discovered. Unset: nothing is checked.
    /// </summary>
    private async Task SmokePluginsAsync(List<object> results, Func<string, Task> checkpoint, SmokeStartupFolder? startupFolder)
    {
        const string helloId = "com.sumafile.hello";
        const string greetCommand = "plugin:" + helloId + ":greet";
        var mode = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PLUGINS");
        // Every mode: plugin backends write under the smoke's disposable data root, never the user's.
        var dataRootOverride = Environment.GetEnvironmentVariable(PluginDiscovery.DataRootVariable);
        SmokeAssert(!string.IsNullOrWhiteSpace(dataRootOverride), $"{PluginDiscovery.DataRootVariable} is not set");
        var dataRoot = PluginDiscovery.DataRoot();
        SmokeAssert(string.Equals(dataRoot, dataRootOverride!.Trim(), StringComparison.OrdinalIgnoreCase),
            $"Plugin data root is {dataRoot}, expected {dataRootOverride}");
        SmokeAssert(SmokeIsUnder(dataRoot, UiSmokeRoot()!), $"Plugin data root {dataRoot} is outside the smoke root");
        SmokePluginLocations(dataRoot);
        if (mode == "with")
        {
            await checkpoint("plugin-startup-folder");
            var startupDecorations = await SmokeStartupFolderDecoratedAsync(startupFolder);
            var manager = _pluginUi.Plugins ?? throw new InvalidOperationException("Plugin manager was not created");
            var hello = manager.Plugins.FirstOrDefault(record => record.Id == helloId);
            SmokeAssert(hello is not null, $"Plugin {helloId} was not discovered");
            SmokeAssert(hello!.State == PluginState.Enabled,
                $"Plugin {helloId} is {hello.State}, expected Enabled: {hello.Error}");
            SmokeAssert(AppCommandCatalog.All.Any(command => command.Id == greetCommand), $"Palette is missing {greetCommand}");
            var markerDirectory = Environment.GetEnvironmentVariable("SUMAFILE_HELLO_MARKER_DIR");
            SmokeAssert(!string.IsNullOrWhiteSpace(markerDirectory), "SUMAFILE_HELLO_MARKER_DIR is not set");
            var commandsLog = Path.Combine(markerDirectory!, "commands.log");
            await _commands.RunAppCommandAsync(greetCommand);
            await SmokeWaitAsync(
                () => File.Exists(commandsLog) && File.ReadAllLines(commandsLog).Contains(greetCommand),
                "plugin command marker");

            // The fixture declares .hello, so its backend starts at startup and is registered as an archive engine.
            var running = Stopwatch.StartNew();
            while (!(manager.Plugins.FirstOrDefault(record => record.Id == helloId) is { BackendRunning: true }))
            {
                var current = manager.Plugins.FirstOrDefault(record => record.Id == helloId);
                SmokeAssert(running.Elapsed < TimeSpan.FromSeconds(15),
                    $"Plugin {helloId} backend did not start within 15 s ({current?.State}: {current?.Error})");
                await Task.Delay(50);
            }
            SmokeAssert(SmokePluginBackendTempFolders(manager, dataRoot).Contains(helloId),
                $"Plugin {helloId} backend runs but its temp folder was not checked");

            var fileOps = _session.Workspace?.FileOps ?? throw new InvalidOperationException("File operations are not available");
            var capabilities = await fileOps.GetArchiveCapabilitiesAsync();
            var helloFormat = capabilities.Formats.FirstOrDefault(format =>
                string.Equals(format.Extension, ".hello", StringComparison.OrdinalIgnoreCase));
            SmokeAssert(helloFormat is not null, "Archive capabilities do not list .hello: "
                + string.Join(", ", capabilities.Formats.Select(format => format.Extension)));

            // Host to real Rust backend: the fixture logs ping:<greeting> once the backend answered.
            const string pingCommand = "plugin:" + helloId + ":backend-ping";
            await _commands.RunAppCommandAsync(pingCommand);
            string? pingLine = null;
            await SmokeWaitAsync(
                () => File.Exists(commandsLog)
                    && (pingLine = File.ReadAllLines(commandsLog).FirstOrDefault(line => line.StartsWith("ping:", StringComparison.Ordinal))) is not null,
                "plugin backend-ping marker");
            SmokeAssert(pingLine!.Length > "ping:".Length, $"backend-ping returned no greeting: {pingLine}");
            await checkpoint("plugin-sidebar");
            var sidebarSection = await SmokePluginSidebarSectionAsync(markerDirectory!, commandsLog);
            await checkpoint("plugin-window");
            var pluginWindow = await SmokePluginWindowAsync(markerDirectory!);
            // Read now: the disable check below closes the window.
            var pluginWindowTitle = pluginWindow.Title;
            await checkpoint("plugin-dialog");
            await SmokePluginDialogAsync(markerDirectory!);
            await checkpoint("plugin-settings-page");
            var settingsPage = await SmokePluginSettingsPageAsync(markerDirectory!);
            await checkpoint("plugin-disable-closes-windows");
            await SmokePluginDisableClosesWindowsAsync(manager, pluginWindow);
            await checkpoint("plugin-window-self-close");
            await SmokePluginWindowSelfCloseReleasesGateAsync();
            // After the window checks: this step disables and re-enables Hello, which would close their window.
            await checkpoint("plugin-panels");
            var pluginPanels = await SmokePluginPanelsAsync(manager, markerDirectory!);
            await checkpoint("plugin-decorations");
            var pluginDecorations = await SmokePluginDecorationsAsync(markerDirectory!, startupFolder!.ReadyAt);
            results.Add(new
            {
                scenario = "plugins",
                mode,
                plugins = manager.Plugins.Count,
                sidebarSection,
                pluginWindow = pluginWindowTitle,
                settingsPage,
                pluginPanels,
                startupDecorations,
                pluginDecorations,
                dataRoot,
                command = greetCommand,
                archiveFormat = helloFormat!.Extension,
                archiveEngine = helloFormat.Engine,
                backendPing = pingLine,
                passed = true,
            });
        }
        else if (mode == "none")
        {
            var pluginCommands = AppCommandCatalog.All.Where(command => command.Id.StartsWith("plugin:", StringComparison.Ordinal))
                .Select(command => command.Id).ToArray();
            SmokeAssert(pluginCommands.Length == 0, "Unexpected plugin commands: " + string.Join(", ", pluginCommands));
            var discovered = _pluginUi.Plugins?.Plugins.Select(record => record.Id).ToArray() ?? [];
            SmokeAssert(discovered.Length == 0, "Unexpected plugins: " + string.Join(", ", discovered));
            SmokeAssert(_pluginUi.PluginSectionsHost.Children.Count == 0,
                $"Unexpected plugin sidebar sections: {_pluginUi.PluginSectionsHost.Children.Count}");
            SmokeAssert(_session.Workspace?.RowDecorations.HasProviders == false, "A row decoration provider is set without plugins");
            results.Add(new { scenario = "plugins", mode, plugins = 0, dataRoot, passed = true });
        }

        if (mode is "with" or "none")
        {
            await checkpoint("sevenzip");
            await SmokeSevenZipAsync(results, mode);
            if (mode == "with")
            {
                await checkpoint("sevenzip-backend-loss");
                await SmokeSevenZipBackendLossAsync(results);
            }

            await checkpoint("remote");
            await SmokeRemoteAsync(results, mode);
            if (mode == "with")
            {
                await checkpoint("remote-backend-loss");
                await SmokeRemoteBackendLossAsync(results);
            }

            await checkpoint("git");
            await SmokeGitAsync(results, mode, checkpoint, startupFolder?.ReadyAt);
        }

        // Every mode, plain included, once the plugin scenarios have started what they start.
        if (_pluginUi.Plugins is { } plugins) SmokePluginBackendTempFolders(plugins, dataRoot);
    }

    /// <summary>The startup-folder navigation <see cref="RunUiSmokeIfRequestedAsync"/> starts before its first await.</summary>
    private sealed record SmokeStartupFolder(bool GateOpenAtStart, string Folder, Task Navigation, int NavigationToken, DateTimeOffset ReadyAt);

    /// <summary>
    /// Carry-over (h), Review Focus 6: the folder shown at startup gets its decorations with no further navigation or
    /// refresh, whichever side wins the race between the startup navigation and the ready callback that opens the gate.
    /// </summary>
    private async Task<string> SmokeStartupFolderDecoratedAsync(SmokeStartupFolder? startup)
    {
        SmokeAssert(startup is not null, "The startup-folder navigation was not started");
        SmokeAssert(!startup!.GateOpenAtStart, "The row decoration gate was open before the ready callback could run");
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace is not available");
        await startup.Navigation.WaitAsync(TimeSpan.FromSeconds(30));
        string[] names = ["a.txt", "b.txt"];
        await SmokeWaitWithinAsync(
            () => Task.FromResult(names.All(name => _panes.PrimaryFiles.Any(row => row.Name == name && row.DecorationText == "hello"))),
            TimeSpan.FromSeconds(10),
            () => "the startup folder's rows to be decorated: "
                + string.Join(", ", _panes.PrimaryFiles.Select(row => $"{row.Name}='{row.DecorationText}'"))
                + $" (gate open {workspace.RowDecorations.IsStartupReady})");
        SmokeAssert(workspace.Primary.NavigationToken == startup.NavigationToken,
            $"The startup folder was navigated again: token {workspace.Primary.NavigationToken}, expected {startup.NavigationToken}");
        SmokeAssert(PathRules.PathsEqual(workspace.Primary.Path, startup.Folder),
            $"The primary pane shows {workspace.Primary.Path}, expected {startup.Folder}");
        SmokeAssert(workspace.RowDecorations.IsStartupReady, "The row decoration gate is still closed");
        return startup.Folder;
    }

    /// <summary>
    /// Hello's row decorations through the real coordinator, source and manager: rows, brush keys, folder flags and
    /// the <c>when</c> of its menu item, provider calls off the UI thread and after ready, and the 250 ms budget against
    /// <c>hello-slow</c>'s delayed provider. Every wait is bounded at 10 s.
    /// </summary>
    private async Task<object> SmokePluginDecorationsAsync(string markerDirectory, DateTimeOffset readyAt)
    {
        const string flag = SmokeHelloId + ":helloFolder";
        const string menuId = "ctx-plugin-menu:" + SmokeHelloId;
        const string decoratedItem = "Say hello to decorated";
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace is not available");
        var root = UiSmokeRoot()!;
        var decorated = Path.Combine(root, "hello-decorated");
        var empty = Path.Combine(root, "empty");
        var slow = Path.Combine(root, "hello-slow");
        var uiThread = Environment.CurrentManagedThreadId;
        var tenSeconds = TimeSpan.FromSeconds(10);
        string Rows() => string.Join(", ", _panes.PrimaryFiles.Select(row => $"{row.Name}='{row.DecorationText}'/{row.DecorationBrushKey}"));
        ContextMenuEntry? DecoratedItem(ContextMenuRequest request) =>
            SmokeFlatten(ContextMenuBuilder.Build(request)).FirstOrDefault(entry => entry.Id == menuId)?
                .Children.FirstOrDefault(child => child.Label == decoratedItem);

        // 1. Every row of hello-decorated gets Hello's text and brush key.
        await workspace.NavigatePaneAsync(PaneId.Primary, decorated);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(_panes.PrimaryFiles.Count == 2 && _panes.PrimaryFiles.All(row =>
                row.DecorationText == "hello" && row.DecorationBrushKey == "SfDecorationAddedBrush"
                && row.DecorationTooltip == "Hello decoration" && row.DecorationPlugins.Contains(SmokeHelloId))),
            tenSeconds,
            () => "hello-decorated's rows to be decorated: " + Rows());

        // 2. With a.txt selected, the menu request carries the folder flag and the selection's decorating plugin, and
        //    Hello's `folderFlag(helloFolder) && hasDecoration` item shows.
        var aPath = Path.Combine(decorated, "a.txt");
        workspace.SelectPath(aPath, PaneId.Primary);
        _session.SyncFromWorkspace();
        IReadOnlyList<FileRow> selected = [];
        await SmokeWaitWithinAsync(
            () => Task.FromResult((selected = _selection.SelectedRowsForPane(PaneId.Primary)).Count == 1 && selected[0].Path == aPath),
            tenSeconds,
            () => "a.txt to be selected: " + string.Join(", ", selected.Select(row => row.Name)));
        var request = _commands.BuildContextMenuRequest(selected);
        SmokeAssert(request.FolderFlags.Contains(flag), "The menu request's folder flags are: " + string.Join(", ", request.FolderFlags));
        SmokeAssert(request.SelectionDecorationPlugins.Contains(SmokeHelloId),
            "The menu request's selection decoration plugins are: " + string.Join(", ", request.SelectionDecorationPlugins));
        var item = DecoratedItem(request);
        SmokeAssert(item is { Hidden: false }, $"{menuId} does not show '{decoratedItem}' (hidden {item?.Hidden})");

        // 3. A folder Hello does not decorate: no flag, no decoration, and the item is hidden.
        await workspace.NavigatePaneAsync(PaneId.Primary, empty);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(PathRules.PathsEqual(workspace.Primary.Path, empty) && !workspace.Primary.ListingInProgress && _panes.PrimaryFiles.Count == 0),
            tenSeconds,
            () => "the empty folder: " + Rows());
        SmokeAssert(_panes.PrimaryFiles.All(row => row.DecorationText.Length == 0), "A row of the empty folder is decorated: " + Rows());
        SmokeAssert(workspace.Primary.Decorations.FolderFlags.Count == 0,
            "The empty folder has flags: " + string.Join(", ", workspace.Primary.Decorations.FolderFlags));
        var emptyRequest = _commands.BuildContextMenuRequest(_selection.SelectedRowsForPane(PaneId.Primary));
        SmokeAssert(!emptyRequest.FolderFlags.Contains(flag), "The empty folder's menu request carries " + flag);
        SmokeAssert(DecoratedItem(emptyRequest) is null or { Hidden: true }, $"'{decoratedItem}' shows in the empty folder");

        // 4. The provider ran on the thread pool, never on the UI thread.
        var log = Path.Combine(markerDirectory, "decorations.log");
        var calls = File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Length > 0).ToArray() : [];
        SmokeAssert(calls.Length > 0, "decorations.log is empty");
        var last = calls[^1];
        SmokeAssert(int.TryParse(last[(last.LastIndexOf('|') + 1)..], out var lastThread) && lastThread != uiThread,
            $"The last decoration call '{last}' ran on the UI thread {uiThread}");
        var onUiThread = calls.Where(line => line.EndsWith("|" + uiThread, StringComparison.Ordinal)).ToArray();
        SmokeAssert(onUiThread.Length == 0, "Decoration calls ran on the UI thread: " + string.Join(", ", onUiThread));

        // 5. No request reached a provider before ready.
        var firstRequest = workspace.RowDecorations.FirstRequestAt;
        SmokeAssert(firstRequest is { } first && first > readyAt, $"The first decoration request was at {firstRequest:O}, ready at {readyAt:O}");

        // 6. A busy dispatcher can miss the entire interval between two renders.
        // Hold the fixture's answer until we observe the row. If navigation waits
        // for the provider instead of publishing after its budget, this times out.
        const string slowGate = "SumaFile.UiSmoke.HelloSlow";
        var entered = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = Stopwatch.StartNew();
        Task HoldAnswerAsync(CancellationToken token)
        {
            entered.TrySetResult(watch.Elapsed.TotalMilliseconds);
            return release.Task.WaitAsync(tenSeconds, token);
        }

        double listedMs;
        double providerMs;
        AppContext.SetData(slowGate, (Func<CancellationToken, Task>)HoldAnswerAsync);
        try
        {
            var navigation = workspace.NavigatePaneAsync(PaneId.Primary, slow);
            providerMs = await entered.Task.WaitAsync(tenSeconds);
            await SmokeWaitWithinAsync(
                () => Task.FromResult(_panes.PrimaryFiles.Any(row => row.Name == "c.txt")),
                tenSeconds, () => "hello-slow's row while the provider is pending: " + Rows());
            listedMs = watch.Elapsed.TotalMilliseconds;
            SmokeAssert(_panes.PrimaryFiles.Single(row => row.Name == "c.txt").DecorationText.Length == 0,
                "hello-slow was decorated before the provider answered: " + Rows());
            await navigation.WaitAsync(tenSeconds);
        }
        finally
        {
            AppContext.SetData(slowGate, null);
            release.TrySetResult();
        }
        await SmokeWaitWithinAsync(
            () => Task.FromResult(_panes.PrimaryFiles.Any(row => row.Name == "c.txt" && row.DecorationText == "hello")),
            tenSeconds,
            () => "hello-slow's late decoration: " + Rows());
        var decoratedMs = watch.Elapsed.TotalMilliseconds;

        return new
        {
            flag,
            menuItem = decoratedItem,
            providerCalls = calls.Length,
            firstRequestAfterReadyMs = (firstRequest!.Value - readyAt).TotalMilliseconds,
            slowProviderStartedMs = providerMs,
            slowListedMs = listedMs,
            slowDecoratedMs = decoratedMs,
        };
    }

    /// <summary>
    /// Phase 4: every plugin file lives in the install folder, so the smoke points the plugin log, the approvals file
    /// and the data root into its own root, and no plugin root may lie in the pre-release %LOCALAPPDATA% location.
    /// </summary>
    private static void SmokePluginLocations(string dataRoot)
    {
        var smokeRoot = UiSmokeRoot()!;
        var logPath = PluginDiscovery.LogPath();
        SmokeAssert(SmokeIsUnder(logPath, smokeRoot), $"Plugin log {logPath} is outside the smoke root");
        var approvalsPath = PluginApprovalStore.DefaultPath();
        SmokeAssert(SmokeIsUnder(approvalsPath, smokeRoot), $"Plugin approvals file {approvalsPath} is outside the smoke root");
        SmokeAssert(SmokeIsUnder(dataRoot, smokeRoot), $"Plugin data root {dataRoot} is outside the smoke root");
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SumaFile");
        var legacyRoots = PluginDiscovery.DefaultRoots()
            .Where(root => SmokeSameFolder(root, legacy) || SmokeIsUnder(root, legacy)).ToArray();
        SmokeAssert(legacyRoots.Length == 0, "Plugin roots lie in a pre-release location: " + string.Join(", ", legacyRoots));
    }

    /// <summary>
    /// Every plugin whose backend runs got its own temp folder, <c>&lt;data root&gt;\&lt;id&gt;\tmp</c> (Task 1 points
    /// its TMP and TEMP there). Returns the ids it checked.
    /// </summary>
    private static string[] SmokePluginBackendTempFolders(PluginManager manager, string dataRoot)
    {
        var running = manager.Plugins.Where(record => record.BackendRunning).Select(record => record.Id).ToArray();
        foreach (var id in running)
        {
            var temp = Path.Combine(dataRoot, id, "tmp");
            SmokeAssert(Directory.Exists(temp), $"Plugin {id} backend runs but its temp folder {temp} does not exist");
        }

        return running;
    }

    /// <summary>
    /// Hello's sidebar section: the manifest header renders, the body loads once the sidebar is shown, the header
    /// command runs the plugin command, and collapse then expand keeps the body. Leaves the sidebar as it found it.
    /// </summary>
    private async Task<string> SmokePluginSidebarSectionAsync(string markerDirectory, string commandsLog)
    {
        const string helloId = "com.sumafile.hello";
        const string sectionId = "hello";
        const string automationId = "PluginSection." + helloId + "." + sectionId;
        const string greetCommand = "plugin:" + helloId + ":greet";
        const string collapseKey = helloId + ":" + sectionId;
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace is not available");
        var view = _pluginUi.Sections.SingleOrDefault(item => item.Section.PluginId == helloId && item.Section.SectionId == sectionId);
        SmokeAssert(view is not null, $"The sidebar has no section {automationId}");
        SmokeAssert(_pluginUi.PluginSectionsHost.Children.Contains(view!.Root), $"{automationId} is not in the sidebar's plugin sections");
        SmokeAssert(AutomationProperties.GetAutomationId(view.Root) == automationId,
            $"Section automation id is {AutomationProperties.GetAutomationId(view.Root)}");
        var header = SmokeLogicalDescendants<TextBlock>(view.Root)
            .FirstOrDefault(text => AutomationProperties.GetAutomationId(text) == automationId + ".Header");
        SmokeAssert(header?.Text == "Hello section", $"Section header reads '{header?.Text}', expected 'Hello section'");

        // The smoke hides the sidebar; showing it is one of the moments the body loads.
        var sidebarWasVisible = workspace.Settings.SidebarVisible;
        workspace.Settings.SidebarVisible = true;
        _layout.ApplySidebarLayout();
        try
        {
            var sidebarMarker = Path.Combine(markerDirectory, "sidebar.txt");
            var loading = Stopwatch.StartNew();
            while (!(view.Body.Content is FrameworkElement body && AutomationProperties.GetAutomationId(body) == "Hello.SidebarSection"))
            {
                SmokeAssert(loading.Elapsed < TimeSpan.FromSeconds(10),
                    $"{automationId} did not load its body within 10 s: "
                    + ((view.Body.Content as TextBlock)?.Text ?? view.Body.Content?.GetType().FullName ?? "empty"));
                await Task.Delay(25);
            }

            var element = (TextBlock)view.Body.Content;
            SmokeAssert(element.Text == "Hello from the fixture", $"Section body reads '{element.Text}'");
            SmokeAssert(File.Exists(sidebarMarker) && File.ReadAllText(sidebarMarker) == sectionId,
                $"sidebar.txt does not read '{sectionId}'");

            // The header command button runs the plugin command through the normal command path.
            var command = SmokeLogicalDescendants<Button>(view.Root)
                .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == automationId + ".Command");
            SmokeAssert(command is not null, $"{automationId}.Command is missing");
            SmokeAssert(AutomationProperties.GetName(command!) == "Hello: greet",
                $"Command button is named '{AutomationProperties.GetName(command!)}'");
            var greetsBefore = File.Exists(commandsLog) ? File.ReadAllLines(commandsLog).Count(line => line == greetCommand) : 0;
            SmokeInvoke(command!);
            await SmokeWaitAsync(
                () => File.Exists(commandsLog) && File.ReadAllLines(commandsLog).Count(line => line == greetCommand) > greetsBefore,
                "sidebar section command marker");

            // Collapse, then expand: the body is hidden, then shown again, and stays the same element.
            var collapse = SmokeLogicalDescendants<Button>(view.Root)
                .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == automationId + ".Collapse");
            SmokeAssert(collapse is not null, $"{automationId}.Collapse is missing");
            SmokeInvoke(collapse!);
            SmokeAssert(view.Body.Visibility == Visibility.Collapsed, "Collapse did not hide the section body");
            SmokeAssert(workspace.Settings.CollapsedPluginSidebarSections.Contains(collapseKey), "Collapse was not recorded in the settings");
            SmokeInvoke(collapse!);
            SmokeAssert(view.Body.Visibility == Visibility.Visible, "Expand did not show the section body");
            SmokeAssert(!workspace.Settings.CollapsedPluginSidebarSections.Contains(collapseKey), "Expand was not recorded in the settings");
            SmokeAssert(ReferenceEquals(view.Body.Content, element), "Collapse and expand replaced the section body");
            return automationId;
        }
        finally
        {
            workspace.Settings.SidebarVisible = sidebarWasVisible;
            _layout.ApplySidebarLayout();
        }
    }

    private const string SmokeHelloId = "com.sumafile.hello";

    /// <summary>
    /// Hello's open-window command: the window is the plugin's own code-built <c>HelloWindow</c> from its load context,
    /// tracked by Hello's <see cref="PluginWindowHost"/>, themed like the main window, with a XamlReader fragment that
    /// resolves the theme's brush; its button shows a dialog on the window's own XamlRoot through the host's gate.
    /// Leaves the window open for the disable check.
    /// </summary>
    private async Task<Window> SmokePluginWindowAsync(string markerDirectory)
    {
        const string openWindow = "plugin:" + SmokeHelloId + ":open-window";
        var dialogLog = Path.Combine(markerDirectory, "dialog.txt");
        await _commands.RunAppCommandAsync(openWindow);
        Window? window;
        var opening = Stopwatch.StartNew();
        while ((window = _pluginUi.PluginWindowHostFor(SmokeHelloId)?.OpenWindows.SingleOrDefault()) is null)
        {
            SmokeAssert(opening.Elapsed < TimeSpan.FromSeconds(10),
                $"Hello's window host holds {_pluginUi.PluginWindowHostFor(SmokeHelloId)?.OpenWindows.Count ?? -1} windows 10 s after {openWindow}");
            await Task.Delay(25);
        }

        SmokeAssert(window.Title == "Hello window", $"The plugin window is titled '{window.Title}'");
        var type = window.GetType();
        SmokeAssert(type.FullName == "SimpleFile.Tests.Fixtures.HelloPlugin.HelloWindow", $"The plugin window is a {type.FullName}");
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(type.Assembly);
        SmokeAssert(context is not null && !ReferenceEquals(context, System.Runtime.Loader.AssemblyLoadContext.Default),
            $"HelloWindow was loaded into the {context?.Name ?? "unknown"} load context, not the plugin's");
        SmokeAssert(File.Exists(Path.Combine(markerDirectory, "window.txt")), "window.txt was not written");

        var root = window.Content as FrameworkElement;
        SmokeAssert(root is not null, "The plugin window has no FrameworkElement content");
        var mainTheme = (_window.Content as FrameworkElement)?.RequestedTheme;
        SmokeAssert(root!.RequestedTheme == mainTheme, $"The plugin window's theme is {root.RequestedTheme}, the main window's {mainTheme}");
        var body = SmokeLogicalDescendants<TextBlock>(root).FirstOrDefault(text => AutomationProperties.GetAutomationId(text) == "Hello.WindowBody");
        SmokeAssert(body?.Text == "Hello window body", $"Hello.WindowBody reads '{body?.Text}'");
        await SmokeWaitAsync(() => body!.IsLoaded, "plugin window body loaded");
        var themeKey = body!.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        var expected = Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var dictionary)
            && dictionary is ResourceDictionary themed && themed.TryGetValue("SfTextPrimaryBrush", out var brush)
                ? (brush as SolidColorBrush)?.Color
                : null;
        SmokeAssert(expected is not null, $"The {themeKey} theme has no SfTextPrimaryBrush");
        SmokeAssert((body.Foreground as SolidColorBrush)?.Color == expected,
            $"Hello.WindowBody's foreground is {(body.Foreground as SolidColorBrush)?.Color}, expected the {themeKey} SfTextPrimaryBrush {expected}");

        // The window's button shows a dialog on the window's own XamlRoot, never the main window's.
        var button = SmokeLogicalDescendants<Button>(root).FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "Hello.WindowDialog");
        SmokeAssert(button is not null, "Hello.WindowDialog is missing");
        await SmokeWaitAsync(() => button!.IsLoaded && root.XamlRoot is not null, "plugin window button loaded");
        SmokeInvoke(button!);
        var dialog = await SmokeOpenDialogAsync(root.XamlRoot!, "Hello window dialog");
        SmokeAssert(_window.Content?.XamlRoot is not { } mainRoot
            || !VisualTreeHelper.GetOpenPopupsForXamlRoot(mainRoot).Any(popup => ReferenceEquals(popup.Child, dialog)),
            "The plugin window's dialog opened on the main window");
        SmokeCloseDialog(dialog);
        await SmokeWaitAsync(() => SmokeLastLine(dialogLog) == "window:None", "plugin window dialog result");
        return window;
    }

    /// <summary>Hello's show-dialog command: a plugin-built dialog with no XamlRoot opens on the main window through the gate.</summary>
    private async Task SmokePluginDialogAsync(string markerDirectory)
    {
        const string showDialog = "plugin:" + SmokeHelloId + ":show-dialog";
        var dialogLog = Path.Combine(markerDirectory, "dialog.txt");
        // The command awaits the dialog, so it runs while the smoke closes it.
        var command = _commands.RunAppCommandAsync(showDialog);
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Hello dialog");
        SmokeAssert(DialogHost.IsDialogOpen, "The plugin dialog did not go through DialogHost");
        SmokeCloseDialog(dialog);
        await command.WaitAsync(TimeSpan.FromSeconds(10));
        await SmokeWaitAsync(() => SmokeLastLine(dialogLog) == "None", "plugin dialog result");
    }

    /// <summary>
    /// Settings > Plugins: the Hello card holds the custom page slot with Hello's page, and settings search finds the
    /// page's switch once the page is inserted. Closes the Settings window again.
    /// </summary>
    private async Task<string> SmokePluginSettingsPageAsync(string markerDirectory)
    {
        var slotId = PluginSettingsPanelBuilder.SettingsPageAutomationId(SmokeHelloId);
        var pageMarker = Path.Combine(markerDirectory, "settings-page.txt");
        var showing = _files.SettingsHost.ShowSettingsAsync("Plugins");
        try
        {
            SettingsWindow? settings = null;
            // Shown, not only loaded: the window renders its cards before ShowAsync activates it.
            await SmokeWaitAsync(() => (settings = _files.SettingsHost.OpenSettingsWindow) is { IsShown: true }
                && settings.Content is FrameworkElement { IsLoaded: true }
                && settings.SmokePluginsList.Children.Count > 0, "Settings window with plugin cards");

            // Settings > Plugins opens on the overview: a row and a navigation item per plugin, and no plugin's page
            // shown, so Hello's custom page (plugin code) has not been asked for yet.
            var helloTag = PluginSettingsPanelBuilder.NavigationTag(SmokeHelloId);
            SmokeAssert(settings!.SmokeSelectedPlugin is null, $"Settings > Plugins opened on the page of '{settings.SmokeSelectedPlugin}', not on the overview");
            SmokeAssert(settings.SmokePluginNavigationTags.Contains(helloTag),
                $"The Plugins navigation item has no child {helloTag}: [{string.Join(", ", settings.SmokePluginNavigationTags)}]");
            SmokeAssert(settings.SmokePluginsOverviewList.Children.Count == settings.SmokePluginsList.Children.Count,
                $"The overview lists {settings.SmokePluginsOverviewList.Children.Count} plugins for {settings.SmokePluginsList.Children.Count} pages");
            SmokeAssert(!File.Exists(pageMarker), "Hello's settings page was created before its page was opened");
            var pages = settings.SmokePluginsList.Children.OfType<FrameworkElement>().ToArray();
            SmokeAssert(pages.All(item => item.Visibility == Visibility.Collapsed), "A plugin's page is visible on the overview");

            // Hello's own item: only its page is visible, and its custom page loads now.
            settings.SmokeSelectPlugin(SmokeHelloId);
            await SmokeWaitAsync(() => settings.SmokeSelectedPlugin == SmokeHelloId
                && settings.SmokePluginsList.Children.OfType<FrameworkElement>().Count(item => item.Visibility == Visibility.Visible) == 1,
                "Hello's page to be the one visible plugin page");
            ContentPresenter? slot = null;
            var loading = Stopwatch.StartNew();
            while (true)
            {
                // The panel re-renders on plugin changes, so look the card and its slot up again each time.
                var card = settings!.SmokePluginsList.Children.OfType<FrameworkElement>().FirstOrDefault(item =>
                    SmokeLogicalDescendants<TextBlock>(item).Any(text => text.Text == "Hello fixture"));
                slot = card is null ? null : SmokeLogicalDescendants<ContentPresenter>(card)
                    .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == slotId);
                if (slot is { Content: FrameworkElement page }
                    && SmokeLogicalDescendants<TextBlock>(page).Any(text => AutomationProperties.GetAutomationId(text) == "Hello.SettingsPage"))
                {
                    break;
                }

                SmokeAssert(loading.Elapsed < TimeSpan.FromSeconds(10),
                    $"{slotId} did not show Hello.SettingsPage within 10 s: "
                    + ((slot?.Content as TextBlock)?.Text ?? slot?.Content?.GetType().FullName ?? (slot is null ? "no slot" : "empty")));
                await Task.Delay(25);
            }

            SmokeAssert(File.Exists(pageMarker) && File.ReadAllText(pageMarker) == "hello-page", "settings-page.txt does not read 'hello-page'");

            settings!.SmokeSearch("Hello page switch");
            var searching = Stopwatch.StartNew();
            while (!(settings.SmokePluginsPanel.Visibility == Visibility.Visible
                && settings.SmokeFirstSearchMatch is ToggleSwitch { Header: "Hello page switch" }))
            {
                SmokeAssert(searching.Elapsed < TimeSpan.FromSeconds(10),
                    $"Settings search for 'Hello page switch' shows the Plugins panel {settings.SmokePluginsPanel.Visibility} "
                    + $"with first match {settings.SmokeFirstSearchMatch?.GetType().Name ?? "none"} "
                    + $"'{(settings.SmokeFirstSearchMatch as ToggleSwitch)?.Header ?? (settings.SmokeFirstSearchMatch as TextBlock)?.Text}'");
                await Task.Delay(25);
            }
            return slotId;
        }
        finally
        {
            _files.SettingsHost.CloseSettingsWindow();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>Disabling Hello closes its window and withdraws its sidebar section; enabling brings the section back.</summary>
    private async Task SmokePluginDisableClosesWindowsAsync(PluginManager manager, Window window)
    {
        const string sectionId = "PluginSection." + SmokeHelloId + ".hello";
        var host = _pluginUi.PluginWindowHostFor(SmokeHelloId);
        SmokeAssert(host is not null && host.OpenWindows.Contains(window), "The Hello window is not tracked before the disable");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        bool HasSection() => _pluginUi.PluginSectionsHost.Children.OfType<FrameworkElement>()
            .Any(item => AutomationProperties.GetAutomationId(item) == sectionId);
        SmokeAssert(HasSection(), $"{sectionId} is missing before the disable");

        // Carry-over (d): a dialog left open on the plugin window holds the app-wide dialog gate until the host hides it.
        var root = window.Content as FrameworkElement;
        SmokeAssert(root?.XamlRoot is not null, "The Hello window has no XamlRoot before the disable");
        var dialogButton = SmokeLogicalDescendants<Button>(root!).FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "Hello.WindowDialog");
        SmokeAssert(dialogButton is not null, "Hello.WindowDialog is missing before the disable");
        SmokeInvoke(dialogButton!);
        await SmokeOpenDialogAsync(root!.XamlRoot!, "Hello window dialog");
        SmokeAssert(DialogHost.IsDialogOpen, "The Hello window dialog does not hold the dialog gate");

        await manager.DisableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var stopping = Stopwatch.StartNew();
        while (!(closed && host!.OpenWindows.Count == 0 && !HasSection() && !DialogHost.IsDialogOpen))
        {
            SmokeAssert(stopping.Elapsed < TimeSpan.FromSeconds(10),
                $"10 s after the disable: window closed {closed}, tracked {host!.OpenWindows.Count}, section shown {HasSection()}, "
                + $"dialog gate held {DialogHost.IsDialogOpen}");
            await Task.Delay(25);
        }

        // The gate is free again: a host dialog on the main window opens and closes.
        var gateCheck = DialogHost.ShowAsync(new ContentDialog
        {
            Title = "Smoke gate check",
            CloseButtonText = "Close",
            XamlRoot = _window.Content.XamlRoot,
        });
        SmokeCloseDialog(await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Smoke gate check"));
        await gateCheck.WaitAsync(TimeSpan.FromSeconds(10));

        SmokeAssert(host!.IsSealed, "The disabled runtime's window host is not sealed");
        await manager.EnableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await SmokeWaitAsync(HasSection, "Hello sidebar section after re-enable");
        var record = manager.Plugins.FirstOrDefault(item => item.Id == SmokeHelloId);
        SmokeAssert(record?.State == PluginState.Enabled, $"Hello is {record?.State} after re-enable: {record?.Error}");
    }

    /// <summary>
    /// Carry-over (d), user-initiated close: the re-enabled Hello opens its window again and shows its dialog, and the
    /// window then closes on its own (<c>Window.Close()</c>, the path the title-bar X and Alt+F4 take), never through the
    /// host's <c>CloseEach</c>. The host's <c>Closed</c> handler hides the dialog, so the app-wide gate is released.
    /// </summary>
    private async Task SmokePluginWindowSelfCloseReleasesGateAsync()
    {
        const string openWindow = "plugin:" + SmokeHelloId + ":open-window";
        SmokeAssert(!DialogHost.IsDialogOpen, "The dialog gate is held before the self-close check");
        await _commands.RunAppCommandAsync(openWindow);
        PluginWindowHost? host = null;
        Window? window = null;
        await SmokeWaitAsync(
            () => (host = _pluginUi.PluginWindowHostFor(SmokeHelloId)) is { IsSealed: false }
                && (window = host.OpenWindows.SingleOrDefault()) is { Content: FrameworkElement { XamlRoot: not null } },
            "Hello window after re-enable");
        var closed = false;
        window!.Closed += (_, _) => closed = true;
        var root = (FrameworkElement)window.Content;
        var dialogButton = SmokeLogicalDescendants<Button>(root).FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "Hello.WindowDialog");
        SmokeAssert(dialogButton is not null, "Hello.WindowDialog is missing before the self-close");
        await SmokeWaitAsync(() => dialogButton!.IsLoaded, "Hello window button loaded before the self-close");
        SmokeInvoke(dialogButton!);
        await SmokeOpenDialogAsync(root.XamlRoot!, "Hello window dialog");
        SmokeAssert(DialogHost.IsDialogOpen, "The Hello window dialog does not hold the dialog gate before the self-close");

        window.Close();
        var closing = Stopwatch.StartNew();
        while (!(closed && host!.OpenWindows.Count == 0 && !DialogHost.IsDialogOpen))
        {
            SmokeAssert(closing.Elapsed < TimeSpan.FromSeconds(10),
                $"10 s after the window closed itself: window closed {closed}, tracked {host!.OpenWindows.Count}, "
                + $"dialog gate held {DialogHost.IsDialogOpen}");
            await Task.Delay(25);
        }

        SmokeAssert(!host!.IsSealed, "A window closing on its own sealed its runtime's window host");
        var gateCheck = DialogHost.ShowAsync(new ContentDialog
        {
            Title = "Smoke gate check after self-close",
            CloseButtonText = "Close",
            XamlRoot = _window.Content.XamlRoot,
        });
        SmokeCloseDialog(await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Smoke gate check after self-close"));
        await gateCheck.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Hello's panels in the panel slot (phase 4 Task 10), every wait bounded at 10 s:
    /// <list type="number">
    /// <item>Its toggle command shows <c>hello-panel</c> docked on the right, with Hello's body, and never reaches Hello's
    /// command handler.</item>
    /// <item><see cref="ResizePluginPanelBy"/> grows the saved width by 40, clamped, and the region follows.</item>
    /// <item><c>show-bottom</c>, through <c>IPluginHost.Panels</c>, shows <c>hello-bottom</c> and hides the right panel.</item>
    /// <item>Detach opens one <see cref="PluginPanelWindow"/>, tracked by Hello's window host, with a new body whose
    /// <c>HelloGrip</c> is a <see cref="Grid"/> subclass from Hello's load context.</item>
    /// <item>The window's Dock closes it and docks a new body.</item>
    /// <item>A dialog on the detached window's XamlRoot, then Disable: the window closes, the gate is free and no panel
    /// is shown. Then Enable.</item>
    /// <item>The panel opens docked again, and Close hides it: <c>IsVisible</c> is false.</item>
    /// <item>The pinned Plugins entry toggles the panel and reads "Show/Hide Hello panel" after each rebuild.
    /// The ordinary command shows the panel. An entry from the previous plugin instance cannot toggle it.</item>
    /// </list>
    /// Between steps 1 and 2, a second show and a second body load for the same presentation create no second body.
    /// </summary>
    private async Task<string> SmokePluginPanelsAsync(PluginManager manager, string markerDirectory)
    {
        const string panelId = "hello-panel";
        const string bottomId = "hello-bottom";
        const string toggleCommand = "plugin:" + SmokeHelloId + ":toggle-panel";
        const string showBottomCommand = "plugin:" + SmokeHelloId + ":show-bottom";
        const string rightId = "PluginPanel." + SmokeHelloId + "." + panelId;
        const string bottomChromeId = "PluginPanel." + SmokeHelloId + "." + bottomId;
        const string windowId = "PluginPanelWindow." + SmokeHelloId + "." + panelId;
        var panelLog = Path.Combine(markerDirectory, "panel.txt");
        var dialogLog = Path.Combine(markerDirectory, "dialog.txt");
        var commandsLog = Path.Combine(markerDirectory, "commands.log");
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace is not available");

        static Task WaitAsync(Func<bool> condition, Func<string> describe) =>
            SmokeWaitWithinAsync(() => Task.FromResult(condition()), TimeSpan.FromSeconds(10), describe);
        static string IdOf(object? element) => element is DependencyObject item ? AutomationProperties.GetAutomationId(item) : "";
        static FrameworkElement? BodyOf(FrameworkElement? chrome) => chrome is null
            ? null
            : SmokeLogicalDescendants<ContentPresenter>(chrome)
                .FirstOrDefault(item => IdOf(item) == IdOf(chrome) + ".Body")?.Content as FrameworkElement;
        static bool IsHelloBody(FrameworkElement? body) => body is not null
            && SmokeLogicalDescendants<TextBlock>(body).Any(text => IdOf(text) == "Hello.PanelBody");
        static T? Find<T>(FrameworkElement root, string automationId) where T : FrameworkElement =>
            SmokeLogicalDescendants<T>(root).FirstOrDefault(item => IdOf(item) == automationId);
        FrameworkElement? RightBody() => BodyOf(_pluginUi.PluginPanelRightRegion.Child as FrameworkElement);
        string Describe() =>
            $"shown {(_pluginUi.ShownPluginPanel is { } shown ? PluginPanelLayout.Key(shown) : "none")}, window {(_pluginUi.PluginPanelWindow is null ? "none" : "open")}, "
            + $"right {_pluginUi.PluginPanelRightRegion.Visibility}/{IdOf(_pluginUi.PluginPanelRightRegion.Child)}, "
            + $"bottom {_pluginUi.PluginPanelBottomRegion.Visibility}/{IdOf(_pluginUi.PluginPanelBottomHost.Child)}, "
            + $"panel.txt '{SmokeLastLine(panelLog)}'";
        bool NothingShown() => _pluginUi.ShownPluginPanel is null && _pluginUi.PluginPanelWindow is null
            && _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelRightRegion.Child is null
            && _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelBottomHost.Child is null;

        SmokeAssert(NothingShown(), "A plugin panel is shown before the panel check: " + Describe());

        MenuFlyoutItem? ToggleEntry() => _commands.ClassicMenuEntry(toggleCommand, pinned: true);
        string DescribeToggle() => ToggleEntry() is { Tag: ClassicMenuInvocation invocation } entry
            ? $"plugin pin '{AutomationProperties.GetName(entry)}', checked {invocation.Item.IsChecked}"
            : "no plugin pin";
        void AssertToggle(bool shown, string when) => SmokeAssert(ToggleEntry() is ToggleMenuFlyoutItem
                { IsEnabled: true, Visibility: Visibility.Visible, Tag: ClassicMenuInvocation invocation } entry
                && invocation.Item is { Id: toggleCommand, IsPinned: true, Action: ClassicMenuAction.TogglePanel }
                && entry.IsChecked == shown && invocation.Item.IsChecked == shown && invocation.PluginEpoch.HasValue
                && AutomationProperties.GetName(entry) == (shown ? "Hide Hello panel" : "Show Hello panel")
                && entry.Text == AutomationProperties.GetName(entry)
                && (entry.Text == invocation.Item.Label || ToolTipService.GetToolTip(entry) as string == entry.Text)
                && !_commands.PrimaryToolbarActionElements.ContainsKey(toggleCommand),
            $"{when}: {DescribeToggle()}, expected {(shown ? "Hide" : "Show")} Hello panel");
        void RebuildCommands()
        {
            _commands.InvalidateToolbar();
            _commands.ApplyCommandSurfaceLayout();
        }

        var originalPin = ToggleEntry() ?? throw new InvalidOperationException("Missing Hello panel pin");
        AssertToggle(false, "Before any panel is shown");
        RebuildCommands();
        AssertToggle(false, "After a command rebuild with no panel shown");

        // 1. The toggle command from RunAppCommandAsync shows the right panel, and only the host handles it.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Visible
            && IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && SmokeLastLine(panelLog) == panelId + ":False", () => "hello-panel docked: " + Describe());
        SmokeAssert(_pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed, "The bottom region is shown with the right panel");
        var panels = _pluginUi.CreatePluginPanels(SmokeHelloId);
        SmokeAssert(panels.IsVisible(panelId) && !panels.IsVisible(bottomId), "IsVisible does not report hello-panel alone");
        SmokeAssert(!File.Exists(commandsLog) || !File.ReadAllLines(commandsLog).Contains(toggleCommand),
            "Hello's command handler received the panel command");
        AssertToggle(true, "With hello-panel shown");
        RebuildCommands();
        AssertToggle(true, "After a command rebuild with hello-panel shown");
        _commands.ApplyCommandSurfaceLayout();
        AssertToggle(true, "After a command refresh with hello-panel shown");

        // Once per presentation: showing the shown panel again and a second load for this presentation (as a show
        // during a running load would start) neither call Hello's CreatePanel nor replace the body.
        int DockedBodies() => File.Exists(panelLog) ? File.ReadAllLines(panelLog).Count(line => line == panelId + ":False") : 0;
        var bodiesBefore = DockedBodies();
        var bodyBefore = RightBody();
        var ordinary = _commands.ClassicMenuEntry(toggleCommand) ?? throw new InvalidOperationException("Missing Hello command");
        SmokeAssert(ordinary is { IsEnabled: true, Tag: ClassicMenuInvocation
                { Item.Id: toggleCommand, Item.IsPinned: false, Item.Action: ClassicMenuAction.Dispatch } },
            "The ordinary Hello panel command must show the panel.");
        await _commands.InvokeClassicEntryAsync(ordinary);
        SmokeAssert(panels.IsVisible(panelId), "The ordinary Plugins command hid the panel.");
        await _pluginUi.ShowPluginPanelAsync(SmokeHelloId, panelId);
        var shownChrome = _pluginUi.PluginPanelChromes[PluginPanelLayout.Key(_pluginUi.ShownPluginPanel!)];
        await _pluginUi.LoadPluginPanelBodyAsync(shownChrome, shownChrome.Presentation, detached: false);
        await SmokeDrainAsync(TimeSpan.FromSeconds(10));
        SmokeAssert(DockedBodies() == bodiesBefore && ReferenceEquals(RightBody(), bodyBefore),
            $"A second show or body load of the same presentation built another body: panel.txt has {DockedBodies()} docked "
            + $"bodies, expected {bodiesBefore}; body replaced {!ReferenceEquals(RightBody(), bodyBefore)}");

        // 2. The resize path the grips use: the saved width grows by 40, clamped, and the region follows.
        var widthBefore = _pluginUi.CurrentPluginPanelRightWidth();
        var expectedWidth = UiSettings.NormalizePluginPanelRightWidth(
            PluginPanelLayout.ClampRightWidth(widthBefore + 40, _layout.PanesAndPanelGrid.ActualWidth));
        _pluginUi.ResizePluginPanelBy(40);
        SmokeAssert(Math.Abs(workspace.Settings.PluginPanelRightWidth - expectedWidth) < 0.01,
            $"PluginPanelRightWidth is {workspace.Settings.PluginPanelRightWidth} after +40 from {widthBefore}, expected {expectedWidth}");
        SmokeAssert(Math.Abs(_pluginUi.PluginPanelRightColumn.Width.Value - expectedWidth) < 0.01,
            $"The right panel column is {_pluginUi.PluginPanelRightColumn.Width.Value}, expected {expectedWidth}");
        await WaitAsync(() => Math.Abs(_pluginUi.PluginPanelRightRegion.ActualWidth - expectedWidth) < 1,
            () => $"right region width {_pluginUi.PluginPanelRightRegion.ActualWidth}, expected {expectedWidth}");

        // 3. show-bottom goes through IPluginHost.Panels: the bottom panel shows and the right one hides.
        await _commands.RunAppCommandAsync(showBottomCommand);
        await WaitAsync(() => _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Visible
            && IdOf(_pluginUi.PluginPanelBottomHost.Child) == bottomChromeId
            && IsHelloBody(BodyOf(_pluginUi.PluginPanelBottomHost.Child as FrameworkElement))
            && SmokeLastLine(panelLog) == bottomId + ":False", () => "hello-bottom docked: " + Describe());
        SmokeAssert(_pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelRightRegion.Child is null,
            "The right region still shows a panel next to the bottom one");
        SmokeAssert(panels.IsVisible(bottomId) && !panels.IsVisible(panelId), "IsVisible does not report hello-bottom alone");
        SmokeAssert(Math.Abs(_pluginUi.PluginPanelBottomRegion.Height - _pluginUi.CurrentPluginPanelBottomHeight()) < 0.01,
            $"The bottom region is {_pluginUi.PluginPanelBottomRegion.Height} high, expected {_pluginUi.CurrentPluginPanelBottomHeight()}");
        var bottomChrome = (FrameworkElement)_pluginUi.PluginPanelBottomHost.Child!;
        SmokeAssert(Find<Button>(bottomChrome, bottomChromeId + ".Detach") is null, "The non-detachable bottom panel offers Detach");

        // 4. Show hello-panel again and detach it: one tracked window with a new body; the right region is empty.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed, () => "hello-panel docked again: " + Describe());
        var dockedChrome = (FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!;
        var detach = Find<Button>(dockedChrome, rightId + ".Detach");
        SmokeAssert(detach is not null && AutomationProperties.GetName(detach) == "Detach Hello panel",
            $"{rightId}.Detach is missing or named '{(detach is null ? "" : AutomationProperties.GetName(detach))}'");
        await WaitAsync(() => detach!.IsLoaded, () => "Detach button loaded");
        SmokeInvoke(detach!);
        PluginPanelWindow? window = null;
        await WaitAsync(() => (window = _pluginUi.PluginPanelWindow) is { IsClosed: false } && IsHelloBody(BodyOf(window.Chrome.Root))
            && SmokeLastLine(panelLog) == panelId + ":True", () => "hello-panel window: " + Describe());
        var host = _pluginUi.PluginWindowHostFor(SmokeHelloId) ?? throw new InvalidOperationException("Hello has no window host");
        SmokeAssert(host.OpenWindows.Count == 1 && ReferenceEquals(host.OpenWindows[0], window),
            $"Hello's window host tracks {host.OpenWindows.Count} windows, expected the panel window alone");
        SmokeAssert(window!.Title == "Hello panel", $"The panel window is titled '{window.Title}'");
        SmokeAssert(IdOf(window.Content) == windowId, $"The panel window's content is {IdOf(window.Content)}");
        SmokeAssert(_pluginUi.PluginPanelRightRegion.Child is null && _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed,
            "The right region still holds the detached panel");
        SmokeAssert(panels.IsVisible(panelId), "IsVisible is false for the detached panel");
        var windowBody = BodyOf(window.Chrome.Root)!;
        var grip = Find<Grid>(windowBody, "Hello.PanelGrip");
        SmokeAssert(grip is not null, "Hello.PanelGrip is missing from the detached body");
        var gripType = grip!.GetType();
        var gripContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(gripType.Assembly);
        SmokeAssert(gripType.IsSubclassOf(typeof(Grid)) && gripType.FullName == "SimpleFile.Tests.Fixtures.HelloPlugin.HelloGrip",
            $"Hello.PanelGrip is a {gripType.FullName}, not Hello's Grid subclass");
        SmokeAssert(gripContext is not null && !ReferenceEquals(gripContext, System.Runtime.Loader.AssemblyLoadContext.Default),
            $"HelloGrip was loaded into the {gripContext?.Name ?? "unknown"} load context, not the plugin's");

        // 5. The window's Dock closes it and docks a new body.
        var dock = Find<Button>(window.Chrome.Root, windowId + ".Detach");
        SmokeAssert(dock is not null && AutomationProperties.GetName(dock) == "Dock Hello panel",
            $"{windowId}.Detach is missing or named '{(dock is null ? "" : AutomationProperties.GetName(dock))}'");
        await WaitAsync(() => dock!.IsLoaded, () => "Dock button loaded");
        var detachedWindow = window;
        SmokeInvoke(dock!);
        await WaitAsync(() => detachedWindow.IsClosed && _pluginUi.PluginPanelWindow is null && host.OpenWindows.Count == 0
            && IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && SmokeLastLine(panelLog) == panelId + ":False", () => "hello-panel docked after Dock: " + Describe());
        SmokeAssert(!ReferenceEquals(RightBody(), windowBody), "Dock reused the window's body element");

        // 6. Detach again, open a dialog on the window's XamlRoot, then Disable: the window closes and the gate is free.
        detach = Find<Button>((FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!, rightId + ".Detach");
        await WaitAsync(() => detach!.IsLoaded, () => "Detach button loaded again");
        SmokeInvoke(detach!);
        PluginPanelWindow? again = null;
        await WaitAsync(() => (again = _pluginUi.PluginPanelWindow) is { IsClosed: false } && IsHelloBody(BodyOf(again.Chrome.Root))
            && host.OpenWindows.Count == 1, () => "hello-panel window again: " + Describe());
        var detachedAgain = again!;
        var dialogButton = Find<Button>(BodyOf(detachedAgain.Chrome.Root)!, "Hello.PanelDialog");
        SmokeAssert(dialogButton is not null, "Hello.PanelDialog is missing");
        await WaitAsync(() => dialogButton!.IsLoaded && dialogButton.XamlRoot is not null, () => "Hello.PanelDialog loaded");
        SmokeInvoke(dialogButton!);
        await SmokeOpenDialogAsync(dialogButton!.XamlRoot!, "Hello panel dialog");
        SmokeAssert(DialogHost.IsDialogOpen, "The panel dialog does not hold the dialog gate");
        SmokeAssert(_window.Content?.XamlRoot is not { } mainRoot
            || !VisualTreeHelper.GetOpenPopupsForXamlRoot(mainRoot).Select(popup => popup.Child).OfType<ContentDialog>()
                .Any(item => Equals(item.Title, "Hello panel dialog")),
            "The detached panel's dialog opened on the main window");

        await manager.DisableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitAsync(() => detachedAgain.IsClosed && host.OpenWindows.Count == 0 && !DialogHost.IsDialogOpen && NothingShown(),
            () => $"after the disable: window closed {detachedAgain.IsClosed}, tracked {host.OpenWindows.Count}, "
                + $"dialog gate held {DialogHost.IsDialogOpen}, " + Describe());
        SmokeAssert(!panels.IsVisible(panelId), "IsVisible is true after the disable");
        await WaitAsync(() => SmokeLastLine(dialogLog) == "panel:None", () => $"dialog.txt ends '{SmokeLastLine(dialogLog)}'");
        await manager.EnableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitAsync(() => _pluginUi.PluginPanels.Any(panel => panel.PluginId == SmokeHelloId && panel.PanelId == panelId),
            () => "Hello's panels after the re-enable: " + string.Join(", ", _pluginUi.PluginPanels.Select(PluginPanelLayout.Key)));
        var record = manager.Plugins.FirstOrDefault(item => item.Id == SmokeHelloId);
        SmokeAssert(record?.State == PluginState.Enabled, $"Hello is {record?.State} after re-enable: {record?.Error}");
        await WaitAsync(() => ToggleEntry() is { } rebuilt && AutomationProperties.GetName(rebuilt) == "Show Hello panel",
            () => "Hello's pin after the re-enable: " + DescribeToggle());
        AssertToggle(false, "After the re-enable");
        await _commands.InvokeClassicEntryAsync(originalPin);
        SmokeAssert(NothingShown(), "A pin captured before plugin replacement opened the new panel.");
        _layout.MessageBar.IsOpen = false;

        // 7. Shown again it opens docked, not in a window; Close hides it.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && _pluginUi.PluginPanelWindow is null, () => "hello-panel docked after the re-enable: " + Describe());
        SmokeAssert((_pluginUi.PluginWindowHostFor(SmokeHelloId)?.OpenWindows.Count ?? 0) == 0, "A panel window is open after the re-enable");
        // A plugin can retain an old service while its queued requests are still outstanding.
        // Even when the IDs match, that service must not modify the new runtime's panel.
        var retired = panels;
        panels = _pluginUi.CreatePluginPanels(SmokeHelloId);
        SmokeAssert(!retired.IsVisible(panelId), "A retired runtime can see the new panel.");
        retired.Hide(panelId);
        var rejected = false;
        try { await retired.ShowAsync(bottomId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (InvalidOperationException) { rejected = true; }
        SmokeAssert(rejected && panels.IsVisible(panelId) && IsHelloBody(RightBody()),
            "A retired runtime changed the replacement panel.");
        SmokeAssert(panels.IsVisible(panelId), "IsVisible is false for the shown panel");
        var close = Find<Button>((FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!, rightId + ".Close");
        SmokeAssert(close is not null && AutomationProperties.GetName(close) == "Close Hello panel",
            $"{rightId}.Close is missing or named '{(close is null ? "" : AutomationProperties.GetName(close))}'");
        await WaitAsync(() => close!.IsLoaded, () => "Close button loaded");
        SmokeInvoke(close!);
        await WaitAsync(NothingShown, () => "after Close: " + Describe());
        SmokeAssert(!panels.IsVisible(panelId), "IsVisible is true after Close");
        AssertToggle(false, "After Close");

        // 8. Resolve a fresh native pin after each change to the panel.
        await _commands.InvokeClassicEntryAsync(ToggleEntry()!);
        await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody()) && panels.IsVisible(panelId),
            () => "hello-panel from its Plugins pin: " + Describe());
        AssertToggle(true, "After the pin showed hello-panel");
        await _commands.InvokeClassicEntryAsync(ToggleEntry()!);
        await WaitAsync(NothingShown, () => "after the pin hid hello-panel: " + Describe());
        AssertToggle(false, "After the pin hid hello-panel");
        SmokeAssert(!File.Exists(commandsLog) || !File.ReadAllLines(commandsLog).Contains(toggleCommand),
            "Hello's command handler received the panel command from Plugins");
        return panelId + "," + bottomId;
    }

    private static async Task<ContentDialog> SmokeOpenDialogAsync(XamlRoot root, string title, int timeoutSeconds = 10)
    {
        ContentDialog? dialog;
        var opening = Stopwatch.StartNew();
        while ((dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child).OfType<ContentDialog>()
            .FirstOrDefault(item => Equals(item.Title, title) && item.IsLoaded
                && SmokeFindDialogButton(item, "CloseButton") is not null)) is null)
        {
            SmokeAssert(opening.Elapsed < TimeSpan.FromSeconds(timeoutSeconds), $"The dialog '{title}' did not open within {timeoutSeconds} s");
            await Task.Delay(25);
        }

        // Held to the rules for what a dialog shows before the scenario goes on, which may close it at once.
        await SmokeHoldDialogAsync(dialog);
        return dialog;
    }

    // The dialog content can include an InfoBar with its own CloseButton,
    // even when the bar is collapsed. Only the dialog's command row owns Cancel.
    private static Button? SmokeFindDialogButton(ContentDialog dialog, string name) =>
        SmokeDescendants<Button>(dialog).FirstOrDefault(button =>
            button.Name == name && VisualTreeHelper.GetParent(button) is Grid { Name: "CommandSpace" });

    private static Button SmokeDialogButton(ContentDialog dialog, string name) =>
        SmokeFindDialogButton(dialog, name)
            ?? throw new InvalidOperationException($"The dialog '{dialog.Title}' has no {name} in its command row");

    /// <summary>Closes a dialog through its Close button's automation peer, as a user would.</summary>
    private static void SmokeCloseDialog(ContentDialog dialog) =>
        SmokeInvoke(SmokeDialogButton(dialog, "CloseButton"));

    private static string? SmokeLastLine(string path) =>
        File.Exists(path) ? File.ReadAllLines(path).LastOrDefault(line => line.Length > 0) : null;

    /// <summary>The panels and content of a code-built tree, without waiting for layout to realize it.</summary>
    private static IEnumerable<T> SmokeLogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        IEnumerable<DependencyObject> children = root switch
        {
            Panel panel => panel.Children,
            Border { Child: { } child } => [child],
            ContentPresenter { Content: DependencyObject content } => [content],
            ContentControl { Content: DependencyObject content } => [content],
            _ => [],
        };
        foreach (var child in children)
        {
            if (child is T match) yield return match;
            foreach (var descendant in SmokeLogicalDescendants<T>(child)) yield return descendant;
        }
    }

    private const string SevenZipPluginId = "com.sumafile.sevenzip";
    private const string SevenZipEngine = "plugin:" + SevenZipPluginId;
    private const string SevenZipNote = "7-Zip support requires the SumaFile 7-Zip plugin.";
    private const string SevenZipOverrideKey = "plugin." + SevenZipPluginId + ".binaryOverride";
    private const string SevenZipUnicodeFolder = "café 資料";
    private const string SevenZipLiteralFile = "literal [brackets] & spaces.txt";

    // The files scripts/smoke-winui-ui.ps1 packs into sample.7z, relative to <archives>\fixture, '/'-separated.
    private static readonly string[] SevenZipFixtureFiles = ["docs/a.txt", SevenZipUnicodeFolder + "/hello.txt", SevenZipLiteralFile];

    /// <summary>
    /// The 7-Zip plugin end to end. "with": the bundled com.sumafile.sevenzip is trusted through bundled.json and
    /// serves .7z listing, browsing, mutation, Transfers-row create and extract, Cancel, and its binaryOverride
    /// setting. "none": .7z is unavailable everywhere with the plugin note.
    /// </summary>
    private async Task SmokeSevenZipAsync(List<object> results, string mode)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("The workspace is not available");
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("File operations are not available");
        var archives = SmokeArchivesRoot();
        var sample = Path.Combine(archives, "sample.7z");
        var fixture = Path.Combine(archives, "fixture");
        if (mode == "none")
        {
            await SmokeSevenZipUnavailableAsync(results, workspace, fileOps, sample);
            return;
        }

        // 1. Discovered from the install root, Enabled through bundled.json alone, backend running.
        var manager = _pluginUi.Plugins ?? throw new InvalidOperationException("Plugin manager was not created");
        var installRoot = PluginDiscovery.InstallRoot();
        PluginRecord? record = null;
        await SmokeWaitWithinAsync(
            () => Task.FromResult((record = manager.Plugins.FirstOrDefault(item => item.Id == SevenZipPluginId)) is { BackendRunning: true }),
            TimeSpan.FromSeconds(15),
            () => record is null
                ? $"{SevenZipPluginId} was not discovered under {installRoot}"
                : $"{SevenZipPluginId} backend is not running ({record.State}: {record.Error})");
        SmokeAssert(record!.State == PluginState.Enabled, $"{SevenZipPluginId} is {record.State}, expected Enabled: {record.Error}");
        SmokeAssert(SmokeSameFolder(record.Discovered.Root, installRoot),
            $"{SevenZipPluginId} was discovered in {record.Discovered.Root}, expected the install root {installRoot}");
        var approvalsPath = PluginApprovalStore.DefaultPath();
        var approvals = File.Exists(approvalsPath) ? await File.ReadAllTextAsync(approvalsPath) : "";
        SmokeAssert(!approvals.Contains(SevenZipPluginId, StringComparison.OrdinalIgnoreCase),
            $"{approvalsPath} holds a record for {SevenZipPluginId}; bundled trust must not write one");

        // 2. The service serves .7z through the plugin, and the UI recognizes it.
        ArchiveFormatCapability? row = null;
        await SmokeWaitWithinAsync(
            async () => (row = await SmokeSevenZipRowAsync(fileOps)) is { Engine: SevenZipEngine } && ArchivePaths.IsArchiveFile("x.7z"),
            TimeSpan.FromSeconds(15),
            () => $".7z is not served by {SevenZipEngine}: {SmokeDescribe(row)}, IsArchiveFile={ArchivePaths.IsArchiveFile("x.7z")}");
        SmokeAssert(row!.CanList && row.CanExtract && row.CanCreate && row.CanModify && row.Note is null,
            $"Unexpected .7z capabilities: {SmokeDescribe(row)}");

        // 3. The listing names every fixture file exactly.
        var listed = SmokeArchiveFiles(await fileOps.ListArchiveAsync(sample));
        SmokeAssertNames(listed, SmokeExpectedFiles(""), "sample.7z listing");

        // 4. Browse into the archive, into folders inside it, and open it from its parent folder.
        SmokeAssertNames(await SmokePaneNamesAsync(sample), ["docs", SevenZipUnicodeFolder, SevenZipLiteralFile], "pane listing of sample.7z");
        SmokeAssertNames(await SmokePaneNamesAsync(Path.Combine(sample, "docs")), ["a.txt"], "pane listing of sample.7z\\docs");
        SmokeAssertNames(await SmokePaneNamesAsync(Path.Combine(sample, SevenZipUnicodeFolder)), ["hello.txt"],
            $"pane listing of sample.7z\\{SevenZipUnicodeFolder}");
        await SmokePaneNamesAsync(archives);
        var archiveEntry = workspace.Primary.Entries.ToArray()
            .FirstOrDefault(entry => string.Equals(entry.Name, "sample.7z", StringComparison.OrdinalIgnoreCase));
        SmokeAssert(archiveEntry is not null, $"sample.7z is not listed in {archives}");
        await workspace.OpenEntryAsync(archiveEntry!, PaneId.Primary);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(PathRules.PathsEqual(workspace.Primary.Path, sample) && !workspace.Primary.ListingInProgress
                && workspace.Primary.Entries.Count == 3),
            TimeSpan.FromSeconds(15),
            () => $"Opening sample.7z left the pane at {workspace.Primary.Path} ({workspace.Primary.Entries.Count} entries, error '{workspace.ErrorMessage}')");

        // 5. Mutate inside the archive.
        await fileOps.CreateFolderAsync(sample, "smoke-folder");
        var afterFolder = await fileOps.ListArchiveAsync(sample);
        SmokeAssert(afterFolder.Entries.Any(entry => entry.IsDir && SmokeEntryPath(entry) == "smoke-folder"),
            "The listing after creating smoke-folder does not show it: " + string.Join(", ", afterFolder.Entries.Select(SmokeEntryPath)));
        await workspace.RefreshAsync(PaneId.Primary);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(!workspace.Primary.ListingInProgress && workspace.Primary.Entries.Any(entry => entry.Name == "smoke-folder")),
            TimeSpan.FromSeconds(15),
            () => "The pane re-list of sample.7z does not show smoke-folder");

        // 6. Create as a Transfers row.
        var created = Path.Combine(archives, "created.7z");
        var createRow = SmokeEnqueueArchiveTransfer("Creating created.7z", created,
            (progress, started, token) => fileOps.CreateArchiveTrackedAsync([fixture], created, "7z", progress, started, token), archives);
        await SmokeAwaitRowAsync(createRow, TimeSpan.FromSeconds(120), "create created.7z");
        SmokeAssert(createRow.Status == TransferOperationStatus.Completed && createRow.ProgressPercent >= 100,
            $"create created.7z ended {createRow.Status} at {createRow.ProgressPercent}%: {createRow.ErrorMessage}");
        var createdFiles = SmokeArchiveFiles(await fileOps.ListArchiveAsync(created));
        SmokeAssertNames(createdFiles, SmokeExpectedFiles("fixture/"), "created.7z listing");

        // 7. Extract as a Transfers row; the bytes match the fixture.
        var extracted = Path.Combine(archives, "extracted");
        var extractRow = SmokeEnqueueArchiveTransfer("Extracting sample.7z", extracted,
            (progress, started, token) => fileOps.ExtractArchiveTrackedAsync(sample, extracted, progress, started, token), extracted);
        await SmokeAwaitRowAsync(extractRow, TimeSpan.FromSeconds(120), "extract sample.7z");
        SmokeAssert(extractRow.Status == TransferOperationStatus.Completed,
            $"extract sample.7z ended {extractRow.Status}: {extractRow.ErrorMessage}");
        foreach (var file in SevenZipFixtureFiles)
        {
            var expected = await File.ReadAllBytesAsync(Path.Combine(fixture, file));
            var actualPath = Path.Combine(extracted, file);
            SmokeAssert(File.Exists(actualPath), $"Extract did not write {actualPath}");
            var actual = await File.ReadAllBytesAsync(actualPath);
            SmokeAssert(expected.AsSpan().SequenceEqual(actual), $"Extracted bytes differ: {actualPath}");
        }

        // 8. Cancel a long create from its Transfers row.
        var bigFolder = Path.Combine(archives, "big");
        Directory.CreateDirectory(bigFolder);
        var bigFile = Path.Combine(bigFolder, "random.bin");
        await Task.Run(() =>
        {
            using var stream = File.Create(bigFile);
            var buffer = new byte[1 << 20];
            for (var index = 0; index < 256; index++)
            {
                Random.Shared.NextBytes(buffer);
                stream.Write(buffer);
            }
        });
        var big = Path.Combine(archives, "big.7z");
        var cancelRow = SmokeEnqueueArchiveTransfer("Creating big.7z", big,
            (progress, started, token) => fileOps.CreateArchiveTrackedAsync([bigFolder], big, "7z", progress, started, token), archives);
        // The service hands the row its id with a 0/0 "running" update before the engine runs, so a Cancel
        // sent then can stop the create in the service before the plugin sees it. Cancel only once 7za itself
        // reports progress: a non-zero percent needs a plugin update with a known total, and the plugin sends
        // those only while it runs the create, after 7za has started.
        int[] runningSevenZa = [];
        await SmokeWaitWithinAsync(
            () =>
            {
                if (cancelRow.IsTerminal) return Task.FromResult(true);
                if (cancelRow.OperationId is null || cancelRow.ProgressPercent <= 0) return Task.FromResult(false);
                runningSevenZa = SmokeProcessIdsUnder("7za", installRoot);
                return Task.FromResult(runningSevenZa.Length > 0);
            },
            TimeSpan.FromSeconds(60),
            () => $"create big.7z before Cancel: {cancelRow.Status}, id {cancelRow.OperationId ?? "none"}, "
                + $"{cancelRow.ProgressPercent}%, 7za under {installRoot}: {SmokeProcessIdsUnder("7za", installRoot).Length}");
        SmokeAssert(!cancelRow.IsTerminal, $"create big.7z ended {cancelRow.Status} before Cancel: {cancelRow.ErrorMessage}");
        var cancelledAtPercent = cancelRow.ProgressPercent;
        _transfers.Transfer!.Cancel(cancelRow);
        await SmokeAwaitRowAsync(cancelRow, TimeSpan.FromSeconds(30), "cancel big.7z");
        SmokeAssert(cancelRow.Status == TransferOperationStatus.Cancelled, $"create big.7z ended {cancelRow.Status}: {cancelRow.ErrorMessage}");
        // The backend kills and waits for 7za before it answers the cancelled create.
        var survivors = SmokeProcessIdsUnder("7za", installRoot).Intersect(runningSevenZa).ToArray();
        SmokeAssert(survivors.Length == 0, $"Cancel left 7za running: {string.Join(", ", survivors)}");
        SmokeAssert(!File.Exists(big), "Cancel left big.7z behind");
        var leftovers = Directory.EnumerateFileSystemEntries(archives, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).Contains(".simplefile-new-", StringComparison.Ordinal)).ToArray();
        SmokeAssert(leftovers.Length == 0, "Cancel left staging files: " + string.Join(", ", leftovers));
        File.Delete(bigFile);

        // 9. binaryOverride, which the backend reads through the host on every operation.
        var where = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe");
        SmokeAssert(File.Exists(where), $"{where} is missing");
        string overrideOutcome;
        await fileOps.SetSettingAsync(SevenZipOverrideKey, where);
        try
        {
            try
            {
                var overridden = await fileOps.ListArchiveAsync(sample);
                SmokeAssert(overridden.Entries.Count == 0,
                    $"binaryOverride {where} was ignored: the listing returned {overridden.Entries.Count} entries");
                overrideOutcome = "zero entries";
            }
            catch (IpcException exception)
            {
                overrideOutcome = "failed: " + exception.Message;
            }
        }
        finally
        {
            await fileOps.SetSettingAsync(SevenZipOverrideKey, "");
        }

        SmokeAssertNames(SmokeArchiveFiles(await fileOps.ListArchiveAsync(sample)), SmokeExpectedFiles(""),
            "sample.7z listing after clearing binaryOverride");

        _transfers.Transfer.ClearCompleted();
        _transfers.CloseTransferProgressWindow();
        results.Add(new
        {
            scenario = "sevenzip",
            mode,
            engine = row.Engine,
            discoveredFrom = record.Discovered.Root,
            files = listed.Length,
            createdFiles = createdFiles.Length,
            cancelled = cancelRow.Status.ToString(),
            cancelledAtPercent,
            cancelled7zaPids = runningSevenZa,
            binaryOverride = overrideOutcome,
            passed = true,
        });
    }

    private async Task SmokeSevenZipUnavailableAsync(List<object> results, ExplorerWorkspace workspace, FileOperationService fileOps, string sample)
    {
        var capabilities = await fileOps.GetArchiveCapabilitiesAsync();
        var row = await SmokeSevenZipRowAsync(fileOps);
        SmokeAssert(row is { Engine: "unavailable", CanList: false, CanExtract: false, CanCreate: false, CanModify: false, Note: SevenZipNote },
            $"Unexpected .7z row without the plugin: {SmokeDescribe(row)}");
        SmokeAssert(!ArchivePaths.IsArchiveFile("x.7z"), "ArchivePaths recognizes .7z without the plugin");
        SmokeAssert(!WorkspaceNavigationController.IsSupportedArchivePath("x.7z"), "Navigation browses .7z without the plugin");
        string? listError = null;
        try
        {
            await fileOps.ListArchiveAsync(sample);
        }
        catch (IpcException exception)
        {
            listError = exception.Message;
        }

        SmokeAssert(listError == SevenZipNote, $"Listing sample.7z without the plugin gave '{listError}', expected the plugin note");
        await workspace.NavigatePaneAsync(PaneId.Primary, sample);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(!workspace.Primary.ListingInProgress
                && (workspace.ErrorMessage ?? "").Contains(SevenZipNote, StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15),
            () => $"The pane at sample.7z shows '{workspace.ErrorMessage}', expected the plugin note");
        var creatable = capabilities.Formats.Where(format => format.CanCreate).ToArray();
        SmokeAssert(!creatable.Any(format => string.Equals(format.Format, "7z", StringComparison.OrdinalIgnoreCase)
                || string.Equals(format.Extension, ".7z", StringComparison.OrdinalIgnoreCase)),
            "Create formats include 7z without the plugin: " + string.Join(", ", creatable.Select(format => format.Format)));
        results.Add(new { scenario = "sevenzip", mode = "none", engine = row!.Engine, note = row.Note, passed = true });
    }

    /// <summary>
    /// The 7-Zip backend dies while a pane is inside a .7z: the plugin faults, .7z becomes unavailable and the
    /// pane shows the note, all with no user action. A restart brings the pane's listing back, also unprompted.
    /// </summary>
    private async Task SmokeSevenZipBackendLossAsync(List<object> results)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("The workspace is not available");
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("File operations are not available");
        var manager = _pluginUi.Plugins ?? throw new InvalidOperationException("Plugin manager was not created");
        var docs = Path.Combine(SmokeArchivesRoot(), "sample.7z", "docs");
        SmokeAssertNames(await SmokePaneNamesAsync(docs), ["a.txt"], "pane listing of sample.7z\\docs before the kill");

        var installRoot = PluginDiscovery.InstallRoot();
        var killed = new List<int>();
        foreach (var pid in SmokeProcessIdsUnder("sumafile-sevenzip-backend", installRoot))
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
            process.WaitForExit(5000);
            killed.Add(pid);
        }

        SmokeAssert(killed.Count == 1, $"Expected one 7-Zip backend under {installRoot}, killed {killed.Count}");
        PluginRecord? record = null;
        ArchiveFormatCapability? row = null;
        await SmokeWaitWithinAsync(
            async () =>
            {
                record = manager.Plugins.FirstOrDefault(item => item.Id == SevenZipPluginId);
                row = await SmokeSevenZipRowAsync(fileOps);
                return record is { State: PluginState.Faulted }
                    && row is { Engine: "unavailable", Note: SevenZipNote }
                    && PathRules.PathsEqual(workspace.Primary.Path, docs)
                    && !workspace.Primary.ListingInProgress
                    && workspace.Primary.Entries.Count == 0
                    && (workspace.ErrorMessage ?? "").Contains(SevenZipNote, StringComparison.Ordinal);
            },
            TimeSpan.FromSeconds(15),
            () => $"After the kill: plugin {record?.State}, .7z {SmokeDescribe(row)}, pane {workspace.Primary.Path} "
                + $"with {workspace.Primary.Entries.Count} entries, error '{workspace.ErrorMessage}'");
        var faulted = record!.State.ToString();

        await manager.RestartBackendAsync(SevenZipPluginId, _pluginUi.PluginToken);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(manager.Plugins.FirstOrDefault(item => item.Id == SevenZipPluginId) is { BackendRunning: true }
                && PathRules.PathsEqual(workspace.Primary.Path, docs)
                && !workspace.Primary.ListingInProgress
                && workspace.Primary.Entries.Any(entry => entry.Name == "a.txt")
                && !(workspace.ErrorMessage ?? "").Contains(SevenZipNote, StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15),
            () => $"After the restart: backend running {manager.Plugins.FirstOrDefault(item => item.Id == SevenZipPluginId)?.BackendRunning}, "
                + $"pane {workspace.Primary.Path} with {workspace.Primary.Entries.Count} entries, error '{workspace.ErrorMessage}'");
        results.Add(new { scenario = "sevenzip-backend-loss", mode = "with", killedPid = killed[0], faulted, passed = true });
    }

    /// <summary>
    /// The service dies; after the reconnect the new service serves .7z through the plugin again, and the remote and
    /// Git backends (the App's own clients) survive it, with repo decorated again once listed through the new service.
    /// </summary>
    private async Task SmokeServiceReconnectAsync(List<object> results)
    {
        var host = _files.SettingsHost;
        var edit = host.ShowSettingsAsync();
        try
        {
            await SmokeWaitAsync(() => host.OpenSettingsWindow is { IsShown: true, Content: FrameworkElement { IsLoaded: true } },
                "open Settings before the service restart");
            var page = (FrameworkElement)host.OpenSettingsWindow!.Content;
            var labels = (ToggleSwitch)page.FindName("ShowTagsSwitch");
            var desired = !labels.IsOn;
            labels.IsOn = desired;
            await SmokeRestartServiceAsync(results);
            SmokeInvoke((Button)page.FindName("SaveButton"));
            await edit.WaitAsync(TimeSpan.FromSeconds(15));
            var current = _session.Workspace!;
            SmokeAssert(current.Settings.ShowTags == desired &&
                await current.FileOps!.GetSettingAsync("sidebar.showTags") == (desired ? "true" : "false"),
                "A service restart lost the Settings save in the current workspace or its store.");
            results.Add(new { scenario = "settings-reconnect", passed = true });
        }
        finally { host.CloseSettingsWindow(); }
    }

    private async Task SmokeRestartServiceAsync(List<object> results)
    {
        var backend = _session.Backend ?? throw new InvalidOperationException("The backend session is not available");
        var folder = SmokeArchivesRoot();
        var sample = Path.Combine(folder, "sample.7z");
        _session.Workspace!.ActivatePane(PaneId.Primary);
        await SmokePaneNamesAsync(folder);
        bool WatchingFolder() => _session.WatchedPath is { } path && PathRules.PathsEqual(path, folder);
        await SmokeWaitAsync(WatchingFolder, "the folder watch before service restart");
        var before = backend.ReconnectCount;
        var pid = backend.ServiceProcessId ?? throw new InvalidOperationException("The service process id is unknown");
        // The remote backend is the App's own client, not the service's: a service restart must leave it alone.
        var installRoot = PluginDiscovery.InstallRoot();
        var remoteBackends = SmokeProcessIdsUnder(SmokeRemoteBackendName, installRoot);
        SmokeAssert(remoteBackends.Length == 1, $"Expected one {SmokeRemoteBackendName} under {installRoot} before the service kill, found {remoteBackends.Length}");
        var gitBackends = await SmokeGitBackendsBeforeServiceKillAsync(installRoot);
        var pending = await SmokeQueueBeforeDisconnectAsync();
        var watches = _session.WatchesEstablished;
        using (var service = Process.GetProcessById(pid))
        {
            service.Kill();
            service.WaitForExit(5000);
        }

        await SmokeWaitWithinAsync(
            () => Task.FromResult(backend.ReconnectCount > before),
            TimeSpan.FromSeconds(30),
            () => $"ReconnectCount stayed {backend.ReconnectCount} after the service was killed");
        ArchiveFormatCapability? row = null;
        string[] files = [];
        await SmokeWaitWithinAsync(
            async () =>
            {
                if (_session.Workspace?.FileOps is not { } fileOps) return false;
                row = await SmokeSevenZipRowAsync(fileOps);
                if (row is not { Engine: SevenZipEngine }) return false;
                files = SmokeArchiveFiles(await fileOps.ListArchiveAsync(sample));
                return true;
            },
            TimeSpan.FromSeconds(30),
            () => $"After the reconnect: .7z {SmokeDescribe(row)}");
        SmokeAssertNames(files, SmokeExpectedFiles(""), "sample.7z listing after the reconnect");
        await SmokeWaitAsync(() => _session.WatchesEstablished > watches && WatchingFolder(),
            "the new service to watch the same folder without navigating again");
        var remoteAfter = SmokeProcessIdsUnder(SmokeRemoteBackendName, installRoot);
        SmokeAssert(remoteAfter.SequenceEqual(remoteBackends),
            $"The service restart changed {SmokeRemoteBackendName} from [{string.Join(", ", remoteBackends)}] to [{string.Join(", ", remoteAfter)}]");
        var remote = _pluginUi.Plugins?.Plugins.FirstOrDefault(item => item.Id == SmokeRemoteId);
        SmokeAssert(remote?.State == PluginState.Enabled, $"{SmokeRemoteId} is {remote?.State} after the service restart: {remote?.Error}");
        await SmokeGitAfterServiceReconnectAsync(installRoot, gitBackends);
        await SmokeRetryAfterDisconnectAsync(pending);
        results.Add(new
        {
            scenario = "service-reconnect",
            mode = "with",
            killedPid = pid,
            servicePid = backend.ServiceProcessId,
            reconnectCount = backend.ReconnectCount,
            recoveredTransfers = pending.Count,
            remoteBackendPid = remoteBackends[0],
            gitBackendPid = gitBackends[0],
            files = files.Length,
            passed = true,
        });
    }

    private static string SmokeArchivesRoot()
    {
        var archives = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_ARCHIVES");
        SmokeAssert(!string.IsNullOrWhiteSpace(archives) && File.Exists(Path.Combine(archives, "sample.7z")),
            $"SUMAFILE_SMOKE_ARCHIVES does not hold sample.7z: '{archives}'");
        return Path.GetFullPath(archives!);
    }

    private static async Task<ArchiveFormatCapability?> SmokeSevenZipRowAsync(FileOperationService fileOps)
    {
        var rows = (await fileOps.GetArchiveCapabilitiesAsync()).Formats
            .Where(format => string.Equals(format.Extension, ".7z", StringComparison.OrdinalIgnoreCase)).ToArray();
        SmokeAssert(rows.Length <= 1, $"The capabilities hold {rows.Length} .7z rows");
        return rows.FirstOrDefault();
    }

    private static string SmokeDescribe(ArchiveFormatCapability? row) => row is null
        ? "no .7z row"
        : $"engine {row.Engine}, list {row.CanList}, extract {row.CanExtract}, create {row.CanCreate}, modify {row.CanModify}, note '{row.Note}'";

    private static string SmokeEntryPath(ArchiveEntry entry) => entry.Path.Replace('\\', '/').Trim('/');

    private static string[] SmokeArchiveFiles(ArchiveInfo info) =>
        [.. info.Entries.Where(entry => !entry.IsDir).Select(SmokeEntryPath)];

    private static string[] SmokeExpectedFiles(string prefix) => [.. SevenZipFixtureFiles.Select(file => prefix + file)];

    private static void SmokeAssertNames(IEnumerable<string> actual, IEnumerable<string> expected, string what)
    {
        var actualSorted = actual.Order(StringComparer.Ordinal).ToArray();
        var expectedSorted = expected.Order(StringComparer.Ordinal).ToArray();
        SmokeAssert(actualSorted.SequenceEqual(expectedSorted, StringComparer.Ordinal),
            $"{what}: got [{string.Join(" | ", actualSorted)}], expected [{string.Join(" | ", expectedSorted)}]");
    }

    private async Task<string[]> SmokePaneNamesAsync(string path)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("The workspace is not available");
        await workspace.NavigatePaneAsync(PaneId.Primary, path);
        await SmokeWaitWithinAsync(
            () => Task.FromResult(PathRules.PathsEqual(workspace.Primary.Path, path) && !workspace.Primary.ListingInProgress),
            TimeSpan.FromSeconds(30),
            () => $"Listing {path}: the pane is at {workspace.Primary.Path}, error '{workspace.ErrorMessage}'");
        return [.. workspace.Primary.Entries.ToArray().Select(entry => entry.Name)];
    }

    private TransferOperationViewModel SmokeEnqueueArchiveTransfer(
        string title,
        string detail,
        Func<IProgress<ProgressUpdate>, Action<string>, CancellationToken, Task> run,
        string refreshPath)
    {
        var row = _transfers.EnqueueArchiveTransfer(new ArchiveTransferRequest(title, detail, run, [refreshPath]));
        SmokeAssert(row is not null, $"{title}: no Transfers row was created");
        return row!;
    }

    private static async Task SmokeAwaitRowAsync(TransferOperationViewModel row, TimeSpan timeout, string what)
    {
        try
        {
            await row.CompletionTask.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"UI smoke timed out after {timeout.TotalSeconds:0} s: {what} is {row.Status} at {row.ProgressPercent}%");
        }
    }

    private async Task SmokeDrainAsync(TimeSpan timeout, int turns = 1)
    {
        for (var pass = 0; pass < turns; pass++)
        {
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SmokeAssert(_window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => drained.TrySetResult()), "Window closed while waiting for UI work.");
            await drained.Task.WaitAsync(timeout);
        }
    }

    private static async Task SmokeWaitWithinAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<string> describe)
    {
        var timer = Stopwatch.StartNew();
        string? lastError = null;
        while (true)
        {
            bool met;
            try
            {
                met = await condition();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                met = false;
                lastError = exception.Message;
            }

            if (met) return;
            if (timer.Elapsed > timeout)
            {
                throw new TimeoutException($"UI smoke timed out after {timeout.TotalSeconds:0} s: {describe()}"
                    + (lastError is null ? "" : $" (last error: {lastError})"));
            }

            await Task.Delay(50);
        }
    }

    /// <summary>The ids of the running <paramref name="name"/> processes whose image lies under <paramref name="folder"/>.</summary>
    private static int[] SmokeProcessIdsUnder(string name, string folder)
    {
        var ids = new List<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                string? file;
                try
                {
                    file = process.MainModule?.FileName;
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    continue;
                }

                if (file is not null && SmokeIsUnder(file, folder)) ids.Add(process.Id);
            }
        }

        return [.. ids];
    }

    private static string SmokeFolderKey(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SmokeSameFolder(string left, string right) =>
        string.Equals(SmokeFolderKey(left), SmokeFolderKey(right), StringComparison.OrdinalIgnoreCase);

    private static bool SmokeIsUnder(string path, string folder) =>
        SmokeFolderKey(path).StartsWith(SmokeFolderKey(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static async Task SmokeWaitAsync(Func<bool> condition, string stage)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException($"UI smoke timed out: {stage}");
            await Task.Delay(25);
        }
    }

    private static void SmokeAssert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// Whether <paramref name="element"/> is shown inside <paramref name="root"/>: it has a size, and it and every
    /// element above it up to <paramref name="root"/> are visible. <see cref="SmokeDescendants{T}"/> also finds the
    /// controls of a collapsed panel.
    /// </summary>
    private static bool SmokeShown(FrameworkElement element, DependencyObject root)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        for (DependencyObject? at = element; at is not null && !ReferenceEquals(at, root); at = VisualTreeHelper.GetParent(at))
        {
            if (at is UIElement { Visibility: not Visibility.Visible }) return false;
        }
        return true;
    }

    private static IEnumerable<T> SmokeDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in SmokeDescendants<T>(child)) yield return descendant;
        }
    }

    private static async Task SmokeCheckListAsync(ListView list, bool baseline)
    {
        var scroll = SmokeDescendants<ScrollViewer>(list).First();
        foreach (var fraction in new[] { 0.0, .5, 1.0, 0.0 })
        {
            scroll.ChangeView(null, scroll.ScrollableHeight * fraction, null, disableAnimation: true);
            await Task.Delay(120);
            (ListViewItem item, Rect bounds)[] Visible() => SmokeDescendants<ListViewItem>(list).Where(item => item.ActualHeight > 0)
                .Select(item => (item, bounds: item.TransformToVisual(list).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight))))
                .Where(row => row.bounds.Bottom > 0 && row.bounds.Top < list.ActualHeight)
                .OrderBy(row => row.bounds.Top).ThenBy(row => row.bounds.Left).ToArray();
            // A slow machine may not have built the rows at the new position 120 ms after the scroll.
            await SmokeWaitAsync(() => Visible().Length > 0, "visible rows after scrolling");
            if (list.ItemsSource is VirtualFileRows)
            {
                var deadline = Stopwatch.StartNew();
                while (Visible().Any(row => row.item.Content is FileRow { IsPending: true }))
                {
                    if (deadline.Elapsed.TotalSeconds > 6) throw new InvalidOperationException(
                        $"A virtual row did not load at {fraction}, offset {scroll.VerticalOffset}, first {list.IndexFromContainer(Visible()[0].item)}");
                    await Task.Delay(20);
                }
            }
            var items = Visible();
            for (var index = 1; index < items.Length; index++)
            {
                var previous = items[index - 1].bounds;
                var current = items[index].bounds;
                SmokeAssert(current.Top >= previous.Bottom - 1 || current.Left >= previous.Right - 1, "Rows overlap after scrolling/resizing");
            }
            if (!baseline) SmokeAssert(SmokeDescendants<ListViewItem>(list).Count() < 1000, "Too many realized row containers");
        }
        if (list.ItemsSource is VirtualFileRows && list.Items[^1] is FileRow { IsPending: true })
        {
            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            await SmokeWaitAsync(() => list.Items[^1] is FileRow { IsPending: false }, "last virtual row");
        }
        var target = list.Items[^1];
        list.SelectedItem = target;
        list.ScrollIntoView(target);
        await SmokeWaitAsync(() => list.ContainerFromItem(target) is ListViewItem, "the last selected item to scroll into view");
        SmokeAssert(ReferenceEquals(list.SelectedItem, target), "Selection was lost while recycling containers");
    }

    /// <summary>The list inside a Details view, once the view has built it: switching to Details builds it a moment later.</summary>
    private static async Task<ListView> SmokeDetailsListAsync(DependencyObject details)
    {
        await SmokeWaitAsync(() => SmokeDescendants<ListView>(details).Any(), "the Details list to be built");
        return SmokeDescendants<ListView>(details).Single();
    }
}
#endif
