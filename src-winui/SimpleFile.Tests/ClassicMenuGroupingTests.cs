using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ClassicMenuGroupingTests
{
    private static IReadOnlyList<ClassicMenu> Menus(ContextMenuRequest scope, params AppCommand[] extra) =>
        ClassicMenuLayout.Project([.. AppCommandCatalog.BuiltIn, .. extra], scope, (_, _) => true,
            new(CommandSurfaceLayout.CreateDefault(), ToolbarActionCatalog.All, [], _ => false)).Menus;

    private static IEnumerable<string> Rows(ClassicMenu menu) => menu.Groups.SelectMany(group =>
        group.Submenu is { } title ? new[] { title } : group.Items.Select(item => item.Id));

    [Fact]
    public void FirstLevelKeepsCommonActionsDirectAndStableAcrossContexts()
    {
        var menus = Menus(new());
        var selected = Menus(new() { SelectionCount = 2, DualPaneEnabled = true, OtherPaneHasPath = true });
        var bin = Menus(new() { InRecycleBin = true, SelectionCount = 1 });
        Assert.Equal(ClassicMenuChrome.Headings, menus.Select(menu => menu.Title));
        Assert.Equal([11, 11, 11, 9, 9, 10, 1, 2], menus.Select(menu => Rows(menu).Count()));
        Assert.Equal(menus.SelectMany(Rows), selected.SelectMany(Rows));
        Assert.Equal(menus.SelectMany(Rows), bin.SelectMany(Rows));
        Assert.Equal(["new-window", "new-folder", "New file", "Links and shortcuts", "Open selection",
            "Archives", "delete", "delete-permanent", "Recycle Bin", "properties", "folder-properties"],
            Rows(menus.Single(m => m.Title == "File")));
        Assert.Equal(["view-options", "refresh", "Home and tabs", "Layout", "Icon size", "dual-pane",
            "preview", "Panes", "Resize", "Profiles", "Toolbar"], Rows(menus.Single(m => m.Title == "View")));
        Assert.Equal(["Search", "Folder filters", "quick-look", "Inspection", "Storage", "terminal",
            "windows-menu", "command-palette", "Workflows", "memory-performance"],
            Rows(menus.Single(m => m.Title == "Tools")));
        var adapters = menus.SelectMany(m => m.Groups).SelectMany(g => g.Items).ToArray();
        Assert.True(adapters.Single(item => item.Id == "new:empty").Enabled);
        Assert.Contains("selection.all", Rows(menus.Single(m => m.Title == "Edit")));
    }

    [Fact]
    public void SavedCommandsFollowTheirBuiltInActionsWithoutAddingRows()
    {
        var selection = new SelectionPreset(Guid.NewGuid(), "Notes", new("*.txt")).Command;
        var filter = new FolderFilterPreset(Guid.NewGuid(), "Recent", "today").Command;
        var workflow = new AppCommand(Workflow.CommandPrefix + Guid.NewGuid().ToString("N"), "Send", "Tools", "Alt+J");
        var menus = Menus(new(), selection, filter, workflow, workflow);
        Assert.Equal(Menus(new()).SelectMany(Rows), menus.SelectMany(Rows));
        var groups = menus.SelectMany(menu => menu.Groups).Where(group => group.Submenu is not null)
            .ToDictionary(group => group.Submenu!, group => group.Items.Select(item => item.Id));
        Assert.Equal(["select-by-rule", "invert-selection", selection.Id], groups["Selection"]);
        Assert.Equal(["filter", filter.Id], groups["Folder filters"]);
        Assert.Equal(["workflows", workflow.Id], groups["Workflows"]);
        Assert.Equal(["new-file", "new:empty"], groups["New file"]);
        Assert.Equal("profiles", groups["Profiles"].First());
    }

    [Fact]
    public void PluginSubmenusFollowOwnersAndSeparatePinsFromCommands()
    {
        const string inspect = "plugin:example.files:inspect:selection";
        const string show = "plugin:example.files:show";
        const string send = "plugin:example.remote:send";
        var layout = new CommandSurfaceLayout { PrimaryToolbar = [CommandSurfaceItem.Command(inspect)] };
        var action = new ToolbarAction(inspect, "Pin", "Tools", "", inspect) { PluginId = "example.files" };
        var pins = new ClassicMenuPins(layout, [action], [], _ => false, id => id == "example.files" ? "Files" : "Remote");
        var plugins = ClassicMenuCatalog.Build([.. AppCommandCatalog.BuiltIn,
            new(inspect, "Inspect", "Tools"), new(send, "Send", "Tools"), new(show, "Show", "Panels")],
            new(), (id, _) => id != send, pins).Single(m => m.Title == "Plugins");

        Assert.Equal(["plugin-marketplace", "Pinned", "Files", "Remote"], Rows(plugins));
        var pinned = Assert.Single(plugins.Groups.Single(group => group.Submenu == "Pinned").Items);
        Assert.True(pinned.IsPinned);
        Assert.Equal(inspect, pinned.Id);
        var files = plugins.Groups.Single(group => group.PluginId == "example.files");
        Assert.Equal([inspect, show], files.Items.Select(item => item.Id));
        Assert.All(files.Items, item => Assert.False(item.IsPinned));
        Assert.False(Assert.Single(plugins.Groups.Single(group => group.PluginId == "example.remote").Items).Enabled);
    }

    [Fact]
    public void IdenticalPluginNamesAndReservedPinLabelRemainDistinct()
    {
        var pins = new ClassicMenuPins(CommandSurfaceLayout.CreateDefault(), [], [], _ => false,
            id => id switch { "example.a" => "Extras", "example.b" => "extras", "example.c" => "Pinned", _ => null });
        var plugins = ClassicMenuCatalog.Build([.. AppCommandCatalog.BuiltIn,
            new("plugin:example.a:open", "Open", "Tools"), new("plugin:example.b:open", "Open", "Tools"),
            new("plugin:example.c:open", "Open", "Tools"), new("plugin:example.d:open", "Open", "Tools")],
            new(), (_, _) => true, pins).Single(m => m.Title == "Plugins");
        Assert.Equal(["plugin-marketplace", "Extras (example.a)", "extras (example.b)", "Pinned (example.c)", "example.d"],
            Rows(plugins));
    }
}
