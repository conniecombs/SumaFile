using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SearchOrderingTests
{
    [Fact]
    public void RowsAndCountsShareOneCallbackAndPublishAtTheFirstBatchAndNinetyMilliseconds()
    {
        long now = 100;
        var callbacks = new Queue<Action>();
        var snapshots = new List<SearchResult[]>();
        var counts = new List<int>();
        var stream = new SearchResultStream(callbacks.Enqueue, _ => true, counts.Add, snapshots.Add,
            CancellationToken.None, () => now);

        stream.Add([new() { Name = "first" }]);
        callbacks.Dequeue()();
        Assert.Equal("first", Assert.Single(Assert.Single(snapshots)).Name);

        now += 89;
        stream.Add([new() { Name = "second" }]);
        callbacks.Dequeue()();
        Assert.Single(snapshots);

        now++;
        stream.Add([new() { Name = "third" }]);
        stream.Add([new() { Name = "fourth" }]);
        stream.ReportCount(4);
        Assert.Single(callbacks);
        callbacks.Dequeue()();
        Assert.Equal([1, 4], counts);
        Assert.Equal(2, snapshots.Count);
        Assert.Single(snapshots[0]);
        Assert.Equal(["first", "second", "third", "fourth"], snapshots[1].Select(row => row.Name));
        Assert.Null(stream.Close(keepPartial: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayedBlankQueryAndItsPreviousProviderCannotReplaceANewerResult(bool failed)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "old", ContentSearch = true };
        var old = new TaskCompletionSource<SearchResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new Queue<Action>();
        var errors = new List<string>();
        view.MessageRequested += (_, message) => errors.Add(message.Message);
        var cancellations = 0;
        ipc.CancelSearchHandler = (_, _) => ++cancellations == 1 ? cancelled.Task : Task.CompletedTask;
        ipc.SearchFilesHandler = (options, batch, count, _) =>
        {
            if (options.Query == "new") return Task.FromResult<SearchResult[]>([new() { Name = "new" }]);
            batch!([new() { Name = "obsolete" }]);
            count!(90);
            return old.Task; // The provider does not observe cancellation.
        };

        var first = view.StartAsync(PaneId.Primary, callbacks.Enqueue);
        view.Query = " ";
        var clearing = view.StartAsync(PaneId.Primary, callbacks.Enqueue);
        Assert.False(clearing.IsCompleted);
        view.Query = "new";
        await view.StartAsync(PaneId.Primary, callbacks.Enqueue);
        var displayed = view.Results;
        var status = view.StatusText;
        cancelled.SetResult();
        await clearing;
        if (failed) old.SetException(new IOException("obsolete"));
        else old.SetResult([new() { Name = "obsolete" }]);
        await first;
        while (callbacks.TryDequeue(out var callback)) callback();

        Assert.Empty(errors);
        Assert.True(view.IsActive);
        Assert.False(view.CanCancel);
        Assert.Equal("new", view.ExecutedQuery);
        Assert.Equal(status, view.StatusText);
        Assert.Same(displayed, view.Results);
        Assert.Equal("new", Assert.Single(view.Results).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationKeepsReceivedRowsWhileClearingDropsEvenQueuedRows(bool clear)
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var view = new SearchViewModel(workspace) { Query = "report", ContentSearch = true };
        var callbacks = new Queue<Action>();
        var done = new TaskCompletionSource<SearchResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<SearchResult[]>? late = null;
        ipc.SearchFilesHandler = (_, batch, count, _) =>
        {
            late = batch;
            batch!([new() { Name = "first" }]);
            callbacks.Dequeue()();
            batch!([new() { Name = "queued" }]);
            count!(2);
            return done.Task;
        };
        var running = view.StartAsync(PaneId.Primary, callbacks.Enqueue);
        var first = view.Results;
        Assert.Single(callbacks);
        if (clear) view.ClearState();
        else await view.CancelActiveAsync();
        var status = view.StatusText;
        late!([new() { Name = "late" }]);
        while (callbacks.TryDequeue(out var callback)) callback();
        done.SetResult([new() { Name = "late" }]);
        await running;

        Assert.False(view.CanCancel);
        Assert.Equal(!clear, view.IsActive);
        Assert.Equal(status, view.StatusText);
        Assert.Equal("first", Assert.Single(first).Name);
        if (clear) Assert.Empty(view.Results);
        else Assert.Equal(["first", "queued"], view.Results.Select(hit => hit.Name));
    }

    [Fact]
    public async Task ChangingTheTargetPaneDuringCancellationDoesNotDisplayResultsInAnotherFolder()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        await workspace.ToggleDualPaneAsync();
        var view = new SearchViewModel(workspace) { Query = "old", ContentSearch = true };
        var done = new TaskCompletionSource<SearchResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.SearchFilesHandler = (options, _, _, _) =>
            options.Query == "old" ? done.Task : Task.FromResult<SearchResult[]>([new() { Name = "wrong folder" }]);
        ipc.CancelSearchHandler = (_, _) => cancelled.Task;
        var first = view.StartAsync(PaneId.Primary, action => action());
        view.Query = "next";
        var second = view.StartAsync(PaneId.Secondary, action => action());
        Assert.False(second.IsCompleted);
        await workspace.NavigatePaneAsync(PaneId.Secondary, @"C:\Users\test\Desktop");
        cancelled.SetResult();
        done.SetResult([]);
        await Task.WhenAll(first, second);
        Assert.Equal("old", ipc.LastSearchOptions?.Query);
        Assert.False(view.IsActiveForPane(PaneId.Secondary));
        Assert.Empty(view.Results);
    }

    [Fact]
    public async Task TwoCancelledScopeProbesKeepTheirSlotsUntilTheBlockingCallsReturn()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        using var release = new ManualResetEventSlim();
        var started = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        var finished = 0;
        var view = new SearchViewModel(workspace)
        {
            Query = "report",
            ScopeTimeout = TimeSpan.FromSeconds(30),
            IsPathIndexedCheck = _ =>
            {
                var index = Interlocked.Increment(ref probes) - 1;
                if (index >= started.Length) return false;
                started[index].SetResult();
                try { return release.Wait(TimeSpan.FromSeconds(15)); }
                finally { if (Interlocked.Increment(ref finished) == 2) ended.SetResult(); }
            },
        };
        try
        {
            foreach (var signal in started)
            {
                var search = view.StartAsync(PaneId.Primary, action => action());
                await signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await view.CancelActiveAsync();
                await search.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await view.StartAsync(PaneId.Primary, action => action()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, probes);
            Assert.Equal(0, finished);
            Assert.False(view.UseIndex);
            Assert.Equal("report", ipc.LastSearchOptions?.Query);
        }
        finally
        {
            release.Set();
            if (probes >= 2) await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
