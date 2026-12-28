using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ContextMenuEditorTests
{
    private static readonly PluginContextMenuGroup[] Plugins =
    [
        new("git", "Git", [new("plugin:git:commit", "Commit…", ""), new("plugin:git:pull", "Pull", "")]),
    ];

    private static int Row(ContextMenuEditor editor, string label) =>
        editor.Rows.Select((row, index) => (row, index)).First(pair => pair.row.Label == label).index;

    private static string[] Labels(ContextMenuEditor editor) =>
        [.. editor.Rows.Select(row => new string('>', row.Depth) + row.Label)];

    private static CommandSurfaceLayout Saved(ContextMenuEditor editor)
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        editor.ApplyTo(layout);
        return CommandSurfaceLayout.FromJson(layout.ToJson());
    }

    [Fact]
    public void AnEditorNobodyTouchedSavesNothingAndShowsTheDefaultMenus()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault(), Plugins);

        Assert.Equal(ContextMenuLayout.File, editor.Menu);
        Assert.True(editor.IsDefault);
        Assert.Equal("Open", editor.Rows[0].Label);
        Assert.Contains(">Open terminal here", Labels(editor));
        // The plugin's group follows the built-in task groups and the dynamic workflows slot.
        var git = Row(editor, "Git");
        Assert.Equal(0, editor.Rows[git].Depth);
        Assert.True(Row(editor, "Archive") < Row(editor, "More actions"));
        Assert.Equal(Row(editor, "Workflows") + 1, git);
        Assert.Equal("Plugin menu", editor.Rows[Row(editor, "Git")].Detail);

        var saved = Saved(editor);
        Assert.Empty(saved.ContextMenus);
        Assert.Empty(saved.OfferedMenuItems);

        foreach (var menu in ContextMenuLayout.Menus)
        {
            editor.SelectMenu(menu);
            Assert.NotEmpty(editor.Rows);
            Assert.NotEmpty(editor.Preview());
        }

        editor.SelectMenu("no such menu");
        Assert.Equal(ContextMenuLayout.RecycleBin, editor.Menu);
        Assert.DoesNotContain("Git", Labels(editor));
    }

    [Fact]
    public void OlderToolsLayoutsKeepTheirOrderAndRemovalsUntilReset()
    {
        const string menu = ContextMenuLayout.File;
        var request = ContextMenuLayout.Sample(menu);
        var original = CommandSurfaceLayout.CreateDefault();
        original.ContextMenus[menu] =
        [
            ContextMenuLayoutEntry.Command("ctx-go-to-target"),
            ContextMenuLayoutEntry.Command("ctx-open"),
            ContextMenuLayoutEntry.Submenu("ctx-tools-menu", null,
                [ContextMenuLayoutEntry.Command("ctx-cleanup"), ContextMenuLayoutEntry.Command("ctx-marketplace")]),
            ContextMenuLayoutEntry.Command("ctx-paste"),
            ContextMenuLayoutEntry.Command("ctx-delete-permanent"),
        ];
        // The old version had not offered Quick Look or Open terminal here yet. Copy was removed.
        original.OfferedMenuItems = ContextMenuBuilder.BuildAll(request)
            .SelectMany(entry => entry.Children.Prepend(entry))
            .Where(entry => entry.Id is not ("" or "ctx-preview" or "ctx-terminal"))
            .Select(entry => ContextMenuLayout.OfferKey(menu, entry.Id)).ToList();
        var editor = new ContextMenuEditor(CommandSurfaceLayout.FromJson(original.ToJson()));
        Assert.Equal(["Go to link target", "Quick Look", "Open", "Tools", ">Large files and duplicates here...",
            ">Plugin marketplace…", ">Open terminal here", "Paste", "Delete permanently"], Labels(editor));
        editor.Remove(Row(editor, "Quick Look"));
        var saved = Saved(editor);
        var rendered = ContextMenuBuilder.Build(request, saved);
        Assert.Equal(["ctx-open", "ctx-tools-menu", "ctx-paste", "ctx-delete-permanent"], rendered.Select(item => item.Id));
        Assert.True(rendered[2].Disabled);
        Assert.Equal(["ctx-cleanup", "ctx-marketplace", "ctx-terminal"], rendered[1].Children.Select(child => child.Id));
        Assert.Equal(Labels(editor), Labels(new ContextMenuEditor(saved)));

        editor.Reset();
        Assert.True(editor.IsDefault);
        Assert.Contains("Clipboard", Labels(editor));
        Assert.Contains("More actions", Labels(editor));
        Assert.Contains(editor.Choices(), choice => choice.Label == "Plugin marketplace…" && choice.Group == "Menu item");
        Assert.Empty(Saved(editor).ContextMenus);
        Assert.NotEmpty(original.ContextMenus);
    }

    [Fact]
    public void RemovingTaskGroupsDoesNotBringBackTheOldToolsMenu()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        foreach (var label in new[] { "Clipboard", "Organize", "More actions", "Workflows" })
        {
            editor.Remove(Row(editor, label));
        }
        var saved = Saved(editor);
        var reopened = new ContextMenuEditor(saved);
        Assert.DoesNotContain("Tools", Labels(reopened));
        Assert.DoesNotContain("Clipboard", Labels(reopened));
        Assert.DoesNotContain("Delete permanently", Labels(reopened));
        Assert.Contains(reopened.Choices(), choice => choice.Label == "Delete permanently");
    }

    [Fact]
    public void LinesMoveAmongNeighboursAndInAndOutOfSubmenus()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        editor.SelectMenu(ContextMenuLayout.RecycleBin);
        Assert.Equal(
            ["Restore", "Open", "Copy", "Copy original path", "Separator", "Delete permanently", "Empty Recycle Bin", "Separator", "Properties"],
            Labels(editor));

        Assert.Equal(-1, editor.MoveUp(0));
        Assert.Equal(0, editor.MoveUp(1));
        Assert.Equal(["Open", "Restore"], Labels(editor)[..2]);
        Assert.Equal(1, editor.MoveDown(0));
        Assert.False(editor.IsDefault);

        // A submenu of the user's own, filled from below it.
        var mine = editor.AddSubmenu(0, "Mine");
        Assert.Equal(1, mine);
        Assert.Equal(-1, editor.AddSubmenu(0, "   "));
        Assert.Equal(2, editor.MoveIntoSubmenuAbove(2));
        Assert.Equal(3, editor.MoveIntoSubmenuAbove(3));
        Assert.Equal(["Restore", "Mine", ">Open", ">Copy", "Copy original path"], Labels(editor)[..5]);
        // Only a line directly below a submenu goes into it.
        Assert.Equal(-1, editor.MoveIntoSubmenuAbove(0));
        Assert.Equal(-1, editor.MoveIntoSubmenuAbove(3));

        // The first line of a submenu moves up and out above it; the last moves down and out below it.
        Assert.Equal(1, editor.MoveUp(2));
        Assert.Equal(["Restore", "Open", "Mine", ">Copy", "Copy original path"], Labels(editor)[..5]);
        Assert.Equal(3, editor.MoveDown(3));
        Assert.Equal(["Restore", "Open", "Mine", "Copy", "Copy original path"], Labels(editor)[..5]);
        Assert.Equal(-1, editor.MoveOutOfSubmenu(0));

        // Adding below a submenu line puts the new item into it.
        var settings = editor.Choices().First(choice => choice.Label == "Open settings");
        Assert.Equal(3, editor.Add(2, settings));
        Assert.Equal(">Open settings", Labels(editor)[3]);
        Assert.Equal(-1, editor.Add(2, settings));
        Assert.Equal(3, editor.MoveOutOfSubmenu(3));
        Assert.Equal(2, editor.MoveIntoSubmenuAbove(3) - 1);

        Assert.True(editor.CanRename(2));
        Assert.False(editor.CanRename(0));
        Assert.True(editor.Rename(2, "  Often used "));
        Assert.False(editor.Rename(2, ""));
        Assert.False(editor.Rename(0, "Restore it"));
        Assert.Equal("Often used", editor.Rows[2].Label);

        var saved = Saved(editor);
        var bin = saved.ContextMenus[ContextMenuLayout.RecycleBin];
        Assert.Equal(["ctx-restore", "ctx-open", null, "ctx-copy", "ctx-copy-path"], bin.Take(5).Select(entry => entry.Id));
        Assert.Equal("Often used", bin[2].Name);
        Assert.Equal(["settings"], bin[2].Children!.Select(entry => entry.Id));
        Assert.Equal([ContextMenuLayout.RecycleBin], saved.ContextMenus.Keys);

        var menu = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.RecycleBin), saved);
        Assert.Equal(["ctx-restore", "ctx-open", ContextMenuLayout.UserSubmenuId, "ctx-copy"], menu.Take(4).Select(entry => entry.Id));
        Assert.Equal("overflow-settings", Assert.Single(menu[2].Children).Id);
    }

    [Fact]
    public void SubmenusNestNoDeeperThanTheLayoutAllows()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        editor.SelectMenu(ContextMenuLayout.RecycleBin);

        var a = editor.AddSubmenu(-1, "A");
        var b = editor.AddSubmenu(a, "B");
        Assert.Equal(a + 1, b);
        Assert.Equal(1, editor.Rows[b].Depth);
        // A submenu does not go inside B, which is two deep already: it is put after B, beside it.
        var c = editor.AddSubmenu(b, "C");
        Assert.Equal(b + 1, c);
        Assert.Equal(1, editor.Rows[c].Depth);
        Assert.Equal(-1, editor.MoveIntoSubmenuAbove(c));
        // An item does go inside B.
        var item = editor.Add(b, editor.Choices().First(choice => choice.Label == "Open settings"));
        Assert.Equal(2, editor.Rows[item].Depth);

        // A, which holds submenus, may not go into another submenu.
        var top = editor.AddSubmenu(-1, "Top");
        Assert.Equal(a, editor.MoveUp(top));
        Assert.Equal("A", editor.Rows[a + 1].Label);
        Assert.Equal(-1, editor.MoveIntoSubmenuAbove(a + 1));

        // Saved and read again, nothing was too deep to keep.
        var bin = Saved(editor).ContextMenus[ContextMenuLayout.RecycleBin];
        var savedA = Assert.Single(bin, entry => entry.Name == "A");
        Assert.Equal("settings", Assert.Single(Assert.Single(savedA.Children!).Children!).Id);
    }

    [Fact]
    public void WhatWasRemovedStaysRemovedAndAResetBringsItBack()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault(), Plugins);
        editor.Remove(Row(editor, "Git"));
        editor.Remove(Row(editor, "Quick Look"));
        Assert.Contains(editor.Choices(), choice => choice.Label == "Quick Look" && choice.Group == "Menu item");
        Assert.Contains(editor.Choices(), choice => choice.Label == "Git" && choice.Group == "Plugin menu");
        Assert.Contains(editor.Choices(), choice => choice.Label == "Pull" && choice.Group == "Git");
        // What cannot show in this menu, and commands that act on the selection, are not offered.
        Assert.DoesNotContain(editor.Choices(), choice => choice.Label == "Refresh" && choice.Group == "Menu item");
        Assert.DoesNotContain(editor.Choices(), choice => choice.Label == "Rename");
        Assert.DoesNotContain(editor.Choices(), choice => choice.Label == "Open" && choice.Group == "Menu item");

        var saved = Saved(editor);
        var request = ContextMenuLayout.Sample(ContextMenuLayout.File, Plugins);
        var menu = ContextMenuBuilder.Build(request, saved);
        Assert.DoesNotContain(menu, entry => entry.Id is "ctx-preview" or "ctx-plugin-menu:git");
        Assert.Contains(ContextMenuLayout.OfferKey(ContextMenuLayout.File, "ctx-preview"), saved.OfferedMenuItems);
        Assert.Contains(ContextMenuLayout.OfferKey(ContextMenuLayout.File, "ctx-plugin-menu:git"), saved.OfferedMenuItems);
        Assert.DoesNotContain(string.Join("\n", new ContextMenuEditor(saved, Plugins).Preview()), "Quick Look");

        // Loaded again, the removed items are still out, and the other menus are still the default ones.
        var again = new ContextMenuEditor(saved, Plugins);
        Assert.False(again.IsDefault);
        Assert.DoesNotContain("Git", Labels(again));
        Assert.DoesNotContain("Quick Look", Labels(again));
        Assert.Equal(saved.ToJson(), Saved(again).ToJson());
        again.SelectMenu(ContextMenuLayout.Folder);
        Assert.True(again.IsDefault);
        Assert.Contains("Git", Labels(again));

        // Reset: the default menu, and nothing saved for it.
        again.SelectMenu(ContextMenuLayout.File);
        again.Reset();
        Assert.True(again.IsDefault);
        Assert.Contains("Quick Look", Labels(again));
        Assert.Contains("Git", Labels(again));
        var reset = Saved(again);
        Assert.Empty(reset.ContextMenus);
        Assert.Empty(reset.OfferedMenuItems);
        Assert.Contains(ContextMenuBuilder.Build(request, reset), entry => entry.Id == "ctx-plugin-menu:git");
    }

    [Fact]
    public void AMenuWithEverythingRemovedIsTheDefaultOne()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        editor.SelectMenu(ContextMenuLayout.RecycleBin);
        while (editor.Rows.Count > 0)
        {
            editor.Remove(0);
        }

        Assert.Equal(-1, editor.Remove(0));
        Assert.Empty(Saved(editor).ContextMenus);
    }

    [Fact]
    public void ThePreviewShowsTheMenuForItsSample()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        var preview = editor.Preview();

        Assert.Equal("As it shows for a .txt file", editor.PreviewCaption);
        Assert.Equal("Open", preview[0]);
        Assert.DoesNotContain("Paste  (greyed out)", preview);
        Assert.Contains("Clipboard  ›", preview);
        Assert.Contains("    Paste as file…", preview);
        Assert.Contains("Organize  ›", preview);
        Assert.Contains("More actions  ›", preview);
        Assert.Contains("    Open terminal here", preview);
        Assert.Contains("────────", preview);
        // Go to link target is hidden for a file that is no link.
        Assert.DoesNotContain(preview, line => line.Contains("Go to link target", StringComparison.Ordinal));
    }

    [Fact]
    public void ResettingTheToolbarPageKeepsTheMenusAndTheMenusPageKeepsTheToolbar()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault());
        editor.Remove(0);
        var settings = UiSettings.CreateDefault();
        settings.CommandSurface.PrimaryToolbar = [CommandSurfaceItem.Command("settings")];
        editor.ApplyTo(settings.CommandSurface);
        Assert.Contains(UiSettings.ContextMenusPage, UiSettings.PagesWithDefaults);

        Assert.True(UiSettings.ResetPage(settings, "Toolbar"));
        Assert.Equal(CommandSurfaceLayout.DefaultPrimaryActionIds, settings.CommandSurface.VisiblePrimaryActionIds());
        Assert.Single(settings.CommandSurface.ContextMenus);
        Assert.NotEmpty(settings.CommandSurface.OfferedMenuItems);

        settings.CommandSurface.PrimaryToolbar = [CommandSurfaceItem.Command("settings")];
        Assert.True(UiSettings.ResetPage(settings, UiSettings.ContextMenusPage));
        Assert.Empty(settings.CommandSurface.ContextMenus);
        Assert.Empty(settings.CommandSurface.OfferedMenuItems);
        Assert.Equal(["settings"], settings.CommandSurface.VisiblePrimaryActionIds());
    }
}

/// <summary>
/// The Context menus page is WinUI markup and code that only builds on Windows. These read the source, so a page
/// that loses its wiring fails here too.
/// </summary>
public sealed class ContextMenuSettingsPageShapeTests
{
    private static string Read(string name)
    {
        var folder = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(folder, "SimpleFile.App")))
        {
            folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException("SimpleFile.App");
        }

        return File.ReadAllText(Path.Combine(folder, "SimpleFile.App", name));
    }

    [Fact]
    public void ThePageIsListedShownSearchedLoadedAndSaved()
    {
        var xaml = Read("SettingsWindow.xaml");
        var window = Read("SettingsWindow.xaml.cs");
        var state = Read("SettingsWindow.SettingsState.cs");

        Assert.Contains("<NavigationViewItem Content=\"Context menus\" Tag=\"Context menus\" />", xaml);
        Assert.Contains("<StackPanel x:Name=\"ContextMenusPanel\"", xaml);
        Assert.Equal("Context menus", UiSettings.ContextMenusPage);
        Assert.Contains("InitializeContextMenuEditor();", window);
        Assert.Contains("ApplyContextMenuLayout(settings.CommandSurface);", state);
        Assert.Contains("_contextMenuEditor.ApplyTo(surface);", state);
        // The picker's tags are the menu names the layout is saved under.
        foreach (var menu in ContextMenuLayout.Menus)
        {
            Assert.Contains($"Content=\"{ContextMenuLayout.Label(menu)}\" Tag=\"{menu}\"", xaml);
        }
    }

    [Fact]
    public void EveryHandlerTheMarkupNamesIsInTheCode()
    {
        var xaml = Read("SettingsWindow.xaml");
        var code = Read("SettingsWindow.ContextMenus.cs");
        var handlers = System.Text.RegularExpressions.Regex.Matches(xaml, "\"(OnContextMenu[A-Za-z]+)\"")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .ToList();

        Assert.True(handlers.Count >= 12, $"{handlers.Count} handlers");
        Assert.All(handlers, handler => Assert.Contains($"private void {handler}(object sender, ", code));
        foreach (var name in System.Text.RegularExpressions.Regex.Matches(code, @"\b(ContextMenu[A-Za-z]+(?:List|ComboBox|Button|Box|Caption|Text|Note))\b")
            .Select(match => match.Groups[1].Value).Distinct())
        {
            Assert.Contains($"x:Name=\"{name}\"", xaml);
        }
    }

    [Fact]
    public void TheRightClickMenuIsBuiltWithTheSavedLayoutAndThePageGetsThePluginGroups()
    {
        Assert.Contains(
            "ContextMenuBuilder.Build(request, _workspace?.Settings.CommandSurface)",
            Read("MainWindow.Commands.cs"));
        Assert.Contains("_settingsHost.PluginContextMenus = () => _pluginIntegration.Menus;", Read("MainWindow.xaml.cs"));
        Assert.Contains("settingsWindow.PluginContextMenus = PluginContextMenus?.Invoke() ?? [];", Read("SettingsWindowHost.cs"));
    }
}
