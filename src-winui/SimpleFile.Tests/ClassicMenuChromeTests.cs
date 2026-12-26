using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ClassicMenuChromeTests
{
    [Fact]
    public void HeadingKeysDoNotStealPreviewFocusPathOrCustomGestures()
    {
        var assigned = ClassicMenuChrome.AccessKeys(["Alt+P", "alt+D", "Alt+F", "Alt+E", "Alt+G"]);
        Assert.Equal(ClassicMenuChrome.Headings, assigned.Keys);
        Assert.DoesNotContain(assigned.Values, key => string.IsNullOrEmpty(key) || "PDFEG".Contains(key));
        Assert.Equal(assigned.Count, assigned.Values.Distinct().Count());
    }

    [Fact]
    public void FlyoutKeysAreUniquePerLevelEvenForRepeatedDynamicLabels()
    {
        string[] shortcuts = ["alt+c", "Alt+T", "Ctrl+F"];
        var labels = new[] { "Copy", "Transfer", "Filter", "東京" }
            .Concat(Enumerable.Repeat("My workflow", 32)).ToArray();
        var tips = ClassicMenuChrome.ItemKeys(labels, shortcuts);
        Assert.Equal(labels.Length, tips.Distinct().Count());
        Assert.All(tips, key =>
        {
            Assert.NotEmpty(key);
            Assert.DoesNotContain(key[0], "PDCT");
            Assert.DoesNotContain(tips, other => other.Length > key.Length && other.StartsWith(key, StringComparison.Ordinal));
        });
        Assert.Equal("F", tips[2]);
        Assert.Equal(tips[0], ClassicMenuChrome.ItemKeys(["Copy"], shortcuts).Single());
        Assert.Equal(tips, ClassicMenuChrome.ItemKeys(labels, shortcuts));
    }

    [Fact]
    public void ReservedAlphabetNeverStealsAnApplicationShortcut()
    {
        var reserved = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(c => "Alt+" + c);
        Assert.All(ClassicMenuChrome.ItemKeys(["Delete", "Settings"], reserved), key => Assert.Empty(key));
    }

    [Fact]
    public void EditSelectAllKeepsTheExistingActionWhenItsShortcutChangesOrIsCleared()
    {
        var layout = ClassicMenuLayout.Project(AppCommandCatalog.BuiltIn, new ContextMenuRequest(),
            (_, _) => true, new(CommandSurfaceLayout.CreateDefault(), ToolbarActionCatalog.All, [], _ => false));
        ClassicMenuItem Selection(Dictionary<string, List<string>>? overrides)
        {
            var edit = ClassicMenuChrome.WithFlyouts(layout, true, overrides).Single(m => m.Title == "Edit");
            return Assert.Single(edit.Groups.SelectMany(g => g.Items), item => item.Id == "selection.all");
        }
        var original = Selection(null);
        Assert.Equal("Select all", original.Label);
        Assert.Equal("Ctrl+A", original.Shortcut);
        Assert.Equal(original with { Shortcut = "Ctrl+Alt+A" }, Selection(new() { ["selection.all"] = ["Ctrl+Alt+A"] }));
        Assert.Equal(original with { Shortcut = "" }, Selection(new() { ["selection.all"] = [] }));

        var pane = new ExplorerPane(PaneId.Primary);
        var opened = new ClassicMenuInvocation(original, new(pane, []));
        Assert.True(opened.CanDispatch(new(original, new(pane, []))));
        pane.BumpContentVersion();
        Assert.False(opened.CanDispatch(new(original, new(pane, []))));
    }

    [Theory]
    [InlineData(600, "labels", true, false)]
    [InlineData(420, "labels", false, false)]
    [InlineData(330, "labels", false, true)]
    [InlineData(700, "icons", false, false)]
    public void NavigationCompactsBeforeHidingControls(double width, string style, bool labels, bool hidden)
    {
        var layout = ClassicNavigation.ForWidth(width, style);
        Assert.Equal(labels, layout.Labels);
        Assert.Equal(hidden ? 2 : 0, layout.Hidden.Count);
        Assert.Equal(["dual-pane", "view-options"], ClassicNavigation.Controls);
        Assert.All(layout.Hidden, id => Assert.Contains(id, ClassicNavigation.Controls));
    }

    [Fact]
    public void NativeFlyoutAdaptersAreReachableWithoutMutatingLegacyRows()
    {
        var saved = CommandSurfaceLayout.CreateDefault();
        var before = saved.Signature();
        var layout = ClassicMenuLayout.Project(AppCommandCatalog.BuiltIn, new ContextMenuRequest(),
            (_, _) => true, new(saved, ToolbarActionCatalog.All, [], _ => false));
        var menus = ClassicMenuChrome.WithFlyouts(layout, false);
        Assert.Equal(ClassicMenuChrome.Headings, menus.Select(m => m.Title));
        var entries = menus.SelectMany(m => m.Groups.SelectMany(g => g.Items.Select(i => (m.Title, Item: i)))).ToList();
        Assert.Equal("Edit", Assert.Single(entries, e => e.Item.Id == "settings").Title);
        Assert.Equal("View", Assert.Single(entries, e => e.Item.Id == "view-options").Title);
        Assert.Equal("View", Assert.Single(entries, e => e.Item.Id == "profiles").Title);
        Assert.False(Assert.Single(entries, e => e.Item.Id == "new:empty").Item.Enabled);
        Assert.Equal(before, saved.Signature());
    }
}
