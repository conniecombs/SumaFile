using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A task the file service stopped because the destination is full leaves selected items it never started.
/// Retry goes on with them; letting the failed file go ends the task and says what was left.
/// </summary>
public class TransferRetryPlanTests
{
    private const string Destination = @"E:\Backup";

    private static TransferItemRequest Item(string source, string destination, string action = "error") =>
        new() { Source = source, Destination = destination, Action = action };

    private static string[] Shape(IEnumerable<TransferItemRequest> items) =>
        [.. items.Select(item => $"{item.Source} -> {item.Destination} ({item.Action})")];

    [Fact]
    public void WithNothingPendingTheChosenItemsAreAllThereIs()
    {
        TransferItemRequest[] chosen = [Item(@"D:\a.txt", @"E:\Backup\a.txt", "replace")];

        Assert.Same(chosen, TransferRetryPlan.WithPending(chosen, [], Destination, null));
    }

    /// <summary>What was selected and never started goes into the destination under its own name, as a retry.</summary>
    [Fact]
    public void PendingSelectionsGoOnAsRetriesUnderTheirOwnNames()
    {
        var items = TransferRetryPlan.WithPending(
            [Item(@"D:\loose.bin", @"E:\Backup\loose.bin")],
            [@"D:\Photos", @"D:\notes.txt"],
            Destination,
            null);

        Assert.Equal(
            [
                @"D:\loose.bin -> E:\Backup\loose.bin (error)",
                @"D:\Photos -> E:\Backup\Photos (error)",
                @"D:\notes.txt -> E:\Backup\notes.txt (error)",
            ],
            Shape(items));
    }

    /// <summary>
    /// What the user chose for a file in a folder that is pending goes as an item of its own: the file service
    /// leaves the files a pass names as items out of the folder's walk. Left to the folder, a Replace or Keep
    /// both was lost, and the file came back as a conflict, or as a retry. The pending folder itself is not
    /// sent twice.
    /// </summary>
    [Fact]
    public void AChoiceForAFileInsideAPendingFolderGoesAsItsOwnItem()
    {
        var items = TransferRetryPlan.WithPending(
            [
                Item(@"D:\Photos\2025\big.raw", @"E:\Backup\Photos\2025\big.raw"),
                Item(@"D:\Photos\a.jpg", @"E:\Backup\Photos\a.jpg", "replace"),
                Item(@"D:\photos", @"E:\Backup\photos"),
            ],
            [@"D:\Photos"],
            Destination,
            null);

        Assert.Equal(
            [
                @"D:\Photos\2025\big.raw -> E:\Backup\Photos\2025\big.raw (error)",
                @"D:\Photos\a.jpg -> E:\Backup\Photos\a.jpg (replace)",
                @"D:\Photos -> E:\Backup\Photos (error)",
            ],
            Shape(items));
    }

    /// <summary>
    /// A conflict the user skipped in a folder that is pending goes as a "skip" item: the folder's walk would
    /// meet the file again and, in a move, could delete its source. A skipped file outside every pending folder
    /// is simply not sent.
    /// </summary>
    [Fact]
    public void ASkippedFileInsideAPendingFolderGoesAsASkip()
    {
        var items = TransferRetryPlan.WithPending(
            [],
            [@"D:\Docs"],
            Destination,
            null,
            [Item(@"D:\Docs\report.txt", @"E:\Backup\Docs\report.txt"), Item(@"D:\loose.txt", @"E:\Backup\loose.txt")]);

        Assert.Equal(
            [
                @"D:\Docs\report.txt -> E:\Backup\Docs\report.txt (skip)",
                @"D:\Docs -> E:\Backup\Docs (error)",
            ],
            Shape(items));
    }

    /// <summary>
    /// The file that met the full drive is pending with the selections the pass never started, so that Retry
    /// does it again with them. It was started: "not started" counts only the others.
    /// </summary>
    [Fact]
    public void TheFailedFileIsNotCountedAsNotStarted()
    {
        var full = Failure(@"D:\big.bin", "error", "Write destination: There is not enough space on the disk. (os error 112)");

        Assert.Equal(0, TransferRetryPlan.NotStarted([@"D:\big.bin"], [full]));
        Assert.Equal(2, TransferRetryPlan.NotStarted([@"D:\BIG.bin", @"D:\c.bin", @"D:\Photos"], [full]));
    }

    /// <summary>A pass of exact items (an earlier retry) keeps each item's own destination and action.</summary>
    [Fact]
    public void APendingItemOfAnItemsPassKeepsItsDestinationAndAction()
    {
        TransferItemRequest[] pass =
        [
            Item(@"D:\a.txt", @"E:\Backup\a (1).txt", "keep-both"),
            Item(@"D:\b.txt", @"E:\Backup\b.txt", "replace"),
        ];

        var items = TransferRetryPlan.WithPending([], [@"D:\A.TXT"], Destination, pass);

        Assert.Equal([@"D:\a.txt -> E:\Backup\a (1).txt (keep-both)"], Shape(items));
    }

    [Fact]
    public void IndexedRetryUsesExactSpellingsAndFirstActionsAndOnlySkipsActualDescendants()
    {
        var first = Item(@"D:\A", @"E:\First", "keep-both");
        var other = Item(@"D:\a", @"E:\Other", "replace");
        var items = TransferRetryPlan.WithPending(
            [],
            [@"D:\A", @"D:\a"],
            Destination,
            [first, Item(@"D:\A", @"E:\Ignored"), other],
            [Item(@"D:\AB\file", @"E:\Outside"), Item(@"D:/A/nested/file", @"E:\Inside")]);

        Assert.Equal(3, items.Length);
        Assert.Equal("skip", items[0].Action);
        Assert.Equal(@"E:\Inside", items[0].Destination);
        Assert.Same(first, items[1]);
        Assert.Same(other, items[2]);
    }

    [Fact]
    public void AFlatRetryRetainsPriorDestinationsInPendingOrder()
    {
        var pass = Enumerable.Range(0, 10000).Select(i => Item($@"D:\{i}", $@"E:\other\{i}")).ToArray();
        var pending = pass.Reverse().Select(item => item.Source).ToArray();
        var items = TransferRetryPlan.WithPending([], pending, Destination, pass);
        Assert.Equal(pass.Reverse().ToArray(), items);
    }

    [Theory]
    [InlineData(0, false, "The destination drive is full.")]
    [InlineData(1, false, "The destination drive is full. 1 selected item was not copied.")]
    [InlineData(4, false, "The destination drive is full. 4 selected items were not copied.")]
    [InlineData(4, true, "The destination drive is full. 4 selected items were not moved.")]
    public void LettingTheFailedFileGoSaysWhatWasLeft(int pending, bool move, string expected)
    {
        Assert.Equal(expected, TransferRetryPlan.StoppedMessage("The destination drive is full.", pending, move));
    }

    private static TransferFailure Failure(string source, string kind, string error) =>
        new() { Source = source, Destination = @"E:\Backup\" + PathRules.Basename(source), Kind = kind, Error = error };

    /// <summary>
    /// A stopped pass reports the conflicts it met beside the failure that stopped it, in the order of the
    /// selection. What stopped it is the first failure that is no conflict: "the destination already exists"
    /// is no reason for a task to end.
    /// </summary>
    [Fact]
    public void TheReasonATaskStoppedIsItsFirstFailureThatIsNoConflict()
    {
        var conflict = Failure(@"D:\a.jpg", "conflict", "CONFLICT: destination exists");
        var full = Failure(@"D:\b.jpg", "error", "Write destination: There is not enough space on the disk. (os error 112)");
        var later = Failure(@"D:\c.jpg", "error", "something else");

        Assert.Same(full, TransferRetryPlan.StopReason([conflict, full, later]));
        Assert.Same(full, TransferRetryPlan.StopReason([full, conflict]));
        // With conflicts only there is nothing better to say.
        Assert.Same(conflict, TransferRetryPlan.StopReason([conflict]));
    }

    /// <summary>
    /// The prompt about the failed file also says how many selected items the stopped pass never started: without
    /// it, one failed file looks like the whole damage, and Skip leaves hundreds of items uncopied.
    /// </summary>
    [Theory]
    [InlineData(0, false, null)]
    [InlineData(1, false, "1 selected item was not started. Retry goes on with it; Skip leaves it uncopied.")]
    [InlineData(497, false, "497 selected items were not started. Retry goes on with them; Skip leaves them uncopied.")]
    [InlineData(2, true, "2 selected items were not started. Retry goes on with them; Skip leaves them unmoved.")]
    public void ThePromptSaysHowManySelectedItemsWereNotStarted(int pending, bool move, string? line)
    {
        Assert.Equal(line, TransferRetryPlan.NotStartedLine(pending, move));
    }
}
