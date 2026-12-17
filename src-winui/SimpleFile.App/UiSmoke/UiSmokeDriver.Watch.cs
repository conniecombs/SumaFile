#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

// A folder that changes from outside while a pane shows it: new rows, a renamed row that stays selected, more
// changes than are listed one by one, and a folder that goes away under the pane. Excluded from release builds.
internal sealed partial class UiSmokeDriver
{
    // NTFS offline attributes on ordinary test files exercise the read
    // policy without a cloud account or a real placeholder download.
    private async Task SmokeOfflinePreviewAsync(List<object> results, string root)
    {
        const string key = "readOnlineOnlyFiles";
        var service = _session.Workspace!.FileOps!;
        var original = await service.GetSettingAsync(key);
        var document = Path.Combine(root, "stand-in.txt");
        var media = Path.Combine(root, "stand-in.wav");
        await File.WriteAllTextAsync(document, "sample document");
        await File.WriteAllTextAsync(media, "sample media");
        try
        {
            foreach (var path in new[] { document, media })
            {
                File.SetAttributes(path, FileAttributes.Offline);
                SmokeAssert(File.GetAttributes(path).HasFlag(FileAttributes.Offline),
                    "This test volume does not support the Offline attribute.");
            }
            await service.SetSettingAsync(key, "false");
            var marker = await service.ReadFilePreviewAsync(document);
            SmokeAssert(PreviewCapabilities.IsOnlineOnly(marker) && marker.Content is null,
                "An online-only preview contained file data.");

            var metadataSkipped = false;
            try { await service.GetFileMetadataAsync(document); }
            catch (SimpleFile.Ipc.IpcException ex) when (ex.Message.Contains(CloudAvailability.OnlineOnlyMarker))
            {
                metadataSkipped = true;
            }

            var row = FileRow.From(await service.GetEntryInfoAsync(media));
            var (body, cleanup) = await _preview.LoadQuickLookBodyAsync(row, service, _session.Workspace, 640, 360, CancellationToken.None);
            bool held;
            try
            {
                held = body is StackPanel panel && panel.Children.OfType<TextBlock>()
                    .Any(text => text.Text == PreviewCapabilities.OnlineOnlyMessage)
                    && !panel.Children.OfType<MediaPlayerElement>().Any();
            }
            finally { cleanup?.Invoke(); }

            await service.SetSettingAsync(key, "true");
            var allowed = await service.ReadFilePreviewAsync(document);
            await service.SetSettingAsync(key, "false");
            var blocked = await service.ReadFilePreviewAsync(document);
            var enabled = allowed.Content == "sample document";
            var disabled = PreviewCapabilities.IsOnlineOnly(blocked) && blocked.Content is null;
            SmokeAssert(metadataSkipped && held && enabled && disabled,
                $"Online only. Metadata skipped {metadataSkipped}, Quick Look held {held}, enabled {enabled}, disabled {disabled}.");
            results.Add(new { scenario = "offline-preview", metadataSkipped, held, enabled, disabled });
        }
        finally
        {
            foreach (var path in new[] { document, media }) File.SetAttributes(path, FileAttributes.Normal);
            await service.SetSettingAsync(key, original ?? "false");
        }
    }

    private async Task SmokePreviewNamesAsync(List<object> results)
    {
        var workspace = _session.Workspace!;
        var visible = workspace.Settings.PreviewVisible;
        var pinned = workspace.Settings.PreviewPinned;
        var lower = _panes.PrimaryFiles.Single(row => row.Name == "report.txt").Path;
        var upper = _panes.PrimaryFiles.Single(row => row.Name == "Report.txt").Path;
        try
        {
            workspace.Settings.PreviewVisible = false;
            _preview.ApplyPreviewVisibility();
            workspace.SelectPath(lower, PaneId.Primary);
            _session.SyncFromWorkspace();
            var queuedWhileHidden = _preview.PreviewPresenter.CurrentPath;
            workspace.Settings.PreviewPinned = true;
            workspace.Settings.PreviewVisible = true;
            _preview.ApplyPreviewVisibility();
            await SmokeRemoteWaitAsync(() => _preview.PreviewTextBox.Text == "Lower case contents",
                () => $"lowercase preview, got {_preview.PreviewPresenter.CurrentPath}, text {_preview.PreviewTextBox.Text}");

            workspace.SelectPath(upper, PaneId.Primary);
            _session.SyncFromWorkspace();
            SmokeAssert(_selection.ActiveSelectedRow?.Path == upper, "The case-distinct archive entry was not selected.");
            SmokeAssert(queuedWhileHidden is null && _preview.PreviewPresenter.CurrentPath == upper,
                $"Hidden preview queued {queuedWhileHidden ?? "nothing"}, then Report.txt showed {_preview.PreviewPresenter.CurrentPath}.");
            await SmokeWaitAsync(() => _preview.PreviewTextBox.Text == "Upper case contents", "case-distinct preview contents");
            workspace.Settings.PreviewVisible = false;
            _preview.ApplyPreviewVisibility();
            SmokeAssert(_preview.PreviewPresenter.CurrentPath is null && _preview.PreviewTextBox.Text.Length == 0,
                "Hiding the preview retained the previous document.");
            results.Add(new { scenario = "preview-exact-name", hiddenReads = 0, names = 2 });
        }
        finally
        {
            _selection.ClearSelectionForPane(PaneId.Primary);
            workspace.Settings.PreviewVisible = visible;
            workspace.Settings.PreviewPinned = pinned;
            _preview.ApplyPreviewVisibility();
        }
    }

    private async Task SmokeSearchPreviewChangeAsync(List<object> results, string path)
    {
        var workspace = _session.Workspace!;
        var search = _searchUi.Search!;
        var indexed = search.IsPathIndexedCheck;
        var query = search.Query;
        var visible = workspace.Settings.PreviewVisible;
        var pinned = workspace.Settings.PreviewPinned;
        try
        {
            workspace.Settings.PreviewVisible = true;
            workspace.Settings.PreviewPinned = true;
            _preview.ApplyPreviewVisibility();
            search.IsPathIndexedCheck = _ => false;
            search.Query = Path.GetFileName(path);
            await _searchUi.StartSearchAsync(PaneId.Primary);
            await SmokeRemoteWaitAsync(() => search.IsActive && _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == path,
                () => $"a single search result for {path}, found {_panes.PrimaryFiles.Count}, active {search.IsActive}");
            _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
            await SmokeRemoteWaitAsync(() => _preview.PreviewTextBox.Text == "made outside",
                () => $"the selected result's preview, got {_preview.PreviewPresenter.CurrentPath} with {_preview.PreviewTextBox.Text}");
            await File.WriteAllTextAsync(path, "updated while search stays open");
            await SmokeRemoteWaitAsync(() => _preview.PreviewTextBox.Text == "updated while search stays open",
                () => $"changed search preview, got {_preview.PreviewTextBox.Text}, watching {_session.WatchedPath}, active {search.IsActive}");
            SmokeAssert(search.IsActive && _selection.ActiveSelectedRow?.Path == path && _panes.PrimaryFiles.Count == 1,
                "An edit lost the active search or its selection.");
            results.Add(new { scenario = "watch-search-preview", selected = true, refreshed = true });
        }
        finally
        {
            _selection.ClearSelectionForPane(PaneId.Primary);
            _searchUi.ClearSearchState();
            search.Query = query;
            search.IsPathIndexedCheck = indexed;
            workspace.Settings.PreviewVisible = visible;
            workspace.Settings.PreviewPinned = pinned;
            _preview.ApplyPreviewVisibility();
            _session.SyncFromWorkspace();
        }
    }

    private async Task SmokeLiveFolderChangesAsync(List<object> results, string root, int replacements = 1)
    {
        var workspace = _session.Workspace!;
        var folder = Path.Combine(root, "watched");
        foreach (var name in new[] { "deleted", "renamed", "remade" })
        {
            Directory.CreateDirectory(Path.Combine(folder, name));
        }

        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
        {
            File.WriteAllText(Path.Combine(folder, name), name);
        }

        Task ShowsAsync(string path, int count) => SmokeRemoteWaitAsync(
            () => PathRules.PathsEqual(workspace.Primary.Path, path) && !workspace.Primary.ListingInProgress && _panes.PrimaryFiles.Count == count,
            () => $"{path} with {count} rows; the pane shows {_panes.PrimaryFiles.Count} of {workspace.Primary.Path}, "
                + $"model {workspace.Primary.Entries.Count}, rev {workspace.Primary.Listing?.Revision}, "
                + $"watch {_session.WatchesEstablished} ({_session.WatchedPath}) {workspace.ErrorMessage}");
        // The watch follows the pane: a change made before the service watches the folder is not reported.
        async Task OpenWatchedAsync(string path, int count)
        {
            var before = _session.WatchesEstablished;
            await workspace.NavigatePaneAsync(PaneId.Primary, path);
            _session.SyncFromWorkspace();
            await ShowsAsync(path, count);
            await SmokeRemoteWaitAsync(
                () => _session.WatchesEstablished > before && _session.WatchedPath is { } watched && PathRules.PathsEqual(watched, path),
                () => $"the watch on {path}; asked for: {_session.WatchTargetPath}");
        }

        string[] Selected(DetailsFileListView list) => [.. list.SelectedRows.Select(row => row.Name).Order(StringComparer.Ordinal)];
        try
        {
            workspace.ActivatePane(PaneId.Primary);
            // Even an ordinary Windows volume can carry case-distinct entries in a ZIP.
            var archive = Path.Combine(root, $"case-selection-{Guid.NewGuid():N}.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var upper = zip.CreateEntry("Report.txt").Open()) upper.Write("Upper case contents"u8);
                using (var lower = zip.CreateEntry("report.txt").Open()) lower.Write("Lower case contents"u8);
            }

            await workspace.NavigatePaneAsync(PaneId.Primary, archive);
            _session.SyncFromWorkspace();
            await ShowsAsync(archive, 2);
            await SmokePreviewNamesAsync(results);
            foreach (var mode in new[] { "details", "tiles" })
            {
                workspace.SetFileListView(PaneId.Primary, mode);
                _session.SyncFromWorkspace();
                var lower = _panes.PrimaryFiles.Single(item => item.Name == "report.txt");
                var upper = _panes.PrimaryFiles.Single(item => item.Name == "Report.txt");
                workspace.SelectPath(lower.Path, PaneId.Primary);
                _session.SyncFromWorkspace();
                SmokeAssert(_selection.SelectedPaths is [var selected] && selected == lower.Path && selected != upper.Path,
                    $"A {mode} selection targeted the case-distinct sibling");
                _selection.SelectAllActiveFileList();
                SmokeAssert(_selection.SelectedPaths is { Length: 2 } paths && paths.Contains(lower.Path) && paths.Contains(upper.Path),
                    $"Select all in {mode} lost a case-distinct ZIP entry");
                _selection.ClearSelectionForPane(PaneId.Primary);
            }

            workspace.SetFileListView(PaneId.Primary, "details");
            // Open a folder mid-download. The first read includes the
            // temporary name. Publication must not leave it behind.
            var downloads = Directory.CreateDirectory(Path.Combine(root, "downloads")).FullName;
            var incoming = Path.Combine(downloads, "archive.part");
            var published = Path.Combine(downloads, "archive.zip");
            File.WriteAllText(incoming, "sample");
            await OpenWatchedAsync(downloads, 1);
            _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
            await SmokeWaitAsync(() => Selected(_panes.PrimaryDetailsFileList) is ["archive.part"], "selection during download");
            File.Move(incoming, published);
            await SmokeRemoteWaitAsync(
                () => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == published,
                () => $"only the published download, found {string.Join(", ", _panes.PrimaryFiles.Select(row => row.Name))}");
            await SmokeWaitAsync(() => Selected(_panes.PrimaryDetailsFileList) is ["archive.zip"], "selection after download");
            File.WriteAllText(incoming, "another");
            await ShowsAsync(downloads, 2);
            File.Delete(incoming);
            await ShowsAsync(downloads, 1);
            SmokeAssert(_panes.PrimaryFiles[0].Path == published, "The published file was lost after a partial download was removed.");
            results.Add(new { scenario = "watch-partial-download", published = 1, selectionPreserved = true });

            await OpenWatchedAsync(folder, 6);

            // 1. A file made from outside is one new row.
            File.WriteAllText(Path.Combine(folder, "outside.txt"), "made outside");
            await ShowsAsync(folder, 7);
            SmokeAssert(_panes.PrimaryFiles.Count(row => row.Name == "outside.txt") == 1, "The file made from outside is not one row");

            if (replacements > 1)
            {
                await SmokeSearchPreviewChangeAsync(results, Path.Combine(folder, "outside.txt"));
                await ShowsAsync(folder, 7);
            }

            // 2. Two rows are selected and one of them is renamed from outside: both stay selected, the renamed
            // one under its new name.
            _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => row.Name is "b.txt" or "c.txt").ToHashSet());
            await SmokeRemoteWaitAsync(() => Selected(_panes.PrimaryDetailsFileList).SequenceEqual(["b.txt", "c.txt"]),
                () => $"b.txt and c.txt to be selected; selected: {string.Join(", ", Selected(_panes.PrimaryDetailsFileList))}");
            File.Move(Path.Combine(folder, "b.txt"), Path.Combine(folder, "moved-on.txt"));
            await SmokeRemoteWaitAsync(
                () => _panes.PrimaryFiles.Any(row => row.Name == "moved-on.txt") && _panes.PrimaryFiles.All(row => row.Name != "b.txt"),
                () => $"the renamed row; rows: {string.Join(", ", _panes.PrimaryFiles.Select(row => row.Name))}");
            await SmokeRemoteWaitAsync(() => Selected(_panes.PrimaryDetailsFileList).SequenceEqual(["c.txt", "moved-on.txt"]),
                () => $"the renamed row to stay selected; selected: {string.Join(", ", Selected(_panes.PrimaryDetailsFileList))}");
            SmokeAssert(_panes.PrimaryFiles.Count == 7, $"A rename changed the number of rows to {_panes.PrimaryFiles.Count}");

            // The same in a view whose list holds its selection by row.
            workspace.SetFileListView(PaneId.Primary, "list");
            _session.SyncFromWorkspace();
            FileRow? row = null;
            await SmokeRemoteWaitAsync(
                () => _panes.PrimaryFileList.Visibility == Visibility.Visible
                    && (row = _panes.PrimaryFiles.FirstOrDefault(candidate => candidate.Name == "a.txt")) is not null
                    && _panes.PrimaryFileList.ContainerFromItem(row) is ListViewItem { ActualHeight: > 0 },
                () => "the a.txt row in the List view");
            _panes.PrimaryFileList.SelectedItem = row;
            File.Move(Path.Combine(folder, "a.txt"), Path.Combine(folder, "a-renamed.txt"));
            await SmokeRemoteWaitAsync(
                () => _panes.PrimaryFileList.SelectedItems.OfType<FileRow>().Select(selected => selected.Name).SequenceEqual(["a-renamed.txt"]),
                () => $"the renamed row to stay selected in the List view; selected: {string.Join(", ", _panes.PrimaryFileList.SelectedItems.OfType<FileRow>().Select(selected => selected.Name))}");
            workspace.SetFileListView(PaneId.Primary, "details");
            _session.SyncFromWorkspace();

            // 3. More changes at once than are told one by one: the folder is read again, once, and shows them all.
            const int Burst = 700;
            for (var index = 0; index < Burst; index++)
            {
                File.WriteAllText(Path.Combine(folder, $"burst-{index:D4}.txt"), "");
            }

            await ShowsAsync(folder, 7 + Burst);
            foreach (var file in Directory.EnumerateFiles(folder, "burst-*.txt"))
            {
                File.Delete(file);
            }

            await ShowsAsync(folder, 7);

            // 4. The folder the pane shows is deleted from outside: the pane goes to the folder above it.
            var deleted = Path.Combine(folder, "deleted");
            await OpenWatchedAsync(deleted, 0);
            Directory.Delete(deleted);
            await ShowsAsync(folder, 6);
            SmokeAssert(workspace.StatusMessage == "\"deleted\" is no longer there.", $"The status after the folder was deleted reads: {workspace.StatusMessage}");
            SmokeAssert(!workspace.Primary.History.Any(path => PathRules.PathsEqual(path, deleted)), "The deleted folder is still in the pane's history");

            // 5. It is renamed from outside. The folder keeps reporting nothing about itself, so this is noticed by
            // asking it, every two seconds.
            var renamed = Path.Combine(folder, "renamed");
            await OpenWatchedAsync(renamed, 0);
            Directory.Move(renamed, Path.Combine(folder, "renamed-to"));
            await ShowsAsync(folder, 6);
            SmokeAssert(_panes.PrimaryFiles.Any(candidate => candidate.Name == "renamed-to"), "The folder above does not show the renamed folder");

            // 6. It is removed and made again, as a build does with its output folder: the pane stays, shows what
            // is in the new folder, and goes on following it.
            if (replacements > 1)
            {
                // Hold the request in flight while focus changes the order of
                // the two watched folders. The later request must still close
                // the gap between listing the new folder and observing it.
                if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
                await workspace.NavigatePaneAsync(PaneId.Secondary, Path.Combine(root, "empty"));
                workspace.ActivatePane(PaneId.Primary);
                var rebuilt = Path.Combine(folder, "remade");
                await OpenWatchedAsync(rebuilt, 0);
                await _session.WatchGate.WaitAsync();
                try
                {
                    var before = _session.WatchRequestToken;
                    Directory.Move(rebuilt, rebuilt + "-old");
                    Directory.CreateDirectory(rebuilt);
                    File.WriteAllText(Path.Combine(rebuilt, "one.txt"), "first");
                    await ShowsAsync(rebuilt, 1);
                    await SmokeRemoteWaitAsync(() => _session.WatchRequestToken != before,
                        () => "a replacement watch request after the rename");
                    var first = _session.WatchRequestToken;
                    workspace.ActivatePane(PaneId.Secondary);
                    _session.SyncFromWorkspace();
                    SmokeAssert(first != _session.WatchRequestToken, "The pane switch did not reorder the watches");
                    File.WriteAllText(Path.Combine(rebuilt, "two.txt"), "during switch");
                }
                finally { _session.WatchGate.Release(); }
                await ShowsAsync(rebuilt, 2);
                File.WriteAllText(Path.Combine(rebuilt, "three.txt"), "after switch");
                await ShowsAsync(rebuilt, 3);
                workspace.ActivatePane(PaneId.Primary);
                await workspace.ToggleDualPaneAsync();
                results.Add(new { scenario = "replacement-watch-focus-change", passed = true });
            }

            for (var iteration = 0; iteration < replacements; iteration++)
            {
                var remade = Path.Combine(folder, $"remade{iteration}");
                Directory.CreateDirectory(remade);
                await OpenWatchedAsync(remade, 0);
                Directory.Delete(remade);
                Directory.CreateDirectory(remade);
                File.WriteAllText(Path.Combine(remade, "built.txt"), "built");
                await ShowsAsync(remade, 1);
                // The service can re-open a rapidly recreated root itself and report
                // overflow. Only the Gone path needs a fresh request from the UI.
                // Require two independent, later changes in either case.
                var later = Path.Combine(remade, "built-later.txt");
                File.WriteAllText(later, "built later");
                await ShowsAsync(remade, 2);
                SmokeAssert(_panes.PrimaryFiles.Any(row => row.Path == later), "The replacement folder missed a later addition");
                File.Delete(later);
                await ShowsAsync(remade, 1);
                SmokeAssert(_panes.PrimaryFiles.Single().Name == "built.txt", "Deleting the later file lost the wrong row");
            }

            results.Add(new { scenario = "live-folder-changes", burst = Burst, replacements, replacementWatched = true, passed = true });
        }
        finally
        {
            workspace.SetFileListView(PaneId.Primary, "details");
            await workspace.NavigatePaneAsync(PaneId.Primary, root);
            _session.SyncFromWorkspace();
        }
    }
}
#endif
