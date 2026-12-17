using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly WindowLayoutController _windowLayout;

    private sealed class LayoutHost(MainWindow owner) : IWindowLayoutHost
    {
        public ExplorerWorkspace? Workspace => owner._workspace;
        public bool IsSearching(PaneId pane) => owner._search?.IsActiveForPane(pane) == true;
        public void ApplyToolbarOverflow() => owner.ApplyToolbarOverflow();
        public void ApplyFileListViewPresentation() => owner.ApplyFileListViewPresentation();
        public void ApplySidebarLayout() => owner.ApplySidebarLayout();
        public void ApplyPreviewVisibility() => owner.ApplyPreviewVisibility();
        public void ApplyHeader(PaneId pane, ColumnLayout columns)
        {
            if (pane == PaneId.Secondary)
                owner.ApplyColumnHeader(owner.SecondaryColumnHeader, columns, pane, ref owner._secondaryColumnHeaderKey);
            else
                owner.ApplyColumnHeader(owner.PrimaryColumnHeader, columns, pane, ref owner._primaryColumnHeaderKey);
        }
    }

    private void ApplyDualPaneLayout() => _windowLayout.ApplyDualPaneLayout();
    private void ApplyColumnWidths() => _windowLayout.ApplyColumnWidths();
    private void QueuePaneSizeColumnRefresh() => _windowLayout.QueuePaneSizeColumnRefresh();
    private void QueueDetailsScrollRefresh() => _windowLayout.QueueDetailsScrollRefresh();

    private void OnPanesGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // XAML can raise this while InitializeComponent is still wiring the panes.
        if (_workspace is not null) _windowLayout.PanesSizeChanged();
    }

    private void OnDividerPressed(object sender, PointerRoutedEventArgs e) => _windowLayout.Begin(sender, e, ResizeEdge.Pane);
    private void OnDividerMoved(object sender, PointerRoutedEventArgs e) => _windowLayout.Move(sender, e);
    private async void OnDividerReleased(object sender, PointerRoutedEventArgs e) =>
        await RunUiActionAsync("Resize panes", () => _windowLayout.EndAsync(sender, e));
    private async void OnDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        await RunUiActionAsync("Reset pane split", () => _windowLayout.ResetSplitAsync(e));

    private void OnSidebarDividerPressed(object sender, PointerRoutedEventArgs e) => _windowLayout.Begin(sender, e, ResizeEdge.Sidebar);
    private void OnSidebarDividerMoved(object sender, PointerRoutedEventArgs e) => _windowLayout.Move(sender, e);
    private async void OnSidebarDividerReleased(object sender, PointerRoutedEventArgs e) =>
        await RunUiActionAsync("Resize sidebar", () => _windowLayout.EndAsync(sender, e));

    private async void OnSidebarDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_workspace?.Settings.SidebarVisible == true)
            await RunUiActionAsync("Sidebar", ToggleSidebarAsync);
    }

    private void OnPreviewDividerPressed(object sender, PointerRoutedEventArgs e) => _windowLayout.Begin(sender, e, ResizeEdge.Preview);
    private void OnPreviewDividerMoved(object sender, PointerRoutedEventArgs e) => _windowLayout.Move(sender, e);
    private async void OnPreviewDividerReleased(object sender, PointerRoutedEventArgs e) =>
        await RunUiActionAsync("Resize preview pane", () => _windowLayout.EndAsync(sender, e));

    private void OnPreviewDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_workspace?.Settings.PreviewVisible == true)
            _ = RunUiActionAsync("Preview pane", TogglePreviewPaneAsync);
    }

    private void OnColumnThumbPressed(object sender, PointerRoutedEventArgs e) => _windowLayout.Begin(sender, e, ResizeEdge.Column);
    private void OnColumnThumbMoved(object sender, PointerRoutedEventArgs e) => _windowLayout.Move(sender, e);
    private async void OnColumnThumbReleased(object sender, PointerRoutedEventArgs e) =>
        await RunUiActionAsync("Resize columns", () => _windowLayout.EndAsync(sender, e));

    private void OnColumnThumbDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ColumnResizeTarget target }) return;

        e.Handled = true;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down))
            SizeAllColumnsToFit(target.Pane);
        else
            SizeColumnToFit(target.ColumnId, target.Pane, save: true);
    }
}
