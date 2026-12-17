using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

/// <summary>The Create link dialog: its rules per kind, why Create is off, and what target it sends.</summary>
public class LinkDialogRulesTests
{
    private static readonly Dictionary<string, TargetKind> Disk = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"C:\Data"] = TargetKind.Folder,
        [@"C:\Data\a.txt"] = TargetKind.File,
        [@"D:\b.txt"] = TargetKind.File,
        [@"E:\c.txt"] = TargetKind.File,
    };

    private static TargetKind KindOf(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ? TargetKind.Unknown
            : Disk.TryGetValue(path, out var kind) ? kind : TargetKind.Missing;

    private static DriveInfo? Drive(string path) => path.ToUpperInvariant()[..2] switch
    {
        "C:" or "D:" => new DriveInfo { Path = path[..3], FileSystem = "NTFS" },
        "E:" => new DriveInfo { Path = @"E:\", FileSystem = "exFAT" },
        _ => null,
    };

    private static LinkDialogCheck Check(string kind, string target, string name = "link", string folder = @"C:\Work", bool relative = false) =>
        LinkDialogRules.Check(new LinkDialogState(kind, target, name, folder, relative), KindOf, Drive);

    [Fact]
    public void Check_AJunctionToAFolderCanBeCreated()
    {
        var check = Check("junction", @"C:\Data");
        Assert.True(check.CanCreate);
        Assert.Null(check.WhyNot);
        Assert.Equal((@"C:\Data", @"C:\Work\link"), (check.TargetToSend, check.LinkPath));
    }

    [Fact]
    public void Check_AnEmptyTargetSaysToChooseOne()
    {
        Assert.Equal("Choose a target.", Check("symbolic", "  ").WhyNot);
        Assert.False(Check("symbolic", "").CanCreate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    [InlineData("a?")]
    [InlineData("ends with a dot.")]
    [InlineData("CON")]
    public void Check_ANameThatIsEmptyOrInvalidKeepsCreateOff(string name)
    {
        var check = Check("junction", @"C:\Data", name);
        Assert.False(check.CanCreate);
        Assert.NotNull(check.WhyNot);
    }

    [Fact]
    public void Check_AMissingTargetSaysSo()
    {
        Assert.Equal("The target does not exist.", Check("symbolic", @"C:\Gone").WhyNot);
    }

    [Fact]
    public void Check_AFolderTargetForAHardLinkIsRefused()
    {
        Assert.Equal("Hard links are for files.", Check("hard", @"C:\Data").WhyNot);
    }

    [Fact]
    public void Check_AHardLinkNeedsTheSameNtfsDrive()
    {
        Assert.Equal("Hard links need both names on the same drive.", Check("hard", @"D:\b.txt").WhyNot);
        Assert.Equal("Hard links need an NTFS drive.", Check("hard", @"E:\c.txt", folder: @"E:\Work").WhyNot);
        Assert.True(Check("hard", @"C:\Data\a.txt").CanCreate);
    }

    [Fact]
    public void Check_AFileTargetForAJunctionIsRefused()
    {
        Assert.Equal("Junctions are for folders.", Check("junction", @"C:\Data\a.txt").WhyNot);
    }

    [Fact]
    public void Check_ARelativeJunctionTargetIsRefused()
    {
        Assert.Equal("A junction needs the full path of its folder.", Check("junction", @"..\Data").WhyNot);
    }

    [Fact]
    public void Check_NoJunctionOnAShare()
    {
        Assert.Equal("A junction cannot be made on a network share.", Check("junction", @"C:\Data", folder: @"\\nas\share").WhyNot);
        Assert.Equal("Junctions point to folders on a local drive.", Check("junction", @"\\nas\share\Data").WhyNot);
    }

    [Fact]
    public void Check_ATargetOnAShareIsNotLookedAtAndIsLeftToTheFileService()
    {
        Assert.True(Check("symbolic", @"\\nas\share\a.txt").CanCreate);
    }

    [Fact]
    public void Check_SendsARelativeTargetForASymbolicLinkWhenAsked()
    {
        Assert.Equal(@"..\Data\a.txt", Check("symbolic", @"C:\Data\a.txt", folder: @"C:\Work", relative: true).TargetToSend);
        Assert.Equal(@"C:\Data\a.txt", Check("symbolic", @"C:\Data\a.txt", folder: @"C:\Work", relative: false).TargetToSend);
        // A junction is never relative.
        Assert.Equal(@"C:\Data", Check("junction", @"C:\Data", relative: true).TargetToSend);
    }

    [Fact]
    public void Check_GivesTheRulesOfTheKindChosen()
    {
        Assert.Contains("same file", Check("hard", @"C:\Data\a.txt").Rules, StringComparison.Ordinal);
        Assert.Contains("Developer Mode", Check("symbolic", @"C:\Data\a.txt").Rules, StringComparison.Ordinal);
        Assert.Contains("local drive", Check("junction", @"C:\Data").Rules, StringComparison.Ordinal);
    }

    [Fact]
    public void RelativeByDefault_IsTrueOnOneDriveOnly()
    {
        Assert.True(LinkDialogRules.RelativeByDefault(@"C:\Work", @"C:\Data\a.txt"));
        Assert.True(LinkDialogRules.RelativeByDefault(@"\\nas\share\Work", @"\\NAS\Share\Data"));
        Assert.False(LinkDialogRules.RelativeByDefault(@"C:\Work", @"D:\b.txt"));
        Assert.False(LinkDialogRules.RelativeByDefault(@"C:\Work", @"\\nas\share\Data"));
        Assert.False(LinkDialogRules.RelativeByDefault(@"C:\Work", "relative"));
    }

    [Theory]
    [InlineData(@"C:\Work\sub", @"C:\Work\data\a.txt", @"..\data\a.txt")]
    [InlineData(@"C:\Work", @"C:\Work\a.txt", "a.txt")]
    [InlineData(@"C:\Work\a\b", @"C:\Data", @"..\..\..\Data")]
    [InlineData(@"C:\work\SUB", @"C:\Work\sub\x", "x")]
    [InlineData(@"C:\Work", @"D:\Data", @"D:\Data")]
    public void RelativeTarget_WalksUpWithDotDot(string folder, string target, string relative)
    {
        Assert.Equal(relative, LinkDialogRules.RelativeTarget(folder, target));
    }
}
