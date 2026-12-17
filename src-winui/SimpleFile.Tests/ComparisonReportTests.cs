using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ComparisonReportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sf-comparison-").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task RecordsTheReviewedValuesWithoutReopeningFilesOrReplacingExistingResults()
    {
        var counts = new ComparisonCounts
        {
            Missing = new() { Files = 330, Bytes = 331, Space = 330 * 4096, Examples = [@"D:\once\🍂.txt"] },
            DifferentSize = new() { Files = 1, Bytes = 400, Space = 4096 },
            Unreadable = new() { Folders = 1, First = "offline" },
        };
        var snapshot = new TransferComparison
        {
            Items = [new() { Source = @"D:\once", Destination = @"F:\out\once", Counts = counts }],
            Files = 331, Folders = 2, Total = counts, AllocationUnit = 4096,
        };
        var path = await ComparisonReport.ExportAsync(_folder, @"F:\out", snapshot);
        var next = await ComparisonReport.ExportAsync(_folder, @"F:\out", snapshot);
        Assert.NotEqual(path, next);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        var report = json.RootElement;
        Assert.Equal("sumafile.comparison.v1", report.GetProperty("format").GetString());
        Assert.False(report.GetProperty("comparedContents").GetBoolean());
        Assert.True(report.GetProperty("readErrors").GetBoolean());
        Assert.False(report.TryGetProperty("freeBytes", out _));
        Assert.Equal(331 * 4096, report.GetProperty("estimatedMissingAndDifferentSpace").GetInt32());
        Assert.Equal(330, report.GetProperty("total").GetProperty("missing").GetProperty("files").GetInt32());
        var item = report.GetProperty("items")[0];
        Assert.Equal(@"D:\once", item.GetProperty("source").GetString());
        Assert.Equal(@"D:\once\🍂.txt", item.GetProperty("counts").GetProperty("missing").GetProperty("examples")[0].GetString());
    }

    [Fact]
    public async Task CancellationAndOverflowLeaveNoReportOrStagingFile()
    {
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ComparisonReport.ExportAsync(_folder, @"F:\dest", new(), cancelled));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ComparisonReport.ExportAsync(_folder, @"F:\dest", new(), maximumBytes: 100));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public async Task RejectsSaveInComparedLocationsIncludingNestedAndCaseAliases()
    {
        var source = Directory.CreateDirectory(Path.Combine(_folder, "Left"));
        var child = source.CreateSubdirectory("nested");
        var destination = Directory.CreateDirectory(Path.Combine(_folder, "Right"));
        var snapshot = new TransferComparison { Items = [new() { Source = source.FullName.ToLowerInvariant() }] };
        foreach (var directory in new[] { source, child, destination })
            await Assert.ThrowsAsync<IOException>(() => ComparisonReport.ExportAsync(directory.FullName, destination.FullName, snapshot));
        Assert.Empty(Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
    }
}
