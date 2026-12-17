using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SpaceMapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-map-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void ScanRetainsFolderTotalsAndTheLargestChildren()
    {
        var child = Directory.CreateDirectory(Path.Combine(_root, "Photographs"));
        Directory.CreateDirectory(Path.Combine(_root, "Empty"));
        File.WriteAllBytes(Path.Combine(_root, "Cover"), new byte[1024]);
        for (var i = 0; i < 250; i++) File.WriteAllBytes(Path.Combine(child.FullName, $"{i}.png"), new byte[i]);

        var survey = SpaceMap.Scan(_root);
        var root = survey.Root;
        Assert.Equal(251L, root.Files);
        Assert.Equal(2L, root.Folders);
        Assert.Equal(0, root.Skipped);
        Assert.Empty(survey.Warnings);
        Assert.Equal((ulong)(249 * 250 / 2 + 1024), root.Bytes);
        Assert.Equal(3, root.Children!.Count);
        var photos = root.Children.First();
        Assert.Equal(child.Name, photos.Name);
        Assert.Equal("249.png", photos.Children!.First(i => i.Kind == SpaceKind.File).Name);
        Assert.Equal(SpaceMap.MaxChildren + 1, photos.Children!.Count);
        var smaller = Assert.Single(photos.Children, i => i.Kind == SpaceKind.Group);
        Assert.Equal(150L, smaller.Files);
        Assert.Equal((ulong)(149 * 150 / 2), smaller.Bytes);
        Assert.Equal(photos.Bytes, photos.Children.Aggregate(0UL, (bytes, next) => bytes + next.Bytes));
    }

    [Fact]
    public void MissingAndCancelledScansAreNotEmptyFolders()
    {
        Assert.Empty(SpaceMap.Scan(_root).Root.Children!);
        Assert.ThrowsAny<IOException>(() => SpaceMap.Scan(Path.Combine(_root, "missing")));
        Assert.ThrowsAny<ArgumentException>(() => SpaceMap.Scan("relative"));
        Assert.ThrowsAny<OperationCanceledException>(() => SpaceMap.Scan(_root, token: new(true)));
    }

    [Fact]
    public void ScanDoesNotFollowAReparsePoint()
    {
        var link = Path.Combine(_root, "loop");
        try { Directory.CreateSymbolicLink(link, _root); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; }
        var scan = SpaceMap.Scan(_root);
        Assert.Equal(1, scan.Root.Skipped);
        Assert.Single(scan.Warnings);
        Assert.ThrowsAny<IOException>(() => SpaceMap.Scan(link));
    }

    [Fact]
    public void TreemapCoversTheRectangleWithNoOverlapAndProportionalAreas()
    {
        var random = new Random(1337);
        for (var run = 0; run < 100; run++)
        {
            var width = random.Next(100, 1920);
            var height = random.Next(100, 1080);
            var items = Enumerable.Range(0, random.Next(2, 100)).Select(i => new SpaceItem($"{i}", SpaceKind.File,
                i == 1 ? 0 : (ulong)random.NextInt64(1, 4_000_000_000), 1, 0)).ToArray();
            var tiles = TreemapLayout.Fit(items, width, height);
            Assert.Equal(items.Length - 1, tiles.Count);
            var total = items.Sum(row => (double)row.Bytes);
            Assert.Equal((double)width * height, tiles.Sum(t => t.Width * t.Height), 5);
            for (var i = 0; i < tiles.Count; i++)
            {
                var a = tiles[i];
                Assert.True(a.Width > 0 && a.Height > 0);
                Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= width + 1e-7 && a.Y + a.Height <= height + 1e-7);
                Assert.Equal(width * (double)height * items[a.Index].Bytes / total, a.Width * a.Height, 5);
                for (var j = 0; j < i; j++)
                {
                    var b = tiles[j];
                    Assert.True(a.X + a.Width <= b.X + 1e-7 || b.X + b.Width <= a.X + 1e-7 ||
                        a.Y + a.Height <= b.Y + 1e-7 || b.Y + b.Height <= a.Y + 1e-7);
                }
            }
        }
    }

    [Fact]
    public void EmptyAndInvalidBoundsProduceNoTiles()
    {
        SpaceItem[] items = [new("Small", SpaceKind.File, 0, 1, 0)];
        Assert.Empty(TreemapLayout.Fit(items, 700, 900));
        Assert.Empty(TreemapLayout.Fit([], 700, 900));
        items[0] = items[0] with { Bytes = 1 };
        Assert.Empty(TreemapLayout.Fit(items, -20, 900));
        Assert.Empty(TreemapLayout.Fit(items, double.NaN, 900));
        Assert.Equal(new SpaceTile(0, 0, 0, 1200, 300), Assert.Single(TreemapLayout.Fit(items, 1200, 300)));
    }
}
