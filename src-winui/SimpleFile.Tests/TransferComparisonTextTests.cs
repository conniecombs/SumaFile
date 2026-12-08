using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>What the Transfers row and the result dialog of a comparison say.</summary>
public class TransferComparisonTextTests
{
    private static ComparisonClass Class(ulong files, ulong bytes, params string[] examples) =>
        new() { Files = files, Bytes = bytes, Examples = examples };

    private static string Size(ulong bytes) => TransferProgressFormatter.FormatBytes(bytes);

    private static ComparisonCounts Mixed() => new()
    {
        Missing = Class(3, 300, @"D:\Photos\a.jpg", @"D:\Photos\b.jpg", @"D:\Photos\c.jpg"),
        DifferentSize = Class(1, 10, @"D:\Photos\d.jpg"),
        OtherTime = Class(2, 20),
        Same = Class(7000, 9_000_000_000),
        InTheWay = Class(1, 0, @"D:\Photos\clash"),
        OnlyThere = Class(4, 40, @"\\nas\photos\old.jpg"),
        FoldersOnlyThere = 2,
        Unreadable = new() { Folders = 1, First = @"D:\Photos\locked: access denied" },
    };

    [Fact]
    public void TheRowNamesWhatIsComparedWithWhat()
    {
        Assert.Equal("Comparing 3 items with photos", TransferComparisonText.RowTitle(3, @"\\nas\photos"));
        Assert.Equal("Comparing 1 item with Backup", TransferComparisonText.RowTitle(1, @"E:\Backup\"));
        Assert.Equal("Compared with photos", TransferComparisonText.DialogTitle(@"\\nas\photos"));
    }

    /// <summary>While it runs, the row says how much has been read: the total is not known in advance.</summary>
    [Fact]
    public void TheRowSaysHowMuchHasBeenRead()
    {
        var update = new ProgressUpdate { OperationType = "compare", CurrentFiles = 12_345, Current = 5_000_000 };
        Assert.Equal($"12,345 files read · {Size(5_000_000)}", TransferComparisonText.Reading(update));
        Assert.Equal($"1 file read · {Size(10)}", TransferComparisonText.Reading(new ProgressUpdate { CurrentFiles = 1, Current = 10 }));
        Assert.Equal("Reading folders…", TransferComparisonText.Reading(new ProgressUpdate()));
    }

    [Fact]
    public void TheDialogSaysWhatWasRead()
    {
        Assert.Equal(
            "7,006 files in 12 folders were read at the source.",
            TransferComparisonText.Read(new TransferComparison { Files = 7006, Folders = 12 }));
        Assert.Equal(
            "1 file in 1 folder was read at the source.",
            TransferComparisonText.Read(new TransferComparison { Files = 1, Folders = 1 }));
        // Selected files only: no folder was read.
        Assert.Equal(
            "2 files were read at the source.",
            TransferComparisonText.Read(new TransferComparison { Files = 2 }));
    }

    /// <summary>One row for each class, always in the same order, also when a class is empty.</summary>
    [Fact]
    public void EveryClassHasARowInAFixedOrder()
    {
        var rows = TransferComparisonText.Rows(Mixed());

        Assert.Equal(
            [
                "Missing at the destination", "Different size", "Same size, other time", "The same", "In the way",
                "Only at the destination", "Could not be read",
            ],
            rows.Select(row => row.Label));
        Assert.Equal(
            ["3 files", "1 file", "2 files", "7,000 files", "1 item", "4 files and 2 folders", "1 folder"],
            rows.Select(row => row.Count));
        Assert.Equal(
            [Size(300), Size(10), Size(20), Size(9_000_000_000), "", Size(40), ""],
            rows.Select(row => row.Size));
        Assert.Equal([@"D:\Photos\a.jpg", @"D:\Photos\b.jpg", @"D:\Photos\c.jpg"], rows[0].Examples);
        // The folder that could not be read is named with its reason.
        Assert.Equal([@"D:\Photos\locked: access denied"], rows[6].Examples);

        var empty = TransferComparisonText.Rows(new ComparisonCounts());
        Assert.Equal(7, empty.Count);
        Assert.All(empty, row => Assert.Equal("None", row.Count));
        Assert.All(empty, row => Assert.Equal("", row.Size));
    }

    /// <summary>What only the destination has is told by kind: files, folders, or both.</summary>
    [Fact]
    public void WhatIsOnlyAtTheDestinationIsCountedByKind()
    {
        string Only(ulong files, ulong folders) => TransferComparisonText
            .Rows(new ComparisonCounts { OnlyThere = Class(files, 0), FoldersOnlyThere = folders })[5].Count;

        Assert.Equal("1 file", Only(1, 0));
        Assert.Equal("1 folder", Only(0, 1));
        Assert.Equal("2 files and 1 folder", Only(2, 1));
    }

    /// <summary>
    /// A class keeps a hundred examples at most. The dialog says how many more there are, so that the list is
    /// not taken for all of them.
    /// </summary>
    [Fact]
    public void ExamplesThatWereNotKeptAreCounted()
    {
        Assert.Equal("and 6,900 more", TransferComparisonText.More(Class(7000, 0, Enumerable.Repeat("x", 100).ToArray())));
        Assert.Equal("and 1 more", TransferComparisonText.More(Class(3, 0, "a", "b")));
        Assert.Null(TransferComparisonText.More(Class(2, 0, "a", "b")));
    }

    /// <summary>
    /// The dialog names the rule a copy would go by. When most of what differs has the same size and another
    /// time, it says so and names the way out: such files are usually the same, on a destination that does not
    /// keep times.
    /// </summary>
    [Fact]
    public void TheDialogNamesTheRuleAndTheWayOutForOtherTimes()
    {
        Assert.Contains("the same size", TransferComparisonText.Rule);
        Assert.Contains("two seconds", TransferComparisonText.Rule);

        Assert.Null(TransferComparisonText.TimesNote(Mixed()));
        Assert.Null(TransferComparisonText.TimesNote(new ComparisonCounts()));
        var mostlyTimes = new ComparisonCounts { Missing = Class(10, 0), DifferentSize = Class(5, 0), OtherTime = Class(900, 0) };
        var note = TransferComparisonText.TimesNote(mostlyTimes);
        Assert.NotNull(note);
        Assert.Contains("900 files", note);
        Assert.Contains("Size only", note);
        Assert.Contains("Transfer defaults", note);
        // Exactly half is not most.
        Assert.Null(TransferComparisonText.TimesNote(new ComparisonCounts { Missing = Class(5, 0), OtherTime = Class(5, 0) }));
    }

    /// <summary>
    /// Three buttons. A copy of the missing files is offered when something is missing, a copy of the missing
    /// and different files when something is missing or differs, and Close always. With nothing to copy the
    /// dialog says so.
    /// </summary>
    [Fact]
    public void TheButtonsOfferWhatACopyWouldDo()
    {
        Assert.Equal("Copy missing files", TransferComparisonText.CopyMissing);
        Assert.Equal("Copy missing and different files", TransferComparisonText.CopyMissingAndDifferent);
        Assert.Equal("Close", TransferComparisonText.Close);

        var mixed = Mixed();
        Assert.True(TransferComparisonText.CanCopyMissing(mixed));
        Assert.True(TransferComparisonText.CanCopyDifferent(mixed));
        Assert.Null(TransferComparisonText.NothingToCopy(mixed));

        var onlyDifferent = new ComparisonCounts { OtherTime = Class(1, 1), Same = Class(5, 5) };
        Assert.False(TransferComparisonText.CanCopyMissing(onlyDifferent));
        Assert.True(TransferComparisonText.CanCopyDifferent(onlyDifferent));

        var same = new ComparisonCounts { Same = Class(5, 5), OnlyThere = Class(2, 2), FoldersOnlyThere = 1 };
        Assert.False(TransferComparisonText.CanCopyMissing(same));
        Assert.False(TransferComparisonText.CanCopyDifferent(same));
        Assert.Equal(
            "Everything at the source is at the destination, and the same by size and time. A copy would have nothing to do.",
            TransferComparisonText.NothingToCopy(same));

        // A folder that could not be read may hold anything: nothing is promised then.
        var unread = new ComparisonCounts { Same = Class(5, 5), Unreadable = new() { Folders = 1 } };
        Assert.Null(TransferComparisonText.NothingToCopy(unread));
    }

    /// <summary>The answers the two copy buttons start a copy with: Skip, and the rule for different files.</summary>
    [Fact]
    public void TheButtonsStartACopyWithTheirAnswer()
    {
        Assert.Equal(TransferConflictActions.Skip, TransferComparisonText.ActionForMissing);
        Assert.Equal(TransferConflictActions.ReplaceDifferent, TransferComparisonText.ActionForMissingAndDifferent);
    }
}
