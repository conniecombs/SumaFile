using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class ClassicMenuCatalogTests
{
    private static IReadOnlyList<ClassicMenu> Build(ContextMenuRequest scope, params AppCommand[] contributions) =>
        ClassicMenuCatalog.Build([.. AppCommandCatalog.BuiltIn, .. contributions], scope, (_, _) => true);

    private static IEnumerable<ClassicMenuItem> Items(IReadOnlyList<ClassicMenu> menus, string title) =>
        menus.Single(menu => menu.Title == title).Groups.SelectMany(group => group.Items);

    private static ClassicMenuItem Item(IReadOnlyList<ClassicMenu> menus, string title, string id) =>
        Items(menus, title).Single(item => item.Id == id);

    [Fact]
    public void DispatchRequiresTheSamePanesTabsListingsAndSelection()
    {
        var active = new ExplorerPane(PaneId.Primary) { ActiveTabId = "left", Path = @"C:\Input" };
        var other = new ExplorerPane(PaneId.Secondary) { ActiveTabId = "right", Path = @"C:\Output" };
        string[] selection = [@"C:\Input\first.txt", @"C:\Input\second.txt"];
        var item = Item(Build(new() { SelectionCount = 2, DualPaneEnabled = true, OtherPaneHasPath = true }),
            "Transfer", "copy-to-pane");
        ClassicMenuInvocation Capture() => new(item, new(active, selection, other));
        var opened = Capture();
        Assert.True(opened.CanDispatch(Capture()));
        Assert.False(opened.CanDispatch(new(item, new(other, selection, active))));
        Assert.False(opened.CanDispatch(new(item, new(active, selection))));
        active.ActiveTabId = "another-tab";
        Assert.False(opened.CanDispatch(Capture()));
        active.ActiveTabId = "left";
        active.Path = @"C:\Elsewhere";
        Assert.False(opened.CanDispatch(Capture()));
        active.Path = @"C:\Input";
        other.Path = @"C:\Different";
        Assert.False(opened.CanDispatch(Capture()));
        other.Path = @"C:\Output";
        selection[0] = @"C:\Input\replacement.txt";
        Assert.False(opened.CanDispatch(Capture()));
        selection[0] = @"C:\Input\first.txt";
        Assert.True(opened.CanDispatch(Capture()));
        active.BumpContentVersion();
        Assert.False(opened.CanDispatch(Capture()));
    }

    [Fact]
    public void UploadRejectsReconnectionProviderChangesAndRemoteNavigation()
    {
        var active = new ExplorerPane(PaneId.Primary);
        var item = Item(Build(new() { SelectionCount = 1, ConnectionName = "Server" }), "Transfer", "copy-to-pane");
        var remote = new ClassicMenuProvider("example.remote", 3, new object(), "/Output");
        ClassicMenuInvocation Capture(ClassicMenuProvider? provider) =>
            new(item, new(active, ["file.txt"], provider: provider));
        var opened = Capture(remote);
        Assert.True(opened.CanDispatch(Capture(remote with { })));
        Assert.False(opened.CanDispatch(Capture(null)));
        Assert.False(opened.CanDispatch(Capture(remote with { Session = new object() })));
        Assert.False(opened.CanDispatch(Capture(remote with { PluginId = "example.other" })));
        Assert.False(opened.CanDispatch(Capture(remote with { Epoch = 4 })));
        Assert.False(opened.CanDispatch(Capture(remote with { Path = "/output" })));
    }

    [Fact]
    public void DispatchRejectsMissingChangedAndUnavailablePluginActions()
    {
        var pane = new ExplorerPane(PaneId.Primary);
        var command = new AppCommand("plugin:example.files:inspect", "Inspect", "Example");
        ClassicMenuInvocation Capture(bool enabled, int? epoch)
        {
            var menus = ClassicMenuCatalog.Build([.. AppCommandCatalog.BuiltIn, command], new(),
                (id, _) => id != command.Id || enabled);
            return new(Item(menus, "Plugins", command.Id), new(pane, []), epoch);
        }

        var opened = Capture(true, 5);
        Assert.True(opened.CanDispatch(Capture(true, 5)));
        Assert.False(opened.CanDispatch(null));
        Assert.False(opened.CanDispatch(Capture(false, 5)));
        Assert.False(Capture(false, 5).CanDispatch(opened));
        Assert.False(opened.CanDispatch(Capture(true, 6)));
        Assert.False(Capture(true, null).CanDispatch(Capture(true, null)));
        Assert.False(opened.CanDispatch(opened with { Item = opened.Item with { IsPinned = true } }));
        Assert.False(opened.CanDispatch(opened with { Item = opened.Item with { Action = ClassicMenuAction.TogglePanel } }));
    }

    [Fact]
    public void EveryStaticCommandHasOnePlacementIncludingNavigationAndScopedHandlers()
    {
        var menus = Build(new());
        Assert.Equal(["File", "Edit", "View", "Transfer", "Organize", "Tools", "Plugins", "Help"],
            menus.Select(menu => menu.Title));
        var placed = menus.SelectMany(menu => Items(menus, menu.Title)).Select(item => item.Id)
            .Concat(["go-back", "go-forward", "go-up", "focus-path"]);
        var expected = AppCommandCatalog.BuiltIn.Select(command => command.Id)
            .Concat(["close-right-pane", "bookmark-selected-folder", "new:empty", "selection.all", "view-options", "profiles"]);
        Assert.Equal(expected.Order(), placed.Order());
        Assert.DoesNotContain("powershell-admin", placed);
        Assert.Equal("Open settings", Item(menus, "Edit", "settings").Label);
        Assert.Equal("Open command palette", Item(menus, "Tools", "command-palette").Label);
        Assert.All(menus.SelectMany(menu => menu.Groups), group => Assert.NotEmpty(group.Items));
    }

    [Fact]
    public void PresentationUsesEffectiveBindingsAndCurrentEligibility()
    {
        var commands = AppCommandCatalog.WithEffectiveShortcuts(AppCommandCatalog.BuiltIn,
            new Dictionary<string, List<string>> { ["file.rename"] = ["Ctrl+R", "Alt+R"], ["file.delete.trash"] = [] });
        var menus = ClassicMenuCatalog.Build(commands, new(), (id, _) => id != "rename");
        var rename = Item(menus, "Organize", "rename");
        Assert.Equal(KeyboardShortcutMap.FormatShortcuts(["Ctrl+R", "Alt+R"]), rename.Shortcut);
        Assert.False(rename.Enabled);
        Assert.Equal("", Item(menus, "File", "delete").Shortcut);
        Assert.False(Item(menus, "Tools", "windows-menu").Enabled);
        Assert.True(Item(menus, "Transfer", "sync-folders").Enabled);
        Assert.True(Item(menus, "View", "link-panes").Enabled);
    }

    [Theory]
    [InlineData(false, false, null, 1, "Copy to other pane", false, false)]
    [InlineData(false, false, "Remote", 0, "Upload to server", false, false)]
    [InlineData(false, false, "Remote", 1, "Upload to server", true, false)]
    [InlineData(true, false, "Remote", 1, "Copy to other pane", false, false)]
    [InlineData(true, true, "Remote", 1, "Copy to left pane", true, true)]
    public void OnlySinglePaneCopyCanUpload(bool dual, bool other, string? provider, int count,
        string label, bool copy, bool move)
    {
        var menus = Build(new()
        {
            MenuPane = PaneId.Secondary, DualPaneEnabled = dual, OtherPaneHasPath = other,
            SelectionCount = count, ConnectionName = provider,
        });
        var command = Item(menus, "Transfer", "copy-to-pane");
        Assert.Equal(label, command.Label);
        Assert.Equal(copy, command.Enabled);
        Assert.Equal(move, Item(menus, "Transfer", "move-to-pane").Enabled);
        Assert.Equal(move, Item(menus, "Transfer", "compare-to-pane").Enabled);
    }

    [Fact]
    public void RightPaneAndSelectedFolderKeepTheirOwnTargets()
    {
        var empty = Build(new());
        Assert.False(Item(empty, "View", "close-right-pane").Enabled);
        Assert.False(Item(empty, "Organize", "bookmark-selected-folder").Enabled);
        Assert.True(Item(empty, "Organize", "bookmark-folder").Enabled);
        var folder = Build(new() { SelectionCount = 1, SelectedIsDirectory = true, DualPaneEnabled = true });
        Assert.True(Item(folder, "View", "close-right-pane").Enabled);
        Assert.True(Item(folder, "Organize", "bookmark-selected-folder").Enabled);
        Assert.Equal("Copy to other pane", Item(folder, "Transfer", "copy-to-pane").Label);
    }

    [Fact]
    public void DynamicRoutesKeepTheirIdsLabelsAndActiveShortcuts()
    {
        var filter = new FolderFilterPreset(Guid.NewGuid(), "Recent", "today").Command;
        var selection = new SelectionPreset(Guid.NewGuid(), "Notes", new("*.txt")).Command;
        var workflow = new AppCommand(Workflow.CommandPrefix + Guid.NewGuid().ToString("N"), "Publish", "Workflows", "Alt+J");
        var menus = Build(new(), selection, filter, workflow, filter);
        Assert.Equal(selection.Label, Item(menus, "Edit", selection.Id).Label);
        Assert.Equal(filter.Label, Item(menus, "Tools", filter.Id).Label);
        Assert.Equal("Alt+J", Item(menus, "Tools", workflow.Id).Shortcut);
    }

    [Fact]
    public void PinnedPanelCanHideAfterItsRuleStopsMatchingWithoutChangingMenuDispatch()
    {
        const string id = "plugin:example.panel:show";
        var layout = new CommandSurfaceLayout { PrimaryToolbar = [CommandSurfaceItem.Command(id)] };
        var action = new ToolbarAction(id, "Inspector", "Example", "", id)
            { PluginId = "example.panel", When = "singleFile" };
        var panel = new PluginPanel("example.panel", "inspector", "Inspector", "right", false, id, 1);
        var command = new AppCommand(id, "Show inspector", "Example", "Alt+I");
        var pins = new ClassicMenuPins(layout, [action], [panel], _ => false);
        IReadOnlyList<ClassicMenu> Current(int count, bool shown) => ClassicMenuCatalog.Build(
            [.. AppCommandCatalog.BuiltIn, command], new() { SelectionCount = count },
            (key, route) => key != id || count == 1 || route == ClassicMenuAction.TogglePanel,
            pins with { IsPanelShown = _ => shown });

        var unpinned = Item(Current(0, false), "Plugins", id);
        Assert.Equal(ClassicMenuAction.Dispatch, unpinned.Action);
        Assert.False(unpinned.Enabled);
        Assert.Equal("Show inspector", unpinned.Label);
        Assert.Null(unpinned.Shortcut); // A manifest hint alone cannot activate Alt+I.
        var matching = Items(Current(1, false), "Plugins").Single(item => item.Action == ClassicMenuAction.TogglePanel);
        Assert.False(matching.IsChecked);
        Assert.Null(matching.Shortcut);
        var toggle = Items(Current(0, true), "Plugins").Single(item => item.Action == ClassicMenuAction.TogglePanel);
        Assert.True(toggle.Enabled);
        Assert.True(toggle.IsChecked);
        Assert.Equal("Inspector", toggle.Label);
    }

    [Fact]
    public void ATemporarilyMissingPluginRetainsItsPositionAndOffersWithoutSavingLayout()
    {
        const string id = "plugin:example.files:inspect";
        var layout = new CommandSurfaceLayout
        {
            PrimaryToolbar = [CommandSurfaceItem.Command(id), CommandSurfaceItem.Separator(), CommandSurfaceItem.Command("settings")],
            OfferedPrimaryItems = [id],
            OfferedMenuItems = ["unknown:plugin:menu"],
        };
        var before = System.Text.Json.JsonSerializer.Serialize(layout);
        var pins = new ClassicMenuPins(layout, [], [], _ => false);
        var missing = ClassicMenuCatalog.Build(AppCommandCatalog.BuiltIn, new(), (_, _) => true, pins);
        Assert.DoesNotContain(Items(missing, "Plugins"), item => item.Id == id);
        var action = new ToolbarAction(id, "Inspect", "Example", "", id) { PluginId = "example.files" };
        var command = new AppCommand(id, "Inspect file", "Example");
        var restored = ClassicMenuCatalog.Build([.. AppCommandCatalog.BuiltIn, command], new(),
            (_, _) => true, pins with { Actions = [action] });
        var actions = Items(restored, "Plugins").Where(item => item.Id == id).ToList();
        Assert.Equal(["Inspect", "Inspect file"], actions.Select(item => item.Label));
        Assert.All(actions, item => Assert.Equal(ClassicMenuAction.Dispatch, item.Action));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(layout));
    }
}
