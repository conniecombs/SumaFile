using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using Windows.UI.Core;
using SimpleFile.Ipc;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace SimpleFile.App;

public sealed partial class MainWindow
{

    private void OnPrimaryFileWheelChanged(object sender, PointerRoutedEventArgs e) =>
        HandleFileListWheel(e, PaneId.Primary);

    private void OnSecondaryFileWheelChanged(object sender, PointerRoutedEventArgs e) =>
        HandleFileListWheel(e, PaneId.Secondary);

    private void HandleFileListWheel(PointerRoutedEventArgs e, PaneId pane)
    {
        if (_workspace is null)
        {
            return;
        }

        CancelPosition(pane);
        if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            _workspace.ForegroundScheduler.RecordActivity(ForegroundActivityKind.Scrolling);
            return;
        }

        var delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        var size = _workspace.NudgeFileListIconSize(pane, delta > 0 ? 1 : -1);
        ApplyFileListViewPresentation();
        QueueViewIconSizeSave();
        SetStatusText($"Icon size {size} px");
    }

    private void OnPrimaryPanePressed(object sender, PointerRoutedEventArgs e) => PressPane(PaneId.Primary);

    private void OnSecondaryPanePressed(object sender, PointerRoutedEventArgs e) => PressPane(PaneId.Secondary);

    private void PressPane(PaneId pane)
    {
        CancelPosition(pane);
        _workspace?.ActivatePane(pane);
    }

    private async void OnPrimaryBack(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Navigation", () => GoHistory(ActiveUiPane, -1));

    private async void OnPrimaryForward(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Navigation", () => GoHistory(ActiveUiPane, 1));

    private async void OnPrimaryUp(object sender, RoutedEventArgs e)
    {
        if (_workspace is not null)
        {
            await RunUiActionAsync("Navigation", () => _workspace.GoUpAsync(ActiveUiPane));
        }
    }

    private async Task GoHistory(PaneId pane, int delta)
    {
        if (_workspace is null)
        {
            return;
        }

        if (delta < 0)
        {
            await _workspace.GoBackAsync(pane);
        }
        else
        {
            await _workspace.GoForwardAsync(pane);
        }
    }

    private async void OnRefreshDrives(object sender, RoutedEventArgs e)
    {
        if (_workspace is not null)
        {
            await RunUiActionAsync("Refresh drives", () => _workspace.RefreshDrivesAsync());
        }
    }

    private void OnToggleQuickAccess(object sender, RoutedEventArgs e)
    {
        _quickAccessCollapsed = !_quickAccessCollapsed;
        if (_workspace is not null)
        {
            _workspace.Settings.QuickAccessCollapsed = _quickAccessCollapsed;
        }

        SetExpandGlyph(QuickAccessCollapseButton, _quickAccessCollapsed, "Quick access");
        ApplySidebarSectionVisibility();
    }

    private void OnToggleMyPc(object sender, RoutedEventArgs e)
    {
        _myPcCollapsed = !_myPcCollapsed;
        if (_workspace is not null)
        {
            _workspace.Settings.MyPcCollapsed = _myPcCollapsed;
        }

        SetExpandGlyph(MyPcCollapseButton, _myPcCollapsed, "This PC");
        ApplySidebarSectionVisibility();
    }

    private void OnToggleTags(object sender, RoutedEventArgs e)
    {
        _tagsCollapsed = !_tagsCollapsed;
        if (_workspace is not null)
        {
            _workspace.Settings.TagsCollapsed = _tagsCollapsed;
        }

        SetExpandGlyph(TagsCollapseButton, _tagsCollapsed, "Labels");
        ApplySidebarSectionVisibility();
    }

    private async void OnTabKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_workspace is null || sender is not Button { Tag: PaneTab tab })
        {
            return;
        }

        if (e.Key == VirtualKey.F2 && !IsKeyDown(VirtualKey.Control) && !IsKeyDown(VirtualKey.Menu))
        {
            e.Handled = true;
            await RunUiActionAsync("Customize tab", () => EditTabAsync(tab));
            return;
        }

        // Ctrl+Shift+PageUp and PageDown move the tab, as in a browser. (Ctrl+Shift+Left and Right are the
        // window's shortcuts for the left and the right pane.)
        if (e.Key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            if (IsKeyDown(VirtualKey.Control) && IsKeyDown(VirtualKey.Shift))
            {
                e.Handled = true;
                TryMoveTabWithKeyboard(tab, e.Key == VirtualKey.PageDown ? 1 : -1);
            }

            return;
        }

        if (e.Key is not VirtualKey.Left and not VirtualKey.Right)
        {
            return;
        }

        e.Handled = true;
        var pane = _workspace.TabStrip(tab.Pane);
        if (pane.Tabs.Count == 0)
        {
            return;
        }

        var index = pane.Tabs.FindIndex(candidate => candidate.Id == tab.TabId);
        if (index < 0)
        {
            return;
        }

        var delta = e.Key == VirtualKey.Right ? 1 : -1;
        var next = pane.Tabs[(index + delta + pane.Tabs.Count) % pane.Tabs.Count];
        await RunUiActionAsync("Tab", () => _workspace.SwitchToTabAsync(next.Id, tab.Pane));
    }

    private async void OnQuickAccessClick(object sender, ItemClickEventArgs e)
    {
        if (_workspace is not null && e.ClickedItem is QuickAccessRow row)
        {
            await RunUiActionAsync("Quick access", () => _workspace.NavigateSpecialAsync(row.Command, _workspace.SidebarTarget));
        }
    }

    private async void OnDriveClick(object sender, ItemClickEventArgs e)
    {
        if (_workspace is not null && e.ClickedItem is DriveRow row)
        {
            await RunUiActionAsync("Drive", async () =>
            {
                if (DrivePresentation.Status(row.Source) == "unknown")
                {
                    await _workspace.RefreshDriveAsync(row.Path, quiet: true);
                }

                await _workspace.OpenPathAsync(row.Path, isDirectory: true, _workspace.SidebarTarget);
            });
        }
    }

    private void OnPrimaryFileRightTapped(object sender, RightTappedRoutedEventArgs e) =>
        SelectRightTapped(PrimaryFileList, PaneId.Primary, e);

    private void OnSecondaryFileRightTapped(object sender, RightTappedRoutedEventArgs e) =>
        SelectRightTapped(SecondaryFileList, PaneId.Secondary, e);

    private void SelectRightTapped(ListView list, PaneId pane, RightTappedRoutedEventArgs e)
    {
        if (_workspace is null || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var view = FindAncestor<FileRowView>(source);
        var row = view?.Row;
        if (row is null)
        {
            // Blank space: drop the stale selection so the ContextFlyout that follows
            // builds the background menu instead of acting on hidden items.
            _workspace.ActivatePane(pane);
            if (list.SelectedItems.Count > 0)
            {
                list.SelectedItems.Clear();
            }

            return;
        }

        if (list.SelectedItems.OfType<FileRow>().Any(item =>
                item.Path == row.Path))
        {
            return;
        }

        _applyingWorkspace = true;
        try
        {
            list.SelectedItems.Clear();
            list.SelectedItems.Add(row);
        }
        finally
        {
            _applyingWorkspace = false;
        }

        _workspace.SelectPath(row.Path, pane);
        QueuePreview(row);
        UpdateSelectionStatus();
    }

    private void OnPrimarySelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(PrimaryFileList, PaneId.Primary, e);

    private void OnSecondarySelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(SecondaryFileList, PaneId.Secondary, e);

    private void OnPrimaryDetailsSelectionChanged(object? sender, DetailsFileSelectionChangedEventArgs e) =>
        HandleDetailsSelectionChanged(PrimaryDetailsFileList, PaneId.Primary, e);

    private void OnSecondaryDetailsSelectionChanged(object? sender, DetailsFileSelectionChangedEventArgs e) =>
        HandleDetailsSelectionChanged(SecondaryDetailsFileList, PaneId.Secondary, e);

    private void HandleSelectionChanged(ListView list, PaneId pane, SelectionChangedEventArgs e)
    {
        // A drag-select changes the selection by several runs of rows and tells of it once, when all are in.
        if (_applyingWorkspace || _marqueeChangingSelection || _workspace is null)
        {
            return;
        }

        CancelPosition(pane);
        if (CompleteVirtualSelection(pane, list)) return;
        SelectionChangedTo(
            pane,
            e.AddedItems.OfType<FileRow>().LastOrDefault() ?? list.SelectedItems.OfType<FileRow>().LastOrDefault(),
            list == ActiveFileList);
    }

    /// <summary>
    /// The pane's selection has changed and <paramref name="row"/> is its newest row, or null when nothing is
    /// selected: the workspace's selected path, the preview and the status bar follow.
    /// </summary>
    private void SelectionChangedTo(PaneId pane, FileRow? row, bool activeList)
    {
        if (_workspace is null)
        {
            return;
        }

        if (row is null || row.IsPending)
        {
            if (activeList)
            {
                _workspace.SelectPath(null, pane);
                ClearPreview();
                UpdateSelectionStatus();
            }

            return;
        }

        _workspace.SelectPath(row.Path, pane);
        QueuePreview(row);
        UpdateSelectionStatus();
    }

    private void HandleDetailsSelectionChanged(DetailsFileListView list, PaneId pane, DetailsFileSelectionChangedEventArgs e)
    {
        if (_applyingWorkspace || _workspace is null)
        {
            return;
        }

        CancelPosition(pane);
        if (CompleteVirtualSelection(pane, list.MarqueeList)) return;
        var row = e.AddedRows.LastOrDefault() ?? list.SelectedRow;
        if (row is null)
        {
            if (pane == _workspace.ActivePane)
            {
                _workspace.SelectPath(null, pane);
                ClearPreview();
                UpdateSelectionStatus();
            }

            return;
        }

        _workspace.SelectPath(row.Path, pane);
        QueuePreview(row);
        UpdateSelectionStatus();
    }

    private async void OnPrimaryFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // With one click to open, the first click of a double click has opened the row already.
        if (_workspace?.Settings.SingleClickOpen != true && DoubleTapHitsRow(e.OriginalSource))
        {
            await RunUiActionAsync("Open", () => OpenSelectedFile(PaneId.Primary));
        }
    }

    private async void OnSecondaryFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_workspace?.Settings.SingleClickOpen != true && DoubleTapHitsRow(e.OriginalSource))
        {
            await RunUiActionAsync("Open", () => OpenSelectedFile(PaneId.Secondary));
        }
    }

    /// <summary>
    /// One click opens (Settings, Behavior): a plain click on a row of the List, Tiles or Content view, which that
    /// click left as the only selected row. The Details view does the same itself.
    /// </summary>
    private async void OnFileTapped(PaneId pane, TappedRoutedEventArgs e)
    {
        if (_workspace?.Settings.SingleClickOpen != true || !DoubleTapHitsRow(e.OriginalSource))
        {
            return;
        }

        var onTextBox = false;
        for (var current = e.OriginalSource as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox)
            {
                onTextBox = true;
                break;
            }
        }

        if (ItemActivation.OpensOnTap(
                singleClickOpen: true,
                IsKeyDown(VirtualKey.Control),
                IsKeyDown(VirtualKey.Shift),
                IsKeyDown(VirtualKey.Menu),
                onTextBox,
                SelectedRowsForPane(pane).Count))
        {
            await RunUiActionAsync("Open", () => OpenSelectedFile(pane));
        }
    }

    /// <summary>Double-clicks on blank list space must not open the current selection.</summary>
    private static bool DoubleTapHitsRow(object? originalSource)
    {
        var current = originalSource as DependencyObject;
        while (current is not null)
        {
            if (current is FileRowView or ListViewItem)
            {
                return true;
            }

            if (current is ListView)
            {
                return false;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void OnPrimaryDetailsRowInvoked(object? sender, DetailsFileRowEventArgs e) =>
        await RunUiActionAsync("Open", () => OpenSelectedFile(PaneId.Primary));

    private async void OnSecondaryDetailsRowInvoked(object? sender, DetailsFileRowEventArgs e) =>
        await RunUiActionAsync("Open", () => OpenSelectedFile(PaneId.Secondary));

    private async void OnPrimaryFileKeyDown(object sender, KeyRoutedEventArgs e) =>
        await RunUiActionAsync("File list", () => HandleFileKey(e, PaneId.Primary));

    private async void OnSecondaryFileKeyDown(object sender, KeyRoutedEventArgs e) =>
        await RunUiActionAsync("File list", () => HandleFileKey(e, PaneId.Secondary));

    private async void OnPrimaryDetailsFileKeyDown(object sender, KeyRoutedEventArgs e) =>
        await RunUiActionAsync("File list", () => HandleFileKey(e, PaneId.Primary));

    private async void OnSecondaryDetailsFileKeyDown(object sender, KeyRoutedEventArgs e) =>
        await RunUiActionAsync("File list", () => HandleFileKey(e, PaneId.Secondary));

    private CancellationTokenSource? _seek;

    private async Task<string?> TypeAheadInListingAsync(ExplorerWorkspace workspace, PaneId pane, char character)
    {
        _seek?.Cancel();
        using var seek = new CancellationTokenSource();
        _seek = seek;
        try
        {
            workspace.ForegroundScheduler.RecordActivity(ForegroundActivityKind.Typing);
            var buffer = workspace.TypeAheadBuffer.Append(character, TimeSpan.FromSeconds(1));
            var match = await workspace.LocateRowAsync(pane, buffer, prefix: true, seek.Token);
            if (_seek != seek || seek.IsCancellationRequested || _workspace != workspace || workspace.ActivePane != pane
                || workspace.TypeAheadBuffer.Text != buffer || _search?.IsActiveForPane(pane) == true) return null;
            if (match is not null) SyncFromWorkspace();
            return match;
        }
        finally
        {
            if (_seek == seek) _seek = null;
        }
    }

    private async Task HandleFileKey(KeyRoutedEventArgs e, PaneId pane)
    {
        CancelPosition(pane);
        // Keys typed into the inline rename box belong to the box, not to the list.
        if (e.OriginalSource is TextBox)
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await OpenSelectedFile(pane);
            return;
        }

        if (_workspace is null)
        {
            return;
        }

        var chord = IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Menu)
            || IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows);
        if (!TypeAhead.TryMapKey(e.Key.ToString(), chord, out var character))
        {
            return;
        }

        // Backspace only edits an active type-ahead buffer; otherwise it stays "go up".
        if (character == '\b' && _workspace.TypeAheadBuffer.Text.Length == 0)
        {
            return;
        }

        // Match what this pane shows: its search results when it shows any, else its folder.
        var searchResults = _search?.IsActiveForPane(pane) == true ? _search.Results : null;
        string? matchPath;
        if (searchResults is null && _workspace.Pane(pane).Listing is { Window: not null } or { Materializing.IsCompleted: false })
        {
            e.Handled = true;
            matchPath = await TypeAheadInListingAsync(_workspace, pane, character);
            if (matchPath is null || _workspace is null) return;
        }
        else
        {
            _seek?.Cancel();
            matchPath = _workspace.MatchTypeAheadPath(character, pane, searchResults);
            if (matchPath is null)
            {
                e.Handled = character == '\b';
                return;
            }
        }

        e.Handled = true;
        _workspace.SelectPath(matchPath, pane);
        // Typing a name moves to that one item, so it replaces a multi-selection.
        SelectRow(pane, matchPath, replaceSelection: true);
        var row = SelectedRowForPane(pane);
        if (row is not null)
        {
            QueuePreview(row);
        }

        UpdateSelectionStatus();
    }

    internal static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private async Task OpenSelectedFile(PaneId pane)
    {
        if (_workspace is not null && SelectedRowForPane(pane) is FileRow row)
        {
            if (_engineRoute is not null)
            {
                if (row.IsDir && SyncPaths.ValidPart(row.Name) &&
                    row.Path == System.IO.Path.Combine(_workspace.Pane(pane).Path, row.Name))
                    await NavigateEngineFolderAsync(pane, row.Path);
                else SetStatusText("Only ordinary folders can be opened here.");
                return;
            }
            await SaveViewIconSizeNowAsync();
            if (PathRules.IsRecycleBinPath(_workspace.Pane(pane).Path) && row.IsDir)
            {
                await RestoreSelectedAsync();
                return;
            }

            await _workspace.OpenEntryAsync(
                new FileEntry { Name = row.Name, Path = row.Path, IsDir = row.IsDir },
                pane);
        }
    }

    private bool BlockIncompleteSelectAll()
    {
        if (_workspace is null) return true;
        var pane = _workspace.ActivePane;
        var rows = pane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles;
        if (_search?.IsActiveForPane(pane) == true || _workspace.CanSelectAll(pane, rows.Select(row => row.Path)))
        {
            return false;
        }

        if (_workspace.WindowFor(pane) is not null)
        {
            _ = RunUiActionAsync("Select all", () => SelectEntireListingAsync(_workspace, pane));
            return true;
        }

        ShowMessage("Select all", "This folder is still loading. Try Select all again when it finishes.",
            InfoBarSeverity.Informational);
        return true;
    }

    private void SelectAllActiveFileList()
    {
        if (BlockIncompleteSelectAll()) return;
        var pane = _workspace?.ActivePane ?? PaneId.Primary;
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            details.SelectAll();
            return;
        }

        ActiveFileList.SelectAll();
    }

    private void ClearSelectionForPane(PaneId pane)
    {
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            details.ClearSelection();
            return;
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        list.SelectedItems.Clear();
    }

    private void UpdateSelectionStatus()
    {
        if (_workspace is null)
        {
            return;
        }

        if (_engineRoute is not null)
        {
            SetCountText($"{ActiveSelectedRows.Count:N0} selected");
            return;
        }
        var searchCount = _search?.IsActiveForPane(_workspace.ActivePane) == true
            ? _search.ResultCount
            : (int?)null;
        var visible = _workspace.VisibleEntriesFor(_workspace.ActivePane);
        if (searchCount.HasValue)
        {
            var bar = _workspace.ActivePane == PaneId.Primary ? PrimaryPane.ContextBar : SecondaryPane.ContextBar;
            bar.ShowMatch(ActiveSelectedRows is [var result] ? result : null);
        }
        var selectedEntries = ActiveSelectedRows
            .Select(row => new FileEntry { Name = row.Name, Path = row.Path, IsDir = row.IsDir, Size = row.Size })
            .ToList();
        RefreshWorkflowButtons(selectedEntries);
        _toolbar?.UpdateStatusBar(
            _workspace.WindowFor(_workspace.ActivePane)?.Total ?? visible.Count,
            selectedEntries,
            searchCount,
            _search is null ? null : ActiveSearchQuery);
        ApplyStatusBarState();
    }

    private void QueuePreviewFromSelection()
    {
        ApplyPreviewVisibility();
        if (PreviewPanel.Visibility == Visibility.Visible) _previewPresenter.QueueFromSelection();
    }

    private void RequeueCurrentPreview()
    {
        if (ActiveSelectedRow is { } row)
        {
            QueuePreview(row);
        }
    }

    private void QueuePreview(FileRow row)
    {
        ApplyPreviewVisibility();
        if (PreviewPanel.Visibility == Visibility.Visible) _previewPresenter.Queue(row);
    }

    private void ClearPreview()
    {
        ApplyPreviewVisibility();
        _previewPresenter.Clear();
    }

    private async void OnPreviewOpenClick(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Open", _previewPresenter.OpenSelectedAsync);

    private async void OnPreviewRevealClick(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Reveal in folder", _previewPresenter.RevealSelectedAsync);

    private async void OnPreviewOpenWithClick(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Open With", OpenSelectedWithAsync);

    private async Task OpenSelectedWithAsync()
    {
        await _previewPresenter.OpenWithSelectedAsync();
    }

    private async void OnPreviewChecksumClick(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Checksum", _previewPresenter.ComputeChecksumAsync);

    private async void OnPreviewCompareClick(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Compare files", CompareSelectedFilesAsync);

    private async Task CompareSelectedFilesAsync()
    {
        if (_workspace?.DualPaneEnabled == true && ActiveSelectedRows.Count == 1
            && SelectedRowsForPane(PaneId.Primary) is [{ } left] && SelectedRowsForPane(PaneId.Secondary) is [{ } right])
        {
            await _previewPresenter.CompareSelectedFilesAsync([left, right]);
            return;
        }
        await _previewPresenter.CompareSelectedFilesAsync();
    }

    private async void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (_workspace is not null && sender is FrameworkElement { Tag: PaneTab tab })
        {
            await RunUiActionAsync("Tab", () => _workspace.SwitchToTabAsync(tab.TabId, tab.Pane));
        }
    }

    private async void OnTabPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint((UIElement)sender).Properties.IsMiddleButtonPressed)
        {
            return;
        }

        if (_workspace is not null && sender is FrameworkElement { Tag: PaneTab tab })
        {
            e.Handled = true;
            await RunUiActionAsync("Tab", () => _workspace.CloseTabAsync(tab.TabId, tab.Pane));
        }
    }

    private async void OnTabCloseClick(object sender, RoutedEventArgs e)
    {
        if (_workspace is not null && sender is Button { Tag: PaneTab tab })
        {
            await RunUiActionAsync("Tab", () => _workspace.CloseTabAsync(tab.TabId, tab.Pane));
        }
    }

    private async void OnNewTabClick(object sender, RoutedEventArgs e)
    {
        if (_workspace is not null && sender is Button { Tag: PaneId pane })
        {
            await RunUiActionAsync("Tab", () => _workspace.OpenNewTabAsync(pane));
        }
    }

    private FileRowView? _inlineRenameView;

    private object? _inlineRenamePending;

    private bool IsInlineRenameActive => _inlineRenamePending is not null || _inlineRenameView?.IsRenaming == true;

    /// <summary>
    /// F2 with exactly one item selected renames it in place, in every view. Returns false (so the
    /// caller falls back to the rename dialog) for multiple or no selection, in the Recycle Bin, or
    /// when the row cannot be realized.
    /// </summary>
    private bool TryBeginInlineRename()
    {
        var workspace = _workspace;
        if (workspace is null)
        {
            return false;
        }

        if (IsInlineRenameActive)
        {
            return true;
        }

        var pane = ActiveUiPane;
        if (PathRules.IsRecycleBinPath(workspace.Pane(pane).Path))
        {
            return false;
        }

        var selected = SelectedRowsForPane(pane);
        if (selected.Count != 1)
        {
            return false;
        }

        var target = selected[0];
        if (RowViewForRename(pane, target) is null)
        {
            return false;
        }

        // Start on a later, low-priority tick: a context menu or the command palette that
        // invoked Rename restores focus to its previous owner as it closes, and that focus
        // change would otherwise land on the new box and cancel the rename at once.
        // Escape and a subsequent F2 can arrive before the first layout finishes.
        var request = new object();
        _inlineRenamePending = request;
        if (DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => _ = RunUiActionAsync("Rename", OpenAsync))) return true;
        _inlineRenamePending = null;
        return false;

        bool StillSelected() => ReferenceEquals(_inlineRenamePending, request)
            && ReferenceEquals(_workspace, workspace) && ActiveUiPane == pane
            && SelectedRowsForPane(pane) is { Count: 1 } rows && ReferenceEquals(rows[0], target);

        async Task OpenAsync()
        {
            try
            {
                if (!StillSelected()) return;
                if (RowViewForRename(pane, target) is { } view)
                {
                    var root = RootGrid.XamlRoot;
                    if (root is null) return;
                    var focus = FocusManager.GetFocusedElement(root);
                    await view.WaitForRenameLayoutAsync(target);
                    if (!StillSelected() || !ReferenceEquals(RootGrid.XamlRoot, root)
                        || !ReferenceEquals(FocusManager.GetFocusedElement(root), focus)
                        || !ReferenceEquals(view.Row, target)) return;
                    if (view.BeginRename(CommitInlineRenameAsync))
                    {
                        _inlineRenameView = view;
                        return;
                    }
                }

                // A row which still cannot be edited in place uses the dialog.
                if (!StillSelected()) return;
                _inlineRenamePending = null;
                await _fileOperationDialogs.PromptAndRenameAsync();
            }
            finally
            {
                if (ReferenceEquals(_inlineRenamePending, request)) _inlineRenamePending = null;
            }
        }
    }

    /// <summary>
    /// The view of <paramref name="row"/> in the list the pane is showing, scrolled into view first: the Details
    /// list, or the plain list of the List, Tiles and Content views.
    /// </summary>
    private FileRowView? RowViewForRename(PaneId pane, FileRow row)
    {
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            return details.RowViewFor(row);
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        if (list.ContainerFromItem(row) is not ListViewItem)
        {
            list.ScrollIntoView(row);
            list.UpdateLayout();
        }

        return list.ContainerFromItem(row) is ListViewItem item ? FindDescendant<FileRowView>(item) : null;
    }

    private void CancelInlineRename()
    {
        _inlineRenamePending = null;
        var view = _inlineRenameView;
        _inlineRenameView = null;
        view?.CancelRename();
    }

    private async Task CommitInlineRenameAsync(FileRow row, string newName)
    {
        _inlineRenameView = null;
        var workspace = _workspace;
        if (workspace is null)
        {
            return;
        }

        // Same rules as the Rename dialog and Advanced Rename.
        if (!AdvancedRename.IsValidFileName(newName))
        {
            ShowMessage(
                "Rename",
                $"\"{newName}\" can't be used as a name. Names can't contain < > : \" / \\ | ? * or end with a space or period.",
                InfoBarSeverity.Warning);
            return;
        }

        await RunUiActionAsync("Rename", async () =>
        {
            var utilityCts = BeginUtilityOperation("CommitInlineRenameAsync");
            try
            {
                await workspace.RenameSelectedAsync(row.Path, newName, utilityCts.Token);
            }
            finally
            {
                FinishUtilityOperation(utilityCts);
            }
        });
    }
}
