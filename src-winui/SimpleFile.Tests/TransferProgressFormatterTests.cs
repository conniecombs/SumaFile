using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class TransferProgressFormatterTests
{
    [Fact]
    public void TransferProgressFormatter_ShowsRichCopyState()
    {
        var context = new TransferProgressContext(false, 6, @"R:\Repos", @"V:\Stuff");
        var update = new ProgressUpdate
        {
            OperationType = "copy",
            Current = 1100UL * 1024 * 1024,
            Total = 1500UL * 1024 * 1024,
            CurrentFiles = 7,
            TotalFiles = 12,
            CurrentItem = @"R:\Repos\SumaFile\src-winui\SimpleFile.App\file.bin",
            Status = "running",
        };

        var display = TransferProgressFormatter.Format(context, update, 50 * 1024 * 1024, 2.5);

        Assert.Equal("Copying 6 items", display.Title);
        Assert.Equal("1.07 GB of 1.46 GB", display.Summary);
        Assert.Equal("73%", display.Percent);
        Assert.Equal("7 of 12 files", display.FileSummary);
        Assert.Equal("2.5 files/s avg", display.FileRate);
        Assert.InRange(display.FileProgressPercent, 58.3, 58.4);
        Assert.Equal("file.bin", display.CurrentItemName);
        Assert.Equal(@"From: R:\Repos", display.From);
        Assert.Equal(@"To: V:\Stuff", display.To);
        Assert.Equal("50 MB/s", display.Speed);
        Assert.Contains("remaining", display.Eta, StringComparison.Ordinal);
        Assert.False(display.IsIndeterminate);
    }
    [Fact]
    public void TransferProgressFormatter_ClampsOverCompleteProgress()
    {
        var context = new TransferProgressContext(true, 1, @"R:\Repos", @"V:\Stuff");
        var update = new ProgressUpdate
        {
            OperationType = "move",
            Current = 125,
            Total = 100,
            CurrentFiles = 4,
            TotalFiles = 3,
            CurrentItem = @"R:\Repos\file.txt",
            Status = "running",
        };

        var display = TransferProgressFormatter.Format(context, update, bytesPerSecond: null, averageFilesPerSecond: null);

        Assert.Equal("Moving 1 item", display.Title);
        Assert.Equal(100, display.ProgressPercent);
        Assert.Equal("100%", display.Percent);
        Assert.Equal("100 B of 100 B", display.Summary);
        Assert.Equal(100, display.FileProgressPercent);
        Assert.Equal("3 of 3 files", display.FileSummary);
    }

    [Fact]
    public void TransferProgressFormatter_RunningCurrentItemDoesNotKeepCountingFiles()
    {
        var context = new TransferProgressContext(false, 1, @"V:\media\Movies", @"R:\");
        var update = new ProgressUpdate
        {
            OperationType = "copy",
            Current = 8UL * 1024 * 1024 * 1024,
            Total = 16UL * 1024 * 1024 * 1024,
            CurrentItem = @"V:\media\Movies\Forrest Gump (1994)\Forrest Gump (1994) Bluray-2160p Proper.mkv",
            Status = "running",
        };

        var display = TransferProgressFormatter.Format(context, update, bytesPerSecond: null, averageFilesPerSecond: null);

        Assert.Equal("Transferring files", display.FileSummary);
        Assert.Equal("Forrest Gump (1994) Bluray-2160p Proper.mkv", display.CurrentItemName);
    }

    [Fact]
    public void TransferProgressFormatter_FinalizingDoesNotLookStuckAtHundredPercent()
    {
        var context = new TransferProgressContext(false, 1, @"V:\media\Movies", @"R:\");
        var update = new ProgressUpdate
        {
            OperationType = "copy",
            Current = 17_955_743_243,
            Total = 17_955_743_243,
            CurrentItem = @"V:\media\Movies\Forrest Gump (1994)\Forrest Gump (1994) Bluray-2160p Proper.mkv",
            Status = "finalizing",
        };

        var display = TransferProgressFormatter.Format(context, update, 92 * 1024 * 1024, averageFilesPerSecond: null);

        Assert.Equal("Finishing copy", display.Title);
        Assert.Equal("Finishing", display.Percent);
        Assert.Equal("Finishing current file", display.FileSummary);
        Assert.Equal("Finishing file", display.FileRate);
        Assert.Equal("Finishing", display.Speed);
        Assert.Equal("Almost done", display.Eta);
        Assert.DoesNotContain("remaining", display.Eta, StringComparison.OrdinalIgnoreCase);
        Assert.False(display.IsIndeterminate);
        Assert.True(display.FileProgressIsIndeterminate);
    }

    /// <summary>
    /// A running task that does nothing but flush its files says so where its speed stands, and keeps the time
    /// remaining of the pace it had. A task in its last steps, a paused one and one that ended say what they said.
    /// </summary>
    [Fact]
    public void TransferProgressFormatter_SaysSavingToDiskInPlaceOfTheSpeed()
    {
        const ulong mb = 1024 * 1024;
        var context = new TransferProgressContext(false, 1, @"V:\media\Movies", @"R:\");
        ProgressUpdate Update(string status) => new()
        {
            OperationType = "copy",
            Current = 600 * mb,
            Total = 1000 * mb,
            Transferred = 600 * mb,
            Status = status,
        };

        var saving = TransferProgressFormatter.Format(context, Update("running"), 40 * mb, null, saving: true);
        Assert.Equal("Saving to disk", saving.Speed);
        Assert.Equal("Saving to disk", TransferProgressFormatter.SavingText);
        Assert.Equal("10s remaining", saving.Eta);
        Assert.Equal("60%", saving.Percent);
        Assert.Equal("600 MB of 1000 MB", saving.Summary);

        // Without a speed measured yet it says so as well, in place of "Calculating speed".
        var unmeasured = TransferProgressFormatter.Format(context, Update("running"), null, null, saving: true);
        Assert.Equal("Saving to disk", unmeasured.Speed);
        Assert.Equal("Estimating time", unmeasured.Eta);

        var writing = TransferProgressFormatter.Format(context, Update("running"), 40 * mb, null);
        Assert.Equal("40 MB/s", writing.Speed);

        Assert.Equal("Finishing", TransferProgressFormatter.Format(context, Update("finalizing"), 40 * mb, null, saving: true).Speed);
        Assert.Equal("", TransferProgressFormatter.Format(context, Update("paused"), null, null, saving: true).Speed);
        Assert.Equal("Complete", TransferProgressFormatter.Format(context, Update("completed"), null, null, saving: true).Speed);
    }

    /// <summary>
    /// The speed is rounded to a whole byte, not cut: one worked out a hair under 1 MB/s read "1024 KB/s".
    /// </summary>
    [Fact]
    public void TransferProgressFormatter_RoundsTheSpeedToAWholeByte()
    {
        var context = new TransferProgressContext(false, 1, @"V:\media\Movies", @"R:\");
        var update = new ProgressUpdate { OperationType = "copy", Current = 1, Total = 1000, Status = "running" };

        var display = TransferProgressFormatter.Format(context, update, (1024 * 1024) - 0.0001, null);

        Assert.Equal("1 MB/s", display.Speed);
    }

    [Fact]
    public void TransferProgressFormatter_CompletedZeroTotals_DoNotLookStuck()
    {
        var context = new TransferProgressContext(false, 1, @"R:\Empty", @"V:\Stuff");
        var update = new ProgressUpdate
        {
            OperationType = "copy",
            Status = "completed",
        };

        var display = TransferProgressFormatter.Format(context, update, bytesPerSecond: null, averageFilesPerSecond: null);

        Assert.Equal("Copy complete", display.Title);
        Assert.Equal("0 B transferred", display.Summary);
        Assert.Equal("0 files", display.FileSummary);
        Assert.Equal("Files complete", display.FileRate);
        Assert.False(display.IsIndeterminate);
        Assert.False(display.FileProgressIsIndeterminate);
    }

    [Fact]
    public void TransferProgressFormatter_CompletionReceiptIncludesDestinationWhenKnown()
    {
        Assert.Equal(@"Copied 3 items to V:\Stuff", TransferProgressFormatter.CompletionReceipt(false, 3, @"V:\Stuff"));
        Assert.Equal(@"Moved 1 item to R:\Inbox", TransferProgressFormatter.CompletionReceipt(true, 1, @"R:\Inbox"));
        Assert.Equal("Copied 2 items", TransferProgressFormatter.CompletionReceipt(false, 2, null));
    }

    [Fact]
    public void TransferProgressFormatter_SkippedReceiptIncludesDestinationWhenKnown()
    {
        Assert.Equal(@"Copy skipped for 3 items to V:\Stuff", TransferProgressFormatter.SkippedReceipt(false, 3, @"V:\Stuff"));
        Assert.Equal(@"Move skipped for 1 item to R:\Inbox", TransferProgressFormatter.SkippedReceipt(true, 1, @"R:\Inbox"));
        Assert.Equal("Copy skipped for 2 items", TransferProgressFormatter.SkippedReceipt(false, 2, null));
    }

    [Fact]
    public void TransferProgressFormatter_ErrorWithoutItem_DoesNotShowPreparing()
    {
        var context = new TransferProgressContext(false, 1, @"R:\Source", @"V:\Stuff");
        var update = new ProgressUpdate
        {
            OperationType = "copy",
            Status = "error",
            Error = "Failed to preserve file timestamps: Access is denied. (os error 5)",
        };

        var display = TransferProgressFormatter.Format(context, update, bytesPerSecond: null, averageFilesPerSecond: null);

        Assert.Equal("Copy failed", display.Title);
        Assert.Equal(update.Error, display.Summary);
        Assert.Equal("Transfer failed", display.CurrentItemName);
        Assert.Equal("", display.CurrentItemPath);
    }
}
