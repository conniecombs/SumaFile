namespace SimpleFile.Core;

/// <summary>
/// Work on a rendered picture held as rows of BGRA bytes, four to a pixel: cutting a part out of it, laying it
/// over an opaque colour, and counting the colours of some of its rows.
/// </summary>
public static class PixelRegion
{
    /// <summary>A picture: <see cref="Width"/> times <see cref="Height"/> pixels, row after row, BGRA.</summary>
    public sealed record Picture(byte[] Pixels, int Width, int Height);

    /// <summary>
    /// The part of <paramref name="picture"/> that a rectangle covers. The rectangle and its
    /// <paramref name="margin"/> are in the units of a layout, <paramref name="scale"/> pixels to the unit; a
    /// pixel the rectangle covers partly is taken whole. What reaches outside the picture is cut at its edge, and
    /// a rectangle that is not in the picture at all gives the one pixel nearest to it.
    /// </summary>
    public static Picture Crop(
        Picture picture,
        double x,
        double y,
        double width,
        double height,
        double scale = 1,
        double margin = 0)
    {
        ArgumentNullException.ThrowIfNull(picture);
        Check(picture);
        if (!(scale > 0) || !double.IsFinite(scale))
        {
            throw new ArgumentException("The scale of a picture is a positive number.", nameof(scale));
        }

        var left = Math.Clamp(Pixel(Math.Floor((x - margin) * scale)), 0, picture.Width - 1);
        var top = Math.Clamp(Pixel(Math.Floor((y - margin) * scale)), 0, picture.Height - 1);
        var right = Math.Clamp(Pixel(Math.Ceiling((x + width + margin) * scale)), left + 1, picture.Width);
        var bottom = Math.Clamp(Pixel(Math.Ceiling((y + height + margin) * scale)), top + 1, picture.Height);

        var rowBytes = (right - left) * 4;
        var pixels = new byte[rowBytes * (bottom - top)];
        for (var row = top; row < bottom; row++)
        {
            Buffer.BlockCopy(picture.Pixels, (row * picture.Width + left) * 4, pixels, (row - top) * rowBytes, rowBytes);
        }

        return new Picture(pixels, right - left, bottom - top);
    }

    /// <summary>Pictures of one width, one below the other in the order given.</summary>
    public static Picture Stack(IReadOnlyList<Picture> pictures)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        if (pictures.Count == 0)
        {
            throw new ArgumentException("There is no picture to stack.", nameof(pictures));
        }

        var width = pictures[0].Width;
        var height = 0;
        foreach (var picture in pictures)
        {
            Check(picture);
            if (picture.Width != width)
            {
                throw new ArgumentException(
                    $"A picture {picture.Width} pixels wide cannot go below one of {width}.", nameof(pictures));
            }

            height += picture.Height;
        }

        var pixels = new byte[(long)width * height * 4];
        var at = 0;
        foreach (var picture in pictures)
        {
            Buffer.BlockCopy(picture.Pixels, 0, pixels, at, picture.Pixels.Length);
            at += picture.Pixels.Length;
        }

        return new Picture(pixels, width, height);
    }

    /// <summary>
    /// Lays pixels whose colours are already multiplied by their opacity over an opaque backing, in place:
    /// afterwards every pixel is opaque.
    /// </summary>
    public static void Flatten(byte[] pixels, byte blue, byte green, byte red)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        for (var at = 0; at + 3 < pixels.Length; at += 4)
        {
            var clear = 255 - pixels[at + 3];
            if (clear == 0)
            {
                continue;
            }

            pixels[at] = Over(pixels[at], blue, clear);
            pixels[at + 1] = Over(pixels[at + 1], green, clear);
            pixels[at + 2] = Over(pixels[at + 2], red, clear);
            pixels[at + 3] = 255;
        }
    }

    /// <summary>
    /// How many different colours the rows from <paramref name="fromRow"/> up to, not including,
    /// <paramref name="toRow"/> hold, counted no further than <paramref name="atMost"/>. One colour from edge to
    /// edge means nothing was drawn there.
    /// </summary>
    public static int Colours(Picture picture, int fromRow, int toRow, int atMost)
    {
        ArgumentNullException.ThrowIfNull(picture);
        Check(picture);
        var first = Math.Clamp(fromRow, 0, picture.Height);
        var end = Math.Clamp(toRow, first, picture.Height);
        var seen = new HashSet<uint>();
        for (var at = first * picture.Width * 4; at < end * picture.Width * 4 && seen.Count < atMost; at += 4)
        {
            seen.Add(BitConverter.ToUInt32(picture.Pixels, at));
        }

        return seen.Count;
    }

    private static void Check(Picture picture)
    {
        if (picture.Width <= 0 || picture.Height <= 0 || picture.Pixels.Length != (long)picture.Width * picture.Height * 4)
        {
            throw new ArgumentException(
                $"A picture of {picture.Width} by {picture.Height} pixels does not have {picture.Pixels.Length} bytes.",
                nameof(picture));
        }
    }

    /// <summary>A coordinate as a whole pixel, kept within what an int holds.</summary>
    private static int Pixel(double value) =>
        double.IsNaN(value) ? 0 : (int)Math.Clamp(value, int.MinValue / 2, int.MaxValue / 2);

    private static byte Over(byte colour, byte backing, int clear) =>
        (byte)Math.Min(255, colour + (backing * clear + 127) / 255);
}
