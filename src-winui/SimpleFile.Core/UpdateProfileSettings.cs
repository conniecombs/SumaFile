using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SimpleFile.Core;

// The ordinary updater and the offline trial must agree about what can be
// read. Startup's repair/default paths would hide incompatible saved data.
internal static class UpdateProfileSettings
{
    internal const int MaxBytes = 1_048_576;
    internal static IReadOnlyList<string> Keys { get; } = Array.AsReadOnly(new[]
    {
        WorkspaceLayout.SettingsKey, WorkspaceProfilesDocument.SettingsKey,
        SavedWorkspaceLayoutsDocument.SettingsKey, KeyboardShortcutMap.SettingsKey,
        CommandSurfaceLayout.SettingsKey, "lastPath",
    });

    private static readonly JsonSerializerOptions Workspace = Format(ignoreCase: false);
    private static readonly JsonSerializerOptions Commands = Format(ignoreCase: true);

    private static JsonSerializerOptions Format(bool ignoreCase) => new()
    {
        PropertyNameCaseInsensitive = ignoreCase, AllowDuplicateProperties = false, MaxDepth = 16,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        // Constructors default Version to the current writer version. Do
        // not infer it for an incomplete document, even inside a profile.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            foreach (var property in info.Properties)
                if (property.Name is "version" or "Version") property.IsRequired = true;
        }),
    };

    internal static void Verify(IReadOnlyDictionary<string, string?> values)
    {
        foreach (var key in Keys)
        {
            if (!values.TryGetValue(key, out var json))
                throw new InvalidDataException("The saved settings snapshot is incomplete.");
            if (json is null) continue;
            if (json.Contains('\0') || Encoding.UTF8.GetByteCount(json) > MaxBytes)
                throw new InvalidDataException("The saved settings cannot be checked for an update.");
            try
            {
                switch (key)
                {
                    case WorkspaceLayout.SettingsKey:
                        VerifyLayout(Read<WorkspaceLayout>(json, Workspace));
                        break;
                    case WorkspaceProfilesDocument.SettingsKey:
                        var profiles = Read<WorkspaceProfilesDocument>(json, Workspace);
                        if (profiles.Version != WorkspaceProfilesDocument.CurrentVersion) throw Incompatible();
                        VerifySaved(profiles.Profiles, p => (p.Id, p.Name, p.Layout));
                        break;
                    case SavedWorkspaceLayoutsDocument.SettingsKey:
                        var saved = Read<SavedWorkspaceLayoutsDocument>(json, Workspace);
                        if (saved.Version != SavedWorkspaceLayoutsDocument.CurrentVersion) throw Incompatible();
                        VerifySaved(saved.Layouts, p => (p.Id, p.Name, p.Layout));
                        break;
                    case KeyboardShortcutMap.SettingsKey:
                        _ = KeyboardShortcutExportDocument.FromJson(json);
                        break;
                    case CommandSurfaceLayout.SettingsKey:
                        VerifyCommands(Read<CommandSurfaceLayout>(json, Commands));
                        break;
                }
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"The saved {key} settings are damaged or require a newer reader.", e);
            }
        }
    }

    private static T Read<T>(string json, JsonSerializerOptions options) where T : class =>
        JsonSerializer.Deserialize<T>(json, options) ?? throw Incompatible();

    private static void VerifySaved<T>(List<T> entries, Func<T, (string Id, string Name, WorkspaceLayout Layout)> read)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry is null) throw Incompatible();
            var (id, name, layout) = read(entry);
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id.Trim()) || string.IsNullOrWhiteSpace(name)
                || !names.Add(SavedWorkspaceLayoutsDocument.NormalizeName(name))) throw Incompatible();
            VerifyLayout(layout);
        }
    }

    private static void VerifyLayout(WorkspaceLayout layout)
    {
        if (layout.Version is < 1 or > WorkspaceLayout.CurrentVersion || !Enum.IsDefined(layout.ActivePane)
            || string.IsNullOrWhiteSpace(layout.Primary.Path)) throw Incompatible();
        foreach (var pane in new[] { layout.Primary, layout.Secondary })
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tab in pane.Tabs)
                if (tab is null || string.IsNullOrWhiteSpace(tab.Id) || !ids.Add(tab.Id)
                    || tab.History.Any(path => path is null)) throw Incompatible();
        }
    }

    private static InvalidDataException Incompatible() =>
        new("The saved workspace is damaged or requires a compatible reader. No settings have been replaced.");

    private static void VerifyCommands(CommandSurfaceLayout layout)
    {
        if (layout.Version is < 1 or > CommandSurfaceLayout.CurrentVersion)
            throw new InvalidDataException("The saved command layout requires a compatible reader.");
        // The serializer checks property nullability but not list items.
        if (layout.PrimaryToolbar.Any(item => item is null)
            || layout.OfferedPrimaryItems.Any(id => id is null)
            || layout.OfferedMenuItems.Any(id => id is null)
            || layout.ContextMenus.Values.Any(entries => entries is null || Damaged(entries)))
            throw new InvalidDataException("The saved command layout contains missing entries.");
    }

    private static bool Damaged(List<ContextMenuLayoutEntry> entries) =>
        entries.Any(entry => entry is null || entry.Children is { } children && Damaged(children));
}
