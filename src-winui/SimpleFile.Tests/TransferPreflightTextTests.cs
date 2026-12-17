using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// What the dialog says before a transfer that has something in its way: too little room, files the
/// destination's file system cannot hold, a destination that takes no file. Nothing is asked when nothing
/// was found.
/// </summary>
public class TransferPreflightTextTests
{
    private const ulong Gib = 1024UL * 1024 * 1024;

    private static TransferFinding Finding(string kind, ulong count = 0, ulong bytes = 0, string detail = "", params string[] examples) =>
        new() { Kind = kind, Count = count, Bytes = bytes, Detail = detail, Examples = examples };

    [Fact]
    public void NothingFoundAsksNothing()
    {
        var clear = new TransferPreflight { Files = 3, Bytes = 2350, Complete = true, FreeBytes = 1_000_000 };

        Assert.False(TransferPreflightText.HasFindings(clear));
        Assert.Empty(TransferPreflightText.Lines(clear, @"E:\Backup"));
    }

    [Theory]
    [InlineData(false, "Before copying")]
    [InlineData(true, "Before moving")]
    public void TheTitleNamesTheOperation(bool move, string title)
    {
        Assert.Equal(title, TransferPreflightText.Title(move));
    }

    [Fact]
    public void TooLittleRoomSaysWhatIsNeededAndWhatIsFree()
    {
        var result = new TransferPreflight
        {
            Files = 1200, Bytes = 12 * Gib, NeededBytes = 12 * Gib, FreeBytes = 3 * Gib, Complete = true,
            Findings = [Finding("no_space", 1200, 12 * Gib)],
        };

        Assert.True(TransferPreflightText.HasFindings(result));
        Assert.Equal(
            [@"There is not enough free space on E:\: 12 GB is needed and 3 GB is free."],
            TransferPreflightText.Lines(result, @"E:\Backup\Photos"));
    }

    /// <summary>The walk ran out of time: more is needed than was counted, and the text says "at least".</summary>
    [Fact]
    public void AnUnfinishedCountSaysAtLeast()
    {
        var result = new TransferPreflight
        {
            NeededBytes = 12 * Gib, FreeBytes = 3 * Gib, Complete = false,
            Findings = [Finding("no_space", 1200, 12 * Gib)],
        };

        Assert.Equal(
            [@"There is not enough free space on E:\: at least 12 GB is needed and 3 GB is free."],
            TransferPreflightText.Lines(result, @"E:\Backup"));
    }

    /// <summary>
    /// Names already at the destination are not in what is needed, as Skip writes nothing for them. The line says
    /// what Replace or Keep both would add, so it is true whichever the user picks.
    /// </summary>
    [Fact]
    public void NamesAlreadyThereSayWhatReplacingOrKeepingBothAdds()
    {
        var many = new TransferPreflight
        {
            NeededBytes = 12 * Gib, TakenFiles = 40, TakenBytes = 2 * Gib, FreeBytes = 3 * Gib, Complete = true,
            Findings = [Finding("no_space", 1200, 12 * Gib)],
        };
        Assert.Equal(
            [@"There is not enough free space on E:\: 12 GB is needed and 3 GB is free. Replacing the 40 files already there, or keeping both, takes 2 GB more."],
            TransferPreflightText.Lines(many, @"E:\Backup"));

        var one = new TransferPreflight
        {
            NeededBytes = 12 * Gib, TakenFiles = 1, TakenBytes = 2 * Gib, FreeBytes = 3 * Gib, Complete = false,
            Findings = [Finding("no_space", 1200, 12 * Gib)],
        };
        Assert.Equal(
            [@"There is not enough free space on E:\: at least 12 GB is needed and 3 GB is free. Replacing the file already there, or keeping both, takes at least 2 GB more."],
            TransferPreflightText.Lines(one, @"E:\Backup"));
    }

    [Fact]
    public void FilesTooLargeForTheFileSystemAreNamed()
    {
        var one = new TransferPreflight
        {
            FileSystem = "FAT32", MaxFileBytes = 4 * Gib - 1,
            Findings = [Finding("too_large", 1, 5 * Gib, "", @"D:\Films\holiday.mkv")],
        };
        Assert.Equal(
            ["1 file is larger than 4 GB, the most a FAT32 drive can hold, and will not be copied: holiday.mkv."],
            TransferPreflightText.Lines(one, @"E:\"));

        var many = new TransferPreflight
        {
            FileSystem = "FAT32", MaxFileBytes = 4 * Gib - 1,
            Findings = [Finding("too_large", 5, 30 * Gib, "", @"D:\Films\a.mkv", @"D:\Films\b.mkv", @"D:\Films\c.mkv")],
        };
        Assert.Equal(
            ["5 files are larger than 4 GB, the most a FAT32 drive can hold, and will not be copied: a.mkv, b.mkv, c.mkv and 2 more."],
            TransferPreflightText.Lines(many, @"E:\"));
    }

    [Fact]
    public void AMoveSaysMoved()
    {
        var result = new TransferPreflight
        {
            FileSystem = "FAT32", MaxFileBytes = 4 * Gib - 1,
            Findings = [Finding("too_large", 1, 5 * Gib, "", @"D:\Films\holiday.mkv")],
        };

        Assert.Equal(
            ["1 file is larger than 4 GB, the most a FAT32 drive can hold, and will not be moved: holiday.mkv."],
            TransferPreflightText.Lines(result, @"E:\", move: true));
    }

    [Fact]
    public void ADestinationThatTakesNoFileSaysWhy()
    {
        var result = new TransferPreflight
        {
            Findings = [Finding("not_writable", detail: "Access is denied. (os error 5)")],
        };

        Assert.Equal(
            [@"SumaFile cannot write to E:\Backup: Access is denied. (os error 5)"],
            TransferPreflightText.Lines(result, @"E:\Backup"));
    }

    /// <summary>Several findings come in a fixed order: the destination first, then room, then single files.</summary>
    [Fact]
    public void SeveralFindingsEachGetALine()
    {
        var result = new TransferPreflight
        {
            FileSystem = "FAT32", MaxFileBytes = 4 * Gib - 1, NeededBytes = 9 * Gib, FreeBytes = Gib, Complete = true,
            Findings =
            [
                Finding("too_large", 1, 5 * Gib, "", @"D:\a.mkv"),
                Finding("no_space", 2, 9 * Gib),
                Finding("something_newer", 1),
            ],
        };

        var lines = TransferPreflightText.Lines(result, @"E:\");

        Assert.Equal(2, lines.Count);
        Assert.StartsWith("There is not enough free space", lines[0]);
        Assert.StartsWith("1 file is larger", lines[1]);
    }

    /// <summary>A share has no drive letter: the destination is named as it is.</summary>
    [Fact]
    public void AShareIsNamedByItsRoot()
    {
        var result = new TransferPreflight
        {
            NeededBytes = 2 * Gib, FreeBytes = Gib, Complete = true, Findings = [Finding("no_space", 1, 2 * Gib)],
        };

        Assert.Equal(
            [@"There is not enough free space on \\nas\media: 2 GB is needed and 1 GB is free."],
            TransferPreflightText.Lines(result, @"\\nas\media\films"));
    }
}
