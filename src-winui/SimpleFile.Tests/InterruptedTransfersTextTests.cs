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
    [Theory]
    [InlineData(1, "One job")]
    [InlineData(5, "5 jobs")]
    public void OverflowIsVisibleAndNeverStartsAPartialPlan(int count, string caption)
    {
        var report = new InterruptedTransfers { QueueReview = count };
        var message = InterruptedTransfersText.Message(report);
        Assert.Contains(caption, message);
        Assert.Contains("Unfinished", message);
        Assert.True(InterruptedTransfersText.IsWarning(report));
        Assert.Empty(InterruptedTransfersText.Continuations(report));
    }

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

    private static ResumableTransfer Resumable(string operation, string destination, params string[] names) => new()
    {
        Operation = operation,
        Destination = destination,
        Items = names
            .Select(name => new TransferItemRequest { Source = @"D:\src\" + name, Destination = destination + @"\" + name })
            .ToArray(),
    };

    /// <summary>
    /// A transfer that was cut short and can be continued is said after what was cleaned up: by what it was and
    /// where it went. The window puts a Continue button beside it.
    /// </summary>
    [Fact]
    public void ATransferThatCanBeContinuedIsNamedByWhereItWent()
    {
        var copy = new InterruptedTransfers { Removed = 1, Resumable = [Resumable("copy", @"E:\Backup", "Films")] };
        Assert.Equal(
            @"An interrupted transfer was cleaned up: 1 leftover removed. The copy into E:\Backup was cut short and can be continued.",
            InterruptedTransfersText.Message(copy));
        Assert.False(InterruptedTransfersText.IsWarning(copy));
        Assert.True(InterruptedTransfersText.CanContinue(copy));

        // Nothing to clean up: the offer is the message.
        var move = new InterruptedTransfers { Resumable = [Resumable("move", @"E:\Backup", "a.txt", "b.txt")] };
        Assert.Equal(
            @"The move into E:\Backup was cut short and can be continued.",
            InterruptedTransfersText.Message(move));

        var several = new InterruptedTransfers
        {
            Resumable =
            [
                Resumable("copy", @"E:\a", "1"), Resumable("move", @"E:\b", "2"), Resumable("copy", @"F:\c", "3"),
                Resumable("copy", @"F:\d", "4"),
            ],
        };
        Assert.Equal(
            @"4 transfers were cut short and can be continued (into E:\a, E:\b, F:\c and 1 more).",
            InterruptedTransfersText.Message(several));

        Assert.False(InterruptedTransfersText.CanContinue(new InterruptedTransfers { Removed = 3 }));
    }

    /// <summary>
    /// What Continue starts: the selected items that are left, each to its own path, as a copy or a move. An
    /// entry this version cannot read (another kind of transfer, an item without a path) starts nothing.
    /// </summary>
    [Fact]
    public void ContinueStartsEachTransferWithTheItemsThatAreLeft()
    {
        var result = new InterruptedTransfers
        {
            Resumable =
            [
                Resumable("copy", @"E:\Backup", "Films", "a.txt"),
                Resumable("move", @"F:\Out", "b.txt"),
                Resumable("sync", @"F:\Out", "c.txt"),
                Resumable("copy", "", "d.txt"),
                Resumable("copy", @"G:\Empty"),
                new ResumableTransfer
                {
                    Operation = "copy", Destination = @"G:\Out",
                    Items = [new TransferItemRequest { Source = "", Destination = @"G:\Out\x" }, new TransferItemRequest { Source = @"D:\y", Destination = @"G:\Out\y", Action = "replace" }],
                },
            ],
        };

        var plans = InterruptedTransfersText.Continuations(result);

        Assert.Equal(3, plans.Count);
        Assert.False(plans[0].Move);
        Assert.Equal(@"E:\Backup", plans[0].Destination);
        Assert.Equal([@"D:\src\Films", @"D:\src\a.txt"], plans[0].Sources);
        Assert.Equal([@"E:\Backup\Films", @"E:\Backup\a.txt"], plans[0].Items.Select(item => item.Destination));
        Assert.All(plans[0].Items, item => Assert.Equal("error", item.Action));
        Assert.True(plans[1].Move);
        Assert.Equal([@"D:\src\b.txt"], plans[1].Sources);
        // The item without a source is left out; nothing but "error" is ever started from a list.
        Assert.Equal([@"D:\y"], plans[2].Sources);
        Assert.Equal("error", plans[2].Items[0].Action);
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

    /// <summary>
    /// The window is WinUI code that cannot run in a test, so this reads it: the message gets a Continue button
    /// when a transfer can be continued, the button starts each transfer through the queue like any other, and
    /// such a transfer begins as a pass of exact items, without the check before a start and without the
    /// question about conflicts at the top.
    /// </summary>
    [Fact]
    public void TheMessageOffersContinueAndItStartsAPassOfTheItemsThatAreLeft()
    {
        var window = Read("MainWindow.xaml.cs").ReplaceLineEndings("\n");
        var report = Slice(window, "private async Task ReportInterruptedTransfersAsync(ExplorerWorkspace workspace)", "\n    }\n");
        Assert.Contains("InterruptedTransfersText.Continuations(result)", report);
        Assert.True(
            report.IndexOf("ShowMessage(\"Transfers\"", StringComparison.Ordinal)
            < report.IndexOf("OfferToContinue(\"Transfers\", text, severity, continuations)", StringComparison.Ordinal),
            "the button is put on the message that is shown");

        var transfer = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        var shown = Slice(transfer, "private void ShowContinueOffer(", "\n    }\n");
        Assert.Contains("Content = \"Continue\"", shown);
        Assert.Contains("AutomationProperties.SetName(", shown);
        Assert.Contains("MessageBar.ActionButton = button;", shown);
        Assert.Contains("TransferWithConflictAsync(transfer.Sources, transfer.Destination, transfer.Move, transfer.Items, transfer.Kept)", shown);
        // Pressed once: what it starts is handed out once.
        Assert.Contains("if (_continueOffer.Use() is not { } continuations)", shown);

        // The button goes with its message: a later message does not keep it. The offer waits behind that
        // message and is shown again when the bar is closed (ContinueOffer, which has its own tests).
        var offer = Slice(transfer, "private void OfferToContinue(", "\n    }\n");
        Assert.Contains("RegisterPropertyChangedCallback(InfoBar.MessageProperty", offer);
        Assert.Contains("if (_continueOffer.MessageChanged(MessageBar.Message))", offer);
        Assert.Contains("MessageBar.Closed += ", offer);
        Assert.Contains("if (_continueOffer.Closed() is null)", offer);
        Assert.Contains("if (_continueOffer.Current is { } again)", offer);
        Assert.Contains("ShowContinueOffer(_continueOffer.Offer(title, message, (int)severity, continuations));", offer);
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

    [Fact]
    public void AReviewedStepDoesNotOfferAStandaloneContinueAction()
    {
        var interrupted = new InterruptedTransfers { ReviewRequired = 1 };
        Assert.True(InterruptedTransfersText.IsWarning(interrupted));
        Assert.False(InterruptedTransfersText.CanContinue(interrupted));
        Assert.Contains("fresh preview", InterruptedTransfersText.Message(interrupted));
    }
}
