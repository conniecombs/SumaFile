using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class TransferMetadataDecisionsTests
{
    [Fact]
    public void PermissionIsExplicitAndLocalToAnExactRetryAndJob()
    {
        var original = new TransferItemRequest { Source = "a", Destination = "b" };
        Assert.DoesNotContain("allowStreamLoss", JsonSerializer.Serialize(original));
        var job = new TransferMetadataDecisions(move: true);
        var approved = new TransferItemRequest { Source = "a", Destination = "b", AllowStreamLoss = true };
        var changedCase = new TransferItemRequest { Source = "A", Destination = "b" };
        var changedTarget = new TransferItemRequest { Source = "a", Destination = "c" };
        job.Apply([approved], [original, changedCase, changedTarget]);
        Assert.Contains("\"allowStreamLoss\":true", JsonSerializer.Serialize(original));
        Assert.False(changedCase.AllowStreamLoss);
        Assert.False(changedTarget.AllowStreamLoss);
        new TransferMetadataDecisions(move: true).Apply([], [original]);
        Assert.False(original.AllowStreamLoss);
    }

    [Fact]
    public void CompletionCountsOnlyActualCommittedOmissionsAcrossPasses()
    {
        var job = new TransferMetadataDecisions(move: true);
        job.Record([new TransferResult { Source = "plain" }]);
        Assert.Null(job.Warning);
        var result = JsonSerializer.Deserialize<TransferResult>("""{"source":"a","destination":"b","streams_omitted":true}""")!;
        job.Record([result]);
        job.Record([result, new TransferResult { Source = "A", Destination = "b", StreamsOmitted = true }]);
        Assert.Equal($"2 items were moved without some Windows metadata.{Environment.NewLine}a → b{Environment.NewLine}A → b", job.Warning);
    }

    [Fact]
    public void CopyWarningCountsExactCommittedPairsAndTruncatesLargeSummaries()
    {
        var job = new TransferMetadataDecisions(false);
        job.Record(Enumerable.Range(0, 151).Select(i => new TransferResult
        {
            Source = "A", Destination = $"copy{i}", StreamsOmitted = true,
        }));
        Assert.Contains("151 items were copied", job.Warning);
        Assert.Contains("139 more", job.Warning);
        Assert.DoesNotContain("copy150", job.Warning);
    }

    [Fact]
    public void ReviewStartsWithoutConsentAndNeverIncludesAnOrdinaryError()
    {
        static TransferFailure At(string src, string dst, string kind = "streams_unsupported") =>
            new() { Source = src, Destination = dst, Kind = kind };
        var review = new TransferMetadataReview([
            At("a", "b"), At("A", "b"), At("a", "B"), At("a", "b"),
            At("a", "c", "error"), At("x", "y", "conflict"), At("foo", "")
        ]);
        Assert.Equal(3, review.Count);
        Assert.Equal(0, review.Selected);
        Assert.Empty(review.ApprovedItems());
        Assert.Equal([0, 1, 2], review.Matches(" b ", default));
        review.Set(1, true);
        review.Set(2, true);
        Assert.True(review.Includes(1));
        review.Set(2, false);
        var only = Assert.Single(review.ApprovedItems());
        Assert.True(only.AllowStreamLoss);
        Assert.Equal("A", only.Source);
        Assert.Equal("b", only.Destination);
        Assert.Equal("error", only.Action);
        Assert.Throws<ArgumentOutOfRangeException>(() => review.Set(-1, true));
        Assert.Throws<OperationCanceledException>(() => review.Matches("A", new(true)));
        review.Clear();
        Assert.Empty(review.ApprovedItems());
    }
}
