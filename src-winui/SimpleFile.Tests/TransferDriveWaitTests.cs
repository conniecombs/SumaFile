using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A transfer whose drive dropped out waits for it (the file service reports the status <c>waiting</c>, with the
/// drive in place of a file). The row says so and shows no speed, and the wait is no part of the speed after it.
/// </summary>
public class TransferDriveWaitTests
{
    private const ulong Mb = 1024 * 1024;

    private static ProgressUpdate Update(string status, ulong done, string item = @"D:\Films\holiday.mkv") => new()
    {
        OperationId = "pass-1",
        OperationType = "copy",
        Current = done,
        Transferred = done,
        Total = 200 * Mb,
        CurrentItem = item,
        Status = status,
    };

    private static (TransferManagerViewModel Manager, TransferOperationViewModel Row, TaskCompletionSource Release) Start(Func<DateTimeOffset> now)
    {
        var manager = new TransferManagerViewModel(now);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.Enqueue([@"D:\Films"], @"E:\Backup", move: false, async (_, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return TransferOperationStatus.Completed;
        });
        row.SetOperationId("pass-1");
        return (manager, row, release);
    }

    [Fact]
    public Task ARowThatWaitsForItsDriveSaysWhichAndShowsNoSpeed() => FakeUiThread.Run(async () =>
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var (manager, row, release) = Start(() => now);
        row.ApplyProgress(Update("running", 0));
        now = now.AddSeconds(1);
        row.ApplyProgress(Update("running", 20 * Mb));
        Assert.Equal("20 MB of 200 MB · 20 MB/s · 9s remaining", row.StatusDetailText);

        row.ApplyProgress(Update("waiting", 20 * Mb, @"E:\"));

        Assert.True(row.IsWaitingForDrive);
        Assert.Equal(TransferOperationStatus.Running, row.Status);
        Assert.Equal("Waiting for drive", row.StatusLabel);
        Assert.Equal(@"Waiting for E:\ to come back", row.CurrentItemText);
        Assert.Equal("", row.CurrentItemSuffix);
        Assert.Equal("20 MB of 200 MB", row.StatusDetailText);
        Assert.False(row.IsPaused);
        // It still holds its place in the queue, and can be paused or cancelled.
        Assert.True(row.CanCancel);
        Assert.True(row.CanPause);
        Assert.Equal(0, manager.PausedCount);

        // The minute it waited is no part of the speed.
        now = now.AddSeconds(60);
        row.ApplyProgress(Update("running", 20 * Mb));
        Assert.False(row.IsWaitingForDrive);
        Assert.Equal("Running", row.StatusLabel);
        Assert.Equal("Calculating speed", row.SpeedText);
        now = now.AddSeconds(1);
        row.ApplyProgress(Update("running", 40 * Mb));
        Assert.Equal("40 MB of 200 MB · 20 MB/s · 8s remaining", row.StatusDetailText);

        release.SetResult();
        await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(row.IsWaitingForDrive);
    });

    /// <summary>A share is named as the user names it, and a wait that names no drive still says what it is.</summary>
    [Theory]
    [InlineData(@"\\nas\media\", @"Waiting for \\nas\media to come back")]
    [InlineData(@"E:\", @"Waiting for E:\ to come back")]
    [InlineData("", "Waiting for a drive to come back")]
    public void TheDriveIsNamedAsTheUserNamesIt(string drive, string line)
    {
        var display = TransferProgressFormatter.Format(
            new TransferProgressContext(false, 1, @"D:\", @"E:\Backup"),
            Update("waiting", 20 * Mb, drive),
            null,
            null,
            null);

        Assert.Equal(line, display.CurrentItemName);
        Assert.Equal("", display.Speed);
        Assert.Equal("", display.Eta);
        Assert.False(display.IsIndeterminate);
    }

    /// <summary>Paused while it waits, the row says Paused: that is what the user did last.</summary>
    [Fact]
    public Task ARowPausedWhileItWaitsSaysPaused() => FakeUiThread.Run(async () =>
    {
        var (manager, row, release) = Start(() => DateTimeOffset.UtcNow);
        row.ApplyProgress(Update("running", 0));
        row.ApplyProgress(Update("waiting", 0, @"E:\"));

        row.ApplyProgress(Update("paused", 0));

        Assert.True(row.IsPaused);
        Assert.False(row.IsWaitingForDrive);
        Assert.Equal("Paused", row.StatusLabel);
        Assert.Equal(1, manager.PausedCount);

        // Resuming while the volume is absent must expose the original wait again.
        row.ApplyProgress(Update("waiting", 0, @"E:\"));
        Assert.False(row.IsPaused);
        Assert.True(row.IsWaitingForDrive);
        Assert.True(row.CanCancel);
        Assert.Equal(0, manager.PausedCount);

        release.SetResult();
        await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task LateDriveEventsCannotChangeTheNextPassOrACompletedRow() => FakeUiThread.Run(async () =>
    {
        var (_, row, release) = Start(() => DateTimeOffset.UtcNow);
        row.ApplyProgress(Update("waiting", 0, @"E:\"));
        Assert.True(row.IsWaitingForDrive);

        row.PassEnded();
        Assert.False(row.IsWaitingForDrive);
        row.SetOperationId("pass-2");
        row.ApplyProgress(new ProgressUpdate
        {
            OperationId = "pass-2", OperationType = "copy", Status = "running",
            Current = Mb, Total = 2 * Mb, CurrentItem = @"D:\Films\next.mkv",
        });
        row.ApplyProgress(Update("waiting", 0, @"E:\"));
        Assert.Equal("Running", row.StatusLabel);
        Assert.Equal("next.mkv", row.CurrentItemText);
        Assert.Equal(50d, row.ProgressPercent);

        release.SetResult();
        await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        row.ApplyProgress(new ProgressUpdate { OperationId = "pass-2", Status = "waiting", CurrentItem = @"E:\" });
        Assert.False(row.IsWaitingForDrive);
        Assert.Equal(TransferOperationStatus.Completed, row.Status);
    });
}
