namespace SimpleFile.Core;

internal sealed record ClassicMenu(string Title, IReadOnlyList<ClassicMenuGroup> Groups);
internal sealed record ClassicMenuGroup(string Title, IReadOnlyList<ClassicMenuItem> Items);

// Dispatch includes a plugin command that shows a panel. Only a pinned panel button toggles it.
internal enum ClassicMenuAction { Dispatch, TogglePanel }

internal sealed record ClassicMenuItem(
    string Id, string Label, string? Shortcut, bool Enabled,
    ClassicMenuAction Action = ClassicMenuAction.Dispatch, bool IsChecked = false, bool IsPinned = false);

// The session instance distinguishes two connections with the same display name and path.
internal sealed record ClassicMenuProvider(string PluginId, int Epoch, object Session, string Path);

/// <summary>Capture once when opening a menu, before the workspace or selection can change.</summary>
internal sealed class ClassicMenuTarget(
    ExplorerPane active, IEnumerable<string> selection, ExplorerPane? other = null,
    IEnumerable<string>? otherSelection = null, ClassicMenuProvider? provider = null)
{
    private sealed record Pane(PaneId Id, string? Tab, string Path, string Listing, int Version)
    {
        internal static Pane Capture(ExplorerPane pane) =>
            new(pane.Id, pane.ActiveTabId, pane.Path, pane.ListingViewId, pane.ContentVersion);
    }

    private readonly Pane _active = Pane.Capture(active);
    private readonly Pane? _other = other is null ? null : Pane.Capture(other);
    private readonly string[] _selection = [.. selection];
    private readonly string[] _otherSelection = [.. otherSelection ?? []];
    private readonly ClassicMenuProvider? _provider = provider;

    internal bool Matches(ClassicMenuTarget current) =>
        _active == current._active && _other == current._other
        && _selection.SequenceEqual(current._selection, StringComparer.Ordinal)
        && _otherSelection.SequenceEqual(current._otherSelection, StringComparer.Ordinal)
        && ReferenceEquals(_provider?.Session, current._provider?.Session)
        && _provider?.PluginId == current._provider?.PluginId
        && _provider?.Epoch == current._provider?.Epoch && _provider?.Path == current._provider?.Path;
}

/// <summary>
/// Compare against the freshly projected placement at click time. A missing or disabled action,
/// retired plugin or changed target must not be dispatched against whatever is now active.
/// </summary>
internal sealed record ClassicMenuInvocation(ClassicMenuItem Item, ClassicMenuTarget Target, int? PluginEpoch = null)
{
    internal bool CanDispatch(ClassicMenuInvocation? current) =>
        current is not null && Item.Enabled && Item == current.Item && Target.Matches(current.Target)
        && (!CommandSurfaceLayout.IsPluginItemId(Item.Id) || PluginEpoch is not null && PluginEpoch == current.PluginEpoch);
}

internal sealed record ClassicMenuPins(
    CommandSurfaceLayout Layout,
    IReadOnlyList<ToolbarAction> Actions,
    IReadOnlyList<PluginPanel> Panels,
    Predicate<string> IsPanelShown);

/// <summary>
/// Placement only. Use the same effective command snapshot as the palette, including active workflow
/// shortcuts and presets. The window must revalidate the target and availability again on invocation.
/// No menu build edits the saved toolbar, right-click menus, plugin offers or shortcut overrides.
/// </summary>
internal static class ClassicMenuCatalog
{
    internal static IReadOnlyList<ClassicMenu> Build(
        IEnumerable<AppCommand> palette, ContextMenuRequest scope, Func<string, ClassicMenuAction, bool> canRun,
        ClassicMenuPins? pins = null)
    {
        var commands = palette.DistinctBy(command => command.Id).ToDictionary(command => command.Id);
        var other = CrossPaneTransferFormatter.OtherPaneFor(scope.MenuPane);
        var dual = scope.DualPaneEnabled && scope.OtherPaneHasPath;
        var upload = !scope.DualPaneEnabled && !string.IsNullOrWhiteSpace(scope.ConnectionName);
        var selection = scope.SelectionCount > 0 && !scope.InRecycleBin;

        ClassicMenuItem Place(AppCommand command)
        {
            var label = command.Id switch
            {
                "copy-to-pane" when upload => "Upload to server",
                "copy-to-pane" when dual => CrossPaneTransferFormatter.CommandLabel("Copy", other),
                "move-to-pane" when dual => CrossPaneTransferFormatter.CommandLabel("Move", other),
                "compare-to-pane" when dual => CrossPaneTransferFormatter.CompareLabel(other),
                _ => command.Label,
            };
            var available = command.Id switch
            {
                "copy-to-pane" => selection && (dual || upload),
                "move-to-pane" or "compare-to-pane" => selection && dual,
                "close-left-pane" or "close-right-pane" or "switch-pane" => scope.DualPaneEnabled,
                "windows-menu" => scope.WindowsMenuAvailable && !scope.InRecycleBin,
                "restore-selected" => scope.InRecycleBin && scope.SelectionCount > 0,
                "bookmark-selected-folder" => selection && scope.SelectionCount == 1 && scope.SelectedIsDirectory,
                _ => true,
            };
            // A plugin manifest hint does not install a keyboard accelerator.
            var shortcut = CommandSurfaceLayout.IsPluginItemId(command.Id) ? null : command.Shortcut;
            return new(command.Id, label, shortcut, available && canRun(command.Id, ClassicMenuAction.Dispatch));
        }

        // These two existing handlers have no palette command. Keep the right pane and selected
        // folder distinct from toggling dual pane and bookmarking the current folder.
        commands.Add("close-right-pane", new("close-right-pane", "Close right pane", "View"));
        commands.Add("bookmark-selected-folder", new("bookmark-selected-folder", "Bookmark selected folder", "Organize"));

        ClassicMenuGroup Group(string title, params string[] ids) =>
            new(title, [.. ids.Select(id => Place(commands[id]))]);

        ClassicMenuGroup Presets(string title, string prefix) =>
            new(title, [.. commands.Values.Where(command => command.Id.StartsWith(prefix, StringComparison.Ordinal))
                .Select(Place)]);

        static ClassicMenu Menu(string title, params ClassicMenuGroup[] groups) =>
            new(title, [.. groups.Where(group => group.Items.Count > 0)]);

        // Back, Forward, Up and Focus path stay on the navigation surface.
        return
        [
            Menu("File",
                Group("New", "new-window", "new-folder", "new-file", "new-shortcut", "create-link", "shortcut-for-selected"),
                Group("Open", "open-selected-tab", "open-other-pane", "go-to-link-target"),
                Group("Archive", "create-archive", "view-archive"),
                Group("Delete", "delete", "delete-permanent", "go-recycle-bin", "restore-selected", "empty-recycle-bin"),
                Group("Properties", "properties", "folder-properties")),
            Menu("Edit",
                Group("History", "undo", "redo"),
                Group("Clipboard", "cut", "copy", "paste", "copy-path", "clipboard-history"),
                Group("Paste as", "paste-as-file", "paste-as-hard-link", "paste-as-symbolic-link", "paste-as-junction"),
                Group("Selection", "select-by-rule", "invert-selection"),
                Presets("Selection rules", SelectionPreset.CommandPrefix),
                Group("Preferences", "settings")),
            Menu("View",
                Group("Navigation", "go-home", "home-dashboard", "refresh", "find-tab", "reopen-closed-tab"),
                Group("Layout", "view-details", "view-list", "view-tiles", "view-content", "display-rules", "flat-view", "toggle-hidden"),
                Group("Icon size", "icon-size-small", "icon-size-medium", "icon-size-large", "icon-size-extra-large", "icon-size-huge"),
                Group("Panes", "dual-pane", "switch-pane", "link-panes", "close-left-pane", "close-right-pane",
                    "toggle-side-menu", "toggle-folder-tree", "preview"),
                Group("Resize", "sidebar-wider", "sidebar-narrower", "preview-wider", "preview-narrower",
                    "pane-divider-left", "pane-divider-right", "panel-larger", "panel-smaller"),
                Group("Profiles", "profile-standard", "profile-developer", "profile-photos", "profile-transfer",
                    "profile-minimal", "profile-import", "profile-manage", "profile-save"),
                Group("Toolbar", "customize-toolbar", "toggle-toolbar-labels")),
            Menu("Transfer",
                Group("Destination", "transfer-to", "copy-to-pane", "move-to-pane", "compare-to-pane", "sync-folders"),
                Group("Status", "transfers", "background-transfers", "unfinished-transfers", "operation-history")),
            Menu("Organize",
                Group("Files", "rename", "advanced-rename", "edit-metadata"),
                Group("Labels", "rate-files", "color-label", "find-annotations", "manage-labels", "clear-tag-filter"),
                Group("Collections", "file-collections", "collect-selection", "collect-results", "remove-from-collection"),
                Group("Places", "bookmark-folder", "bookmark-selected-folder", "save-smart-folder", "clear-recent-history")),
            Menu("Tools",
                Group("Search", "search", "filter", "find-files", "search-everywhere"),
                Presets("Folder filters", FolderFilterPreset.CommandPrefix),
                Group("Inspection", "quick-look", "view-file", "compare-files", "folder-metrics", "checksums"),
                Group("Storage", "file-parts", "export-file-list", "space-map", "disk-cleanup", "duplicate-checker"),
                Group("Commands", "terminal", "windows-menu", "command-palette", "workflows", "memory-performance"),
                Presets("Workflows", Workflow.CommandPrefix)),
            Menu("Plugins",
                Group("Manage", "plugin-marketplace"),
                new("Pinned", PinnedActions(pins, commands, scope, canRun)),
                new("Commands", [.. commands.Values.Where(command => CommandSurfaceLayout.IsPluginItemId(command.Id)).Select(Place)])),
            Menu("Help",
                Group("Help", "task-guide", "keyboard-help")),
        ];
    }

    private static IReadOnlyList<ClassicMenuItem> PinnedActions(ClassicMenuPins? pins,
        IReadOnlyDictionary<string, AppCommand> commands, ContextMenuRequest scope, Func<string, ClassicMenuAction, bool> canRun)
    {
        if (pins is null) return [];
        var actions = pins.Actions.Where(action => action.PluginId is not null).ToDictionary(action => action.Id);
        var result = new List<ClassicMenuItem>();
        foreach (var item in pins.Layout.PrimaryToolbar.Where(item => item.IsCommand).DistinctBy(item => item.Id))
        {
            if (!actions.TryGetValue(item.Id, out var action) || !CommandSurfaceLayout.IsPluginItemId(item.Id)
                || !commands.ContainsKey(item.Id)) continue;

            var toggle = pins.Panels.Any(panel => panel.CommandId == item.Id);
            var shown = toggle && pins.IsPanelShown(item.Id);
            if (!shown && !PluginMenuWhen.Evaluate(action.When, action.PluginId!, scope)) continue;
            // A visible panel keeps its Hide action when the selection stops matching its toolbar rule.
            var route = toggle ? ClassicMenuAction.TogglePanel : ClassicMenuAction.Dispatch;
            result.Add(new(item.Id, action.Label, null, canRun(item.Id, route), route, shown,
                IsPinned: true));
        }
        return result;
    }
}
