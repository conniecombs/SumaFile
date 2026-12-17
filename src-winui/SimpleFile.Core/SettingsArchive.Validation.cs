using System.Text.Json;

namespace SimpleFile.Core;

public static partial class SettingsArchive
{
    private static Definition Checked(string key, string problem, Action<string> validate) =>
        new(key, value =>
        {
            try
            {
                validate(value);
                return null;
            }
            catch (Exception ex) when (InvalidValue(ex)) { return problem; }
        });

    private static bool InvalidValue(Exception ex) => ex is JsonException or InvalidDataException
        or ArgumentException or FormatException or OverflowException or NotSupportedException or PathTooLongException;

    // Creating a new workflow/pair gives it a fresh ID. A restored library needs stable IDs across reads.
    private static void RequireLibraryIds(string value)
    {
        using var doc = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("Id", out var id) ||
                id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var key) || key == Guid.Empty)
                throw new InvalidDataException();
        }
    }

    private static void CheckWorkflows(string value)
    {
        RequireLibraryIds(value);
        var items = Workflow.Parse(value);
        if (items.Select(item => item.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != items.Count ||
            KeyboardShortcutMap.ValidateAssignments(Workflow.ShortcutEntries(items))
                .Any(issue => issue.Severity == KeyboardShortcutIssueSeverity.Error)) throw new InvalidDataException();
    }

    private static void CheckPairs(string value)
    {
        RequireLibraryIds(value);
        foreach (var pair in SyncPair.Parse(value)) _ = pair.Normalize();
    }

    // A shortcut and a workflow can be valid on their own, yet collide when the two libraries are combined.
    // Protect both keys until commit even when the user imports only one of them.
    private static string? BindingConflict(Dictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> changes, IReadOnlyDictionary<string, string?> held)
    {
        const string shortcuts = KeyboardShortcutMap.SettingsKey;
        const string workflows = Workflow.SettingKey;
        if (!changes.ContainsKey(shortcuts) && !changes.ContainsKey(workflows)) return null;
        expected[shortcuts] = held.GetValueOrDefault(shortcuts);
        expected[workflows] = held.GetValueOrDefault(workflows);
        try
        {
            var keys = KeyboardShortcutMap.ReadOverridesJson(changes.GetValueOrDefault(shortcuts, expected[shortcuts]));
            var entries = Workflow.ShortcutEntries(Workflow.Parse(changes.GetValueOrDefault(workflows, expected[workflows])));
            var conflict = KeyboardShortcutMap.ValidateAssignments(KeyboardShortcutMap.EffectiveShortcuts(keys).Concat(entries))
                .FirstOrDefault(issue => issue.Severity == KeyboardShortcutIssueSeverity.Error);
            return conflict is null ? null : $"{conflict.Message} Resolve the shortcut conflict or leave these settings unchecked.";
        }
        catch (Exception ex) when (InvalidValue(ex))
        {
            return "Check the saved workflows and keyboard shortcuts before importing these settings.";
        }
    }
}
