using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    [Fact]
    public async Task FailedCopyToTheLeftNamesTheActualSourceAndDestination()
    {
        Write(Right("notes.txt"), "source");
        Write(Left("original.txt"), "complete");
        using var plan = await Preview();
        Write(Right("notes.txt"), "now a different length");
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        var problem = Assert.Single(report.Problems);
        Assert.Equal(Right("notes.txt"), problem.Source);
        Assert.Equal(Left("notes.txt"), problem.Destination);
        Assert.Equal(1, report.Completed);
        Assert.False(File.Exists(Left("notes.txt")));
        var results = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.Equal(SyncRunStatus.Failed, results.Status);
        Assert.Equal(1, results.Totals.Failed);
        var failed = Assert.Single(results.Items, row => row.Outcome == SyncItemOutcome.Failed);
        Assert.Equal(SyncAction.CopyLeft, failed.Action);
        Assert.Equal(problem.Error, failed.Detail);
        Assert.Equal(0, results.Omitted);
    }

    [Fact]
    public async Task SavedResultsDescribeTheActualConflictNameAfterThePlanCloses()
    {
        SyncRunResults results;
        using (var plan = await TwoEditsAsync())
        {
            Assert.Null(plan.Results);
            await plan.ExecuteAsync(_copies, Approved, new());
            results = Assert.IsType<SyncRunResults>(plan.Results);
        }
        var row = Assert.Single(results.Items);
        Assert.Equal(SyncItemOutcome.Completed, row.Outcome);
        Assert.Equal(SyncAction.KeepBoth, row.Action);
        Assert.Equal(9, row.Bytes);
        Assert.NotNull(row.ConflictPath);
        Assert.Equal("right", File.ReadAllText(Left(row.ConflictPath)));
        Assert.Equal("right", File.ReadAllText(Right(row.ConflictPath)));
        Assert.Contains(row.ConflictPath, row.Description);
        Assert.Equal(9, results.Totals.Bytes);
        Assert.Equal(1, results.Totals.Completed);
        Assert.Equal(0, results.Omitted);
        var report = await results.ExportAsync(_root);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(report));
        var json = doc.RootElement;
        Assert.Equal("sumafile.sync-results.v1", json.GetProperty("format").GetString());
        Assert.Equal("Completed", json.GetProperty("status").GetString());
        Assert.Equal("SHA-256", json.GetProperty("comparison").GetString());
        Assert.Equal(results.Run, json.GetProperty("run").GetString());
        var item = Assert.Single(json.GetProperty("items").EnumerateArray());
        Assert.Equal("KeepBoth", item.GetProperty("action").GetString());
        Assert.Equal(row.ConflictPath, item.GetProperty("conflictPath").GetString());
        Assert.Equal(Digest("left"), item.GetProperty("leftSha256").GetString());
        Assert.Equal(Digest("right"), item.GetProperty("rightSha256").GetString());
        Assert.False(item.TryGetProperty("description", out _));
        Assert.NotEqual(report, await results.ExportAsync(_root));
    }

    [Fact]
    public async Task ACancelledRunOnlyCountsConfirmedActionsAndDoesNotWriteIntoEitherRoot()
    {
        Write(Left("a"), "completed");
        Write(Left("b"), "pending");
        using var plan = await Preview(StrongPair);
        using var stop = new CancellationTokenSource();
        _copies.OnCheckpoint = step => { if (step == SyncCheckpoint.Recorded) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.ExecuteAsync(_copies, Approved, new(), token: stop.Token));
        var results = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.Equal(SyncRunStatus.Cancelled, results.Status);
        Assert.Equal(2, results.Totals.Planned);
        Assert.Equal(1, results.Totals.Completed);
        Assert.Equal(1, results.Totals.Unconfirmed);
        Assert.Equal("a", Assert.Single(results.Items).Path);
        Assert.True(File.Exists(Right("a")));
        Assert.False(File.Exists(Right("b")));
        await Assert.ThrowsAsync<IOException>(() => results.ExportAsync(_pair.Left));
        await Assert.ThrowsAsync<IOException>(() => results.ExportAsync(Directory.CreateDirectory(Right("reports")).FullName));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => results.ExportAsync(_root, stop.Token));
        Assert.Empty(Directory.GetFiles(_root, "SumaFile*"));
        using var doc = JsonDocument.Parse(File.ReadAllBytes(await results.ExportAsync(_root)));
        Assert.Equal("Cancelled", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("summary").GetProperty("unconfirmed").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("omittedItems").GetInt32());
    }

    [Fact]
    public async Task AFailedReplacementStillShowsTheRecoveryOfTheOldVersion()
    {
        Write(Left("notes.txt"), "new");
        Write(Right("notes.txt"), "previous");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        _copies.OnCheckpoint = step =>
        {
            if (step == SyncCheckpoint.Retired) throw new IOException("destination disconnected");
        };
        await plan.ExecuteAsync(_copies, Approved, new());
        var results = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.Equal(SyncRunStatus.Failed, results.Status);
        Assert.Equal(0, results.Totals.Completed);
        Assert.Equal(1, results.Totals.Versioned);
        var row = Assert.Single(results.Items);
        Assert.Equal(SyncPreviousItem.Versioned, row.Previous);
        Assert.Contains("disconnected", row.Description);
        Assert.Contains("versions", row.Description);
        Assert.True(row.Replace);
    }

    [Fact]
    public async Task ProtectedExcludedAndSkippedRowsDoNotBecomeSuccessfulActions()
    {
        Write(Left("album"), "changed");
        Write(Right(@"album\do-not-log-me.tmp"));
        Write(Right(@"album\other.jpg"));
        Write(Left("skip.txt"));
        Write(Left("send.txt"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, Exclude = "*.tmp" });
        var skip = Assert.Single(await plan.PageAsync(), row => row.Path == "skip.txt");
        await plan.DecideAsync(skip.Id, SyncAction.Skip);
        await plan.ExecuteAsync(_copies, Approved, new());
        var results = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.Equal(2, results.Totals.Skipped);
        Assert.Equal(1, results.Totals.Protected);
        Assert.Equal(1, results.Totals.Completed);
        Assert.Equal(0, results.Totals.Unconfirmed);
        Assert.Equal("album", Assert.Single(results.Items, row => row.Outcome == SyncItemOutcome.Protected).Path);
        var skipped = results.Items.Where(row => row.Outcome == SyncItemOutcome.Skipped).ToList();
        Assert.Contains(skipped, row => row.Path == "skip.txt");
        Assert.Contains(skipped, row => row.Path == @"album\other.jpg" && row.Detail!.Contains("album"));
        Assert.Equal("send.txt", Assert.Single(results.Items, row => row.Outcome == SyncItemOutcome.Completed).Path);
        Assert.DoesNotContain("do-not-log-me", File.ReadAllText(await results.ExportAsync(_root)));
    }

    [Fact]
    public void LongPathsAndSuccessfulRowsCannotExhaustTheFailureAllowance()
    {
        var capture = new SyncResultCapture();
        var row = new SyncRow(1, "photo.jpg", default, default, SyncAction.CopyRight, SyncAction.CopyRight, null);
        for (var i = 0; i < 50000; i++) capture.Add(row, SyncItemOutcome.Completed);
        Assert.Equal(SyncResultCapture.CompletedLimit, capture.Items.Count());
        var longName = new string('a', 32000);
        for (var i = 0; i < 100; i++)
            capture.Add(row with { Path = longName, Action = SyncAction.Skip }, SyncItemOutcome.Skipped);
        Assert.InRange(capture.Items.Count(item => item.Outcome == SyncItemOutcome.Skipped), 1, 10);
        capture.Add(row, SyncItemOutcome.Failed, detail: "access denied");
        Assert.Equal("access denied", capture.Items.Last().Detail);
    }

    [Theory]
    [InlineData(TransferOperationStatus.Completed)]
    [InlineData(TransferOperationStatus.Failed)]
    [InlineData(TransferOperationStatus.Cancelled)]
    public async Task OnlyAFinishedSyncOffersReviewAndExport(TransferOperationStatus status)
    {
        Write(Left("photo.tif"), "photo");
        using var plan = await Preview();
        if (status == TransferOperationStatus.Cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                plan.ExecuteAsync(_copies, Approved, new(), token: new(true)));
        }
        else
        {
            if (status == TransferOperationStatus.Failed) Write(Left("photo.tif"), "changed since preview");
            await plan.ExecuteAsync(_copies, Approved, new());
        }
        var row = new TransferOperationViewModel("Sync test", "", (_, _) => Task.FromResult(status));
        var changes = new HashSet<string?>();
        row.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        row.MarkRunning();
        row.SyncResults = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.False(row.CanReviewResults);
        Assert.False(row.CanExportReport);
        await Assert.ThrowsAsync<InvalidOperationException>(() => row.SaveReportAsync(_root));
        changes.Clear();
        row.Complete(status);
        Assert.True(row.CanReviewResults);
        Assert.True(row.CanExportReport);
        Assert.False(row.ShowTaskOptions);
        Assert.Contains(nameof(row.CanReviewResults), changes);
        Assert.Contains(nameof(row.CanExportReport), changes);
        Assert.Contains(nameof(row.ShowTaskOptions), changes);
        Assert.Equal(row.SyncResults.Totals.Summary, row.SummaryText);
        using var document = JsonDocument.Parse(File.ReadAllBytes(await row.SaveReportAsync(_root)));
        Assert.Equal(status.ToString(), document.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task LargeResultSetsCountOmittedDetailsWithoutLosingTheSummary()
    {
        const int count = SyncResultCapture.DetailLimit + 12;
        for (int index = 0; index < count; index++) Write(Left($"Album/file-{index:D4}.txt"));
        using var plan = await Preview();
        var folder = (await plan.PageAsync()).Single(row => row.Path == "Album");
        await plan.DecideAsync(folder.Id, SyncAction.Skip);
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(count + 1, report.Skipped);
        var results = Assert.IsType<SyncRunResults>(plan.Results);
        Assert.Equal(SyncResultCapture.DetailLimit, results.Items.Count);
        Assert.Equal(13, results.Omitted);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(await results.ExportAsync(_root)));
        Assert.Equal(results.Omitted, doc.RootElement.GetProperty("omittedItems").GetInt64());
        Assert.Equal(report.Skipped, doc.RootElement.GetProperty("summary").GetProperty("skipped").GetInt64());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletionProblemsPointToTheActualFileWithoutInventingATarget(bool right)
    {
        var target = right ? Right("extra.bin") : Left("extra.bin");
        Write(target, "reviewed");
        Write(Left("same"), "identical");
        Write(Right("same"), "identical");
        using var plan = await Preview(_pair with { Mode = right ? SyncMode.MirrorToRight : SyncMode.MirrorToLeft });
        Write(target, "later");
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        var problem = Assert.Single(report.Problems);
        Assert.Equal(target, problem.Source);
        Assert.Empty(problem.Destination);
        Assert.Equal("later", File.ReadAllText(target));
    }
}
