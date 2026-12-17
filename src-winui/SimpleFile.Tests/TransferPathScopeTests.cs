using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferPathScopeTests
{
    [Theory]
    [InlineData(@"C:\input", @"C:\input2", false)]
    [InlineData(@"C:\input", @"c:/Input/img/", true)]
    [InlineData(@"C:\input", @"\\?\C:\input", true)]
    [InlineData(@"C:\input", @"C:\\other\..\.\INPUT\x", true)]
    [InlineData(@"C:\input", @"C:\", true)]
    [InlineData(@"C:\alpha\1", @"c:\alpha\100", false)]
    [InlineData(@"C:\alpha\1", @"c:\alpha\1.dat", false)]
    [InlineData(@"\\nas\data", @"\\?\UNC\NAS\data\etc", true)]
    [InlineData(@"\\nas\data", @"\\nas\data2\etc", false)]
    [InlineData(@"/home/jobs", @"/home/jobs/in", true)]
    public void DistinguishesSiblingsAndAncestors(string a, string b, bool hit)
    {
        var copy = new TransferPathScope([a], @"X:\publish", false);
        var secondCopy = new TransferPathScope([b], @"Y:\publish", false);
        var move = new TransferPathScope([b], @"Y:\publish", true);
        var write = new TransferPathScope([@"Z:\misc"], b, false);
        Assert.False(copy.Overlaps(secondCopy));
        Assert.Equal(hit, copy.Overlaps(move));
        Assert.Equal(hit, move.Overlaps(copy));
        Assert.Equal(hit, write.Overlaps(copy));
        Assert.Equal(hit, copy.Overlaps(write));
        Assert.Equal(hit, write.Overlaps(new TransferPathScope([], a, false)));
    }

    [Fact]
    public void FindsSparseIntersectionsAmongLargeUnrelatedSelections()
    {
        var sources = Enumerable.Range(0, 20_000).Select(i => $@"C:\raw\{i * 2:D6}").ToArray();
        var others = Enumerable.Range(0, 20_000).Select(i => $@"C:\raw\{i * 2 + 1:D6}").ToArray();
        var move = new TransferPathScope(sources, @"D:\out", true);
        Assert.False(move.Overlaps(new TransferPathScope(others, @"E:\out", true)));
        Assert.True(move.Overlaps(new TransferPathScope([.. others, @"C:\RAW\039998\inside"], @"E:\out", false)));
        Assert.True(move.Overlaps(new TransferPathScope([], @"C:\raw\027208\images", false)));
    }

    [Fact]
    public void SortedLookupAgreesWithComparingEveryTree()
    {
        var random = new Random(912);
        string Path() => @"C:\" + string.Join('\\', Enumerable.Range(0, random.Next(1, 5)).Select(_ => random.Next(0, 60)));
        string[] Paths() => Enumerable.Range(0, random.Next(0, 16)).Select(_ => Path()).ToArray();
        static bool Hit(string a, string b) => PathRules.PathContains(a, b) || PathRules.PathContains(b, a);
        for (int iteration = 0; iteration < 500; iteration++)
        {
            var a = Paths();
            var b = Paths();
            var da = Path();
            var db = Path();
            bool ma = (iteration & 1) == 1, mb = (iteration & 2) == 2;
            var first = new TransferPathScope(a, da, ma);
            var second = new TransferPathScope(b, db, mb);
            var expected = Hit(da, db) || a.Any(p => Hit(p, db)) || b.Any(p => Hit(p, da))
                || ((ma || mb) && a.Any(p => b.Any(q => Hit(p, q))));
            Assert.Equal(expected, first.Overlaps(second));
            Assert.Equal(expected, second.Overlaps(first));
        }
    }
}
