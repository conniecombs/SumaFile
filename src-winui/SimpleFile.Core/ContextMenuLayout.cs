using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>One entry of a right-click menu's saved arrangement (<see cref="ContextMenuLayout"/>).</summary>
public sealed class ContextMenuLayoutEntry
{
    /// <summary>A built-in menu item by its id (<c>ctx-rename</c>), or an app command by its command id.</summary>
    public const string CommandKind = "command";
    public const string SeparatorKind = "separator";

    /// <summary>A submenu: a built-in one by its id (<c>ctx-tools-menu</c>), or one of the user's own with a name.</summary>
    public const string SubmenuKind = "submenu";

    /// <summary>A plugin's whole group, by plugin id.</summary>
    public const string PluginGroupKind = "plugin-group";

    /// <summary>One plugin command, by its host command id.</summary>
    public const string PluginCommandKind = "plugin-command";

    /// <summary>One of the user's own commands, by its id. Reserved: kept in a layout, shown by a later version.</summary>
    public const string CustomKind = "custom";

    /// <summary>Where Windows' own items go. Reserved: kept in a layout, shown by a later version.</summary>
    public const string WindowsItemsKind = "windows-items";

    public string Kind { get; set; } = CommandKind;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Id { get; set; }

    /// <summary>The name the user gave a submenu; null for a built-in submenu that keeps its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ContextMenuLayoutEntry>? Children { get; set; }

    [JsonIgnore]
    public bool IsSeparator => Is(SeparatorKind);

    [JsonIgnore]
    public bool IsSubmenu => Is(SubmenuKind);

    public bool Is(string kind) => string.Equals(Kind, kind, StringComparison.OrdinalIgnoreCase);

    public static ContextMenuLayoutEntry Command(string id) => new() { Kind = CommandKind, Id = id };

    public static ContextMenuLayoutEntry Separator() => new() { Kind = SeparatorKind };

    public static ContextMenuLayoutEntry Submenu(string? id, string? name, IEnumerable<ContextMenuLayoutEntry> children) =>
        new() { Kind = SubmenuKind, Id = id, Name = name, Children = [.. children] };

    public static ContextMenuLayoutEntry PluginGroup(string pluginId) => new() { Kind = PluginGroupKind, Id = pluginId };

    public ContextMenuLayoutEntry Clone() => new()
    {
        Kind = Kind,
        Id = Id,
        Name = Name,
        Children = Children?.Select(child => child.Clone()).ToList(),
    };

    /// <summary>The key two entries share when they are the same item: its kind and id. Null for a separator and
    /// for a submenu of the user's own, of which there may be many.</summary>
    internal string? Key => IsSeparator || string.IsNullOrEmpty(Id)
        ? null
        : Is(PluginGroupKind) ? ContextMenuLayout.PluginGroupPrefix + Id
        : Id;
}

/// <summary>
/// The arrangement of the five right-click menus. <see cref="ContextMenuBuilder"/> still builds every item with its
/// rules; a layout only says which of them show, in what order and under which submenus. The default layout of each
/// menu is the menu the builder makes by itself.
/// </summary>
public static class ContextMenuLayout
{
    public const string File = "file";
    public const string Folder = "folder";
    public const string Several = "several";
    public const string Background = "background";
    public const string RecycleBin = "recycle-bin";

    public const int MaxSubmenuDepth = 3;
    public const int MaxNameLength = 60;

    /// <summary>The id the builder gives a plugin's group, before the plugin's id.</summary>
    public const string PluginGroupPrefix = "ctx-plugin-menu:";

    /// <summary>The id an app command carries as a menu item; <see cref="CommandAliasCatalog"/> routes it.</summary>
    public const string AppCommandPrefix = "overflow-";

    /// <summary>The id of a submenu of the user's own in a built menu.</summary>
    public const string UserSubmenuId = "ctx-user-menu";

    public static IReadOnlyList<string> Menus { get; } = [File, Folder, Several, Background, RecycleBin];

    /// <summary>Built-in items whose children are found when the menu opens: each stays one item.</summary>
    private static readonly HashSet<string> WholeItems = new(StringComparer.Ordinal)
    {
        "ctx-open-with", "ctx-paste-as", "ctx-workflows-menu",
    };

    /// <summary>Built-in items the builder never shows in a menu that otherwise holds them.</summary>
    private static readonly Dictionary<string, string[]> NeverShown = new(StringComparer.Ordinal)
    {
        [Folder] = ["ctx-open-with", "ctx-view-archive", "ctx-extract-folder", "ctx-extract", "ctx-extract-to"],
        [Several] = ["ctx-go-to-target"],
    };

    // The command catalog also covers older custom layouts and items no longer on the default menu.
    private static readonly Lazy<Dictionary<string, List<ContextMenuLayoutEntry>>> Catalog = new(() =>
        Menus.ToDictionary(menu => menu, menu => FromBuilt(ContextMenuBuilder.BuildAll(Sample(menu))), StringComparer.Ordinal));

    private static readonly Lazy<Dictionary<string, List<ContextMenuLayoutEntry>>> Defaults = new(() =>
        Menus.ToDictionary(menu => menu, menu => ContextMenuTasks.Default(menu, Catalog.Value[menu]), StringComparer.Ordinal));

    public static bool IsMenu(string? menu) => menu is not null && Menus.Contains(menu, StringComparer.Ordinal);

    public static string Label(string menu) => menu switch
    {
        File => "One file",
        Folder => "One folder",
        Several => "Several items",
        Background => "Empty space",
        RecycleBin => "Recycle Bin",
        _ => menu,
    };

    /// <summary>Which of the five menus the builder makes for the request.</summary>
    public static string MenuFor(ContextMenuRequest request) =>
        request.InRecycleBin ? RecycleBin
        : request.SelectionCount == 0 ? Background
        : request.SelectionCount > 1 ? Several
        : request.SelectedIsDirectory ? Folder
        : File;

    /// <summary>A request that opens the menu, for the default layout and for the editor's preview.</summary>
    public static ContextMenuRequest Sample(string menu, IReadOnlyList<PluginContextMenuGroup>? plugins = null) => menu switch
    {
        RecycleBin => new ContextMenuRequest { InRecycleBin = true, SelectionCount = 1, AllSelectedAreFiles = true },
        Background => new ContextMenuRequest { PluginMenus = plugins ?? [] },
        Several => new ContextMenuRequest { SelectionCount = 3, AllSelectedAreFiles = true, PluginMenus = plugins ?? [] },
        Folder => new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsDirectory = true,
            HasFolderSelection = true,
            FolderSelectionCount = 1,
            SelectedDirectoryPath = @"C:\Folder",
            PluginMenus = plugins ?? [],
        },
        _ => new ContextMenuRequest
        {
            SelectionCount = 1,
            AllSelectedAreFiles = true,
            SelectedExtension = ".txt",
            PluginMenus = plugins ?? [],
        },
    };

    /// <summary>The menu as the builder makes it by itself, as a layout. A fresh copy each time.</summary>
    public static List<ContextMenuLayoutEntry> DefaultMenu(string menu) =>
        Defaults.Value.TryGetValue(menu, out var entries) ? Copy(entries) : [];

    public static List<ContextMenuLayoutEntry> Copy(IEnumerable<ContextMenuLayoutEntry> entries) =>
        entries.Select(entry => entry.Clone()).ToList();

    /// <summary>Whether a built-in item (or built-in submenu) may be put in the menu: the builder shows it there.</summary>
    public static bool CanAppear(string menu, string id) =>
        BuiltInIds(menu).Contains(id)
        && !(NeverShown.TryGetValue(menu, out var never) && never.Contains(id, StringComparer.Ordinal));

    /// <summary>Whether the id is a built-in menu item or submenu of any menu.</summary>
    public static bool IsBuiltInItem(string id) => Menus.Any(menu => BuiltInIds(menu).Contains(id));

    /// <summary>Whether an app command may be added to a menu: a known command that does not act on the selection.
    /// One that does is offered only through its built-in item, which carries the rules of when it can run.</summary>
    public static bool IsMenuAppCommand(string id) =>
        AppCommandCatalog.Find(id) is not null && !AppCommandCatalog.ActsOnSelection(id);

    internal static IEnumerable<ContextMenuLayoutEntry> BuiltIns(string menu) =>
        Flatten(Catalog.Value[menu]).Concat(Flatten(Defaults.Value[menu])).DistinctBy(entry => entry.Key);

    private static readonly Lazy<Dictionary<string, HashSet<string>>> BuiltInIdSets = new(() =>
        Menus.ToDictionary(
            menu => menu,
            menu => BuiltIns(menu).Select(entry => entry.Key).OfType<string>().ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal));

    private static HashSet<string> BuiltInIds(string menu) =>
        BuiltInIdSets.Value.TryGetValue(menu, out var ids) ? ids : [];

    public static IEnumerable<ContextMenuLayoutEntry> Flatten(IEnumerable<ContextMenuLayoutEntry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            foreach (var child in Flatten(entry.Children ?? []))
            {
                yield return child;
            }
        }
    }

    private static List<ContextMenuLayoutEntry> FromBuilt(IEnumerable<ContextMenuEntry> built)
    {
        var entries = new List<ContextMenuLayoutEntry>();
        foreach (var item in built)
        {
            if (item.Kind == ContextMenuKind.Divider)
            {
                entries.Add(ContextMenuLayoutEntry.Separator());
            }
            else if (item.Id.StartsWith(PluginGroupPrefix, StringComparison.Ordinal))
            {
                // A plugin's group is not part of the default: it is put at its place when the menu is built.
            }
            else if (item.Children.Count > 0 && !WholeItems.Contains(item.Id))
            {
                entries.Add(ContextMenuLayoutEntry.Submenu(item.Id, null, FromBuilt(item.Children)));
            }
            else
            {
                entries.Add(ContextMenuLayoutEntry.Command(item.Id));
            }
        }

        return entries;
    }

    /// <summary>
    /// A saved menu made fit to use, or null when nothing usable is left, which means the default. Unknown kinds and
    /// ids, duplicates and empty submenus are dropped, a submenu nested deeper than <see cref="MaxSubmenuDepth"/>
    /// gives its items to the one above, and separators at an end or next to another go.
    /// </summary>
    public static List<ContextMenuLayoutEntry>? Normalize(string menu, IEnumerable<ContextMenuLayoutEntry>? entries)
    {
        if (!IsMenu(menu) || entries is null)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = NormalizeLevel(entries, 1, seen);
        return Flatten(normalized).Any(entry => !entry.IsSeparator && !entry.IsSubmenu) ? normalized : null;
    }

    private static List<ContextMenuLayoutEntry> NormalizeLevel(
        IEnumerable<ContextMenuLayoutEntry?> entries, int depth, HashSet<string> seen)
    {
        var level = new List<ContextMenuLayoutEntry>();
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                continue;
            }

            var id = (entry.Id ?? "").Trim();
            if (entry.IsSeparator)
            {
                level.Add(ContextMenuLayoutEntry.Separator());
            }
            else if (entry.IsSubmenu)
            {
                // A built-in submenu is named once; a submenu of the user's own has a name instead of an id.
                var builtIn = id.Length > 0 && IsBuiltInItem(id);
                if (builtIn && !seen.Add(id))
                {
                    continue;
                }

                var children = NormalizeLevel(entry.Children ?? [], depth + 1, seen);
                if (depth >= MaxSubmenuDepth)
                {
                    level.AddRange(children);
                    continue;
                }

                var name = CleanName(entry.Name);
                if (children.Any(child => !child.IsSeparator) && (builtIn || name is not null))
                {
                    level.Add(ContextMenuLayoutEntry.Submenu(builtIn ? id : null, name, children));
                }
            }
            else if (IsKnown(entry, id) && seen.Add(entry.Is(ContextMenuLayoutEntry.PluginGroupKind) ? PluginGroupPrefix + id : id))
            {
                level.Add(new ContextMenuLayoutEntry { Kind = entry.Kind.ToLowerInvariant(), Id = id });
            }
        }

        return TrimSeparators(level);
    }

    private static bool IsKnown(ContextMenuLayoutEntry entry, string id)
    {
        if (id.Length is 0 or > 200)
        {
            return entry.Is(ContextMenuLayoutEntry.WindowsItemsKind);
        }

        if (entry.Is(ContextMenuLayoutEntry.CommandKind))
        {
            // A plugin's app command stays while its plugin is absent, as on the toolbar.
            return IsBuiltInItem(id) || IsMenuAppCommand(id) || CommandSurfaceLayout.IsPluginItemId(id);
        }

        if (entry.Is(ContextMenuLayoutEntry.PluginGroupKind))
        {
            return CommandSurfaceLayout.IsPluginItemId($"plugin:{id}:x");
        }

        if (entry.Is(ContextMenuLayoutEntry.PluginCommandKind))
        {
            return CommandSurfaceLayout.IsPluginItemId(id);
        }

        return entry.Is(ContextMenuLayoutEntry.CustomKind) || entry.Is(ContextMenuLayoutEntry.WindowsItemsKind);
    }

    public static string? CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean.Length > MaxNameLength ? clean[..MaxNameLength].TrimEnd() : clean;
    }

    private static List<ContextMenuLayoutEntry> TrimSeparators(List<ContextMenuLayoutEntry> level)
    {
        var trimmed = new List<ContextMenuLayoutEntry>(level.Count);
        foreach (var entry in level)
        {
            if (entry.IsSeparator && (trimmed.Count == 0 || trimmed[^1].IsSeparator))
            {
                continue;
            }

            trimmed.Add(entry);
        }

        while (trimmed.Count > 0 && trimmed[^1].IsSeparator)
        {
            trimmed.RemoveAt(trimmed.Count - 1);
        }

        return trimmed;
    }

    /// <summary>The key under which <see cref="CommandSurfaceLayout.OfferedMenuItems"/> notes that a menu was offered
    /// an item: the item is not put into that menu's saved layout again.</summary>
    public static string OfferKey(string menu, string itemKey) => menu + "|" + itemKey;

    // Older custom menus must keep their Tools placement and their removed commands. Use the existing
    // offer history to recognize a task layout even after its groups have been removed in the editor.
    internal static List<ContextMenuLayoutEntry> DefaultsForSavedMenu(
        string menu, IEnumerable<ContextMenuLayoutEntry> saved, IReadOnlyCollection<string> offered)
    {
        var grouped = Defaults.Value[menu];
        return grouped.Any(item => item.Id is { } id && ContextMenuTasks.Label(id) != null &&
                    offered.Contains(OfferKey(menu, id))) ||
            Flatten(saved).Any(item => item.Id is { } id && ContextMenuTasks.Label(id) != null)
            ? grouped : Catalog.Value[menu];
    }

    /// <summary>
    /// The saved menu with the items it has never been offered put at their default places: a built-in item a newer
    /// version added, and a plugin's group among <paramref name="pluginGroups"/> (plugin ids, in the builder's order).
    /// An item in <paramref name="offered"/> that the layout no longer holds was removed by the user and stays out.
    /// </summary>
    public static List<ContextMenuLayoutEntry> WithNewItems(
        string menu,
        IEnumerable<ContextMenuLayoutEntry> saved,
        IReadOnlyCollection<string> offered,
        IEnumerable<string> pluginGroups)
    {
        var layout = Copy(saved);
        var present = Flatten(layout).Select(entry => entry.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool IsNew(string key) => !present.Contains(key) && !offered.Contains(OfferKey(menu, key));

        AddNewBuiltIns(layout, DefaultsForSavedMenu(menu, layout, offered), parent: null);

        // Use the last task group that remains in this layout, including older layouts with just Archive or Tools.
        string? after = new[] { "ctx-workflows-menu", "ctx-more-actions-menu", "ctx-archive-menu", "ctx-tools-menu" }
            .FirstOrDefault(present.Contains);
        foreach (var pluginId in pluginGroups)
        {
            var key = PluginGroupPrefix + pluginId;
            if (!IsNew(key))
            {
                // A group already placed is where the next new one goes after.
                after = present.Contains(key) ? key : after;
                continue;
            }

            InsertAfter(layout, ContextMenuLayoutEntry.PluginGroup(pluginId), after, parent: null);
            present.Add(key);
            after = key;
        }

        return layout;

        void AddNewBuiltIns(List<ContextMenuLayoutEntry> into, List<ContextMenuLayoutEntry> defaults, string? parent)
        {
            string? previous = null;
            foreach (var entry in defaults)
            {
                if (entry.Key is not { } key)
                {
                    continue;
                }

                if (IsNew(key))
                {
                    // With its whole default content when it is a submenu.
                    var added = entry.Clone();
                    added.Children = added.Children?.Where(child => child.Key is not { } childKey || IsNew(childKey)).ToList();
                    // Regrouping existing commands must not add empty headings to a saved layout.
                    if (added.Children is { } remaining && remaining.All(child => child.IsSeparator)) continue;
                    InsertAfter(into, added, previous, parent);
                    foreach (var inside in Flatten([added]))
                    {
                        if (inside.Key is { } insideKey)
                        {
                            present.Add(insideKey);
                        }
                    }
                }
                else if (entry.IsSubmenu && entry.Children is { } children && present.Contains(key))
                {
                    AddNewBuiltIns(into, children, key);
                }

                previous = key;
            }
        }
    }

    /// <summary>Puts the entry after the one with the key <paramref name="after"/> wherever that is; else at the
    /// end of the submenu <paramref name="parent"/>; else at the end of the menu.</summary>
    private static void InsertAfter(List<ContextMenuLayoutEntry> layout, ContextMenuLayoutEntry entry, string? after, string? parent)
    {
        if (after is not null && FindList(layout, after) is { } found)
        {
            found.List.Insert(found.Index + 1, entry);
            return;
        }

        if (parent is not null
            && Flatten(layout).FirstOrDefault(candidate => candidate.IsSubmenu && candidate.Key == parent) is { } submenu)
        {
            (submenu.Children ??= []).Add(entry);
            return;
        }

        layout.Add(entry);
    }

    private static (List<ContextMenuLayoutEntry> List, int Index)? FindList(List<ContextMenuLayoutEntry> entries, string key)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Key == key)
            {
                return (entries, index);
            }

            if (entries[index].Children is { } children && FindList(children, key) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Lays out the items the builder made (<paramref name="built"/>, every item with its rules, hidden ones too) as
    /// the layout says. An item the builder did not make for this request is left out; one it hid stays hidden and
    /// one it greyed out stays greyed out. <see cref="ContextMenuBuilder.VisibleEntries"/> then drops what is hidden,
    /// empty submenus and stray separators.
    /// </summary>
    public static List<ContextMenuEntry> Arrange(
        IReadOnlyList<ContextMenuEntry> built,
        string menu,
        IEnumerable<ContextMenuLayoutEntry>? saved,
        IReadOnlyCollection<string> offered)
    {
        var byId = new Dictionary<string, ContextMenuEntry>(StringComparer.Ordinal);
        var pluginGroups = new List<string>();
        Index(built);
        var layout = saved is null && pluginGroups.Count == 0
            ? Defaults.Value[menu]
            : WithNewItems(menu, saved ?? Defaults.Value[menu], offered, pluginGroups);
        return Lay(layout);

        void Index(IEnumerable<ContextMenuEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry.Kind == ContextMenuKind.Divider || entry.Id.Length == 0)
                {
                    continue;
                }

                byId.TryAdd(entry.Id, entry);
                if (entry.Id.StartsWith(PluginGroupPrefix, StringComparison.Ordinal))
                {
                    pluginGroups.Add(entry.Id[PluginGroupPrefix.Length..]);
                }

                if (!WholeItems.Contains(entry.Id))
                {
                    Index(entry.Children);
                }
            }
        }

        List<ContextMenuEntry> Lay(IEnumerable<ContextMenuLayoutEntry> entries)
        {
            var laid = new List<ContextMenuEntry>();
            foreach (var entry in entries)
            {
                var id = entry.Id ?? "";
                if (entry.IsSeparator)
                {
                    laid.Add(new ContextMenuEntry { Kind = ContextMenuKind.Divider });
                }
                else if (entry.IsSubmenu)
                {
                    byId.TryGetValue(id, out var own);
                    var label = ContextMenuTasks.Label(id);
                    var children = Lay(entry.Children ?? []);
                    if (children.Count == 0) continue;
                    laid.Add(new ContextMenuEntry
                    {
                        Id = own?.Id ?? (label is null ? UserSubmenuId : id),
                        Label = entry.Name ?? own?.Label ?? label ?? "Menu",
                        IconGlyph = own?.IconGlyph ?? ContextMenuIconCatalog.GlyphFor(id),
                        Children = children,
                    });
                }
                else if (entry.Is(ContextMenuLayoutEntry.PluginGroupKind))
                {
                    if (byId.TryGetValue(PluginGroupPrefix + id, out var group))
                    {
                        laid.Add(group);
                    }
                }
                else if (entry.Is(ContextMenuLayoutEntry.CommandKind) || entry.Is(ContextMenuLayoutEntry.PluginCommandKind))
                {
                    if (byId.TryGetValue(id, out var item))
                    {
                        laid.Add(item);
                    }
                    else if (entry.Is(ContextMenuLayoutEntry.CommandKind) && !IsBuiltInItem(id) && IsMenuAppCommand(id))
                    {
                        var command = AppCommandCatalog.Find(id)!;
                        laid.Add(new ContextMenuEntry
                        {
                            Id = AppCommandPrefix + command.Id,
                            Label = command.Label,
                            Shortcut = command.Shortcut,
                            IconGlyph = ToolbarActionCatalog.Find(command.Id)?.IconGlyph,
                        });
                    }
                }
            }

            return laid;
        }
    }
}
