using System.Collections.Concurrent;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.Core;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace SimpleFile.App;

internal static class FileListThumbnailHost
{
    public const int MaxCachedImageThumbnails = 2048;
    public const long MaxCachedImageThumbnailBytes = 96L * 1024 * 1024;
    public const int MaxCachedVideoThumbnails = 512;
    public const long MaxCachedVideoThumbnailBytes = 32L * 1024 * 1024;
    private const int MaxInFlightThumbnails = 128;

    private static readonly BoundedLruCache<string, ImageSource> ImageCache = new(
        MaxCachedImageThumbnails, MaxCachedImageThumbnailBytes, StringComparer.Ordinal);
    private static readonly BoundedLruCache<string, ImageSource> VideoCache = new(
        MaxCachedVideoThumbnails, MaxCachedVideoThumbnailBytes, StringComparer.Ordinal);
    private sealed class ThumbnailQueue
    {
        public readonly ConcurrentDictionary<string, Lazy<Task<ImageSource?>>> InFlight = new(StringComparer.Ordinal);
    }
    private static readonly ConcurrentDictionary<string, VideoThumbnailFrame> VideoFramePreferences = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim LoadGate = new(4, 4);
    private static readonly SemaphoreSlim NetworkImageLoadGate = new(2, 2);
    private static readonly SemaphoreSlim VideoLoadGate = new(2, 2);

    // Videos on a network drive load one at a time, through a slot of their own: a slow share must never take
    // one of the two slots local videos load through.
    private static readonly SemaphoreSlim NetworkVideoLoadGate = new(1, 1);

    // Who still waits for a queued thumbnail. One that reaches the front of its queue with nobody
    // waiting (the folder was left, the row scrolled away) is dropped before the file service is asked.
    // Two entries in the same archive can differ only by case and have identical stamps.
    private static readonly WantedRequests Wanted = new(StringComparer.Ordinal);

    // Formats the file service's media process decodes. They can be slow (a large Photoshop file, a hung
    // decoder that is ended after its timeout), and must never hold a slot JPG thumbnails load through.
    private static readonly SemaphoreSlim MediaLoadGate = new(2, 2);

    // Reserve both execution slots and admission capacity for each class.
    // A hundred stalled remote requests must not starve the first local image.
    private static readonly Dictionary<SemaphoreSlim, ThumbnailQueue> Queues =
        new[] { LoadGate, NetworkImageLoadGate, VideoLoadGate, NetworkVideoLoadGate, MediaLoadGate }
            .ToDictionary(gate => gate, _ => new ThumbnailQueue());

    private static Func<string, uint, CancellationToken, Task<byte[]>>? _loadImageThumbnailAsync;
    private static Func<string, uint, int, CancellationToken, Task<byte[]>>? _loadVideoThumbnailAsync;
    private static bool _primaryEnabled;
    private static bool _secondaryEnabled;

    public static event EventHandler? Changed;

    public static BoundedLruCacheStats ImageCacheStats => ImageCache.SnapshotStats();

    public static BoundedLruCacheStats VideoCacheStats => VideoCache.SnapshotStats();

    internal static int ActiveRequests => Queues.Values.Sum(queue => queue.InFlight.Count);

    internal static void SetCacheLimits(long images, long videos, bool clear)
    {
        ImageCache.SetMaxBytes(images);
        VideoCache.SetMaxBytes(videos);
        if (clear)
        {
            ClearCaches();
        }
    }

    /// <param name="loadImageThumbnailAsync">The file service's thumbnail of a picture: path, size.</param>
    /// <param name="loadVideoThumbnailAsync">
    /// The file service's thumbnail of a video: path, size, and how far into the video the frame is, in percent.
    /// </param>
    public static void Configure(
        Func<string, uint, CancellationToken, Task<byte[]>>? loadImageThumbnailAsync,
        Func<string, uint, int, CancellationToken, Task<byte[]>>? loadVideoThumbnailAsync = null)
    {
        _loadImageThumbnailAsync = loadImageThumbnailAsync;
        _loadVideoThumbnailAsync = loadVideoThumbnailAsync;
        if (loadImageThumbnailAsync is null)
        {
            _primaryEnabled = false;
            _secondaryEnabled = false;
        }

        ClearCaches();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void ClearCaches()
    {
        foreach (var queue in Queues.Values) queue.InFlight.Clear();
        ImageCache.Clear();
        VideoCache.Clear();
    }

    public static int InvalidatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        var matches = ThumbnailCacheKey.InvalidationPredicate(path);
        var removed = ImageCache.RemoveWhere(matches) + VideoCache.RemoveWhere(matches);
        foreach (var queue in Queues.Values)
            foreach (var request in queue.InFlight)
                if (matches(request.Key)) queue.InFlight.TryRemove(request);
        ShellIconLoader.InvalidatePath(matches);
        return removed;
    }

    public static int InvalidatePaths(IEnumerable<string?> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var removed = 0;
        foreach (var path in paths)
        {
            removed += InvalidatePath(path);
        }

        return removed;
    }

    public static VideoThumbnailFrame VideoFrameForPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && VideoFramePreferences.TryGetValue(path, out var frame)
            ? frame
            : VideoThumbnailFrame.Default;

    public static void SetVideoFramePreference(string path, VideoThumbnailFrame frame)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        VideoFramePreferences[path] = frame;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyPolicy(PaneId pane, bool enabled)
    {
        var changed = pane == PaneId.Secondary
            ? _secondaryEnabled != enabled
            : _primaryEnabled != enabled;
        if (!changed)
        {
            return;
        }

        if (pane == PaneId.Secondary)
        {
            _secondaryEnabled = enabled;
        }
        else
        {
            _primaryEnabled = enabled;
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static bool ShouldUseThumbnails(FileRow row, int iconSize)
    {
        if (row.IsPending || row.IsDir || iconSize <= 0 || string.IsNullOrWhiteSpace(row.Path)
            || row.AvailabilityText == CloudAvailability.OnlineOnlyText)
        {
            return false;
        }

        var paneEnabled = row.Pane == PaneId.Secondary ? _secondaryEnabled : _primaryEnabled;
        if (!paneEnabled)
        {
            return false;
        }

        var extension = ExtensionFor(row);
        return CanUseAppThumbnail(extension) || IsVideoThumbnail(extension) || CanUseWindowsThumbnail(extension);
    }

    /// <summary>Warm a small local image strip. Always leave capacity for visible rows.</summary>
    public static async Task PrefetchAsync(IEnumerable<FileRow> rows, int iconSize, CancellationToken token)
    {
        try
        {
            // Visible requests often occupy all slots at the first layout. Wait a
            // little for them to drain, abandoning the strip on the next scroll.
            var budget = Environment.TickCount64 + 2000;
            foreach (var row in rows)
            {
                if (token.IsCancellationRequested) break;
                if (!ShouldUseThumbnails(row, iconSize) || !CanUseAppThumbnail(ExtensionFor(row))
                    || IsVideoThumbnail(ExtensionFor(row)) || ThumbnailRouting.UsesMediaProcess(ExtensionFor(row))
                    || NetworkPaths.Shared.IsNetwork(row.Path) || row.LinkKind is not null) continue;
                while (Queues[LoadGate].InFlight.Count >= 4 || LoadGate.CurrentCount <= 1)
                {
                    if (Environment.TickCount64 >= budget) return;
                    await Task.Delay(60, token);
                }
                await LoadThumbnailAsync(row, iconSize, token);
            }
        }
        catch (Exception)
        {
            // A cancelled or unreadable speculative request is retried if the row becomes visible.
        }
    }

    public static ImageSource? CachedThumbnail(FileRow row, int iconSize)
    {
        if (!ShouldUseThumbnails(row, iconSize))
        {
            return null;
        }

        var extension = ExtensionFor(row);
        var cache = CacheForExtension(extension);
        return cache.TryGetValue(CacheKey(row, iconSize, extension), out var source)
            ? source
            : null;
    }

    public static async Task<ImageSource?> LoadThumbnailAsync(FileRow row, int iconSize, CancellationToken cancellationToken)
    {
        if (!ShouldUseThumbnails(row, iconSize))
        {
            return null;
        }

        var extension = ExtensionFor(row);
        var cache = CacheForExtension(extension);
        var key = CacheKey(row, iconSize, extension);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var path = row.Path;
        var requestSize = ThumbnailSizeFor(iconSize);
        var isVideo = IsVideoThumbnail(extension);
        var videoFrame = isVideo
            ? VideoFrameForPath(path)
            : VideoThumbnailFrame.Default;
        var gate = isVideo
            ? NetworkPaths.Shared.IsNetwork(path) ? NetworkVideoLoadGate : VideoLoadGate
            : NetworkPaths.Shared.IsNetwork(path) ? NetworkImageLoadGate
            : ThumbnailRouting.UsesMediaProcess(extension) ? MediaLoadGate : LoadGate;
        var queue = Queues[gate];
        if (queue.InFlight.Count >= MaxInFlightThumbnails && !queue.InFlight.ContainsKey(key))
        {
            return null;
        }

        if (isVideo || ForegroundTaskScheduler.Shared.IsForegroundActive)
        {
            // Stay on the UI context: the loaders below construct XAML image sources.
            await ForegroundTaskScheduler.Shared.YieldOrThrottleAsync(cancellationToken);
            if (cache.TryGetValue(key, out cached))
            {
                return cached;
            }
        }

        // Counted before the load is started: the load checks it when it reaches the front of its queue, which
        // can be at once.
        using var wanted = Wanted.Want(key);
        // Register before the first await. A synchronously completed provider
        // must not leave a permanent, stale task in the request table.
        Lazy<Task<ImageSource?>>? next = null;
        next = new(() => LoadAndCacheThumbnailAsync(cache, key, path, extension, requestSize, videoFrame, isVideo, gate, next!));
        var task = queue.InFlight.GetOrAdd(key, next);
        return await task.Value.WaitAsync(cancellationToken);
    }

    private static BoundedLruCache<string, ImageSource> CacheForExtension(string extension) =>
        IsVideoThumbnail(extension) ? VideoCache : ImageCache;

    private static async Task<ImageSource?> LoadAndCacheThumbnailAsync(
        BoundedLruCache<string, ImageSource> cache,
        string key,
        string path,
        string extension,
        int requestSize,
        VideoThumbnailFrame videoFrame,
        bool isVideo,
        SemaphoreSlim gate,
        Lazy<Task<ImageSource?>> owner)
    {
        var queue = Queues[gate];
        bool Current() => queue.InFlight.TryGetValue(key, out var active) && ReferenceEquals(owner, active);
        try
        {
            await gate.WaitAsync();
            try
            {
                if (!Current() || !Wanted.IsWanted(key))
                {
                    // Nobody waits for it any more. It is asked for again if its row comes back.
                    return null;
                }

                if (isVideo && ForegroundTaskScheduler.Shared.IsForegroundActive)
                {
                    await ForegroundTaskScheduler.Shared.YieldOrThrottleAsync(CancellationToken.None);
                }

                if (cache.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                var (source, encodedBytes) = await LoadCoreAsync(path, extension, requestSize, videoFrame);
                if (!Current()) return null;
                if (source is not null)
                {
                    cache.Set(
                        key,
                        source,
                        ThumbnailCacheKey.EstimateDecodedBytes(requestSize, key, encodedBytes));
                }

                return source;
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            queue.InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<ImageSource?>>>(key, owner));
        }
    }

    private static async Task<(ImageSource? Source, int EncodedBytes)> LoadCoreAsync(
        string path,
        string extension,
        int requestSize,
        VideoThumbnailFrame videoFrame)
    {
        if (IsVideoThumbnail(extension) && _loadVideoThumbnailAsync is not null)
        {
            try
            {
                var bytes = await _loadVideoThumbnailAsync(path, (uint)requestSize, videoFrame.Percent, CancellationToken.None);
                if (bytes is not null && bytes.Length > 0)
                {
                    var source = await PreviewImageSourceFactory.FromBytesAsync(bytes, path, requestSize);
                    if (source is not null)
                    {
                        return (source, bytes.Length);
                    }
                }
            }
            catch
            {
                // The file service has no frame for this video: no decoder for it, the video process is missing,
                // or it took too long. Windows' own thumbnail gets the next chance.
            }
        }

        if (CanUseAppThumbnail(extension) && _loadImageThumbnailAsync is not null)
        {
            try
            {
                var bytes = await _loadImageThumbnailAsync(path, (uint)requestSize, CancellationToken.None);
                if (bytes is not null && bytes.Length > 0)
                {
                    var source = await PreviewImageSourceFactory.FromBytesAsync(bytes, path, requestSize);
                    return (source, bytes.Length);
                }
            }
            catch
            {
                // Windows thumbnail providers get the next chance before falling back to the file icon.
            }
        }

        if (CanUseWindowsThumbnail(extension))
        {
            var source = await LoadWindowsThumbnailAsync(path, requestSize);
            return (source, 0);
        }

        return (null, 0);
    }

    private static async Task<ImageSource?> LoadWindowsThumbnailAsync(string path, int requestSize)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(
                ThumbnailMode.SingleItem,
                (uint)requestSize,
                ThumbnailOptions.UseCurrentScale);
            if (thumbnail.Size == 0 || thumbnail.Type == ThumbnailType.Icon)
            {
                return null;
            }

            var bitmap = new BitmapImage
            {
                DecodePixelWidth = requestSize,
                DecodePixelType = DecodePixelType.Physical,
            };
            await bitmap.SetSourceAsync(thumbnail);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string CacheKey(FileRow row, int iconSize, string? resolvedExtension = null)
    {
        var size = ThumbnailSizeFor(iconSize);
        var extension = resolvedExtension ?? ExtensionFor(row);
        var videoFrame = IsVideoThumbnail(extension)
            ? VideoFrameForPath(row.Path).CacheToken
            : null;
        return ThumbnailCacheKey.Create(row.Path, row.Size, row.ModifiedText, size, videoFrame);
    }

    private static int ThumbnailSizeFor(int iconSize) =>
        Math.Clamp(iconSize <= 32 ? 64 : iconSize * 2, 64, UiSettings.IconSizeMax * 2);

    private static string ExtensionFor(FileRow row)
    {
        var extension = string.IsNullOrWhiteSpace(row.Extension)
            ? System.IO.Path.GetExtension(row.Path)
            : row.Extension;
        return extension.Trim().TrimStart('.').ToLowerInvariant();
    }

    private static bool CanUseAppThumbnail(string extension) =>
        ThumbnailRouting.CanUseAppThumbnail(extension);

    private static bool IsVideoThumbnail(string extension) =>
        MediaFolder.IsVideo(extension);

    private static bool CanUseWindowsThumbnail(string extension) =>
        ThumbnailRouting.CanUseWindowsThumbnail(extension);
}

