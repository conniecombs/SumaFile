using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The window-side fixes after the code audit of 2026-12-05 (docs/CODEBASE_AUDIT_2026-12-05.md). The windows are
/// WinUI code that cannot run in a test, so most of these read the source.
/// </summary>
public class CodeAudit20261205Tests
{
    private static string App(string file) => Read(file).ReplaceLineEndings("\n");

    /// <summary>
    /// B12: the text of an internal drag is read back as it was written, its first path included. The reader
    /// dropped the first line, which holds the marker and the first path.
    /// </summary>
    [Fact]
    public void InternalDragText_IsReadBackAsItWasWritten()
    {
        string[] one = [@"C:\a.txt"];
        string[] three = [@"C:\a.txt", @"C:\folder\b.txt", @"D:\c d.txt"];

        Assert.Equal(one, InternalDragText.Read(InternalDragText.Write(one)));
        Assert.Equal(three, InternalDragText.Read(InternalDragText.Write(three)));
        Assert.Empty(InternalDragText.Read(@"C:\a.txt"));
        Assert.Empty(InternalDragText.Read(null));

        var window = App("MainWindow.Transfer.cs");
        Assert.Contains("data.SetText(InternalDragText.Write(_dragPaths));", window);
        Assert.Contains("InternalDragText.Read(", Slice(window, "private async Task<List<string>> ReadDroppedPathsAsync(", "\n    }\n"));
    }

    /// <summary>
    /// B16: work queued for the second pane stays the second pane's. "The second pane" means the first while dual
    /// pane is off, so a re-sort queued for the second pane and run after dual pane was closed put the second
    /// pane's rows into the first. A row change is applied to the pane that still has the view, checked under the
    /// lock it is applied under.
    /// </summary>
    [Fact]
    public void ListingViews_QueuedWorkStaysWithThePaneItWasQueuedFor()
    {
        var controller = File.ReadAllText(Path.Combine(FindRepoRoot(), "SimpleFile.Core", "WorkspaceControllers", "ListingViewController.cs"))
            .ReplaceLineEndings("\n");
        foreach (var method in new[]
        {
            "private void ReconcilePane(ExplorerWorkspace workspace, PaneId paneId)",
            "private Task ReloadAsync(ExplorerWorkspace workspace, PaneId paneId, int epoch)",
            "private async Task ReopenAsync(ExplorerWorkspace workspace, PaneId paneId, int epoch, ListingViewRequest request)",
        })
        {
            var body = Slice(controller, method, "\n    }\n");
            Assert.Contains("Bound(workspace, paneId)", body);
            Assert.DoesNotContain("workspace.Pane(paneId)", body);
        }

        var delta = Slice(controller, "public void OnDelta(ExplorerWorkspace workspace, ListingViewDelta delta)", "\n    }\n");
        var locked = delta[delta.IndexOf("lock (workspace.Gate)", StringComparison.Ordinal)..];
        Assert.Contains("pane.ListingViewId, delta.ViewId", locked);
    }

    /// <summary>B19: empty duplicates add nothing to the selected size, and were impossible to put in the bin.</summary>
    [Fact]
    public void DuplicateChecker_TheBinButtonGoesByWhatIsSelectedNotByItsSize()
    {
        var dialog = App("DuplicateCheckerDialog.xaml.cs");
        var summary = Slice(dialog, "private void OnSelectionChanged(object? sender, EventArgs e)", "\n    }\n");

        Assert.Contains("ApplyButton.IsEnabled = Results.CanAct && Results.SelectedCount > 0;", summary);
        Assert.DoesNotContain("SelectedBytes > 0", summary);
    }

    /// <summary>
    /// B20: a Settings window whose settings could not be loaded was left open and unshown, and every later click
    /// on Settings only activated it; its Save then applied nothing. It is closed and forgotten. What the user saves
    /// is applied to the workspace there is now, also after a reconnect cancelled the operation that opened it.
    /// </summary>
    [Fact]
    public void Settings_AFailedLoadClosesTheWindowAndASaveSurvivesAReconnect()
    {
        var service = App("FileOperationDialogService.cs");
        var show = Slice(service, "var settingsWindow = new SettingsWindow(initialCategory)", "public async Task ViewSelectedArchiveAsync()");
        var beforeShown = show[..show.IndexOf("await settingsWindow.ShowAsync()", StringComparison.Ordinal)];
        var afterShown = show[show.IndexOf("await settingsWindow.ShowAsync()", StringComparison.Ordinal)..];

        Assert.Equal(3, beforeShown.Split("CloseUnshown(settingsWindow);").Length - 1);
        Assert.DoesNotContain("utilityCts.IsCancellationRequested", afterShown);
        Assert.Contains("SaveUiSettingsAsync(CancellationToken.None)", afterShown);
    }

    /// <summary>
    /// B21: a lookup of folder suggestions that ends after the address bar was left opened its list under a box
    /// that is no longer there.
    /// </summary>
    [Fact]
    public void PathSuggestions_ALateAnswerDoesNotOpenTheListAfterTheBoxWasLeft()
    {
        var path = App("MainWindow.Path.cs");
        var end = Slice(path, "private void EndPathEdit(PaneId pane, bool reset)", "\n    }\n");
        var update = Slice(path, "private async Task UpdatePathSuggestionsAsync(PaneId pane)", "\n    }\n");

        Assert.Contains("Interlocked.Increment(ref _pathSuggestToken);", end);
        var listed = update.IndexOf("await ListFolderCandidatesAsync(pane, directory);", StringComparison.Ordinal);
        Assert.Contains("StillEditingPath(pane)", update[listed..]);
    }

    /// <summary>
    /// B21: a header's menu is built once and reused. "Stop calculating" was added only when a fill ran at that
    /// moment, and a column's toggle sent the state it had when the menu was built.
    /// </summary>
    [Fact]
    public void ColumnMenus_ReadTheirStateWhenTheyOpenAndWhenTheyAreClicked()
    {
        var lazy = App("MainWindow.LazyColumns.cs");
        var items = Slice(lazy, "private void AppendLazyColumnItems(MenuFlyout flyout, PaneId pane, string columnId)", "\n    }\n");
        Assert.Contains("flyout.Opening +=", items);
        Assert.Contains("stop.Visibility =", items);

        var columns = App("MainWindow.Columns.cs");
        var toggles = Slice(columns, "private IEnumerable<MenuFlyoutItemBase> ColumnMenuItems(PaneId pane)", "yield return new MenuFlyoutSeparator();");
        Assert.Contains("workspace.SetColumnVisible(pane, id, toggle.IsChecked);", toggles);
    }

    /// <summary>B37: an async void handler that throws ends the app; this one saved settings unguarded.</summary>
    [Fact]
    public void SidebarDivider_ADoubleTapThatFailsIsReported()
    {
        var window = App("MainWindow.Transfer.cs");
        var handler = Slice(window, "private async void OnSidebarDividerDoubleTapped(", "\n    }\n");

        Assert.Contains("await RunUiActionAsync(", handler);
    }

    /// <summary>
    /// B37: a Cut that finishes after the user copied something else must not empty the clipboard, and a Copy whose
    /// export to Windows ends after a later one must not replace it.
    /// </summary>
    [Fact]
    public void Clipboard_AnOlderCopyOrCutDoesNotUndoANewerOne()
    {
        var operations = App("MainWindow.FileOperations.cs");
        var paste = Slice(operations, "private async Task PasteFromClipboard(", "\n    }\n");
        Assert.Contains("clipboard.Stamp == stamp", paste);

        foreach (var name in new[] { "private async Task CopyToClipboard()", "private async Task CutToClipboard()" })
        {
            var body = Slice(operations, name, "\n    }\n");
            Assert.Contains("StillOnClipboard(stamp)", body);
        }

        var windows = App("MainWindow.WindowsClipboard.cs");
        var export = Slice(windows, "private static async Task<bool> TrySetWindowsFileClipboardAsync(", "\n    }\n");
        Assert.True(
            export.IndexOf("stillCurrent()", StringComparison.Ordinal) is var check && check >= 0
                && check < export.IndexOf("Clipboard.SetContent(package);", StringComparison.Ordinal),
            "the export must look again before it replaces the Windows clipboard");
    }

    /// <summary>
    /// B37: changes in two folders within the wait before a refresh refreshed only the second, and a change to the
    /// file in the preview pane left its thumbnail and icon as they were.
    /// </summary>
    [Fact]
    public void FileChanges_AreGatheredAcrossTheWaitAndReachThePreviewedFilesThumbnail()
    {
        var window = App("MainWindow.xaml.cs");
        var schedule = Slice(window, "private async void ScheduleInPlaceRefresh(IReadOnlyList<string> affectedPaths)", "\n    }\n");
        Assert.Contains("_pendingRefreshPaths.UnionWith(affectedPaths);", schedule);

        var change = Slice(window, "var affectedPaths = FileChangeAffectedPaths(change.Path);", "var affectedPanes = _workspace.AffectedVisiblePanes(affectedPaths);");
        Assert.Contains("FileListThumbnailHost.InvalidatePaths(affectedPaths);", change);
        Assert.Contains("_previewPresenter.CurrentPath", change);
    }

    /// <summary>
    /// B37: whether a navigation is still the pane's newest is decided under the workspace's lock, with the change
    /// it guards. Checked outside, an older navigation could end a newer one's "loading".
    /// </summary>
    [Fact]
    public void Navigation_TheTokenIsCheckedUnderTheLock()
    {
        var controller = File.ReadAllText(Path.Combine(FindRepoRoot(), "SimpleFile.Core", "WorkspaceControllers", "WorkspaceNavigationController.cs"))
            .ReplaceLineEndings("\n");

        Assert.DoesNotContain("if (token == state.NavigationToken)\n            {\n                lock (workspace.Gate)", controller);
        Assert.DoesNotContain("if (token != state.NavigationToken)\n            {\n                return;\n            }\n\n            cancellationToken.ThrowIfCancellationRequested();", controller);
    }

    /// <summary>
    /// B37: a row selected while a refresh was reading the folder stays selected. The refresh put back the
    /// selection it had found when it started.
    /// </summary>
    [Fact]
    public async Task Refresh_KeepsASelectionMadeWhileItWasReading()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        workspace.SelectPath(@"C:\Users\test\Desktop");
        var listing = backend.Listings[backend.Home];
        var pending = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending[backend.Home] = pending.Task;

        var refresh = workspace.RefreshAsync();
        workspace.SelectPath(@"C:\Users\test\notes.txt");
        pending.SetResult(listing);
        await refresh;

        Assert.Equal(@"C:\Users\test\notes.txt", workspace.Active.SelectedPath);
    }
}
