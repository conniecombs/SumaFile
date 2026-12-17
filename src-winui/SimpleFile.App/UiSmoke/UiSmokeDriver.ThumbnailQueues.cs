#if DEBUG
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokePreviewCacheIdentityAsync(string root, List<object> results)
    {
        const int size = 48;
        var icon = Path.Combine(root, "replace.ico");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "SumaFile.ico"), icon);
        // Invalidate the placeholder before the worker can hand the real icon
        // to the UI thread. Its late completion must not warm a removed key.
        SmokeAssert(ShellIconLoader.ForEntry(icon, false, size) is not null
            && ShellIconLoader.InvalidatePath(icon) == 1, "Expected a file-specific icon placeholder.");
        await SmokeWaitAsync(() => ShellIconLoader.ActiveRequests == 0, "file icon reads to finish");
        var stale = ShellIconLoader.InvalidatePath(icon);

        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "SumaFile.png"));
        var folder = Path.Combine(root, "pictures.zip");
        FileRow Picture(string name) => new() { Path = Path.Combine(folder, name), Name = name, Extension = "png", Size = (ulong)bytes.Length };
        var upper = Picture("Image.png");
        var lower = Picture("image.png");
        var reads = new List<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = Picture("late.png");
        async Task<byte[]> Load(string path, uint _, CancellationToken token)
        {
            if (path == delayed.Path) await release.Task.WaitAsync(token);
            else if (path == upper.Path || path == lower.Path) reads.Add(path);
            return bytes;
        }

        FileListThumbnailHost.Configure(Load);
        FileListThumbnailHost.ApplyPolicy(PaneId.Primary, true);
        try
        {
            var first = await FileListThumbnailHost.LoadThumbnailAsync(upper, size, default);
            var second = await FileListThumbnailHost.LoadThumbnailAsync(lower, size, default);
            var exact = first is not null && second is not null && !ReferenceEquals(first, second)
                && reads.SequenceEqual([upper.Path, lower.Path])
                && ReferenceEquals(first, FileListThumbnailHost.CachedThumbnail(upper, size));
            var pending = FileListThumbnailHost.LoadThumbnailAsync(delayed, size, default);
            FileListThumbnailHost.SetCacheLimits(FileListThumbnailHost.ImageCacheStats.MaxBytes,
                FileListThumbnailHost.VideoCacheStats.MaxBytes, clear: true);
            release.TrySetResult();
            var restored = await pending is not null || FileListThumbnailHost.CachedThumbnail(delayed, size) is not null;
            SmokeAssert(stale == 0 && exact && !restored,
                $"Preview caches. Late icons {stale}, case-distinct reads {reads.Count}, late thumbnail after clear {restored}.");
            results.Add(new { scenario = "preview-cache-identity", exact, stale, restored });
        }
        finally
        {
            release.TrySetResult();
            FileListThumbnailHost.Configure(_preview.LoadFileListImageThumbnailAsync, _preview.LoadFileListVideoThumbnailAsync);
            _preview.ApplyFileListThumbnailPolicy();
        }
    }

    private async Task SmokeThumbnailQueuesAsync(string root, List<object> results)
    {
        // Simulate an offline provider with a held task. No filesystem request is
        // made for a UNC name. The real XAML decoder receives an app asset.
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "SumaFile.png"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new CancellationTokenSource();
        const int size = 48;
        const string network = @"\\127.0.0.1\sumafile-test\";
        int waiting = 0, loaded = 0, visible = 0;
        var releaseLocal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FileRow Picture(string directory, string name) => new() { Name = name, Extension = "png", Path = Path.Combine(directory, name) };
        var outdated = Picture(root, "old.png");
        var local = Picture(root, "local.png");
        var warm = Picture(root, "ahead.png");
        var cold = Picture(root, "online.png");
        cold.AvailabilityText = CloudAvailability.OnlineOnlyText;

        async Task<byte[]> Provider(string path, uint _, CancellationToken token)
        {
            if (path.StartsWith(network, StringComparison.Ordinal))
            {
                waiting++;
                await release.Task.WaitAsync(token);
            }
            else if (path == outdated.Path) await delayed.Task.WaitAsync(token);
            else if (Path.GetFileName(path).StartsWith("visible-", StringComparison.Ordinal))
            {
                visible++;
                await releaseLocal.Task.WaitAsync(token);
            }
            else loaded++;
            return bytes;
        }

        FileListThumbnailHost.Configure(Provider);
        FileListThumbnailHost.ApplyPolicy(PaneId.Primary, true);
        try
        {
            var distant = Enumerable.Range(0, 140).Select(i =>
                FileListThumbnailHost.LoadThumbnailAsync(Picture(network, i + ".png"), size, cancelled.Token)).ToArray();
            await SmokeWaitAsync(() => waiting == 2, "network thumbnail slots");
            var image = await FileListThumbnailHost.LoadThumbnailAsync(local, size, default).WaitAsync(TimeSpan.FromSeconds(3));
            SmokeAssert(image is not null && loaded == 1, "The remote queue prevented local picture loading.");
            var pending = FileListThumbnailHost.LoadThumbnailAsync(outdated, size, default);
            FileListThumbnailHost.InvalidatePath(outdated.Path);
            delayed.TrySetResult();
            SmokeAssert(await pending is null && FileListThumbnailHost.CachedThumbnail(outdated, size) is null,
                "The late result of an invalidated thumbnail reached the cache.");
            var localRows = Enumerable.Range(0, 4).Select(i =>
                FileListThumbnailHost.LoadThumbnailAsync(Picture(root, $"visible-{i}.png"), size, default)).ToArray();
            await SmokeWaitAsync(() => visible == 4, "visible thumbnails occupying local slots");
            var strip = FileListThumbnailHost.PrefetchAsync([cold, Picture(network, "skip.png"), warm], size, default);
            await Task.Delay(110);
            SmokeAssert(!strip.IsCompleted && loaded == 1, "Prefetch did not yield to visible rows.");
            releaseLocal.TrySetResult();
            await Task.WhenAll(localRows).WaitAsync(TimeSpan.FromSeconds(3));
            await strip.WaitAsync(TimeSpan.FromSeconds(3));
            SmokeAssert(loaded == 2 && waiting == 2 && FileListThumbnailHost.CachedThumbnail(warm, size) is not null
                && FileListThumbnailHost.CachedThumbnail(cold, size) is null, "Speculative thumbnails requested an offline file.");
            cancelled.Cancel();
            try { await Task.WhenAll(distant); }
            catch (OperationCanceledException) { }
            release.TrySetResult();
            await Task.Delay(300);
            SmokeAssert(waiting == 2, "A cancelled thumbnail was still sent to the backend.");
            results.Add(new { scenario = "thumbnail-queues", requested = distant.Length, waiting, loaded, visible, passed = true });
        }
        finally
        {
            cancelled.Cancel();
            release.TrySetResult();
            delayed.TrySetResult();
            releaseLocal.TrySetResult();
            FileListThumbnailHost.Configure(_preview.LoadFileListImageThumbnailAsync, _preview.LoadFileListVideoThumbnailAsync);
            _preview.ApplyFileListThumbnailPolicy();
        }
    }
}
#endif
