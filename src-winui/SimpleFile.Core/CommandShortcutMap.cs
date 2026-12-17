namespace SimpleFile.Core;

/// <summary>
/// Links palette/toolbar/context-menu command ids to the keyboard shortcut ids that trigger
/// them, so every displayed chord can be resolved from the user's effective shortcut map
/// instead of a hard-coded string.
/// </summary>
public static class CommandShortcutMap
{
    private static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["go-home"] = "nav.home",
        ["go-back"] = "nav.back",
        ["go-forward"] = "nav.forward",
        ["go-up"] = "nav.parent",
        ["focus-path"] = "path.focus",
        ["refresh"] = "directory.refresh",
        ["copy"] = "file.copy",
        ["cut"] = "file.cut",
        ["paste"] = "file.paste",
        ["paste-as-file"] = "file.pasteAsFile",
        ["transfer-to"] = "file.transferTo",
        ["view-file"] = "file.view",
        ["export-file-list"] = "file.exportList",
        ["copy-path"] = "file.copyPath",
        ["clipboard-history"] = "clipboard.history",
        ["undo"] = "history.undo",
        ["redo"] = "history.redo",
        ["delete"] = "file.delete.trash",
        ["delete-permanent"] = "file.delete.permanent",
        ["rename"] = "file.rename",
        ["new-folder"] = "file.newFolder",
        ["new-file"] = "file.newFile",
        ["new-shortcut"] = "file.newShortcut",
        ["folder-properties"] = "directory.properties",
        ["terminal"] = "terminal.open",
        ["preview"] = "preview.toggle",
        ["toggle-hidden"] = "view.toggleHidden",
        ["dual-pane"] = "pane.toggleDual",
        ["switch-pane"] = "pane.switch",
        ["copy-to-pane"] = "pane.copyToOther",
        ["move-to-pane"] = "pane.moveToOther",
        ["new-window"] = "window.new",
        ["link-panes"] = "pane.link",
        ["home-dashboard"] = "home.dashboard",
        ["select-by-rule"] = "selection.rule",
        ["invert-selection"] = "selection.invert",
        ["workflows"] = "tools.workflows",
        ["find-files"] = "search.advanced",
        ["search-everywhere"] = "search.everywhere",
        ["search"] = "search.focus",
        ["quick-look"] = "quickLook.toggle",
        ["open-selected-tab"] = "file.openTab",
        ["reopen-closed-tab"] = "tabs.reopen",
        ["find-tab"] = "tabs.find",
        ["properties"] = "file.properties",
        ["bookmark-folder"] = "places.bookmark",
        ["settings"] = "settings.open",
        ["command-palette"] = "commandPalette.open",
        ["keyboard-help"] = "help.keyboard",
    };

    // Keep saved shortcut ids stable. Every other built-in palette command
    // starts unassigned. External plugin and workflow ids use their own routing.
    private static readonly IReadOnlyDictionary<string, AppCommand> Additional =
        AppCommandCatalog.BuiltIn.Where(command => !Map.ContainsKey(command.Id))
            .ToDictionary(command => "command." + command.Id, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> ByShortcut =
        Map.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    // Resolve only registered shortcuts. Stripping "command." would also accept unknown,
    // plugin and fixed ids that have no editable binding under that name.
    internal static string? CommandIdFor(string shortcutId) =>
        ByShortcut.GetValueOrDefault(shortcutId) ?? AdditionalCommand(shortcutId)?.Id;

    internal static IEnumerable<KeyboardShortcut> UnassignedCommands() =>
        Additional.Select(pair => new KeyboardShortcut(pair.Key, [], pair.Value.Label, pair.Value.Group));

    internal static AppCommand? AdditionalCommand(string shortcutId) =>
        Additional.TryGetValue(shortcutId, out var command) ? command : null;

    public static string? ShortcutIdFor(string commandId)
    {
        if (Map.TryGetValue(commandId, out var shortcutId)) return shortcutId;
        var additional = "command." + commandId;
        return Additional.ContainsKey(additional) ? additional : null;
    }
}
