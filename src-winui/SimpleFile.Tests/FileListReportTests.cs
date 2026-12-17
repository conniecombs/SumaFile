using System.Text;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileListReportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sf-report-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static FileEntry Entry(int i) => new() { Name = $"Item {i:D6}", Path = $@"C:\Folder\{i}", Size = (ulong)i };
    private static readonly ReportColumn Name = new("name", "Name");
    private static readonly ReportColumn Size = new("size", "Bytes");

    [Fact]
    public async Task All100000RowsReachDiskInOrderWithoutRetainingTheList()
    {
        const int n = 100_000;
        var pages = 0;
        var source = new SelectionSource(n, (start, count, token) =>
        {
            Assert.InRange(count, 1, 4096);
            pages++;
            return Task.FromResult<IReadOnlyList<FileEntry>>(Enumerable.Range(start, count).Select(Entry).ToArray());
        }, () => true);
        var report = new FileListReport(source, IndexRanges.Of((0, n)), [Name, Size]);
        var preview = await report.PreviewAsync(default);
        Assert.Equal(5, preview.Count);
        Assert.Equal(1, pages);
        var file = Path.Combine(_root, "list.csv");
        var (saved, totals) = await report.SaveAsync(file, ListFormat.Csv, null, default);
        Assert.Equal(26, pages);
        Assert.Equal(n, totals.Count);
        Assert.Equal(4_999_950_000m, totals.FileBytes);
        FileRevision.Require(saved.Path, saved.Revision);
        using var reader = File.OpenText(file);
        Assert.Equal("Name,Bytes", reader.ReadLine());
        for (int i = 0; i < n; i++) Assert.Equal($"Item {i:D6},{i}", reader.ReadLine());
        Assert.Null(reader.ReadLine());
        await Assert.ThrowsAsync<IOException>(() => report.SaveAsync(file, ListFormat.Csv, null, default));
    }

    [Fact]
    public async Task SparseRangesSkipLargeGapsButKeepTheOriginalIndexAndOrder()
    {
        var requests = new List<int>();
        var source = new SelectionSource(250_000, (start, count, _) =>
        {
            requests.Add(start);
            return Task.FromResult<IReadOnlyList<FileEntry>>(Enumerable.Range(start, count).Select(Entry).ToArray());
        }, () => true);
        var rows = IndexRanges.Of((12, 2), (20, 1), (249_999, 1));
        var report = new FileListReport(source, rows, [new("custom", "Position", FileExpression.Parse("index")), Name], false);
        var content = await report.CopyTableAsync(null, default);
        Assert.Equal("13\tItem 000012\r\n14\tItem 000013\r\n21\tItem 000020\r\n250000\tItem 249999\r\n", content);
        Assert.Equal([12, 249_999], requests);
    }

    [Theory]
    [InlineData("=SUM(1+1)")]
    [InlineData("   @thing")]
    [InlineData("\uFEFF+1")]
    [InlineData("-1")]
    [InlineData("＝1")]
    public void SpreadsheetCellsTreatUntrustedTextAsText(string text)
    {
        Assert.Equal("'" + text, DelimitedText.Field(text));
        Assert.Equal("-1", DelimitedText.Field("-1", ',', false));
    }

    [Fact]
    public async Task ReportsPreserveMultilineNotesAndRenderUntrustedContentAsText()
    {
        var entry = Entry(0);
        entry.Name = "=2+2, hi";
        entry.Annotation = new FileAnnotation { Rating = 4, Note = "A \"quote\"\n<script>alert(1)</script>\t©" };
        entry.Labels = [new() { Name = "Review, later" }, new() { Name = "Art" }];
        var directory = Entry(1);
        directory.IsDir = true;
        var layout = new ColumnLayout();
        layout.SetRules(new DisplayRules([new("Change", "bytes - 1")]));
        var columns = ReportColumn.Available(layout).Where(c => c.Id is "name" or "size" or "labels" or "rating" or "note" || c.Formula != null);
        var report = new FileListReport(SelectionSource.FromList([entry, directory], () => true), IndexRanges.Of((0, 2)), columns);
        async Task<string> Save(ListFormat format)
        {
            var file = Path.Combine(_root, "list" + FileListReport.Extension(format));
            var (_, totals) = await report.SaveAsync(file, format, null, default);
            Assert.Equal(1, totals.Folders);
            Assert.Equal(0, totals.FileBytes);
            return await File.ReadAllTextAsync(file);
        }
        var csv = await Save(ListFormat.Csv);
        Assert.Contains("\"'=2+2, hi\",0,\"Review, later, Art\",4,\"A \"\"quote\"\"\n<script>alert(1)</script>\t©\",-1", csv);
        var tsv = await Save(ListFormat.Tsv);
        Assert.Contains("'=2+2, hi\t0\tReview, later, Art\t4\t\"A \"\"quote\"\"", tsv);
        Assert.Equal(tsv, await report.CopyTableAsync(null, default));
        var html = await Save(ListFormat.Html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("@media print", html);
        using var parsed = JsonDocument.Parse(await Save(ListFormat.Json));
        var first = parsed.RootElement[0];
        Assert.Equal(entry.Name, first.GetProperty("name").GetString());
        Assert.Equal(4, first.GetProperty("rating").GetInt32());
        Assert.Equal("Review, later", first.GetProperty("labels")[0].GetString());
        Assert.Equal(entry.Annotation.Note, first.GetProperty("note").GetString());
        Assert.Equal(-1, first.GetProperty("formula/Change").GetInt32());
        Assert.Equal(JsonValueKind.Null, parsed.RootElement[1].GetProperty("size").ValueKind);
    }

    [Fact]
    public async Task RevisionChangeOrCancellationDoesNotPublishAPartialReport()
    {
        var file = Path.Combine(_root, "report.csv");
        bool stable = true;
        var source = new SelectionSource(5000, (start, count, _) =>
        {
            stable = start == 0;
            return Task.FromResult<IReadOnlyList<FileEntry>>(Enumerable.Range(start, count).Select(Entry).ToArray());
        }, () => stable);
        var report = new FileListReport(source, IndexRanges.Of((0, 5000)), [Name]);
        await Assert.ThrowsAsync<IOException>(() => report.SaveAsync(file, ListFormat.Csv, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => report.SaveAsync(file, ListFormat.Csv, null, new(true)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Throws<InvalidDataException>(() => new FileListReport(source, IndexRanges.Of((0, 1)), [Name, Name]));
        Assert.Throws<IOException>(() => new FileListReport(source, IndexRanges.Of((5000, 1)), [Name]));
    }
}
