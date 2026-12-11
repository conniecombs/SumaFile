using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>What "Unpack folder here" says: in the menu, in the question about names that collide, and afterwards.</summary>
public class UnpackTextTests
{
    private static string[] Albums(params int[] numbers) => [.. numbers.Select(number => $@"D:\Music\Album {number}")];

    [Theory]
    [InlineData(1, "Unpack folder here")]
    [InlineData(5, "Unpack 5 folders here")]
    public void TheMenuNamesHowManyFolders(int folders, string label)
    {
        Assert.Equal(label, UnpackText.MenuLabel(folders));
    }

    [Theory]
    [InlineData(1, "Unpack folder")]
    [InlineData(5, "Unpack 5 folders")]
    public void TheTitleOfTheQuestionAndOfTheUndoStep(int folders, string title)
    {
        Assert.Equal(title, UnpackText.Title(folders));
    }

    [Fact]
    public void TheQuestionForOneItem()
    {
        Assert.Equal(
            "1 item has a name that is already taken: cover.jpg (in Album 1).",
            UnpackText.Question(new UnpackCollisions(1, "cover.jpg", ["Album 1"])));
    }

    [Theory]
    [InlineData(2, "Album 1 and Album 2")]
    [InlineData(3, "Album 1, Album 2 and Album 3")]
    [InlineData(5, "Album 1, Album 2 and 3 more folders")]
    public void TheQuestionNamesUpToThreeFolders(int folders, string named)
    {
        var holders = Enumerable.Range(1, folders).Select(number => $"Album {number}").ToArray();

        Assert.Equal(
            $"12 items have names that are already taken, for example cover.jpg (in {named}).",
            UnpackText.Question(new UnpackCollisions(12, "cover.jpg", holders)));
    }

    [Fact]
    public void TheQuestionSaysHowManyOfTheItemsAreHidden()
    {
        Assert.Equal(
            "12 items have names that are already taken (3 of them hidden), for example cover.jpg (in Album 1 and Album 2).",
            UnpackText.Question(new UnpackCollisions(12, "cover.jpg", ["Album 1", "Album 2"], 3)));
        Assert.Equal(
            "2 items have names that are already taken (both hidden), for example desktop.ini (hidden, in Album 1 and Album 2).",
            UnpackText.Question(new UnpackCollisions(2, "desktop.ini", ["Album 1", "Album 2"], 2, true)));
        Assert.Equal(
            "5 items have names that are already taken (all hidden), for example desktop.ini (hidden, in Album 1, Album 2 and Album 3).",
            UnpackText.Question(new UnpackCollisions(5, "desktop.ini", ["Album 1", "Album 2", "Album 3"], 5, true)));
        Assert.Equal(
            "1 hidden item has a name that is already taken: desktop.ini (in Album 1).",
            UnpackText.Question(new UnpackCollisions(1, "desktop.ini", ["Album 1"], 1, true)));
    }

    [Fact]
    public void TheThreeAnswers()
    {
        Assert.Equal("Put the folder's name in front", UnpackText.OptionLabel(UnpackCollisionAnswer.FolderNameInFront));
        Assert.Equal("Keep both, numbered", UnpackText.OptionLabel(UnpackCollisionAnswer.KeepBothNumbered));
        Assert.Equal("Leave them in their folders", UnpackText.OptionLabel(UnpackCollisionAnswer.LeaveInFolders));
    }

    /// <summary>Each answer shows what the example of the question would be called.</summary>
    [Fact]
    public void AnAnswerShowsWhatTheExampleWouldBeCalled()
    {
        var collisions = new UnpackCollisions(3, "cover.jpg", ["Album 1", "Album 2"]);

        Assert.Equal("Album 1 - cover.jpg", UnpackText.OptionExample(UnpackCollisionAnswer.FolderNameInFront, collisions));
        Assert.Equal("cover (1).jpg", UnpackText.OptionExample(UnpackCollisionAnswer.KeepBothNumbered, collisions));
        Assert.Equal("", UnpackText.OptionExample(UnpackCollisionAnswer.LeaveInFolders, collisions));
    }

    /// <summary>A screen reader reads an answer as one name: its words, and the example when there is one.</summary>
    [Fact]
    public void AnAnswerIsReadAsItsWordsAndItsExample()
    {
        var collisions = new UnpackCollisions(3, "cover.jpg", ["Album 1"]);

        Assert.Equal(
            "Put the folder's name in front, for example Album 1 - cover.jpg",
            UnpackText.OptionSpoken(UnpackCollisionAnswer.FolderNameInFront, collisions));
        Assert.Equal("Leave them in their folders", UnpackText.OptionSpoken(UnpackCollisionAnswer.LeaveInFolders, collisions));
    }

    [Fact]
    public void NothingIsSaidWhenEverythingWasUnpacked()
    {
        Assert.Null(UnpackText.Result(new UnpackOutcome(5, [], 40, 0, 0, false)));
        Assert.Null(UnpackText.Result(new UnpackOutcome(1, [], 3, 0, 0, false)));
        // Stopped after the last item: nothing was left undone.
        Assert.Null(UnpackText.Result(new UnpackOutcome(2, [], 6, 0, 0, true)));
    }

    /// <summary>The question was cancelled, or the move stopped before its first item: nothing changed.</summary>
    [Fact]
    public void NothingIsSaidWhenTheUnpackWasStoppedBeforeItDidAnything()
    {
        Assert.Null(UnpackText.Result(new UnpackOutcome(3, Albums(1, 2, 3), 0, 0, 0, true)));
    }

    /// <summary>A move stopped half-way has unpacked some of the items: that is said, though no folder was emptied.</summary>
    [Fact]
    public void AStopAfterSomeItemsIsSaid()
    {
        Assert.Equal(
            "500 items were unpacked. The unpack was stopped. Both folders are still there: Album 1, Album 2.",
            UnpackText.Result(new UnpackOutcome(2, Albums(1, 2), 500, 0, 0, true)));
    }

    [Fact]
    public void TheResultSaysWhatStayedAndWhy()
    {
        var text = UnpackText.Result(new UnpackOutcome(5, Albums(2, 4, 5), 97, 4, 1, true));

        Assert.Equal(
            "97 items were unpacked. 4 items were left in their folders because their names are taken. "
            + "1 item could not be moved. The unpack was stopped. 3 of 5 folders are still there: Album 2, Album 4, Album 5.",
            text);
    }

    [Fact]
    public void TheResultForOneItemOfEachKind()
    {
        Assert.Equal(
            "1 item was unpacked. 1 item was left in its folder because its name is taken. 1 of 4 folders is still there: Album 2.",
            UnpackText.Result(new UnpackOutcome(4, Albums(2), 1, 1, 0, false)));
        Assert.Equal(
            "2 items could not be moved. Both folders are still there: Album 1, Album 2.",
            UnpackText.Result(new UnpackOutcome(2, Albums(1, 2), 0, 0, 2, false)));
    }

    /// <summary>One folder is not named again; it was clicked a moment ago. Nor is it said to be "not unpacked".</summary>
    [Fact]
    public void TheResultForASingleFolder()
    {
        Assert.Equal(
            "99 items were unpacked. 1 item was left in the folder because its name is taken. The folder is still there.",
            UnpackText.Result(new UnpackOutcome(1, Albums(1), 99, 1, 0, false)));
        Assert.Equal(
            "2 items were left in the folder because their names are taken. The folder is still there.",
            UnpackText.Result(new UnpackOutcome(1, Albums(1), 0, 2, 0, false)));
    }

    /// <summary>
    /// Every item moved and still a folder stayed: something was put into it meanwhile, or the system did not let
    /// it be removed. That is what is said.
    /// </summary>
    [Fact]
    public void AFolderThatStayedForNoReasonOfTheUnpackCouldNotBeRemoved()
    {
        Assert.Equal(
            "3 items were unpacked. The folder could not be removed.",
            UnpackText.Result(new UnpackOutcome(1, Albums(1), 3, 0, 0, false)));
        Assert.Equal(
            "5 items were unpacked. 1 of 6 folders could not be removed: Album 1.",
            UnpackText.Result(new UnpackOutcome(6, Albums(1), 5, 0, 0, false)));
    }

    /// <summary>Why an item could not be moved is said, with its name: the service's own words.</summary>
    [Fact]
    public void TheReasonAnItemCouldNotBeMovedIsSaid()
    {
        Assert.Equal(
            "2 items were unpacked. stuck.mp3 could not be moved: in use. 1 of 2 folders is still there: Album 1.",
            UnpackText.Result(new UnpackOutcome(2, Albums(1), 2, 0, 1, false, "stuck.mp3", "in use")));
        Assert.Equal(
            "1 item was unpacked. 2 items could not be moved, among them stuck.mp3: in use. 1 of 2 folders is still there: Album 1.",
            UnpackText.Result(new UnpackOutcome(2, Albums(1), 1, 0, 2, false, "stuck.mp3", "in use.")));
        // The file service stopped answering: no item is to blame.
        Assert.Equal(
            "3 items could not be moved: the file service stopped. The folder is still there.",
            UnpackText.Result(new UnpackOutcome(1, Albums(1), 0, 0, 3, false, null, "the file service stopped")));
    }

    [Fact]
    public void MoreThanThreeFoldersThatStayAreCounted()
    {
        Assert.Equal(
            "1 item was unpacked. 5 items could not be moved. 5 of 6 folders are still there: Album 1, Album 2, Album 3 and 2 more.",
            UnpackText.Result(new UnpackOutcome(6, Albums(1, 2, 3, 4, 5), 1, 0, 5, false)));
        Assert.Equal(
            "4 items could not be moved. All 4 folders are still there: Album 1, Album 2, Album 3 and 1 more.",
            UnpackText.Result(new UnpackOutcome(4, Albums(1, 2, 3, 4), 0, 0, 4, false)));
    }

    [Fact]
    public void FoldersInDifferentPlacesAreRefusedInWords()
    {
        Assert.Equal("Only folders that are in the same folder can be unpacked together.", UnpackText.NotInOnePlace);
    }
}
