using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The queue of the Transfers window starts tasks by the drives they touch: one at a time on a hard disk, a
/// removable drive or an optical disc, two on anything else, and four in all. The file service says which
/// drives a task touches (<c>transfer_drives</c>).
/// </summary>
public class TransferDriveQueueTests
{
    private static int Limit(string key)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "transfer-limits.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        return fixture.RootElement.GetProperty(key).GetInt32();
    }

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

    private static TransferDrive Drive(string name, string kind) => new() { Id = "id:" + name, Kind = kind, Name = name };

    /// <summary>A queue that is told each task's drives from the first letters of its paths: "H" a hard disk, "S" an SSD, "U" a stick.</summary>
    private static TransferManagerViewModel QueueByLetters()
    {
        static TransferDrive Of(string path) => Drive(path[..3], path[0] switch
        {
            'H' or 'I' => "hdd",
            'U' => "removable",
            'O' => "optical",
            'N' => "network",
            'X' => "unknown",
            _ => "ssd",
        });

        return new TransferManagerViewModel
        {
            DriveResolver = (sources, destination, _) => Task.FromResult(
                sources.Append(destination).Select(Of).DistinctBy(drive => drive.Id).ToArray()),
        };
    }

    private static TransferOperationViewModel Copy(TransferManagerViewModel manager, Held held, string source, string destination) =>
        manager.Enqueue([source], destination, move: false, held.Runner);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    [Fact]
    public void FourTasksAreTheMostThatRunAtOnce()
    {
        Assert.Equal(4, Limit("defaultActive"));
        Assert.Equal(TransferManagerViewModel.DefaultMaxConcurrentTransfers, Limit("defaultActive"));
        Assert.Equal(Limit("defaultActive"), new TransferManagerViewModel().MaxConcurrentTransfers);
    }

    [Theory]
    [InlineData("hdd", 1)]
    [InlineData("removable", 1)]
    [InlineData("optical", 1)]
    [InlineData("ssd", 2)]
    [InlineData("network", 2)]
    [InlineData("unknown", 2)]
    [InlineData("", 2)]
    [InlineData("a kind of a later version", 2)]
    public void ADriveTakesOneTaskOrTwoByItsKind(string kind, int tasks)
    {
        Assert.Equal(tasks, TransferManagerViewModel.TasksAtOnceOn(Drive(@"E:\", kind)));
    }

    /// <summary>Two copies onto one hard disk make its head travel between them: the second waits, and says for what.</summary>
    [Fact]
    public Task TwoTasksOnOneHardDiskRunOneAfterTheOther() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        var held = new[] { new Held(), new Held(), new Held() };
        var first = Copy(manager, held[0], @"S:\a", @"H:\one");
        var second = Copy(manager, held[1], @"T:\b", @"H:\two");
        var elsewhere = Copy(manager, held[2], @"S:\c", @"T:\three");

        Assert.Equal(TransferOperationStatus.Running, first.Status);
        Assert.Equal(TransferOperationStatus.Queued, second.Status);
        Assert.Equal("Queued", second.StatusLabel);
        Assert.Equal(@"Queued behind another transfer on H:\", second.StatusDetailText);
        Assert.Equal("Drive busy", second.CurrentItemText);
        // A task on other drives does not wait behind it.
        Assert.Equal(TransferOperationStatus.Running, elsewhere.Status);

        held[0].Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => second.Status == TransferOperationStatus.Running);

        held[1].Release();
        held[2].Release();
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await elsewhere.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>A task waits for every drive it touches: the one it reads from as much as the one it writes to.</summary>
    [Fact]
    public Task ATaskWaitsForTheDriveItReadsFromToo() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        var held = new[] { new Held(), new Held() };
        var first = Copy(manager, held[0], @"H:\films", @"S:\one");
        var second = Copy(manager, held[1], @"H:\music", @"T:\two");

        Assert.Equal(TransferOperationStatus.Queued, second.Status);
        Assert.Equal(@"Queued behind another transfer on H:\", second.StatusDetailText);

        held[0].Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => second.Status == TransferOperationStatus.Running);
        held[1].Release();
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task AnSsdTakesTwoTasksAndAThirdWaits() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        var held = new[] { new Held(), new Held(), new Held() };
        var tasks = held.Select((hold, index) => Copy(manager, hold, $@"S:\src{index}", $@"S:\out{index}")).ToArray();

        Assert.Equal(TransferOperationStatus.Running, tasks[0].Status);
        Assert.Equal(TransferOperationStatus.Running, tasks[1].Status);
        Assert.Equal(TransferOperationStatus.Queued, tasks[2].Status);
        Assert.Equal(@"Queued behind another transfer on S:\", tasks[2].StatusDetailText);

        foreach (var hold in held) hold.Release();
        foreach (var task in tasks) await task.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>Whatever the drives, no more than four tasks run: each takes memory, threads and a share of the PC.</summary>
    [Fact]
    public Task NoMoreThanFourTasksRunWhateverTheirDrives() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        var held = Enumerable.Range(0, 5).Select(_ => new Held()).ToArray();
        var letters = "ABCDEFGJKL";
        var tasks = held.Select((hold, index) =>
            Copy(manager, hold, $@"{letters[index * 2]}:\src", $@"{letters[index * 2 + 1]}:\out")).ToArray();

        Assert.Equal(4, tasks.Count(task => task.Status == TransferOperationStatus.Running));
        Assert.Equal(TransferOperationStatus.Queued, tasks[4].Status);
        Assert.Equal("Waiting to start", tasks[4].StatusDetailText);

        foreach (var hold in held) hold.Release();
        foreach (var task in tasks) await task.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>A paused task does not use its drive: the next task on it starts.</summary>
    [Fact]
    public Task APausedTaskLeavesItsDriveToTheNext() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        var held = new[] { new Held(), new Held() };
        var first = Copy(manager, held[0], @"S:\a", @"U:\one");
        var second = Copy(manager, held[1], @"S:\b", @"U:\two");
        Assert.Equal(TransferOperationStatus.Queued, second.Status);
        first.SetOperationId("pass-1");
        first.ApplyProgress(new ProgressUpdate { OperationId = "pass-1", Status = "running" });

        manager.SetPaused(first, true);

        Assert.Equal(TransferOperationStatus.Running, second.Status);

        foreach (var hold in held) hold.Release();
        await first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await second.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>
    /// Without an answer about the drives (no file service to ask, or one that fails), tasks run two at a time,
    /// as they did before the queue knew about drives.
    /// </summary>
    [Fact]
    public Task WithoutAnAnswerTasksRunTwoAtATime() => FakeUiThread.Run(async () =>
    {
        foreach (var manager in new[]
        {
            new TransferManagerViewModel(),
            new TransferManagerViewModel { DriveResolver = (_, _, _) => throw new InvalidOperationException("pipe closed") },
            new TransferManagerViewModel { DriveResolver = (_, _, _) => Task.FromResult(Array.Empty<TransferDrive>()) },
        })
        {
            var held = new[] { new Held(), new Held(), new Held() };
            var tasks = held.Select((hold, index) => Copy(manager, hold, $@"C:\src{index}", $@"{"DEF"[index]}:\out")).ToArray();

            Assert.Equal(TransferOperationStatus.Running, tasks[0].Status);
            Assert.Equal(TransferOperationStatus.Running, tasks[1].Status);
            Assert.Equal(TransferOperationStatus.Queued, tasks[2].Status);
            Assert.Equal("Waiting to start", tasks[2].StatusDetailText);

            foreach (var hold in held) hold.Release();
            foreach (var task in tasks) await task.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    });

    /// <summary>
    /// Tasks that end at the same moment all end, and the queue starts the next ones. The queue is the window's
    /// and does its work on the window's thread, as here: a change that let it resume on another thread would race
    /// with itself and fail this test (as the tests did on CI while xUnit's context, which resumes awaits on
    /// several threads at once, drove the queue). A race shows rarely, so the test runs many rounds.
    /// </summary>
    [Fact]
    public Task TasksThatEndTogetherAllEndAndTheNextStart() => FakeUiThread.Run(async () =>
    {
        for (var round = 0; round < 3000; round++)
        {
            var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 4 };
            var held = Enumerable.Range(0, 8).Select(_ => new Held()).ToArray();
            var tasks = held.Select((hold, index) => Copy(manager, hold, $@"C:\src{index}", $@"{"DEFGJKLM"[index]}:\out")).ToArray();
            foreach (var hold in held) hold.Release();
            foreach (var task in tasks) await task.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    });

    /// <summary>A task starts once its drives are known, and is not kept waiting by a service that never answers.</summary>
    [Fact]
    public Task ATaskStartsWhenItsDrivesAreKnown() => FakeUiThread.Run(async () =>
    {
        var answer = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new TransferManagerViewModel { DriveResolver = (_, _, _) => answer.Task };
        var held = new Held();
        var task = Copy(manager, held, @"S:\a", @"H:\out");
        Assert.Equal(TransferOperationStatus.Queued, task.Status);

        answer.SetResult([Drive(@"H:\", "hdd")]);
        await WaitUntilAsync(() => task.Status == TransferOperationStatus.Running);

        // Cancelled while its drives are being asked about: it ends, and the late answer starts nothing.
        var late = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.DriveResolver = (_, _, _) => late.Task;
        var cancelled = Copy(manager, new Held(), @"S:\b", @"T:\out");
        manager.Cancel(cancelled);
        late.SetResult([Drive(@"T:\", "ssd")]);
        await Task.Delay(50);
        Assert.Equal(TransferOperationStatus.Cancelled, cancelled.Status);

        held.Release();
        await task.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public async Task TheRequestNamesThePathsAndItsAnswerIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.TransferDrivesAsync([@"D:\Films", @"D:\Music"], @"E:\Backup");
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new[]
            {
                new { id = @"d:\:data:1234", kind = "ssd", name = @"D:\" },
                new { id = @"e:\:stick:99", kind = "removable", name = @"E:\" },
            });
        var drives = await call;

        Assert.Equal("transfer_drives", request.Method);
        var parameters = Assert.IsType<System.Text.Json.JsonElement>(request.Params);
        Assert.Equal(@"D:\Music", parameters.GetProperty("sources")[1].GetString());
        Assert.Equal(@"E:\Backup", parameters.GetProperty("destination").GetString());
        Assert.Equal([@"D:\", @"E:\"], drives.Select(drive => drive.Name));
        Assert.Equal(["ssd", "removable"], drives.Select(drive => drive.Kind));
        Assert.Equal(@"e:\:stick:99", drives[1].Id);
    }

    /// <summary>The window gives the queue the file service to ask, and the app's file service passes the request on.</summary>
    [Fact]
    public async Task TheWindowLetsTheQueueAskTheFileService()
    {
        var ipc = new ConfigurableIpc
        {
            TransferDrivesHandler = (sources, destination, _) =>
                Task.FromResult(new[] { Drive(destination[..3], "hdd") }),
        };
        var service = new FileOperationService(ipc);
        var drives = await service.TransferDrivesAsync([@"D:\a"], @"H:\out");
        Assert.Equal(@"H:\", Assert.Single(drives).Name);

        var window = UiAuditSprint3Tests.Read("MainWindow.xaml.cs");
        Assert.Contains("_transfer.DriveResolver = ", window);
        Assert.Contains("TransferDrivesAsync(", window);
    }

    /// <summary>
    /// A paused task leaves its place in the queue to the next one, but the file service still holds it: the
    /// service runs eight tasks at most, paused ones included, and a ninth it is handed stands still without a
    /// word. The queue hands it no ninth, and the row says what it waits for.
    /// </summary>
    [Fact]
    public Task PausedTasksCountAgainstTheLimitOfTheFileService() => FakeUiThread.Run(async () =>
    {
        Assert.Equal(8, Limit("serviceSlots"));
        Assert.Equal(TransferManagerViewModel.ServiceTaskLimit, Limit("serviceSlots"));
        var manager = QueueByLetters();
        var held = Enumerable.Range(0, 10).Select(_ => new Held()).ToArray();
        // Ten copies, each within an SSD of its own: only the limits hold them back.
        var copies = held
            .Select((hold, index) => Copy(manager, hold, $@"{(char)('a' + index)}:\film.mkv", $@"{(char)('a' + index)}:\out"))
            .ToArray();
        await WaitUntilAsync(() => copies.Count(copy => copy.Status == TransferOperationStatus.Running) == 4);

        // Four are paused: the next four start, and the service holds eight.
        foreach (var copy in copies.Take(4))
        {
            manager.SetPaused(copy, true);
        }

        await WaitUntilAsync(() => copies.Count(copy => copy.Status == TransferOperationStatus.Running) == 8);

        // A fifth is paused: three run, and no ninth is started.
        manager.SetPaused(copies[4], true);
        await Task.Delay(50);
        Assert.Equal(8, copies.Count(copy => copy.Status == TransferOperationStatus.Running));
        Assert.Equal(TransferOperationStatus.Queued, copies[8].Status);
        Assert.Equal("Waiting for a running or paused transfer to end", copies[8].StatusDetailText);

        // One of them ends: the ninth takes its place.
        held[7].Release();
        await WaitUntilAsync(() => copies[8].Status == TransferOperationStatus.Running);
        Assert.Equal(TransferOperationStatus.Queued, copies[9].Status);

        foreach (var hold in held)
        {
            hold.Release();
        }

        await Task.WhenAll(copies.Select(copy => copy.CompletionTask));
    });

    [Fact]
    public Task TheFirstCurrentBlockerExplainsTheWaitAndIndependentJobsPassIt() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        manager.MaxConcurrentTransfers = 1;
        var held = new Held();
        var first = Copy(manager, held, @"H:\in", @"H:\out");
        var lookup = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = manager.DriveResolver;
        manager.DriveResolver = (_, _, _) => lookup.Task;
        var overlap = Copy(manager, held, @"H:\second", @"H:\out\child");
        manager.DriveResolver = resolver;
        Assert.Equal("Checking transfer drives…", overlap.StatusDetailText);
        manager.SetPaused(overlap, true);
        Assert.Equal("Paused before starting", overlap.StatusDetailText);
        lookup.SetResult([Drive(@"H:\", "hdd")]);
        await WaitUntilAsync(() => overlap.Drives is not null);
        Assert.False(overlap.IsWaitingForDestination);
        Assert.Equal("Paused before starting", overlap.StatusDetailText);
        manager.SetPaused(overlap, false);
        Assert.True(overlap.IsWaitingForDestination);
        Assert.Equal("Waiting for another transfer to finish", overlap.StatusDetailText);

        var busy = Copy(manager, held, @"H:\third", @"H:\elsewhere");
        var independent = Copy(manager, held, @"S:\next", @"T:\independent");
        var later = Copy(manager, held, @"U:\last", @"V:\later");
        Assert.Equal(@"Queued behind another transfer on H:\", busy.StatusDetailText);
        Assert.Equal("Waiting to start", independent.StatusDetailText);
        manager.MaxConcurrentTransfers = 2;
        Assert.Equal(TransferOperationStatus.Running, independent.Status);
        Assert.Equal(TransferOperationStatus.Queued, later.Status);
        manager.SetPaused(first, true);
        Assert.True(overlap.IsWaitingForDestination);
        Assert.Equal(TransferOperationStatus.Running, busy.Status);
        Assert.Equal(TransferOperationStatus.Queued, later.Status);
        held.Release();
        await Task.WhenAll(manager.Operations.Select(op => op.CompletionTask)).WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task SynchronousCompletionsDrainInOrderEvenWhenAStatusObserverEnqueuesMore() => FakeUiThread.Run(async () =>
    {
        var manager = QueueByLetters();
        manager.MaxConcurrentTransfers = 1;
        var held = new Held();
        Copy(manager, held, @"H:\in", @"H:\out");
        var started = new List<int>();
        TransferOperationViewModel Add(int id) => manager.Enqueue([$@"S:\{id}"], $@"T:\{id}", false, (_, _) =>
        {
            started.Add(id);
            return Task.FromResult(TransferOperationStatus.Completed);
        });
        var first = Add(0);
        first.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(first.Status) && first.Status == TransferOperationStatus.Running) Add(32);
        };
        for (var i = 1; i < 32; i++) Add(i);
        held.Release();
        await WaitUntilAsync(() => manager.ActiveCount == 0 && manager.QueuedCount == 0);
        Assert.Equal(Enumerable.Range(0, 33), started);
        Assert.All(manager.Operations, job => Assert.Equal(TransferOperationStatus.Completed, job.Status));
    });

    [Fact]
    public Task DriveLookupDeadlineCancelsTheRequestEvenWhenTheProviderNeverAnswers() => FakeUiThread.Run(async () =>
    {
        var lookup = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken serviceToken = default;
        var manager = new TransferManagerViewModel
        {
            DriveResolver = (_, _, token) =>
            {
                serviceToken = token;
                return lookup.Task;
            },
        };
        var work = new Held();
        var operation = Copy(manager, work, @"S:\a", @"H:\out");
        Assert.Equal("Checking transfer drives…", operation.StatusDetailText);
        Assert.True(serviceToken.CanBeCanceled);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (operation.Status == TransferOperationStatus.Queued)
            await Task.Delay(25, timeout.Token);
        Assert.True(serviceToken.IsCancellationRequested);
        Assert.Equal(TransferOperationStatus.Running, operation.Status);
        Assert.Empty(operation.Drives!);
        work.Release();
        Assert.Equal(TransferOperationStatus.Completed, await operation.CompletionTask.WaitAsync(timeout.Token));
        lookup.SetException(new IOException("Late service failure"));
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("restart")]
    [InlineData("close")]
    public Task EndingAQueuedJobCancelsDriveLookupWithoutStartingTheRunner(string action) => FakeUiThread.Run(async () =>
    {
        var lookup = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken serviceToken = default;
        var manager = new TransferManagerViewModel
        {
            DriveResolver = (_, _, token) =>
            {
                serviceToken = token;
                return lookup.Task;
            },
        };
        var started = false;
        var operation = manager.Enqueue([@"S:\a"], @"H:\out", false, (_, _) =>
        {
            started = true;
            return Task.FromResult(TransferOperationStatus.Completed);
        });
        manager.SetPaused(operation, true);
        if (action == "cancel") manager.Cancel(operation);
        if (action == "restart") Assert.Equal(1, manager.ResetForServiceRestart());
        if (action == "close") manager.Reset();
        Assert.True(serviceToken.IsCancellationRequested);
        lookup.SetResult([Drive(@"H:\", "hdd")]);
        await Task.Yield();
        Assert.Null(operation.Drives);
        Assert.False(started);
        Assert.Equal(action == "restart" ? TransferOperationStatus.Failed : TransferOperationStatus.Cancelled,
            await operation.CompletionTask);
    });
}
