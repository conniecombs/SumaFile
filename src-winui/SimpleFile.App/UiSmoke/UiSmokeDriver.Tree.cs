#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFolderTreeAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Projects")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "Photos")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(folder, "Work")).FullName;
        var current = Directory.CreateDirectory(Path.Combine(work, "Current")).FullName;
        Directory.CreateDirectory(Path.Combine(work, "Reference"));
        Directory.CreateDirectory(Path.Combine(folder, "Archive"));

        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        if (workspace.Settings.ShowFolderTree) workspace.Settings.ShowFolderTree = false;
        workspace.ResetFolderTree();
        await _commands.RunAppCommandAsync("toggle-folder-tree");
        await SmokeWaitAsync(() => _layout.FolderTreeSection.Visibility == Visibility.Visible
            && workspace.FolderTreeRows.Count == 4 && _layout.FolderTreeList.Items.Count == 4, "initial tree");
        _layout.FolderTreeSection.StartBringIntoView();
        await SmokeWaitAsync(() => SmokeDescendants<Button>(_layout.FolderTreeList).Any(button => button.Tag as string == work),
            "branch button");
        Button ButtonFor(string path) => SmokeDescendants<Button>(_layout.FolderTreeList).First(button => button.Tag as string == path);
        SmokeAssert(!ButtonFor(photos).IsHitTestVisible, "Empty folder has an expander");
        SmokeInvoke(ButtonFor(work));
        await SmokeWaitAsync(() => _layout.FolderTreeList.Items.Count == 6 && workspace.FolderTreeRows.Any(row => row.Path == current),
            "nested tree row");
        await Task.Delay(180);
        await SmokeCaptureAsync(_layout.FolderTreeSection, Path.Combine(root, "folder-tree.png"));
        SmokeInvoke(ButtonFor(work));
        await SmokeWaitAsync(() => _layout.FolderTreeList.Items.Count == 4, "branch collapsed");

        var nested = Directory.CreateDirectory(Path.Combine(photos, "Portraits")).FullName;
        _layout.OnRefreshFolderTree(_window, new RoutedEventArgs());
        await SmokeWaitAsync(() => workspace.FolderTreeRows.Any(row => row.Path == photos && row.HasChildren)
            && SmokeDescendants<Button>(_layout.FolderTreeList).Any(button => button.Tag as string == photos && button.IsHitTestVisible),
            "new expand arrow under unchanged parent");
        SmokeInvoke(ButtonFor(photos));
        await SmokeWaitAsync(() => workspace.FolderTreeRows.Any(row => row.Path == nested), "first new child");
        SmokeInvoke(_layout.SidebarPanel.TreeUp);
        await SmokeWaitAsync(() => workspace.FolderTreeRoot == root && !workspace.IsReadingTree
            && workspace.FolderTreeRows.Any(row => row.Path == nested && row.Depth == 3), "step up preserving tree");
        SmokeInvoke(_layout.SidebarPanel.TreeHere);
        await SmokeWaitAsync(() => workspace.FolderTreeRoot == folder && !workspace.IsReadingTree, "reset to active folder");
        await _commands.RunAppCommandAsync("toggle-folder-tree");
        SmokeAssert(!workspace.Settings.ShowFolderTree && workspace.FolderTreeRows.Count == 0, "Tree did not reset on hide");
        results.Add(new { scenario = "folder-tree", changedChild = true, collapsed = true, parentRetainedBranch = true });
    }
}
#endif
