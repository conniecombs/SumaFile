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
        // Keep the established Plugins mnemonic preferences on both surfaces.
        var keys = ItemKeys(Headings.Select(h => h == "Plugins" ? "LGUISN" : h).ToArray(), shortcuts);
        return Headings.Zip(keys).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    // Key tips are local to each visible menu level. Never register accelerators
    // for a menu item or claim a gesture reserved for the app or a workflow.
    internal static string[] ItemKeys(IReadOnlyList<string> labels, IEnumerable<string> shortcuts)
    {
        var reserved = shortcuts.Where(s => s.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase))
            .Select(s => s[4..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Keep the conventional preview and path gestures clear even when unbound.
        var free = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Where(c => c is not ('P' or 'D') && !reserved.Contains(c.ToString())).ToList();
        var keys = new string[labels.Count];
        // Long dynamic lists can exhaust single letters. Reserve a separate
        // prefix so a two-key tip can never trigger a shorter command first.
        var prefix = "";
        if (free.Count > 0 && labels.Count > free.Count)
        {
            prefix = free[^1].ToString();
            free.RemoveAt(free.Count - 1);
        }
        var extra = 0;
        for (var i = 0; i < labels.Count; i++)
        {
            if (free.Count == 0)
            {
                // Preserve arrow navigation when no unambiguous tip remains.
                keys[i] = prefix.Length != 0 && extra < 26 ? prefix + (char)('A' + extra++) : "";
                continue;
            }
            var key = labels[i].Select(char.ToUpperInvariant).FirstOrDefault(free.Contains, free[0]);
            keys[i] = key.ToString();
            free.Remove(key);
        }
        return keys;
    }

    internal static IReadOnlyList<ClassicMenu> WithFlyouts(ClassicMenuLayout layout, bool canCreate,
        IDictionary<string, List<string>>? shortcuts = null)
    {
        var selectAll = KeyboardShortcutMap.BindingFor("selection.all", shortcuts)!;
        // The settings editor calls a cleared binding "Unassigned". A menu
        // should leave the accelerator column blank like the other commands.
        var selectAllKeys = selectAll.Shortcuts.Count > 0 ? selectAll.Keys : "";
        return layout.Menus.Select(menu => menu.Title switch
        {
            "File" => menu with { Groups = menu.Groups.Select(group => group.Title == "New"
                ? group with { Items = [.. group.Items, new("new:empty", "Blank file…", null, canCreate)] }
                : group).ToArray() },
            "Edit" => menu with { Groups = menu.Groups.Select(group => group.Title == "Selection"
                ? group with { Items = [new(selectAll.Id, selectAll.Label, selectAllKeys, true), .. group.Items] }
                : group).ToArray() },
            "View" => menu with { Groups = [new("View options",
                [new("view-options", "View options…", null, true),
                 new("profiles", "Workspace profiles…", null, true)]), .. menu.Groups] },
            _ => menu,
        }).ToArray();
    }
}
