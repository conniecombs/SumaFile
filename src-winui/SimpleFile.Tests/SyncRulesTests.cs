using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SyncRulesTests
{
    private static SyncStamp Stamp(string code) => code switch
    {
        "-" => default,
        "dir" => new(SyncEntryKind.Directory, 0, 0, 1),
        "a" => new(SyncEntryKind.File, 100, 1_000_000_000, 1),
        "a2" => new(SyncEntryKind.File, 100, 1_020_000_000, 2),
        "other-time" => new(SyncEntryKind.File, 100, 2_000_000_000, 3),
        "b" => new(SyncEntryKind.File, 200, 3_000_000_000, 4),
        "c" => new(SyncEntryKind.File, 300, 4_000_000_000, 5),
        _ => throw new ArgumentException(code),
    };

    [Theory]
    [InlineData("a","-",false,SyncAction.CopyRight)]
    [InlineData("-","b",false,SyncAction.DeleteRight)]
    [InlineData("a","a",false,SyncAction.Matched)]
    [InlineData("a","a2",false,SyncAction.Matched)]
    [InlineData("a","other-time",false,SyncAction.SameSize)]
    [InlineData("b","a",false,SyncAction.CopyRight)]
    [InlineData("a","dir",false,SyncAction.CopyRight)]
    [InlineData("dir","a",false,SyncAction.CopyRight)]
    [InlineData("a","a",true,SyncAction.Matched)]
    [InlineData("b","a",true,SyncAction.CopyRight)]
    [InlineData("a","c",true,SyncAction.CopyRight)]
    [InlineData("-","a",true,SyncAction.DeleteRight)]
    [InlineData("a","-",true,SyncAction.CopyRight)]
    [InlineData("-","-",true,SyncAction.Matched)]
    public void MirrorBothDirections(string l, string r, bool previous, SyncAction action)
    {
        var old = Stamp(previous ? "a" : "-");
        Assert.Equal(action, SyncRules.Decide(new() { Mode = SyncMode.MirrorToRight }, Stamp(l), Stamp(r), old, old));
        Assert.Equal(Reverse(action), SyncRules.Decide(new() { Mode = SyncMode.MirrorToLeft }, Stamp(r), Stamp(l), old, old));
    }

    [Theory]
    [InlineData("a","-",false,SyncAction.CopyRight)]
    [InlineData("a","a",false,SyncAction.Matched)]
    [InlineData("a","other-time",false,SyncAction.SameSize)]
    [InlineData("a","b",false,SyncAction.Conflict)]
    [InlineData("a","dir",false,SyncAction.Conflict)]
    [InlineData("a","a",true,SyncAction.Matched)]
    [InlineData("b","a",true,SyncAction.CopyRight)]
    [InlineData("b","b",true,SyncAction.Matched)]
    [InlineData("b","c",true,SyncAction.Conflict)]
    [InlineData("-","a",true,SyncAction.DeleteRight)]
    [InlineData("-","b",true,SyncAction.CopyLeft)]
    [InlineData("-","-",true,SyncAction.Matched)]
    [InlineData("dir","a",true,SyncAction.CopyRight)]
    [InlineData("dir","dir",true,SyncAction.Conflict)]
    public void TwoWayBothDirections(string l, string r, bool previous, SyncAction action)
    {
        var old = Stamp(previous ? "a" : "-");
        Assert.Equal(action, SyncRules.Decide(new(), Stamp(l), Stamp(r), old, old));
        Assert.Equal(Reverse(action), SyncRules.Decide(new(), Stamp(r), Stamp(l), old, old));
    }

    private static SyncAction Reverse(SyncAction action) => action switch
    {
        SyncAction.CopyRight => SyncAction.CopyLeft,
        SyncAction.CopyLeft => SyncAction.CopyRight,
        SyncAction.DeleteRight => SyncAction.DeleteLeft,
        SyncAction.DeleteLeft => SyncAction.DeleteRight,
        _ => action,
    };

    [Fact]
    public void OwnTimestampsAvoidRecopyingEveryImageAfterAnInitialTimeDifference()
    {
        var a = Stamp("a");
        var later = Stamp("other-time");
        Assert.Equal(SyncAction.Matched, SyncRules.Decide(new(), a, later, a, later));
        Assert.Equal(SyncAction.Matched, SyncRules.Decide(new() { SizeOnly = true }, a, later));
        Assert.Equal(SyncAction.CopyLeft, SyncRules.Decide(new(), a, later, a, a));
    }
}
