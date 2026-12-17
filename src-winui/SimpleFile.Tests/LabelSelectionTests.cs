using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LabelSelectionTests
{
    private static Tag Label(long id) => new() { Id = id, Name = $"Color {id}", Color = "#123456" };

    [Fact]
    public void PlansMixedSelectionsWithoutClearingUncheckedLabels()
    {
        var source = new Dictionary<string, Tag[]>(StringComparer.Ordinal)
        {
            ["a"] = [Label(2), Label(1)], ["b"] = [Label(1), Label(2)], ["A"] = [Label(2)],
        };
        var selected = new LabelSelection(["a", "A", "a", "b", "c"], source);
        Assert.Equal(4, selected.Count);
        Assert.True(selected.Mixed);
        Assert.Equal(3, selected.Assigned);
        Assert.Equal(3, selected.Using(2));
        Assert.Empty(selected.Common);
        var plus = selected.Changes(LabelAction.Add, [1, 2, 2]);
        Assert.Equal(2, plus.Length);
        Assert.All(plus, group => Assert.Equal([1L, 2L], group.After));
        var remove = Assert.Single(selected.Changes(LabelAction.Remove, [1]));
        Assert.Equal(["a", "b"], remove.Paths);
        Assert.Equal([1L, 2L], remove.Before);
        Assert.Equal([2L], remove.After);
        Assert.Empty(selected.Changes(LabelAction.Replace, []));
        Assert.Equal(3, selected.Changes(LabelAction.Replace, [3]).Length);
        Assert.Equal(2, selected.Changes(LabelAction.Clear, []).Length);
        var pair = new LabelSelection(["a","A"], source);
        Assert.Equal([2L], pair.Common);
    }

    [Fact]
    public async Task OneUndoRestoresTheWholeSelectionAndPreservesInterveningChanges()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.RefreshLabelsAsync();
        await workspace.EditLabelsAsync(["one"], [1, 2], "replace");
        await workspace.EditLabelsAsync(["two"], [2, 3], "replace");
        var changes = new LabelSelection(["one", "two", "three"], workspace.FileTags).Changes(LabelAction.Add, [4]);
        await workspace.ApplyLabelChangesAsync(changes);
        Assert.Single(workspace.Undo.History);
        changes[0].Paths[0] = "unrelated";
        await workspace.Undo.UndoAsync();
        Assert.Equal([1L,2L], workspace.FileTags["one"].Select(t => t.Id));
        Assert.Equal([2L,3L], workspace.FileTags["two"].Select(t => t.Id));
        Assert.False(workspace.FileTags.ContainsKey("three"));
        await workspace.Undo.RedoAsync();
        Assert.All(workspace.FileTags.Values, labels => Assert.Contains(labels, t => t.Id == 4));
        ipc.FileTags["two"] = [Label(5)];
        await Assert.ThrowsAsync<IOException>(() => workspace.Undo.UndoAsync());
        Assert.Equal(5, Assert.Single(ipc.FileTags["two"]).Id);
        Assert.Equal(4, Assert.Single(ipc.FileTags["three"]).Id);
        Assert.True(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task IntentionallyEmptyLibrarySurvivesRestart()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var controller = new WorkspaceTagController();
        await controller.LoadTagsAsync(ops);
        Assert.NotEmpty(controller.AllTags);
        foreach (var tag in controller.AllTags.ToArray()) await controller.DeleteTagDefinitionAsync(ops, tag.Id);
        var restart = new WorkspaceTagController();
        await restart.LoadTagsAsync(ops);
        Assert.Empty(restart.AllTags);
        Assert.Null(restart.ReadError);
    }

    [Fact]
    public void UnlabelledLargeSelectionUsesOneGroup()
    {
        var selected = new LabelSelection(Enumerable.Range(1, 100000).Select(i => $@"D:\Sessions\{i}.txt"), new Dictionary<string, Tag[]>());
        Assert.Equal(100000, Assert.Single(selected.Changes(LabelAction.Add, [1, 4])).Paths.Length);
        Assert.Empty(selected.Changes(LabelAction.Remove, [1, 4]));
    }
}
