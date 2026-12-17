using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private bool _treeQueued;
    private string? _treeActivePath;
    private List<FolderTreeItem>? _treeSelectedRows;

    private static bool CanShowTree(string path) => Path.IsPathFullyQualified(path)
        && !ArchivePaths.IsInsideArchivePath(path) && !PathRules.IsRecycleBinPath(path);

    private async Task ToggleFolderTreeAsync()
    {
        if (_workspace is not { } workspace) return;
        var settings = workspace.Settings;
        settings.ShowFolderTree = !settings.ShowFolderTree || !settings.SidebarVisible;
        if (settings.ShowFolderTree) settings.SidebarVisible = true;
        else workspace.ResetFolderTree();
        SyncFromWorkspace();
        if (settings.ShowFolderTree) FolderTreeSection.StartBringIntoView();
        await workspace.SaveUiSettingsAsync();
    }

    private Task ShowTreeFromAsync(string path)
    {
        if (_workspace is not { } workspace || !CanShowTree(path))
        {
            SetStatusText("Open a folder on a drive or share to start the tree.");
            return Task.CompletedTask;
        }
        return workspace.ShowFolderTreeAsync(path);
    }

    private void UpdateTreeStatus(ExplorerWorkspace workspace)
    {
        if (!workspace.Settings.ShowFolderTree)
        {
            if (workspace.FolderTreeRoot is not null) workspace.ResetFolderTree();
            _treeSelectedRows = null;
            return;
        }
        if (!workspace.Settings.SidebarVisible) return;

        var active = workspace.Active;
        var root = workspace.FolderTreeRoot;
        var canStart = CanShowTree(active.Path);
        SidebarPanel.TreeHere.IsEnabled = canStart;
        SidebarPanel.TreeUp.IsEnabled = root is not null && PathRules.GetParentPath(root) is not null;
        var message = workspace.IsReadingTree ? "Reading folders…" : workspace.FolderTreeMessage;
        if (root is null)
        {
            message = !canStart ? "Open a folder to begin" :
                active.PathIsNetwork ? "Choose the current folder to read this share" : "Reading folders…";
            if (!_treeQueued && canStart && !active.PathIsNetwork && !active.IsNavigating && workspace.FileOps is not null)
            {
                _treeQueued = true;
                if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
                {
                    _treeQueued = false;
                    if (_workspace == workspace && workspace.Settings.ShowFolderTree && workspace.Settings.SidebarVisible
                        && workspace.FolderTreeRoot is null && !workspace.Active.PathIsNetwork && !workspace.Active.IsNavigating)
                        await RunUiActionAsync("Folder tree", () => ShowTreeFromAsync(workspace.Active.Path));
                })) _treeQueued = false;
            }
        }

        FolderTreeEmptyText.Text = message ?? "";
        FolderTreeEmptyText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        var rows = workspace.FolderTreeRows;
        if (!ReferenceEquals(rows, _treeSelectedRows) || _treeActivePath != active.Path)
        {
            _treeSelectedRows = rows;
            _treeActivePath = active.Path;
            FolderTreeList.SelectedItem = rows.FirstOrDefault(row => row.Path == active.Path);
        }
    }

    private async void OnFolderTreeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key is not (VirtualKey.Right or VirtualKey.Left)
            || _workspace is not { } workspace || FolderTreeList.SelectedItem is not FolderTreeItem row) return;
        e.Handled = true;
        var right = e.Key == VirtualKey.Right;
        if (right && row.HasChildren && !row.Expanded || !right && row.Expanded)
        {
            workspace.ToggleTreeExpanded(row.Path);
            if (right) await RunUiActionAsync("Folder tree", () => workspace.LoadTreeChildrenAsync(row.Path));
            if (_workspace != workspace) return;
        }
        var path = right ? row.Path : row.Expanded ? row.Path : PathRules.GetParentPath(row.Path);
        var current = workspace.FolderTreeRows;
        var target = current.FindIndex(item => item.Path == path);
        if (target >= 0)
        {
            if (right && row.Expanded && target + 1 < current.Count && current[target + 1].Depth > row.Depth) target++;
            var selected = current[target];
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_workspace != workspace || !ReferenceEquals(current, workspace.FolderTreeRows)) return;
                FolderTreeList.SelectedItem = selected;
                FolderTreeList.ScrollIntoView(selected);
                if (FolderTreeList.ContainerFromItem(selected) is Microsoft.UI.Xaml.Controls.ListViewItem item)
                    item.Focus(FocusState.Keyboard);
            });
        }
    }
}
