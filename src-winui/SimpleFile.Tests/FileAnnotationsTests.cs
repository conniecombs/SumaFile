using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileAnnotationsTests
{
    private static FileAnnotation Item(string path, int rating = 3, string note = "") =>
        new() { Path = path, Rating = rating, Note = note };

    private sealed class Store : IAnnotationBackend
    {
        internal readonly Queue<AnnotationPage> Pages = new();
        internal readonly List<AnnotationChange[]> Writes = [];
        public Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default) =>
            Task.FromResult(Pages.Count > 0 ? Pages.Dequeue() : new AnnotationPage { Revision = known, Unchanged = true });
        public Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default)
        {
            Writes.Add(changes);
            return Task.FromResult((long)Writes.Count);
        }
    }

    [Fact]
    public async Task DiscardsPartialPagesAndKeepsLastGoodIndexOnReadFailure()
    {
        var backend = new Store();
        backend.Pages.Enqueue(new() { Revision = 1, Next = 9, Items = [Item("old")] });
        backend.Pages.Enqueue(new() { Revision = 2 });
        backend.Pages.Enqueue(new() { Revision = 2, Next = 5, Items = [Item("a")] });
        backend.Pages.Enqueue(new() { Revision = 2, Items = [Item("b")] });
        var data = new FileAnnotations();
        await data.RefreshAsync(backend);
        var saved = data.Index;
        Assert.Null(data.ReadError);
        Assert.Null(saved.Find("old"));
        Assert.Equal(2, saved.Count);
        Assert.Equal(3, saved.Find("B")!.Rating);
        backend.Pages.Enqueue(new() { Revision = 3, Items = [Item("x", 6)] });
        await data.RefreshAsync(backend);
        Assert.NotNull(data.ReadError);
        Assert.Same(saved, data.Index);
        await data.RefreshAsync(backend);
        Assert.Null(data.ReadError);
        Assert.Same(saved, data.Index);
    }

    [Fact]
    public async Task OneUndoRestoresMixedNotesAndCopiesThePlan()
    {
        var backend = new Store();
        var data = new FileAnnotations();
        var undo = new UndoStack();
        backend.Pages.Enqueue(new() { Revision = 0, Items = [Item("a", 1, "original"), Item("b", 5, "keep")] });
        await data.RefreshAsync(backend);
        var edits = data.Index.Plan(["A", "b", "c"], 5, null);
        Assert.Equal(2, edits.Length);
        backend.Pages.Enqueue(new() { Revision = 1, Items = [Item("a", 5, "original"), Item("b", 5, "keep"), Item("c", 5)] });
        await data.ApplyAsync(backend, edits, undo);
        edits[0].Paths[0] = "changed";
        Assert.Single(undo.History);
        await undo.UndoAsync();
        var back = backend.Writes[1];
        Assert.Contains(back, group => group.Paths[0] == "a" && group.Rating == 1 && group.Note == "original");
        Assert.Contains(back, group => group.Paths[0] == "c" && group.Rating == 0 && group.Note == "");
        await undo.RedoAsync();
        Assert.Equal(3, backend.Writes.Count);
        Assert.Empty(data.Index.Plan(["a", "b", "c"], 5, null));
        Assert.Single(data.Index.Plan(["b"], null, ""));
    }

    [Fact]
    public void EditingCaseTwinsPreservesBothSpellingsAndTheirPriorValues()
    {
        string[] paths = [@"D:\one", @"D:\One", @"D:\one"];
        Assert.Equal(paths[..2], Assert.Single(AnnotationIndex.Empty.Plan(paths, 2, null)).Paths);
        var index = new AnnotationIndex(1, [Item(paths[0], 1, "original")]);
        var plan = index.Plan(paths, 5, null);
        Assert.Equal(2, plan.Length);
        Assert.Equal("original", plan.Single(group => group.Paths[0] == paths[0]).Note);
        Assert.Equal("", plan.Single(group => group.Paths[0] == paths[1]).Note);
    }

    [Fact]
    public void BatchGroupsOneHundredThousandPathsAndRejectsInvalidEdits()
    {
        var many = Enumerable.Range(0, 100000).Select(index => $@"C:\test\{index}.raw");
        var batch = Assert.Single(AnnotationIndex.Empty.Plan(many, 4, "review"));
        Assert.Equal(100000, batch.Paths.Length);
        Assert.Throws<ArgumentException>(() => AnnotationIndex.Empty.Plan(["p"], 3, new string('X', 2049)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnnotationIndex.Empty.Plan(["p"], -1, ""));
    }

    [Fact]
    public async Task SelectionColumnsAndSearchRespectCaseTwinsAndKeepNotesPrivate()
    {
        var store = new Store();
        store.Pages.Enqueue(new() { Revision = 1, Items = [Item("photo", 5, "Project\nα"), Item("Photo", 2)] });
        var data = new FileAnnotations();
        await data.RefreshAsync(store);
        var rows = new[] { new FileEntry { Name = "photo", Path = "photo" }, new FileEntry { Name = "Photo", Path = "Photo" } };
        var source = SelectionSource.FromList(rows, () => true).WithAnnotations(data);
        var preview = await source.PreviewAsync(new("*", When: "rating >= 4 && note != ''"), IndexRanges.Empty);
        Assert.Equal(["photo"], preview.Paths);
        Assert.Equal("photo", Assert.Single(data.Index.Search("α", 4, true)).Path);
        var pane = new ExplorerPane(PaneId.Primary) { Entries = [.. rows], Annotations = data };
        var sorted = pane.VisibleEntries("rating", true, true, "");
        Assert.Equal("Photo", sorted[0].Name);
        Assert.Equal("★★★★★", EntryPresentation.ColumnText(sorted[1], "rating"));
        Assert.Equal("Project α", EntryPresentation.ColumnText(sorted[1], "note"));
        Assert.DoesNotContain("Project", JsonSerializer.Serialize(sorted));
    }

    [Fact]
    public async Task LabelBatchesPreserveUnrelatedLabels()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var tags = new WorkspaceTagController();
        await tags.LoadTagsAsync(ops);
        await tags.EditLabelsAsync(ops, ["a", "b"], [1, 2], "replace");
        await tags.EditLabelsAsync(ops, ["b", "c"], [2, 3], "add");
        await tags.EditLabelsAsync(ops, ["a", "b"], [2], "remove");
        Assert.Equal(3, ipc.LabelBatches);
        Assert.Equal([1L], tags.FileTags["a"].Select(t => t.Id));
        Assert.Equal([1L, 3L], tags.FileTags["b"].Select(t => t.Id));
        Assert.Equal([2L, 3L], tags.FileTags["c"].Select(t => t.Id));
    }
}
