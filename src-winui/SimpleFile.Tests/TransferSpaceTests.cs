using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferSpaceTests
{
    private static TransferPreflight Selection() => new()
    {
        Files = 5, NeededBytes = 2, NeededSpace = 8192, TakenBytes = 3, TakenFiles = 3, TakenSpace = 12288,
        FreeBytes = 12288, AllocationUnit = 4096, Complete = true,
        Occupied = [new() { Source = 1, Bytes = 1, Space = 4096 }, new() { Source = 2, Bytes = 2, Space = 8192 }],
    };

    [Fact]
    public void OnlyConfirmedNamesThatMayWriteAreCharged()
    {
        string[] sources = [@"C:\new", @"C:\small", @"C:\photos"];
        var check = Selection();
        var choices = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) { ["SMALL"] = "keep-both", ["photos"] = "skip" };
        var small = TransferSpace.WithChoices(check, sources, "replace", choices);
        Assert.Equal((3UL, 12288UL, false), (small.Bytes, small.Space, small.Tight));
        choices["photos"] = "replace-different";
        choices["small"] = "skip";
        var more = TransferSpace.WithChoices(check, sources, "skip", choices);
        Assert.Equal((4UL, 16384UL, true), (more.Bytes, more.Space, more.Tight));
        Assert.Contains("allocation units", more.Warning("D"));
        Assert.Contains("short", more.Summary());
        choices.Clear();
        Assert.True(TransferSpace.WithChoices(check, sources, "keep-both", choices).Tight);
        Assert.False(TransferSpace.WithChoices(check, sources, "skip", choices).Tight);
    }

    [Fact]
    public void OnlyWarnAboutClustersIfMoreSpaceIsNeededThanIsAvailable()
    {
        var check = Selection();
        Assert.Empty(TransferPreflightText.Lines(check, "Disk"));
        check.FreeBytes = 8191;
        Assert.Contains("allocation units", Assert.Single(TransferPreflightText.Lines(check, "Disk")));
        check.FreeBytes = null;
        Assert.Empty(TransferPreflightText.Lines(check, "Disk"));
        check.Findings = [new() { Kind = "no_space" }];
        check.FreeBytes = 1;
        Assert.Single(TransferPreflightText.Lines(check, "Disk"));
    }

    [Fact]
    public void ComparisonCountsOnlyTheChosenClassesWithoutOverflow()
    {
        var result = new TransferComparison
        {
            FreeBytes = 10_000, AllocationUnit = 4096,
            Total = new ComparisonCounts
            {
                Missing = new() { Files = 2, Bytes = 16, Space = 8192 },
                DifferentSize = new() { Files = 1, Bytes = 8192, Space = 8192 },
                OtherTime = new() { Files = 1, Bytes = 1, Space = 4096 },
                Same = new() { Files = 100, Bytes = ulong.MaxValue, Space = ulong.MaxValue },
            },
        };
        Assert.Equal(8192UL, TransferSpace.Compare(result, false).Space);
        var changed = TransferSpace.Compare(result, true);
        Assert.Equal((8209UL,20480UL,true), (changed.Bytes, changed.Space, changed.Tight));
        result.Total.OtherTime.Bytes = ulong.MaxValue;
        result.Total.Unreadable.Folders = 1;
        Assert.Equal(ulong.MaxValue, TransferSpace.Compare(result, true).Space);
        Assert.False(TransferSpace.Compare(result, false).Complete);
    }

    [Fact]
    public void RetryCreditsOnlyMatchingPairsAndBoundsTheRequest()
    {
        var a = new TransferItemRequest { Source = "A", Destination = "B" };
        var b = new TransferItemRequest { Source = "a", Destination = "B" };
        var c = new TransferItemRequest { Source = "C", Destination = "D", Action = "skip" };
        var d = new TransferItemRequest { Source = "A", Destination = "E" };
        TransferKept[] kept = [new() { Source = "A", Destination = "B", Bytes = 4096 }];
        var plan = TransferSpace.Remaining([a,b,c,d], kept);
        Assert.Equal(new ulong[] { 4096, 0, 0 }, plan.Select(p => p.Saved));
        Assert.Equal(4096, TransferSpace.Remaining(Enumerable.Repeat(a, 10000).ToArray(), kept).Length);
    }
}
