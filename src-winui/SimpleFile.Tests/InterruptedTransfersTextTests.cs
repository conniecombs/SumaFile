using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// What the message bar says after a start, when the file service cleaned up what a transfer that was cut
/// short had left.
/// </summary>
public class InterruptedTransfersTextTests
{
    [Fact]
    public void NothingDoneSaysNothing()
    {
        Assert.Null(InterruptedTransfersText.Message(new InterruptedTransfers()));
        Assert.False(InterruptedTransfersText.IsWarning(new InterruptedTransfers()));
    }

    [Fact]
    public void OneMovedFileFinished()
    {
        var text = InterruptedTransfersText.Message(new InterruptedTransfers { FinishedMoves = 1 });

        Assert.Equal("An interrupted transfer was cleaned up: 1 moved file finished.", text);
    }

    [Theory]
    [InlineData(1, 0, 0, "1 moved file finished")]
    [InlineData(4, 0, 0, "4 moved files finished")]
    [InlineData(0, 1, 0, "1 leftover removed")]
    [InlineData(0, 12, 0, "12 leftovers removed")]
    [InlineData(0, 0, 1, "1 original put back")]
    [InlineData(0, 0, 2, "2 originals put back")]
    public void EachPartHasASingularAndAPlural(int finished, int removed, int restored, string part)
    {
        var text = InterruptedTransfersText.Message(
            new InterruptedTransfers { FinishedMoves = finished, Removed = removed, Restored = restored });

        Assert.Equal($"An interrupted transfer was cleaned up: {part}.", text);
    }

    [Fact]
    public void ThePartsAreJoinedInOneSentence()
    {
        var text = InterruptedTransfersText.Message(
            new InterruptedTransfers { FinishedMoves = 3, Removed = 2, Restored = 1 });

        Assert.Equal(
            "An interrupted transfer was cleaned up: 3 moved files finished, 2 leftovers removed, 1 original put back.",
            text);
    }

    /// <summary>The first three kept files are named, and the rest are counted.</summary>
    [Fact]
    public void KeptFilesAreNamedUpToThree()
    {
        var result = new InterruptedTransfers
        {
            Removed = 2,
            Kept = [@"D:\a\one.bin", @"D:\a\two.bin", @"D:\b\three.bin", @"D:\b\four.bin", @"D:\b\five.bin"],
            KeptCount = 5,
        };

        Assert.Equal(
            "An interrupted transfer was cleaned up: 2 leftovers removed. "
            + @"5 files were kept because they may be the only copy: D:\a\one.bin, D:\a\two.bin, D:\b\three.bin and 2 more",
            InterruptedTransfersText.Message(result));
        Assert.True(InterruptedTransfersText.IsWarning(result));
    }

    /// <summary>The service names twenty at most; its count is of all of them.</summary>
    [Fact]
    public void TheCountOfKeptFilesIsTheServicesNotTheLengthOfTheList()
    {
        var result = new InterruptedTransfers
        {
            Kept = Enumerable.Range(0, 20).Select(index => $@"D:\kept\{index}").ToArray(),
            KeptCount = 25,
        };

        Assert.Equal(
            @"25 files of an interrupted transfer were kept because they may be the only copy: D:\kept\0, D:\kept\1, D:\kept\2 and 22 more",
            InterruptedTransfersText.Message(result));
    }

    /// <summary>A file service that does not send the count: the list is all there is to go by.</summary>
    [Fact]
    public void WithoutACountTheListIsCounted()
    {
        var result = new InterruptedTransfers { Kept = [@"D:\x"] };

        Assert.Equal(
            @"1 file of an interrupted transfer was kept because it may be the only copy: D:\x",
            InterruptedTransfersText.Message(result));
        Assert.True(InterruptedTransfersText.IsWarning(result));
    }

    /// <summary>
    /// A transfer whose folders cannot be reached is named by where it went: how many folders it had is the
    /// service's business. The service names it at one start only.
    /// </summary>
    [Fact]
    public void ATransferWhoseFoldersCannotBeReachedIsNamedByItsDestination()
    {
        Assert.Equal(
            @"An interrupted transfer into E:\Backup cannot be cleaned up now: its folders cannot be reached. "
            + "SumaFile will look again at each start.",
            InterruptedTransfersText.Message(new InterruptedTransfers { Unreachable = [@"E:\Backup"], UnreachableCount = 1 }));
        Assert.Equal(
            "An interrupted transfer cannot be cleaned up now: its folders cannot be reached. "
            + "SumaFile will look again at each start.",
            InterruptedTransfersText.Message(new InterruptedTransfers { UnreachableCount = 1 }));
        Assert.Equal(
            @"5 interrupted transfers cannot be cleaned up now: their folders cannot be reached (into E:\a, E:\b, F:\c and 2 more). "
            + "SumaFile will look again at each start.",
            InterruptedTransfersText.Message(
                new InterruptedTransfers { Unreachable = [@"E:\a", @"E:\b", @"F:\c", @"F:\d"], UnreachableCount = 5 }));
        Assert.False(InterruptedTransfersText.IsWarning(new InterruptedTransfers { UnreachableCount = 1 }));
    }

    /// <summary>
    /// A folder that is there and could not be cleaned up is not one that cannot be reached: the user can do
    /// something about it. It is said apart, as a warning, with where to read why.
    /// </summary>
    [Fact]
    public void AFolderThatCouldNotBeCleanedUpIsSaidApart()
    {
        var one = new InterruptedTransfers { Failed = [@"D:\dest\locked"], FailedCount = 1 };
        Assert.Equal(
            @"Cleaning up after an interrupted transfer failed in D:\dest\locked; service.log says why. "
            + "SumaFile will try again at the next start.",
            InterruptedTransfersText.Message(one));
        Assert.True(InterruptedTransfersText.IsWarning(one));
        Assert.Equal(
            @"Cleaning up after interrupted transfers failed in 2 folders: D:\a, D:\b; service.log says why. "
            + "SumaFile will try again at the next start.",
            InterruptedTransfersText.Message(new InterruptedTransfers { Failed = [@"D:\a", @"D:\b"], FailedCount = 2 }));
        Assert.Equal(
            "Cleaning up after an interrupted transfer failed; service.log says why. SumaFile will try again at the next start.",
            InterruptedTransfersText.Message(new InterruptedTransfers { FailedCount = 1 }));
    }

    /// <summary>
    /// A Replace that stopped after the file it replaces went to the Recycle Bin, and before the new file had
    /// the name, leaves the name empty. The user is told where the file is, as a warning: it is theirs to
    /// restore.
    /// </summary>
    [Fact]
    public void AReplacedFileThatIsInTheRecycleBinIsNamed()
    {
        var one = new InterruptedTransfers { Recycled = [@"D:\dest\report.docx"], RecycledCount = 1 };
        Assert.Equal(
            @"1 file that was being replaced is in the Recycle Bin and can be restored from there (D:\dest\report.docx).",
            InterruptedTransfersText.Message(one));
        Assert.True(InterruptedTransfersText.IsWarning(one));
        Assert.Equal(
            @"5 files that were being replaced are in the Recycle Bin and can be restored from there (D:\a, D:\b, D:\c and 2 more).",
            InterruptedTransfersText.Message(
                new InterruptedTransfers { Recycled = [@"D:\a", @"D:\b", @"D:\c", @"D:\d"], RecycledCount = 5 }));
        Assert.Equal(
            "2 files that were being replaced are in the Recycle Bin and can be restored from there.",
            InterruptedTransfersText.Message(new InterruptedTransfers { RecycledCount = 2 }));
        Assert.Equal(
            @"1 file that was being replaced is in the Recycle Bin and can be restored from there (D:\a).",
            InterruptedTransfersText.Message(new InterruptedTransfers { Recycled = [@"D:\a"] }));
    }

    /// <summary>
    /// Everything at once: what was done, what failed, what cannot be reached, what is in the Recycle Bin, and
    /// last the files that were kept.
    /// </summary>
    [Fact]
    public void TheKeptFilesComeLast()
    {
        var result = new InterruptedTransfers
        {
            Restored = 1,
            Failed = [@"D:\f"], FailedCount = 1,
            Unreachable = [@"E:\u"], UnreachableCount = 1,
            Recycled = [@"D:\r"], RecycledCount = 1,
            Kept = [@"D:\x"], KeptCount = 1,
        };

        Assert.Equal(
            "An interrupted transfer was cleaned up: 1 original put back. "
            + @"Cleaning up after an interrupted transfer failed in D:\f; service.log says why. SumaFile will try again at the next start. "
            + @"An interrupted transfer into E:\u cannot be cleaned up now: its folders cannot be reached. SumaFile will look again at each start. "
            + @"1 file that was being replaced is in the Recycle Bin and can be restored from there (D:\r). "
            + @"1 file was kept because it may be the only copy: D:\x",
            InterruptedTransfersText.Message(result));
    }

    /// <summary>
    /// The window is WinUI code that cannot run in a test, so this reads it: the file service is asked after
    /// the first folder is shown and nowhere else, and what it did goes to the message bar: as a warning
    /// when a file was kept.
    /// </summary>
    [Fact]
    public void TheAppAsksForInterruptedTransfersAfterTheFirstFolderIsShown()
    {
        var window = Read("MainWindow.xaml.cs").ReplaceLineEndings("\n");
        var startup = Slice(
            window,
            "private async Task RunDeferredStartupNavigationAsync(ExplorerWorkspace workspace, CancellationTokenSource cts)",
            "\n    }\n");
        var navigated = startup.IndexOf("workspace.RunDeferredStartupNavigationAsync(", StringComparison.Ordinal);
        var asked = startup.IndexOf("ReportInterruptedTransfersAsync(workspace)", StringComparison.Ordinal);
        Assert.True(navigated >= 0 && asked > navigated, "asked after the first folder is shown");

        var report = Slice(window, "private async Task ReportInterruptedTransfersAsync(ExplorerWorkspace workspace)", "\n    }\n");
        Assert.Contains("RecoverInterruptedTransfersAsync(", report);
        Assert.Contains("InterruptedTransfersText.Message(", report);
        Assert.Contains("ShowMessage(\"Transfers\"", report);
        Assert.Contains("InterruptedTransfersText.IsWarning(", report);
        Assert.Contains("InfoBarSeverity.Warning", report);
        // The service says it once in its life: a window whose workspace was replaced meanwhile still shows it.
        var shown = report.IndexOf("ShowMessage(\"Transfers\"", StringComparison.Ordinal);
        var caught = report.IndexOf("catch (Exception", StringComparison.Ordinal);
        Assert.DoesNotContain("ReferenceEquals(_workspace, workspace)", report[..caught]);
        Assert.True(shown < caught);
        // A file service that cannot be asked: a line in the status text and nothing else.
        Assert.Contains("catch (Exception", report);
        Assert.Contains("SetStatusText(", report);

        // Nothing else in the window asks: the service does the work once.
        Assert.Equal(1, CountOf(window, "RecoverInterruptedTransfersAsync("));
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
