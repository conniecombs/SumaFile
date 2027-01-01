using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class WorkspaceConnectionTests
{
    private sealed class Service(ConfigurableIpc initial) : IWorkspaceService
    {
        public event EventHandler<BackendDisconnectedEventArgs>? Disconnected;
        public event EventHandler? ClientChanged;
        public ISimpleFileIpc Client { get; private set; } = initial;
        public Func<ISimpleFileIpc, Task> Recover { get; set; } = _ => Task.CompletedTask;
        public Task RecoverAsync(ISimpleFileIpc failed) => Recover(failed);
        public void LoseClient() => Disconnected?.Invoke(this, new BackendDisconnectedEventArgs(Client, null));

        public void Replace(ConfigurableIpc client)
        {
            Client = client;
            ClientChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class Window : IWorkspaceConnectionHost
    {
        private readonly Queue<Action> _pending = new();
        public List<string> Events { get; } = [];
        public Task Drives { get; set; } = Task.CompletedTask;
        public Task Panes { get; set; } = Task.CompletedTask;
        public void Dispatch(Action action) => _pending.Enqueue(action);
        public void Drain() { while (_pending.TryDequeue(out var work)) work(); }
        public void FileChanged(FileChangeEvent change) => Events.Add(change.Path);
        public void Disconnected(Exception? error) => Events.Add("disconnected");
        public void ClientReplaced() => Events.Add("replaced");
        public Task RefreshDrivesAsync() { Events.Add("drives"); return Drives; }
        public Task RestorePanesAsync() { Events.Add("panes"); return Panes; }
        public void Reconnected() => Events.Add("ready");
        public void RecoveryFailed(Exception error) => Events.Add(error.Message);
    }

    [Fact]
    public async Task RestrictedExplorerRelistsBothPanesWithoutDriveDiscoveryOrWatchers()
    {
        var first = new ConfigurableIpc();
        var next = new ConfigurableIpc();
        var service = new Service(first);
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        workspace.SetDualPaneEnabledCore(true);
        workspace.Primary.Path = backend.Home;
        workspace.Secondary.Path = backend.Home + @"\Desktop";
        workspace.Primary.ListingViewUnavailable = workspace.Secondary.ListingViewUnavailable = true;
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new ExplorerBrowserRecovery(workspace, action => action(), message =>
        {
            if (!message.StartsWith("Reconnecting", StringComparison.Ordinal)) done.TrySetResult(message);
        });
        using var connection = new WorkspaceConnection(service, host);
        connection.Attach(new FileOperationService(first), first);
        service.Recover = _ =>
        {
            Assert.False(host.Ready);
            service.Replace(next);
            return Task.CompletedTask;
        };
        service.LoseClient();
        Assert.StartsWith("Both folders reconnected", await done.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(host.Ready);
        Assert.Equal(1, host.Revision);
        Assert.Same(next, connection.Client);
        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(0, next.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(0, backend.GetHomeDirCalls + backend.ListDrivesCalls + backend.ListDrivesLightCalls + backend.ListDriveCalls);
        Assert.Equal(2, backend.ListDirectoryCalls);
        Assert.Contains(workspace.Primary.Entries, e => e.Name == "notes.txt");
        Assert.Equal("shot.png", Assert.Single(workspace.Secondary.Entries).Name);
    }

    [Fact]
    public void RestrictedExplorerBlocksNewWorkWhenTheListingServiceFails()
    {
        var first = new ConfigurableIpc();
        var service = new Service(first) { Recover = _ => Task.FromException(new IOException("no listing service")) };
        var messages = new List<string>();
        var host = new ExplorerBrowserRecovery(new ExplorerWorkspace(FakeExplorerBackend.Typical()), a => a(), messages.Add);
        using var connection = new WorkspaceConnection(service, host);
        connection.Attach(new FileOperationService(first), first);
        service.LoseClient();
        Assert.Null(connection.Client);
        Assert.False(host.Ready);
        Assert.Equal(0, host.Revision);
        Assert.StartsWith("Close and reopen Explorer", messages.Last());
    }

    [Fact]
    public void BrowserRestartBudgetAgesAttemptsIndependently()
    {
        var budget = new ProcessRestartBudget("Service restart limit.");
        var window = PilotEndpoint.CrashWindowSeconds * 1000L;
        budget.Reserve(0);
        budget.Reserve(200);
        Assert.Throws<IOException>(() => budget.Reserve(window - 1));
        budget.Reserve(window);
        Assert.Throws<IOException>(() => budget.Reserve(window + 199));
        budget.Reserve(window + 200);
    }

    [Fact]
    public async Task AnOnDemandReplacementMovesOperationsAndExactlyOneWatcher()
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc { CreateFileHandler = (_, _, _) => Task.FromResult("new client") };
        var operations = new FileOperationService(first);
        var service = new Service(first);
        var window = new Window();
        using var session = new WorkspaceConnection(service, window);
        session.Attach(operations, first);
        first.Emit(Protocol.FileChangeEvent, new FileChangeEvent { Path = "stale" });
        service.Replace(second);
        service.Replace(second);
        window.Drain();

        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(1, second.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal("new client", await operations.CreateFileAsync("root", "file"));
        second.Emit(Protocol.FileChangeEvent, new FileChangeEvent { Path = "current" });
        window.Drain();
        Assert.Equal(["replaced", "current"], window.Events);

        second.Emit(Protocol.FileChangeEvent, new FileChangeEvent { Path = "queued before close" });
        session.Dispose();
        service.LoseClient();
        service.Replace(first);
        window.Drain();
        Assert.Equal(0, second.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(["replaced", "current"], window.Events);
    }

    [Fact]
    public void ARecoveryAndItsClientChangedEventWireOnceBeforeRefreshing()
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc();
        var service = new Service(first);
        var window = new Window();
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);
        ISimpleFileIpc? failed = null;
        service.Recover = client =>
        {
            failed = client;
            service.Replace(second);
            return Task.CompletedTask;
        };
        service.LoseClient();
        window.Drain();

        Assert.Same(first, failed);
        Assert.Same(second, session.Client);
        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(1, second.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(["disconnected", "replaced", "drives", "panes", "ready"], window.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ASecondDisconnectInvalidatesAnOutstandingDriveRefresh(bool fail) => FakeUiThread.Run(async () =>
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc();
        var third = new ConfigurableIpc();
        var service = new Service(first);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Drives = delayed.Task };
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);
        service.Recover = client =>
        {
            service.Replace(ReferenceEquals(client, first) ? second : third);
            return Task.CompletedTask;
        };

        service.LoseClient();
        window.Drain();
        Assert.Equal(["disconnected", "replaced", "drives"], window.Events);
        window.Drives = Task.CompletedTask;
        service.LoseClient();
        window.Drain();
        if (fail) delayed.SetException(new IOException("old failure"));
        else delayed.SetResult();
        await Task.Yield();

        Assert.Same(third, session.Client);
        Assert.Equal(0, second.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(1, third.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(["disconnected", "replaced", "drives", "disconnected", "replaced", "drives", "panes", "ready"], window.Events);
    });

    [Fact]
    public Task AnOnDemandReplacementCanWinBeforeTheOriginalRestartFaults() => FakeUiThread.Run(async () =>
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc();
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Service(first) { Recover = _ => delayed.Task };
        var window = new Window();
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);

        service.LoseClient();
        window.Drain();
        Assert.Null(session.Client);
        service.Replace(second);
        window.Drain();
        Assert.Same(second, session.Client);
        delayed.SetException(new IOException("obsolete restart failure"));
        await Task.Yield();

        Assert.Equal(["disconnected", "replaced"], window.Events);
        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));
        Assert.Equal(1, second.SubscriptionCount(Protocol.FileChangeEvent));
    });

    [Fact]
    public Task AnOnDemandReplacementSuppressesErrorsFromThePreviousClient() => FakeUiThread.Run(async () =>
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc();
        var third = new ConfigurableIpc();
        var service = new Service(first);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Drives = delayed.Task };
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);
        service.Recover = _ =>
        {
            service.Replace(second);
            return Task.CompletedTask;
        };
        service.LoseClient();
        window.Drain();
        service.Replace(third);
        window.Drain();
        delayed.SetException(new IOException("old client failed"));
        await Task.Yield();

        Assert.Equal(["disconnected", "replaced", "drives", "replaced"], window.Events);
        Assert.Same(third, session.Client);
    });

    [Fact]
    public Task ClosingDuringPaneRefreshSuppressesCompletion() => FakeUiThread.Run(async () =>
    {
        var first = new ConfigurableIpc();
        var next = new ConfigurableIpc();
        var service = new Service(first);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Panes = delayed.Task };
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);
        service.Recover = _ =>
        {
            service.Replace(next);
            return Task.CompletedTask;
        };

        service.LoseClient();
        window.Drain();
        session.Dispose();
        delayed.SetResult();
        await Task.Yield();

        Assert.Equal(["disconnected", "replaced", "drives", "panes"], window.Events);
        Assert.Equal(0, next.SubscriptionCount(Protocol.FileChangeEvent));
    });

    [Fact]
    public void AFreshClientAfterFailedRecoveryCanStillSubscribe()
    {
        var first = new ConfigurableIpc();
        var next = new ConfigurableIpc();
        var service = new Service(first) { Recover = _ => Task.FromException(new IOException("startup failed")) };
        var window = new Window();
        using var session = new WorkspaceConnection(service, window);
        session.Attach(new FileOperationService(first), first);
        service.LoseClient();
        window.Drain();
        Assert.Null(session.Client);
        Assert.Equal(0, first.SubscriptionCount(Protocol.FileChangeEvent));

        service.Replace(next);
        window.Drain();
        Assert.Equal(["disconnected", "startup failed", "replaced"], window.Events);
        Assert.Equal(1, next.SubscriptionCount(Protocol.FileChangeEvent));
    }
}
