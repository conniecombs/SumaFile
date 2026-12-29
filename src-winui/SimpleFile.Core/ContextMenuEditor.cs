namespace SimpleFile.Core;

/// <summary>One line of the Context menus page: an entry of the menu being edited, with how deep it is nested.</summary>
public sealed class ContextMenuEditorRow
{
    internal ContextMenuEditorRow(ContextMenuLayoutEntry entry, int depth, string label, string detail, string iconGlyph)
    {
        Entry = entry;
        Depth = depth;
        Label = label;
        Detail = detail;
        IconGlyph = iconGlyph;
    }

    internal ContextMenuLayoutEntry Entry { get; }
    public int Depth { get; }
    public string Label { get; }
    public string Detail { get; }
    public string IconGlyph { get; }
    public bool IsSeparator => Entry.IsSeparator;
    public bool IsSubmenu => Entry.IsSubmenu;

    /// <summary>The space before the line, in pixels: 24 for each submenu it is inside.</summary>
    public double Indent => Depth * 24;
}

/// <summary>Something Add command can put into the menu being edited.</summary>
public sealed class ContextMenuChoice
{
    internal ContextMenuChoice(ContextMenuLayoutEntry entry, string label, string group)
    {
        Entry = entry;
        Label = label;
        Group = group;
    }

    internal ContextMenuLayoutEntry Entry { get; }
    public string Label { get; }
    public string Group { get; }
    public string DisplayText => $"{Label} - {Group}";
}

/// <summary>
/// The Context menus page of Settings without its controls: the five menus as trees that can be rearranged, what can
/// be added to each, and a preview. A menu nobody touched is saved as it was; one that was changed is saved with a note
/// of every item it was offered, so that what the user removed stays removed.
/// </summary>
public sealed class ContextMenuEditor
{
    private readonly Dictionary<string, List<ContextMenuLayoutEntry>> _menus = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ContextMenuLayoutEntry>> _savedMenus;
    private readonly List<string> _savedOffers;
    private readonly IReadOnlyList<PluginContextMenuGroup> _plugins;
    private List<Place> _places = [];

    public ContextMenuEditor(CommandSurfaceLayout layout, IReadOnlyList<PluginContextMenuGroup>? plugins = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var saved = layout.Clone();
        saved.Normalize();
        _savedMenus = saved.ContextMenus;
        _savedOffers = saved.OfferedMenuItems;
        _plugins = plugins ?? [];
        foreach (var menu in ContextMenuLayout.Menus)
        {
            _menus[menu] = Load(menu);
        }

        Menu = ContextMenuLayout.File;
        Refresh();
    }

    /// <summary>The menu being edited, one of <see cref="ContextMenuLayout.Menus"/>.</summary>
    public string Menu { get; private set; }

    /// <summary>The lines of the menu being edited, submenus followed by what is in them.</summary>
    public IReadOnlyList<ContextMenuEditorRow> Rows { get; private set; } = [];

    /// <summary>Whether the menu being edited is the default one.</summary>
    public bool IsDefault => !_changed.Contains(Menu) && !_savedMenus.ContainsKey(Menu);

    public void SelectMenu(string menu)
    {
        if (ContextMenuLayout.IsMenu(menu))
        {
            Menu = menu;
            Refresh();
        }
    }

    private List<ContextMenuLayoutEntry> Load(string menu) =>
        ContextMenuLayout.WithNewItems(
            menu,
            _savedMenus.TryGetValue(menu, out var saved) ? saved : ContextMenuLayout.DefaultMenu(menu),
            _savedOffers,
            PluginIdsFor(menu));

    /// <summary>The plugin groups a menu can hold: the Recycle Bin's has none.</summary>
    private IEnumerable<string> PluginIdsFor(string menu) =>
        menu == ContextMenuLayout.RecycleBin ? [] : _plugins.Select(group => group.PluginId);

    private sealed record Place(List<ContextMenuLayoutEntry> List, int Index, int Depth, ContextMenuLayoutEntry? Parent);

    private void Refresh()
    {
        var labels = BuiltInLabels(Menu);
        var places = new List<Place>();
        var rows = new List<ContextMenuEditorRow>();
        Walk(_menus[Menu], 0, null);
        _places = places;
        Rows = rows;

        void Walk(List<ContextMenuLayoutEntry> list, int depth, ContextMenuLayoutEntry? parent)
        {
            for (var index = 0; index < list.Count; index++)
            {
                var entry = list[index];
                places.Add(new Place(list, index, depth, parent));
                rows.Add(Describe(entry, depth, labels));
                if (entry.IsSubmenu)
                {
                    Walk(entry.Children ??= [], depth + 1, entry);
                }
            }
        }
    }

    private ContextMenuEditorRow Describe(ContextMenuLayoutEntry entry, int depth, IReadOnlyDictionary<string, ContextMenuEntry> labels)
    {
        var id = entry.Id ?? "";
        labels.TryGetValue(id, out var builtIn);
        if (entry.IsSeparator)
        {
            return new(entry, depth, "Separator", "Divider", "\uE76F");
        }

        if (entry.IsSubmenu)
        {
            return new(entry, depth, entry.Name ?? builtIn?.Label ?? "Menu", "Submenu", builtIn?.IconGlyph ?? ContextMenuIconCatalog.Folder);
        }

        if (entry.Is(ContextMenuLayoutEntry.PluginGroupKind))
        {
            var group = _plugins.FirstOrDefault(candidate => candidate.PluginId == id);
            var detail = group is null ? "Plugin not loaded" : PluginMenuDetail(group);
            return new(entry, depth, group?.Label ?? id, detail, ContextMenuIconCatalog.Folder);
        }

        if (entry.Is(ContextMenuLayoutEntry.PluginCommandKind))
        {
            var item = _plugins.SelectMany(group => group.Items).FirstOrDefault(candidate => candidate.HostCommandId == id);
            return new(entry, depth, item?.Label ?? id, item is null ? "Plugin not loaded" : "Plugin command", ContextMenuIconCatalog.Document);
        }

        if (entry.Is(ContextMenuLayoutEntry.CustomKind) || entry.Is(ContextMenuLayoutEntry.WindowsItemsKind))
        {
            return new(entry, depth, entry.Is(ContextMenuLayoutEntry.CustomKind) ? id : "Windows items", "For a later version", ContextMenuIconCatalog.Document);
        }

        if (builtIn is not null)
        {
            return new(entry, depth, builtIn.Label, "Menu item", builtIn.IconGlyph ?? ContextMenuIconCatalog.GlyphFor(id) ?? ContextMenuIconCatalog.Document);
        }

        var command = AppCommandCatalog.Find(id);
        return new(
            entry,
            depth,
            command?.Label ?? id,
            command?.Group ?? (CommandSurfaceLayout.IsPluginItemId(id) ? "Plugin not loaded" : "Command"),
            ToolbarActionCatalog.Find(id)?.IconGlyph ?? ContextMenuIconCatalog.Document);
    }

    /// <summary>The built-in items of a menu by id, as the builder labels them for the menu's sample.</summary>
    private static Dictionary<string, ContextMenuEntry> BuiltInLabels(string menu)
    {
        var labels = new Dictionary<string, ContextMenuEntry>(StringComparer.Ordinal);
        foreach (var entry in ContextMenuLayout.BuiltIns(menu))
        {
            if (entry.Id is { } id && ContextMenuTasks.Label(id) is { } label)
            {
                labels[id] = new ContextMenuEntry { Id = id, Label = label, IconGlyph = ContextMenuIconCatalog.GlyphFor(id) };
            }
        }
        Add(ContextMenuBuilder.BuildAll(ContextMenuLayout.Sample(menu)));
        foreach (var other in ContextMenuLayout.Menus)
        {
            Add(ContextMenuBuilder.BuildAll(ContextMenuLayout.Sample(other)));
        }

        return labels;

        void Add(IEnumerable<ContextMenuEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry.Kind == ContextMenuKind.Item && entry.Id.Length > 0)
                {
                    labels.TryAdd(entry.Id, entry);
                    Add(entry.Children);
                }
            }
        }
    }

    private Place? PlaceAt(int row) => row >= 0 && row < _places.Count ? _places[row] : null;

    private int RowOf(ContextMenuLayoutEntry entry)
    {
        for (var row = 0; row < Rows.Count; row++)
        {
            if (ReferenceEquals(Rows[row].Entry, entry))
            {
                return row;
            }
        }

        return -1;
    }

    private int Changed(ContextMenuLayoutEntry? select)
    {
        _changed.Add(Menu);
        Refresh();
        return select is null ? -1 : RowOf(select);
    }

    /// <summary>How many submenus deep the entry's own content goes: 0 for anything but a submenu.</summary>
    private static int Height(ContextMenuLayoutEntry entry) =>
        entry.IsSubmenu ? 1 + (entry.Children ?? []).Select(Height).DefaultIfEmpty(0).Max() : 0;

    /// <summary>Whether the entry may sit in a list that is <paramref name="depth"/> submenus deep.</summary>
    private static bool Fits(ContextMenuLayoutEntry entry, int depth) =>
        depth + Height(entry) < ContextMenuLayout.MaxSubmenuDepth;

    /// <summary>Moves the line up among its neighbours, or out above its submenu when it is the first in it. Each
    /// operation answers the line's new row, or -1 when nothing changed.</summary>
    public int MoveUp(int row)
    {
        if (PlaceAt(row) is not { } place)
        {
            return -1;
        }

        var entry = place.List[place.Index];
        if (place.Index > 0)
        {
            place.List.RemoveAt(place.Index);
            place.List.Insert(place.Index - 1, entry);
            return Changed(entry);
        }

        return MoveOut(place, entry, after: false);
    }

    /// <summary>Moves the line down among its neighbours, or out below its submenu when it is the last in it.</summary>
    public int MoveDown(int row)
    {
        if (PlaceAt(row) is not { } place)
        {
            return -1;
        }

        var entry = place.List[place.Index];
        if (place.Index < place.List.Count - 1)
        {
            place.List.RemoveAt(place.Index);
            place.List.Insert(place.Index + 1, entry);
            return Changed(entry);
        }

        return MoveOut(place, entry, after: true);
    }

    /// <summary>Moves the line out of its submenu, to just below it.</summary>
    public int MoveOutOfSubmenu(int row) =>
        PlaceAt(row) is { } place ? MoveOut(place, place.List[place.Index], after: true) : -1;

    private int MoveOut(Place place, ContextMenuLayoutEntry entry, bool after)
    {
        if (place.Parent is null || _places.FirstOrDefault(candidate => ReferenceEquals(candidate.List[candidate.Index], place.Parent)) is not { } parent)
        {
            return -1;
        }

        place.List.RemoveAt(place.Index);
        parent.List.Insert(parent.Index + (after ? 1 : 0), entry);
        return Changed(entry);
    }

    /// <summary>Moves the line into the submenu directly above it, as its last item.</summary>
    public int MoveIntoSubmenuAbove(int row)
    {
        if (PlaceAt(row) is not { Index: > 0 } place
            || place.List[place.Index - 1] is not { IsSubmenu: true } above
            || !Fits(place.List[place.Index], place.Depth + 1))
        {
            return -1;
        }

        var entry = place.List[place.Index];
        place.List.RemoveAt(place.Index);
        (above.Children ??= []).Add(entry);
        return Changed(entry);
    }

    public int Remove(int row)
    {
        if (PlaceAt(row) is not { } place)
        {
            return -1;
        }

        place.List.RemoveAt(place.Index);
        Changed(null);
        return Math.Min(row, Rows.Count - 1);
    }

    /// <summary>Gives a submenu a name. False for any other line and for an empty name.</summary>
    public bool Rename(int row, string? name)
    {
        if (PlaceAt(row) is not { } place
            || place.List[place.Index] is not { IsSubmenu: true } submenu
            || ContextMenuLayout.CleanName(name) is not { } clean)
        {
            return false;
        }

        submenu.Name = clean;
        Changed(submenu);
        return true;
    }

    /// <summary>Whether the line is a submenu, which is the only kind of line with a name the user gives.</summary>
    public bool CanRename(int row) => PlaceAt(row) is { } place && place.List[place.Index].IsSubmenu;

    /// <summary>Adds below the line at <paramref name="afterRow"/>: into a submenu when that line is one, else after
    /// it; at the end of the menu when no line is chosen.</summary>
    private int Insert(int afterRow, ContextMenuLayoutEntry entry)
    {
        if (PlaceAt(afterRow) is not { } place)
        {
            _menus[Menu].Add(entry);
        }
        else if (place.List[place.Index] is { IsSubmenu: true } submenu && Fits(entry, place.Depth + 1))
        {
            (submenu.Children ??= []).Insert(0, entry);
        }
        else if (Fits(entry, place.Depth))
        {
            place.List.Insert(place.Index + 1, entry);
        }
        else
        {
            return -1;
        }

        return Changed(entry);
    }

    public int Add(int afterRow, ContextMenuChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var key = choice.Entry.Key;
        return key is not null && ContextMenuLayout.Flatten(_menus[Menu]).Any(entry => entry.Key == key)
            ? -1
            : Insert(afterRow, choice.Entry.Clone());
    }

    public int AddSeparator(int afterRow) => Insert(afterRow, ContextMenuLayoutEntry.Separator());

    /// <summary>Adds an empty submenu with the name. It is kept on Save only once it holds an item.</summary>
    public int AddSubmenu(int afterRow, string? name) =>
        ContextMenuLayout.CleanName(name) is { } clean
            ? Insert(afterRow, ContextMenuLayoutEntry.Submenu(null, clean, []))
            : -1;

    /// <summary>Puts the menu being edited back to the default one.</summary>
    public void Reset() => Reset(Menu);

    public void ResetAll()
    {
        foreach (var menu in ContextMenuLayout.Menus)
        {
            Reset(menu);
        }
    }

    private void Reset(string menu)
    {
        _changed.Remove(menu);
        _savedMenus.Remove(menu);
        _savedOffers.RemoveAll(key => key.StartsWith(menu + "|", StringComparison.Ordinal));
        _menus[menu] = ContextMenuLayout.WithNewItems(menu, ContextMenuLayout.DefaultMenu(menu), [], PluginIdsFor(menu));
        if (menu == Menu)
        {
            Refresh();
        }
    }

    /// <summary>
    /// What can be added to the menu being edited and is not in it: its built-in items, the app's commands that do not
    /// act on the selection, and the plugins' groups and commands. In that order, each by name.
    /// </summary>
    public IReadOnlyList<ContextMenuChoice> Choices()
    {
        var present = ContextMenuLayout.Flatten(_menus[Menu]).Select(entry => entry.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var labels = BuiltInLabels(Menu);
        var choices = new List<ContextMenuChoice>();

        choices.AddRange(ContextMenuLayout.BuiltIns(Menu)
            .Where(entry => entry.Is(ContextMenuLayoutEntry.CommandKind)
                && entry.Id is { } id
                && !present.Contains(id)
                && ContextMenuLayout.CanAppear(Menu, id))
            .Select(entry => new ContextMenuChoice(entry.Clone(), labels.TryGetValue(entry.Id!, out var item) ? item.Label : entry.Id!, "Menu item"))
            .OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase));

        choices.AddRange(AppCommandCatalog.All
            .Where(command => !present.Contains(command.Id)
                && !ContextMenuLayout.IsBuiltInItem(command.Id)
                && ContextMenuLayout.IsMenuAppCommand(command.Id))
            .OrderBy(command => command.Group, StringComparer.Ordinal)
            .ThenBy(command => command.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(command => new ContextMenuChoice(ContextMenuLayoutEntry.Command(command.Id), command.Label, command.Group)));

        if (Menu != ContextMenuLayout.RecycleBin)
        {
            foreach (var group in _plugins)
            {
                if (!present.Contains(ContextMenuLayout.PluginGroupPrefix + group.PluginId))
                {
                    choices.Add(new ContextMenuChoice(
                        ContextMenuLayoutEntry.PluginGroup(group.PluginId), group.Label, PluginMenuDetail(group)));
                }

                choices.AddRange(group.Items
                    .Where(item => !present.Contains(item.HostCommandId) && CommandSurfaceLayout.IsPluginItemId(item.HostCommandId))
                    .Select(item => new ContextMenuChoice(
                        new ContextMenuLayoutEntry { Kind = ContextMenuLayoutEntry.PluginCommandKind, Id = item.HostCommandId },
                        item.Label,
                        group.Label)));
            }
        }

        return choices;
    }

    private string PluginMenuDetail(PluginContextMenuGroup group) =>
        _plugins.Any(other => other.Label == group.Label && other.PluginId != group.PluginId)
            ? $"Plugin menu · {group.PluginName}"
            : "Plugin menu";

    /// <summary>What the menu is shown for in <see cref="Preview"/>.</summary>
    public string PreviewCaption => Menu switch
    {
        ContextMenuLayout.File => "As it shows for a .txt file",
        ContextMenuLayout.Folder => "As it shows for a folder",
        ContextMenuLayout.Several => "As it shows for three items",
        ContextMenuLayout.Background => "As it shows for empty space",
        _ => "As it shows in the Recycle Bin",
    };

    /// <summary>
    /// The menu being edited as it would show for its sample, one line for each item: submenu items indented, a line
    /// of dashes for a separator, and "(greyed out)" after an item its rule disables there.
    /// </summary>
    public IReadOnlyList<string> Preview()
    {
        var sample = ContextMenuLayout.Sample(Menu, Menu == ContextMenuLayout.RecycleBin ? [] : _plugins);
        var layout = CommandSurfaceLayout.CreateDefault();
        ApplyTo(layout);
        var lines = new List<string>();
        Write(ContextMenuBuilder.Build(sample, layout), 0);
        return lines;

        void Write(IEnumerable<ContextMenuEntry> entries, int depth)
        {
            foreach (var entry in entries)
            {
                var indent = new string(' ', depth * 4);
                if (entry.Kind == ContextMenuKind.Divider)
                {
                    lines.Add(indent + "────────");
                    continue;
                }

                var more = entry.Children.Count > 0 ? "  ›" : "";
                var off = entry.Disabled || entry.UnavailableReason is not null ? "  (greyed out)" : "";
                lines.Add(indent + entry.Label + more + off);
                if (entry.Id != "ctx-open-with")
                {
                    Write(entry.Children, depth + 1);
                }
            }
        }
    }

    /// <summary>
    /// Writes the menus into <paramref name="layout"/>: a changed menu with every item it was offered, a reset one as
    /// the default (nothing saved for it), and an untouched one as it was loaded.
    /// </summary>
    public void ApplyTo(CommandSurfaceLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var menus = new Dictionary<string, List<ContextMenuLayoutEntry>>(StringComparer.Ordinal);
        var offers = new List<string>();
        foreach (var menu in ContextMenuLayout.Menus)
        {
            var prefix = menu + "|";
            if (_changed.Contains(menu))
            {
                if (ContextMenuLayout.Normalize(menu, _menus[menu]) is not { } usable)
                {
                    // Everything was removed: a menu cannot be empty, so it is the default one.
                    continue;
                }

                menus[menu] = usable;
                offers.AddRange(_savedOffers.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)));
                // Use the arrangement the editor opened with even if every new group was just removed.
                var defaults = _savedMenus.TryGetValue(menu, out var original)
                    ? ContextMenuLayout.DefaultsForSavedMenu(menu, original, _savedOffers)
                    : ContextMenuLayout.DefaultMenu(menu);
                offers.AddRange(ContextMenuLayout.Flatten(defaults)
                    .Select(entry => entry.Key).OfType<string>()
                    .Concat(PluginIdsFor(menu).Select(id => ContextMenuLayout.PluginGroupPrefix + id))
                    .Select(key => ContextMenuLayout.OfferKey(menu, key)));
            }
            else if (_savedMenus.TryGetValue(menu, out var saved))
            {
                menus[menu] = ContextMenuLayout.Copy(saved);
                offers.AddRange(_savedOffers.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)));
            }
        }

        layout.ContextMenus = menus;
        layout.OfferedMenuItems = [.. offers.Distinct(StringComparer.Ordinal)];
    }
}
