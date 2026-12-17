using SimpleFile.Core;
using SimpleFile.Ipc;
using System.Text.Json;
using Xunit;

namespace SimpleFile.Tests;

public class ArchiveReviewTests
{
    private static ArchiveInfo Example() => new()
    {
        Path = @"C:\Work\Camera.zip",
        Entries = [new() { Path = "Videos/film.mov", Size = 900 }, new() { Path = "Book.txt", Size = 40 }],
        RenamedEntries = [new() { Path = "12:34.txt", Output = "12_34 (1).txt", Size = 123 }],
        UnsafeEntries = ["12:34.txt"],
        SkippedEntries = ["device"],
        TotalSize = 1063,
        CompressedSize = 821,
    };

    [Fact]
    public void CountsUseStrictEntriesAndMappedNamesWithoutSubtractingTwice()
    {
        var review = new ArchiveReview(Example());
        Assert.Equal(4, review.TotalCount);
        Assert.Equal(3, review.ExtractableCount);
        Assert.True(review.CanExtract);
        Assert.True(review.NeedsReview);
        Assert.Contains("1 renamed", review.Notice);
        Assert.Contains("1 link", review.Notice);
        Assert.Equal("12:34.txt", Assert.Single(review.Members("12_34")).Path);
        Assert.Equal(2, review.Members(changesOnly: true).Count);
        Assert.Equal("Videos/film.mov", Assert.Single(review.Members("FILM")).Path);
        Assert.Equal([900UL, 123UL, 40UL, 0UL], review.Members(order: ArchiveOrder.Largest).Select(x => x.Bytes));
        Assert.Equal("12:34.txt", review.Members(order: ArchiveOrder.Path)[0].Path);
        Assert.Equal(ArchiveDisposition.Skipped, review.Members(order: ArchiveOrder.Changes)[0].Disposition);
    }

    [Fact]
    public void MissingOrInconsistentNamePlanRefusesExtraction()
    {
        var source = Example();
        source.RenamedEntries.Clear();
        var oldService = new ArchiveReview(source);
        Assert.False(oldService.CanExtract);
        Assert.Equal(2, oldService.ExtractableCount);
        Assert.Equal(ArchiveDisposition.Blocked, Assert.Single(oldService.Members("12:34")).Disposition);
        source.RenamedEntries.Add(new() { Path = "not the same", Output = "safe.txt" });
        Assert.False(new ArchiveReview(source).CanExtract);
        source.RenamedEntries[0].Path = "12:34.txt";
        source.RenamedEntries[0].Output = "";
        Assert.False(new ArchiveReview(source).CanExtract);
    }

    [Fact]
    public void BlockReasonWinsEvenWhenAllFilesListNormally()
    {
        var info = JsonSerializer.Deserialize<ArchiveInfo>("""
          {"path":"a.zip","format":"zip","entries":[{"path":"a.txt"}],"blocked_reason":"password protected","unsafe_entries":[]}
          """, IpcJson.Options)!;
        var review = new ArchiveReview(info);
        Assert.False(review.CanExtract);
        Assert.Equal(1, review.TotalCount);
        Assert.Equal("password protected", review.Notice);
        Assert.False(new ArchiveReview(new()).CanExtract);
    }

    [Fact]
    public void RealPayloadPreservesMappedPathSizesAndReturnsCancelledPromptly()
    {
        var info = JsonSerializer.Deserialize<ArchiveInfo>("""
          {"path":"a.zip","format":"zip","entries":[],"unsafe_entries":["a?.png"],
           "renamed_entries":[{"path":"a?.png","output":"a_.png","is_dir":false,"size":300}],"skipped_entries":["symlink"]}
          """, IpcJson.Options)!;
        var review = new ArchiveReview(info);
        var mapped = Assert.Single(review.Members("a_"));
        Assert.Equal(300UL, mapped.Bytes);
        Assert.Equal(ArchiveDisposition.Renamed, mapped.Disposition);
        Assert.True(review.CanExtract);
        Assert.Throws<OperationCanceledException>(() => review.Members(token: new CancellationToken(true)));
    }

    [Fact]
    public async Task ChangedArchiveRefusedBeforeServiceAndNormalArchiveGetsOperationId()
    {
        var folder = Directory.CreateTempSubdirectory("sf-archive-review-");
        var path = Path.Combine(folder.FullName, "photos.zip");
        try
        {
            await File.WriteAllTextAsync(path, "original");
            var extractions = new List<string?>();
            var operations = new FileOperationService(new ConfigurableIpc
            {
                ListArchiveHandler = (source, ct) => Task.FromResult(new ArchiveInfo
                {
                    Path = source, Entries = [new() { Path = "a" }]
                }),
                ExtractArchiveHandler = (source, destination, operation, ct) =>
                {
                    extractions.Add(operation);
                    return Task.CompletedTask;
                }
            });
            var original = await ArchiveReview.LoadAsync(operations, path, default);
            var progress = new Progress<ProgressUpdate>();
            await original.ExtractAsync(operations, folder.FullName, progress, null, default);
            Assert.StartsWith("archive-", Assert.Single(extractions));
            var time = File.GetLastWriteTimeUtc(path);
            File.Move(path, path + ".previous");
            await File.WriteAllTextAsync(path, "replaced");
            File.SetLastWriteTimeUtc(path, time);
            await Assert.ThrowsAsync<IOException>(() => original.ExtractAsync(operations, folder.FullName, progress, null, default));
            Assert.Single(extractions);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("one", "zip", "one.zip")]
    [InlineData("notes.zip", "tar.gz", "notes.tar.gz")]
    [InlineData("report.pdf", "zip", "report.pdf.zip")]
    [InlineData("x.zip", "zip", "x.zip")]
    [InlineData("AUX.zip", "zip", null)]
    [InlineData("..", "zip", null)]
    [InlineData(@"..\out", "zip", null)]
    [InlineData(@"C:\folder\out.zip", "zip", null)]
    [InlineData("file:stream", "zip", null)]
    [InlineData("notes. ", "zip", null)]
    public void ArchiveNameStaysWithinTheChosenDirectory(string name, string format, string? expected) =>
        Assert.Equal(expected, ArchivePaths.OutputFileName(name, format));

    [Fact]
    public void DisplayEscapesNewlinesAndDirectionalOverridesButRetainsUnicode()
    {
        Assert.Equal(@"a\u000D\u000A\u202E.txt • 海", ArchiveReview.DisplayName("a\r\n\u202e.txt • 海"));
    }
}
