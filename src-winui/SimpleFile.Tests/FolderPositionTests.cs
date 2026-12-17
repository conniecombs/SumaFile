using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class FolderPositionTests
{
    private static FileEntry FileAt(string name, ulong size = 1) =>
        new() { Path = @"C:\work\" + name, Name = name, Created = "2026-11-23", Modified = "2026-11-24", Size = size };

    private static readonly FolderVisit First = new("first", 1, @"C:\work", HistoryMode.Push);
    private static readonly FolderVisit Return = First with { Mode = HistoryMode.None };
    private static readonly FolderPosition Mark = new("", FileAt("here").Path,
        [SelectionMark.Of(FileAt("a")), SelectionMark.Of(FileAt("A"))], FileAt("a").Path);

    [Fact]
    public void RestoresByExactPathAcrossSortIncludingNamesDifferingOnlyByCase()
    {
        var result = Mark.Resolve([(3, FileAt("A")), (41, FileAt("here")), (57564, FileAt("a"))]);
        Assert.Equal(IndexRanges.Of((3, 1), (57564, 1)), result.Ranges);
        Assert.Equal(41, result.Top);
        Assert.Equal(57564, result.Focus);
    }

    [Fact]
    public void DisappearedOrChangedFileCancelsSelectionWithoutLosingPosition()
    {
        var rows = new[] { (0, FileAt("here")), (1, FileAt("A")), (2, FileAt("a", 2)) };
        foreach (var current in new[] { rows, rows[..2] })
        {
            var result = Mark.Resolve(current);
            Assert.Equal((IndexRanges.Empty, 0, -1), result);
        }
        rows[2].Item2.Size = 1;
        rows[2].Item2.Created = "a replacement";
        Assert.Equal(IndexRanges.Empty, Mark.Resolve(rows).Ranges);
        rows[2].Item2.Created = "2026-11-23";
        rows[2].Item2.IsSymlink = true;
        Assert.Equal(IndexRanges.Empty, Mark.Resolve(rows).Ranges);
    }

    [Fact]
    public void TabSlotFilterAndPathProtectAgainstStalePositions()
    {
        var memory = new FolderPositions();
        memory.Remember(First, Mark);
        Assert.Null(memory.Take(Return with { Tab = "second" }, ""));
        Assert.Null(memory.Take(Return with { Slot = 0 }, ""));
        Assert.Same(Mark, memory.Take(Return, ""));
        Assert.Null(memory.Take(Return, ""));
        memory.Remember(First, Mark);
        Assert.Null(memory.Take(Return, "*.png"));
        memory.Remember(First, Mark);
        Assert.Null(memory.Take(Return with { Path = @"C:\Work" }, ""));
        memory.Remember(First, Mark);
        Assert.Null(memory.Take(First with { }, ""));
    }

    [Fact]
    public void NewNavigationPrunesForwardPositionsInThisTabAlone()
    {
        var memory = new FolderPositions();
        memory.Remember(First with { Slot = 2 }, Mark);
        memory.Remember(First with { Slot = 2, Tab = "other" }, Mark);
        Assert.Null(memory.Take(First, ""));
        Assert.Null(memory.Take(Return with { Slot = 2 }, ""));
        Assert.Same(Mark, memory.Take(Return with { Slot = 2, Tab = "other" }, ""));
    }

    [Fact]
    public void MemoryIsBoundedAndClearingRemovesAllPositions()
    {
        var memory = new FolderPositions();
        for (var i = 0; i < 200; i++) memory.Remember(First with { Slot = i }, Mark);
        Assert.Equal(FolderPositions.Capacity, memory.Count);
        Assert.Null(memory.Take(Return, ""));
        memory.Clear();
        Assert.Equal(0, memory.Count);
        memory.Remember(First, Mark with { Selection = new SelectionMark[FolderPosition.MaxSelected + 1] });
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public async Task FileVersionCheckRejectsSameNameAndLengthWhenListingIsStale()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "one");
            SelectionMark[] marks = [SelectionMark.Of(new FileEntry { Path = path, Size = 3 })];
            var position = new FolderPosition("", null, marks, path) { Versions = PositionVersions.CaptureAsync(marks) };
            Assert.True(await PositionVersions.UnchangedAsync(position, default));
            File.WriteAllText(path, "two");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));
            Assert.False(await PositionVersions.UnchangedAsync(position, default));
            File.Delete(path);
            Assert.False(await PositionVersions.UnchangedAsync(position, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task OnlyUpRevealsAChildAndBackReturnsToTheSameHistorySlot()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        await workspace.InitializeAsync();
        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");
        var desktop = Assert.IsType<FolderVisit>(workspace.Primary.Visit);
        Assert.Null(desktop.FromChild);
        await workspace.GoUpAsync();
        var parent = Assert.IsType<FolderVisit>(workspace.Primary.Visit);
        Assert.Equal(desktop.Path, parent.FromChild);
        var saved = Assert.IsType<FolderPosition>(new FolderPositions().Take(parent, ""));
        var resolved = saved.Resolve([(25, new FileEntry { Path = desktop.Path, IsDir = true })], parent.FromChild);
        Assert.Equal((IndexRanges.Of((25, 1)), 25, 25), resolved);
        await workspace.GoBackAsync();
        Assert.Equal(desktop with { Mode = HistoryMode.None }, workspace.Primary.Visit);
        await workspace.GoForwardAsync();
        Assert.Equal(parent with { Mode = HistoryMode.None, FromChild = null }, workspace.Primary.Visit);
    }
}
