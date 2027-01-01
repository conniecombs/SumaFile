using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class InspectContextMenuTests
{
    private static readonly PluginContextMenuGroup[] Plugins =
    [
        new("mix", "Inspect", [new("plugin:mix:summary", "Summarize file types", "")]),
        new("tags", "Inspect", [
            new("plugin:tags:suggest", "Suggest image labels", "selectionCount > 0"),
            new("plugin:tags:apply", "Auto-tag selected images", "selectionCount > 0"),
        ]) { PluginName = "Image labels" },
        new("text", "Inspect", [new("plugin:text:format", "Inspect text format", "selectionCount == 1")]),
    ];

    [Theory]
    [InlineData(ContextMenuLayout.File)]
    [InlineData(ContextMenuLayout.Folder)]
    [InlineData(ContextMenuLayout.Several)]
    public void OneInspectMenuKeepsVisibleCommandsInPluginOrder(string menu)
    {
        var entries = ContextMenuBuilder.Build(ContextMenuLayout.Sample(menu, Plugins));
        var inspect = Assert.Single(entries, entry => entry.Label == "Inspect");
        List<string> expected = ["plugin:mix:summary", "plugin:tags:suggest", "plugin:tags:apply"];
        if (menu != ContextMenuLayout.Several)
        {
            expected.Add("plugin:text:format");
        }

        Assert.Equal(expected, inspect.Children.Select(item => item.Id));
    }

    [Fact]
    public void BackgroundShowsOnlyTheApplicablePluginAndHidesAnEmptyMenu()
    {
        var entries = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.Background, Plugins));
        var inspect = Assert.Single(entries, entry => entry.Label == "Inspect");
        Assert.Equal("plugin:mix:summary", Assert.Single(inspect.Children).Id);

        var withoutMix = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.Background, Plugins[1..]));
        Assert.DoesNotContain(withoutMix, entry => entry.Label == "Inspect");
    }

    [Fact]
    public void TheFirstVisibleInspectorSetsThePositionAndEachCommandKeepsItsOwner()
    {
        var request = new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectionDecorationPlugins = new HashSet<string> { "second", "third" },
            PluginMenus = [
                new("first", "Inspect", [new("plugin:first:show", "Show", "hasDecoration")]),
                new("notes", "Notes", [new("plugin:notes:add", "Add note", "")]),
                new("second", "Inspect", [new("plugin:second:show", "Show", "hasDecoration")]),
                new("third", "Inspect", [new("plugin:third:show", "Show", "hasDecoration")]),
            ],
        };

        var groups = ContextMenuBuilder.Build(request)
            .Where(entry => entry.Id.StartsWith(ContextMenuLayout.PluginGroupPrefix, StringComparison.Ordinal));
        Assert.Collection(groups,
            notes => Assert.Equal("Notes", notes.Label),
            inspect => Assert.Equal(["plugin:second:show", "plugin:third:show"], inspect.Children.Select(item => item.Id)));
    }

    [Fact]
    public void EditorKeepsPluginsIndividuallyRemovableAndPreviewsOneMenu()
    {
        var editor = new ContextMenuEditor(CommandSurfaceLayout.CreateDefault(), Plugins);
        var row = editor.Rows.ToList().FindIndex(item => item.Detail.Contains("Image labels", StringComparison.Ordinal));
        Assert.True(row >= 0);
        Assert.Single(editor.Preview(), line => line.StartsWith("Inspect ", StringComparison.Ordinal));
        editor.Remove(row);

        var layout = CommandSurfaceLayout.CreateDefault();
        editor.ApplyTo(layout);
        var saved = CommandSurfaceLayout.FromJson(layout.ToJson());
        var entries = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.File, Plugins), saved);
        var inspect = Assert.Single(entries, entry => entry.Label == "Inspect");
        Assert.Equal(["plugin:mix:summary", "plugin:text:format"], inspect.Children.Select(item => item.Id));

        var reopened = new ContextMenuEditor(saved, Plugins);
        var choice = Assert.Single(reopened.Choices(), item => item.Label == "Inspect");
        Assert.Contains("Image labels", choice.DisplayText);
        reopened.Add(-1, choice);
        Assert.Contains(reopened.Preview(), line => line.Trim() == "Auto-tag selected images");
    }

    [Fact]
    public void SavedPositionsAreCombinedOnlyWithinTheSameParent()
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        layout.ContextMenus[ContextMenuLayout.File] =
        [
            ContextMenuLayoutEntry.PluginGroup("text"),
            ContextMenuLayoutEntry.Submenu(null, "Inspect", [ContextMenuLayoutEntry.PluginGroup("tags")]),
            ContextMenuLayoutEntry.PluginGroup("mix"),
        ];

        var entries = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.File, Plugins), layout);
        Assert.Collection(entries.Where(entry => entry.Label == "Inspect"),
            shared => Assert.Equal(["plugin:text:format", "plugin:mix:summary"], shared.Children.Select(item => item.Id)),
            custom =>
            {
                Assert.Equal(ContextMenuLayout.UserSubmenuId, custom.Id);
                var nested = Assert.Single(custom.Children);
                Assert.Equal(["plugin:tags:suggest", "plugin:tags:apply"], nested.Children.Select(item => item.Id));
            });
    }
}
