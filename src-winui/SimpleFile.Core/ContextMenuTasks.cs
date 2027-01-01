namespace SimpleFile.Core;

/// <summary>
/// The starting arrangement in both the menu editor and the file list. Commands still come from
/// ContextMenuBuilder, including the ones only offered in the editor or in a saved layout.
/// </summary>
internal static class ContextMenuTasks
{
    internal static string? Label(string id) => id switch
    {
        "ctx-clipboard-menu" => "Clipboard",
        "ctx-paste-options-menu" => "Paste as",
        "ctx-organize-menu" => "Organize",
        "ctx-more-actions-menu" => "More actions",
        "ctx-storage-menu" => "Storage",
        "ctx-workflows-menu" => "Workflows",
        _ => null,
    };

    internal static List<ContextMenuLayoutEntry> Default(string menu, List<ContextMenuLayoutEntry> catalog)
    {
        if (menu == ContextMenuLayout.RecycleBin) return catalog;

        // Reuse complete groups like Archive and New, including their contextual children.
        var items = ContextMenuLayout.Flatten(catalog).Where(item => item.Id != null)
            .ToDictionary(item => item.Id!, StringComparer.Ordinal);
        ContextMenuLayoutEntry Item(string id) => items["ctx-" + id];
        static ContextMenuLayoutEntry Group(string id, params ContextMenuLayoutEntry[] children) =>
            ContextMenuLayoutEntry.Submenu("ctx-" + id + "-menu", null, children);
        static ContextMenuLayoutEntry[] Include(bool applies, params ContextMenuLayoutEntry[] entries) =>
            applies ? entries : [];
        static ContextMenuLayoutEntry Divider() => ContextMenuLayoutEntry.Separator();
        var workflows = ContextMenuLayoutEntry.Command("ctx-workflows-menu");

        if (menu == ContextMenuLayout.Background)
        {
            return
            [
                items["overflow-new"], Item("paste"),
                Group("paste-options", Item("paste-as-file"), Divider(), Item("paste-as")),
                Divider(),
                Item("refresh"),
                Group("storage", Item("space-map"), Item("cleanup"), Item("duplicates")),
                Group("tools", Item("file-parts"), Item("checksums"), Item("export-file-list"), Item("collections"),
                    Divider(), Item("workflows"), Item("marketplace"),
                    Divider(), Item("terminal"), Item("powershell-admin")),
                workflows,
                Divider(),
                Item("windows-menu"), Item("folder-info"),
            ];
        }

        var single = menu != ContextMenuLayout.Several;
        var folder = menu == ContextMenuLayout.Folder;
        return
        [
            .. Include(single, Item("open")),
            .. Include(menu == ContextMenuLayout.File, Item("open-with")),
            .. Include(folder, Item("open-tab"), Item("open-other-pane")),
            .. Include(single, Item("go-to-target"), Item("preview"), Divider()),
            Item("cut"), Item("copy"), Item("paste"),
            Group("clipboard", Item("copy-path"), Item("paste-as-file"), Divider(), Item("paste-as")),
            Item("send-to-menu"),
            Divider(),
            Item(single ? "rename" : "advanced-rename"), Item("delete-recycle"),
            Divider(),
            Group("organize", [
                .. Include(folder, Item("bookmark")),
                .. Include(single, Item("create-shortcut"), Divider(), Item("advanced-rename")),
                Item("edit-metadata"), Item("collection-add"), Item("collection-remove"),
                Item("rate-files"), Item("color-label"),
            ]),
            Item("archive-menu"),
            Group("more-actions", [
                .. Include(!folder, Item("compare")),
                .. Include(menu == ContextMenuLayout.File, Item("view-file")),
                Item("file-parts"), Item("checksums"), Item("export-file-list"),
                .. Include(!single, Item("folder-metrics")),
                Divider(), Item("terminal"), Item("powershell-admin"), Item("windows-menu"),
                Divider(), Item("delete-permanent"),
            ]),
            workflows,
            .. Include(single, Divider(), Item("info")),
        ];
    }

    /// <summary>
    /// Shorten the built-in groups at open time. Never rewrite a user's saved order, custom submenus
    /// or the older layouts that have none of these groups.
    /// </summary>
    internal static IEnumerable<ContextMenuEntry> Present(IReadOnlyList<ContextMenuEntry> entries)
    {
        if (!entries.Any(item => Label(item.Id) != null)) return entries;
        return entries.Where(item => item.Id != "ctx-paste" || !item.Disabled).Select(Compact);
    }

    private static ContextMenuEntry Compact(ContextMenuEntry entry)
    {
        switch (entry.Id)
        {
            case "ctx-clipboard-menu":
            case "ctx-paste-options-menu":
                return Clipboard(entry);
            case "ctx-send-to-menu":
                var targets = entry.Children.Where(child => !child.Disabled || child.Id is not
                    ("ctx-copy-to-pane" or "ctx-move-to-pane" or "ctx-compare-to-pane" or "ctx-sync-folders")).ToList();
                if (entry.Label == "Send to" && targets is [{ Id: "ctx-transfer-to" }])
                {
                    return targets[0] with { IconGlyph = entry.IconGlyph };
                }
                return WithChildren(entry, targets);
            case "ctx-more-actions-menu":
            case "ctx-archive-menu":
                return WithChildren(entry, entry.Children.Where(child => !child.Disabled ||
                    child.Id is not ("ctx-compare" or "ctx-folder-metrics" or "ctx-unpack")).ToList());
            case "ctx-advanced-rename":
                return entry with { IconGlyph = ContextMenuIconCatalog.Rename };
            default:
                return entry;
        }
    }

    private static ContextMenuEntry Clipboard(ContextMenuEntry entry)
    {
        // Paste as stays one movable unit in Settings. Expand its applicable links just one level deep.
        var selection = entry.Id == "ctx-clipboard-menu";
        var choices = new List<ContextMenuEntry>();
        foreach (var child in ContextMenuBuilder.VisibleEntries(entry.Children))
        {
            if (child.Id != "ctx-paste-as")
            {
                choices.Add(child);
                continue;
            }

            foreach (var link in child.Children)
                choices.Add(selection ? link with { Label = "Paste as " + link.Label.ToLowerInvariant() } : link);
        }

        if (!selection && entry.Label == "Paste as" && choices is [{ Id: "ctx-paste-as-file" }]) return choices[0];
        return WithChildren(entry, choices);
    }

    private static ContextMenuEntry WithChildren(ContextMenuEntry entry, List<ContextMenuEntry> children) =>
        entry with { Children = children, Hidden = entry.Hidden || children.Count == 0 };
}
