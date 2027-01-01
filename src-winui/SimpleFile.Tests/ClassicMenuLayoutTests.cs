using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class ClassicMenuLayoutTests
{
    private const string Pin = "plugin:example.inspector:show";

    private static ClassicMenuLayout Project(CommandSurfaceLayout layout, ContextMenuRequest? scope = null,
        bool installed = false, bool shown = false, Dictionary<string, List<string>>? overrides = null)
    {
        var commands = AppCommandCatalog.WithEffectiveShortcuts(AppCommandCatalog.BuiltIn, overrides).ToList();
        var actions = ToolbarActionCatalog.All.Where(action => action.PluginId is null).ToList();
        var panels = new List<PluginPanel>();
        if (installed)
        {
            commands.Add(new(Pin, "Show inspector", "Example", "Alt+I"));
            actions.Add(new(Pin, "Inspector", "Example", "", Pin)
                { PluginId = "example.inspector", When = "singleFile" });
            panels.Add(new("example.inspector", "inspect", "Inspector", "right", false, Pin, 1));
        }
        return ClassicMenuLayout.Project(commands, scope ?? new(), (id, _) => id != "rename",
            new(layout, actions, panels, _ => shown));
    }

    [Theory]
    [InlineData(1, "new,dual-pane,profiles,view-options,settings")]
    [InlineData(1, "new,dual-pane,copy-to-pane,move-to-pane,operation-history,ftp-sftp-manager,|,duplicate-checker,disk-cleanup,|,profiles,view-options,settings")]
    [InlineData(2, "new,dual-pane,copy-to-pane,move-to-pane,|,view-options,settings")]
    public void HistoricalDefaultsUseCompactControlsWithoutChangingTheLoadedLayout(int version, string order)
    {
        var layout = CommandSurfaceLayout.FromJson(JsonSerializer.Serialize(new
        {
            version,
            toolbarDisplayMode = "icons",
            primaryToolbar = order.Split(',').Select(id => id == "|"
                ? CommandSurfaceItem.Separator() : CommandSurfaceItem.Command(id)),
        }));
        var before = JsonSerializer.Serialize(layout);
        var result = Project(layout);
        Assert.True(result.UsesDefaultOrder);
        Assert.Equal("icons", result.ToolbarDisplayMode);
        Assert.Equal(["dual-pane", "view-options"], result.Toolbar.Select(item => item.Action.Id));
        Assert.Equal("Second pane", result.Toolbar[0].Command?.Label);
        Assert.Null(result.Toolbar[1].Command);
        Assert.False(result.Toolbar[1].SeparatorBefore);
        Assert.Equal("command-palette", result.Commands.Id);
        Assert.Equal("Commands", result.Commands.Label);
        Assert.Equal(CommandSurfaceLayout.DefaultPrimaryActionIds, result.LegacyToolbar.Select(item => item.Action.Id));
        Assert.True(result.LegacyToolbar.Single(item => item.Action.Id == "view-options").SeparatorBefore);
        Assert.Equal(before, JsonSerializer.Serialize(layout));
    }

    [Fact]
    public void CustomOrderKeepsNativeControlsScopedActionsAndEffectiveBindings()
    {
        var layout = new CommandSurfaceLayout
        {
            PrimaryToolbar =
            [
                CommandSurfaceItem.Command("profiles"), CommandSurfaceItem.Command("rename"),
                CommandSurfaceItem.Separator(), CommandSurfaceItem.Command("go-back"),
                CommandSurfaceItem.Command("copy-to-pane"), CommandSurfaceItem.Command("settings"),
            ],
        };
        var result = Project(layout, new() { ConnectionName = "Remote", SelectionCount = 1 }, overrides: new()
        {
            ["file.rename"] = ["Ctrl+R"], ["settings.open"] = [], ["nav.back"] = ["Alt+B"],
            ["commandPalette.open"] = ["Ctrl+Alt+P"],
        });
        Assert.False(result.UsesDefaultOrder);
        Assert.Equal(["profiles", "rename", "go-back", "copy-to-pane", "settings"],
            result.Toolbar.Select(item => item.Action.Id));
        Assert.Null(result.Toolbar[0].Command);
        Assert.Equal("Ctrl+R", result.Toolbar[1].Command?.Shortcut);
        Assert.False(result.Toolbar[1].Command?.Enabled);
        Assert.True(result.Toolbar[2].SeparatorBefore);
        Assert.Equal("Alt+B", result.Toolbar[2].Command?.Shortcut);
        Assert.Equal("Upload to server", result.Toolbar[3].Command?.Label);
        Assert.Equal("", result.Toolbar[4].Command?.Shortcut);
        Assert.Equal("Ctrl+Alt+P", result.Commands.Shortcut);
    }

    [Fact]
    public void HiddenOffersNeverLoseTheirPlaceOrOverrideRemoval()
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        layout.EnsurePrimaryItem(Pin);
        layout.ContextMenus[ContextMenuLayout.File] = [ContextMenuLayoutEntry.PluginGroup("example.inspector")];
        layout.OfferedMenuItems = ["file|ctx-plugin-menu:example.inspector"];
        var before = JsonSerializer.Serialize(layout);
        Assert.True(Project(layout).UsesDefaultOrder);
        Assert.DoesNotContain(Project(layout).LegacyToolbar, item => item.Action.Id == Pin);
        Assert.DoesNotContain(Project(layout, installed: true).Toolbar, item => item.Action.Id == Pin);
        var visible = Project(layout, installed: true, shown: true);
        Assert.Equal(["dual-pane", "view-options", Pin], visible.Toolbar.Select(item => item.Action.Id));
        Assert.Equal(ClassicMenuAction.TogglePanel, visible.Toolbar[^1].Command?.Action);
        Assert.True(visible.Toolbar[^1].Command?.IsChecked);
        Assert.Null(visible.Toolbar[^1].Command?.Shortcut);
        Assert.Equal(before, JsonSerializer.Serialize(layout));

        layout.PrimaryToolbar.RemoveAll(item => item.Id == Pin);
        var removed = Project(layout, new() { SelectionCount = 1 }, installed: true);
        Assert.DoesNotContain(removed.LegacyToolbar, item => item.Action.Id == Pin);
        Assert.Contains(Pin, layout.OfferedPrimaryItems);
    }

    [Fact]
    public void AnInvisibleMovedPinOrSeparatorStillMakesTheOrderCustom()
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        layout.OfferedPrimaryItems.Add(Pin);
        layout.PrimaryToolbar.Insert(0, CommandSurfaceItem.Command(Pin));
        var hidden = Project(layout);
        Assert.False(hidden.UsesDefaultOrder);
        Assert.Equal(CommandSurfaceLayout.DefaultPrimaryActionIds, hidden.Toolbar.Select(item => item.Action.Id));
        var restored = Project(layout, new() { SelectionCount = 1 }, installed: true);
        Assert.Equal(Pin, restored.Toolbar[0].Action.Id);

        layout.PrimaryToolbar.RemoveAt(0);
        layout.PrimaryToolbar.RemoveAll(item => item.IsSeparator);
        layout.PrimaryToolbar.Insert(1, CommandSurfaceItem.Separator());
        var regrouped = Project(layout);
        Assert.False(regrouped.UsesDefaultOrder);
        Assert.True(regrouped.Toolbar[1].SeparatorBefore);
    }
}
