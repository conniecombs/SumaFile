using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class SelectionRuleTests
{
    private static FileEntry Item(string name, ulong size = 1) =>
        new() { Name = name, Path = @"D:\Test\" + name, Size = size };

    [Theory]
    [InlineData(SelectionModeKind.Replace, "b,c")]
    [InlineData(SelectionModeKind.Add, "a,b,c")]
    [InlineData(SelectionModeKind.Remove, "a")]
    [InlineData(SelectionModeKind.Toggle, "a,c")]
    [InlineData(SelectionModeKind.Intersect, "b")]
    public async Task SetOperationsUseTheSamePreviewOrder(SelectionModeKind mode, string answer)
    {
        var source = SelectionSource.FromList([Item("a"), Item("b"), Item("c"), Item("d")], () => true);
        var preview = await source.PreviewAsync(new("b;c", Mode: mode), IndexRanges.Of((0, 2)));
        Assert.Equal(answer, string.Join(",", preview.Sample));
        Assert.Equal(4, preview.Examined);
        Assert.Equal(2, preview.Matches);
        Assert.Equal(preview.Paths.Length, preview.Ranges.Count);
        Assert.Equal(preview.Paths.Length, preview.FileBytes);
    }

    [Fact]
    public async Task ConditionsUseNamesTimeAndActualDisplayPositions()
    {
        var source = SelectionSource.FromList([Item("abc.jpg", 3000), Item("Draft.JPG", 3000), Item("Photo.jpg", 1025),
            Item("Readme.md"), new() { Name = "Photos.jpg", Path = @"D:\Test\Photos.jpg", Size = 2000, IsDir = true }], () => true);
        var preview = await source.PreviewAsync(new("*.JPG; *.png", "draft*", "index > 1 && !isFolder && size > 1KiB"), IndexRanges.Empty);
        Assert.Equal(["Photo.jpg"], preview.Sample);
        Assert.Equal(1025, preview.FileBytes);
        Assert.Equal(IndexRanges.Of((2, 1)), preview.Ranges);
        var bad = await source.PreviewAsync(new("*", When: "age > 2"), IndexRanges.Empty);
        Assert.Equal(5, bad.Unavailable);
        Assert.Empty(bad.Paths);
        foreach (var example in SelectionRule.Examples)
            Assert.Equal(5, (await source.PreviewAsync(example.Rule, IndexRanges.Empty)).Examined);
    }

    [Fact]
    public async Task FiltersAndHiddenSettingsAreRespected()
    {
        var workspace = new ExplorerWorkspace(new FakeExplorerBackend());
        workspace.Primary.Entries.AddRange([Item("A.txt"), Item("B.png"), new() { Name = "Hide.txt", IsHidden = true }]);
        workspace.SetFilterQuery(PaneId.Primary, ".txt");
        var source = workspace.CaptureSelectionSource(PaneId.Primary);
        Assert.Equal(["A.txt"], (await source.PreviewAsync(new("*"), IndexRanges.Empty)).Sample);
        workspace.SetShowHidden(true);
        Assert.Throws<IOException>(source.EnsureCurrent);
    }

    [Fact]
    public async Task LargeSelectionScansTheWholeViewWithoutMaterialization()
    {
        var (workspace, backend) = await LargeFolderAsync();
        var source = workspace.CaptureSelectionSource(PaneId.Primary);
        var preview = await source.PreviewAsync(new("*.txt", When: "index == 4096 || index == 4097 || index > 19997"),
            IndexRanges.Empty);
        Assert.Equal(20000, preview.Examined);
        Assert.Equal(5, preview.Matches);
        Assert.Equal(5, backend.RangeRequests.Count);
        Assert.Equal(IndexRanges.Of((4095, 2), (19997, 3)), preview.Ranges);
        Assert.Equal(ListingWindow.PageRows, workspace.Primary.Entries.Count);
        Assert.True(await workspace.LoadSelectionAsync(PaneId.Primary, preview.Ranges));
        source.EnsureCurrent();
        Assert.True(workspace.Primary.Entries.Count < 2000);
        var all = await source.PreviewAsync(new("*"), IndexRanges.Empty);
        Assert.Equal(20000, all.Ranges.Count);
        Assert.Single(all.Ranges.Runs);
        Assert.Equal(100, all.Sample.Count);
    }

    [Fact]
    public async Task StaleRangesCancellationAndMissingPagesAreRejected()
    {
        var (workspace, backend) = await LargeFolderAsync();
        var source = workspace.CaptureSelectionSource(PaneId.Primary);
        backend.RangeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var operation = source.PreviewAsync(new("*"), IndexRanges.Empty, token: cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        var pending = source.PreviewAsync(new("*"), IndexRanges.Empty);
        backend.ChangeFolder(backend.Home, items => items.RemoveAt(5));
        backend.RangeGate.SetResult();
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.Equal(ListingWindow.PageRows, workspace.Primary.Entries.Count);
        var partial = new SelectionSource(1, (_, _, _) => Task.FromResult<IReadOnlyList<FileEntry>>([]), () => true);
        await Assert.ThrowsAsync<IOException>(() => partial.PreviewAsync(new("*"), IndexRanges.Empty));
        await Assert.ThrowsAsync<IOException>(() => partial.PreviewAsync(new("*"), IndexRanges.Of((0, 2))));
    }

    [Fact]
    public async Task SearchResultsHaveTheirOwnSnapshot()
    {
        var source = SelectionSource.FromSearch([new() { Name = "Example.PDF", Path = @"\\server\docs\Example.PDF", Size = 42 }], () => true);
        var preview = await source.PreviewAsync(new("*.pdf"), IndexRanges.Empty);
        Assert.Equal(@"\\server\docs\Example.PDF", Assert.Single(preview.Paths));
        Assert.Equal(42, preview.FileBytes);
    }

    [Theory]
    [InlineData(@"D:\*.png", "")]
    [InlineData("*.txt", "name")]
    [InlineData("*.txt", "size =")]
    public async Task InvalidExpressionsDoNotRun(string include, string condition)
    {
        var source = SelectionSource.FromList([Item("x.txt")], () => true);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.PreviewAsync(new(include, When: condition), IndexRanges.Empty));
    }

    private static async Task<(ExplorerWorkspace Workspace, FakeListingViewBackend Backend)> LargeFolderAsync()
    {
        var backend = new FakeListingViewBackend();
        backend.AddFolder(backend.Home, Enumerable.Range(0, 20_000)
            .Select(i => FakeListingViewBackend.Entry(backend.Home, $"file{i:D5}.txt")).ToArray());
        var workspace = new ExplorerWorkspace(backend);
        await workspace.NavigatePaneAsync(PaneId.Primary, backend.Home);
        return (workspace, backend);
    }
}
