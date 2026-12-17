using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class TransferFailureTextTests
{
    [Theory]
    [InlineData("error", "Could not send the existing file to the Recycle Bin", BinSummary)]
    [InlineData("access_denied", null, "Can't write to report.txt. Access was denied.")]
    [InlineData(null, "Access to the path is DENIED", "Can't write to report.txt. Access was denied.")]
    [InlineData(null, "Permission error", "Can't write to report.txt. Access was denied.")]
    [InlineData("disk_full", null, "The destination drive is full.")]
    [InlineData(null, "There is not enough space on the disk. No space left", "The destination drive is full.")]
    [InlineData("not_found", null, "report.txt no longer exists.")]
    [InlineData(null, "Could not find file: Not Found", "report.txt no longer exists.")]
    [InlineData(null, "Connection reset by peer", "Lost the connection to the server.")]
    [InlineData(null, "operation timed out", "Lost the connection to the server.")]
    [InlineData(null, "No such host is known", "Lost the connection to the server.")]
    [InlineData(null, "getaddrinfo: host not found", "Lost the connection to the server.")]
    [InlineData(null, "The ghost file vanished", "Couldn't finish report.txt.")]
    [InlineData("cancelled", null, "The transfer was cancelled.")]
    [InlineData(null, "Operation was canceled", "The transfer was cancelled.")]
    [InlineData("weird", "boom", "Couldn't finish report.txt.")]
    public void Describe_MapsKnownFailures(string? kind, string? raw, string expected)
    {
        var (summary, _) = TransferFailureText.Describe(kind, raw, @"C:\Docs\report.txt");

        Assert.Equal(expected, summary);
    }

    private const string BinSummary =
        "Replacement stopped: the Recycle Bin did not take the old file, so it was kept. To replace it without the bin, turn off \"Send files that are replaced to the Recycle Bin\" (this task's Options in the Transfers window, or Settings > Transfers), then retry.";

    private const string UnrecordedSummary = "Replacement stopped because the old file could not be kept recoverable.";

    // A file the bin does not take (one larger than the bin holds, say) is not replaced; the summary says how to
    // replace it without the bin, with the setting named as the UI shows it.
    [Fact]
    public void ABinRefusalSaysHowToReplaceWithoutTheBin()
    {
        var summary = TransferFailureText.Describe(
            "error",
            @"Could not send the existing file to the Recycle Bin [C:\VMs\disk.vhdx]: windows error: the item is too large for the Recycle Bin",
            @"C:\VMs\disk.vhdx").Summary;
        Assert.StartsWith("Replacement stopped", summary);
        Assert.Contains(TransferFailureText.RecycleReplacedSetting, summary);
        Assert.Contains("Settings > Transfers", summary);
        Assert.Contains("this task's Options", summary);
        // A Replace that could not record where the old file goes is no matter of the setting.
        Assert.Equal(
            UnrecordedSummary,
            TransferFailureText.Describe("error", @"Could not record the recoverable replacement [C:\Docs\report.txt]: in use; the existing file was left as it was", @"C:\Docs\report.txt").Summary);
    }

    // A copy keeps its source whatever happens to it, so only a move says that the original was kept.
    [Theory]
    [InlineData(@"Copy the alternate data streams of [C:\Docs\report.txt]: Failed to copy data streams (Zone.Identifier: The process cannot access the file. (os error 32))", true, "The original was kept because its Windows file metadata could not be preserved.")]
    [InlineData(@"Verify the alternate data streams of [C:\Docs\report.txt]: Data streams read back from the destination differ from the source (Zone.Identifier)", false, "Its Windows file metadata could not be preserved.")]
    [InlineData(@"The destination would store an encrypted file as plaintext. Choose an encrypted destination. Source retained [C:\Docs\report.txt]", false, "Choose a destination that supports encryption.")]
    [InlineData(@"The destination would store an encrypted file as plaintext. Choose an encrypted destination. Source retained [C:\Docs\report.txt]", true, "The original was kept. Choose a destination that supports encryption.")]
    [InlineData("The existing destination is unencrypted; source retained", true, "The original was kept. Choose a destination that supports encryption.")]
    [InlineData(@"The destination cannot preserve the folder's encryption. Choose an encrypted destination. Source retained [C:\Docs]", true, "The original was kept. Choose a destination that supports encryption.")]
    [InlineData("Copied but failed to delete source: x", true, "The original was kept. Check the destination before retrying.")]
    [InlineData("Copied but failed to delete source: x", false, "Couldn't finish report.txt.")]
    public void Describe_SaysTheOriginalWasKeptOnlyForAMove(string raw, bool move, string expected)
    {
        Assert.Equal(expected, TransferFailureText.Describe("error", raw, @"C:\Docs\report.txt", move).Summary);
    }

    // The file service refuses a folder into one of its own subfolders as an error, not a name conflict.
    [Theory]
    [InlineData(false, "A folder can't be copied into itself.")]
    [InlineData(true, "A folder can't be moved into itself.")]
    public void Describe_SaysAFolderCannotGoIntoItself(bool move, string expected)
    {
        const string raw = "Cannot copy or move a directory into itself or one of its subdirectories";
        Assert.Equal(expected, TransferFailureText.Describe("error", raw, @"C:\Docs", move).Summary);
    }

    // A full drive is said as such, whichever step it stopped.
    [Theory]
    [InlineData(@"Copy the alternate data streams of [C:\Docs\report.txt]: Failed to copy data streams (notes: There is not enough space on the disk. (os error 112))")]
    [InlineData(@"Could not record the recoverable replacement [C:\Docs\report.txt]: There is not enough space on the disk. (os error 112)")]
    [InlineData(@"Write destination [C:\Docs\report.txt]: The disk is full. (os error 39)")]
    public void Describe_PutsAFullDriveFirst(string raw)
    {
        Assert.Equal("The destination drive is full.", TransferFailureText.Describe("error", raw, @"C:\Docs\report.txt", true).Summary);
    }

    [Fact]
    public void Describe_NamesTheWayForwardWhenTheBinStopsAReplace()
    {
        Assert.Equal(
            "Replacement stopped because the existing file is open in another program. Close it, then retry.",
            TransferFailureText.Describe("busy", @"Send existing file to the Recycle Bin [C:\Docs\report.txt]: The process cannot access the file because it is being used by another process. (os error 32)", @"C:\Docs\report.txt").Summary);
        Assert.Equal(
            BinSummary,
            TransferFailureText.Describe("error", @"Could not send the existing file to the Recycle Bin [C:\Docs\report.txt]: C:\Docs\report.txt: the Recycle Bin did not take the file", @"C:\Docs\report.txt").Summary);
    }

    // A bin that turned out to keep no files deleted the old file: the summary must not say it was kept.
    [Fact]
    public void Describe_DoesNotSayAnOldFileTheBinDeletedWasKept()
    {
        var (summary, details) = TransferFailureText.Describe(
            "error",
            @"Could not send the existing file to the Recycle Bin [C:\Docs\report.txt]: C:\Docs\report.txt: the file was deleted and is not in the Recycle Bin; the bin of its drive keeps no files",
            @"C:\Docs\report.txt");
        Assert.Equal(
            "Replacement stopped: the old file was deleted, and the Recycle Bin of its drive keeps no files, so it is not there. Retry to copy the new file.",
            summary);
        Assert.DoesNotContain("kept", summary);
        Assert.True(TransferFailureText.ShowsDetailsInRow(summary));
        Assert.Contains("keeps no files", details);
    }

    // A folder move that has to be copied (a drive mounted in a folder) and does not fit says so.
    [Fact]
    public void Describe_SaysAFolderDoesNotFit()
    {
        Assert.Equal(
            "There isn't enough free space at the destination for Photos.",
            TransferFailureText.Describe(
                "error",
                @"Not enough free space to move this folder [D:\Mounted\Photos]: it is on another drive than its path shows (a drive mounted in a folder), so it has to be copied: 900 bytes are needed and 12 are free",
                @"D:\Mounted\Photos",
                true).Summary);
    }

    // The new copy of an encrypted file that another program held while it was being encrypted is no matter of
    // the destination: it is tried again once that program lets go.
    [Fact]
    public void Describe_TellsAnEncryptionThatWaitedOnAnotherProgramFromAnUnencryptedDestination()
    {
        var summary = TransferFailureText.Describe(
            "busy",
            @"Encrypt the new copy, which another program had open; it was not written [D:\Out\report.txt]: The process cannot access the file because it is being used by another process. (os error 32)",
            @"C:\Docs\report.txt",
            true).Summary;
        Assert.Equal("The copy of report.txt couldn't be encrypted while another program had it open. Close that program, then retry.", summary);
    }

    [Fact]
    public void ShowsDetailsInRow_OnlyForSummariesWhoseWayForwardIsInTheDetails()
    {
        string Summary(string raw, bool move) => TransferFailureText.Describe("error", raw, @"C:\Docs\report.txt", move).Summary;
        foreach (var move in new[] { false, true })
        {
            Assert.True(TransferFailureText.ShowsDetailsInRow(Summary("Copy the alternate data streams of [x]: y", move)));
            Assert.True(TransferFailureText.ShowsDetailsInRow(Summary("would store an encrypted file as plaintext", move)));
        }
        Assert.True(TransferFailureText.ShowsDetailsInRow(BinSummary));
        Assert.True(TransferFailureText.ShowsDetailsInRow(UnrecordedSummary));
        Assert.True(TransferFailureText.ShowsDetailsInRow("Replacement stopped because the existing file is open in another program. Close it, then retry."));
        Assert.True(TransferFailureText.ShowsDetailsInRow("The original was kept. Check the destination before retrying."));
        Assert.False(TransferFailureText.ShowsDetailsInRow("Couldn't finish report.txt."));
        Assert.False(TransferFailureText.ShowsDetailsInRow("The destination drive is full."));
        Assert.False(TransferFailureText.ShowsDetailsInRow("Can't write to report.txt. Access was denied."));
    }

    [Fact]
    public void Describe_UsesThisFileWithoutAPathAndKeepsRawDetails()
    {
        var (summary, details) = TransferFailureText.Describe(null, "boom", null);
        Assert.Equal("Couldn't finish this file.", summary);
        Assert.Equal("boom", details);
        Assert.Equal("", TransferFailureText.Describe(null, null, null).Details);
    }
}
