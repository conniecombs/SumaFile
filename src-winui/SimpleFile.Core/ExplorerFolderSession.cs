using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Owned by one restricted Explorer, on its UI thread. The engine route
// owns the transfer peer. This object owns only the listing connection
// and the handles that keep the two currently displayed paths pinned.
internal sealed class ExplorerFolderSession(ExplorerWorkspace workspace, WorkspaceLayout layout,
    Func<string, IDisposable> holdFolder, Action<string> status) : IDisposable
{
    internal const string OutsideFolder = "Stay inside the selected transfer folder.";
    private readonly string _input = layout.Primary.Path;
    private readonly string _output = layout.Secondary.Path;
    private readonly Dictionary<PaneId, IDisposable> _pins = [];
    private WorkspaceConnection? _connection;
    private ExplorerBrowserRecovery? _recovery;
    private bool _started;

    internal bool Closed { get; private set; }
    internal bool Navigating { get; private set; }
    internal bool Connected => !Closed && _recovery is { Ready: true }
        && _connection?.Client is { IsConnected: true };

    internal async Task OpenAsync(IWorkspaceService service, FileOperationService operations,
        ISimpleFileIpc initial, Action<Action> dispatch)
    {
        ObjectDisposedException.ThrowIf(Closed, this);
        if (_started) throw new InvalidOperationException("The transfer folders were already opened.");
        _started = true;
        try
        {
            foreach (var pane in new[] { PaneId.Primary, PaneId.Secondary })
            {
                var pin = await Task.Run(() => holdFolder(Root(pane)));
                if (Closed) { pin.Dispose(); return; }
                _pins.Add(pane, pin);
            }

            // Only this route's layout is eligible. Never fall back to home
            // or restore the ordinary user's workspace on a listing error.
            await workspace.ApplyLayoutAsync(layout);
            if (Closed) return;
            if (workspace.Primary.Path != _input || workspace.Secondary.Path != _output ||
                !workspace.DualPaneEnabled || workspace.Primary.OpenProblem is not null || workspace.Secondary.OpenProblem is not null)
                throw new IOException(workspace.Primary.OpenProblem?.Message ?? workspace.Secondary.OpenProblem?.Message ??
                    "The engine folders could not be opened.");
            _recovery = new(workspace, dispatch, status);
            _connection = new WorkspaceConnection(service, _recovery);
            _connection.Attach(operations, initial);
            if (!Connected)
                throw new IOException("The folder service stopped while opening Explorer. Close and reopen Explorer.");
        }
        catch { Dispose(); throw; }
    }

    private string Root(PaneId pane) => pane == PaneId.Primary ? _input : _output;

    internal async Task NavigateAsync(PaneId pane, string path)
    {
        if (!Connected || Navigating) return;
        if (!LocalCopyScope.IsFolder(Root(pane), path)) { status(OutsideFolder); return; }
        Navigating = true;
        IDisposable? pin = null;
        try
        {
            var revision = _recovery!.Revision;
            pin = await Task.Run(() => holdFolder(path));
            if (!Connected || revision != _recovery.Revision) return;
            await workspace.NavigatePaneAsync(pane, path, HistoryMode.ReplaceCurrent);
            if (Closed) return;
            var state = workspace.Pane(pane);
            if (state.Path != path) { status(workspace.ErrorMessage ?? "The folder could not be opened."); return; }

            // Install the replacement before releasing the former pin. A
            // failed listing can still set Path and must keep its own pin.
            var previous = _pins[pane];
            _pins[pane] = pin;
            pin = null;
            previous.Dispose();
            if (state.OpenProblem is { } problem) status(problem.Message);
        }
        finally
        {
            pin?.Dispose();
            Navigating = false;
        }
    }

    internal bool CanReview()
    {
        if (Closed) return false;
        if (!Connected) status("Both transfer folders must reconnect. Check Transfers for accepted work.");
        else if (Navigating || !workspace.Primary.HasCompleteSnapshot || !workspace.Secondary.HasCompleteSnapshot)
            status("Wait for both folders to load or refresh the folder that failed.");
        else return true;
        return false;
    }

    // A reload or a round trip to another folder can restore the same names.
    // Both changes invalidate any dialog still waiting for an answer.
    internal Func<bool> CaptureReview()
    {
        static (string, int, int) Stamp(ExplorerPane pane) => (pane.Path, pane.NavigationToken, pane.ContentVersion);
        var from = Stamp(workspace.Primary);
        var to = Stamp(workspace.Secondary);
        var active = workspace.ActivePane;
        var revision = _recovery?.Revision;
        return () => CanReview() && _recovery?.Revision == revision && workspace.ActivePane == active &&
            Stamp(workspace.Primary) == from && Stamp(workspace.Secondary) == to;
    }

    public void Dispose()
    {
        if (Closed) return;
        Closed = true;
        _connection?.Dispose();
        foreach (var pin in _pins.Values) pin.Dispose();
        _pins.Clear();
    }
}
