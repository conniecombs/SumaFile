namespace SimpleFile.Core;

public sealed partial class ExplorerWorkspace
{
    public bool CanReopenClosedTab => _panesTabs.CanReopenClosedTab(this);

    public Task ToggleDualPaneAsync(CancellationToken cancellationToken = default) =>
        _panesTabs.ToggleDualPaneAsync(this, cancellationToken);

    public Task CloseFilePaneAsync(PaneId pane, CancellationToken cancellationToken = default) =>
        _panesTabs.CloseFilePaneAsync(this, pane, cancellationToken);

    public void SwapFilePanes() =>
        _panesTabs.SwapFilePanes(this);

    public void ActivatePane(PaneId pane) =>
        _panesTabs.ActivatePane(this, pane);

    public void SwitchActivePane() =>
        _panesTabs.SwitchActivePane(this);

    public Task FocusSecondaryAsync(CancellationToken cancellationToken = default) =>
        _panesTabs.FocusSecondaryAsync(this, cancellationToken);

    public Task OpenNewTabAsync(PaneId? pane = null, string? path = null, CancellationToken cancellationToken = default) =>
        _panesTabs.OpenNewTabAsync(this, pane, path, cancellationToken);

    public Task SwitchToTabAsync(string tabId, PaneId pane, CancellationToken cancellationToken = default) =>
        _panesTabs.SwitchToTabAsync(this, tabId, pane, cancellationToken);

    public Task CloseTabAsync(string tabId, PaneId pane, CancellationToken cancellationToken = default) =>
        _panesTabs.CloseTabAsync(this, tabId, pane, cancellationToken);

    /// <summary>Moves a tab to another position in its pane's strip. See <see cref="StripReorder"/>.</summary>
    public bool MoveTab(string tabId, PaneId pane, int index) =>
        _panesTabs.MoveTab(this, tabId, pane, index);

    public Task ReopenClosedTabAsync(CancellationToken cancellationToken = default) =>
        _panesTabs.ReopenClosedTabAsync(this, cancellationToken);

    public Task SwitchTabByAsync(int delta, CancellationToken cancellationToken = default) =>
        _panesTabs.SwitchTabByAsync(this, delta, cancellationToken);

    public Task SwitchToTabAtAsync(int oneBasedIndex, CancellationToken cancellationToken = default) =>
        _panesTabs.SwitchToTabAtAsync(this, oneBasedIndex, cancellationToken);

    public Task OpenInOtherPaneAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) =>
        _panesTabs.OpenInOtherPaneAsync(this, path, isDirectory, cancellationToken);

    public bool SetTabPinned(string tabId, PaneId pane, bool pinned)
    {
        lock (Gate)
        {
            var tabs = Pane(Normalize(pane)).Tabs;
            var index = tabs.FindIndex(t => t.Id == tabId);
            if (index < 0 || tabs[index].Pinned == pinned) return false;
            var tab = tabs[index];
            tabs.RemoveAt(index);
            tab.Pinned = pinned;
            tabs.Insert(tabs.Count(t => t.Pinned), tab);
        }
        NotifyChanged();
        return true;
    }

    /// <summary>Copy one tab's path, history and view into an independent session.</summary>
    public WorkspaceLayout? LayoutForWindow(PaneId pane, string? tabId = null)
    {
        lock (Gate)
        {
            var current = CaptureLayout();
            var source = pane == PaneId.Secondary ? current.Secondary : current.Primary;
            var tab = source.Tabs.FirstOrDefault(t => t.Id == (tabId ?? source.ActiveTabId));
            if (tab is null || string.IsNullOrWhiteSpace(tab.Path)) return null;
            tab.Pinned = false;
            source.Path = tab.Path;
            source.Tabs = [tab];
            source.ActiveTabId = tab.Id;
            return new WorkspaceLayout { Primary = source, SortBy = current.SortBy, SortAscending = current.SortAscending };
        }
    }
}
