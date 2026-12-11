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

    /// <summary>
    /// The dialog's buttons share its width in equal parts. With both copy buttons and Close there are three,
    /// and a third of a dialog of the usual width cuts "Copy missing and different files" off after "diffe". The
    /// dialog is then as wide as three such buttons need, where the window has the room.
    /// </summary>
    [Fact]
    public void TheDialogIsWideEnoughForThreeButtons()
    {
        // Close alone, or with one copy button: the usual width, whatever the window.
        Assert.Equal(440, TransferComparisonText.ContentWidth(twoCopyButtons: false, windowWidth: 1400));
        Assert.Equal(440, TransferComparisonText.ContentWidth(twoCopyButtons: false, windowWidth: 500));

        // Three buttons of 232, which hold the longest label, and the two gaps of 8 between them.
        Assert.Equal(712, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: 1400));
        Assert.Equal(712, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: 808));

        // A window without that room gives what it has, less the dialog's own edges, and never less than usual.
        Assert.Equal(604, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: 700));
        Assert.Equal(440, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: 300));
        Assert.Equal(440, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: 0));
        Assert.Equal(440, TransferComparisonText.ContentWidth(twoCopyButtons: true, windowWidth: double.NaN));
    }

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

        // A row carries the line for its own class. Of the folders that could not be read, the first is named.
        var rows = TransferComparisonText.Rows(new ComparisonCounts
        {
            Missing = Class(3, 0, "a", "b"),
            Same = Class(2, 0, "c", "d"),
            OnlyThere = Class(5, 0, "e"),
            Unreadable = new() { Folders = 4, First = "x: denied" },
        });
        Assert.Equal("and 1 more", rows[0].More);
        Assert.Null(rows[3].More);
        Assert.Equal("and 4 more", rows[5].More);
        Assert.Equal("and 3 more", rows[6].More);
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

    /// <summary>
    /// A comparison's row in the Transfers window: it says what has been read, with a bar that shows work and
    /// no share (how much there is in all is not known), names the folder being read, and has no speed. It can
    /// be paused like a transfer, which a plugin's row cannot: the file service runs it as a task of its own.
    /// </summary>
    [Fact]
    public void AComparisonsRowShowsWhatWasReadAndCanBePaused()
    {
        var manager = new TransferManagerViewModel();
        var hold = new TaskCompletionSource<TransferOperationStatus>();
        var row = manager.EnqueueComparison(TransferComparisonText.RowTitle(2, @"\\nas\photos"), @"\\nas\photos", (_, _) => hold.Task);
        row.SetOperationId("compare-1");
        Assert.True(row.IsExternal, "it takes none of the places transfers queue for");
        Assert.Equal("Comparing 2 items with photos", row.Title);
        Assert.False(row.CanPause, "nothing has been reported yet");

        // Its tuning line says how many folders are read at each side, and that a listing waits to be tried
        // again. It copies no file, so it names no number of files.
        row.ApplyTuning(new TuningUpdate { OperationId = "compare-1", Concurrency = 4, Explanation = "Measuring transfer speed", ScanSource = 8, ScanDestination = 12 });
        Assert.Equal("Reading folders: 8 at the source, 12 at the destination", row.TuningText);
        row.ApplyTuning(new TuningUpdate { OperationId = "compare-1", Concurrency = 4, Explanation = "Retrying failed I/O · Read directory [D:\\a]: timed out", ScanSource = 4, ScanDestination = 12 });
        Assert.Equal("Retrying failed I/O · Read directory [D:\\a]: timed out · Reading folders: 4 at the source, 12 at the destination", row.TuningText);
        row.ApplyTuning(new TuningUpdate { OperationId = "compare-1", Concurrency = 4, Explanation = "Measuring transfer speed" });
        Assert.Equal("", row.TuningText);

        row.ApplyProgress(new ProgressUpdate
        {
            OperationId = "compare-1", OperationType = "compare", Status = "running",
            Current = 5_000_000, Total = 5_000_000, CurrentFiles = 1234, TotalFiles = 1234,
            CurrentItem = @"D:\Photos\2019\July",
        });

        Assert.True(row.IsIndeterminate);
        Assert.Equal("", row.PercentText);
        Assert.Equal($"1,234 files read · {Size(5_000_000)}", row.SummaryText);
        Assert.Equal("July", row.CurrentItemText);
        Assert.Equal("", row.SpeedText);
        Assert.Equal("", row.EtaText);
        Assert.True(row.CanPause);
        Assert.False(row.CanChangeOptions, "a comparison has no options of its own");
        Assert.False(row.CanRetry);

        row.ApplyProgress(new ProgressUpdate { OperationId = "compare-1", OperationType = "compare", Status = "paused", CurrentFiles = 1234, Current = 5_000_000 });
        Assert.True(row.IsPaused);
        row.ApplyProgress(new ProgressUpdate { OperationId = "compare-1", OperationType = "compare", Status = "running", CurrentFiles = 1300, Current = 5_100_000 });
        Assert.False(row.IsPaused);

        // A plugin's row is as it was: it cannot be paused.
        var plugin = manager.EnqueueExternal("Uploading 1 item", "", (_, _) => hold.Task);
        plugin.SetOperationId("upload-1");
        plugin.ApplyProgress(new ProgressUpdate { OperationId = "upload-1", OperationType = "copy", Status = "running", Current = 1, Total = 2 });
        Assert.False(plugin.CanPause);
        hold.SetResult(TransferOperationStatus.Cancelled);
    }

    /// <summary>
    /// A folder that is missing at the destination is something a copy would make, also an empty one. With no
    /// file missing the dialog still offers the copy, and does not say a copy would have nothing to do.
    /// </summary>
    [Fact]
    public void AMissingFolder_IsShownAndCanBeCopied()
    {
        var onlyAFolder = new ComparisonCounts { Same = Class(5, 5), MissingFolders = 1 };

        Assert.True(TransferComparisonText.CanCopyMissing(onlyAFolder));
        Assert.True(TransferComparisonText.CanCopyDifferent(onlyAFolder));
        Assert.Null(TransferComparisonText.NothingToCopy(onlyAFolder));
        Assert.Equal("1 folder", TransferComparisonText.Rows(onlyAFolder)[0].Count);

        var both = new ComparisonCounts { Missing = Class(3, 30), MissingFolders = 2 };
        Assert.Equal("3 files and 2 folders", TransferComparisonText.Rows(both)[0].Count);

        var none = new ComparisonCounts { Same = Class(5, 5) };
        Assert.False(TransferComparisonText.CanCopyMissing(none));
        Assert.Equal("None", TransferComparisonText.Rows(none)[0].Count);
    }
}
