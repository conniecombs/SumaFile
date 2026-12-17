using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Core;

public sealed partial class ExplorerWorkspace
{
    public IReadOnlyList<DriveInfo> Drives => _drives.Drives;
    public DriveInfo? PendingReconnect => _drives.PendingReconnect;
    public PaneId PendingReconnectPane => _drives.PendingReconnectPane;

    public string ResolveStartPath() =>
        WorkspaceNavigation.ResolveStartPath(Settings, HomePath, Primary.Path);

    public Task RefreshDrivesAsync(bool quiet = false, CancellationToken cancellationToken = default) =>
        _navigation.RefreshDrivesAsync(this, quiet, cancellationToken, lightweight: false);

    public Task RefreshDriveAsync(
        string path,
        bool quiet = false,
        CancellationToken cancellationToken = default) =>
        _navigation.RefreshDriveAsync(this, path, quiet, cancellationToken);

    public Task NavigateToAsync(
        string path,
        HistoryMode historyMode = HistoryMode.Push,
        CancellationToken cancellationToken = default) =>
        NavigatePaneAsync(ActivePane, path, historyMode, activate: false, cancellationToken);

    public Task NavigatePaneAsync(
        PaneId pane,
        string path,
        HistoryMode historyMode = HistoryMode.Push,
        bool activate = true,
        CancellationToken cancellationToken = default) =>
        _navigation.NavigatePaneAsync(this, pane, path, historyMode, activate, cancellationToken);

    /// <summary>
    /// Go to link target for the link at <paramref name="linkPath"/> in <paramref name="pane"/>: opens the folder a
    /// folder link points to, or the folder of a file link's target with the target selected. Returns what the status
    /// bar says, which for a broken link is why nothing opened.
    /// </summary>
    public async Task<string> GoToLinkTargetAsync(
        PaneId pane,
        string linkPath,
        CancellationToken cancellationToken = default)
    {
        FileEntry? link;
        bool inNetworkFolder;
        lock (Gate)
        {
            link = Pane(pane).Entries.FirstOrDefault(entry => PathRules.PathsEqual(entry.Path, linkPath));
            inNetworkFolder = Pane(pane).PathIsNetwork;
        }

        if (link is null)
        {
            return "The link is no longer in this folder.";
        }

        var plan = LinkPresentation.GoToTarget(link.Path, link.LinkKind, link.LinkState, link.SymlinkTarget, inNetworkFolder);
        if (plan.Problem is { } problem || plan.FolderToOpen is not { } folder)
        {
            return plan.Problem ?? "";
        }

        await NavigatePaneAsync(pane, folder, HistoryMode.Push, activate: true, cancellationToken).ConfigureAwait(false);
        string? opened;
        string? error;
        lock (Gate)
        {
            opened = Pane(pane).Path;
            error = Pane(pane).OpenProblem?.Message ?? ErrorMessage;
        }

        // A folder that could not be listed leaves the pane where it was, or empty with the error: say so.
        if (!PathRules.PathsEqual(opened ?? "", folder) || error is not null)
        {
            return error is null
                ? $"The link's target could not be opened: {folder}"
                : $"The link's target could not be opened: {error}";
        }

        var said = $"Opened the target of {link.Name}";
        if (plan.PathToSelect is { } select)
        {
            // Selected even when a large folder has not listed it yet: the rows that fill in later keep it.
            SelectionController.SelectPathForRefresh(this, pane, select);
            SetStatusMessageCore(said);
            NotifyChanged();
        }

        return said;
    }

    public Task GoBackAsync(CancellationToken cancellationToken = default) =>
        GoBackAsync(ActivePane, cancellationToken);

    public Task GoForwardAsync(CancellationToken cancellationToken = default) =>
        GoForwardAsync(ActivePane, cancellationToken);

    public Task GoUpAsync(CancellationToken cancellationToken = default) =>
        GoUpAsync(ActivePane, cancellationToken);

    public Task RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshAsync(ActivePane, cancellationToken);

    public Task RefreshAffectedPanesAsync(
        IEnumerable<string?> affectedPaths,
        CancellationToken cancellationToken = default) =>
        _navigation.RefreshAffectedPanesAsync(this, affectedPaths, cancellationToken);

    /// <summary>
    /// Re-lists the visible panes whose path is, or is inside, a file ending with one of the extensions: called
    /// when plugin archive engines for those extensions were registered or unregistered.
    /// </summary>
    public Task RefreshArchivePanesAsync(
        IReadOnlyCollection<string> extensions,
        CancellationToken cancellationToken = default) =>
        _navigation.RefreshArchivePanesAsync(this, extensions, cancellationToken);

    public IReadOnlyList<PaneId> AffectedVisiblePanes(IEnumerable<string?> affectedPaths) =>
        _navigation.AffectedVisiblePanes(this, affectedPaths);

    /// <summary>
    /// The folder at <paramref name="gonePath"/> is no longer there (the watcher said so): each visible pane that
    /// shows it goes to the nearest folder above it that still is, as Explorer does. A folder that was removed and
    /// made again is simply listed again. Returns the panes that showed the folder.
    /// </summary>
    public Task<IReadOnlyList<PaneId>> LeaveGoneFolderAsync(string gonePath, CancellationToken cancellationToken = default) =>
        _navigation.LeaveGoneFolderAsync(this, gonePath, cancellationToken);

    /// <summary>
    /// The entries of the pane's folder that were renamed from outside since the last call, oldest first. The window
    /// moves its selected rows along with them.
    /// </summary>
    public IReadOnlyList<PathRename> TakeRenamedPaths(PaneId pane)
    {
        lock (Gate)
        {
            var renamed = Pane(Normalize(pane)).RenamedPaths;
            if (renamed.Count == 0)
            {
                return [];
            }

            PathRename[] taken = [.. renamed];
            renamed.Clear();
            return taken;
        }
    }

    public Task NavigateSpecialAsync(string command, CancellationToken cancellationToken = default) =>
        NavigateSpecialAsync(command, SidebarTarget, cancellationToken);

    public Task OpenEntryAsync(FileEntry entry, CancellationToken cancellationToken = default) =>
        OpenPathAsync(entry.Path, entry.IsDir, ActivePane, cancellationToken);

    public Task OpenPathAsync(
        string path,
        bool? isDirectory = null,
        CancellationToken cancellationToken = default) =>
        OpenPathAsync(path, isDirectory, ActivePane, cancellationToken);

    public Task RetryPendingDriveAsync(CancellationToken cancellationToken = default) =>
        _navigation.RetryPendingDriveAsync(this, cancellationToken);

    public void CancelPendingReconnect() =>
        _navigation.CancelPendingReconnect(this);

    public Task GoBackAsync(PaneId pane, CancellationToken cancellationToken = default) =>
        _navigation.GoBackAsync(this, pane, cancellationToken);

    public Task GoForwardAsync(PaneId pane, CancellationToken cancellationToken = default) =>
        _navigation.GoForwardAsync(this, pane, cancellationToken);

    public Task GoUpAsync(PaneId pane, CancellationToken cancellationToken = default) =>
        _navigation.GoUpAsync(this, pane, cancellationToken);

    internal async Task RefreshPersonalMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (FileOps is not { } ops) return;
        await Task.WhenAll(Annotations.RefreshAsync(ops, cancellationToken), _tags.LoadTagsAsync(ops, cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task RefreshAsync(PaneId pane, CancellationToken cancellationToken = default)
    {
        var state = Pane(pane);
        var ticket = state.NavigationToken;
        await RefreshPersonalMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (ticket != state.NavigationToken || !ReferenceEquals(state, Pane(pane))) return;
        if (state.OpenProblem is { } retry)
            await _navigation.NavigatePaneAsync(this, pane, retry.Path, retry.HistoryMode, activate: false, cancellationToken).ConfigureAwait(false);
        else await _navigation.RefreshAsync(this, pane, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The file service was started again: its listing views can be opened again. A pane whose view could not be
    /// read falls back to listing its folder whole and stays that way until it navigates, because a refresh must
    /// not retry a view that just failed. When the failure was the service going away, nothing navigates: the
    /// reconnect only refreshes, and the pane would list whole (no paging, no service-side sort) for as long as
    /// it showed that folder. Call this before the refresh that follows a reconnect.
    /// </summary>
    public void RestoreListingViews()
    {
        lock (_gate)
        {
            Primary.ListingViewUnavailable = false;
            Secondary.ListingViewUnavailable = false;
        }
    }

    public Task NavigateSpecialAsync(string command, PaneId pane, CancellationToken cancellationToken = default) =>
        _navigation.NavigateSpecialAsync(this, command, pane, cancellationToken);

    public Task OpenEntryAsync(FileEntry entry, PaneId pane, CancellationToken cancellationToken = default) =>
        OpenPathAsync(entry.Path, entry.IsDir, pane, cancellationToken);

    public Task OpenPathAsync(
        string path,
        bool? isDirectory,
        PaneId pane,
        CancellationToken cancellationToken = default) =>
        _navigation.OpenPathAsync(this, path, isDirectory, pane, cancellationToken);

    /// <summary>
    /// True when <paramref name="pane"/> shows <paramref name="folderPath"/> through a view the service keeps
    /// current: a change in that folder reaches the pane as the rows that moved, so it needs no refresh.
    /// </summary>
    public bool FollowsListingView(PaneId pane, string? folderPath)
    {
        if (string.IsNullOrEmpty(folderPath))
        {
            return false;
        }

        var state = PaneFor(pane);
        lock (_gate)
        {
            return state.Listing is not null && PathRules.PathsEqual(state.Path, folderPath);
        }
    }

    /// <summary>
    /// Decorates every shown pane whose listing is published again, without listing it again: after startup becomes
    /// ready, after the decorating plugins change, and when a plugin asks (<c>IPluginDecorations.Invalidate</c>, a
    /// setting write). A pane still listing is skipped, because its publish checks
    /// <see cref="RowDecorationCoordinator.Generation"/> itself. The provider calls start on the thread pool, so the
    /// caller is never blocked and never runs plugin code.
    /// </summary>
    public Task InvalidateDecorationsAsync() =>
        DualPaneEnabled
            ? Task.WhenAll(InvalidateDecorationsAsync(PaneId.Primary), InvalidateDecorationsAsync(PaneId.Secondary))
            : InvalidateDecorationsAsync(PaneId.Primary);

    /// <summary>
    /// Decorates one pane again under a new request number. The result within the budget applies at once: a plugin
    /// that answered (or answered nothing) replaces its part, a plugin that left the set loses its part, and a plugin
    /// still pending keeps its shown part, so a slow provider never blanks the badges and folder flags in between. The
    /// final merge follows once the pending plugins settle, whatever they answer.
    /// </summary>
    internal async Task InvalidateDecorationsAsync(PaneId pane)
    {
        var state = PaneFor(pane);
        string path;
        bool isNetwork;
        List<string> paths;
        int navigationToken;
        long request;
        CancellationToken cancellation;
        lock (_gate)
        {
            if (state.ListingInProgress || string.IsNullOrEmpty(state.Path))
            {
                return;
            }

            path = state.Path;
            isNetwork = state.PathIsNetwork;
            paths = state.Entries.Select(entry => entry.Path).ToList();
            navigationToken = state.NavigationToken;
            request = state.NextDecorationRequest();
            cancellation = state.DecorationCancellation;
        }

        var decorations = await RowDecorations.DecorateAsync(
                path,
                isNetwork,
                paths,
                late => ApplyLateDecorations(pane, navigationToken, request, path, late),
                cancellation)
            .ConfigureAwait(false);
        ApplyDecorations(pane, navigationToken, request, path, decorations, late: false);
    }

    /// <summary>
    /// Applies a decoration result that arrived after its listing was published. It applies only while the pane still
    /// shows that navigation's folder and no newer request's result was applied, whatever order results arrive in.
    /// </summary>
    internal void ApplyLateDecorations(
        PaneId pane,
        int navigationToken,
        long request,
        string folderPath,
        PaneDecorations decorations) =>
        ApplyDecorations(pane, navigationToken, request, folderPath, decorations, late: true);

    private void ApplyDecorations(
        PaneId pane,
        int navigationToken,
        long request,
        string folderPath,
        PaneDecorations decorations,
        bool late)
    {
        var state = PaneFor(pane);
        lock (_gate)
        {
            if (state.NavigationToken != navigationToken
                || !PathRules.PathsEqual(state.Path, folderPath)
                || !ShouldApplyDecorationsLocked(state, request, late))
            {
                return;
            }

            // A budget-cut result, and a late merge the late limit cut, keep each pending plugin's shown part.
            decorations = decorations.KeepingPendingFrom(state.Decorations);

            var unchanged = (decorations.HasNoDecorations && state.Decorations.HasNoDecorations)
                || decorations.HasSameContentAs(state.Decorations);
            state.AppliedDecorationRequest = request;
            state.AppliedDecorationLate = late;
            state.Decorations = decorations;
            if (unchanged)
            {
                return;
            }

            state.BumpContentVersion();
        }

        RaiseChanged();
    }

    // Results compare by (request, late): a newer request wins, and a request's late merge beats its own budget cut.
    internal static bool ShouldApplyDecorationsLocked(ExplorerPane state, long request, bool late) =>
        request > state.AppliedDecorationRequest
        || (request == state.AppliedDecorationRequest && late && !state.AppliedDecorationLate);

    /// <summary>
    /// Starts <see cref="InvalidateDecorationsAsync(PaneId)"/> without awaiting it, logging a failure through
    /// <see cref="RowDecorationCoordinator.Log"/>.
    /// </summary>
    internal void StartDecorationRefresh(PaneId pane)
    {
        _ = InvalidateDecorationsAsync(pane).ContinueWith(
            task => RowDecorations.Log?.Invoke($"[warn] Decorating the folder again failed: {task.Exception?.GetBaseException().Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // The pane itself, never normalized: a result for the secondary pane must not land on the primary one while dual
    // pane is off.
    private ExplorerPane PaneFor(PaneId pane) => pane == PaneId.Secondary ? Secondary : Primary;
}
