using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    [Fact]
    public async Task AuditExportIncludesMatchesSkipsAndEveryPage()
    {
        for (var n = 0; n < 507; n++) Write(Left($"pic-{n:D3}"), "image");
        Write(Right("pic-105"), "image");
        Write(Right("pic-106"), "edits");
        using var plan = await Preview(StrongPair);
        var conflict = Assert.Single(await plan.PageAsync(SyncGroup.Conflicts));
        await plan.DecideAsync(conflict.Id, SyncAction.Skip);
        var saved = await plan.ExportReviewAsync(_root);
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(saved));
        var root = document.RootElement;
        Assert.Equal("sumafile.sync-preview.v1", root.GetProperty("format").GetString());
        Assert.Equal("SHA-256", root.GetProperty("comparison").GetString());
        var items = root.GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("path").GetString()!);
        Assert.Equal(507, items.Count);
        var skip = items["pic-106"];
        Assert.Equal("Conflict", skip.GetProperty("proposed").GetString());
        Assert.Equal("Skip", skip.GetProperty("action").GetString());
        Assert.Equal(Digest("image"), skip.GetProperty("left").GetProperty("sha256").GetString());
        Assert.Equal(Digest("edits"), skip.GetProperty("right").GetProperty("sha256").GetString());
        Assert.Equal("Matched", items["pic-105"].GetProperty("action").GetString());
        Assert.Equal("CopyRight", items["pic-506"].GetProperty("action").GetString());
        Assert.Equal(0, _copies.Copies);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        Assert.NotEqual(saved, await plan.ExportReviewAsync(_root));
    }

    [Fact]
    public async Task AuditReportRefusesToChangeEitherTree()
    {
        Write(Left(@"photos\a.png"));
        using var plan = await Preview();
        await Assert.ThrowsAsync<IOException>(() => plan.ExportReviewAsync(Left("photos")));
        await Assert.ThrowsAsync<IOException>(() => plan.ExportReviewAsync(_pair.Right));
        Assert.Empty(Directory.GetFiles(_pair.Right));
        Assert.Single(Directory.GetFiles(Left("photos")));
        Assert.Equal(2, (await plan.ExecuteAsync(_copies, Approved, new())).Completed);
    }

    [Fact]
    public void InterruptedReportLeavesNoTruncatedDocument()
    {
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => NewReport.Write(_root, "report", ".json", stream =>
        {
            stream.WriteByte(123);
            stop.Cancel();
        }, stop.Token));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task InspectingAConflictDoesNotAuthorizeItAndRejectsStaleContent()
    {
        Write(Left("A"), "left");
        Write(Right("A"), "right");
        using var plan = await Preview(StrongPair);
        var conflict = Assert.Single(await plan.PageAsync());
        var called = 0;
        Task<FileComparison> Compare(string a, string b, CancellationToken _)
        {
            called++;
            Assert.Equal(Left("A"), a);
            Assert.Equal(Right("A"), b);
            Assert.Throws<IOException>(() => File.WriteAllText(a, "late"));
            return Task.FromResult(new FileComparison());
        }
        await plan.CompareFilesAsync(conflict.Id, Compare, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.CompareFilesAsync(1000, Compare, default));
        Assert.Equal(1, plan.Summary.Conflicts);
        var time = File.GetLastWriteTimeUtc(Left("A"));
        Write(Left("A"), "late");
        File.SetLastWriteTimeUtc(Left("A"), time);
        await Assert.ThrowsAsync<IOException>(() => plan.CompareFilesAsync(conflict.Id, Compare, default));
        Assert.Equal(1, called);
    }
}

public class ComparisonDocumentTests
{
    [Fact]
    public void FilterLooksThroughBothSidesOfLongLinesAndKeepsRowsAfterEighty()
    {
        var file = new FileComparison();
        for (int i = 0; i < 105; i++)
            file.Rows.Add(new() { LeftLine = i + 1, RightLine = i + 1, Kind = "equal", LeftText = "ok", RightText = "ok" });
        var right = new string('x', 511) + "🙂needle";
        file.Rows.Add(new() { Kind = "modified", LeftText = "before", RightText = right });
        var view = new ComparisonDocument(file);
        Assert.Equal(106, view.Lines.Count);
        var line = Assert.Single(view.Filter("NEEDLE", false));
        Assert.Equal("before", line.Left);
        Assert.Equal(right, line.Right);
        Assert.Equal(512, line.RightPreview.Length);
        Assert.False(char.IsHighSurrogate(line.RightPreview[^2]));
        Assert.Equal(line, Assert.Single(view.Filter("before", true)));
        Assert.Empty(view.Filter("OK", true));
        Assert.Equal(105, ComparisonDocument.FindChange(view.Lines, 105, 1));
    }

    [Fact]
    public void ChangeNavigationSkipsContextAndWrapsInBothDirections()
    {
        var file = new FileComparison { Rows = [new() { Kind = "added" }, new() { Kind = "equal" }, new() { Kind = "removed" }] };
        var view = new ComparisonDocument(file);
        Assert.Equal(0, ComparisonDocument.FindChange(view.Lines, -1, 1));
        Assert.Equal(2, ComparisonDocument.FindChange(view.Lines, 0, 1));
        Assert.Equal(0, ComparisonDocument.FindChange(view.Lines, 2, 1));
        Assert.Equal(2, ComparisonDocument.FindChange(view.Lines, 0, -1));
        Assert.Equal(-1, ComparisonDocument.FindChange([], -1, 1));
    }

    [Fact]
    public void BinarySamplesHaveOffsetsAndTruncationIsVisible()
    {
        var view = new ComparisonDocument(new()
        {
            ComparisonType = "binary", FirstDifference = 0xab, DifferentBytes = 43, BinaryRowsTruncated = true,
            BinaryRows = [new() { Different = true, LeftHex = "00 01", RightHex = "AF 51", Offset = 0xa0 }],
        });
        Assert.Contains("0xAB", view.Summary);
        Assert.Contains("first 1 differing", view.Summary);
        Assert.Equal("A0", Assert.Single(view.Filter("af", true)).LeftNumber);
    }
}
