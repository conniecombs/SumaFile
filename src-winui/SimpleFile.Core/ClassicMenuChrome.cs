namespace SimpleFile.Core;

internal sealed record ClassicNavigation(bool Labels, HashSet<string> Hidden)
{
    internal static readonly string[] Controls = [ToolbarOverflowPlanner.DualPane, ToolbarOverflowPlanner.ViewOptions];

    // The two layout controls remain reachable through View when they no longer
    // fit next to the address field. This projection never edits the saved v2 rows.
    internal static ClassicNavigation ForWidth(double available, string? mode)
    {
        const double field = 280;
        var labels = ToolbarActionCatalog.NormalizeDisplayMode(mode) == ToolbarActionCatalog.IconAndLabelDisplayMode
            && available >= field + 4 + Controls.Sum(id => ToolbarActionCatalog.WidthFor(id, ToolbarActionCatalog.IconAndLabelDisplayMode));
        return new(labels, available < field + 66 ? [.. Controls] : []);
    }
}

// Shared by the wide strip, compact menu and the click-time projection.
internal static class ClassicMenuChrome
{
    internal static readonly string[] Headings = ["File", "Edit", "View", "Transfer", "Organize", "Tools", "Plugins", "Help"];

    internal static IReadOnlyDictionary<string, string> AccessKeys(IEnumerable<string> shortcuts)
    {
        var used = shortcuts.Where(s => s.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase))
            .Select(s => s[4..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keys = new Dictionary<string, string>();
        foreach (var heading in Headings)
        {
            // Reserve the conventional Alt+P preview and Alt+D path gestures even when unbound.
            var choices = heading == "Plugins" ? "LGUISN" : heading.ToUpperInvariant();
            keys[heading] = choices.Where(c => c is not ('P' or 'D'))
                .Select(c => c.ToString()).FirstOrDefault(used.Add) ?? "";
        }
        return keys;
    }

    internal static IReadOnlyList<ClassicMenu> WithFlyouts(ClassicMenuLayout layout, bool canCreate)
    {
        return layout.Menus.Select(menu => menu.Title switch
        {
            "File" => menu with { Groups = menu.Groups.Select(group => group.Title == "New"
                ? group with { Items = [.. group.Items, new("new:empty", "Blank file…", null, canCreate)] }
                : group).ToArray() },
            "View" => menu with { Groups = [new("View options",
                [new("view-options", "View options…", null, true),
                 new("profiles", "Workspace profiles…", null, true)]), .. menu.Groups] },
            _ => menu,
        }).ToArray();
    }
}
