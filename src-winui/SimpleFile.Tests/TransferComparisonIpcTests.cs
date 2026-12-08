using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// <c>compare_with_progress</c>: the app asks the file service to compare a selection with a folder, through
/// their subfolders, without copying anything.
/// </summary>
public class TransferComparisonIpcTests
{
    [Fact]
    public async Task TheRequestNamesWhatIsComparedAndItsAnswerIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.CompareWithProgressAsync([@"D:\Photos\2019"], @"\\nas\photos", "compare-1");
        var request = await server.ReadRequestAsync();
        object Class(ulong files, ulong bytes, params string[] examples) => new { files, bytes, examples };
        var counts = new
        {
            missing = Class(3, 300, @"D:\Photos\2019\a.jpg"),
            differentSize = Class(1, 10),
            otherTime = Class(2, 20),
            same = Class(7000, 9_000_000_000UL),
            inTheWay = Class(0, 0),
            onlyThere = Class(4, 40, @"\\nas\photos\2019\old.jpg"),
            foldersOnlyThere = 2,
            unreadable = new { folders = 1, first = @"D:\Photos\2019\locked: access denied" },
        };
        await server.SendResultAsync(
            request.Id,
            new
            {
                items = new[] { new { source = @"D:\Photos\2019", destination = @"\\nas\photos\2019", counts } },
                total = counts,
                folders = 12,
                files = 7006,
            });
        var result = await call;

        Assert.Equal("compare_with_progress", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal(@"D:\Photos\2019", parameters.GetProperty("sources")[0].GetString());
        Assert.Equal(@"\\nas\photos", parameters.GetProperty("destination").GetString());
        Assert.Equal("compare-1", parameters.GetProperty("operationId").GetString());

        Assert.Equal(12UL, result.Folders);
        Assert.Equal(7006UL, result.Files);
        var item = Assert.Single(result.Items);
        Assert.Equal(@"D:\Photos\2019", item.Source);
        Assert.Equal(@"\\nas\photos\2019", item.Destination);
        Assert.Equal(3UL, item.Counts.Missing.Files);
        Assert.Equal(300UL, item.Counts.Missing.Bytes);
        Assert.Equal([@"D:\Photos\2019\a.jpg"], item.Counts.Missing.Examples);
        Assert.Equal(1UL, item.Counts.DifferentSize.Files);
        Assert.Equal(2UL, item.Counts.OtherTime.Files);
        Assert.Equal(9_000_000_000UL, item.Counts.Same.Bytes);
        Assert.Equal(0UL, item.Counts.InTheWay.Files);
        Assert.Equal(4UL, item.Counts.OnlyThere.Files);
        Assert.Equal(2UL, item.Counts.FoldersOnlyThere);
        Assert.Equal(1UL, item.Counts.Unreadable.Folders);
        Assert.Equal(@"D:\Photos\2019\locked: access denied", item.Counts.Unreadable.First);
        Assert.Equal(7000UL, result.Total.Same.Files);
    }

    /// <summary>A comparison in which every folder could be read has no first unreadable folder.</summary>
    [Fact]
    public void AnAnswerWithoutAnUnreadableFolderIsRead()
    {
        var result = JsonSerializer.Deserialize<TransferComparison>(
            """{"items":[],"total":{"missing":{"files":0,"bytes":0,"examples":[]},"differentSize":{"files":0,"bytes":0,"examples":[]},"otherTime":{"files":0,"bytes":0,"examples":[]},"same":{"files":0,"bytes":0,"examples":[]},"inTheWay":{"files":0,"bytes":0,"examples":[]},"onlyThere":{"files":0,"bytes":0,"examples":[]},"foldersOnlyThere":0,"unreadable":{"folders":0,"first":null}},"folders":0,"files":0}""")!;

        Assert.Null(result.Total.Unreadable.First);
        Assert.Empty(result.Items);
    }

    /// <summary>
    /// The file service gives the comparison an ID, says it before the first event can arrive, and hands on the
    /// progress and the tuning of that comparison only.
    /// </summary>
    [Fact]
    public async Task TheFileServiceTellsTheProgressOfItsOwnComparison()
    {
        ConfigurableIpc ipc = null!;
        var asked = new List<string>();
        ipc = new ConfigurableIpc
        {
            CompareWithProgressHandler = (sources, destination, operationId, _) =>
            {
                asked.Add($"{string.Join("|", sources)} -> {destination}");
                ipc.Emit(Protocol.OperationProgressEvent, new ProgressUpdate { OperationId = "another", CurrentFiles = 99 });
                ipc.Emit(Protocol.OperationProgressEvent, new ProgressUpdate { OperationId = operationId!, OperationType = "compare", CurrentFiles = 5 });
                ipc.Emit(Protocol.TransferTuningEvent, new TuningUpdate { OperationId = "another", ScanSource = 1 });
                ipc.Emit(Protocol.TransferTuningEvent, new TuningUpdate { OperationId = operationId!, ScanSource = 8 });
                return Task.FromResult(new TransferComparison { Files = 5 });
            },
        };
        var service = new FileOperationService(ipc);
        var started = new List<string>();
        var progress = new List<ProgressUpdate>();
        var tuning = new List<TuningUpdate>();

        var result = await service.CompareAsync(
            [@"D:\a", @"D:\b"], @"E:\out", new Immediate<ProgressUpdate>(progress.Add), started.Add,
            CancellationToken.None, new Immediate<TuningUpdate>(tuning.Add));

        Assert.Equal(5UL, result.Files);
        Assert.Equal([@"D:\a|D:\b -> E:\out"], asked);
        var id = Assert.Single(started);
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Equal(5UL, Assert.Single(progress).CurrentFiles);
        Assert.Equal(id, progress[0].OperationId);
        Assert.Equal(8, Assert.Single(tuning).ScanSource);
        // Nothing listens once the comparison has answered.
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.OperationProgressEvent));
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.TransferTuningEvent));
    }

    /// <summary>
    /// Cancel asks the service to stop that comparison and waits for its answer, so that nothing is still read
    /// when the row says Cancelled. The caller sees a cancellation, not the service's error.
    /// </summary>
    [Fact]
    public async Task CancelAsksTheServiceToStopAndWaitsForIt()
    {
        var answer = new TaskCompletionSource<TransferComparison>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new List<string>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ipc = new ConfigurableIpc
        {
            CompareWithProgressHandler = (_, _, _, _) => { asked.SetResult(); return answer.Task; },
            CancelOperationHandler = (operationId, _) =>
            {
                cancelled.Add(operationId);
                answer.SetException(new IpcException(-32000, "Operation cancelled"));
                return Task.CompletedTask;
            },
        };
        var service = new FileOperationService(ipc);
        using var cancel = new CancellationTokenSource();
        var started = new List<string>();

        var comparing = service.CompareAsync([@"D:\a"], @"E:\out", null, started.Add, cancel.Token);
        await asked.Task;
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => comparing);
        Assert.Equal(started, cancelled);
    }

    /// <summary>A comparison that fails says why: its error is the service's.</summary>
    [Fact]
    public async Task AFailureIsTheServicesError()
    {
        var ipc = new ConfigurableIpc
        {
            CompareWithProgressHandler = (_, _, _, _) =>
                Task.FromException<TransferComparison>(new IpcException(-32000, @"Path does not exist or is not accessible: E:\out")),
        };
        var service = new FileOperationService(ipc);

        var error = await Assert.ThrowsAsync<IpcException>(() => service.CompareAsync([@"D:\a"], @"E:\out"));

        Assert.Contains(@"E:\out", error.Message);
    }

    /// <summary>Reports at once, on the thread that reports: a test reads what was reported right after.</summary>
    private sealed class Immediate<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
