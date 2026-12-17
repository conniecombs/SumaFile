using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class RecoveryReviewTests
{
    private static InterruptedTransferContinuation Job(bool move = true, int count = 2)
    {
        var items = Enumerable.Range(0, count).Select(i =>
            new TransferItemRequest { Source = $@"C:\Photos\{i}.jpg", Destination = $@"D:\Edited\{i}.jpg" }).ToArray();
        return new(move, @"D:\Edited", items.Select(x => x.Source).ToArray(), items)
        {
            Kept = [new TransferKept { Source = items[0].Source, Destination = items[0].Destination, Bytes = 2048 }],
        };
    }

    [Fact]
    public void FilteringAndPagingNeverChangeTheScope()
    {
        var plan = Job(count: 88_000);
        var preview = new RecoveryReview(plan, false);
        Assert.Equal([87_998], preview.Filter(@"\87998.JPG"));
        Assert.Equal(@"D:\Edited\87998.jpg", preview.At(87_998).Destination);
        Assert.Empty(preview.Filter("not here"));
        Assert.Equal(88_000, preview.Count);
        Assert.Equal(88_000, plan.Items.Length);
        Assert.Contains("remove", preview.Consequence);
        Assert.Throws<OperationCanceledException>(() => preview.Filter("", new(true)));
    }

    [Fact]
    public void ContinuingOneJobKeepsAllOtherOffersEvenIfTheyLookIdentical()
    {
        var plan = Job();
        var same = plan with { };
        var other = Job(false);
        var after = RecoveryReview.Remaining([plan, same, other], same, discard: false);
        Assert.Equal(2, after.Count);
        Assert.Same(plan, after[0]);
        Assert.Same(other, after[1]);
        Assert.Throws<InvalidOperationException>(() => RecoveryReview.Remaining(after, same, false));
    }

    [Fact]
    public void DeleteOnlyReviewsKeptPathsAndOnlyChangesTheChosenJob()
    {
        var interrupted = Job(false);
        var ended = Job() with { Ended = true };
        var review = new RecoveryReview(interrupted, true);
        Assert.Equal(1, review.Count);
        Assert.Contains("cannot be undone", review.Consequence);
        Assert.Equal(2048UL, review.At(0).Bytes);
        Assert.Contains("kept", review.Label(1));
        var after = RecoveryReview.Remaining([interrupted, ended], interrupted, discard: true);
        Assert.Same(ended, after[1]);
        Assert.Empty(after[0].Kept);
        Assert.Same(interrupted.Items, after[0].Items);
        Assert.Single(interrupted.Kept);
        Assert.Same(after[0], Assert.Single(RecoveryReview.Remaining(after, ended, discard: true)));
    }
}
