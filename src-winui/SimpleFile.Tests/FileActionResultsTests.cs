using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileActionResultsTests
{
    [Fact]
    public void AnIncompleteAnswerKeepsOnlyReceiptsAtTheirExactPaths()
    {
        string[] paths = [@"C:\file", @"C:\FILE", @"C:\other", @"C:\more", @"C:\absent"];
        PathOutcome[] replies =
        [
            new() { Path = paths[0], Result = "recycled" },
            new() { Path = paths[0], Result = "wrong case" },
            new() { Path = paths[2], Result = "ambiguous", Error = "failed" },
            null!,
        ];
        var checkedRows = FileActionResults.Match(paths, replies);
        Assert.Same(replies[0], checkedRows[0]);
        Assert.Equal(paths, checkedRows.Select(row => row.Path));
        Assert.All(checkedRows.Skip(1), row => { Assert.False(row.Done); Assert.Null(row.Result); });
        Assert.Throws<IOException>(() => FileActionResults.Match([], replies));
        Assert.Throws<IOException>(() => FileActionResults.Match(paths, null));
        Assert.Same(checkedRows, FileActionResults.Match(paths, checkedRows));
    }

    [Fact]
    public async Task AShortReplyCannotTriggerPermanentDeletionOfTheWholeSelection()
    {
        var ipc = new ConfigurableIpc
        {
            MoveToTrashEachHandler = (paths, _) => Task.FromResult<PathOutcome[]>(
                [new() { Path = paths[0], Error = Protocol.PrefixTrashUnavailable + " no bin" }]),
        };
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var error = await Assert.ThrowsAsync<IpcException>(() =>
            workspace.TrashSelectedAsync([@"C:\Users\test\first", @"C:\Users\test\second"]));
        Assert.False(error.IsTrashUnavailable);
        Assert.False(workspace.Undo.CanUndo);
        Assert.Equal(2, error.PathOutcomes!.Count);
        Assert.Contains("did not confirm", error.PathOutcomes[1].Error);
    }

    [Fact]
    public async Task ACancelledShellCallStillKeepsTheResultsOfItsCompletedItems()
    {
        using var stop = new CancellationTokenSource();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var calls = 0;
        ipc.MoveToTrashEachHandler = (paths, token) =>
        {
            calls++;
            Assert.False(token.CanBeCanceled);
            stop.Cancel();
            return Task.FromResult<PathOutcome[]>([
                new() { Path = paths[0], Result = @"C:\$Recycle.Bin\sid\$Rfirst" },
                new() { Path = paths[1], Error = "Access denied" },
            ]);
        };
        string[] files = [@"C:\Users\test\first", @"C:\Users\test\second"];
        var error = await Assert.ThrowsAsync<IpcException>(() => workspace.TrashSelectedAsync(files, stop.Token));
        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal(files, error.PathOutcomes!.Select(row => row.Path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.TrashSelectedAsync(files, stop.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SummariesStayBoundedAndTheFullReasonRemainsSearchable()
    {
        var reason = new string('a', 1_000) + " / Open by another program";
        var failures = Enumerable.Range(0, 10_000)
            .Select(i => new PathOutcome { Path = $@"C:\Cancelled orders\photo {i}.jpg", Error = reason }).ToArray();
        var text = FileActionResults.SummarizeFailures(failures);
        Assert.True(text.Length < 800);
        Assert.Contains($"{9_997:N0} more", text);
        var end = FileActionResults.Describe(FileActionKind.Recycle, failures[^1]);
        Assert.True(end.Matches("open BY"));
        Assert.True(end.Matches("9999.JPG"));
        Assert.False(end.Completed);
        Assert.Equal(reason, end.Detail);
        Assert.Equal("Needs attention", end.Status);
    }

    [Fact]
    public void ShowUndoOnlyForConfirmedBinLocationsAndShowRestoredDestinations()
    {
        var recycled = new PathOutcome { Path = @"C:\a", Result = @"C:\$Recycle.Bin\sid\$Rinternal" };
        var missing = new PathOutcome { Path = @"C:\b" };
        var stopped = new PathOutcome { Path = @"C:\c", Error = "cancelled" };
        Assert.Equal("Recycled 2 of 3. Undo is available for 1.",
            FileActionResults.Summary(FileActionKind.Recycle, [recycled, missing, stopped]));
        Assert.False(FileActionResults.Describe(FileActionKind.Recycle, recycled).Matches("internal"));
        Assert.Contains("did not return", FileActionResults.Describe(FileActionKind.Recycle, missing).Detail);
        Assert.Equal("Stopped", FileActionResults.Describe(FileActionKind.HardLink, stopped).Status);
        Assert.Equal("Deleted permanently 2 of 3.",
            FileActionResults.Summary(FileActionKind.Delete, [recycled, missing, stopped]));
        var restored = new PathOutcome { Path = "original", Result = @"C:\Destination\Notes.txt" };
        Assert.True(FileActionResults.Describe(FileActionKind.Restore, restored).Matches("Destination"));
    }
}
