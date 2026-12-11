using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// "Unpack folder here" for several folders: which names collide, and what every item is called for each answer
/// to the question about them. Nothing here touches a disk.
/// </summary>
public class UnpackPlannerTests
{
    private const string Parent = @"D:\Music";

    private static readonly string[] Beside = ["Album 1", "Album 2", "Album 3", "notes.txt"];

    private static UnpackFolderListing F(string name, params string[] items) => new(Parent + @"\" + name, items);

    private static string In(string folder, string name) => Parent + @"\" + folder + @"\" + name;

    private static string Up(string name) => Parent + @"\" + name;

    private static UnpackMove M(string folder, string name, string becomes) => new(In(folder, name), Up(becomes));

    // Records with a list inside compare by reference: compare what they hold.
    private static readonly IEqualityComparer<UnpackCollisions?> Same = EqualityComparer<UnpackCollisions?>.Create(
        (a, b) => a is not null && b is not null && a.ItemCount == b.ItemCount && a.ExampleName == b.ExampleName
            && a.ExampleFolders.SequenceEqual(b.ExampleFolders));

    [Fact]
    public void WithoutCollisionsEverythingKeepsItsName()
    {
        UnpackFolderListing[] folders = [F("Album 1", "a.mp3"), F("Album 2", "b.mp3")];

        Assert.Null(UnpackPlanner.Collisions(folders, Beside));
        foreach (var answer in Enum.GetValues<UnpackCollisionAnswer>())
        {
            var plan = UnpackPlanner.Plan(Parent, folders, Beside, answer);
            Assert.Equal([M("Album 1", "a.mp3", "a.mp3"), M("Album 2", "b.mp3", "b.mp3")], plan.Moves);
            Assert.Empty(plan.Left);
        }
    }

    [Fact]
    public void TheSameNameInTwoFoldersCollides_WhateverItsCase()
    {
        var found = UnpackPlanner.Collisions(
            [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg"), F("Album 3", "Cover.JPG")], Beside);

        Assert.Equal(new UnpackCollisions(3, "cover.jpg", ["Album 1", "Album 2", "Album 3"]), found, Same);
    }

    [Fact]
    public void ANameAlreadyBesideTheFoldersCollides()
    {
        var found = UnpackPlanner.Collisions([F("Album 1", "NOTES.txt")], Beside);

        Assert.Equal(new UnpackCollisions(1, "NOTES.txt", ["Album 1"]), found, Same);
    }

    /// <summary>The folder is removed only after it is emptied: while its items move, its name is taken.</summary>
    [Fact]
    public void TheNameOfASelectedFolderCollides()
    {
        var found = UnpackPlanner.Collisions([F("Album 1", "Album 1"), F("Album 2", "album 3", "x.txt")], Beside);

        Assert.Equal(2, found!.ItemCount);
    }

    [Fact]
    public void FolderNameInFront_RenamesEveryItemOfACollisionAndNothingElse()
    {
        var plan = UnpackPlanner.Plan(
            Parent,
            [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg", "notes.txt"), F("Album 3", "Cover.JPG")],
            Beside,
            UnpackCollisionAnswer.FolderNameInFront);

        Assert.Equal(
            [
                M("Album 1", "a.mp3", "a.mp3"),
                M("Album 1", "cover.jpg", "Album 1 - cover.jpg"),
                M("Album 2", "cover.jpg", "Album 2 - cover.jpg"),
                M("Album 2", "notes.txt", "Album 2 - notes.txt"),
                M("Album 3", "Cover.JPG", "Album 3 - Cover.JPG"),
            ],
            plan.Moves);
        Assert.Empty(plan.Left);
    }

    [Fact]
    public void FolderNameInFront_NumbersANameThatIsTakenEvenSo()
    {
        // "Album 2 - cover.jpg" is a real file in Album 1, collides with nothing and keeps its name.
        var plan = UnpackPlanner.Plan(
            Parent,
            [F("Album 1", "cover.jpg", "Album 2 - cover.jpg"), F("Album 2", "cover.jpg")],
            Beside,
            UnpackCollisionAnswer.FolderNameInFront);

        Assert.Contains(M("Album 1", "Album 2 - cover.jpg", "Album 2 - cover.jpg"), plan.Moves);
        Assert.Contains(M("Album 1", "cover.jpg", "Album 1 - cover.jpg"), plan.Moves);
        Assert.Contains(M("Album 2", "cover.jpg", "Album 2 - cover (1).jpg"), plan.Moves);
    }

    [Theory]
    [InlineData(245, "prefixed")] // "Album 1 - " is 10 long: 255 fits
    [InlineData(246, "numbered")] // 256 does not; the plain name with a number (250) does
    [InlineData(253, "left")] // neither fits
    public void FolderNameInFront_ANameTooLongIsNumberedOrLeft(int length, string expected)
    {
        var stem = new string('n', length - 4);
        var name = stem + ".jpg";

        var plan = UnpackPlanner.Plan(
            Parent, [F("Album 1", name), F("Album 2", name)], Beside, UnpackCollisionAnswer.FolderNameInFront);

        var first = plan.Moves.FirstOrDefault(move => move.Source == In("Album 1", name));
        switch (expected)
        {
            case "prefixed":
                Assert.Equal(Up("Album 1 - " + name), first!.Destination);
                break;
            case "numbered":
                Assert.Equal(Up(stem + " (1).jpg"), first!.Destination);
                break;
            default:
                Assert.Null(first);
                Assert.Equal([In("Album 1", name), In("Album 2", name)], plan.Left);
                break;
        }

        Assert.All(
            plan.Moves,
            move => Assert.True(PathRules.Basename(move.Destination).Length <= UnpackPlanner.LongestName));
    }

    [Fact]
    public void KeepBothNumbered_TheFirstFolderKeepsThePlainName()
    {
        var plan = UnpackPlanner.Plan(
            Parent,
            [F("Album 1", "cover.jpg"), F("Album 2", "cover.jpg", "notes.txt"), F("Album 3", "Cover.JPG")],
            Beside,
            UnpackCollisionAnswer.KeepBothNumbered);

        Assert.Equal(
            [
                M("Album 1", "cover.jpg", "cover.jpg"),
                M("Album 2", "cover.jpg", "cover (1).jpg"),
                M("Album 2", "notes.txt", "notes (1).txt"),
                M("Album 3", "Cover.JPG", "Cover (2).JPG"),
            ],
            plan.Moves);
        Assert.Empty(plan.Left);
    }

    /// <summary>A number is never given that another item brings with it as its own name.</summary>
    [Fact]
    public void KeepBothNumbered_NeverTakesANameAnotherItemKeeps()
    {
        var plan = UnpackPlanner.Plan(
            Parent,
            [F("Album 1", "x (1).txt"), F("Album 2", "x.txt"), F("Album 3", "x.txt")],
            Beside,
            UnpackCollisionAnswer.KeepBothNumbered);

        Assert.Equal(
            [M("Album 1", "x (1).txt", "x (1).txt"), M("Album 2", "x.txt", "x.txt"), M("Album 3", "x.txt", "x (2).txt")],
            plan.Moves);
    }

    [Fact]
    public void LeaveInFolders_MovesNothingOfACollision()
    {
        var plan = UnpackPlanner.Plan(
            Parent,
            [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg")],
            Beside,
            UnpackCollisionAnswer.LeaveInFolders);

        Assert.Equal([M("Album 1", "a.mp3", "a.mp3")], plan.Moves);
        Assert.Equal([In("Album 1", "cover.jpg"), In("Album 2", "cover.jpg")], plan.Left);
    }

    [Theory]
    [InlineData(UnpackCollisionAnswer.FolderNameInFront, "Album - Album")]
    [InlineData(UnpackCollisionAnswer.KeepBothNumbered, "Album (1)")]
    public void AnItemNamedLikeItsOwnFolderIsACollision(UnpackCollisionAnswer answer, string becomes)
    {
        var folder = new UnpackFolderListing(Up("Album"), ["Album", "x.txt"]);

        var plan = UnpackPlanner.Plan(Parent, [folder], ["Album"], answer);

        Assert.Equal([new UnpackMove(In("Album", "Album"), Up(becomes)), M("Album", "x.txt", "x.txt")], plan.Moves);
    }

    /// <summary>
    /// Album folders often hold hidden files of the same name (desktop.ini, Folder.jpg). They collide like any
    /// other, and are counted apart; the example is one the user can see, when there is one.
    /// </summary>
    [Fact]
    public void AVisibleNameIsTheExampleBeforeAHiddenOne()
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "desktop.ini" };
        UnpackFolderListing[] folders =
        [
            new(Parent + @"\Album 1", ["desktop.ini", "cover.jpg"], hidden),
            new(Parent + @"\Album 2", ["desktop.ini", "cover.jpg"], hidden),
        ];

        var found = UnpackPlanner.Collisions(folders, Beside)!;

        Assert.Equal(4, found.ItemCount);
        Assert.Equal(2, found.HiddenCount);
        Assert.Equal("cover.jpg", found.ExampleName);
        Assert.False(found.ExampleHidden);
    }

    [Fact]
    public void WhenOnlyHiddenNamesCollideTheExampleSaysSo()
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "desktop.ini" };
        UnpackFolderListing[] folders =
        [
            new(Parent + @"\Album 1", ["desktop.ini", "a.mp3"], hidden),
            new(Parent + @"\Album 2", ["desktop.ini", "b.mp3"], hidden),
        ];

        var found = UnpackPlanner.Collisions(folders, Beside)!;

        Assert.Equal(2, found.ItemCount);
        Assert.Equal(2, found.HiddenCount);
        Assert.Equal("desktop.ini", found.ExampleName);
        Assert.True(found.ExampleHidden);
        Assert.Equal(["Album 1", "Album 2"], found.ExampleFolders);
    }

    [Fact]
    public void AnEmptyFolderHasNothingToMove()
    {
        Assert.Null(UnpackPlanner.Collisions([F("Album 1")], Beside));

        var plan = UnpackPlanner.Plan(Parent, [F("Album 1")], Beside, UnpackCollisionAnswer.FolderNameInFront);

        Assert.Empty(plan.Moves);
        Assert.Empty(plan.Left);
    }
}
