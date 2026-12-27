using SimpleFile.Core;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private CommandDispatcher? _commandDispatcher;
    private CommandDispatcher AppCommands => _commandDispatcher ??= new(
        CreateAppCommandHandlers(), OpenFolderFiltersAsync, id => SelectByRuleAsync(presetCommand: id),
        EditWorkflowsAsync, static id => PluginManager.TryParseHostCommandId(id, out _, out _), RunPluginCommandAsync);

    private Task RunAppCommandAsync(string id) =>
        _workspace is null ? Task.CompletedTask :
        _engineRoute is not null ? RunEngineCommandAsync(id) : AppCommands.TryExecuteAsync(id);

    private Dictionary<string, Func<Task>> CreateAppCommandHandlers()
    {
        return new Dictionary<string, Func<Task>>(StringComparer.Ordinal)
        {
            ["go-home"] = () => _workspace!.NavigateSpecialAsync("navigateHome"),
            ["go-recycle-bin"] = () => _workspace!.NavigateSpecialAsync("navigateRecycleBin"),
            ["restore-selected"] = RestoreSelectedAsync,
            ["empty-recycle-bin"] = EmptyRecycleBinAsync,
            ["go-back"] = () => RunIfNotEditingPathAsync(() => _workspace!.GoBackAsync()),
            ["go-forward"] = () => RunIfNotEditingPathAsync(() => _workspace!.GoForwardAsync()),
            ["go-up"] = () => RunIfNotEditingPathAsync(() => _workspace!.GoUpAsync()),
            ["focus-path"] = () => RunSyncCommand(() => FocusOmnibar(OmnibarMode.Navigate)),
            ["refresh"] = () => RefreshCurrentViewAsync(),
            ["copy"] = CopyToClipboard,
            ["cut"] = CutToClipboard,
            ["paste"] = () => PasteFromClipboard(),
            ["paste-as-file"] = () => PasteAsFileAsync(),
            ["paste-as-hard-link"] = () => PasteAsLinksFromClipboard("hard"),
            ["paste-as-symbolic-link"] = () => PasteAsLinksFromClipboard("symbolic"),
            ["paste-as-junction"] = () => PasteAsLinksFromClipboard("junction"),
            ["copy-path"] = () => RunSyncCommand(CopySelectedPathsToClipboard),
            ["clipboard-history"] = ShowClipboardHistoryAsync,
            ["operation-history"] = ShowOperationHistoryAsync,
            ["transfers"] = () => RunSyncCommand(() => ShowTransferProgressWindow()),
            ["background-transfers"] = () => BackgroundActivation.SwitchAsync(this, _workspace!, CreateHandoff(HandoffTarget.BackgroundTransfers)),
            ["clear-recent-history"] = () => ClearRecentHistoryAsync(),
            ["undo"] = UndoLastAsync,
            ["redo"] = RedoLastAsync,
            ["delete"] = TrashSelected,
            ["delete-permanent"] = DeleteSelected,
            ["rename"] = PromptAndRename,
            ["advanced-rename"] = PromptAdvancedRenameAsync,
            ["new-folder"] = () => CreateNewItem(_workspace!.ActivePane, NewItemTemplate.Folder),
            ["new-file"] = () => CreateNewItem(_workspace!.ActivePane, NewItemTemplate.TextFile),
            ["new-shortcut"] = () => PromptAndCreateShortcut(_workspace!.ActivePane),
            ["create-link"] = PromptAndCreateLink,
            ["shortcut-for-selected"] = PromptAndCreateShortcutForSelection,
            ["create-archive"] = CreateArchiveAsync,
            ["view-archive"] = ViewSelectedArchiveAsync,
            ["terminal"] = OpenTerminalInActivePathAsync,
            ["powershell-admin"] = OpenPowershellAdminAsync,
            ["preview"] = TogglePreviewPaneAsync,
            ["toggle-hidden"] = ToggleHiddenFilesAsync,
            ["toggle-side-menu"] = ToggleSidebarAsync,
            ["toggle-folder-tree"] = ToggleFolderTreeAsync,
            ["sidebar-wider"] = () => ResizeSidebarAsync(1),
            ["sidebar-narrower"] = () => ResizeSidebarAsync(-1),
            ["preview-wider"] = () => ResizePreviewAsync(1),
            ["preview-narrower"] = () => ResizePreviewAsync(-1),
            ["pane-divider-left"] = () => MovePaneDividerAsync(-1),
            ["pane-divider-right"] = () => MovePaneDividerAsync(1),
            ["panel-larger"] = () => ResizeDockedPanelAsync(1),
            ["panel-smaller"] = () => ResizeDockedPanelAsync(-1),
            ["dual-pane"] = ToggleDualPaneFromUiAsync,
            ["switch-pane"] = SwitchPaneFromCommandAsync,
            ["close-left-pane"] = () => CloseFilePaneFromUiAsync(PaneId.Primary),
            ["close-right-pane"] = () => CloseFilePaneFromUiAsync(PaneId.Secondary),
            ["copy-to-pane"] = () => CopyOrMoveToOtherPaneAsync(move: false),
            ["move-to-pane"] = () => CopyOrMoveToOtherPaneAsync(move: true),
            ["compare-to-pane"] = CompareWithOtherPaneAsync,
            ["compare-files"] = CompareSelectedFilesAsync,
            ["transfer-to"] = ChooseDestinationsAsync,
            ["view-file"] = InspectFileAsync,
            ["file-parts"] = ShowFilePartsAsync,
            ["checksums"] = ShowChecksumsAsync,
            ["export-file-list"] = () => ExportFileListAsync(),
            ["edit-metadata"] = EditMetadataAsync,
            ["select-by-rule"] = () => SelectByRuleAsync(),
            ["invert-selection"] = () => SelectByRuleAsync(true),
            ["display-rules"] = () => EditDisplayRulesAsync(_workspace!.ActivePane),
            ["open-selected-tab"] = OpenSelectedInNewTabAsync,
            ["open-other-pane"] = OpenSelectedInOtherPaneAsync,
            ["go-to-link-target"] = GoToLinkTargetOfSelectionAsync,
            ["find-tab"] = FindTabAsync,
            ["reopen-closed-tab"] = () => _workspace!.ReopenClosedTabAsync(),
            ["view-details"] = () => ApplyViewOptionAsync("view:details"),
            ["view-list"] = () => ApplyViewOptionAsync("view:list"),
            ["view-tiles"] = () => ApplyViewOptionAsync("view:tiles"),
            ["view-content"] = () => ApplyViewOptionAsync("view:content"),
            ["icon-size-small"] = () => ApplyViewOptionAsync("icon:16"),
            ["icon-size-medium"] = () => ApplyViewOptionAsync("icon:32"),
            ["icon-size-large"] = () => ApplyViewOptionAsync("icon:48"),
            ["icon-size-extra-large"] = () => ApplyViewOptionAsync("icon:96"),
            ["icon-size-huge"] = () => ApplyViewOptionAsync("icon:256"),
            ["search"] = () => RunSyncCommand(FocusSearchUi),
            ["file-collections"] = () => ManageCollectionsAsync(),
            ["collect-selection"] = () => ManageCollectionsAsync(addSelection: true),
            ["collect-results"] = () => ManageCollectionsAsync(useResults: true),
            ["remove-from-collection"] = RemoveFromCollectionAsync,
            ["flat-view"] = ToggleFlatViewAsync,
            ["filter"] = () => RunSyncCommand(FocusFilterUi),
            ["quick-look"] = ShowQuickLookAsync,
            ["properties"] = ShowPropertiesAsync,
            ["folder-properties"] = ShowCurrentFolderPropertiesAsync,
            ["rate-files"] = EditAnnotationsAsync,
            ["color-label"] = SetColorLabelAsync,
            ["find-annotations"] = FindAnnotationsAsync,
            ["manage-labels"] = ManageLabelsAsync,
            ["save-smart-folder"] = SaveSearchAsSmartFolderAsync,
            ["clear-tag-filter"] = () => RunSyncCommand(ClearTagFilter),
            ["bookmark-folder"] = BookmarkCurrentFolderAsync,
            ["bookmark-selected-folder"] = BookmarkSelectedFolderAsync,
            ["folder-metrics"] = ShowFolderMetricsAsync,
            ["new-window"] = NewWindowAsync,
            ["link-panes"] = TogglePaneLinkAsync,
            ["windows-menu"] = ShowWindowsMenuAsync,
            ["unfinished-transfers"] = ShowSavedTransfersAsync,
            ["home-dashboard"] = ShowHomeAsync,
            ["space-map"] = ShowSpaceMapAsync,
            ["workflows"] = ShowWorkflowsAsync,
            ["plugin-marketplace"] = ShowMarketplaceAsync,
            ["memory-performance"] = ShowMemoryAsync,
            ["sync-folders"] = SyncFoldersAsync,
            ["find-files"] = () => FindFilesAsync(),
            ["search-everywhere"] = SearchEverywhereAsync,
            ["disk-cleanup"] = ShowDiskCleanupAsync,
            ["duplicate-checker"] = ShowDuplicateCheckerAsync,
            ["settings"] = ShowSettingsAsync,
            ["command-palette"] = () => RunSyncCommand(() => OpenCommandPalette()),
            ["profile-import"] = ProfilePresenter.PromptImportWorkspaceProfileAsync,
            ["profile-manage"] = ProfilePresenter.ShowWorkspaceProfileManagerAsync,
            ["profile-save"] = ProfilePresenter.PromptSaveWorkspaceProfileAsync,
            ["profile-standard"] = () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(WorkspaceProfileTemplates.StandardId),
            ["profile-developer"] = () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(WorkspaceProfileTemplates.DeveloperId),
            ["profile-photos"] = () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(WorkspaceProfileTemplates.PhotosId),
            ["profile-transfer"] = () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(WorkspaceProfileTemplates.TransferId),
            ["profile-minimal"] = () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(WorkspaceProfileTemplates.MinimalId),
            ["customize-toolbar"] = () => _settingsHost.ShowSettingsAsync("Toolbar"),
            ["toggle-toolbar-labels"] = ToggleToolbarLabelsAsync,
            ["task-guide"] = () => ShowHelpAsync(shortcuts: false),
            ["keyboard-help"] = ShowKeyboardHelpAsync,
        };
    }

    private Task RunIfNotEditingPathAsync(Func<Task> action)
        => IsEditingPath ? Task.CompletedTask : action();

    private Task RunSyncCommand(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private Task SwitchPaneFromCommandAsync()
    {
        if (_workspace?.DualPaneEnabled == true)
        {
            _workspace.SwitchActivePane();
        }

        return Task.CompletedTask;
    }

    private async Task ToggleToolbarLabelsAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var layout = _workspace.Settings.CommandSurface;
        layout.Normalize();
        layout.ToolbarDisplayMode = layout.ToolbarDisplayMode == ToolbarActionCatalog.IconAndLabelDisplayMode
            ? ToolbarActionCatalog.IconOnlyDisplayMode
            : ToolbarActionCatalog.IconAndLabelDisplayMode;
        layout.Normalize();
        ApplyCommandSurfaceLayout();
        SetStatusText(layout.ToolbarDisplayMode == ToolbarActionCatalog.IconAndLabelDisplayMode
            ? "Toolbar labels shown"
            : "Toolbar labels hidden");
        await _workspace.SaveUiSettingsAsync();
    }
}
