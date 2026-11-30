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

    [Fact]
    public void NothingIsSaidWhenEverythingWasUnpacked()
    {
        Assert.Null(UnpackText.Result(new UnpackOutcome(5, [], 0, 0, false)));
        Assert.Null(UnpackText.Result(new UnpackOutcome(1, [], 0, 0, false)));
    }

    /// <summary>The question was cancelled, or the move before it moved anything: nothing changed, nothing to say.</summary>
    [Fact]
    public void NothingIsSaidWhenTheUnpackWasStoppedBeforeItDidAnything()
    {
        Assert.Null(UnpackText.Result(new UnpackOutcome(3, Albums(1, 2, 3), 0, 0, true)));
    }

    [Fact]
    public void TheResultSaysWhatStayedAndWhy()
    {
        var text = UnpackText.Result(new UnpackOutcome(5, Albums(2, 4, 5), 4, 1, true));

        Assert.Equal(
            "2 of 5 folders were unpacked. 4 items were left in their folders because their names are taken. "
            + "1 item could not be moved. The unpack was stopped. Still there: Album 2, Album 4, Album 5.",
            text);
    }

    [Fact]
    public void TheResultForOneItemOfEachKind()
    {
        Assert.Equal(
            "3 of 4 folders were unpacked. 1 item was left in its folder because its name is taken. Still there: Album 2.",
            UnpackText.Result(new UnpackOutcome(4, Albums(2), 1, 0, false)));
        Assert.Equal(
            "0 of 2 folders were unpacked. 2 items could not be moved. Still there: Album 1, Album 2.",
            UnpackText.Result(new UnpackOutcome(2, Albums(1, 2), 0, 2, false)));
    }

    [Fact]
    public void TheResultForASingleFolderDoesNotNameItAgain()
    {
        Assert.Equal(
            "The folder was not unpacked. 1 item could not be moved.",
            UnpackText.Result(new UnpackOutcome(1, Albums(1), 0, 1, false)));
    }

    [Fact]
    public void MoreThanThreeFoldersThatStayAreCounted()
    {
        Assert.Equal(
            "1 of 6 folders were unpacked. 5 items could not be moved. Still there: Album 1, Album 2, Album 3 and 2 more.",
            UnpackText.Result(new UnpackOutcome(6, Albums(1, 2, 3, 4, 5), 0, 5, false)));
    }
}
