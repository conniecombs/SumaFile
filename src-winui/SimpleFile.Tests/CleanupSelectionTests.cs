using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class CleanupSelectionTests
{
    private static CleanupResult Example() => new()
    {
        Duplicates =
        [
            new()
            {
                Hash = new string('A', 64), Size = 123,
                Files = ["first", "second", "third"], ModifiedMs = [1, 9, 4],
            },
        ],
        LargeFiles = [new() { Path = "second", Revision = "also a large file" }],
    };

    [Fact]
    public void BothListsGiveTheSameSingleTargetToTheDuplicateChecker()
    {
        var selected = CleanupSelection.FromScan(Example(), "second");
        var group = Assert.IsType<DuplicateGroupToCheck>(selected.Duplicate);
        Assert.Equal("sha256:" + new string('a', 64), group.Hash);
        Assert.Equal(["first", "third"], group.Keep.Select(file => file.Path));
        Assert.Equal([1UL, 4UL], group.Keep.Select(file => file.ModifiedMs));
        var target = Assert.Single(group.ActOn);
        Assert.Equal("second", target.Path);
        Assert.Equal(9UL, target.ModifiedMs);
        Assert.Equal(123UL, target.Size);
        Assert.Throws<IOException>(selected.RequireUnchangedLargeFile);
    }

    [Theory]
    [InlineData("missing-time")]
    [InlineData("missing-size")]
    [InlineData("bad-hash")]
    [InlineData("repeated")]
    [InlineData("no-keeper")]
    public void MalformedDuplicateDataNeverFallsBackToRemovingByName(string issue)
    {
        var scan = Example();
        var group = scan.Duplicates[0];
        switch (issue)
        {
            case "missing-time": group.ModifiedMs.Clear(); break;
            case "missing-size": group.Size = 0; break;
            case "bad-hash": group.Hash = new string('z', 64); break;
            case "repeated": group.Files[0] = "second"; break;
            case "no-keeper": group.Files = ["second"]; group.ModifiedMs = [9]; break;
        }
        Assert.Throws<IOException>(() => CleanupSelection.FromScan(scan, "second"));
    }

    [Fact]
    public void AnOlderServiceOrDifferentPathCannotSupplyAReviewedFile()
    {
        var scan = Example();
        scan.LargeFiles.Add(new() { Path = "legacy", Size = 1 });
        Assert.Throws<IOException>(() => CleanupSelection.FromScan(scan, "legacy"));
        Assert.Throws<IOException>(() => CleanupSelection.FromScan(scan, "SECOND"));
        Assert.Throws<IOException>(() => CleanupSelection.FromScan(scan, "absent"));
    }

    [Fact]
    public async Task NoTrashFallbackAfterCancellationOrAnUnexpectedReceipt()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var review = CleanupSelection.FromScan(
            new CleanupResult { LargeFiles = [new() { Path = "selected", Revision = "stamp" }] }, "selected");
        var calls = 0;
        ipc.RemoveCleanupFileHandler = (file, permanent, _) =>
        {
            calls++;
            return Task.FromResult(permanent
                ? new PathOutcome { Path = file.Path, Error = "file changed" }
                : new PathOutcome { Path = "unrelated", Result = "wrong receipt" });
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.RemoveCleanupFileAsync(review, false, new CancellationToken(true)));
        Assert.Equal(0, calls);
        await Assert.ThrowsAsync<IOException>(() => workspace.RemoveCleanupFileAsync(review, false, default));
        Assert.False(workspace.Undo.CanUndo);
        var stopped = await Assert.ThrowsAsync<DeleteStoppedException>(() => workspace.RemoveCleanupFileAsync(review, true, default));
        Assert.Equal(0, stopped.Deleted);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ReplacementOfTheSameSizeAndTimeIsRefusedAfterAConfirmation()
    {
        var root = Directory.CreateTempSubdirectory("cleanup-action-");
        try
        {
            var path = Path.Combine(root.FullName, "image.bin");
            File.WriteAllBytes(path, [1, 2, 3]);
            var when = File.GetLastWriteTimeUtc(path);
            var scan = new CleanupResult
            {
                LargeFiles = [new() { Path = path, Size = 3, Revision = FileRevision.Read(path) }],
            };
            var selection = CleanupSelection.FromScan(scan, path);
            Assert.Null(selection.Duplicate);
            selection.RequireUnchangedLargeFile();
            File.Move(path, path + ".old");
            File.WriteAllBytes(path, [4, 5, 6]);
            File.SetLastWriteTimeUtc(path, when);
            Assert.Throws<IOException>(selection.RequireUnchangedLargeFile);
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
        }
        finally { root.Delete(recursive: true); }
    }
}
