using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class LinkPresentationTests
{
    [Theory]
    [InlineData("symbolic-file", "Symbolic link to a file")]
    [InlineData("symbolic-folder", "Symbolic link to a folder")]
    [InlineData("junction", "Junction")]
    [InlineData("mount-point", "Drive mounted here")]
    [InlineData(null, "")]
    [InlineData("hard", "")]
    public void KindLabel_NamesEachKind(string? kind, string label)
    {
        Assert.Equal(label, LinkPresentation.KindLabel(kind));
    }

    private static FileEntry Link(string kind, string state, string target, bool isDir = true) => new()
    {
        Name = "link",
        Path = @"C:\Work\link",
        IsDir = isDir,
        IsSymlink = true,
        SymlinkTarget = target,
        LinkKind = kind,
        LinkState = state,
    };

    [Fact]
    public void ColumnText_NamesEachKindAndABrokenLink()
    {
        Assert.Equal(@"Symbolic link to C:\Data\a.txt", LinkPresentation.ColumnText(Link("symbolic-file", "ok", @"C:\Data\a.txt", isDir: false)));
        Assert.Equal(@"Symbolic link to ..\Data", LinkPresentation.ColumnText(Link("symbolic-folder", "not-checked", @"..\Data")));
        Assert.Equal(@"Junction to C:\Data", LinkPresentation.ColumnText(Link("junction", "ok", @"\\?\C:\Data")));
        Assert.Equal(@"Broken link to C:\Gone", LinkPresentation.ColumnText(Link("junction", "broken", @"C:\Gone")));
        Assert.Equal("Drive mounted here", LinkPresentation.ColumnText(Link("mount-point", "not-checked", @"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\")));
        // A link from a service that does not say its kind still shows where it points.
        Assert.Equal(@"C:\Data", LinkPresentation.ColumnText(new FileEntry { IsSymlink = true, SymlinkTarget = @"C:\Data" }));
        Assert.Equal("", LinkPresentation.ColumnText(new FileEntry { Name = "plain.txt" }));
    }

    [Fact]
    public void ColumnText_KeepsTheRecycleBinsOriginalLocation()
    {
        var deleted = new FileEntry { Name = "a.txt", IsSymlink = false, SymlinkTarget = @"C:\Work\a.txt" };
        Assert.Equal(@"C:\Work\a.txt", LinkPresentation.ColumnText(deleted));
        Assert.Equal(@"C:\Work\a.txt", EntryPresentation.ColumnText(deleted, "symlink"));
    }

    [Fact]
    public void BadgeGlyph_IsNullForPlainEntries_AndDiffersWhenBroken()
    {
        Assert.Null(LinkPresentation.BadgeGlyph(new FileEntry { Name = "plain.txt" }));
        Assert.Null(LinkPresentation.BadgeGlyph(new FileEntry { Name = "a.txt", SymlinkTarget = @"C:\Work\a.txt" }));
        var ok = LinkPresentation.BadgeGlyph(Link("junction", "ok", @"C:\Data"));
        var unchecked_ = LinkPresentation.BadgeGlyph(Link("symbolic-folder", "not-checked", @"\\nas\share"));
        var broken = LinkPresentation.BadgeGlyph(Link("junction", "broken", @"C:\Gone"));
        Assert.NotNull(ok);
        Assert.Equal(ok, unchecked_);
        Assert.NotNull(broken);
        Assert.NotEqual(ok, broken);
        Assert.Equal(ok, LinkPresentation.BadgeGlyph(new FileEntry { IsSymlink = true, SymlinkTarget = @"C:\Data" }));
    }

    [Theory]
    [InlineData(@"C:\a\link", @"..\data", @"C:\data")]
    [InlineData(@"C:\a\link", "data", @"C:\a\data")]
    [InlineData(@"C:\a\link", @".\b\..\data", @"C:\a\data")]
    [InlineData(@"C:\a\b\link", @"..\..\..\data", @"C:\data")]
    [InlineData(@"C:\a\link", @"D:\elsewhere", @"D:\elsewhere")]
    [InlineData(@"C:\a\link", @"\\?\C:\x", @"C:\x")]
    [InlineData(@"C:\a\link", @"\??\C:\x", @"C:\x")]
    [InlineData(@"C:\a\link", @"\\?\UNC\srv\s\x", @"\\srv\s\x")]
    [InlineData(@"\\srv\share\a\link", @"..\data", @"\\srv\share\data")]
    [InlineData(@"\\srv\share\link", @"..\..\data", @"\\srv\share\data")]
    public void ResolveTarget_ReadsARelativeTargetFromTheLinkFolder(string link, string target, string resolved)
    {
        Assert.Equal(resolved, LinkPresentation.ResolveTarget(link, target));
    }

    [Fact]
    public void ColumnLayout_CallsTheSymlinkColumnLink()
    {
        Assert.Equal("Link", new ColumnLayout().Find("symlink")!.Label);
    }

    [Fact]
    public void GoToTarget_OpensAFolderLinksTarget()
    {
        Assert.Equal(new GoToTargetPlan(@"C:\Data", null, null), LinkPresentation.GoToTarget(@"C:\Work\link", "junction", "ok", @"\\?\C:\Data"));
        Assert.Equal(new GoToTargetPlan(@"\\nas\share\Data", null, null), LinkPresentation.GoToTarget(@"C:\Work\link", "symbolic-folder", "not-checked", @"\\nas\share\Data"));
    }

    [Fact]
    public void GoToTarget_OpensAFileLinksFolderAndSelectsIt()
    {
        Assert.Equal(
            new GoToTargetPlan(@"C:\Data", @"C:\Data\a.txt", null),
            LinkPresentation.GoToTarget(@"C:\Work\a.txt", "symbolic-file", "ok", @"C:\Data\a.txt"));
    }

    [Fact]
    public void GoToTarget_ResolvesARelativeTargetFromTheLinkFolder()
    {
        Assert.Equal(
            new GoToTargetPlan(@"C:\Work\Data", null, null),
            LinkPresentation.GoToTarget(@"C:\Work\sub\link", "symbolic-folder", "ok", @"..\Data"));
        Assert.Equal(
            new GoToTargetPlan(@"C:\Work\sub", @"C:\Work\sub\b.txt", null),
            LinkPresentation.GoToTarget(@"C:\Work\sub\a.txt", "symbolic-file", "ok", "b.txt"));
    }

    [Fact]
    public void GoToTarget_AFileLinkAtADriveRootOpensTheRoot()
    {
        Assert.Equal(new GoToTargetPlan(@"C:\", @"C:\a.txt", null), LinkPresentation.GoToTarget(@"D:\link.txt", "symbolic-file", "ok", @"C:\a.txt"));
        // A share's root is written without its last backslash, as the app writes it everywhere.
        Assert.Equal(new GoToTargetPlan(@"\\nas\share", @"\\nas\share\a.txt", null), LinkPresentation.GoToTarget(@"D:\link.txt", "symbolic-file", "not-checked", @"\\nas\share\a.txt"));
    }

    [Fact]
    public void GoToTarget_ALinkInANetworkFolderDoesNotFollowALocalPath()
    {
        var plan = LinkPresentation.GoToTarget(@"Z:\Shared\link", "junction", "not-checked", @"C:\Data", linkInNetworkFolder: true);
        Assert.Null(plan.FolderToOpen);
        Assert.Equal("This link points to a folder on the server's own drive, which this PC cannot open.", plan.Problem);
        Assert.NotNull(LinkPresentation.GoToTarget(@"\\nas\share\link", "junction", "not-checked", @"C:\Data").Problem);
        // A link in a network folder to another share is followed.
        Assert.Equal(@"\\nas\other", LinkPresentation.GoToTarget(@"\\nas\share\link", "symbolic-folder", "not-checked", @"\\nas\other").FolderToOpen);
    }

    [Fact]
    public void GoToTarget_SaysWhenTheTargetIsMissing()
    {
        Assert.Equal(
            new GoToTargetPlan(null, null, @"The link's target is missing: C:\Gone"),
            LinkPresentation.GoToTarget(@"C:\Work\link", "junction", "broken", @"\??\C:\Gone"));
        Assert.NotNull(LinkPresentation.GoToTarget(@"C:\Work\drive", "mount-point", "not-checked", @"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\").Problem);
        Assert.NotNull(LinkPresentation.GoToTarget(@"C:\Work\a.txt", null, null, null).Problem);
    }
}
