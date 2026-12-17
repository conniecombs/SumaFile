using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LabelSnapshotTests
{
    private static Tag Label(long id) => new() { Id = id, Name = "Label " + id, Color = "#CC7733" };
    private static LabelAssignment Assignment(string path, long id) => new() { Path = path, Id = id };

    [Fact]
    public async Task RechecksOneRevisionAndKeepsSeparateCaseTwinsAndSplitAssignments()
    {
        var pages = 0;
        var ipc = new ConfigurableIpc
        {
            LabelPageHandler = (after, known, definitions, _) =>
            {
                pages++;
                return Task.FromResult((after, known, definitions) switch
                {
                    (0, -1, true) => new LabelPage { Revision = 4, Next = 1, Tags = [Label(1)] },
                    (1, 4, true) => new LabelPage { Revision = 4, Tags = [Label(2)] },
                    (0, 4, false) => new LabelPage { Revision = 4, Next = 2, Items = [Assignment("A", 1), Assignment("a", 2)] },
                    (2, 4, false) => new LabelPage { Revision = 4, Items = [Assignment("A", 2), Assignment("test", 1)] },
                    (0, 4, true) => new LabelPage { Revision = 4, Unchanged = true },
                    _ => throw new InvalidOperationException("Unexpected read"),
                });
            },
        };
        var service = new FileOperationService(ipc);
        var tags = new WorkspaceTagController();
        await tags.LoadTagsAsync(service);
        Assert.Null(tags.ReadError);
        var previous = tags.FileTags;
        Assert.Equal([1L, 2L], previous["A"].Select(t => t.Id));
        Assert.Equal(2, Assert.Single(previous["a"]).Id);
        Assert.Same(tags.AllTags[0], Assert.Single(previous["TEST"]));
        Assert.Equal(4, pages);
        await tags.LoadTagsAsync(service);
        Assert.Equal(5, pages);
        Assert.Same(previous, tags.FileTags);
    }

    [Fact]
    public async Task RevisionChangeStartsOverAndBrokenPagesNeverReplaceTheLastCompleteLibrary()
    {
        var reads = 0;
        var ipc = new ConfigurableIpc
        {
            LabelPageHandler = (_, _, _, _) => Task.FromResult(++reads switch
            {
                1 => new LabelPage { Revision = 3, Tags = [Label(3)] },
                2 => new LabelPage { Revision = 4 },
                3 => new LabelPage { Revision = 4, Tags = [Label(4)] },
                4 => new LabelPage { Revision = 4, Items = [Assignment("item", 4)] },
                5 => new LabelPage { Revision = 5, Tags = [Label(5)] },
                _ => new LabelPage { Revision = 5, Items = [Assignment("orphan", 6)] },
            }),
        };
        var service = new FileOperationService(ipc);
        var tags = new WorkspaceTagController();
        await tags.LoadTagsAsync(service);
        Assert.Equal(4, reads);
        Assert.Equal(4, Assert.Single(tags.AllTags).Id);
        Assert.Single(tags.FileTags);
        var previous = tags.FileTags;
        tags.SetTagFilter(4);
        await tags.LoadTagsAsync(service);
        Assert.NotNull(tags.ReadError);
        Assert.Same(previous, tags.FileTags);
        Assert.Equal(4, tags.ActiveTagFilter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tags.LoadTagsAsync(service, new(true)));
        Assert.Equal(6, reads);
    }

    [Fact]
    public async Task ExplicitFolderRefreshPicksUpAnotherWindowsFirstLabelAndDeletion()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        Assert.Empty(workspace.FileTags);
        var label = workspace.AllTags[0];
        ipc.FileTags[@"C:\Users\test\new.txt"] = [label];
        await workspace.RefreshAsync(PaneId.Primary);
        Assert.Equal(label.Id, Assert.Single(workspace.FileTags[@"C:\Users\test\new.txt"]).Id);
        workspace.SetTagFilter(label.Id);
        await ipc.DeleteTagAsync(label.Id);
        await workspace.RefreshAsync(PaneId.Primary);
        Assert.Null(workspace.ActiveTagFilter);
        Assert.Empty(workspace.FileTags);
    }
}
