using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Deleting several items for good is one change of the folder shown: the panes are listed again once, when
/// the deleting is over, and not once for each item.
/// </summary>
public sealed class DeleteEachTests
{
    private static async Task<(ExplorerWorkspace Workspace, FakeExplorerBackend Backend, List<string> Deleted)> StartedAsync(
        Func<string, Task>? delete = null)
    {
        var backend = FakeExplorerBackend.Typical();
        var deleted = new List<string>();
        var ipc = new ConfigurableIpc
        {
            DeleteEntryHandler = async (path, _) =>
            {
                if (delete is not null) await delete(path);
                deleted.Add(path);
            },
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        return (workspace, backend, deleted);
    }

    private static string[] Paths(int count) =>
        [.. Enumerable.Range(0, count).Select(index => $@"C:\Users\test\file-{index}.txt")];

    [Fact]
    public async Task SeveralItemsAreDeletedWithOneRefresh()
    {
        var (workspace, backend, deleted) = await StartedAsync();
        var listedBefore = backend.ListDirectoryCalls;
        var paths = Paths(6);

        var count = await workspace.DeleteEachAsync(paths);

        Assert.Equal(6, count);
        Assert.Equal(paths, deleted);
        Assert.Equal(listedBefore + 1, backend.ListDirectoryCalls);
    }

    /// <summary>What was deleted before a failure is gone: the panes are listed again, and the count is told.</summary>
    [Fact]
    public async Task AFailurePartWayStillRefreshes_AndSaysHowManyWereDeleted()
    {
        var paths = Paths(4);
        var (workspace, backend, deleted) = await StartedAsync(path =>
            path == paths[2] ? throw new IpcException(Protocol.ErrApplication, "Access is denied") : Task.CompletedTask);
        var listedBefore = backend.ListDirectoryCalls;

        var stopped = await Assert.ThrowsAsync<DeleteStoppedException>(() => workspace.DeleteEachAsync(paths));

        Assert.Equal(2, stopped.Deleted);
        Assert.Equal("Access is denied", stopped.Message);
        Assert.Equal(paths[..2], deleted);
        Assert.Equal(listedBefore + 1, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task ACancelPartWayStillRefreshes()
    {
        using var cancel = new CancellationTokenSource();
        var paths = Paths(4);
        var (workspace, backend, deleted) = await StartedAsync(path =>
        {
            if (path == paths[1]) cancel.Cancel();
            return Task.CompletedTask;
        });
        var listedBefore = backend.ListDirectoryCalls;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.DeleteEachAsync(paths, cancel.Token));

        Assert.Equal(paths[..2], deleted);
        Assert.Equal(listedBefore + 1, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task NothingToDeleteListsNothing()
    {
        var (workspace, backend, _) = await StartedAsync();
        var listedBefore = backend.ListDirectoryCalls;

        Assert.Equal(0, await workspace.DeleteEachAsync([]));
        Assert.Equal(listedBefore, backend.ListDirectoryCalls);
    }
}
