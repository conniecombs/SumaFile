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
