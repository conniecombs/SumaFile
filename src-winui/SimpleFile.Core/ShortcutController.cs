namespace SimpleFile.Core;

internal readonly record struct ShortcutContext(
    bool DialogOpen = false,
    bool PaletteOpen = false,
    bool HomeOpen = false,
    bool ProviderFocused = false,
    bool EditingPath = false,
    bool TextInputFocused = false,
    bool FileListFocused = false,
    bool DualPaneEnabled = false);

internal enum ShortcutTarget { Yield, Provider, Window }

internal sealed class ShortcutController(
    CommandDispatcher commands,
    IReadOnlyDictionary<string, Func<Task>> keyboardOnly,
    Predicate<string> tryHomeAction)
{
    // Decide synchronously, before WinUI sends the keystroke to the focused control.
    // A provider declining a shortcut must never run it against a local selection.
    internal static ShortcutTarget Route(string commandId, bool bareKey, ShortcutContext context)
    {
        if (context.DialogOpen || context.PaletteOpen) return ShortcutTarget.Yield;
        if (commandId == "tabs.jump") return ShortcutTarget.Window;
        if (context.HomeOpen)
            return commandId is "home.dashboard" or "search.everywhere" or "commandPalette.open" or "window.new" or "help.keyboard"
                ? ShortcutTarget.Window : ShortcutTarget.Yield;
        if (context.ProviderFocused)
            return context.TextInputFocused && commandId != "path.focus" ? ShortcutTarget.Yield : ShortcutTarget.Provider;

        var editing = context.EditingPath || context.TextInputFocused;
        if (commandId.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal))
            return !editing && context.FileListFocused ? ShortcutTarget.Window : ShortcutTarget.Yield;
        if (KeyboardShortcutMap.Find(commandId)?.IsEditable != true) return ShortcutTarget.Yield;

        // Bare Tab, Space and Backspace belong to the file list. A modified chord
        // such as Alt+Left stays available elsewhere, including in a text box.
        var scoped = KeyboardShortcutMap.IsFileListScopedKey(commandId);
        if (editing && KeyboardShortcutMap.IsSuppressedWhileEditingText(commandId) && !(scoped && !bareKey))
            return ShortcutTarget.Yield;
        if (bareKey && !context.FileListFocused && (scoped || CommandShortcutMap.AdditionalCommand(commandId) != null))
            return ShortcutTarget.Yield;
        if (commandId == "pane.switch" && !context.DualPaneEnabled) return ShortcutTarget.Yield;
        return ShortcutTarget.Window;
    }

    // Called only for a key the window owns. Shared commands own their own behavior
    // (e.g. the same inline-first rename handler serves F2 and the context menu).
    internal Task ExecuteAsync(string commandId, ShortcutContext context)
    {
        if (context.HomeOpen && tryHomeAction(commandId)) return Task.CompletedTask;
        if (context.EditingPath && commandId is "directory.refresh" or "tabs.new" or "tabs.close"
            or "tabs.reopen" or "tabs.next" or "tabs.previous") return Task.CompletedTask;
        if ((context.EditingPath || context.TextInputFocused) && commandId is "quickLook.toggle" or "pane.switch")
            return Task.CompletedTask;
        if (commandId.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal))
            return commands.TryExecuteAsync(commandId);
        if (CommandShortcutMap.CommandIdFor(commandId) is { } id)
            return commands.TryExecuteAsync(id);
        return keyboardOnly.TryGetValue(commandId, out var handler) ? handler() : Task.CompletedTask;
    }
}
