#if DEBUG
using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// Thumbnails of a camera-like photo folder (see New-SmokePhotoFixture in scripts/smoke-winui-ui.ps1): how long
    /// the viewport takes to fill after navigating, then every remaining thumbnail cold (decoded by the service and
    /// written to its disk cache) and warm (served from that cache, the in-app cache dropped). Each thumbnail must
    /// exist, and a portrait photo, stored on its side with an orientation tag, must come out portrait.
    /// </summary>
    private async Task SmokeThumbnailsAsync(ExplorerWorkspace workspace, string root, string photos, List<object> results)
    {
        var cacheFolder = Path.Combine(root, "state", "thumbnail-cache");
        Directory.CreateDirectory(cacheFolder);
        var previousCache = workspace.Settings.ThumbnailCachePath;
        var previousIconSize = workspace.IconSizeFor(PaneId.Primary);
        var previousView = workspace.Primary.View;
        workspace.Settings.ThumbnailCachePath = cacheFolder;
        await workspace.SaveUiSettingsAsync();
        try
        {
            workspace.SetFileListView(PaneId.Primary, "tiles");
            workspace.SetFileListIconSize(PaneId.Primary, 96);
            _panes.ApplyFileListViewPresentation();
            var expected = Directory.GetFiles(photos, "*.jpg").Length;
            SmokeAssert(expected > 0, "The photo fixture is empty");

            var timer = Stopwatch.StartNew();
            await workspace.NavigatePaneAsync(PaneId.Primary, photos);
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == expected && !workspace.Primary.ListingInProgress, "photo listing");
            _preview.ApplyFileListThumbnailPolicy();
            var iconSize = workspace.IconSizeFor(PaneId.Primary);
            SmokeAssert(FileListThumbnailHost.ShouldUseThumbnails(_panes.PrimaryFiles[0], iconSize), "Thumbnails are off for the photo folder");

            // The wrap grid also measures tiles in its scroll cache. Wait for every tile
            // in one nonempty viewport, even when a recycled container still has its old row.
            var list = _panes.PrimaryFileList;
            var viewportRows = 0;
            var waitingFor = "tile layout";
            bool ViewportReady()
            {
                waitingFor = "tile layout";
                if (list.ItemsPanelRoot is not ItemsWrapGrid grid || _panes.PrimaryFiles.Count != expected) return false;
                var first = grid.FirstVisibleIndex;
                var last = grid.LastVisibleIndex;
                if (first < 0 || last < first || last >= expected) return false;
                for (var index = first; index <= last; index++)
                {
                    var row = _panes.PrimaryFiles[index];
                    if (list.ContainerFromIndex(index) is not ListViewItem { IsLoaded: true, ActualHeight: > 0 } tile
                        || !ReferenceEquals(tile.Content, row))
                    {
                        waitingFor = $"tile {index} to display {row.Name}";
                        return false;
                    }
                    if (FileListThumbnailHost.CachedThumbnail(row, iconSize) is null)
                    {
                        waitingFor = $"the thumbnail for {row.Name} at icon size {iconSize}";
                        return false;
                    }
                }
                viewportRows = last - first + 1;
                return true;
            }

            try { await SmokeWaitAsync(ViewportReady, "viewport thumbnails"); }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"{error.Message}. Waiting for {waitingFor}. " +
                    $"{FileListThumbnailHost.ActiveRequests} thumbnail requests in flight.", error);
            }
            var viewportMs = timer.Elapsed.TotalMilliseconds;

            // Cold: every thumbnail the viewport did not ask for, one at a time through the same host the rows use.
            var remaining = _panes.PrimaryFiles.Where(row => FileListThumbnailHost.CachedThumbnail(row, iconSize) is null).ToList();
            timer.Restart();
            foreach (var row in remaining)
            {
                SmokeAssert(await FileListThumbnailHost.LoadThumbnailAsync(row, iconSize, CancellationToken.None) is not null, $"No thumbnail for {row.Name}");
            }
            var coldMs = timer.Elapsed.TotalMilliseconds;

            foreach (var row in _panes.PrimaryFiles)
            {
                SmokeAssert(FileListThumbnailHost.CachedThumbnail(row, iconSize) is BitmapImage, $"{row.Name} has no decoded thumbnail");
                var bitmap = (BitmapImage)FileListThumbnailHost.CachedThumbnail(row, iconSize)!;
                var portrait = row.Name.Contains("-portrait", StringComparison.Ordinal);
                SmokeAssert(portrait ? bitmap.PixelHeight > bitmap.PixelWidth : bitmap.PixelWidth > bitmap.PixelHeight,
                    $"{row.Name} thumbnail is {bitmap.PixelWidth}x{bitmap.PixelHeight}");
            }

            // Warm: the in-app cache dropped, the service answers from its disk cache.
            FileListThumbnailHost.InvalidatePaths(_panes.PrimaryFiles.Select(row => row.Path));
            timer.Restart();
            foreach (var row in _panes.PrimaryFiles)
            {
                SmokeAssert(await FileListThumbnailHost.LoadThumbnailAsync(row, iconSize, CancellationToken.None) is not null, $"No cached thumbnail for {row.Name}");
            }
            var warmMs = timer.Elapsed.TotalMilliseconds;

            results.Add(new
            {
                scenario = "thumbnails", photos = expected, viewportRows, viewportMs,
                coldRows = remaining.Count, coldMs, coldPerThumbnailMs = remaining.Count > 0 ? coldMs / remaining.Count : 0,
                warmMs, warmPerThumbnailMs = warmMs / expected, passed = true,
            });
        }
        finally
        {
            workspace.SetFileListView(PaneId.Primary, previousView);
            workspace.SetFileListIconSize(PaneId.Primary, previousIconSize);
            workspace.Settings.ThumbnailCachePath = previousCache;
            await workspace.SaveUiSettingsAsync();
            _panes.ApplyFileListViewPresentation();
        }
    }
}
#endif
