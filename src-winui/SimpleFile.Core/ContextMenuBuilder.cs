namespace SimpleFile.Core;

public enum ContextMenuKind
{
    Item,
    Divider,
}

public sealed record ContextMenuEntry
{
    public ContextMenuKind Kind { get; init; } = ContextMenuKind.Item;
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Shortcut { get; init; }
    public string? IconGlyph { get; init; }
    public string? CommandParameter { get; init; }
    public bool Disabled { get; init; }
    public bool Hidden { get; init; }

    /// <summary>
    /// Why the item does nothing here, or null. An item with a reason is shown dimmed but enabled, with the reason as its
    /// tooltip and in the status bar when clicked: a disabled item shows no tooltip.
    /// </summary>
    public string? UnavailableReason { get; init; }
    public IReadOnlyList<ContextMenuEntry> Children { get; init; } = [];
}

public sealed record PluginContextMenuGroup(string PluginId, string Label, IReadOnlyList<PluginContextMenuItem> Items)
{
    public string PluginName { get; init; } = PluginId;
}

public sealed record PluginContextMenuItem(string HostCommandId, string Label, string When);

public sealed class ContextMenuRequest
{
    public int SelectionCount { get; init; }
    public bool HasClipboard { get; init; }
    public bool DualPaneEnabled { get; init; }
    public bool PanesLinked { get; init; }
    public bool WindowsMenuAvailable { get; init; }
    public PaneId MenuPane { get; init; } = PaneId.Primary;
    public bool OtherPaneHasPath { get; init; }
    public string? OtherPanePath { get; init; }
    public string? ConnectionName { get; init; }
    public IReadOnlyList<Workflow> Workflows { get; init; } = [];
    public bool SelectedIsDirectory { get; init; }
    public string? SelectedDirectoryPath { get; init; }
    public bool HasFolderSelection { get; init; }
    public int FolderSelectionCount { get; init; }
    public bool AllSelectedAreFiles { get; init; }
    public bool OtherPaneHasSelectedFile { get; init; }

    /// <summary>The selected items are inside an archive, where only one folder can be unpacked at a time.</summary>
    public bool SelectionInsideArchive { get; init; }

    /// <summary>The selected items lie in different folders (search results), which are not unpacked together.</summary>
    public bool SelectionInSeveralFolders { get; init; }
    public bool SelectedIsArchive { get; init; }
    public string? ArchiveExtractFolderName { get; init; }
    public string? SelectedExtension { get; init; }
    public IReadOnlyList<OpenWithApplication> OpenWithApplications { get; init; } = [];
    public IReadOnlyCollection<string> OverflowedToolbarIds { get; init; } = [];
    public IReadOnlyList<string> ToolbarActionOrder { get; init; } = [];
    public string ToolbarDisplayMode { get; init; } = ToolbarActionCatalog.IconOnlyDisplayMode;
    public bool InRecycleBin { get; init; }
    public bool InCollection { get; init; }

    /// <summary>The link kind of the one selected item (<c>junction</c>, <c>symbolic-file</c>…), or null.</summary>
    public string? SelectedLinkKind { get; init; }

    /// <summary>Whether the one selected link's target is there (<c>ok</c>, <c>broken</c>, <c>not-checked</c>), or null.</summary>
    public string? SelectedLinkState { get; init; }

    /// <summary>Whether the clipboard holds copied items (not cut ones); true when only another program's copy is known.</summary>
    public bool ClipboardIsCopy { get; init; } = true;

    /// <summary>Why Paste as hard link fits none of the copied items, or null.</summary>
    public string? PasteAsHardLinkReason { get; init; }

    /// <summary>Why Paste as symbolic link fits none of the copied items, or null.</summary>
    public string? PasteAsSymbolicLinkReason { get; init; }

    /// <summary>Why Paste as junction fits none of the copied items, or null.</summary>
    public string? PasteAsJunctionReason { get; init; }
    public IReadOnlyList<PluginContextMenuGroup> PluginMenus { get; init; } = [];

    /// <summary>Flags set on the current folder, formatted <c>pluginId:flag</c>.</summary>
    public IReadOnlySet<string> FolderFlags { get; init; } = new HashSet<string>();

    /// <summary>Ids of plugins that decorate the current selection.</summary>
    public IReadOnlySet<string> SelectionDecorationPlugins { get; init; } = new HashSet<string>();
}

/// <summary>
/// Shared menu IDs and visibility for the WinUI shell.
/// </summary>
public static class ContextMenuBuilder
{
    public static IReadOnlyList<ContextMenuEntry> Build(ContextMenuRequest request) => Build(request, null);

    /// <summary>
    /// The menu arranged as the user's layout says. Every item is still built here with its rules; the layout only
    /// chooses which show, their order and their submenus. A menu the layout does not hold is the default one.
    /// </summary>
    public static IReadOnlyList<ContextMenuEntry> Build(ContextMenuRequest request, CommandSurfaceLayout? layout)
    {
        var built = BuildAll(request);
        var menu = ContextMenuLayout.MenuFor(request);
        var arranged = ContextMenuLayout.Arrange(built, menu, layout?.MenuEntries(menu), layout?.OfferedMenuItems ?? []);
        return VisibleEntries(ContextMenuTasks.Present(arranged));
    }

    /// <summary>Every item of the request's menu with its rules, hidden ones included, before any is left out.</summary>
    internal static IReadOnlyList<ContextMenuEntry> BuildAll(ContextMenuRequest request)
    {
        var hasOtherPane = request.DualPaneEnabled && request.OtherPaneHasPath;
        var canCompare = request.AllSelectedAreFiles && (request.SelectionCount == 2
            || request.SelectionCount == 1 && request.DualPaneEnabled && request.OtherPaneHasSelectedFile);
        var canCompareFolders = request.FolderSelectionCount > 1;
        // Every selected item is a folder, all in one place. Inside an archive, one folder at a time.
        var canUnpack = request.SelectionCount >= 1
            && request.FolderSelectionCount == request.SelectionCount
            && !request.SelectionInSeveralFolders
            && (request.SelectionCount == 1 || !request.SelectionInsideArchive);
        var extractFolder = string.IsNullOrEmpty(request.ArchiveExtractFolderName)
            ? "Extract to folder"
            : $"Extract to {request.ArchiveExtractFolderName}/";

        if (request.InRecycleBin)
        {
            return
            [
                Item("ctx-restore", "Restore", request.SelectionCount == 0),
                Item("ctx-open", "Open", request.SelectionCount != 1 || request.SelectedIsDirectory, "Enter"),
                Item("ctx-copy", "Copy", request.SelectionCount == 0, "Ctrl+C"),
                Item("ctx-copy-path", "Copy original path", request.SelectionCount == 0, "Ctrl+Shift+C"),
                Divider(),
                Item("ctx-delete-permanent", "Delete permanently", request.SelectionCount == 0, "Shift+Delete"),
                Item("ctx-empty-recycle-bin", "Empty Recycle Bin"),
                Divider(),
                Item("ctx-info", "Properties", request.SelectionCount != 1, "Alt+Enter"),
            ];
        }

        if (request.SelectionCount == 0)
        {
            return BuildBackgroundMenu(request, canCompare, canCompareFolders);
        }

        List<ContextMenuEntry> entries =
        [
            Item("ctx-open", "Open", request.SelectionCount != 1, "Enter"),
            OpenWithMenu(request),
            Item("ctx-open-tab", "Open in new tab", request.SelectionCount != 1 || !request.SelectedIsDirectory, "Ctrl+Enter"),
            Item("ctx-open-other-pane", "Open in other pane", request.SelectionCount != 1 || !request.SelectedIsDirectory),
            Item(
                "ctx-go-to-target",
                "Go to link target",
                hidden: request.SelectionCount != 1 || request.SelectedLinkKind is null or "mount-point"),
            Item("ctx-preview", "Quick Look", request.SelectionCount != 1, "Space"),
            Divider(),
            Item("ctx-copy", "Copy", request.SelectionCount == 0, "Ctrl+C"),
            Item("ctx-cut", "Cut", request.SelectionCount == 0, "Ctrl+X"),
            Item(
                "ctx-paste",
                request.SelectedIsDirectory ? "Paste into folder" : "Paste",
                !request.HasClipboard,
                "Ctrl+V",
                commandParameter: request.SelectedIsDirectory ? request.SelectedDirectoryPath : null),
            PasteAsMenu(request, request.SelectedIsDirectory ? request.SelectedDirectoryPath : null),
            Item("ctx-paste-as-file", "Paste as file…", shortcut: "Ctrl+Alt+V",
                commandParameter: request.SelectedIsDirectory ? request.SelectedDirectoryPath : null),
            SendToMenu(request, hasOtherPane),
            Divider(),
            Item("ctx-rename", "Rename", request.SelectionCount != 1, "F2"),
            Item("ctx-create-shortcut", "Create shortcut", request.SelectionCount != 1),
            Item("ctx-copy-path", "Copy path", request.SelectionCount == 0, "Ctrl+Shift+C"),
            Item("ctx-bookmark", "Bookmark folder", request.SelectionCount != 1 || !request.SelectedIsDirectory, "Ctrl+B"),
            Divider(),
            Item("ctx-delete-recycle", "Delete", request.SelectionCount == 0, "Delete", iconGlyph: ContextMenuIconCatalog.Delete),
            Item("ctx-delete-permanent", "Delete permanently", request.SelectionCount == 0, "Shift+Delete", iconGlyph: ContextMenuIconCatalog.Delete),
            Divider(),
            ToolsMenu(request, canCompare, canCompareFolders),
            ArchiveMenu(request, canUnpack, extractFolder),
            Item("ctx-windows-menu", "Windows context menu…", hidden: !request.WindowsMenuAvailable,
                iconGlyph: ContextMenuIconCatalog.OpenWith),
            .. WorkflowMenus(request),
            .. PluginMenus(request),
            Divider(),
            Item("ctx-info", "Properties", request.SelectionCount != 1, "Alt+Enter"),
        ];

        return entries;
    }

    /// <summary>
    /// The menu for a right-click on blank pane space (nothing selected): create items,
    /// paste into the current folder, refresh, the folder-level tool group, the plugin
    /// groups, and the current folder's properties.
    /// </summary>
    private static IReadOnlyList<ContextMenuEntry> BuildBackgroundMenu(
        ContextMenuRequest request,
        bool canCompare,
        bool canCompareFolders)
    {
        return
        [
            NewItemMenu(),
            Divider(),
            Item("ctx-paste", "Paste", !request.HasClipboard, "Ctrl+V"),
            PasteAsMenu(request, destination: null),
            Item("ctx-paste-as-file", "Paste as file…", shortcut: "Ctrl+Alt+V"),
            Divider(),
            Item("ctx-refresh", "Refresh", false, "F5"),
            Divider(),
            ToolsMenu(request, canCompare, canCompareFolders),
            Item("ctx-windows-menu", "Windows context menu…", hidden: !request.WindowsMenuAvailable,
                iconGlyph: ContextMenuIconCatalog.OpenWith),
            .. WorkflowMenus(request),
            .. PluginMenus(request),
            Divider(),
            Item("ctx-folder-info", "Properties"),
        ];
    }

    public static IReadOnlyList<ContextMenuEntry> BuildPaneMoreMenu(ContextMenuRequest request)
    {
        var entries = new List<ContextMenuEntry>();
        entries.AddRange(BuildToolbarOverflowItems(request));
        if (entries.Count > 0)
        {
            entries.Add(Divider());
        }

        entries.Add(ToolbarMenu(request));
        entries.Add(new ContextMenuEntry
        {
            Id = "overflow-tools-menu",
            Label = "Tools",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-tools-menu"),
            Children =
            [
                Item("ctx-sync-folders", "Sync folders…", showIcon: false),
                Item("ctx-find-files", "Find files…", false, "Ctrl+Alt+F", showIcon: false),
                Item("ctx-search-everywhere", "Search everywhere…", false, "Ctrl+Shift+F", showIcon: false),
                Item("overflow-operation-history", "Operation history...", showIcon: false),
                Item("ctx-workflows", "Custom commands and workflows…", false, "Ctrl+Alt+W", showIcon: false),
                Item("ctx-marketplace", "Plugin marketplace…", showIcon: false),
                Item("ctx-space-map", "Disk space map…", showIcon: false),
                Item("ctx-cleanup", "Large files and duplicates here...", showIcon: false),
                Item("ctx-terminal", "Open terminal here", false, "Ctrl+`", showIcon: false),
            ],
        });
        entries.Add(Item("overflow-profiles", "Manage workspace profiles..."));
        entries.Add(Divider());

        if (request.InRecycleBin)
        {
            entries.Add(Item("ctx-empty-recycle-bin", "Empty Recycle Bin"));
            entries.Add(Divider());
        }

        entries.AddRange(
        [
            Item("ctx-link-panes", request.PanesLinked ? "Unlink panes" : "Link panes", shortcut: "Ctrl+Shift+L", hidden: !request.DualPaneEnabled),
            Item("ctx-home-dashboard", "Home dashboard", shortcut: "Ctrl+Alt+H", hidden: false),
            Item("ctx-close-left-pane", "Close left pane", hidden: !request.DualPaneEnabled || request.MenuPane != PaneId.Primary),
            Item("ctx-close-dual-pane", "Close right pane", shortcut: "F6", hidden: !request.DualPaneEnabled),
        ]);

        return VisibleEntries(entries);
    }

    public static IReadOnlyList<ContextMenuEntry> BuildToolbarOverflowItems(ContextMenuRequest request)
    {
        var overflowed = request.OverflowedToolbarIds;
        if (overflowed.Count == 0)
        {
            return [];
        }

        bool Has(string id) =>
            overflowed.Contains(id);

        var items = new List<ContextMenuEntry>();
        var actionOrder = request.ToolbarActionOrder.Count == 0
            ? CommandSurfaceLayout.DefaultPrimaryActionIds
            : request.ToolbarActionOrder;
        foreach (var id in actionOrder)
        {
            if (!Has(id))
            {
                continue;
            }

            switch (id)
            {
                case ToolbarOverflowPlanner.New:
                    items.Add(NewItemMenu());
                    break;
                case ToolbarOverflowPlanner.DualPane:
                    if (!request.DualPaneEnabled)
                    {
                        items.Add(Item("overflow-dual-pane", "Open second pane", shortcut: "F6"));
                    }

                    break;
                case ToolbarOverflowPlanner.Profiles:
                    items.Add(new ContextMenuEntry
                    {
                        Id = "overflow-profiles",
                        Label = "Profiles",
                        IconGlyph = ContextMenuIconCatalog.GlyphFor("overflow-profiles"),
                        Children =
                        [
                            Item("profile:save", "Save current profile..."),
                            Item("profile:manage", "Manage profiles..."),
                        ],
                    });
                    break;
                case ToolbarOverflowPlanner.ViewOptions:
                    items.Add(new ContextMenuEntry
                    {
                        Id = "overflow-view",
                        Label = "View options",
                        IconGlyph = ContextMenuIconCatalog.GlyphFor("overflow-view"),
                        Children =
                        [
                            Item("view:details", "Details"),
                            Item("view:list", "List"),
                            Item("view:tiles", "Tiles"),
                            Item("view:content", "Content"),
                            Divider(),
                            Item("icon:16", "Small icons"),
                            Item("icon:32", "Medium icons"),
                            Item("icon:48", "Large icons"),
                            Item("icon:96", "Extra large icons"),
                            Item("icon:256", "Huge icons"),
                        ],
                    });
                    break;
                case ToolbarOverflowPlanner.Settings:
                    items.Add(Item("overflow-settings", "Settings", shortcut: "Ctrl+,"));
                    break;
                default:
                    if (ToolbarActionCatalog.Find(id) is { CommandId: not null } action)
                    {
                        items.Add(Item($"overflow-{id}", ToolbarOverflowLabel(action, request), shortcut: action.Shortcut, iconGlyph: action.IconGlyph));
                    }

                    break;
            }
        }

        return items;
    }

    public static IReadOnlyList<ContextMenuEntry> VisibleEntries(IEnumerable<ContextMenuEntry> source)
    {
        var visible = new List<ContextMenuEntry>();
        List<ContextMenuEntry>? inspectCommands = null;
        foreach (var entry in source)
        {
            if (entry.Kind == ContextMenuKind.Divider)
            {
                if (visible.Count > 0 && visible[^1].Kind != ContextMenuKind.Divider)
                {
                    visible.Add(entry);
                }

                continue;
            }

            if (entry.Hidden)
            {
                continue;
            }

            if (entry.Children.Count == 0)
            {
                visible.Add(entry);
                continue;
            }

            var children = VisibleEntries(entry.Children);
            if (children.Count == 0)
            {
                continue;
            }

            // Keep each plugin in the saved layout. Only visible siblings share the first Inspect slot.
            if (entry.Label == "Inspect" && entry.Id.StartsWith(ContextMenuLayout.PluginGroupPrefix, StringComparison.Ordinal))
            {
                if (inspectCommands is null)
                {
                    inspectCommands = [];
                    visible.Add(entry with { Children = inspectCommands });
                }

                inspectCommands.AddRange(children);
                continue;
            }

            visible.Add(entry with { Children = children });
        }

        while (visible.Count > 0 && visible[^1].Kind == ContextMenuKind.Divider)
        {
            visible.RemoveAt(visible.Count - 1);
        }

        return visible;
    }

    private static string ToolbarOverflowLabel(ToolbarAction action, ContextMenuRequest request)
    {
        var commandId = action.CommandId ?? action.Id;
        var verb = commandId switch
        {
            "copy-to-pane" => "Copy",
            "move-to-pane" => "Move",
            _ => null,
        };
        if (verb is null || !request.DualPaneEnabled || !request.OtherPaneHasPath)
        {
            return action.Label;
        }

        return CrossPaneTransferFormatter.CommandLabel(
            verb,
            CrossPaneTransferFormatter.OtherPaneFor(request.MenuPane),
            request.OtherPanePath);
    }

    /// <summary>
    /// Paste as, after Paste, while the clipboard holds files: a hard link, a symbolic link or a junction to each copied
    /// item, into <paramref name="destination"/> (the one folder selected) or the current folder. An item that fits
    /// none of the copied items carries its reason.
    /// </summary>
    private static ContextMenuEntry PasteAsMenu(ContextMenuRequest request, string? destination)
    {
        string? Reason(string? reason) => request.ClipboardIsCopy ? reason : "Paste as needs copied items, not cut ones";
        return new ContextMenuEntry
        {
            Id = "ctx-paste-as",
            Label = "Paste as",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-paste-as"),
            Hidden = !request.HasClipboard,
            Children =
            [
                Item("ctx-paste-as-hard-link", "Hard link", commandParameter: destination, showIcon: false, unavailableReason: Reason(request.PasteAsHardLinkReason)),
                Item("ctx-paste-as-symbolic-link", "Symbolic link", commandParameter: destination, showIcon: false, unavailableReason: Reason(request.PasteAsSymbolicLinkReason)),
                Item("ctx-paste-as-junction", "Junction", commandParameter: destination, showIcon: false, unavailableReason: Reason(request.PasteAsJunctionReason)),
            ],
        };
    }

    private static ContextMenuEntry Item(
        string id,
        string label,
        bool disabled = false,
        string? shortcut = null,
        string? iconGlyph = null,
        string? commandParameter = null,
        bool showIcon = true,
        bool hidden = false,
        string? unavailableReason = null)
    {
        return new ContextMenuEntry
        {
            Kind = ContextMenuKind.Item,
            Id = id,
            Label = label,
            Shortcut = shortcut,
            IconGlyph = showIcon ? iconGlyph ?? ContextMenuIconCatalog.GlyphFor(id) : null,
            CommandParameter = commandParameter,
            Disabled = disabled,
            Hidden = hidden,
            UnavailableReason = unavailableReason,
        };
    }

    private static ContextMenuEntry OpenWithMenu(ContextMenuRequest request)
    {
        if (request.SelectedIsDirectory)
        {
            return Item("ctx-open-with", "Open with", hidden: true);
        }

        if (request.SelectionCount != 1
            || OpenWithPolicy.IsDeniedTargetExtension(request.SelectedExtension))
        {
            return Item("ctx-open-with", "Open with", disabled: true);
        }

        var children = new List<ContextMenuEntry>();
        var index = 0;
        foreach (var app in request.OpenWithApplications.Take(OpenWithPreferences.MaxMenuApplications))
        {
            children.Add(Item(
                $"ctx-open-with-app-{index}",
                app.MenuLabel,
                iconGlyph: ContextMenuIconCatalog.OpenWith,
                commandParameter: app.ApplicationPath));
            index++;
        }

        if (children.Count > 0)
        {
            children.Add(Divider());
        }

        children.Add(Item("ctx-open-with-choose", "Choose another app...", iconGlyph: ContextMenuIconCatalog.OpenWith));

        return new ContextMenuEntry
        {
            Id = "ctx-open-with",
            Label = "Open with",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-open-with"),
            Children = children,
        };
    }

    private static IEnumerable<ContextMenuEntry> WorkflowMenus(ContextMenuRequest request)
    {
        if (request.Workflows.Count == 0 || request.InRecycleBin) yield break;
        var items = request.Workflows
            .Where(workflow => workflow.Input != WorkflowInput.Selection || request.SelectionCount > 0)
            .Take(24).Select(workflow => Item(workflow.CommandId, workflow.Name + "…", showIcon: false)).ToList();
        items.Add(Item("ctx-workflows", "Manage workflows…", showIcon: false));
        yield return new ContextMenuEntry
        {
            Id = "ctx-workflows-menu", Label = "Workflows",
            IconGlyph = ContextMenuIconCatalog.BulletedList, Children = items,
        };
    }

    private static IEnumerable<ContextMenuEntry> PluginMenus(ContextMenuRequest request)
    {
        foreach (var group in request.PluginMenus)
        {
            var children = group.Items
                .Select(item => Item(
                    item.HostCommandId,
                    item.Label,
                    hidden: !PluginMenuWhen.Evaluate(item.When, group.PluginId, request),
                    showIcon: false))
                .ToList();
            yield return new ContextMenuEntry
            {
                Id = ContextMenuLayout.PluginGroupPrefix + group.PluginId,
                Label = group.Label,
                Hidden = children.All(child => child.Hidden),
                Children = children,
            };
        }
    }

    private static ContextMenuEntry SendToMenu(ContextMenuRequest request, bool hasOtherPane)
    {
        var targetPane = CrossPaneTransferFormatter.OtherPaneFor(request.MenuPane);
        var copyLabel = hasOtherPane
            ? CrossPaneTransferFormatter.CommandLabel("Copy", targetPane, request.OtherPanePath)
            : request.ConnectionName is { } server ? $"Upload to {server}…" : "Copy to other pane";
        var moveLabel = hasOtherPane
            ? CrossPaneTransferFormatter.CommandLabel("Move", targetPane, request.OtherPanePath)
            : "Move to other pane";
        var compareLabel = hasOtherPane
            ? CrossPaneTransferFormatter.CompareLabel(targetPane, request.OtherPanePath)
            : "Compare with other pane…";

        return new ContextMenuEntry
        {
            Id = "ctx-send-to-menu",
            Label = "Send to",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-send-to-menu"),
            Children =
            [
                Item("ctx-transfer-to", "Copy or move to…", request.SelectionCount == 0, "Ctrl+Alt+D", showIcon: false),
                Item("ctx-copy-to-pane", copyLabel, request.SelectionCount == 0 || (!hasOtherPane && request.ConnectionName is null), "Ctrl+Alt+C", showIcon: false),
                Item("ctx-move-to-pane", moveLabel, request.SelectionCount == 0 || !hasOtherPane, "Ctrl+Alt+M", showIcon: false),
                Item("ctx-compare-to-pane", compareLabel, request.SelectionCount == 0 || !hasOtherPane, showIcon: false),
                Item("ctx-sync-folders", "Sync with the other pane…", !hasOtherPane, showIcon: false),
            ],
        };
    }

    private static ContextMenuEntry ToolsMenu(ContextMenuRequest request, bool canCompare, bool canCompareFolders)
    {
        return new ContextMenuEntry
        {
            Id = "ctx-tools-menu",
            Label = "Tools",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-tools-menu"),
            Children =
            [
                Item("ctx-compare", "Compare files", !canCompare, showIcon: false),
                Item("ctx-view-file", "View file as text or hex…", request.SelectionCount != 1 || request.SelectedIsDirectory,
                    shortcut: "Ctrl+Alt+I", showIcon: false),
                Item("ctx-file-parts", "Split or join files…", showIcon: false),
                Item("ctx-checksums", "Create or verify checksums…", showIcon: false),
                Item("ctx-export-file-list", "Export file list…", shortcut: "Ctrl+Alt+E", showIcon: false),
                Item("ctx-advanced-rename", "Advanced rename...", request.SelectionCount == 0, showIcon: false),
                Item("ctx-edit-metadata", "Edit dates and attributes…", request.SelectionCount == 0, showIcon: false),
                Item("ctx-collection-add", "Add to collection…", showIcon: false, hidden: request.SelectionCount == 0),
                Item("ctx-collection-remove", "Remove from collection…", showIcon: false, hidden: !request.InCollection || request.SelectionCount == 0),
                Item("ctx-collections", "File collections…", showIcon: false, hidden: request.SelectionCount > 0),
                Item("ctx-rate-files", "Edit rating and note…", request.SelectionCount == 0, showIcon: false),
                Item("ctx-color-label", "Edit labels…", request.SelectionCount == 0, showIcon: false),
                Divider(),
                Item("ctx-folder-metrics", "Compare folder metrics", !canCompareFolders, showIcon: false),
                Item("ctx-workflows", "Custom commands and workflows…", false, "Ctrl+Alt+W", showIcon: false),
                Item("ctx-marketplace", "Plugin marketplace…", showIcon: false),
                Item("ctx-space-map", "Disk space map…", showIcon: false),
                Item("ctx-cleanup", "Large files and duplicates here...", showIcon: false),
                Item("ctx-duplicates", "Find duplicates here...", showIcon: false),
                Divider(),
                Item("ctx-terminal", "Open terminal here", false, "Ctrl+`", showIcon: false),
                Item("ctx-powershell-admin", "Open PowerShell as administrator", showIcon: false),
            ],
        };
    }

    private static ContextMenuEntry ArchiveMenu(ContextMenuRequest request, bool canUnpack, string extractFolder)
    {
        return new ContextMenuEntry
        {
            Id = "ctx-archive-menu",
            Label = "Archive",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("ctx-archive-menu"),
            Children =
            [
                Item("ctx-pack", "Pack into folder...", request.SelectionCount == 0, showIcon: false),
                Item("ctx-unpack", UnpackText.MenuLabel(Math.Max(1, request.FolderSelectionCount)), !canUnpack, showIcon: false),
                Item("ctx-compress", "Create archive...", request.SelectionCount == 0, showIcon: false),
                Divider(),
                Item("ctx-view-archive", "Inspect contents...", showIcon: false, hidden: !request.SelectedIsArchive || request.SelectionCount != 1),
                Item("ctx-extract-folder", extractFolder, showIcon: false, hidden: !request.SelectedIsArchive),
                Item("ctx-extract", "Extract here", showIcon: false, hidden: !request.SelectedIsArchive),
                Item("ctx-extract-to", "Extract to...", showIcon: false, hidden: !request.SelectedIsArchive),
            ],
        };
    }

    private static ContextMenuEntry ToolbarMenu(ContextMenuRequest request)
    {
        var usesLabels = ToolbarActionCatalog.NormalizeDisplayMode(request.ToolbarDisplayMode)
            == ToolbarActionCatalog.IconAndLabelDisplayMode;
        return new ContextMenuEntry
        {
            Id = "ctx-toolbar-menu",
            Label = "Toolbar",
            IconGlyph = ContextMenuIconCatalog.Settings,
            Children =
            [
                Item("ctx-toggle-toolbar-labels", usesLabels ? "Hide button labels" : "Show button labels", showIcon: false),
                Item("ctx-customize-toolbar", "Customize toolbar...", showIcon: false),
            ],
        };
    }

    private static ContextMenuEntry Divider()
    {
        return new ContextMenuEntry { Kind = ContextMenuKind.Divider };
    }

    private static ContextMenuEntry NewItemMenu()
    {
        return new ContextMenuEntry
        {
            Id = "overflow-new",
            Label = "New",
            IconGlyph = ContextMenuIconCatalog.GlyphFor("overflow-new"),
            Children =
            [
                Item("new:folder", "Folder", shortcut: "Ctrl+Shift+N", iconGlyph: ContextMenuIconCatalog.NewFolder),
                Divider(),
                Item("new:text", "Text document", iconGlyph: ContextMenuIconCatalog.Document),
                Item("new:empty", "Blank file...", iconGlyph: ContextMenuIconCatalog.Document),
                Item("new:shortcut", "Shortcut...", iconGlyph: ContextMenuIconCatalog.Link),
                Item("new:link", "Link...", iconGlyph: ContextMenuIconCatalog.Link),
            ],
        };
    }
}
