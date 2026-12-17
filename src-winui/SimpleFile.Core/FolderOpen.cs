namespace SimpleFile.Core;

internal sealed record FolderOpenProblem(string Path, HistoryMode HistoryMode, string Message, bool Stopped);

/// <summary>The read that owns one pane. Stop never calls provider callbacks under the workspace lock.</summary>
internal sealed class FolderOpen(string path, HistoryMode mode, CancellationToken caller) : IDisposable
{
    private readonly CancellationTokenSource _cancel = CancellationTokenSource.CreateLinkedTokenSource(caller);
    private Task? _stopping;
    internal CancellationToken Token => _cancel.Token;
    internal string Path => path;
    internal HistoryMode HistoryMode => mode;
    internal FolderOpenProblem Stopped => new(path, mode, "Retry this folder or choose another location.", true);

    public void Stop() => _stopping ??= _cancel.CancelAsync();

    public void Dispose()
    {
        if (_stopping is not { } pending) _cancel.Dispose();
        else _ = pending.ContinueWith(task =>
        {
            _ = task.Exception;
            _cancel.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

public sealed partial class ExplorerWorkspace
{
    public bool StopOpeningFolder(PaneId pane)
    {
        lock (Gate)
        {
            if (Pane(pane).Opening is not { } opening) return false;
            opening.Stop();
            return true;
        }
    }

    // The old view cannot be used after Stop. A retry gets its own ID so
    // closing a late service view cannot detach the retry.
    internal async Task ReleaseStoppedViewAsync(string viewId)
    {
        if (Backend.ListingViews is not { } views) return;
        try { await views.CloseListingViewAsync(viewId).ConfigureAwait(false); }
        catch (Exception) { /* a disconnected service drops the session's views */ }
    }
}
