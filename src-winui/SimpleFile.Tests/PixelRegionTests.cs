using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The pictures of the transfer guide are cut out of what the UI smoke renders: a part of a dialog out of the
/// whole of it, laid over an opaque colour, and checked not to be empty.
/// </summary>
public class PixelRegionTests
{
    /// <summary>A picture whose pixel at (x, y) has blue = x, green = y, red = 9 and is opaque.</summary>
    private static PixelRegion.Picture Grid(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at] = (byte)x;
                pixels[at + 1] = (byte)y;
                pixels[at + 2] = 9;
                pixels[at + 3] = 255;
            }
        }

        return new PixelRegion.Picture(pixels, width, height);
    }

    private static (byte X, byte Y) At(PixelRegion.Picture picture, int x, int y) =>
        (picture.Pixels[(y * picture.Width + x) * 4], picture.Pixels[(y * picture.Width + x) * 4 + 1]);

    [Fact]
    public void APartIsCutOutRowByRow()
    {
        var part = PixelRegion.Crop(Grid(10, 8), x: 2, y: 3, width: 4, height: 2);

        Assert.Equal((4, 2), (part.Width, part.Height));
        Assert.Equal(4 * 2 * 4, part.Pixels.Length);
        Assert.Equal((2, 3), At(part, 0, 0));
        Assert.Equal((5, 3), At(part, 3, 0));
        Assert.Equal((2, 4), At(part, 0, 1));
        Assert.Equal((5, 4), At(part, 3, 1));
    }

    /// <summary>
    /// A part is measured in the units the layout uses; the picture has more pixels than that on a display that
    /// is scaled. The margin is in layout units as well, and is kept on every side.
    /// </summary>
    [Fact]
    public void APartIsScaledToThePictureAndGivenItsMargin()
    {
        var part = PixelRegion.Crop(Grid(40, 40), x: 5, y: 6, width: 4, height: 3, scale: 2, margin: 1);

        // (5 - 1) * 2 = 8 to (5 + 4 + 1) * 2 = 20 across, (6 - 1) * 2 = 10 to (6 + 3 + 1) * 2 = 20 down.
        Assert.Equal((12, 10), (part.Width, part.Height));
        Assert.Equal((8, 10), At(part, 0, 0));
        Assert.Equal((19, 19), At(part, 11, 9));
    }

    [Fact]
    public void APartOfAFractionOfAPixelTakesTheWholePixel()
    {
        var part = PixelRegion.Crop(Grid(10, 10), x: 1.5, y: 1.5, width: 2, height: 2);

        // 1.5 to 3.5 covers pixels 1, 2 and 3.
        Assert.Equal((3, 3), (part.Width, part.Height));
        Assert.Equal((1, 1), At(part, 0, 0));
        Assert.Equal((3, 3), At(part, 2, 2));
    }

    [Fact]
    public void APartThatReachesOutsideIsCutAtThePicturesEdge()
    {
        var part = PixelRegion.Crop(Grid(10, 8), x: 7, y: 6, width: 20, height: 20, margin: 2);

        Assert.Equal((5, 4), (part.Width, part.Height));
        Assert.Equal((5, 4), At(part, 0, 0));
        Assert.Equal((9, 7), At(part, 4, 3));

        var corner = PixelRegion.Crop(Grid(10, 8), x: -5, y: -5, width: 7, height: 6);
        Assert.Equal((2, 1), (corner.Width, corner.Height));
        Assert.Equal((0, 0), At(corner, 0, 0));
    }

    /// <summary>A part that is not in the picture at all is one pixel of it, never a picture without a size.</summary>
    [Fact]
    public void APartOutsideThePictureIsOnePixel()
    {
        var beyond = PixelRegion.Crop(Grid(10, 8), x: 50, y: 50, width: 4, height: 4);
        Assert.Equal((1, 1), (beyond.Width, beyond.Height));
        Assert.Equal((9, 7), At(beyond, 0, 0));

        var before = PixelRegion.Crop(Grid(10, 8), x: -50, y: -50, width: 4, height: 4);
        Assert.Equal((1, 1), (before.Width, before.Height));
        Assert.Equal((0, 0), At(before, 0, 0));
    }

    [Fact]
    public void APictureThatDoesNotHoldItsPixelsIsRefused()
    {
        Assert.Throws<ArgumentException>(() => PixelRegion.Crop(new PixelRegion.Picture(new byte[10], 2, 2), 0, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => PixelRegion.Crop(new PixelRegion.Picture([], 0, 0), 0, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => PixelRegion.Crop(Grid(4, 4), 0, 0, 1, 1, scale: 0));
    }

    /// <summary>
    /// A section longer than a dialog shows at once is rendered a screenful at a time: what is scrolled far out
    /// of view is not drawn. The screenfuls are put one below the other again.
    /// </summary>
    [Fact]
    public void PicturesOfOneWidthAreStackedInTheirOrder()
    {
        var whole = Grid(5, 7);
        var first = PixelRegion.Crop(whole, 0, 0, 5, 3);
        var second = PixelRegion.Crop(whole, 0, 3, 5, 1);
        var third = PixelRegion.Crop(whole, 0, 4, 5, 3);

        var stacked = PixelRegion.Stack([first, second, third]);

        Assert.Equal((5, 7), (stacked.Width, stacked.Height));
        Assert.Equal(whole.Pixels, stacked.Pixels);

        var one = PixelRegion.Stack([second]);
        Assert.Equal((5, 1), (one.Width, one.Height));
        Assert.Equal(second.Pixels, one.Pixels);
    }

    [Fact]
    public void PicturesOfDifferentWidthsAreNotStacked()
    {
        Assert.Throws<ArgumentException>(() => PixelRegion.Stack([Grid(5, 2), Grid(4, 2)]));
        Assert.Throws<ArgumentException>(() => PixelRegion.Stack([]));
        Assert.Throws<ArgumentException>(() => PixelRegion.Stack([Grid(5, 2), new PixelRegion.Picture(new byte[3], 5, 2)]));
    }

    /// <summary>
    /// What is rendered has its colours multiplied by its opacity already. Over a backing, a clear pixel becomes
    /// the backing, an opaque one stays, and one in between is the two mixed.
    /// </summary>
    [Fact]
    public void ClearPixelsAreLaidOverABacking()
    {
        byte[] pixels =
        [
            0, 0, 0, 0,          // clear
            10, 20, 30, 255,     // opaque
            50, 50, 50, 128,     // half: 100 at half opacity
        ];

        PixelRegion.Flatten(pixels, blue: 200, green: 100, red: 0);

        Assert.Equal(new byte[] { 200, 100, 0, 255 }, pixels[..4]);
        Assert.Equal(new byte[] { 10, 20, 30, 255 }, pixels[4..8]);
        // 50 + 200 * 127 / 255 = 149.6, 50 + 100 * 127 / 255 = 99.8, 50 + 0.
        Assert.Equal(new byte[] { 150, 100, 50, 255 }, pixels[8..12]);
    }

    [Fact]
    public void FlatteningNeverPassesWhite()
    {
        // Not a colour multiplied by its opacity: more than the opacity allows. It must not wrap around.
        byte[] pixels = [250, 250, 250, 10];

        PixelRegion.Flatten(pixels, blue: 255, green: 255, red: 255);

        Assert.Equal(new byte[] { 255, 255, 255, 255 }, pixels);
    }

    /// <summary>
    /// How many colours a band of rows holds says whether anything was drawn there: a part of a dialog that was
    /// scrolled out of view and not rendered is one colour from edge to edge.
    /// </summary>
    [Fact]
    public void TheColoursOfABandOfRowsAreCounted()
    {
        var picture = Grid(6, 4);

        // Each row has six colours (blue is the column), and no two rows share one (green is the row).
        Assert.Equal(6, PixelRegion.Colours(picture, fromRow: 0, toRow: 1, atMost: 100));
        Assert.Equal(12, PixelRegion.Colours(picture, fromRow: 1, toRow: 3, atMost: 100));
        Assert.Equal(24, PixelRegion.Colours(picture, fromRow: 0, toRow: 4, atMost: 100));
        Assert.Equal(5, PixelRegion.Colours(picture, fromRow: 0, toRow: 4, atMost: 5));
        Assert.Equal(0, PixelRegion.Colours(picture, fromRow: 2, toRow: 2, atMost: 100));
        // Rows outside the picture are not there to be counted.
        Assert.Equal(6, PixelRegion.Colours(picture, fromRow: 3, toRow: 99, atMost: 100));
        Assert.Equal(6, PixelRegion.Colours(picture, fromRow: -9, toRow: 1, atMost: 100));

        var blank = new PixelRegion.Picture(new byte[6 * 4 * 4], 6, 4);
        Assert.Equal(1, PixelRegion.Colours(blank, fromRow: 0, toRow: 4, atMost: 100));
    }
}
