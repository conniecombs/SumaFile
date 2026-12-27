using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The restricted Explorer owns two pinned folders. Reconnect only its
// listing client. Ordinary drives, watchers and transfer recovery belong
// to the regular desktop, and the independent engine keeps its own session.
internal sealed class ExplorerBrowserRecovery(ExplorerWorkspace workspace,
    Action<Action> dispatch, Action<string> status) : IWorkspaceConnectionHost
{
    internal bool Ready { get; private set; } = true;
    internal long Revision { get; private set; }

    public bool WatchFiles => false;
    public void Dispatch(Action action) => dispatch(action);
    public void FileChanged(FileChangeEvent change) { }
    public Task RefreshDrivesAsync() => Task.CompletedTask;

    public void Disconnected(Exception? error)
    {
        Ready = false;
        status("Reconnecting both folders. Follow accepted work in Transfers.");
    }

    public void ClientReplaced() => Revision++;

    public async Task RestorePanesAsync()
    {
        var input = workspace.Primary.Path;
        var output = workspace.Secondary.Path;
        workspace.RestoreListingViews();
        await workspace.RefreshAffectedPanesAsync([input, output]);
        if (workspace.Primary.Path != input || workspace.Secondary.Path != output ||
            !workspace.Primary.HasCompleteSnapshot || !workspace.Secondary.HasCompleteSnapshot)
            throw new IOException("Could not reopen both transfer folders.");
    }

    public void Reconnected()
    {
        Ready = true;
        status("Both folders reconnected. Check your selection before submitting a transfer.");
    }

    public void RecoveryFailed(Exception error)
    {
        Ready = false;
        status("Close and reopen Explorer to reload the folders. Check Transfers for accepted work.");
    }
}

// Called under BackendSession's lifecycle lock. Count failed replacements
// too, so an unavailable browser cannot trigger an unbounded launch loop.
internal sealed class BrowserRestartBudget
{
    private readonly Queue<long> _attempts = new();
    internal void Reserve(long now)
    {
        while (_attempts.TryPeek(out var last) && now - last >= PilotEndpoint.CrashWindowSeconds * 1000L)
            _attempts.Dequeue();
        if (_attempts.Count >= PilotEndpoint.CrashLimit - 1)
            throw new IOException("The folder service keeps stopping. Close and reopen Explorer.");
        _attempts.Enqueue(now);
    }
}
