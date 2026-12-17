using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.Core;

namespace SimpleFile.App;

internal static class ShellIconLoader
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint ShgfiSysIconIndex = 0x000004000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeNormal = 0x00000080;
    private const int IldTransparent = 0x00000001;
    private const int ShilLarge = 0;
    private const int ShilSmall = 1;
    private const int ShilExtraLarge = 2;
    private const int ShilJumbo = 4;

    private const int MaxCachedIcons = 1024;
    private const long MaxCachedIconBytes = 16L * 1024 * 1024;
    private static readonly BoundedLruCache<string, BitmapImage> Cache = new(
        MaxCachedIcons, MaxCachedIconBytes, StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, object> InFlightLoads = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim IconLoadGate = new(4, 4);
    private static readonly SemaphoreSlim NetworkIconLoadGate = new(1, 1);

    public static BoundedLruCacheStats CacheStats => Cache.SnapshotStats();

    internal static int ActiveRequests => InFlightLoads.Count;

    internal static void SetCacheLimit(long bytes, bool clear)
    {
        Cache.SetMaxBytes(bytes);
        if (clear)
        {
            InFlightLoads.Clear();
            Cache.Clear();
        }
    }

    /// <summary>Raised on the UI thread when a file-specific icon has replaced its placeholder.</summary>
    public static event EventHandler? Changed;

    public static int InvalidatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        return InvalidatePath(ThumbnailCacheKey.InvalidationPredicate(path));
    }

    internal static int InvalidatePath(Func<string, bool> matches)
    {
        foreach (var request in InFlightLoads)
            if (matches(request.Key)) InFlightLoads.TryRemove(request);
        return Cache.RemoveWhere(matches);
    }

    public static BitmapImage? ForEntry(FileRow row, int iconSize, bool attributesOnly = false) =>
        ForEntry(row.Path, row.IsDir, iconSize, row.Size, row.ModifiedText,
            attributesOnly || CloudAvailability.IsOnlineOnly(row.AttributesText));

    public static BitmapImage? ForEntry(
        string path,
        bool isDirectory,
        int iconSize = 16,
        ulong knownSize = 0,
        string? knownModified = null,
        bool attributesOnly = false)
    {
        var requestedSize = NormalizeIconSize(iconSize);
        var fileSpecific = !attributesOnly && !isDirectory && ShouldUseActualFileIcon(path);
        var cacheKey = ThumbnailCacheKey.CreateIconKey(path, isDirectory, fileSpecific, requestedSize, knownSize, knownModified);

        try
        {
            if (Cache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            // Use SHGFI_USEFILEATTRIBUTES (useAttributes: true) for the initial call.
            // This never touches the filesystem and returns instantly.
            var png = LoadFromSystemImageListPng(path, isDirectory, requestedSize, useAttributes: true)
                ?? LoadPng(path, isDirectory, requestedSize, useAttributes: true);
            var icon = png is null
                ? CreateFallbackIcon(path, isDirectory, requestedSize)
                : PngToBitmapImage(png, requestedSize);
            Cache.Set(cacheKey, icon, ThumbnailCacheKey.EstimateDecodedBytes(requestedSize, cacheKey));

            // File-specific icons (exe, lnk, ico...) need the real file: extract the pixels on the
            // thread pool, then build the XAML image on the UI thread and tell realized rows.
            var owner = fileSpecific ? new object() : null;
            if (owner is not null && Cache.MaxBytes > 0
                && DispatcherQueue.GetForCurrentThread() is { } dispatcher
                && InFlightLoads.TryAdd(cacheKey, owner))
            {
                // A new request for this key can already own the slot after a
                // watcher event or cache clear. Only publish the current result.
                bool Finish() => InFlightLoads.TryRemove(new KeyValuePair<string, object>(cacheKey, owner));
                _ = Task.Run(async () =>
                {
                    byte[]? realPng;
                    try
                    {
                        var gate = NetworkPaths.Shared.IsNetwork(path) ? NetworkIconLoadGate : IconLoadGate;
                        await gate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            if (!InFlightLoads.TryGetValue(cacheKey, out var current) || !ReferenceEquals(current, owner)) return;
                            realPng = LoadFromSystemImageListPng(path, isDirectory, requestedSize, useAttributes: false)
                                ?? LoadPng(path, isDirectory, requestedSize, useAttributes: false);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                    catch
                    {
                        Finish();
                        // Best-effort; keep the extension-based icon.
                        return;
                    }

                    if (realPng is null)
                    {
                        Finish();
                        return;
                    }

                    if (!dispatcher.TryEnqueue(() =>
                    {
                        if (!Finish()) return;
                        try
                        {
                            var realIcon = PngToBitmapImage(realPng, requestedSize);
                            Cache.Set(cacheKey, realIcon, ThumbnailCacheKey.EstimateDecodedBytes(requestedSize, cacheKey));
                            // Rebinding only helps if the replacement fits. Otherwise this would
                            // schedule the same extraction again with a disabled or tiny cache.
                            if (Cache.MaxBytes >= ThumbnailCacheKey.EstimateDecodedBytes(requestedSize, cacheKey))
                                Changed?.Invoke(path, EventArgs.Empty);
                        }
                        catch
                        {
                            // Keep the placeholder icon.
                        }
                    }))
                    {
                        Finish();
                    }
                });
            }

            return icon;
        }
        catch
        {
            return TryCreateFallbackIcon(path, isDirectory, requestedSize);
        }
    }

    public static BitmapImage? ForPath(string path, int iconSize = 16, bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var requestedSize = NormalizeIconSize(iconSize);
        var treatAsDirectory = isDirectory || IsLikelyDirectoryPath(path);
        var cacheKey = ThumbnailCacheKey.CreatePathIconKey(path, treatAsDirectory, requestedSize);
        try
        {
            if (Cache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            // Avoid Directory.Exists() which triggers network I/O. Instead, infer
            // from path shape unless the caller already knows this is a directory.
            var png = LoadFromSystemImageListPng(path, treatAsDirectory, requestedSize, useAttributes: true)
                ?? LoadPng(path, treatAsDirectory, requestedSize, useAttributes: true);
            var icon = png is null
                ? CreateFallbackIcon(path, treatAsDirectory, requestedSize)
                : PngToBitmapImage(png, requestedSize);
            Cache.Set(cacheKey, icon, ThumbnailCacheKey.EstimateDecodedBytes(requestedSize, cacheKey));
            return icon;
        }
        catch
        {
            return TryCreateFallbackIcon(path, treatAsDirectory, requestedSize);
        }
    }

    private static int NormalizeIconSize(int iconSize)
        => UiSettings.NormalizeIconSize(iconSize);

    private static bool ShouldUseActualFileIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".exe" or ".ico" or ".cur" or ".lnk" or ".url" => true,
            _ => false,
        };
    }

    private static bool IsLikelyDirectoryPath(string path) =>
        path.EndsWith('\\') || path.EndsWith('/');

    private static bool ShouldRejectGenericIconIndex(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return true;
        }

        return System.IO.Path.GetExtension(path) is { Length: > 0 };
    }

    private static BitmapImage CreateFallbackIcon(string path, bool isDirectory, int iconSize)
    {
        var size = Math.Clamp(iconSize, UiSettings.IconSizeMin, UiSettings.IconSizeMax);
        using var bitmap = new Bitmap(size, size);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);

        if (isDirectory)
        {
            DrawFolderFallback(graphics, size);
        }
        else
        {
            DrawFileFallback(graphics, size, ExtensionLabel(path));
        }

        using var memory = new MemoryStream();
        bitmap.Save(memory, ImageFormat.Png);
        memory.Position = 0;
        var image = new BitmapImage
        {
            DecodePixelWidth = size,
            DecodePixelType = DecodePixelType.Physical,
        };
        image.SetSource(memory.AsRandomAccessStream());
        return image;
    }

    private static BitmapImage? TryCreateFallbackIcon(string path, bool isDirectory, int iconSize)
    {
        try
        {
            return CreateFallbackIcon(path, isDirectory, iconSize);
        }
        catch
        {
            return null;
        }
    }

    private static void DrawFolderFallback(Graphics graphics, int size)
    {
        var scale = size / 96f;
        using var shadow = new SolidBrush(Color.FromArgb(28, 0, 0, 0));
        using var back = new SolidBrush(Color.FromArgb(255, 218, 177, 76));
        using var front = new SolidBrush(Color.FromArgb(255, 244, 194, 82));
        using var stroke = new Pen(Color.FromArgb(255, 166, 126, 44), Math.Max(1f, scale));
        var radius = 7f * scale;
        FillRoundedRectangle(graphics, shadow, 12 * scale, 31 * scale, 72 * scale, 46 * scale, radius);
        FillRoundedRectangle(graphics, back, 10 * scale, 25 * scale, 76 * scale, 47 * scale, radius);
        FillRoundedRectangle(graphics, front, 10 * scale, 34 * scale, 76 * scale, 43 * scale, radius);
        graphics.DrawPath(stroke, RoundedRectanglePath(10 * scale, 34 * scale, 76 * scale, 43 * scale, radius));
        using var tabPath = new GraphicsPath();
        tabPath.AddLine(13 * scale, 25 * scale, 36 * scale, 25 * scale);
        tabPath.AddLine(43 * scale, 34 * scale, 13 * scale, 34 * scale);
        tabPath.CloseFigure();
        graphics.FillPath(back, tabPath);
    }

    private static void DrawFileFallback(Graphics graphics, int size, string label)
    {
        var scale = size / 96f;
        using var page = new SolidBrush(Color.FromArgb(255, 245, 247, 251));
        using var fold = new SolidBrush(Color.FromArgb(255, 221, 227, 237));
        using var stroke = new Pen(Color.FromArgb(255, 116, 126, 146), Math.Max(1f, scale));
        using var labelBrush = new SolidBrush(Color.FromArgb(255, 50, 61, 79));
        using var labelBack = new SolidBrush(Color.FromArgb(255, 222, 232, 247));

        var left = 23 * scale;
        var top = 10 * scale;
        var width = 50 * scale;
        var height = 76 * scale;
        var foldSize = 16 * scale;

        using var outline = new GraphicsPath();
        outline.AddLine(left, top, left + width - foldSize, top);
        outline.AddLine(left + width, top + foldSize, left + width, top + height);
        outline.AddLine(left + width, top + height, left, top + height);
        outline.AddLine(left, top + height, left, top);
        outline.CloseFigure();
        graphics.FillPath(page, outline);
        graphics.DrawPath(stroke, outline);

        using var foldPath = new GraphicsPath();
        foldPath.AddLine(left + width - foldSize, top, left + width - foldSize, top + foldSize);
        foldPath.AddLine(left + width - foldSize, top + foldSize, left + width, top + foldSize);
        foldPath.CloseFigure();
        graphics.FillPath(fold, foldPath);
        graphics.DrawPath(stroke, foldPath);

        FillRoundedRectangle(graphics, labelBack, 28 * scale, 57 * scale, 40 * scale, 17 * scale, 4 * scale);
        using var font = new Font("Segoe UI", Math.Max(6f, 9f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        graphics.DrawString(label, font, labelBrush, new RectangleF(28 * scale, 57 * scale, 40 * scale, 17 * scale), format);
    }

    private static void FillRoundedRectangle(Graphics graphics, Brush brush, float x, float y, float width, float height, float radius)
    {
        using var path = RoundedRectanglePath(x, y, width, height, radius);
        graphics.FillPath(brush, path);
    }

    private static GraphicsPath RoundedRectanglePath(float x, float y, float width, float height, float radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(x, y, diameter, diameter, 180, 90);
        path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
        path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
        path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string ExtensionLabel(string path)
    {
        var extension = System.IO.Path.GetExtension(path).Trim().TrimStart('.');
        return extension.Length switch
        {
            0 => "FILE",
            <= 4 => extension.ToUpperInvariant(),
            _ => extension[..4].ToUpperInvariant(),
        };
    }

    private static byte[]? LoadPng(string path, bool isDirectory, int iconSize, bool useAttributes = true)
    {
        var info = new ShFileInfo();
        var attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
        var flags = ShgfiIcon | ShgfiSysIconIndex | (iconSize <= 16 ? ShgfiSmallIcon : ShgfiLargeIcon);

        if (useAttributes)
        {
            flags |= ShgfiUseFileAttributes;
        }

        var result = SHGetFileInfo(string.IsNullOrWhiteSpace(path) ? "file" : path, attributes, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        if (info.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (result == IntPtr.Zero
                || (useAttributes && info.iIcon == 0 && ShouldRejectGenericIconIndex(path, isDirectory)))
            {
                return null;
            }

            using var icon = Icon.FromHandle(info.hIcon);
            using var bitmap = icon.ToBitmap();
            return BitmapToPng(bitmap, iconSize);
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(info.hIcon);
        }
    }

    private static byte[]? LoadFromSystemImageListPng(string path, bool isDirectory, int iconSize, bool useAttributes)
    {
        IImageList? imageList = null;
        try
        {
            var info = new ShFileInfo();
            var attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
            var flags = ShgfiSysIconIndex;
            if (useAttributes)
            {
                flags |= ShgfiUseFileAttributes;
            }

            var result = SHGetFileInfo(string.IsNullOrWhiteSpace(path) ? "file" : path, attributes, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
            if (result == IntPtr.Zero
                || (useAttributes && info.iIcon == 0 && ShouldRejectGenericIconIndex(path, isDirectory)))
            {
                return null;
            }

            var imageListSize = iconSize switch
            {
                <= 16 => ShilSmall,
                <= 32 => ShilLarge,
                <= 48 => ShilExtraLarge,
                _ => ShilJumbo,
            };

            var iidImageList = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            if (SHGetImageList(imageListSize, ref iidImageList, out imageList) != 0 || imageList is null)
            {
                return null;
            }

            return imageList.GetIcon(info.iIcon, IldTransparent, out var hIcon) == 0 && hIcon != IntPtr.Zero
                ? IconToPng(hIcon, iconSize)
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (imageList is not null)
            {
                Marshal.ReleaseComObject(imageList);
            }
        }
    }

    private static byte[]? IconToPng(IntPtr hIcon, int iconSize)
    {
        try
        {
            using var icon = Icon.FromHandle(hIcon);
            using var bitmap = icon.ToBitmap();
            return BitmapToPng(bitmap, iconSize);
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    /// <summary>GDI work only; safe on any thread.</summary>
    private static byte[] BitmapToPng(Bitmap bitmap, int iconSize)
    {
        using var normalized = NormalizeIconBitmap(bitmap, iconSize);
        using var memory = new MemoryStream();
        normalized.Save(memory, ImageFormat.Png);
        return memory.ToArray();
    }

    /// <summary>Creates the XAML image source; must run on the UI thread.</summary>
    private static BitmapImage PngToBitmapImage(byte[] png, int iconSize)
    {
        using var memory = new MemoryStream(png);
        var image = new BitmapImage
        {
            DecodePixelWidth = Math.Clamp(iconSize, UiSettings.IconSizeMin, UiSettings.IconSizeMax),
            DecodePixelType = DecodePixelType.Physical,
        };
        image.SetSource(memory.AsRandomAccessStream());
        return image;
    }

    private static Bitmap NormalizeIconBitmap(Bitmap source, int iconSize)
    {
        var outputSize = Math.Clamp(iconSize, UiSettings.IconSizeMin, UiSettings.IconSizeMax);
        var content = FindOpaqueBounds(source);
        if (content.IsEmpty)
        {
            content = new Rectangle(0, 0, source.Width, source.Height);
        }

        var padding = Math.Max(2, (int)Math.Round(Math.Max(content.Width, content.Height) * 0.10));
        content.Inflate(padding, padding);
        content.Intersect(new Rectangle(0, 0, source.Width, source.Height));

        var destination = new Bitmap(outputSize, outputSize, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(destination);
        graphics.Clear(Color.Transparent);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var scale = Math.Min(outputSize / (float)content.Width, outputSize / (float)content.Height);
        var width = Math.Max(1, content.Width * scale);
        var height = Math.Max(1, content.Height * scale);
        var target = new RectangleF((outputSize - width) / 2f, (outputSize - height) / 2f, width, height);
        var sourceRect = new RectangleF(content.X, content.Y, content.Width, content.Height);
        graphics.DrawImage(source, target, sourceRect, GraphicsUnit.Pixel);
        return destination;
    }

    private static Rectangle FindOpaqueBounds(Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            return Rectangle.Empty;
        }

        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;

        var data = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            var stride = Math.Abs(data.Stride);
            var pixels = new byte[stride * height];
            var scan0 = data.Stride >= 0
                ? data.Scan0
                : IntPtr.Add(data.Scan0, data.Stride * (height - 1));
            Marshal.Copy(scan0, pixels, 0, pixels.Length);

            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var x = 0; x < width; x++)
                {
                    // Format32bppArgb is little-endian BGRA in memory; alpha is at +3.
                    if (pixels[rowStart + (x * 4) + 3] <= 8)
                    {
                        continue;
                    }

                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return maxX < minX || maxY < minY
            ? Rectangle.Empty
            : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(
        int iImageList,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IImageList? ppv);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig]
        int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);

        [PreserveSig]
        int ReplaceIcon(int i, IntPtr hicon, ref int pi);

        [PreserveSig]
        int SetOverlayImage(int iImage, int iOverlay);

        [PreserveSig]
        int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);

        [PreserveSig]
        int AddMasked(IntPtr hbmImage, int crMask, ref int pi);

        [PreserveSig]
        int Draw(IntPtr pimldp);

        [PreserveSig]
        int Remove(int i);

        [PreserveSig]
        int GetIcon(int i, int flags, out IntPtr picon);
    }
}

public sealed class ShellIconImage : Microsoft.UI.Xaml.Controls.UserControl
{
    public static readonly Microsoft.UI.Xaml.DependencyProperty PathProperty =
        Microsoft.UI.Xaml.DependencyProperty.Register(
            nameof(Path),
            typeof(string),
            typeof(ShellIconImage),
            new Microsoft.UI.Xaml.PropertyMetadata(null, OnIconPropertyChanged));

    public static readonly Microsoft.UI.Xaml.DependencyProperty IconSizeProperty =
        Microsoft.UI.Xaml.DependencyProperty.Register(
            nameof(IconSize),
            typeof(int),
            typeof(ShellIconImage),
            new Microsoft.UI.Xaml.PropertyMetadata(16, OnIconPropertyChanged));

    private readonly Microsoft.UI.Xaml.Controls.Image _image = new()
    {
        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
        HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
        VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
    };

    public ShellIconImage()
    {
        Content = _image;
        IsTabStop = false;
        IsHitTestVisible = false;
        Width = 16;
        Height = 16;
    }

    public string? Path
    {
        get => (string?)GetValue(PathProperty);
        set => SetValue(PathProperty, value);
    }

    public int IconSize
    {
        get => (int)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    private static void OnIconPropertyChanged(Microsoft.UI.Xaml.DependencyObject sender, Microsoft.UI.Xaml.DependencyPropertyChangedEventArgs args)
    {
        if (sender is ShellIconImage image)
        {
            image.RefreshIcon();
        }
    }

    private void RefreshIcon()
    {
        _image.Width = IconSize;
        _image.Height = IconSize;
        _image.Source = string.IsNullOrWhiteSpace(Path)
            ? null
            : ShellIconLoader.ForPath(Path, IconSize, IsDirectory);
    }

    public static readonly Microsoft.UI.Xaml.DependencyProperty IsDirectoryProperty =
        Microsoft.UI.Xaml.DependencyProperty.Register(
            nameof(IsDirectory),
            typeof(bool),
            typeof(ShellIconImage),
            new Microsoft.UI.Xaml.PropertyMetadata(false, OnIconPropertyChanged));

    public bool IsDirectory
    {
        get => (bool)GetValue(IsDirectoryProperty);
        set => SetValue(IsDirectoryProperty, value);
    }
}
