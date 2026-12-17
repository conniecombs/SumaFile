using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly record struct FolderBranch(PaneId Pane, string Folder, string? Child);
    private Flyout? _folderBranch;

    private void ShowFolderBranch(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FolderBranch address } arrow || _workspace is not { } workspace) return;
        var pane = address.Pane;
        var visit = workspace.Pane(pane).Visit;
        _folderBranch?.Hide();
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var picker = new FolderBranchPicker(address.Folder, address.Child, workspace.ShowHiddenFiles,
            workspace.Settings.NaturalSort, (path, target) =>
            {
                if (_folderBranch != flyout) return;
                flyout.Hide();
                if (_workspace != workspace || !Equals(arrow.Tag, address) || !arrow.IsLoaded
                    || !ReferenceEquals(visit, workspace.Pane(pane).Visit) || workspace.Normalize(pane) != pane) return;
                _ = RunUiActionAsync("Open folder", async () =>
                {
                    if (target == BranchTarget.Tab) await workspace.OpenNewTabAsync(pane, path);
                    else if (target == BranchTarget.Other)
                    {
                        workspace.ActivatePane(pane);
                        await workspace.OpenInOtherPaneAsync(path, isDirectory: true);
                    }
                    else await workspace.NavigatePaneAsync(pane, path);
                });
            });
        flyout.Content = picker;
        flyout.Opened += (_, _) => { if (_folderBranch == flyout) picker.Begin(); };
        flyout.Closed += (_, _) =>
        {
            picker.End();
            if (_folderBranch == flyout) _folderBranch = null;
        };
        _folderBranch = flyout;
        flyout.ShowAt(arrow);
    }
}
