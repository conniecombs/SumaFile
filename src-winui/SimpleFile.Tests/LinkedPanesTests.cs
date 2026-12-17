using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LinkedPanesTests
{
    [Fact]
    public void MapsRelativeNamesWithoutTreatingSiblingPrefixesAsChildren()
    {
        var link = PaneLink.From(@"D:\Photos", @"\\nas\shared\Backup")!;
        Assert.Equal(@"\\nas\shared\Backup\2026\Trips", link.Counterpart(PaneId.Primary, @"D:\Photos\2026\Trips"));
        Assert.Equal(@"D:\Photos", link.Counterpart(PaneId.Secondary, @"\\nas\shared\Backup\"));
        Assert.Null(link.Counterpart(PaneId.Primary, @"D:\Photos-archive"));
        Assert.Null(link.Counterpart(PaneId.Primary, @"D:\Photos\..\Other"));
        Assert.Null(PaneLink.From("relative", @"D:\photos"));
    }

    [Fact]
    public void MarkersOnlyClaimAbsenceWhenTheOtherListingIsComplete()
    {
        FileEntry Row(string name = "image", ulong size = 3, string modified = "yesterday") =>
            new() { Name = name, Size = size, Modified = modified };
        var full = new PaneDifferences([Row()], true);
        Assert.Equal(PaneDifference.None, full.For(Row("IMAGE")));
        Assert.Equal(PaneDifference.Type, full.For(new() { Name = "image", IsDir = true }));
        Assert.Equal(PaneDifference.Size, full.For(Row(size: 30)));
        Assert.Equal(PaneDifference.Time, full.For(Row(modified: "today")));
        Assert.Equal(PaneDifference.OnlyHere, full.For(Row("elsewhere")));
        Assert.Equal(PaneDifference.None, new PaneDifferences([], false).For(Row("elsewhere")));
        Assert.Equal(PaneDifference.Ambiguous, new PaneDifferences([Row(), Row("IMAGE")], true).For(Row()));
    }
}
