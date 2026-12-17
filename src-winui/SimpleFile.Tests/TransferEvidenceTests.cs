using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sf-receipt-");

    public void Dispose() => _root.Delete(true);

    private static TransferOperationViewModel Row() =>
        new(false, [@"C:\Review\Example.md"], @"D:\Archive", (_, _) => throw new NotSupportedException());

    [Fact]
    public async Task ReportRetainsIndividualPassesAndOmitsPrivateJournalTokens()
    {
        var job = Row();
        var report = new TransferEvidence();
        job.SetReport(report);
        Assert.False(job.CanExportReport);
        var failure = new TransferFailure
        {
            Source = job.Sources.Single(), Destination = @"D:\Archive\Example.md",
            Error = "Unsupported", Kind = "streams_unsupported",
        };
        await report.CaptureAsync(new TransferBatchOutcome
        {
            OperationId = "first", Status = "failed", Failed = [failure],
            KeptFiles = [new TransferKept { Source = "file", Destination = "partial", RecordId = "private-recovery-id", Generation = 10, Bytes = 925 }],
            Pending = ["file"],
        });
        failure.Error = "changed";
        var result = new TransferResult { Source = job.Sources[0], Destination = failure.Destination, StreamsOmitted = true,
            Revision = "private-revision" };
        await report.CaptureAsync(new TransferBatchOutcome
        {
            OperationId = "retry", Status = "completed", Committed = [result],
        });
        result.Source = "changed";
        Assert.False(job.CanExportReport);
        Assert.Throws<InvalidOperationException>(() => { _ = report.ExportAsync(_root.FullName, job); });
        job.Complete(TransferOperationStatus.Completed);
        Assert.True(job.CanExportReport);
        Assert.Equal(2, report.PassCount);
        var path = await report.ExportAsync(_root.FullName, job);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("changed", text);
        Assert.DoesNotContain("private-", text);
        using var data = JsonDocument.Parse(text);
        Assert.Equal("sumafile.transfer.v1", data.RootElement.GetProperty("format").GetString());
        var passes = data.RootElement.GetProperty("passes");
        Assert.Equal(2, passes.GetArrayLength());
        Assert.Equal("first", passes[0].GetProperty("summary").GetProperty("operationId").GetString());
        Assert.Equal(925, passes[0].GetProperty("kept")[0].GetProperty("bytes").GetInt64());
        Assert.Equal("streams_unsupported", passes[0].GetProperty("failures")[0].GetProperty("kind").GetString());
        Assert.True(passes[1].GetProperty("committed")[0].GetProperty("metadataOmitted").GetBoolean());
        Assert.Equal(job.Sources[0], passes[1].GetProperty("committed")[0].GetProperty("source").GetString());
        Assert.NotEqual(path, await report.ExportAsync(_root.FullName, job));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => report.ExportAsync(_root.FullName, job, new(true)));
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Fact]
    public async Task OversizedDetailsFallBackToExplicitCounts()
    {
        var report = new TransferEvidence(12);
        var row = Row();
        await report.CaptureAsync(new TransferBatchOutcome
        {
            Committed = [new TransferResult { Source = "Example", Destination = "Example2", StreamsOmitted = true }],
            Skipped = [new TransferResult(), new TransferResult()],
        });
        row.Complete(TransferOperationStatus.Cancelled);
        Assert.True(report.Summarized);
        using var result = JsonDocument.Parse(File.ReadAllBytes(await report.ExportAsync(_root.FullName, row)));
        Assert.True(result.RootElement.GetProperty("job").GetProperty("summarized").GetBoolean());
        var pass = result.RootElement.GetProperty("passes")[0];
        Assert.True(pass.GetProperty("detailUnavailable").GetBoolean());
        Assert.Equal(1, pass.GetProperty("summary").GetProperty("metadataOmitted").GetInt32());
        Assert.Equal(2, pass.GetProperty("summary").GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task LargeMergeIsCompressedAndEveryPathSurvives()
    {
        var row = Row();
        var report = new TransferEvidence();
        var paths = Enumerable.Range(0, 50000).Select(i => $@"Long folder name\Page {i}.txt").ToArray();
        await report.CaptureAsync(new TransferBatchOutcome
        {
            Committed = [new TransferResult { Source = @"C:\A", Destination = @"D:\A",
                Changes = new TransferChanges { Files = paths, CreatedDirectories = ["Folder"], RemovedSourceDirectories = ["Old"] } }],
        });
        row.Complete(TransferOperationStatus.Completed);
        Assert.False(report.Summarized);
        Assert.InRange(report.StoredBytes, 1, 500_000);
        using var result = JsonDocument.Parse(File.ReadAllBytes(await report.ExportAsync(_root.FullName, row)));
        var files = result.RootElement.GetProperty("passes")[0].GetProperty("committed")[0].GetProperty("additions").GetProperty("files");
        Assert.Equal(paths.Length, files.GetArrayLength());
        Assert.Equal(paths[^1], files[paths.Length - 1].GetString());
    }
}
