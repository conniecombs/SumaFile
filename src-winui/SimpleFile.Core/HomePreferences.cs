using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<HomeSection>))]
public enum HomeSection { Recent, Workspaces, Bookmarks, Pairs, Transfers, Activity }

public sealed record HomePreferences
{
    public const string Setting = "home.sections.v1";
    public bool ShowAtStartup { get; init; }
    public HomeSection[] Order { get; init; } = Enum.GetValues<HomeSection>();
    public HomeSection[] Hidden { get; init; } = [];
    public int Rows { get; init; } = 4;

    public static string Label(HomeSection section) => section switch
    {
        HomeSection.Recent => "Recent folders",
        HomeSection.Workspaces => "Workspaces",
        HomeSection.Pairs => "Sync pairs",
        HomeSection.Transfers => "Transfers",
        HomeSection.Activity => "Recent activity",
        _ => "Bookmarks",
    };

    internal static (string Name, string Caption) Folder(string path, string? name = null)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var leaf = PathRules.Basename(trimmed);
        // Recognize only SumaFile's dated run directories. Similar user folders keep their literal names.
        if (string.IsNullOrWhiteSpace(name) && SyncVersions.TryRunDate(leaf, out var date)
            && Path.GetDirectoryName(trimmed) is { } parent
            && Path.GetFileName(parent).Equals(SyncPaths.Versions, StringComparison.OrdinalIgnoreCase))
            return ($"Sync versions · {date.ToLocalTime():g}", parent);
        return (string.IsNullOrWhiteSpace(name) ? leaf : name, path);
    }

    // A small Home section should still show the workspace the user just saved.
    // Keep the original template order for any remaining rows.
    public IEnumerable<WorkspaceProfile> Workspaces(IEnumerable<WorkspaceProfile> profiles) =>
        profiles.OrderBy(p => p.IsBuiltIn).ThenByDescending(p => p.UpdatedAt).Take(Rows);

    public static string WorkspaceDetail(WorkspaceProfile profile)
    {
        var layout = profile.Layout;
        return profile.BuiltInId switch
        {
            WorkspaceProfileTemplates.StandardId => "Details and file preview",
            WorkspaceProfileTemplates.DeveloperId => "Compact details with developer columns",
            WorkspaceProfileTemplates.PhotosId => "Large tiles with a wide preview, newest first",
            WorkspaceProfileTemplates.TransferId => "Two panes with the transfer queue",
            WorkspaceProfileTemplates.MinimalId => "Compact list with the sidebar hidden",
            _ when layout.DualPaneEnabled => (layout.LinkedFolders is null ? "" : "Linked · ")
                + $"{layout.Primary.Path}  ↔  {layout.Secondary.Path}",
            _ => layout.Primary.Path,
        };
    }

    public HomePreferences Normalize() => this with
    {
        Order = (Order ?? []).Concat(Enum.GetValues<HomeSection>()).Where(Enum.IsDefined).Distinct().ToArray(),
        Hidden = (Hidden ?? []).Where(Enum.IsDefined).Distinct().ToArray(),
        Rows = Math.Clamp(Rows, 1, 12),
    };

    public static async Task<HomePreferences> ReadAsync(ISettingsBackend backend)
    {
        var text = await backend.GetSettingAsync(Setting).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return new();
        try { return JsonSerializer.Deserialize<HomePreferences>(text)?.Normalize() ?? new(); }
        catch (JsonException) { return new(); }
    }

    public Task SaveAsync(ISettingsBackend backend) => backend.SetSettingAsync(Setting, JsonSerializer.Serialize(Normalize()));
}
