using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Portable workspaces carry views and optional tab locations. Loading a file never opens a location.</summary>
public static class ProfileTransfer
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static string SuggestedName(string name)
    {
        var safe = new string((name ?? "").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch).ToArray())
            .Trim().TrimEnd('.');
        foreach (var suffix in new[] { ".json", ".sumafile-profile" })
            if (safe.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) safe = safe[..^suffix.Length].TrimEnd(' ', '.');
        if (safe.Length == 0) return "SumaFile profile";
        return SyncPaths.ValidPart(safe) ? safe : "_" + safe;
    }

    public static WorkspaceProfile Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = FileRevision.OpenOrdinaryFile(path);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("Choose a workspace profile up to 2 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return Parse(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
    }

    public static string Export(WorkspaceProfile source, bool includeLocations)
    {
        var profile = Prepare(source, includeLocations);
        var json = WorkspaceProfileExportDocument.ToJson(profile);
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("This profile exceeds 2 MiB. Try exporting just the layout.");
        return json;
    }

    public static WorkspaceProfile Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("Choose a non-empty workspace profile up to 2 MiB.");
        try
        {
            using var input = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            var root = input.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format)
                || !format.ValueEquals("sumafile.workspace-profile") || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1
                || !root.TryGetProperty("profile", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Choose a SumaFile workspace profile (version 1).");
            var saved = JsonSerializer.Deserialize<WorkspaceProfileExportDocument>(json, Options);
            return Prepare(saved!.Profile, true);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("This workspace profile is malformed or includes unsupported settings.", error);
        }
    }

    public static IReadOnlyList<string> Locations(WorkspaceProfile profile)
    {
        var layout = profile.Layout;
        var paths = new[] { layout.Primary, layout.Secondary }
            .SelectMany(p => p.Tabs.Select(t => t.Path).Prepend(p.Path));
        if (layout.LinkedFolders is { } linked) paths = paths.Append(linked.Left).Append(linked.Right);
        return paths.Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static WorkspaceProfile Prepare(WorkspaceProfile source, bool includeLocations)
    {
        if (source is not { Layout: { Version: 1 or 2, Primary: not null, Secondary: not null } }
            || string.IsNullOrWhiteSpace(source.Name) || source.Name.Any(char.IsControl) || !Enum.IsDefined(source.Layout.ActivePane))
            throw new InvalidDataException("This file needs a named, supported workspace layout.");
        var copy = source.CloneAsUser(source.Name);
        copy.SourceProfileId = "";
        var chrome = copy.Chrome ??= new WorkspaceChromeLayout();
        if (chrome.VisibleColumnIds is not { Count: <= 100 } || chrome.ColumnWidths is not { Count: <= 100 }
            || chrome.SecondaryVisibleColumnIds?.Count > 100 || chrome.SecondaryColumnWidths?.Count > 100
            || chrome.CollapsedPluginSidebarSections is not { Count: <= 256 })
            throw new InvalidDataException("Check the columns and sidebar in this workspace.");
        chrome.Normalize();
        var layout = copy.Layout;
        var columns = new ColumnLayout();
        string Sort(string? sort) => sort != null && (columns.Find(sort) != null || DisplayRule.IsColumn(sort)) ? sort : "name";
        layout.SortBy = Sort(layout.SortBy);
        if (!layout.DualPaneEnabled) layout.ActivePane = PaneId.Primary;
        if (!includeLocations || !layout.DualPaneEnabled) layout.LinkedFolders = null;
        else if (layout.LinkedFolders is { } link)
            layout.LinkedFolders = PaneLink.From(Location(link.Left), Location(link.Right))
                ?? throw new InvalidDataException("Check both linked locations.");
        foreach (var pane in new[] { layout.Primary, layout.Secondary })
        {
            pane.View = UiSettings.NormalizeDefaultView(pane.View);
            pane.IconSize = UiSettings.NormalizeIconSize(pane.IconSize);
            pane.SortBy = Sort(string.IsNullOrWhiteSpace(pane.SortBy) ? layout.SortBy : pane.SortBy);
            if (!includeLocations)
            {
                pane.Tabs = [];
                pane.ActiveTabId = null;
                pane.Path = "";
                continue;
            }
            pane.Path = string.IsNullOrEmpty(pane.Path) ? "" : Location(pane.Path);
            if (pane.Tabs is not { Count: <= 256 }) throw new InvalidDataException("Choose a profile with up to 256 tabs per pane.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            string? active = null;
            foreach (var tab in pane.Tabs)
            {
                if (tab == null || string.IsNullOrWhiteSpace(tab.Id) || !ids.Add(tab.Id))
                    throw new InvalidDataException("Each tab needs a distinct identifier.");
                var current = tab.Id == pane.ActiveTabId;
                tab.Id = WorkspaceProfilesDocument.NewId();
                if (current) active = tab.Id;
                tab.Path = Location(tab.Path);
                // Discard navigation trails from earlier exports. A tab must
                // not display a trusted label in place of a different location.
                tab.Title = PathRules.Basename(tab.Path);
                // A shared profile cannot disguise a folder with a custom caption.
                tab.Options = tab.Options is { } options ? options.Clean() with { Label = "" } : null;
                tab.History = [tab.Path];
                tab.HistoryIndex = 0;
            }
            pane.ActiveTabId = active ?? pane.Tabs.FirstOrDefault(t => t.Path == pane.Path)?.Id;
        }
        return copy;
    }

    private static string Location(string? path)
    {
        if (PathRules.IsRecycleBinPath(path)) return PathRules.RecycleBinPath;
        if (!string.IsNullOrWhiteSpace(path) && path.Length < 32767 && !path.Any(char.IsControl))
        {
            var windows = path.Replace('/', '\\');
            var share = windows.StartsWith(@"\\", StringComparison.Ordinal);
            var local = windows.Length >= 3 && char.IsAsciiLetter(windows[0]) && windows[1] == ':' && windows[2] == '\\';
            if (share || local)
            {
                var parts = windows[(share ? 2 : 3)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if ((!share || parts.Length >= 2) && parts.All(SyncPaths.ValidPart))
                    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(windows));
            }
        }
        throw new InvalidDataException("A tab must use a full drive or network folder path.");
    }
}
