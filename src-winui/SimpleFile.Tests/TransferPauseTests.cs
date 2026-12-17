using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Pause and Resume of a running transfer, as the row and the queue of the Transfers window have them. The file
/// service does the pausing (<c>pause_operation</c>); the row follows what the service says.
/// </summary>
public class TransferPauseTests
{
    private const ulong Mb = 1024 * 1024;

    private sealed class Held
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TransferOperationRunner Runner => async (_, cancellationToken) =>
        {
            await _release.Task.WaitAsync(cancellationToken);
            return TransferOperationStatus.Completed;
        };

        public void Release() => _release.TrySetResult();
    }

    private static ProgressUpdate Update(string id, string status, ulong done, ulong total = 100 * Mb) => new()
    {
        OperationId = id,
        OperationType = "copy",
        Current = done,
        Transferred = done,
        Total = total,
        CurrentItem = @"V:\Movies\movie.mkv",
        Status = status,
    };

    /// <summary>A copy that runs and has reported its first progress, so that it can be paused.</summary>
    private static TransferOperationViewModel Running(TransferManagerViewModel manager, Held held, string id, string destination = @"R:\Movies")
    {
        var operation = manager.Enqueue([@"V:\Movies\movie.mkv"], destination, move: false, held.Runner);
        operation.SetOperationId(id);
        operation.ApplyProgress(Update(id, "running", 0));
        return operation;
    }

    [Fact]
    public Task APausedRowSaysSoAndShowsNoSpeedOrTimeLeft() => FakeUiThread.Run(async () =>
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var manager = new TransferManagerViewModel(() => now);
        var held = new Held();
        var operation = Running(manager, held, "pass-1");
        now = now.AddSeconds(1);
        operation.ApplyProgress(Update("pass-1", "running", 50 * Mb));
        Assert.Equal("Running", operation.StatusLabel);
        Assert.Equal("50 MB of 100 MB · 50 MB/s · 1s remaining", operation.StatusDetailText);
        Assert.False(operation.IsPaused);
        Assert.Equal("Pause", operation.PauseLabel);

        operation.ApplyProgress(Update("pass-1", "paused", 52 * Mb));

        Assert.True(operation.IsPaused);
        Assert.Equal(TransferOperationStatus.Running, operation.Status);
        Assert.Equal("Paused", operation.StatusLabel);
        Assert.Equal("52 MB of 100 MB", operation.StatusDetailText);
        Assert.Equal("Resume", operation.PauseLabel);
        Assert.Equal(52, operation.ProgressPercent);
        Assert.False(operation.IsIndeterminate);
        // The row can still be cancelled, and its file is still named.
        Assert.True(operation.CanCancel);
        Assert.EndsWith("movie.mkv", operation.CurrentItemText, StringComparison.Ordinal);

        operation.ApplyProgress(Update("pass-1", "running", 52 * Mb));

        Assert.False(operation.IsPaused);
        Assert.Equal("Running", operation.StatusLabel);
        Assert.Equal("Pause", operation.PauseLabel);

        held.Release();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(operation.IsPaused);
        Assert.False(operation.CanPause);
    });

    /// <summary>
    /// The minute a task was paused is not part of its speed: measured over it, the speed would read a sixtieth
    /// of what the drive does, and the time left sixty times too long.
    /// </summary>
    [Fact]
    public Task ThePauseIsLeftOutOfTheSpeedAndTheTimeLeft() => FakeUiThread.Run(async () =>
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var manager = new TransferManagerViewModel(() => now);
        var held = new Held();
        var operation = Running(manager, held, "pass-1", @"R:\Out");
        now = now.AddSeconds(1);
        operation.ApplyProgress(Update("pass-1", "running", 20 * Mb, 200 * Mb));
        Assert.Equal("20 MB of 200 MB · 20 MB/s · 9s remaining", operation.StatusDetailText);

        operation.ApplyProgress(Update("pass-1", "paused", 20 * Mb, 200 * Mb));
        now = now.AddSeconds(60);
        operation.ApplyProgress(Update("pass-1", "running", 20 * Mb, 200 * Mb));
        Assert.Equal("Calculating speed", operation.SpeedText);
        now = now.AddSeconds(1);
        operation.ApplyProgress(Update("pass-1", "running", 40 * Mb, 200 * Mb));

        Assert.Equal("40 MB of 200 MB · 20 MB/s · 8s remaining", operation.StatusDetailText);

        held.Release();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>
    /// The service knows a task from when its pass begins. Until the pass has reported, the row offers no Pause:
    /// the service would answer that there is no such task.
    /// </summary>
    [Fact]
    public Task ARowCanBePausedOnceItsPassHasReported() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var held = new Held();
        var waiting = new Held();
        var operation = manager.Enqueue([@"C:\a.bin"], @"D:\out", move: false, held.Runner);
        var queued = manager.Enqueue([@"C:\b.bin"], @"E:\out", move: false, waiting.Runner);
        var external = manager.EnqueueExternal("Uploading 1 item", "", waiting.Runner);

        Assert.False(operation.CanPause, "it runs, and has no pass yet");
        operation.SetOperationId("pass-1");
        Assert.False(operation.CanPause, "its pass has not reported");
        operation.ApplyProgress(Update("pass-1", "running", 0));
        Assert.True(operation.CanPause);
        Assert.Equal(@"Pause: Copy 1 item to D:\out", operation.PauseAutomationName);

        // A second pass (a retry) is a new task for the service.
        operation.SetOperationId("pass-2");
        Assert.False(operation.CanPause);
        operation.ApplyProgress(Update("pass-2", "finalizing", 100 * Mb));
        Assert.True(operation.CanPause);
        operation.ApplyProgress(Update("pass-2", "paused", 100 * Mb));
        Assert.True(operation.CanPause, "a paused row offers Resume");
        Assert.Equal(@"Resume: Copy 1 item to D:\out", operation.PauseAutomationName);

        Assert.Equal(TransferOperationStatus.Running, queued.Status);
        Assert.False(queued.CanPause, "the next job started and has not reported yet");
        external.ApplyProgress(Update(external.OperationId ?? "x", "running", 1));
        Assert.False(external.CanPause, "a plugin's row is not the service's task");

        manager.Cancel(operation);
        Assert.False(operation.CanPause, "a row that is being cancelled is not paused");
        held.Release();
        waiting.Release();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await queued.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>
    /// A paused task does not hold up the queue: the next one starts. A resumed task goes on at once, also when
    /// that puts one more task to work than the queue starts on its own.
    /// </summary>
    [Fact]
    public Task APausedTaskLeavesItsPlaceToTheNextAndAResumedOneNeverWaits() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 2 };
        var held = new[] { new Held(), new Held(), new Held(), new Held() };
        var first = Running(manager, held[0], "one", @"D:\one");
        var second = Running(manager, held[1], "two", @"E:\two");
        var third = manager.Enqueue([@"C:\c.bin"], @"F:\three", move: false, held[2].Runner);
        Assert.Equal(TransferOperationStatus.Queued, third.Status);
        Assert.Equal("2 active, 1 queued", manager.HeaderText);

        manager.SetPaused(first, true);

        Assert.True(first.IsPaused);
        Assert.Equal(TransferOperationStatus.Running, third.Status);
        Assert.Equal(1, manager.PausedCount);
        Assert.Equal("3 active (1 paused), 0 queued", manager.HeaderText);

        manager.SetPaused(first, false);
        var fourth = manager.Enqueue([@"C:\d.bin"], @"G:\four", move: false, held[3].Runner);

        Assert.False(first.IsPaused);
        Assert.Equal(TransferOperationStatus.Running, first.Status);
        Assert.Equal(TransferOperationStatus.Queued, fourth.Status);
        Assert.Equal("3 active, 1 queued", manager.HeaderText);

        // The queue starts the next task only when it is back under its number.
        held[1].Release();
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => manager.ActiveCount == 2);
        await Task.Delay(50);
        Assert.Equal(TransferOperationStatus.Queued, fourth.Status);
        held[0].Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => fourth.Status == TransferOperationStatus.Running);

        held[2].Release();
        held[3].Release();
        await third.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await fourth.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, manager.PausedCount);
    });

    /// <summary>A task whose destination a paused task is writing into still waits for it.</summary>
    [Fact]
    public Task ATaskIntoThePausedTasksFolderStillWaits() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 2 };
        var held = new[] { new Held(), new Held() };
        var first = Running(manager, held[0], "one", @"R:\Dest");
        manager.SetPaused(first, true);

        var into = manager.Enqueue([@"C:\b.bin"], @"R:\Dest\Sub", move: false, held[1].Runner);

        Assert.Equal(TransferOperationStatus.Queued, into.Status);
        Assert.True(into.IsWaitingForDestination);

        held[0].Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => into.Status == TransferOperationStatus.Running);
        held[1].Release();
        await into.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>
    /// The button asks the service. The row is paused when the service says that it paused the task, and stays
    /// as it is when the service knows no such task; a resume clears the row whatever the answer, because a task
    /// the service no longer has is not paused either.
    /// </summary>
    [Fact]
    public Task TheButtonAsksTheServiceAndTheRowFollowsItsAnswer() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var held = new Held();
        var operation = Running(manager, held, "pass-1");
        var asked = new List<string>();
        var answer = true;
        Task<bool> Pause(string id, CancellationToken _) { asked.Add("pause " + id); return Task.FromResult(answer); }
        Task<bool> Resume(string id, CancellationToken _) { asked.Add("resume " + id); return Task.FromResult(answer); }

        answer = false;
        await manager.TogglePauseAsync(operation, Pause, Resume);
        Assert.False(operation.IsPaused);

        answer = true;
        await manager.TogglePauseAsync(operation, Pause, Resume);
        Assert.True(operation.IsPaused);

        answer = false;
        await manager.TogglePauseAsync(operation, Pause, Resume);
        Assert.False(operation.IsPaused);

        Assert.Equal(["pause pass-1", "pause pass-1", "resume pass-1"], asked);

        // A row that cannot be paused asks nobody.
        held.Release();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.TogglePauseAsync(operation, Pause, Resume);
        Assert.Equal(3, asked.Count);
    });

    /// <summary>A service that fails leaves the row as it was, and the caller hears of it.</summary>
    [Fact]
    public Task AServiceThatFailsLeavesTheRowAsItWas() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel();
        var held = new Held();
        var operation = Running(manager, held, "pass-1");
        static Task<bool> Broken(string id, CancellationToken _) => throw new InvalidOperationException("pipe closed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.TogglePauseAsync(operation, Broken, Broken));

        Assert.False(operation.IsPaused);
        held.Release();
        await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public async Task TheRequestsNameTheTaskAndTheirAnswerIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var pausing = client.PauseOperationAsync("pass-7");
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, true);
        Assert.True(await pausing);
        Assert.Equal("pause_operation", request.Method);
        Assert.Equal("pass-7", Assert.IsType<System.Text.Json.JsonElement>(request.Params).GetProperty("operationId").GetString());

        var resuming = client.ResumeOperationAsync("pass-7");
        request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, false);
        Assert.False(await resuming);
        Assert.Equal("resume_operation", request.Method);
        Assert.Equal("pass-7", Assert.IsType<System.Text.Json.JsonElement>(request.Params).GetProperty("operationId").GetString());
    }

    /// <summary>The app's file service passes both requests through.</summary>
    [Fact]
    public async Task TheFileServicePassesThemThrough()
    {
        var asked = new List<string>();
        var ipc = new ConfigurableIpc
        {
            PauseOperationHandler = (id, _) => { asked.Add("pause " + id); return Task.FromResult(true); },
            ResumeOperationHandler = (id, _) => { asked.Add("resume " + id); return Task.FromResult(false); },
        };
        var service = new FileOperationService(ipc);

        Assert.True(await service.PauseOperationAsync("pass-1"));
        Assert.False(await service.ResumeOperationAsync("pass-1"));
        Assert.Equal(["pause pass-1", "resume pass-1"], asked);
    }

    /// <summary>
    /// The window is WinUI code that cannot run in a test, so this reads it: each row has a Pause button beside
    /// Cancel, named for a screen reader, and the main window sends it to the queue with the file service.
    /// </summary>
    [Fact]
    public void TheTransfersWindowHasThePauseButtonAndTheMainWindowWiresIt()
    {
        var xaml = UiAuditSprint3Tests.Read("TransferProgressWindow.xaml");
        var pause = xaml.IndexOf("Click=\"OnPauseOperationClicked\"", StringComparison.Ordinal);
        var cancel = xaml.IndexOf("Click=\"OnCancelOperationClicked\"", StringComparison.Ordinal);
        Assert.True(pause > 0 && pause < cancel, "Pause comes before Cancel in the row, and in the Tab order");
        var button = xaml[xaml.LastIndexOf("<Button", pause, StringComparison.Ordinal)..xaml.IndexOf("</Button>", pause, StringComparison.Ordinal)];
        Assert.Contains("AutomationProperties.Name=\"{Binding PauseAutomationName}\"", button);
        Assert.Contains("IsEnabled=\"{Binding CanPause}\"", button);
        Assert.Contains("Tag=\"{Binding}\"", button);
        Assert.Contains("Text=\"{Binding PauseLabel}\"", button);
        Assert.Contains("Glyph=\"{Binding PauseGlyph}\"", button);

        var window = UiAuditSprint3Tests.Read("TransferProgressWindow.xaml.cs");
        Assert.Contains("public event Action<TransferOperationViewModel>? PauseRequested;", window);
        Assert.Contains("PauseRequested?.Invoke(operation);", window);

        var wiring = UiAuditSprint3Tests.Read("MainWindow.FileOperations.cs");
        Assert.Equal(1, Count(wiring, "window.PauseRequested += OnTransferPauseRequested;"));
        // Taken off again wherever the window's other handlers are.
        Assert.Equal(Count(wiring, "window.CancelRequested -= OnFileProgressCancelRequested;"), Count(wiring, "window.PauseRequested -= OnTransferPauseRequested;"));
        Assert.Contains("_transfer.TogglePauseAsync(operation, fileOps.PauseOperationAsync, fileOps.ResumeOperationAsync)", wiring);
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    /// <summary>
    /// Between two passes (while the prompt about failed files is open) there is no task in the file service to
    /// pause: the button is off, instead of sending a request the service answers "no such task" to.
    /// </summary>
    [Fact]
    public void ARowCannotBePausedBetweenTwoPasses()
    {
        var manager = new TransferManagerViewModel();
        var held = new Held();
        var operation = Running(manager, held, "pass-1");
        Assert.True(operation.CanPause);

        operation.PassEnded();

        Assert.False(operation.CanPause);
        Assert.False(operation.IsPaused);
        Assert.Equal(TransferOperationStatus.Running, operation.Status);

        // The next pass can be paused once it has reported.
        operation.SetOperationId("pass-2");
        Assert.False(operation.CanPause);
        operation.ApplyProgress(Update("pass-2", "running", 0));
        Assert.True(operation.CanPause);
        held.Release();
    }

    [Fact]
    public Task AHeldJobDoesNotStartAfterDriveResolutionOrBlockAnotherJob() => FakeUiThread.Run(async () =>
    {
        var blocked = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1, DriveResolver = (_, _, _) => blocked.Task };
        int starts = 0;
        var held = manager.Enqueue([@"C:\a"], @"D:\out", true, (_, _) =>
        {
            starts++;
            return Task.FromResult(TransferOperationStatus.Completed);
        });
        static Task<bool> NoService(string id, CancellationToken token) => throw new InvalidOperationException(id);
        Assert.True(held.CanPause);
        await manager.TogglePauseAsync(held, NoService, NoService);
        Assert.Equal("Paused in queue", held.StatusLabel);
        Assert.True(held.IsPaused);
        Assert.Contains("1 queued (1 paused)", manager.HeaderText);
        var second = manager.Enqueue([@"C:\b"], @"E:\second", false, (_, _) =>
            Task.FromResult(TransferOperationStatus.Completed));
        blocked.SetResult([]);
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, starts);
        Assert.Equal(1, manager.HeldCount);
        Assert.Equal(0, manager.ActiveCount);
        Assert.Equal(TransferOperationStatus.Queued, held.Status);
        await manager.TogglePauseAsync(held, NoService, NoService);
        Assert.Equal(TransferOperationStatus.Completed, await held.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, starts);
        Assert.Equal(0, manager.HeldCount);
    });

    [Fact]
    public Task ResetAndCancelNeverRunAJobHeldInTheQueue() => FakeUiThread.Run(async () =>
    {
        var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
        var running = new Held();
        var first = manager.Enqueue([@"C:\a"], @"D:\one", false, running.Runner);
        int starts = 0;
        TransferOperationViewModel Add() => manager.Enqueue([@"C:\b"], @"E:\two", false, (_, _) =>
        {
            starts++;
            return Task.FromResult(TransferOperationStatus.Completed);
        });
        var cancelled = Add();
        manager.SetPaused(cancelled, true);
        manager.Cancel(cancelled);
        Assert.Equal(TransferOperationStatus.Cancelled, await cancelled.CompletionTask);
        var held = Add();
        manager.SetPaused(held, true);
        var heldToo = Add();
        manager.SetPaused(heldToo, true);
        running.Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, manager.HeldCount);
        manager.Reset();
        Assert.Equal(0, starts);
        Assert.True(held.EndedByReset && heldToo.EndedByReset);
        Assert.Equal(0, manager.HeldCount);
    });
}
