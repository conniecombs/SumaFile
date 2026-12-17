using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

[Collection("Plugin catalogs")]
public sealed class HelpCatalogTests
{
    [Fact]
    public void EveryTopicOpensAReviewedToolWithoutMutations()
    {
        var topics = new HelpCatalog(null).Topics(" ");
        Assert.Equal(topics.Length, topics.DistinctBy(row => row.Title).Count());
        // This is a deliberate allowlist. A typo must not open an unrelated command or change files.
        string[] approved = ["home-dashboard", "find-tab", "filter", "find-files", "search-everywhere", "view-file",
            "compare-files", "sync-folders", "transfer-to", "unfinished-transfers", "select-by-rule",
            "find-annotations", "display-rules", "advanced-rename", "workflows", "file-parts", "export-file-list",
            "view-archive", "space-map", "duplicate-checker", "disk-cleanup", "settings"];
        Assert.Equal(approved.Order(), topics.Select(row => row.Action.Id).Order());
        Assert.All(topics, row =>
        {
            Assert.Equal(row.Topic.Command, row.Action.Id);
            Assert.True(row.Topic.Steps.Length >= 3);
            Assert.All(row.Topic.Steps, step => Assert.False(string.IsNullOrWhiteSpace(step)));
        });
    }

    [Theory]
    [InlineData("contents log", "find-files")]
    [InlineData("RESTORE   mirror", "sync-folders")]
    [InlineData("0x1000", "view-file")]
    [InlineData("transfer restart", "unfinished-transfers")]
    [InlineData("SHA-256 numbered", "file-parts")]
    [InlineData("csv report", "export-file-list")]
    [InlineData("hasLabel", "display-rules")]
    [InlineData("logs diagnostic", "settings")]
    [InlineData("duplicate streams", "duplicate-checker")]
    [InlineData("large reclaim", "disk-cleanup")]
    [InlineData("undo import", "settings")]
    public void TaskSearchFindsStepsAndKeywords(string words, string expected)
    {
        var results = new HelpCatalog(null).Topics(words);
        Assert.Contains(results, row => row.Action.Id == expected);
    }

    [Fact]
    public void ShortcutResultsAndGuideUseCurrentBindingsIncludingClearedKeys()
    {
        var map = new Dictionary<string, List<string>> { ["file.view"] = ["Ctrl+Alt+Y"], ["file.transferTo"] = [] };
        var help = new HelpCatalog(map);
        Assert.Empty(help.Shortcuts("Ctrl+Alt+I"));
        Assert.Empty(help.Topics("Ctrl+Alt+I"));
        Assert.Equal("file.view", Assert.Single(help.Shortcuts("Alt + Ctrl + Y")).Id);
        Assert.Equal("Ctrl+Alt+Y", Assert.Single(help.Topics("Ctrl+Alt+Y")).Action.Shortcut);
        Assert.Empty(help.Topics("").Single(row => row.Action.Id == "transfer-to").Action.Shortcut!);
        Assert.Equal(2, help.Shortcuts("", modifiedOnly: true).Length);
        Assert.Equal("file.transferTo", Assert.Single(help.Shortcuts("unassigned", modifiedOnly: true)).Id);
        map.Clear();
        Assert.Equal(2, help.Shortcuts("", modifiedOnly: true).Length);
        Assert.Empty(new HelpCatalog(map).Shortcuts("", modifiedOnly: true));
    }

    [Fact]
    public void ShortcutLookupDistinguishesAKeyFromTheSameKeyWithAModifier()
    {
        var help = new HelpCatalog(null);
        Assert.Equal(KeyboardShortcutMap.Defaults.Count, help.Shortcuts("").Length);
        Assert.Equal("selection.invert", Assert.Single(help.Shortcuts("Ctrl+I")).Id);
        Assert.Equal("file.view", Assert.Single(help.Shortcuts("Ctrl+Alt+I")).Id);
        Assert.Equal("file.view", Assert.Single(help.Shortcuts("tools hex")).Id);
        Assert.Empty(help.Shortcuts("never appears here"));
        Assert.Empty(help.Topics("never appears here"));
    }
}
