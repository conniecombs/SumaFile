using System.Security.Cryptography;
using Windows.Graphics.Imaging;

namespace SumaFile.IntelligentAutoTagger;

internal sealed record LocalImage(byte[] Pixels, byte[] Digest)
{
    internal const long MaxBytes = 64L * 1024 * 1024;

    internal static void RequireLocal(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal) ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Choose a local drive path.");
        var ancestors = new Stack<string>();
        for (string? item = path; item != null; item = Path.GetDirectoryName(item)) ancestors.Push(item);
        const FileAttributes recall = (FileAttributes)(0x40000 | 0x400000);
        foreach (var item in ancestors)
        {
            if ((File.GetAttributes(item) & (FileAttributes.ReparsePoint | FileAttributes.Offline | recall)) != 0)
                throw new InvalidDataException("Links and offline placeholders are skipped.");
        }
    }

    internal static FileStream Open(string path, long maxBytes)
    {
        RequireLocal(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length == 0 || stream.Length > maxBytes)
                throw new InvalidDataException("Empty file or file above the size limit.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task<LocalImage> ReadAsync(string path, int side, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var codec = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => BitmapDecoder.JpegDecoderId,
            ".png" => BitmapDecoder.PngDecoderId,
            ".bmp" => BitmapDecoder.BmpDecoderId,
            ".tif" or ".tiff" => BitmapDecoder.TiffDecoderId,
            _ => throw new InvalidDataException("Choose a JPEG, PNG, BMP or single-page TIFF.")
        };
        using var file = Open(path, MaxBytes);
        var digest = await SHA256.HashDataAsync(file, ct);
        file.Position = 0;
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(ct);
        uint w = decoder.OrientedPixelWidth, h = decoder.OrientedPixelHeight;
        if (decoder.FrameCount != 1 || w == 0 || h == 0 || (ulong)w * h > 60_000_000 || Math.Max(w, h) > 16UL * Math.Min(w, h))
            throw new InvalidDataException("Choose a still image up to 60 MP with aspect ratio at most 16:1.");

        // SigLIP 2 FixRes expects the full frame resized directly to a square.
        var scaled = new BitmapTransform
        {
            ScaledWidth = (uint)side, ScaledHeight = (uint)side, InterpolationMode = BitmapInterpolationMode.Linear
        };
        var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, scaled,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct)).DetachPixelData();
        if (pixels.Length != side * side * 4) throw new InvalidDataException("Unexpected image dimensions.");
        // Flatten transparency over white. Review shows the same pixels the model scored.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int alpha = pixels[i + 3];
            for (int c = 0; c < 3; c++) pixels[i + c] = (byte)(255 - (255 - pixels[i + c]) * alpha / 255);
            pixels[i + 3] = 255;
        }
        return new LocalImage(pixels, digest);
    }

    internal void WriteTensor(Span<float> rgb)
    {
        int size = Pixels.Length / 4;
        for (int channel = 0; channel < 3; ++channel)
            for (int i = 0; i < size; ++i)
                rgb[channel * size + i] = Pixels[i * 4 + 2 - channel] / 127.5f - 1f;
    }
}
