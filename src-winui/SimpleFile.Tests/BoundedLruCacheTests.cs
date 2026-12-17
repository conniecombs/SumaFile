using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class BoundedLruCacheTests
{
    [Fact]
    public void WatchEvictionRespectsComponentBoundariesAcrossCacheKeyTypes()
    {
        var matches = ThumbnailCacheKey.InvalidationPredicate(" c:/ALBUM/旅行/ ");
        Assert.True(matches(ThumbnailCacheKey.Create(@"C:\album\旅行", 0, null, 96)));
        Assert.True(matches(ThumbnailCacheKey.CreateIconKey(@"C:\Album\旅行\a.ICO", false, true, 32)));
        Assert.True(matches(ThumbnailCacheKey.CreatePathIconKey(@"C:\album\旅行\A.ico", false, 32)));
        Assert.False(matches(ThumbnailCacheKey.Create(@"C:\album\旅行2\image.jpg", 1, "now", 96)));
        Assert.False(matches(ThumbnailCacheKey.CreateIconKey(@"C:\album\旅行\a.txt", false, false, 16)));
        Assert.False(matches(ThumbnailCacheKey.CreatePathIconKey(@"D:\album\旅行\a.ico", false, 32)));
        Assert.True(ThumbnailCacheKey.MatchesPathOrSubtree(@"C:\Pictures\A", "c:/"));
        Assert.True(ThumbnailCacheKey.MatchesPathOrSubtree("//NAS/share/Folder/a.jpg", @"\\nas\Share"));
        Assert.False(ThumbnailCacheKey.MatchesPathOrSubtree(null, @"C:\"));
    }

    [Fact]
    public void KeysUseOnlyTheSuppliedListingStamp()
    {
        var file = Path.GetTempFileName();
        try
        {
            var icon = ThumbnailCacheKey.CreateIconKey(file, false, true, 32);
            var thumb = ThumbnailCacheKey.Create(file, 0, null, 96);
            File.WriteAllText(file, "changed");
            Assert.Equal(icon, ThumbnailCacheKey.CreateIconKey(file, false, true, 32));
            Assert.Equal(thumb, ThumbnailCacheKey.Create(file, 0, null, 96));
            Assert.NotEqual(icon, ThumbnailCacheKey.CreateIconKey(file, false, true, 32, 7, "new stamp"));
            Assert.NotEqual(thumb, ThumbnailCacheKey.Create(file, 7, "new stamp", 96));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(@"C:\Photos", "modify")]
    [InlineData(@"C:\Photos\renamed.jpg", "rename")]
    public void SingleEditKeepsSiblingsWarmUntilOverflowOrAmbiguousRename(string path, string kind)
    {
        var cache = new BoundedLruCache<string, string>(10, 500);
        string[] keys = [.. new[] { "A", "B", "C", @"nested\D" }
            .Select(name => ThumbnailCacheKey.Create($@"C:\Photos\{name}.jpg", 123, "now", 64))];
        foreach (var key in keys)
        {
            cache.Set(key, key, 10);
        }

        var edit = ThumbnailCacheKey.InvalidationRoot(@"C:\Photos\A.jpg", "modify");
        Assert.Equal(1, cache.RemoveWhere(key => ThumbnailCacheKey.MatchesPathOrSubtree(key, edit)));
        Assert.False(cache.TryGetValue(keys[0], out _));
        Assert.All(keys[1..], key => Assert.True(cache.TryGetValue(key, out _)));
        var folder = ThumbnailCacheKey.InvalidationRoot(path, kind);
        Assert.Equal(3, cache.RemoveWhere(key => ThumbnailCacheKey.MatchesPathOrSubtree(key, folder)));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ScrollingBeyondCapacityRetainsRecentlyViewedImages()
    {
        var cache = new BoundedLruCache<string, string>(3, 100);
        cache.Set("a", "A", 20);
        cache.Set("b", "B", 20);
        cache.Set("c", "C", 20);
        Assert.True(cache.TryGetValue("a", out _));
        cache.Set("d", "D", 20);
        Assert.False(cache.TryGetValue("b", out _));
        Assert.True(cache.TryGetValue("a", out _));
        Assert.True(cache.TryGetValue("c", out _));
        Assert.Equal(60, cache.EstimatedBytes);
    }

    [Fact]
    public void MemoryBudgetEvictsOnlyWhatInsertionNeedsAndBypassesOversizeImages()
    {
        var cache = new BoundedLruCache<int, int>(100, 100);
        cache.Set(1, 1, 40);
        cache.Set(2, 2, 40);
        cache.Set(3, 3, 30);
        Assert.False(cache.TryGetValue(1, out _));
        cache.Set(4, 4, 101);
        Assert.Equal(2, cache.Count);
        cache.Set(2, 20, 60);
        Assert.Equal(90, cache.EstimatedBytes);
        Assert.True(cache.TryGetValue(2, out var value));
        Assert.Equal(20, value);
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.EstimatedBytes);
    }

    [Fact]
    public void ConcurrentRequestsStayWithinBothBudgets()
    {
        var cache = new BoundedLruCache<int, int>(20, 100);
        Parallel.For(0, 10000, i => { cache.Set(i, i, 10); cache.TryGetValue(i, out _); });
        Assert.InRange(cache.Count, 1, 10);
        Assert.InRange(cache.EstimatedBytes, 1, 100);
    }

    [Fact]
    public void ChangingLimitsTrimsOldestFirstAndAllowsDisablingDuringALoad()
    {
        var cache = new BoundedLruCache<string, int>(10, 512);
        cache.Set("first", 1, 32);
        cache.Set("second", 2, 32);
        Assert.True(cache.TryGetValue("first", out _));
        Assert.Equal(1, cache.SetMaxBytes(40));
        Assert.True(cache.TryGetValue("first", out _));
        Assert.Equal(1, cache.SetMaxBytes(0));
        cache.Set("finished", 3, 1);
        Assert.Equal(new BoundedLruCacheStats(0, 10, 0, 0, 2, 0, 2, 1), cache.SnapshotStats());
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.SetMaxBytes(-1));
        Assert.Equal(0, cache.SetMaxBytes(100));
        cache.Set("reloaded", 3, 65);
        Assert.True(cache.TryGetValue("reloaded", out _));
    }
}
