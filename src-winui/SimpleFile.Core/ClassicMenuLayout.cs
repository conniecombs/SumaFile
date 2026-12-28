namespace SimpleFile.Core;

// New, Profiles and View are native flyouts with no command to dispatch.
internal sealed record ClassicToolbarItem(ToolbarAction Action, ClassicMenuItem? Command, bool SeparatorBefore);

/// <summary>
/// Two presentations of the same loaded preferences. Switching back uses LegacyToolbar.
/// Neither presentation is suitable for saving, because an absent plugin is invisible in both.
/// </summary>
internal sealed record ClassicMenuLayout(
    IReadOnlyList<ClassicMenu> Menus,
    ClassicMenuItem Commands,
    string ToolbarDisplayMode,
    bool UsesDefaultOrder,
    IReadOnlyList<ClassicToolbarItem> Toolbar,
    IReadOnlyList<ClassicToolbarItem> LegacyToolbar)
{
    // The settings loader already upgrades the historical defaults. Compare the stored rows
    // before filtering unavailable items, including the exact positions of separators and pins.
    private static bool DefaultOrder(CommandSurfaceLayout layout)
    {
        var baseline = CommandSurfaceLayout.CreateDefault();
        var stored = layout.PrimaryToolbar.Where(item => item.IsCommand).Select(item => item.Id).ToHashSet();
        foreach (var id in layout.OfferedPrimaryItems)
            if (stored.Contains(id) && CommandSurfaceLayout.IsPluginItemId(id))
                baseline.EnsurePrimaryItem(id);

        return layout.PrimaryToolbar.Count == baseline.PrimaryToolbar.Count
            && layout.PrimaryToolbar.Zip(baseline.PrimaryToolbar).All(pair => pair.First.IsSeparator
                ? pair.Second.IsSeparator
                : pair.First.IsCommand && pair.Second.IsCommand && pair.First.Id == pair.Second.Id);
    }

    /// <summary>Pass the effective palette and the complete toolbar action snapshot from the same window.</summary>
    internal static ClassicMenuLayout Project(IEnumerable<AppCommand> palette, ContextMenuRequest scope,
        Func<string, ClassicMenuAction, bool> canRun, ClassicMenuPins pins,
        IDictionary<string, List<string>>? shortcuts = null)
    {
        var commands = palette.ToList();
        var menus = ClassicMenuCatalog.Build(commands, scope, canRun, pins, shortcuts);
        var placements = menus.SelectMany(menu => menu.Groups).SelectMany(group => group.Items)
            .Where(item => item.IsPinned || !CommandSurfaceLayout.IsPluginItemId(item.Id))
            .ToDictionary(item => item.Id);
        var actions = pins.Actions.ToDictionary(action => action.Id);
        var legacy = new List<ClassicToolbarItem>();
        var separator = false;
        foreach (var row in pins.Layout.PrimaryToolbar)
        {
            if (row.IsSeparator)
            {
                separator = legacy.Count != 0;
                continue;
            }
            if (!row.IsCommand || !actions.TryGetValue(row.Id, out var action)) continue;

            ClassicMenuItem? command = null;
            if (action.CommandId is { } id)
            {
                if (!placements.TryGetValue(id, out command))
                {
                    // Navigation actions need no menu placement. A hidden plugin pin must
                    // never fall back to the corresponding palette action that shows a panel.
                    if (action.PluginId is not null || commands.FirstOrDefault(c => c.Id == id) is not { } nav) continue;
                    command = new(id, nav.Label, nav.Shortcut, canRun(id, ClassicMenuAction.Dispatch));
                }
                if (action.UsesBuiltInControl) command = command with { Label = action.Label };
            }
            legacy.Add(new(action, command, separator));
            separator = false;
        }

        var stock = DefaultOrder(pins.Layout);
        var toolbar = stock
            ? legacy.Where(item => item.Action.Id is ToolbarOverflowPlanner.DualPane or ToolbarOverflowPlanner.ViewOptions
                    || item.Action.PluginId is not null)
                .Select(item => item with { SeparatorBefore = false }).ToList()
            : legacy;
        return new(menus, placements["command-palette"] with { Label = "Commands" },
            ToolbarActionCatalog.NormalizeDisplayMode(pins.Layout.ToolbarDisplayMode), stock, toolbar, legacy);
    }
}
