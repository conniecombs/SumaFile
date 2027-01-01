using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private CommandPalettePresenter? _palette;
    private bool _commandPaletteOpen => _palette?.IsOpen == true;
    private bool _syncingViewOptionsFlyout;
    private int _viewIconSizeSaveToken;
    private readonly SemaphoreSlim _viewIconSizeSaveGate = new(1, 1);

    private void FocusSearchUi() => FocusOmnibar(OmnibarMode.Search);

    private void FocusFilterUi() => FocusOmnibar(OmnibarMode.Filter);

    private PaneId ActiveUiPane => _workspace?.Normalize(_workspace.ActivePane) ?? PaneId.Primary;

    private string ActiveSearchQuery => _search is { IsAdvanced: true } active ? active.SearchSummary : _search?.Query ?? "";

    private void SetSearchCancelEnabled(bool enabled)
    {
        SearchCancelButton.IsEnabled = enabled;
    }

    private void UpdateSearchCancelButtons()
    {
        SetSearchCancelEnabled(_search?.CanCancel == true);
    }

    private async void OnTogglePreview(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Preview pane", TogglePreviewPaneAsync);

    private void ApplyPreviewVisibility()
    {
        if (_engineRoute is not null) return;
        var visible = _workspace?.Settings.PreviewVisible != false;
        var collapsed = _workspace is not null && SimpleFile.Core.PreviewLayoutPolicy.ShouldCollapse(
            _workspace.Settings, PreviewHasContent(), _workspace.DualPaneEnabled,
            ExplorerContentGrid.ActualWidth, _previewManuallyExpanded);
        var width = UiSettings.NormalizePreviewWidth(
            _workspace?.Settings.PreviewWidth ?? UiSettings.PreviewDefaultWidth);
        if (_workspace is not null)
        {
            _workspace.Settings.PreviewWidth = width;
        }

        var wasShowing = PreviewPanel.Visibility == Visibility.Visible;
        PreviewPanel.Visibility = visible && !collapsed ? Visibility.Visible : Visibility.Collapsed;
        var showing = PreviewPanel.Visibility == Visibility.Visible;
        if (wasShowing && !showing)
        {
            _previewPresenter.ReleasePathBackedPreviews();
        }
        else if (!wasShowing && showing)
        {
            RequeueCurrentPreview();
        }

        PreviewPanel.Pinned = _workspace?.Settings.PreviewPinned == true;
        PreviewRail.Visibility = visible && collapsed ? Visibility.Visible : Visibility.Collapsed;
        PreviewDivider.Visibility = visible && !collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            PreviewColumn.MinWidth = collapsed ? 40 : UiSettings.PreviewMinWidth;
            PreviewColumn.MaxWidth = collapsed ? 40 : UiSettings.PreviewMaxWidth;
            PreviewColumn.Width = new GridLength(collapsed ? 40 : width);
            PreviewDividerColumn.Width = new GridLength(collapsed ? 0 : UiSettings.DualPaneDividerWidth);
        }
        else
        {
            PreviewColumn.MinWidth = 0;
            PreviewColumn.MaxWidth = 0;
            PreviewColumn.Width = new GridLength(0);
            PreviewDividerColumn.Width = new GridLength(0);
        }

        // Shown as a rail, a click hides the rail (the rail's own button opens the pane): the button says so.
        SetToggleChromeState(
            PreviewToggleButton,
            visible && !collapsed,
            "Hide preview pane",
            visible && collapsed ? "Hide preview rail" : "Show preview pane");
    }

    private void ApplyTheme(string? theme)
    {
        var next = UiSettings.NormalizeTheme(theme) switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default,
        };
        if (_appliedTheme == next && RootGrid.RequestedTheme == next)
        {
            return;
        }

        _appliedTheme = next;
        if (RootGrid.RequestedTheme != next)
        {
            RootGrid.RequestedTheme = next;
        }

        SecondaryWindowChrome.ApplyTheme(next);

        ApplyCaptionButtonColors(next);
        RefreshGeneratedThemeResources();
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyCaptionButtonColors(sender.ActualTheme);
        RefreshGeneratedThemeResources();
    }

    private void RefreshGeneratedThemeResources()
    {
        if (_engineRoute is not null)
        {
            HighlightActivePane();
            return;
        }
        _breadcrumbs.RefreshTheme();
        PrimaryTabHost.Tag = null;
        SecondaryTabHost.Tag = null;

        if (_workspace is not null)
        {
            RebuildTabs(PrimaryTabHost, PaneId.Primary);
            RebuildTabs(SecondaryTabHost, PaneId.Secondary);
            HighlightSidebarTarget();
            HighlightActivePane();
        }

        _previewPresenter.RefreshThemeResources();
    }

    private CommandPalettePresenter Palette => _palette ??= new(
        CommandPaletteOverlay, CommandPaletteInput, CommandPaletteList, CommandPaletteEmpty, CommandPaletteCount,
        PaletteCatalog, RunAppCommandAsync, () =>
        {
            if (_workspace is not null) MarqueeParts(_workspace.ActivePane).List.Focus(FocusState.Keyboard);
        });

    private IEnumerable<AppCommand> PaletteCatalog()
    {
        var custom = _workflows.Select(w => new AppCommand(w.CommandId, w.Name, "Workflows",
            _activeWorkflowShortcuts.Contains(w.Id) ? w.Shortcut : null));
        var catalog = AppCommandCatalog.WithEffectiveShortcuts(AppCommandCatalog.All, _workspace?.Settings.ShortcutOverrides);
        var rules = _selectionPresets.Select(preset => preset.Command);
        var filters = _folderFilters.Select(preset => preset.Command);
        return custom.Concat(catalog).Concat(rules).Concat(filters);
    }

    private void OpenCommandPalette(string initialQuery = "") => Palette.Open(initialQuery);
    private void CloseCommandPalette() => _palette?.Close();
    private void RefreshCommandPalette(string query) => Palette.Refresh(query);

    private void OnCommandPaletteTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_commandPaletteOpen) RefreshCommandPalette(CommandPaletteInput.Text);
    }

    private void OnCommandPaletteKeyDown(object sender, KeyRoutedEventArgs e) =>
        _ = RunUiActionAsync("Command palette", () => Palette.HandleKeyAsync(e));

    private void OnCommandPaletteItemClick(object sender, ItemClickEventArgs e) =>
        _ = RunUiActionAsync("Command palette", () => Palette.ExecuteAsync(e.ClickedItem as AppCommand));

    private void OnCommandPaletteOverlayPressed(object sender, PointerRoutedEventArgs e)
    {
        CloseCommandPalette();
    }

    private void OnCommandPaletteInnerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void CopySelectedPathsToClipboard()
    {
        var rows = ActiveSelectedRows;
        if (rows.Count == 0)
        {
            return;
        }

        var inBin = PathRules.IsRecycleBinPath(_workspace?.Active.Path);
        var paths = rows
            .Select(row => inBin && !string.IsNullOrEmpty(row.SymlinkText) ? row.SymlinkText : row.Path)
            .ToArray();
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, paths));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        SetStatusText(paths.Length == 1 ? "Path copied" : $"{paths.Length} paths copied");
    }

    private async Task RestoreSelectedAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var paths = SelectedPaths;
        if (paths is null || paths.Length == 0)
        {
            return;
        }

        // Item by item: one that cannot be restored neither stops the others nor hides what came back.
        var workspace = _workspace;
        var outcome = await workspace.RestoreRecycleBinEachAsync(paths);
        if (!ReferenceEquals(_workspace, workspace)) return;
        if (outcome.Failed.Count == 0)
        {
            SetStatusText(outcome.Summary());
        }
        else
        {
            ShowMessage("Restore", outcome.Summary(), outcome.Restored.Count == 0 ? InfoBarSeverity.Error : InfoBarSeverity.Warning);
            await FileActionResultsDialog.ReviewAsync(Content.XamlRoot, FileActionKind.Restore, outcome.PathOutcomes);
        }
    }

    private async Task EmptyRecycleBinAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Empty Recycle Bin",
            Content = "Permanently delete all items in the Recycle Bin?",
            PrimaryButtonText = "Empty Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        await _workspace.EmptyRecycleBinAsync();
        SetStatusText("Recycle Bin emptied");
    }

    private async Task ToggleHiddenFilesAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var shown = _workspace.ToggleShowHidden();
        SetStatusText(shown ? "Hidden files shown" : "Hidden files hidden");
        await _workspace.SaveUiSettingsAsync();
    }

    private async Task BookmarkCurrentFolderAsync()
    {
        if (_workspace is null || string.IsNullOrEmpty(_workspace.Active.Path))
        {
            return;
        }

        _workspace.AddBookmark(_workspace.Active.Path);
        await _workspace.SaveUiSettingsAsync();
        SetStatusText("Current folder bookmarked");
    }

    private async Task BookmarkSelectedFolderAsync()
    {
        if (_workspace is null || ActiveSelectedRow is not { IsDir: true } row)
        {
            return;
        }

        _workspace.AddBookmark(row.Path);
        await _workspace.SaveUiSettingsAsync();
        SetStatusText($"Bookmarked {row.Name}");
    }

    private async Task OpenSelectedInNewTabAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        await SaveViewIconSizeNowAsync();
        var row = ActiveSelectedRow;
        var path = row is { IsDir: true } ? row.Path : _workspace.Active.Path;
        await _workspace.OpenNewTabAsync(_workspace.ActivePane, path);
    }

    private async Task GoToLinkTargetOfSelectionAsync()
    {
        if (_workspace is null || ActiveSelectedRow is not { } row)
        {
            return;
        }

        SetStatusText(await _workspace.GoToLinkTargetAsync(_workspace.ActivePane, row.Path));
    }

    private async Task OpenSelectedInOtherPaneAsync()
    {
        if (_workspace is null || ActiveSelectedRow is not { } row)
        {
            return;
        }

        await _workspace.OpenInOtherPaneAsync(row.Path, row.IsDir);
    }

    private void OnFileRowContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (sender is not FileRowView view || view.Row is null || _workspace is null)
        {
            return;
        }

        var list = FindAncestor<ListView>(view);
        if (list is null)
        {
            return;
        }

        var pane = ReferenceEquals(list, SecondaryFileList) ? PaneId.Secondary : PaneId.Primary;
        _workspace.ActivatePane(pane);

        var row = view.Row;
        if (!list.SelectedItems.OfType<FileRow>().Any(selected =>
                selected.Path == row.Path))
        {
            list.SelectedItems.Clear();
            list.SelectedItem = row;
        }

        if (list.ContextFlyout is not MenuFlyout flyout)
        {
            return;
        }

        PopulateFileListContextFlyout(flyout, pane);
        if (e.TryGetPosition(list, out var point))
        {
            flyout.ShowAt(list, new FlyoutShowOptions { Position = point });
        }
        else
        {
            flyout.ShowAt(view);
        }

        e.Handled = true;
    }

    private void OnPrimaryDetailsRowContextRequested(object? sender, DetailsFileRowContextEventArgs e) =>
        ShowDetailsFileContextMenu(PrimaryDetailsFileList, PaneId.Primary, e);

    private void OnSecondaryDetailsRowContextRequested(object? sender, DetailsFileRowContextEventArgs e) =>
        ShowDetailsFileContextMenu(SecondaryDetailsFileList, PaneId.Secondary, e);

    private void ShowDetailsFileContextMenu(DetailsFileListView list, PaneId pane, DetailsFileRowContextEventArgs e)
    {
        if (_workspace is null)
        {
            return;
        }

        _workspace.ActivatePane(pane);
        if (!list.ContainsSelection(e.Row))
        {
            // Details already selected the exact row before raising this event. Never
            // retarget a stale context request to a different selection.
            return;
        }

        var flyout = new MenuFlyout();
        PopulateFileListContextFlyout(flyout, pane);
        if (e.Position is { } position)
        {
            flyout.ShowAt(list, new FlyoutShowOptions { Position = position });
        }
        else
        {
            flyout.ShowAt(e.Anchor);
        }
    }

    private void OnPrimaryDetailsBackgroundContextRequested(object? sender, DetailsFileBackgroundContextEventArgs e) =>
        ShowDetailsBackgroundContextMenu(PrimaryDetailsFileList, PaneId.Primary, e);

    private void OnSecondaryDetailsBackgroundContextRequested(object? sender, DetailsFileBackgroundContextEventArgs e) =>
        ShowDetailsBackgroundContextMenu(SecondaryDetailsFileList, PaneId.Secondary, e);

    // Blank-space context menu: the view has already cleared its selection, so the
    // builder produces the background (New / Paste / Refresh) menu for the current folder.
    private void ShowDetailsBackgroundContextMenu(DetailsFileListView list, PaneId pane, DetailsFileBackgroundContextEventArgs e)
    {
        if (_workspace is null)
        {
            return;
        }

        _workspace.ActivatePane(pane);

        var flyout = new MenuFlyout();
        PopulateFileListContextFlyout(flyout, pane);
        if (e.Position is { } position)
        {
            flyout.ShowAt(list, new FlyoutShowOptions { Position = position });
        }
        else
        {
            flyout.ShowAt(e.Anchor);
        }
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : class
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnPrimaryFileListContextOpening(object sender, object e) =>
        PopulateFileListContextFlyout(sender as MenuFlyout, PaneId.Primary);

    private void OnSecondaryFileListContextOpening(object sender, object e) =>
        PopulateFileListContextFlyout(sender as MenuFlyout, PaneId.Secondary);

    private void OnPrimaryMoreMenuOpening(object sender, object e) =>
        PopulatePaneMoreMenu(sender as MenuFlyout, ActiveUiPane);

    private void OnViewOptionsFlyoutOpening(object sender, object e)
    {
        if (_workspace is null)
        {
            return;
        }

        var pane = ActiveUiPane;
        var currentView = _workspace.ViewFor(pane);
        var currentIconSize = _workspace.IconSizeFor(pane);

        _syncingViewOptionsFlyout = true;
        try
        {
            ViewApplyBothButton.Visibility = _workspace.DualPaneEnabled ? Visibility.Visible : Visibility.Collapsed;
            SelectViewStyle(currentView);

            // The slider steps through the icon-size options rather than raw pixel sizes.
            var options = UiSettings.IconSizeOptions;
            ViewIconSizeSlider.Minimum = 0;
            ViewIconSizeSlider.Maximum = Math.Max(0, options.Count - 1);
            ViewIconSizeSlider.SmallChange = 1;
            ViewIconSizeSlider.LargeChange = 1;
            ViewIconSizeSlider.StepFrequency = 1;
            ViewIconSizeSlider.TickFrequency = 1;
            ViewIconSizeSlider.Value = IconSizeOptionIndex(currentIconSize);
            if (options.Count > 0)
            {
                PrimaryToolbarPanel.ViewIconSizeMin.Text = options[0].Label;
                PrimaryToolbarPanel.ViewIconSizeMax.Text = options[^1].Label;
            }

            UpdateViewIconSizeValueText(currentIconSize);

            var hasFolderPath = !string.IsNullOrWhiteSpace(_workspace.Pane(pane).Path);
            PrimaryToolbarPanel.ViewRememberFolder.IsEnabled = hasFolderPath;
            PrimaryToolbarPanel.ViewRememberDescendants.IsEnabled = hasFolderPath;
            if (!hasFolderPath)
            {
                PrimaryToolbarPanel.ViewRememberScope.SelectedIndex = 0;
            }

            UpdateFolderViewRuleStatusText();
        }
        finally
        {
            _syncingViewOptionsFlyout = false;
        }
    }

    /// <summary>Index of the icon-size option nearest to a pixel size.</summary>
    private static int IconSizeOptionIndex(int iconSize)
    {
        var options = UiSettings.IconSizeOptions;
        var best = 0;
        for (var index = 1; index < options.Count; index++)
        {
            if (Math.Abs(options[index].Size - iconSize) < Math.Abs(options[best].Size - iconSize))
            {
                best = index;
            }
        }

        return best;
    }

    private void SelectViewStyle(string currentView)
    {
        for (var index = 0; index < ViewStyleRadioButtons.Items.Count; index++)
        {
            if (ViewStyleRadioButtons.Items[index] is RadioButton item
                && string.Equals(item.Tag?.ToString(), currentView, StringComparison.Ordinal))
            {
                ViewStyleRadioButtons.SelectedIndex = index;
                return;
            }
        }

        ViewStyleRadioButtons.SelectedIndex = 0;
    }

    private async void OnViewStyleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingViewOptionsFlyout
            || _workspace is null
            || ViewStyleRadioButtons.SelectedItem is not RadioButton item
            || item.Tag is not string view)
        {
            return;
        }

        await RunUiActionAsync("View options", () => ApplyViewOptionAsync($"view:{view}"));
    }

    private async void OnViewApplyBothClicked(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync("View options", () => ApplyViewOptionAsync("pane:apply-view-to-both"));
    }

    /// <summary>"Remember this view for" + Remember in View options: save the current view for the chosen scope.</summary>
    private async void OnViewRememberRequested(object? sender, FolderViewScope scope)
    {
        await RunUiActionAsync("Folder defaults", () => SaveFolderViewSettingsFromFlyoutAsync(scope));
    }

    private async Task SaveFolderViewSettingsFromFlyoutAsync(FolderViewScope scope)
    {
        if (_workspace is null)
        {
            return;
        }

        await SaveViewIconSizeNowAsync();
        var rule = await _workspace.SaveFolderViewSettingsAsync(scope, ActiveUiPane);
        UpdateFolderViewRuleStatusText(rule);
        ApplyPreviewVisibility();
        ApplyColumnWidths();
        ApplyFileListViewPresentation();
        SetStatusText($"Saved view defaults for {rule.ScopeLabel}.");
    }

    private void UpdateFolderViewRuleStatusText(FolderViewRule? rule = null)
    {
        if (_workspace is null)
        {
            ViewFolderRuleStatusText.Text = "";
            return;
        }

        rule ??= _workspace.EffectiveFolderViewRuleFor(ActiveUiPane);
        ViewFolderRuleStatusText.Text = rule is null
            ? "Current folder uses global settings."
            : $"Current folder uses {rule.ScopeLabel} defaults.";
    }

    private void OnViewIconSizeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var options = UiSettings.IconSizeOptions;
        if (options.Count == 0)
        {
            return;
        }

        var index = Math.Clamp((int)Math.Round(e.NewValue), 0, options.Count - 1);
        if (sender is Slider slider && Math.Abs(slider.Value - index) > 0.01)
        {
            var wasSyncing = _syncingViewOptionsFlyout;
            _syncingViewOptionsFlyout = true;
            slider.Value = index;
            _syncingViewOptionsFlyout = wasSyncing;
        }

        var iconSize = UiSettings.NormalizeIconSize(options[index].Size);
        UpdateViewIconSizeValueText(iconSize);
        if (_syncingViewOptionsFlyout || _workspace is null)
        {
            return;
        }

        _workspace.SetFileListIconSize(ActiveUiPane, iconSize);
        QueueViewIconSizeSave();
    }

    private void UpdateViewIconSizeValueText(int iconSize)
    {
        var options = UiSettings.IconSizeOptions;
        if (options.Count == 0)
        {
            ViewIconSizeValueText.Text = $"{iconSize} px";
            return;
        }

        var option = options[IconSizeOptionIndex(iconSize)];
        ViewIconSizeValueText.Text = $"{option.Label} ({option.Size} px)";
    }

    private void QueueViewIconSizeSave()
    {
        var token = Interlocked.Increment(ref _viewIconSizeSaveToken);
        _ = SaveViewIconSizeAsync(token, delay: true);
    }

    private Task SaveViewIconSizeNowAsync()
    {
        var token = Interlocked.Increment(ref _viewIconSizeSaveToken);
        return SaveViewIconSizeAsync(token, delay: false);
    }

    private async Task SaveViewIconSizeAsync(int token, bool delay)
    {
        if (delay)
        {
            await Task.Delay(350);
        }

        if (token != Volatile.Read(ref _viewIconSizeSaveToken))
        {
            return;
        }

        await _viewIconSizeSaveGate.WaitAsync();
        try
        {
            if (token != Volatile.Read(ref _viewIconSizeSaveToken) || _workspace is null)
            {
                return;
            }

            await _workspace.SaveWorkspaceLayoutAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Icon size", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _viewIconSizeSaveGate.Release();
        }
    }

    private async Task ApplyViewOptionAsync(string tag)
    {
        if (_workspace is null)
        {
            return;
        }

        if (tag.StartsWith("view:", StringComparison.Ordinal))
        {
            _workspace.SetFileListView(ActiveUiPane, tag["view:".Length..]);
            await _workspace.SaveWorkspaceLayoutAsync();
        }
        else if (tag.StartsWith("icon:", StringComparison.Ordinal)
            && int.TryParse(tag["icon:".Length..], out var iconSize))
        {
            _workspace.SetFileListIconSize(ActiveUiPane, iconSize);
            await _workspace.SaveWorkspaceLayoutAsync();
        }
        else if (tag == "pane:apply-view-to-both")
        {
            _workspace.ApplyViewOptionsToBothPanes(ActiveUiPane);
            await _workspace.SaveWorkspaceLayoutAsync();
        }
        else if (tag == "pane:dual")
        {
            await ToggleDualPaneFromUiAsync();
            await _workspace.SaveWorkspaceLayoutAsync();
        }

        ApplyFileListViewPresentation();
    }

    private void PopulateFileListContextFlyout(MenuFlyout? flyout, PaneId pane)
    {
        if (flyout is null || _workspace is null)
        {
            return;
        }

        var targetPane = ActivatePaneForMenu(pane);
        var selected = SelectedRowsForPane(targetPane);
        PopulateContextItems(flyout, targetPane, BuildContextMenuRequest(selected));
    }

    private void PopulateContextItems(MenuFlyout flyout, PaneId targetPane, ContextMenuRequest request)
    {
        PopulateMenuFlyout(flyout, ContextMenuBuilder.Build(request, _workspace?.Settings.CommandSurface));
        if (request.SelectionCount == 0 || request.InRecycleBin)
        {
            AppendColumnsMenu(flyout, targetPane);
        }
    }

    private async void PopulatePaneMoreMenu(MenuFlyout? flyout, PaneId pane)
    {
        if (flyout is null || _workspace is null)
        {
            return;
        }

        var targetPane = ActivatePaneForMenu(pane);
        var selected = SelectedRowsForPane(targetPane);
        var overflow = _primaryToolbarOverflow;

        PopulateMenuFlyout(flyout, ContextMenuBuilder.BuildPaneMoreMenu(BuildContextMenuRequest(selected, overflow)));
        if (overflow.Contains(ToolbarOverflowPlanner.Profiles))
        {
            await RunUiActionAsync("Profile", () => ProfilePresenter.AppendWorkspaceProfileOverflowMenuAsync(flyout),
                message => ShowMessage("Profile", message, InfoBarSeverity.Warning));
        }
    }

    private PaneId ActivatePaneForMenu(PaneId pane)
    {
        var targetPane = _workspace?.Normalize(pane) ?? PaneId.Primary;
        _workspace?.ActivatePane(targetPane);
        return targetPane;
    }

    private IReadOnlyList<FileRow> SelectedRowsForPane(PaneId pane)
    {
        if (_rangeLoads.ContainsKey(pane)) return [];
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            return details.SelectedRows;
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        return list.SelectedItems.OfType<FileRow>().Where(row => !row.IsPending).ToArray();
    }

    private FileRow? SelectedRowForPane(PaneId pane)
    {
        if (_rangeLoads.ContainsKey(pane)) return null;
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            return details.SelectedRow;
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        // The last item added to the selection is the one the user acted on, as in Details.
        var selected = list.SelectedItems.OfType<FileRow>().LastOrDefault() ?? list.SelectedItem as FileRow;
        return selected is { IsPending: false } ? selected : null;
    }

    /// <summary>
    /// The request menus and <c>when</c> expressions are built from. Its plugin facts come from the decorations the active
    /// pane already has; building it never asks a provider. <paramref name="forWhenOnly"/> skips the shell queries
    /// (the Windows clipboard and Open with) that no <c>when</c> expression reads, for the toolbar's evaluation.
    /// </summary>
    /// <summary>
    /// Why Paste as <paramref name="kind"/> fits none of SumaFile's own copied items here, or null. Items copied in
    /// another program are known only when pasted: they are checked then.
    /// </summary>
    private string? PasteAsReason(string kind, IReadOnlyList<FileRow> selected, bool forWhenOnly)
    {
        if (forWhenOnly || _workspace is not { Clipboard: { HasItems: true } clipboard } workspace)
        {
            return null;
        }

        var destination = selected.Count == 1 && selected[0].IsDir ? selected[0].Path : workspace.Active.Path;
        return LinkPaste.MenuReason(
            kind,
            clipboard.Operation,
            clipboard.SourcePaths,
            clipboard.SourceIsFolder,
            destination,
            workspace.DrivesController.FindDriveForPath);
    }

    private ContextMenuRequest BuildContextMenuRequest(
        IReadOnlyList<FileRow> selected,
        IReadOnlyCollection<string>? overflowedToolbarIds = null,
        bool forWhenOnly = false, bool classicMenu = false)
    {
        var selectedFile = selected.Count == 1 && !selected[0].IsDir ? selected[0] : null;
        var otherPanePath = _workspace?.OtherPanePath();
        var decorations = _workspace?.Active.Decorations ?? PaneDecorations.Empty;
        // Classic Paste as targets the open folder. Only the context menu
        // can redirect link creation to the directory under the pointer.
        IReadOnlyList<FileRow> pasteTarget = classicMenu ? [] : selected;
        return new ContextMenuRequest
        {
            SelectionCount = selected.Count,
            InCollection = _workspace is not null && ActiveCollection(_workspace.ActivePane) != Guid.Empty,
            HasClipboard = _workspace?.Clipboard.HasItems == true || (!forWhenOnly && HasWindowsFileClipboardContent()),
            DualPaneEnabled = _workspace?.DualPaneEnabled == true,
            PanesLinked = _workspace?.PanesLinked == true,
            WindowsMenuAvailable = _workspace is { } workspace && !forWhenOnly &&
                ShellMenuRequest.Supported(workspace.Active.Path, selected.Select(r => r.Path)),
            MenuPane = _workspace?.ActivePane ?? PaneId.Primary,
            OtherPaneHasPath = otherPanePath is not null,
            OtherPaneHasSelectedFile = !forWhenOnly && selectedFile is not null && _workspace?.DualPaneEnabled == true
                && SelectedRowsForPane(_workspace.ActivePane == PaneId.Primary ? PaneId.Secondary : PaneId.Primary) is [{ IsDir: false }],
            OtherPanePath = otherPanePath,
            ConnectionName = _workspace?.DualPaneEnabled == false ? ActiveProvider?.Session.Name : null,
            Workflows = _workflows,
            SelectedIsDirectory = selected.Count == 1 && selected[0].IsDir,
            SelectedDirectoryPath = selected.Count == 1 && selected[0].IsDir ? selected[0].Path : null,
            HasFolderSelection = selected.Any(row => row.IsDir),
            FolderSelectionCount = selected.Count(row => row.IsDir),
            AllSelectedAreFiles = selected.Count > 0 && selected.All(row => !row.IsDir),
            SelectionInsideArchive = classicMenu
                ? ActiveProvider is null && _workspace is { } current &&
                    ArchivePaths.IsArchiveMenuPath(current.Active.Path, current.Active.PathIsNetwork)
                : selected.Count > 1 && selected.All(row => row.IsDir) && ArchivePaths.IsInsideArchivePath(selected[0].Path),
            // Search results can hold items of different folders.
            SelectionInSeveralFolders = selected
                .Select(row => PathRules.GetParentPath(row.Path) ?? "")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Skip(1)
                .Any(),
            SelectedIsArchive = selected.Count == 1 && !selected[0].IsDir && ArchivePaths.IsArchiveFile(selected[0].Path),
            ArchiveExtractFolderName = selected.Count == 1 ? ArchivePaths.ExtractFolderName(selected[0].Name) : null,
            SelectedExtension = selectedFile?.Extension,
            OpenWithApplications = selectedFile is null || forWhenOnly || classicMenu ? [] : OpenWithApplicationsForPath(selectedFile.Path),
            OverflowedToolbarIds = overflowedToolbarIds ?? [],
            ToolbarActionOrder = CurrentPrimaryToolbarActionOrder(),
            ToolbarDisplayMode = (_workspace?.Settings.CommandSurface ?? CommandSurfaceLayout.CreateDefault()).ToolbarDisplayMode,
            InRecycleBin = PathRules.IsRecycleBinPath(_workspace?.Active.Path),
            SelectedLinkKind = selected.Count == 1 ? selected[0].LinkKind : null,
            SelectedLinkState = selected.Count == 1 ? selected[0].LinkState : null,
            ClipboardIsCopy = _workspace?.Clipboard is not { HasItems: true } own || own.Operation == ClipboardOperation.Copy,
            PasteAsHardLinkReason = PasteAsReason("hard", pasteTarget, forWhenOnly),
            PasteAsSymbolicLinkReason = PasteAsReason("symbolic", pasteTarget, forWhenOnly),
            PasteAsJunctionReason = PasteAsReason("junction", pasteTarget, forWhenOnly),
            PluginMenus = _pluginMenus,
            FolderFlags = decorations.FolderFlags,
            SelectionDecorationPlugins = decorations.PluginsFor(selected.Select(row => row.Path)),
        };
    }

    private void PopulateMenuFlyout(MenuFlyout flyout, IReadOnlyList<ContextMenuEntry> entries)
    {
        flyout.Items.Clear();
        foreach (var entry in entries)
        {
            flyout.Items.Add(CreateMenuEntry(entry));
        }
    }

    private MenuFlyoutItemBase CreateMenuEntry(ContextMenuEntry entry)
    {
        if (entry.Kind == ContextMenuKind.Divider)
        {
            return new MenuFlyoutSeparator();
        }

        if (entry.Children.Count > 0)
        {
            var sub = new MenuFlyoutSubItem { Text = entry.Label, Tag = entry, Name = entry.Id, IsEnabled = !entry.Disabled };
            if (!string.IsNullOrWhiteSpace(entry.IconGlyph))
            {
                sub.Icon = CreateMenuIcon(entry.IconGlyph);
            }

            foreach (var child in entry.Children)
            {
                sub.Items.Add(CreateMenuEntry(child));
            }

            return sub;
        }

        var item = new MenuFlyoutItem
        {
            Text = entry.Label,
            Tag = entry,
            Name = entry.Id,
            KeyboardAcceleratorTextOverride = ShortcutLabelFor(entry.Id) ?? entry.Shortcut ?? "",
            IsEnabled = !entry.Disabled,
        };
        if (!string.IsNullOrWhiteSpace(entry.IconGlyph))
        {
            item.Icon = CreateMenuIcon(entry.IconGlyph);
        }

        if (entry.UnavailableReason is { } reason)
        {
            // WinUI shows no tooltip on a disabled item: it stays enabled but dimmed, hovering explains why, and a
            // click says it in the status bar, as the toolbar does.
            item.Opacity = 0.45;
            ToolTipService.SetToolTip(item, reason);
            item.Click += (_, _) => SetStatusText(reason);
            return item;
        }

        item.Click += OnContextMenuItemClick;
        return item;
    }

    internal static FontIcon CreateMenuIcon(string glyph)
    {
        return new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 16,
            Glyph = glyph,
        };
    }

    private async void OnContextMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item)
        {
            return;
        }

        var entry = item.Tag as ContextMenuEntry;
        var id = entry?.Id ?? item.Tag as string;
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        await RunUiActionAsync("Context menu", () => RunContextCommandAsync(id, entry?.CommandParameter));
    }

    /// <summary>The kind of link a Paste as menu item makes, or null for any other item.</summary>
    private static string? PasteAsKind(string id) => id switch
    {
        "ctx-paste-as-hard-link" => "hard",
        "ctx-paste-as-symbolic-link" => "symbolic",
        "ctx-paste-as-junction" => "junction",
        _ => null,
    };

    private async Task RunContextCommandAsync(string id, string? commandParameter = null)
    {
        if (_engineRoute is not null)
        {
            // A target from another surface must never override the displayed folder.
            await RunEngineCommandAsync(commandParameter is null ? CommandAliasCatalog.Normalize(id) : "");
            return;
        }
        if (id == "ctx-paste-as-file" && !string.IsNullOrWhiteSpace(commandParameter))
        {
            await PasteAsFileAsync(commandParameter);
            return;
        }

        if (id == "ctx-paste" && !string.IsNullOrWhiteSpace(commandParameter))
        {
            await PasteFromClipboard(commandParameter);
            return;
        }

        if (PasteAsKind(id) is { } linkKind && !string.IsNullOrWhiteSpace(commandParameter))
        {
            await PasteAsLinksFromClipboard(linkKind, commandParameter);
            return;
        }

        if (id.StartsWith("view:", StringComparison.Ordinal)
            || id.StartsWith("icon:", StringComparison.Ordinal)
            || id == "pane:dual")
        {
            await ApplyViewOptionAsync(id);
            return;
        }

        if (id.StartsWith("ctx-open-with-app-", StringComparison.Ordinal))
        {
            await OpenSelectedWithApplicationAsync(commandParameter);
            return;
        }

        if (id.StartsWith("profile:", StringComparison.Ordinal))
        {
            await ProfilePresenter.RunWorkspaceProfileMenuActionAsync(id);
            return;
        }

        // A link has no new-item template: it is made by its own dialog.
        if (id == "new:link")
        {
            await PromptAndCreateLink();
            return;
        }

        if (id.StartsWith("new:", StringComparison.Ordinal))
        {
            await RunNewItemCommandAsync(id, ActiveUiPane);
            return;
        }

        if (_workspace is not null && await AppCommands.TryExecuteAsync(id)) return;

        switch (id)
        {
            case "ctx-open":
                await OpenSelectedFile(_workspace?.ActivePane ?? PaneId.Primary);
                break;
            case "ctx-open-with":
            case "ctx-open-with-choose":
                await OpenSelectedWithAsync();
                break;
            case "ctx-compare":
                await CompareSelectedFilesAsync();
                break;
            case "ctx-view-archive":
                await ViewSelectedArchiveAsync();
                break;
            case "ctx-pack":
                await PromptPackIntoFolderAsync();
                break;
            case "ctx-unpack":
                await UnpackSelectedFoldersAsync();
                break;
            case "ctx-extract":
            case "ctx-extract-folder":
            case "ctx-extract-to":
                await ExtractSelectedArchiveAsync(id);
                break;
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e) =>
        _ = RunUiActionAsync("Keyboard", () => HandleRootPreviewKeyAsync(e));

    private async Task HandleRootPreviewKeyAsync(KeyRoutedEventArgs e)
    {
        if (_engineRoute is not null)
        {
            await HandleEngineKeyAsync(e);
            return;
        }
        if (_workspace is null || DialogHost.IsDialogOpen)
        {
            return;
        }

        // Escape from a menu belongs to that popup. It must not clear the
        // selection, filter or search which the user expects to return to.
        if (FocusManager.GetFocusedElement(Content.XamlRoot) is MenuFlyoutItemBase or MenuFlyoutPresenter) return;

        // Escape belongs to the topmost surface. Do not change the selection or search beneath it.
        if (_commandPaletteOpen || HomeOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                if (_commandPaletteOpen) CloseCommandPalette();
                else CloseHome();
            }
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (IsInlineRenameActive)
            {
                e.Handled = true;
                CancelInlineRename();
                return;
            }

            if (IsEditingPath)
            {
                e.Handled = true;
                EndPathEdit(_editingSecondaryPath ? PaneId.Secondary : PaneId.Primary, reset: true);
                return;
            }

            if (_workspace.StopOpeningFolder(ActiveUiPane))
            {
                e.Handled = true;
                return;
            }

            if (_search?.IsActive == true)
            {
                e.Handled = true;
                await RunUiActionAsync("Cancel search", async () =>
                {
                    await CancelActiveSearchAsync();
                    ClearSearchState();
                    SetOmnibarMode(OmnibarMode.Navigate, focus: false);
                    SyncFromWorkspace();
                });
                return;
            }

            if (!string.IsNullOrEmpty(_workspace.FilterQueryFor(ActiveUiPane)))
            {
                e.Handled = true;
                // Switch first so the filter text is not carried over into Path mode.
                SetOmnibarMode(OmnibarMode.Navigate, focus: false);
                _workspace.SetFilterQuery(ActiveUiPane, "");
                SyncOmnibarFromWorkspace(force: true);
                return;
            }

            if (ActiveSelectedRows.Count > 0)
            {
                e.Handled = true;
                ClearSelectionForPane(_workspace.ActivePane);
                _workspace.SelectPath(null);
            }

            return;
        }

        if (IsEditingPath || IsTextInputFocused())
        {
            return;
        }

        // ListView can handle its built-in Ctrl+A before the window accelerator gets it.
        // A remapped Select all is guarded in SelectAllActiveFileList as well.
        if (e.Key == VirtualKey.A && IsKeyDown(VirtualKey.Control) && !IsKeyDown(VirtualKey.Shift)
            && !IsKeyDown(VirtualKey.Menu) && IsFileListFocused()
            && KeyboardShortcutMap.EffectiveShortcuts(_workspace.Settings.ShortcutOverrides)
                .Any(binding => binding.Id == "selection.all" && binding.Shortcuts.Contains("Ctrl+A"))
            && BlockIncompleteSelectAll())
        {
            e.Handled = true;
            return;
        }

        // Pane switching, backspace navigation, and Quick Look are routed through
        // ApplyKeyboardShortcuts so user remaps take effect consistently.
    }

    private bool IsTextInputFocused()
    {
        return FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or PasswordBox or RichEditBox;
    }

}
