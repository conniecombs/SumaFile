namespace SimpleFile.Core;

internal sealed record ClassicMenu(string Title, IReadOnlyList<ClassicMenuGroup> Groups);

// A null submenu presents the items directly. Both widths use this same single level of grouping.
internal sealed record ClassicMenuGroup(string? Submenu, IReadOnlyList<ClassicMenuItem> Items,
    bool SeparatorBefore = false, string? PluginId = null);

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
    Predicate<string> IsPanelShown,
    Func<string, string?>? PluginName = null);

/// <summary>
/// Placement only. Use the same effective command snapshot as the palette, including active workflow
/// shortcuts and presets. The window must revalidate the target and availability again on invocation.
/// No menu build edits the saved toolbar, right-click menus, plugin offers or shortcut overrides.
/// </summary>
internal static class ClassicMenuCatalog
{
    internal static IReadOnlyList<ClassicMenu> Build(
        IEnumerable<AppCommand> palette, ContextMenuRequest scope, Func<string, ClassicMenuAction, bool> canRun,
        ClassicMenuPins? pins = null, IDictionary<string, List<string>>? shortcuts = null)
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

        // Include the native flyouts and keyboard-only action in the same placement list as
        // palette commands. They keep their original handlers and never enter the palette.
        ClassicMenuItem Entry(string id) => id switch
        {
            "new:empty" => new(id, "Blank file…", null, !scope.InRecycleBin),
            "selection.all" => ClassicMenuChrome.SelectAll(shortcuts),
            "view-options" => new(id, "View options…", null, true),
            "profiles" => new(id, "Workspace profiles…", null, true),
            _ => Place(commands[id]),
        };

        ClassicMenuGroup Section(params string[] ids) => new(null, [.. ids.Select(Entry)], SeparatorBefore: true);

        ClassicMenuGroup Submenu(string title, params string[] ids) => new(title, [.. ids.Select(Entry)]);

        ClassicMenuGroup Presets(string title, string prefix, params string[] ids) =>
            new(title, [.. ids.Select(Entry), .. commands.Values
                .Where(command => command.Id.StartsWith(prefix, StringComparison.Ordinal)).Select(Place)]);

        static ClassicMenu Menu(string title, params ClassicMenuGroup[] groups) =>
            new(title, [.. groups.Where(group => group.Items.Count > 0)]);

        // Back, Forward, Up and Focus path stay on the navigation surface.
        return
        [
            Menu("File",
                Section("new-window", "new-folder"),
                Submenu("New file", "new-file", "new:empty"),
                Submenu("Links and shortcuts", "new-shortcut", "create-link", "shortcut-for-selected", "go-to-link-target"),
                Submenu("Open selection", "open-selected-tab", "open-other-pane") with { SeparatorBefore = true },
                Submenu("Archives", "create-archive", "view-archive"),
                Section("delete", "delete-permanent"),
                Submenu("Recycle Bin", "go-recycle-bin", "restore-selected", "empty-recycle-bin"),
                Section("properties", "folder-properties")),
            Menu("Edit",
                Section("undo", "redo"),
                Section("cut", "copy", "paste", "copy-path", "clipboard-history"),
                Submenu("Paste as", "paste-as-file", "paste-as-hard-link", "paste-as-symbolic-link", "paste-as-junction"),
                Section("selection.all"),
                Presets("Selection", SelectionPreset.CommandPrefix, "select-by-rule", "invert-selection"),
                Section("settings")),
            Menu("View",
                Section("view-options", "refresh"),
                Submenu("Home and tabs", "go-home", "home-dashboard", "find-tab", "reopen-closed-tab"),
                Submenu("Layout", "view-details", "view-list", "view-tiles", "view-content", "display-rules",
                    "flat-view", "toggle-hidden") with { SeparatorBefore = true },
                Submenu("Icon size", "icon-size-small", "icon-size-medium", "icon-size-large", "icon-size-extra-large", "icon-size-huge"),
                Section("dual-pane", "preview"),
                Submenu("Panes", "switch-pane", "link-panes", "close-left-pane", "close-right-pane",
                    "toggle-side-menu", "toggle-folder-tree"),
                Submenu("Resize", "sidebar-wider", "sidebar-narrower", "preview-wider", "preview-narrower",
                    "pane-divider-left", "pane-divider-right", "panel-larger", "panel-smaller"),
                Submenu("Profiles", "profiles", "profile-standard", "profile-developer", "profile-photos", "profile-transfer",
                    "profile-minimal", "profile-import", "profile-manage", "profile-save") with { SeparatorBefore = true },
                Submenu("Toolbar", "customize-toolbar", "toggle-toolbar-labels")),
            Menu("Transfer",
                Section("transfer-to", "copy-to-pane", "move-to-pane", "compare-to-pane", "sync-folders"),
                Section("transfers", "background-transfers", "unfinished-transfers", "operation-history")),
            Menu("Organize",
                Section("rename", "advanced-rename", "edit-metadata"),
                Submenu("Labels and ratings", "rate-files", "color-label", "find-annotations", "manage-labels", "clear-tag-filter")
                    with { SeparatorBefore = true },
                Submenu("Collections", "file-collections", "collect-selection", "collect-results", "remove-from-collection"),
                Section("bookmark-folder", "bookmark-selected-folder", "save-smart-folder", "clear-recent-history")),
            Menu("Tools",
                Submenu("Search", "search", "find-files", "search-everywhere"),
                Presets("Folder filters", FolderFilterPreset.CommandPrefix, "filter"),
                Section("quick-look"),
                Submenu("Inspection", "view-file", "compare-files", "folder-metrics", "checksums"),
                Submenu("Storage", "file-parts", "export-file-list", "space-map", "disk-cleanup", "duplicate-checker"),
                Section("terminal", "windows-menu", "command-palette"),
                Presets("Workflows", Workflow.CommandPrefix, "workflows"),
                Section("memory-performance")),
            Menu("Plugins", [Section("plugin-marketplace"),
                new("Pinned", PinnedActions(pins, commands, scope, canRun)),
                .. PluginGroups(commands.Values, pins?.PluginName, Place)]),
            Menu("Help", Section("task-guide", "keyboard-help")),
        ];
    }

    private static IEnumerable<ClassicMenuGroup> PluginGroups(IEnumerable<AppCommand> commands,
        Func<string, string?>? pluginName, Func<AppCommand, ClassicMenuItem> place)
    {
        // A plugin can contribute to several palette categories, and unrelated plugins can share one.
        // Preserve catalog order within each owner and use its stable ID even if its name changes.
        var owners = commands.GroupBy(command => CommandSurfaceLayout.PluginIdForItem(command.Id).ToString())
            .Where(group => group.Key.Length > 0)
            .Select(group => (Id: group.Key, Name: pluginName?.Invoke(group.Key) ?? group.Key, Commands: group))
            .ToArray();
        var names = owners.CountBy(owner => owner.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        var first = true;
        foreach (var owner in owners)
        {
            var title = names[owner.Name] > 1 || owner.Name.Equals("Pinned", StringComparison.OrdinalIgnoreCase)
                ? $"{owner.Name} ({owner.Id})" : owner.Name;
            yield return new(title, [.. owner.Commands.Select(place)], SeparatorBefore: first, PluginId: owner.Id);
            first = false;
        }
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
