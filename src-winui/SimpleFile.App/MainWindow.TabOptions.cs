using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private static void RevealActiveTab(ScrollViewer viewer, FrameworkElement tab)
    {
        if (viewer.ScrollableWidth <= 0 || !tab.IsLoaded) return;
        var left = tab.TransformToVisual(viewer).TransformPoint(default).X;
        var right = left + tab.ActualWidth;
        var delta = left < 0 ? left : Math.Max(0, right - viewer.ViewportWidth);
        if (Math.Abs(delta) >= 0.5)
            viewer.ChangeView(Math.Clamp(viewer.HorizontalOffset + delta, 0, viewer.ScrollableWidth), null, null, true);
    }

    private async void OnFindTab(object sender, RoutedEventArgs args) =>
        await RunUiActionAsync("Find open tab", FindTabAsync);

    private async Task FindTabAsync()
    {
        if (_workspace is not { } workspace) return;
        var dialog = new TabSearchDialog(Content.XamlRoot, workspace.OpenTabs());
        await DialogHost.ShowAsync(dialog);
        if (dialog.Chosen is not { } chosen || _workspace != workspace) return;
        var pane = workspace.TabStrip(chosen.Pane);
        if (chosen.Pane == PaneId.Secondary && !pane.DualPane ||
            !pane.Tabs.Any(tab => tab.Id == chosen.Id && tab.Path == chosen.Path))
        {
            SetStatusText("That tab has changed or closed.");
            return;
        }
        if (pane.ActiveTabId == chosen.Id) workspace.ActivatePane(chosen.Pane);
        else await workspace.SwitchToTabAsync(chosen.Id, chosen.Pane);
    }

    private async Task EditTabAsync(PaneTab target)
    {
        if (_workspace is not { } workspace ||
            workspace.CopyTab(target.Pane, target.TabId) is not { } tab) return;
        var dialog = new TabOptionsDialog(Content.XamlRoot, tab);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || _workspace != workspace) return;
        if (!workspace.CustomizeTab(target.Pane, target.TabId, tab.Path, dialog.Options))
            SetStatusText("That tab has changed or closed. Open Customize tab again.");
    }
}
