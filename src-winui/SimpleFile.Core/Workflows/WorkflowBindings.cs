using System.IO.Enumeration;
using System.Text.Json.Serialization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowTrigger>))]
public enum WorkflowTrigger { Manual, Pinned, FolderOpened, Selection, NewFile }

public sealed partial record Workflow
{
    // Local bindings never travel in a shared script. A trigger may offer a
    // command in the window but cannot approve, queue or run file operations.
    public WorkflowTrigger Trigger { get; init; }
    public string TriggerFolder { get; init; } = "";
    public string Shortcut { get; init; } = "";

    private Workflow CheckBindings()
    {
        if (!Enum.IsDefined(Trigger) || Shortcut is null || TriggerFolder is null)
            throw new InvalidDataException("Check the workflow shortcut and trigger.");
        var path = TriggerFolder.Trim();
        if (path.Length > 0) path = SyncPaths.Root(path);
        if (Trigger == WorkflowTrigger.FolderOpened && path.Length == 0)
            throw new InvalidDataException("Choose a folder for this trigger.");
        string keys = "";
        if (!string.IsNullOrWhiteSpace(Shortcut))
        {
            if (!KeyboardShortcutMap.TryParseShortcut(Shortcut, out var shortcut, out var error) || shortcut == null)
                throw new InvalidDataException(error);
            keys = shortcut.DisplayText;
            if (KeyboardShortcutMap.TryGetReservedWindowsWarning(keys, out var warning)) throw new InvalidDataException(warning);
            if (shortcut.Control && !shortcut.Shift && !shortcut.Alt && shortcut.Key is [>= '1' and <= '9'])
                throw new InvalidDataException("Ctrl+1 through Ctrl+9 switch tabs.");
            if (!shortcut.Control && !shortcut.Alt || shortcut.Key.Length == 1 && !char.IsAsciiLetterOrDigit(shortcut.Key[0]))
                throw new InvalidDataException("Include Ctrl or Alt in a workflow shortcut.");
        }
        return this with { TriggerFolder = path, Shortcut = keys };
    }

    public string? ShortcutConflict(IEnumerable<KeyboardShortcutAssignment> assignments) =>
        !KeyboardShortcutMap.TryParseShortcut(Shortcut, out var key, out _) || key == null ? null :
            assignments.FirstOrDefault(a => a.Shortcuts.Any(other => KeyboardShortcutMap.Overlaps(key, other)))?.Label;

    internal static KeyboardShortcutAssignment[] ShortcutEntries(IEnumerable<Workflow> recipes) =>
        recipes.Where(recipe => !string.IsNullOrEmpty(recipe.Shortcut)).Select(recipe =>
        {
            var definition = new KeyboardShortcut(recipe.CommandId, [recipe.Shortcut], recipe.Name, "Workflows", isEditable: false);
            return new KeyboardShortcutAssignment(definition, definition.DefaultShortcuts);
        }).ToArray();
}

internal sealed class WorkflowBinding
{
    private readonly string[] _include, _exclude;
    public Workflow Recipe { get; }

    public WorkflowBinding(Workflow recipe)
    {
        Recipe = recipe.Checked();
        _include = Masks(Recipe.Pattern);
        _exclude = Masks(Recipe.Exclude);
    }

    private static string[] Masks(string pattern) =>
        pattern.Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private bool Matches(string name) =>
        _include.Any(m => FileSystemName.MatchesSimpleExpression(m, name, ignoreCase: true))
        && !_exclude.Any(m => FileSystemName.MatchesSimpleExpression(m, name, ignoreCase: true));

    private bool InScope(string folder) => Path.IsPathFullyQualified(folder) && !PathRules.IsRecycleBinPath(folder)
        && (Recipe.TriggerFolder.Length == 0 || SyncPaths.Under(folder, Recipe.TriggerFolder));

    public bool IsArrival(string folder, FileChangeEvent change) =>
        Recipe.Trigger == WorkflowTrigger.NewFile && change.Kind is "create" or "rename" && InScope(folder)
        && !string.IsNullOrWhiteSpace(change.Path) && Path.GetDirectoryName(change.Path) is { } parent && PathRules.PathsEqual(parent, folder)
        && !SyncPaths.Leftover(Path.GetFileName(change.Path)) && Matches(Path.GetFileName(change.Path));

    public bool Offer(string folder, IReadOnlyList<FileEntry> selected, bool arrival)
    {
        if (Recipe.Trigger == WorkflowTrigger.Manual || !InScope(folder)) return false;
        return Recipe.Trigger switch
        {
            WorkflowTrigger.Pinned or WorkflowTrigger.FolderOpened => true,
            WorkflowTrigger.NewFile => arrival,
            WorkflowTrigger.Selection => selected.Any(file => Matches(file.Name)),
            _ => false,
        };
    }
}
