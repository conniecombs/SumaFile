namespace SimpleFile.Core;

public sealed class AppCommand
{
    public AppCommand(string id, string label, string group, string? shortcut = null)
    {
        Id = id;
        Label = label;
        Group = group;
        Shortcut = shortcut;
    }

    public string Id { get; }
    public string Label { get; }
    public string Group { get; }
    public string? Shortcut { get; }
}

/// <summary>
/// Command-palette catalog for the WinUI shell.
/// </summary>
public static class AppCommandCatalog
{
    public static readonly IReadOnlyList<AppCommand> BuiltIn =
    [
        new("go-home", "Go home", "Navigation", "Alt+Home"),
        new("go-recycle-bin", "Go to Recycle Bin", "Navigation"),
        new("restore-selected", "Restore from Recycle Bin", "File"),
        new("empty-recycle-bin", "Empty Recycle Bin", "File"),
        new("go-back", "Go back", "Navigation", "Alt+Left"),
        new("go-forward", "Go forward", "Navigation", "Alt+Right"),
        new("go-up", "Go up", "Navigation", "Alt+Up"),
        new("focus-path", "Focus path bar", "Navigation", "Ctrl+L / Alt+D"),
        new("refresh", "Refresh", "Navigation", "F5"),
        new("copy", "Copy", "Clipboard", "Ctrl+C"),
        new("cut", "Cut", "Clipboard", "Ctrl+X"),
        new("paste", "Paste", "Clipboard", "Ctrl+V"),
        new("paste-as-file", "Paste as file…", "Clipboard", "Ctrl+Alt+V"),
        new("paste-as-hard-link", "Paste as hard link", "Clipboard"),
        new("paste-as-symbolic-link", "Paste as symbolic link", "Clipboard"),
        new("paste-as-junction", "Paste as junction", "Clipboard"),
        new("copy-path", "Copy path", "Clipboard", "Ctrl+Shift+C"),
        new("clipboard-history", "Show clipboard history", "Clipboard", "Ctrl+Shift+V"),
        new("operation-history", "Show operation history", "History"),
        new("transfers", "Show transfers", "History"),
        new("background-transfers", "Background transfers…", "Tools"),
        new("clear-recent-history", "Clear recent history", "History"),
        new("undo", "Undo", "History", "Ctrl+Z"),
        new("redo", "Redo", "History", "Ctrl+Y"),
        new("delete", "Delete", "File", "Delete"),
        new("delete-permanent", "Delete permanently", "File", "Shift+Delete"),
        new("rename", "Rename", "File", "F2"),
        new("advanced-rename", "Advanced rename", "File"),
        new("transfer-to", "Copy or move to", "File", "Ctrl+Alt+D"),
        new("edit-metadata", "Edit dates and attributes", "File"),
        new("new-folder", "New folder", "File", "Ctrl+Shift+N"),
        new("new-file", "New text document", "File"),
        new("new-shortcut", "New shortcut", "File"),
        new("create-link", "Create link...", "File"),
        new("shortcut-for-selected", "Create shortcut to selection", "File"),
        new("create-archive", "Create archive", "Archive"),
        new("view-archive", "Inspect archive contents", "Archive"),
        new("terminal", "Open terminal", "Tools", "Ctrl+`"),
        new("preview", "Show or hide preview pane", "View"),
        new("toggle-hidden", "Show or hide hidden files", "View", "Ctrl+H"),
        new("toggle-side-menu", "Show or hide sidebar", "View"),
        new("toggle-folder-tree", "Show or hide folder tree", "View"),
        // The dividers' resize, for the keyboard: no default keys, so they are run from the command palette or
        // given keys in Settings.
        new("sidebar-wider", "Make the sidebar wider", "View"),
        new("sidebar-narrower", "Make the sidebar narrower", "View"),
        new("preview-wider", "Make the preview pane wider", "View"),
        new("preview-narrower", "Make the preview pane narrower", "View"),
        new("pane-divider-left", "Move the pane divider left", "View"),
        new("pane-divider-right", "Move the pane divider right", "View"),
        new("panel-larger", "Make the docked panel larger", "View"),
        new("panel-smaller", "Make the docked panel smaller", "View"),
        new("dual-pane", "Open or close second pane", "View", "F6"),
        new("switch-pane", "Switch pane", "View", "Tab"),
        new("close-left-pane", "Close left pane", "View"),
        new("copy-to-pane", "Copy to other pane", "View", "Ctrl+Alt+C"),
        new("move-to-pane", "Move to other pane", "View", "Ctrl+Alt+M"),
        new("compare-to-pane", "Compare with other pane…", "View"),
        new("profile-import", "Import workspace profile", "Profiles"),
        new("profile-manage", "Manage workspace profiles", "Profiles"),
        new("profile-save", "Save current workspace profile", "Profiles"),
        new("profile-standard", "Profile: Standard", "Profiles"),
        new("profile-developer", "Profile: Developer", "Profiles"),
        new("profile-photos", "Profile: Photos", "Profiles"),
        new("profile-transfer", "Profile: Transfer", "Profiles"),
        new("profile-minimal", "Profile: Minimal", "Profiles"),
        new("select-by-rule", "Select by rule", "Selection", "Ctrl+Shift+A"),
        new("invert-selection", "Invert selection", "Selection", "Ctrl+I"),
        new("display-rules", "Columns and highlights", "View"),
        new("customize-toolbar", "Customize toolbar", "App"),
        new("toggle-toolbar-labels", "Show or hide toolbar labels", "App"),
        new("view-details", "View: details", "View"),
        new("view-list", "View: list", "View"),
        new("view-tiles", "View: tiles", "View"),
        new("view-content", "View: content", "View"),
        new("icon-size-small", "Icon size: small", "View"),
        new("icon-size-medium", "Icon size: medium", "View"),
        new("icon-size-large", "Icon size: large", "View"),
        new("icon-size-extra-large", "Icon size: extra large", "View"),
        new("icon-size-huge", "Icon size: huge", "View"),
        new("search", "Search this folder", "Search", "Ctrl+F / F3"),
        new("filter", "Filter this folder", "Search"),
        new("file-collections", "File collections", "View"),
        new("collect-selection", "Add selection to collection", "File"),
        new("collect-results", "Save these results as a collection", "View"),
        new("remove-from-collection", "Remove selection from collection", "File"),
        new("flat-view", "Flat view including subfolders", "View"),
        new("quick-look", "Quick Look", "Inspection", "Space"),
        new("open-selected-tab", "Open selection in new tab", "Tabs", "Ctrl+Enter"),
        new("open-other-pane", "Open selection in other pane", "Panes"),
        new("go-to-link-target", "Go to link target", "Navigation"),
        new("reopen-closed-tab", "Reopen closed tab", "Tabs"),
        new("find-tab", "Find open tab", "Tabs", "Ctrl+Alt+T"),
        new("properties", "Show properties", "Inspection", "Alt+Enter"),
        new("folder-properties", "Current folder properties", "Inspection"),
        new("rate-files", "Edit rating and note", "Organization"),
        new("color-label", "Edit labels", "Organization"),
        new("find-annotations", "Find ratings, notes and labels", "Organization"),
        new("manage-labels", "Manage labels", "Organization"),
        new("clear-tag-filter", "Clear label filter", "Organization"),
        new("save-smart-folder", "Save search as smart folder…", "Organization"),
        new("bookmark-folder", "Bookmark current folder", "Organization", "Ctrl+B"),
        new("folder-metrics", "Compare folder metrics", "Tools"),
        new("compare-files", "Compare files side by side", "Tools"),
        new("view-file", "View file as text or hex", "Tools", "Ctrl+Alt+I"),
        new("file-parts", "Split or join files", "Tools"),
        new("checksums", "Create or verify checksums", "Tools"),
        new("export-file-list", "Export file list…", "Tools", "Ctrl+Alt+E"),
        new("new-window", "New window", "Tabs", "Ctrl+N"),
        new("link-panes", "Link or unlink panes", "Panes", "Ctrl+Shift+L"),
        new("windows-menu", "Windows context menu…", "Tools"),
        new("unfinished-transfers", "Unfinished transfers…", "Tools"),
        new("home-dashboard", "Home dashboard", "Navigation", "Ctrl+Alt+H"),
        new("space-map", "Disk space map…", "Tools"),
        new("workflows", "Custom commands and workflows…", "Tools", "Ctrl+Alt+W"),
        new("plugin-marketplace", "Plugin marketplace…", "Tools"),
        new("memory-performance", "Memory and performance…", "Tools"),
        new("sync-folders", "Sync folders…", "Tools"),
        new("find-files", "Find files by name and contents", "Search", "Ctrl+Alt+F"),
        new("search-everywhere", "Search everywhere", "Search", "Ctrl+Shift+F"),
        new("disk-cleanup", "Large files and duplicates", "Tools"),
        new("duplicate-checker", "Duplicate checker", "Tools"),
        new("settings", "Open settings", "App", "Ctrl+,"),
        new("command-palette", "Open command palette", "App", "Ctrl+Shift+P"),
        new("task-guide", "SumaFile Help and task guide", "App"),
        new("keyboard-help", "Show keyboard shortcuts", "App", "F1"),
    ];

    private static volatile IReadOnlyList<AppCommand> _all = BuiltIn;

    /// <summary>Built-in commands followed by the commands enabled plugins contribute.</summary>
    public static IReadOnlyList<AppCommand> All => _all;

    public static event EventHandler? Changed;

    /// <summary>Replaces the plugin-contributed commands; an empty list restores the built-in set.</summary>
    public static void SetPluginCommands(IReadOnlyList<AppCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _all = commands.Count == 0 ? BuiltIn : [.. BuiltIn, .. commands];
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Returns the commands with their displayed shortcut taken from the effective keyboard map
    /// (defaults plus the user's overrides). Commands with no binding show none.
    /// </summary>
    public static IReadOnlyList<AppCommand> WithEffectiveShortcuts(
        IEnumerable<AppCommand> commands,
        IDictionary<string, List<string>>? overrides)
    {
        var effective = KeyboardShortcutMap.EffectiveShortcuts(overrides)
            .ToDictionary(
                assignment => assignment.Id,
                assignment => assignment.Shortcuts.Count > 0 ? assignment.Keys : "",
                StringComparer.Ordinal);
        return commands
            .Select(command =>
            {
                var shortcutId = CommandShortcutMap.ShortcutIdFor(command.Id);
                if (shortcutId is null)
                {
                    return command;
                }

                var keys = effective.TryGetValue(shortcutId, out var value) ? value : "";
                return string.IsNullOrEmpty(keys) && command.Shortcut == null
                    ? command : new AppCommand(command.Id, command.Label, command.Group, keys);
            })
            .ToList();
    }

    public static IReadOnlyList<AppCommand> Filter(string? query)
    {
        var needle = (query ?? "").Trim();
        if (needle.Length == 0)
        {
            return All;
        }

        return All
            .Where(command =>
                command.Label.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || command.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || command.Group.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // Palette matches are always reviewed before execution. The address bar keeps
    // its stricter Filter semantics because it may run a sole match immediately.
    internal static List<AppCommand> PaletteMatches(IEnumerable<AppCommand> commands, string? query)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text)) return commands.ToList();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int Score(AppCommand command)
        {
            var label = command.Label.TrimEnd('…');
            if (label.Equals(text, comparison) || command.Id.Equals(text, comparison)
                || string.Equals(command.Shortcut, text, comparison)) return 0;
            if (label.StartsWith(text, comparison)) return 1;
            if (label.Contains(text, comparison)) return 2;
            if (command.Id.Contains(text, comparison) || command.Shortcut?.Contains(text, comparison) == true) return 3;
            var group = false;
            foreach (var word in words)
            {
                if (label.Contains(word, comparison) || command.Id.Contains(word, comparison)
                    || command.Shortcut?.Contains(word, comparison) == true) continue;
                if (!command.Group.Contains(word, comparison)) return -1;
                group = true;
            }
            return group ? 5 : 4;
        }
        return commands.Select(command => (command, score: Score(command)))
            .Where(hit => hit.score >= 0).OrderBy(hit => hit.score).Select(hit => hit.command).ToList();
    }

    /// <summary>
    /// Commands that act on the selection or the clipboard, so whether they can run depends on what is selected. A
    /// right-click menu offers each of them only through its built-in item, which carries those rules; every other
    /// command can be added to a menu as it is and is always enabled there.
    /// </summary>
    private static readonly HashSet<string> SelectionCommands = new(StringComparer.Ordinal)
    {
        "restore-selected", "copy", "cut", "paste", "paste-as-file", "paste-as-hard-link", "paste-as-symbolic-link", "paste-as-junction",
        "copy-path", "delete", "delete-permanent", "rename", "advanced-rename", "edit-metadata", "shortcut-for-selected", "create-archive", "view-archive",
        "transfer-to", "copy-to-pane", "move-to-pane", "compare-to-pane", "quick-look", "open-selected-tab", "open-other-pane",
        "collect-selection", "remove-from-collection",
        "go-to-link-target", "properties", "rate-files", "color-label", "folder-metrics", "compare-files", "checksums", "view-file", "file-parts",
    };

    /// <summary>Whether the command acts on the selection or the clipboard (see <see cref="SelectionCommands"/>).</summary>
    public static bool ActsOnSelection(string id) => SelectionCommands.Contains(id);

    public static AppCommand? Find(string id)
    {
        return All.FirstOrDefault(command => string.Equals(command.Id, id, StringComparison.Ordinal));
    }
}
