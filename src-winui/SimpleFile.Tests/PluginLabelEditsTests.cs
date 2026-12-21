using SimpleFile.App;
using SimpleFile.Core;
using SimpleFile.PluginSdk;
using Xunit;

namespace SimpleFile.Tests;

public sealed class PluginLabelEditsTests
{
    [Fact]
    public async Task ReviewedFilesShareOneUndoWithoutLosingPriorAssignments()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        var a = Path.GetTempFileName();
        var b = Path.GetTempFileName();
        try
        {
            var edits = new PluginLabelEdits(() => workspace, () => [a, b]);
            var library = await edits.ListAsync(default);
            ipc.FileTags[a] = [ipc.Tags[0]];
            PluginLabelAddition[] request = [new(a, [library[1]]), new(b, [library[2]])];
            var copy = PluginLabelEdits.Snapshot(request);
            request[0].Labels[0] = library[4];
            request[1] = new(b, [library[3]]);
            Assert.Equal(2, await edits.AddAsync(copy, default));
            Assert.Equal(0, await edits.AddAsync(copy, default));
            Assert.Equal(1, ipc.LabelBatches);
            Assert.Single(workspace.Undo.History);
            Assert.Equal([1L, 2L], workspace.FileTags[a].Select(t => t.Id));
            Assert.Equal(3, Assert.Single(workspace.FileTags[b]).Id);
            await workspace.Undo.UndoAsync();
            Assert.Equal(1, Assert.Single(workspace.FileTags[a]).Id);
            Assert.False(workspace.FileTags.ContainsKey(b));
            await workspace.Undo.RedoAsync();
            Assert.Equal(3, Assert.Single(workspace.FileTags[b]).Id);
        }
        finally
        {
            File.Delete(a);
            File.Delete(b);
        }
    }

    [Fact]
    public async Task SelectionChangesStaleLabelsAndCancellationCannotWrite()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        var path = Path.GetTempFileName();
        try
        {
            var edits = new PluginLabelEdits(() => workspace, () => [path]);
            var label = (await edits.ListAsync(default))[0];
            PluginLabelAddition item = new(path, [label]);
            Assert.Throws<ArgumentException>(() => PluginLabelEdits.Snapshot([item, item]));
            Assert.Throws<ArgumentException>(() => PluginLabelEdits.Snapshot([new(path, [])]));
            foreach (var invalid in new PluginLabel[][] { [label, label], [label with { Id = 100 }], [label with { Name = "Renamed" }] })
                await Assert.ThrowsAsync<InvalidOperationException>(() => edits.AddAsync([new(path, invalid)], default));

            int reads = 0;
            var changing = new PluginLabelEdits(() => workspace, () => ++reads == 1 ? [path] : []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => changing.AddAsync([item], default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => edits.AddAsync([item], new CancellationToken(true)));
            Assert.Equal(0, ipc.LabelBatches);
            Assert.Empty(workspace.Undo.History);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FolderConsentIsBoundToRootDepthAndSession()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        var temp = Directory.CreateTempSubdirectory("scope-");
        try
        {
            var root = temp.CreateSubdirectory("Photos").FullName;
            var file = Path.Combine(root, "a.png");
            var nested = Path.Combine(temp.CreateSubdirectory(@"Photos\Nested").FullName, "b.png");
            var sibling = Path.Combine(temp.CreateSubdirectory("PhotosExtra").FullName, "c.png");
            foreach (var path in new[] { file, nested, sibling }) await File.WriteAllTextAsync(path, "fixture");
            var edits = new PluginLabelEdits(() => workspace, () => []);
            var label = (await edits.ListAsync(default))[0];
            PluginLabelAddition Item(string path) => new(path, [label]);
            var direct = new PluginLabelEdits.Folder(root, false, () => true);
            var tree = direct with { Recursive = true };
            await Assert.ThrowsAsync<InvalidOperationException>(() => edits.AddAsync([Item(file)], default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => edits.AddAsync([Item(nested)], default, direct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => edits.AddAsync([Item(file), Item(sibling)], default, tree));
            await Assert.ThrowsAsync<IOException>(() => edits.AddAsync([Item(Path.Combine(root, "..", "PhotosExtra", "c.png"))], default, tree));
            int checks = 0;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                edits.AddAsync([Item(nested)], default, tree with { IsCurrent = () => ++checks == 1 }));
            Assert.Equal(0, ipc.LabelBatches);
            Assert.Equal(1, await edits.AddAsync([Item(file)], default, direct));
            Assert.Equal(1, await edits.AddAsync([Item(nested)], default, tree));
            Assert.Equal(2, ipc.LabelBatches);
            Assert.Equal(2, workspace.Undo.History.Count);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(@"\\server\share\file.jpg")]
    [InlineData(@"\\?\C:\photo.jpg")]
    [InlineData("relative.jpg")]
    [InlineData("provider:/file.jpg")]
    [InlineData(@"C:\image.jpg:stream")]
    public async Task EvenSelectedVirtualOrNonlocalPathsAreRejected(string path)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        var edits = new PluginLabelEdits(() => workspace, () => [path]);
        await Assert.ThrowsAsync<IOException>(() => edits.AddAsync([new(path, [new(1, "Important")])], default));
        Assert.Equal(0, ipc.LabelBatches);
    }
}
