using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferReviewTests
{
    [Fact]
    public async Task PassFiltersPreserveTheAttemptAndTheRetryWithoutPrivateTokens()
    {
        var evidence = new TransferEvidence();
        var problem = new TransferFailure { Source = @"C:\A.txt", Destination = @"D:\A.txt", Error = "File locked" };
        await evidence.CaptureAsync(new()
        {
            Failed = [problem],
            Pending = [@"C:\B.txt"],
            Skipped = [new() { Source = @"C:\C.txt", Destination = @"D:\C.txt" }],
            KeptFiles = [new() { Source = @"C:\A.txt", Destination = @"D:\A.txt", Bytes = 123, RecordId = "secret-key" }],
        });
        problem.Error = "mutated";
        await evidence.CaptureAsync(new()
        {
            Committed = [new() { Source = @"C:\A.txt", Destination = @"D:\A (2).txt", StreamsOmitted = true, Revision = "secret-id" }],
        });
        var review = evidence.Review(move: true);
        Assert.Equal(2, review.Counts.Count);
        Assert.Equal(1, review.Counts[1].Metadata);
        Assert.Equal(5, (await review.FindAsync()).Matches);
        Assert.Equal(4, (await review.FindAsync(pass: 1)).Matches);
        Assert.Empty((await review.FindAsync(TransferReviewScope.Failed, pass: 2)).Rows);
        var failure = Assert.Single((await review.FindAsync(TransferReviewScope.Failed, "LOCKED")).Rows);
        Assert.Equal(problem.Source, failure.Path);
        Assert.Contains(problem.Destination, failure.Detail);
        Assert.Contains("Pass 1", failure.Status);
        var moved = Assert.Single((await review.FindAsync(TransferReviewScope.Metadata)).Rows);
        Assert.Equal(@"D:\A (2).txt", moved.Path);
        Assert.Contains("Pass 2", moved.Status);
        Assert.Contains("Moved", moved.Status);
        Assert.Contains("omitted", moved.Detail);
        Assert.Equal(moved, Assert.Single((await review.FindAsync(TransferReviewScope.Completed, @"c:\A")).Rows));
        Assert.Equal(moved, Assert.Single((await review.FindAsync(query: "(2)")).Rows));
        Assert.Contains("123", Assert.Single((await review.FindAsync(TransferReviewScope.Kept)).Rows).Detail);
        Assert.Equal(@"C:\B.txt", Assert.Single((await review.FindAsync(TransferReviewScope.Pending)).Rows).Path);
        Assert.Equal(@"C:\C.txt", Assert.Single((await review.FindAsync(TransferReviewScope.Skipped)).Rows).Path);
        Assert.Empty((await review.FindAsync(query: "secret-")).Rows);
        Assert.Empty((await review.FindAsync(query: "mutated")).Rows);
        Assert.Empty((await review.FindAsync(query: "A.txt", pass: 2, offset: 3)).Rows);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review.FindAsync(token: new(true)));
    }

    [Fact]
    public async Task OnePageCanFindTheLastChildOfALargeMergeWithoutAFullExpandedSnapshot()
    {
        var merged = new TransferResult
        {
            Source = @"C:\Work", Destination = @"D:\Old", StreamsOmitted = true,
            Changes = new TransferChanges
            {
                Files = Enumerable.Range(0, 50_000).Select(i => $@"Part α\📷 {i:D5}.jpg").ToArray(),
                CreatedDirectories = ["Part α"], RemovedSourceDirectories = ["Moved"],
            },
        };
        var evidence = new TransferEvidence();
        await evidence.CaptureAsync(new() { Committed = [merged] });
        var review = evidence.Review(move: false);
        var page = await review.FindAsync();
        Assert.Equal(50_003, page.Matches);
        Assert.Contains($"{50_002:N0} changes inside merged folders", review.Counts[0].Summary);
        Assert.Equal(TransferReview.PageSize, page.Rows.Length);
        Assert.True(page.HasNext);
        var last = await review.FindAsync(TransferReviewScope.Completed, offset: 50_000);
        Assert.Equal(50_003, last.Matches);
        Assert.Equal(3, last.Rows.Length);
        Assert.False(last.HasNext);
        Assert.Equal(@"D:\Old\Part α", last.Rows[0].Path);
        Assert.Equal(@"C:\Work\Moved", last.Rows[1].Path);
        Assert.Equal(@"D:\Old", last.Rows[2].Path);
        var row = Assert.Single((await review.FindAsync(query: "📷 49999")).Rows);
        Assert.Equal(@"D:\Old\Part α\📷 49999.jpg", row.Path);
        Assert.Contains(@"C:\Work\Part α\📷 49999.jpg", row.Detail);
        Assert.Contains("Copied", row.Status);
        Assert.Equal(@"D:\Old", Assert.Single((await review.FindAsync(TransferReviewScope.Metadata)).Rows).Path);
    }

    [Fact]
    public async Task UnfilteredPagesAgreeWithFullSearchAcrossRetryAndMergeBoundaries()
    {
        var evidence = new TransferEvidence();
        await evidence.CaptureAsync(new()
        {
            Pending = Enumerable.Range(0, 203).Select(i => $@"C:\α\{i}").ToArray(),
        });
        var changes = new TransferChanges
        {
            Files = Enumerable.Range(0, 410).Select(i => $"📄{i}.txt").ToArray(),
            CreatedDirectories = ["folder"], RemovedSourceDirectories = ["old"],
        };
        await evidence.CaptureAsync(new()
        {
            Committed = [new() { Source = @"C:\α", Destination = @"D:\α", Changes = changes, StreamsOmitted = true }],
            Skipped = [new() { Source = "α.txt", Changes = changes }],
            Failed = [new() { Source = "α.pdf", Error = "locked" }],
            KeptFiles = [new() { Source = "α.pdf", Bytes = 17 }],
        });
        changes.Files = []; // A later retry cannot change either counts or details.
        await evidence.CaptureAsync(new() { Committed = [new() { Source = "α", Destination = "α.pdf" }] });
        var review = evidence.Review(true);
        Assert.Equal(620, (await review.FindAsync()).Matches);
        Assert.Equal(414, (await review.FindAsync(TransferReviewScope.Completed)).Matches);
        foreach (var offset in new[] { 0, 200, 203, 400, 600, 619, 620, 2000 })
        {
            var page = await review.FindAsync(offset: offset);
            var searched = await review.FindAsync(query: "Α", offset: offset);
            Assert.Equal(searched.Matches, page.Matches);
            Assert.Equal(searched.Rows, page.Rows);
            Assert.Equal(searched.HasNext, page.HasNext);
        }
        Assert.Equal(@"D:\α\📄201.txt", (await review.FindAsync(pass: 2, offset: 201)).Rows[0].Path);
        Assert.Single((await review.FindAsync(TransferReviewScope.Skipped)).Rows);
        Assert.Single((await review.FindAsync(TransferReviewScope.Metadata)).Rows);
    }

    [Fact]
    public async Task EscapedSearchSpansMergeRootsAndNeverBorrowsAnEarlierPrefix()
    {
        var report = new TransferEvidence();
        await report.CaptureAsync(new()
        {
            Committed =
            [
                new() { Source = @"C:\Old", Destination = @"\\server\share\Before\",
                    Changes = new() { Files = [@"nested\one.png"] } },
                new() { Source = @"D:\", Destination = @"\\server\share\写真\",
                    Changes = new() { Files = ["📸.png", ""], CreatedDirectories = ["Two"], RemovedSourceDirectories = ["Three"] } },
            ],
        });
        var review = report.Review(false);
        var camera = Assert.Single((await review.FindAsync(query: @"写真\📸")).Rows);
        Assert.Equal(@"\\server\share\写真\📸.png", camera.Path);
        Assert.Equal(@"From D:\📸.png", camera.Detail);
        Assert.Empty((await review.FindAsync(query: @"before\📸")).Rows);
        Assert.Empty((await review.FindAsync(query: @"D:\Two")).Rows);
        Assert.Empty((await review.FindAsync(query: @"写真\Three")).Rows);
        Assert.Equal(@"D:\Three", Assert.Single((await review.FindAsync(query: @"d:\THREE")).Rows).Path);
        Assert.Equal(@"\\server\share\写真\", (await review.FindAsync(offset: 3)).Rows[0].Path);
    }

    [Fact]
    public async Task ALongEscapedPathAndFollowingRecordCanCrossBufferBoundaries()
    {
        var path = string.Concat(Enumerable.Repeat("明📸", 10000));
        var report = new TransferEvidence();
        await report.CaptureAsync(new()
        {
            Failed = [new() { Source = path, Error = "Busy" }, new() { Source = "after", Error = "Gone" }],
        });
        var review = report.Review(false);
        var entries = await review.FindAsync();
        Assert.Equal(path, entries.Rows[0].Path);
        Assert.Equal("after", entries.Rows[1].Path);
        Assert.Equal(2, entries.Matches);
        var search = await review.FindAsync(query: "明📸明");
        Assert.Equal(path, Assert.Single(search.Rows).Path);
        Assert.Equal("after", Assert.Single((await review.FindAsync(query: "GONE")).Rows).Path);
    }

    [Fact]
    public async Task SummaryOnlyPassesKeepCountsAndNeverInventAPath()
    {
        var report = new TransferEvidence(1);
        await report.CaptureAsync(new()
        {
            Committed = [new() { Source = "source", Destination = "destination" }], Pending = ["next"]
        });
        var review = report.Review(false);
        var pass = Assert.Single(review.Counts);
        Assert.True(pass.CountOnly);
        Assert.Equal(1, pass.Committed);
        Assert.Equal(1, pass.Pending);
        Assert.Contains("pending", pass.Summary);
        Assert.Equal(0, (await review.FindAsync()).Matches);
    }
}
