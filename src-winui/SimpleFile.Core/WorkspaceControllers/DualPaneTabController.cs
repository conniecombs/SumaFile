namespace SimpleFile.Core;

internal sealed class DualPaneTabController
{
    public bool CanReopenClosedTab(ExplorerWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        lock (workspace.Gate)
        {
            return workspace.ClosedTabsController.CanReopen;
        }
    }

    public async Task ToggleDualPaneAsync(
        ExplorerWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.DualPaneEnabled)
        {
            workspace.SetDualPaneEnabledCore(false);
            workspace.SetActivePaneCore(PaneId.Primary);
            workspace.NotifyChanged();
            return;
        }

        workspace.SetDualPaneEnabledCore(true);
        if (string.IsNullOrEmpty(workspace.Secondary.Path))
        {
            await workspace.NavigatePaneAsync(
                    PaneId.Secondary,
                    workspace.Primary.Path,
                    HistoryMode.ReplaceCurrent,
                    activate: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            lock (workspace.Gate)
            {
                workspace.Secondary.EnsureActiveTab(workspace.Primary.Path);
            }

            // A hidden pane's folder is not watched, and work queued for it may have failed with nothing to
            // list it again: its rows are those it had when it was hidden. It is listed anew, as F5 would.
            await workspace.RefreshAsync(PaneId.Secondary, cancellationToken).ConfigureAwait(false);
        }

        workspace.SetActivePaneCore(PaneId.Primary);
        workspace.NotifyChanged();
    }

    public Task CloseFilePaneAsync(
        ExplorerWorkspace workspace,
        PaneId pane,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!workspace.DualPaneEnabled)
        {
            return Task.CompletedTask;
        }

        var swapped = workspace.Normalize(pane) == PaneId.Primary;
        if (swapped)
        {
            SwapPaneContents(workspace);
        }

        workspace.SetDualPaneEnabledCore(false);
        workspace.SetActivePaneCore(PaneId.Primary);
        workspace.NotifyChanged();
        if (swapped)
        {
            if (workspace.Primary.ListingInProgress && workspace.Primary.Listing is not null)
            {
                workspace.ListingViewsController.StartFill(workspace, PaneId.Primary);
            }

            // Only the primary pane is shown now; see SwapFilePanes.
            workspace.StartDecorationRefresh(PaneId.Primary);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Swaps the panes' contents. The swap starts new navigation tokens, so a late decoration merge either pane was
    /// waiting for is dropped; both panes are therefore decorated again, without listing them again, or a slow plugin's
    /// pending part would stay as it was at the swap.
    /// </summary>
    public void SwapFilePanes(ExplorerWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        SwapPaneContents(workspace);
        workspace.NotifyChanged();
        if (workspace.Primary.ListingInProgress && workspace.Primary.Listing is not null)
        {
            workspace.ListingViewsController.StartFill(workspace, PaneId.Primary);
        }

        workspace.StartDecorationRefresh(PaneId.Primary);
        if (workspace.DualPaneEnabled)
        {
            if (workspace.Secondary.ListingInProgress && workspace.Secondary.Listing is not null)
            {
                workspace.ListingViewsController.StartFill(workspace, PaneId.Secondary);
            }

            workspace.StartDecorationRefresh(PaneId.Secondary);
        }
    }

    private static void SwapPaneContents(ExplorerWorkspace workspace)
    {
        workspace.CancelColumnFill(PaneId.Primary);
        if (workspace.DualPaneEnabled) workspace.CancelColumnFill(PaneId.Secondary);
        lock (workspace.Gate)
        {
            workspace.Primary.NextNavigationToken();
            workspace.Secondary.NextNavigationToken();
            if (workspace.LinkedFolders is { } link) workspace.SetLink(new(link.Right, link.Left));
            workspace.Primary.SwapContents(workspace.Secondary);
            workspace.SelectionController.SwapFilterQueries();
        }
    }

    public void ActivatePane(ExplorerWorkspace workspace, PaneId pane)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var next = workspace.DualPaneEnabled && pane == PaneId.Secondary ? PaneId.Secondary : PaneId.Primary;
        if (workspace.ActivePane == next)
        {
            return;
        }

        workspace.SetActivePaneCore(next);
        workspace.NotifyChanged();
    }

    public void SwitchActivePane(ExplorerWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!workspace.DualPaneEnabled)
        {
            return;
        }

        ActivatePane(workspace, workspace.ActivePane == PaneId.Primary ? PaneId.Secondary : PaneId.Primary);
    }

    public async Task FocusSecondaryAsync(
        ExplorerWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!workspace.DualPaneEnabled)
        {
            await ToggleDualPaneAsync(workspace, cancellationToken).ConfigureAwait(false);
        }

        ActivatePane(workspace, PaneId.Secondary);
    }

    public async Task OpenNewTabAsync(
        ExplorerWorkspace workspace,
        PaneId? pane = null,
        string? path = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var target = workspace.Normalize(pane ?? workspace.ActivePane);
        var state = workspace.Pane(target);
        var targetPath = path ?? state.Path;
        if (string.IsNullOrEmpty(targetPath))
        {
            targetPath = workspace.HomePath;
        }

        if (string.IsNullOrEmpty(targetPath))
        {
            return;
        }

        var tab = ExplorerPane.CreateTab(targetPath);
        lock (workspace.Gate)
        {
            state.Tabs.Add(tab);
            state.ApplyTabHistory(tab);
        }

        await workspace.NavigatePaneAsync(
                target,
                targetPath,
                HistoryMode.ReplaceCurrent,
                activate: workspace.DualPaneEnabled,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SwitchToTabAsync(
        ExplorerWorkspace workspace,
        string tabId,
        PaneId pane,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var target = workspace.Normalize(pane);
        FileTab? tab;
        lock (workspace.Gate)
        {
            tab = workspace.Pane(target).Tabs.FirstOrDefault(candidate => candidate.Id == tabId);
            if (tab is null)
            {
                return;
            }

            workspace.Pane(target).ApplyTabHistory(tab);
        }

        await workspace.NavigatePaneAsync(
                target,
                tab.Path,
                HistoryMode.None,
                activate: workspace.DualPaneEnabled,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a tab to <paramref name="index"/> in its pane's strip; an index past either end is the end. The active
    /// tab stays the active one. False when the tab is not in the pane or is already there.
    /// </summary>
    public bool MoveTab(ExplorerWorkspace workspace, string tabId, PaneId pane, int index)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var target = workspace.Normalize(pane);
        lock (workspace.Gate)
        {
            var tabs = workspace.Pane(target).Tabs;
            var from = tabs.FindIndex(tab => tab.Id == tabId);
            if (from < 0) return false;
            var pinned = tabs.Count(tab => tab.Pinned);
            var to = tabs[from].Pinned ? Math.Clamp(index, 0, pinned - 1) : Math.Clamp(index, pinned, tabs.Count - 1);
            if (from == to)
            {
                return false;
            }

            var tab = tabs[from];
            tabs.RemoveAt(from);
            tabs.Insert(to, tab);
        }

        workspace.NotifyChanged();
        return true;
    }

    public async Task CloseTabAsync(
        ExplorerWorkspace workspace,
        string tabId,
        PaneId pane,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var target = workspace.Normalize(pane);
        string? nextId = null;
        string? homeFallback = null;
        PaneId? paneToClose = null;
        lock (workspace.Gate)
        {
            var state = workspace.Pane(target);
            var closingIndex = state.Tabs.FindIndex(tab => tab.Id == tabId);
            if (closingIndex < 0 || state.Tabs[closingIndex].Pinned)
            {
                return;
            }

            workspace.ClosedTabsController.Remember(target, state.Tabs[closingIndex], closingIndex);
            state.Tabs.RemoveAt(closingIndex);
            if (state.Tabs.Count == 0)
            {
                state.ActiveTabId = null;
                if (workspace.DualPaneEnabled)
                {
                    paneToClose = target;
                }
                else
                {
                    homeFallback = workspace.HomePath;
                    if (string.IsNullOrEmpty(homeFallback))
                    {
                        homeFallback = state.Path;
                    }

                    if (string.IsNullOrEmpty(homeFallback))
                    {
                        homeFallback = workspace.Primary.Path;
                    }
                }
            }
            else if (state.ActiveTabId == tabId)
            {
                var next = state.Tabs[Math.Min(closingIndex, state.Tabs.Count - 1)];
                nextId = next.Id;
            }
        }

        if (paneToClose is not null)
        {
            await CloseFilePaneAsync(workspace, paneToClose.Value, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (homeFallback is not null)
        {
            await OpenNewTabAsync(workspace, target, homeFallback, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (nextId is not null)
        {
            await SwitchToTabAsync(workspace, nextId, target, cancellationToken).ConfigureAwait(false);
            return;
        }

        workspace.NotifyChanged();
    }

    public async Task ReopenClosedTabAsync(
        ExplorerWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ClosedTabEntry? closed;
        lock (workspace.Gate)
        {
            if (!workspace.ClosedTabsController.TryPop(out closed) || closed is null)
            {
                return;
            }
        }

        // Closing the last tab of the second pane hides the pane with no tab left. Showing it again gives it a
        // tab to stand in; the closed tab takes that one's place instead of joining it.
        var standIn = closed.Pane == PaneId.Secondary && !workspace.DualPaneEnabled && workspace.Secondary.Tabs.Count == 0;
        if (closed.Pane == PaneId.Secondary && !workspace.DualPaneEnabled)
        {
            await ToggleDualPaneAsync(workspace, cancellationToken).ConfigureAwait(false);
        }

        var target = workspace.Normalize(closed.Pane);
        string targetPath;
        lock (workspace.Gate)
        {
            var state = workspace.Pane(target);
            if (standIn && state.Tabs.Count == 1)
            {
                state.Tabs.Clear();
            }

            var tab = ClosedTabController.RestoreIntoPane(state, closed);
            targetPath = tab.Path;
        }

        await workspace.NavigatePaneAsync(
                target,
                targetPath,
                HistoryMode.None,
                activate: workspace.DualPaneEnabled,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task SwitchTabByAsync(
        ExplorerWorkspace workspace,
        int delta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var pane = workspace.ActivePane;
        var state = workspace.TabStrip(pane);
        if (state.Tabs.Count == 0)
        {
            return Task.CompletedTask;
        }

        var activeIndex = Math.Max(0, state.Tabs.FindIndex(tab => tab.Id == state.ActiveTabId));
        var next = state.Tabs[(activeIndex + delta % state.Tabs.Count + state.Tabs.Count) % state.Tabs.Count];
        return SwitchToTabAsync(workspace, next.Id, pane, cancellationToken);
    }

    public Task SwitchToTabAtAsync(
        ExplorerWorkspace workspace,
        int oneBasedIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var pane = workspace.ActivePane;
        var state = workspace.TabStrip(pane);
        if (state.Tabs.Count == 0 || oneBasedIndex < 1)
        {
            return Task.CompletedTask;
        }

        var index = oneBasedIndex >= 9
            ? state.Tabs.Count - 1
            : oneBasedIndex - 1;
        if (index < 0 || index >= state.Tabs.Count)
        {
            return Task.CompletedTask;
        }

        return SwitchToTabAsync(workspace, state.Tabs[index].Id, pane, cancellationToken);
    }

    public async Task OpenInOtherPaneAsync(
        ExplorerWorkspace workspace,
        string path,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!workspace.DualPaneEnabled)
        {
            await ToggleDualPaneAsync(workspace, cancellationToken).ConfigureAwait(false);
        }

        var other = workspace.ActivePane == PaneId.Primary ? PaneId.Secondary : PaneId.Primary;
        var destination = isDirectory ? path : PathRules.GetParentPath(path) ?? path;
        await workspace.NavigatePaneAsync(other, destination, HistoryMode.Push, activate: false, cancellationToken)
            .ConfigureAwait(false);
    }
}
