using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class DisplayRulesTests
{
    private static FileEntry Item(string name, ulong size = 0) => new()
    {
        Name = name, Size = size, Path = @"D:\Samples\" + name, Modified = "2026-04-10T13:00:00-05:00",
    };

    [Fact]
    public void ExamplesCanBeCompiledAndRestoredWithStableIds()
    {
        var rules = new DisplayRules(DisplayRule.Examples, RowSpacing.Compact);
        var restored = DisplayRules.FromJson(rules.ToJson());
        Assert.Equal(RowSpacing.Compact, restored.Spacing);
        Assert.Equal(rules.Rules.ToArray(), restored.Rules);
        var file = FileVariables.From(Item("Sample.JpG", 2621440), new DateTimeOffset(2026, 4, 18, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("2.5", restored.Cell(restored.Rules.Single(r => r.Name == "Size (MiB)").ColumnId, file));
        Assert.Equal("JPG", restored.Cell(restored.Rules.Single(r => r.Name == "Format").ColumnId, file));
        Assert.Equal("Pictures", restored.Highlight(file)?.Name);
        var settings = new UiSettings { DisplayRules = rules };
        Assert.Equal(rules.ToJson(), JsonSerializer.Deserialize<UiSettings>(
            JsonSerializer.Serialize(settings))!.DisplayRules.ToJson());
    }

    [Fact]
    public void SortAndFilterUseTypedValuesAndNeverMutateOriginals()
    {
        var column = new DisplayRule("Block count", "bytes / 512");
        var pane = new ExplorerPane(PaneId.Primary)
        {
            SortBy = column.ColumnId,
            Entries = [Item("Delta", 6144), Item("Beta", 1024), Item("Alpha", 1024),
                new() { Name = "Zulu", IsDir = true }, new() { Name = "Private", IsHidden = true }],
        };
        pane.SetRules(new DisplayRules([column]));
        var sorted = pane.VisibleEntries(false, "");
        Assert.Equal(["Zulu", "Alpha", "Beta", "Delta"], sorted.Select(e => e.Name));
        Assert.Same(sorted, pane.VisibleEntries(false, ""));
        pane.SetSort(column.ColumnId);
        Assert.Equal(["Zulu", "Delta", "Alpha", "Beta"], pane.VisibleEntries(false, "").Select(e => e.Name));
        Assert.Equal(["Delta", "Beta"], pane.VisibleEntries(false, "ta").Select(e => e.Name));
        Assert.Equal("Delta", pane.Entries[0].Name);
        pane.SetRules(new DisplayRules([column with { Formula = "0-size" }]));
        Assert.Equal(["Zulu", "Alpha", "Beta", "Delta"], pane.VisibleEntries(false, "").Select(e => e.Name));
        pane.SetRules(DisplayRules.Empty);
        Assert.Equal("name", pane.SortBy);
        Assert.True(pane.SortAscending);
    }

    [Fact]
    public void ErrorsSortLastAndDoNotBlockOtherHighlights()
    {
        var col = new DisplayRule("Ratio", "1 / size");
        var rules = new DisplayRules([col, new("First", "1 / size < 1", DisplayEffect.Amber),
            new("Empty", "bytes == 0", DisplayEffect.Red), new("All", "true", DisplayEffect.Green)]);
        var input = new[] { Item("Empty"), Item("Two", 2), Item("One", 1) };
        var file = FileVariables.From(input[0], DateTimeOffset.Now);
        Assert.Equal("—", rules.Cell(col.ColumnId, file));
        Assert.Equal(DisplayEffect.Red, rules.Highlight(file)?.Effect);
        Assert.Equal(["Two", "One", "Empty"], rules.Sort(col.ColumnId, input, true, false, true).Select(e => e.Name));
        Assert.Equal(["One", "Two", "Empty"], rules.Sort(col.ColumnId, input, false, false, true).Select(e => e.Name));
    }

    [Fact]
    public async Task SavedColumnsRemainPerPaneAndKeepWidthsAndPositionsOnEdit()
    {
        var ops = new FileOperationService(new ConfigurableIpc());
        var workspace = new ExplorerWorkspace(new FakeExplorerBackend(), ops);
        var col = new DisplayRule("Letters", "length(stem)");
        var rules = new DisplayRules([col], RowSpacing.Spacious);
        workspace.SetDisplayRules(PaneId.Primary, rules);
        var primary = workspace.PrimaryColumns;
        var secondary = workspace.SecondaryColumns;
        Assert.True(primary.IsVisible(col.ColumnId));
        Assert.False(secondary.IsVisible(col.ColumnId));
        Assert.True(primary.Move(col.ColumnId, 1));
        primary.Resize(col.ColumnId, 175);
        var next = new DisplayRules([col with { Name = "Length", Formula = "length(name)" }], RowSpacing.Compact);
        workspace.SetDisplayRules(PaneId.Secondary, next);
        Assert.False(secondary.IsVisible(col.ColumnId));
        Assert.Equal(175, primary.WidthOf(col.ColumnId));
        Assert.Equal(col.ColumnId, primary.VisibleIds[1]);
        Assert.Equal("Length", primary.Find(col.ColumnId)?.Label);
        var compact = primary.EffectiveForPaneWidth(500, true, false);
        Assert.True(compact.IsVisible(col.ColumnId));
        Assert.Same(next, compact.Rules);

        await WorkspaceSettingsStore.SaveAsync(ops, workspace.Settings, primary, secondary, false, [], [], default);
        var restored = await WorkspaceSettingsStore.LoadAsync(ops, default);
        var copy = new ExplorerWorkspace(new FakeExplorerBackend(), ops);
        copy.ApplyUiSettings(restored.Settings);
        Assert.Equal(primary.VisibleIds, copy.PrimaryColumns.VisibleIds);
        Assert.Equal(175, copy.PrimaryColumns.WidthOf(col.ColumnId));
        Assert.False(copy.SecondaryColumns.IsVisible(col.ColumnId));
        Assert.Equal(next.ToJson(), copy.PrimaryColumns.Rules.ToJson());
        copy.SetDisplayRules(PaneId.Primary, DisplayRules.Empty);
        Assert.Null(copy.PrimaryColumns.Find(col.ColumnId));
        Assert.DoesNotContain(col.ColumnId, copy.PrimaryColumns.VisibleIds);
    }

    [Fact]
    public void FolderFormatsRecognizeCalculatedIdsAndIgnoreUnknownOnes()
    {
        var rule = new DisplayRule("Folder", "folder");
        var options = new FolderViewOptions
        {
            VisibleColumnIds = ["name", rule.ColumnId, "calc-random", "foreign"],
            ColumnWidths = new() { [rule.ColumnId] = 10, ["foreign"] = 73 },
        };
        options.Normalize();
        Assert.Equal(["name", rule.ColumnId], options.VisibleColumnIds);
        Assert.Equal(48, Assert.Single(options.ColumnWidths!).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("name > 1")]
    [InlineData("index")]
    [InlineData("index + 1")]
    [InlineData("shell()")]
    public void BadFormulaIsRejectedAtEditTime(string expression)
    {
        Assert.Throws<InvalidDataException>(() => new DisplayRules([new("Check", expression)]));
    }

    [Fact]
    public void MalformedSettingsAndRepeatedKeysCannotBreakStartup()
    {
        Assert.Same(DisplayRules.Empty, DisplayRules.FromJson(@"{bad"));
        Assert.Same(DisplayRules.Empty, DisplayRules.FromJson("""{"Rules":[null]}"""));
        var rule = new DisplayRule("Name", "name");
        Assert.Throws<InvalidDataException>(() => new DisplayRules([rule, rule with { Name = "Also" }]));
        Assert.Throws<InvalidDataException>(() => new DisplayRules([rule, new(" Name ", "stem")]));
        Assert.Throws<InvalidDataException>(() => new DisplayRules([new("Links", "name", DisplayEffect.Green)]));
        Assert.Throws<InvalidDataException>(() => new DisplayRules(Enumerable.Range(0, 25)
            .Select(n => new DisplayRule(n.ToString(), "size")).ToArray()));
    }

    [Theory]
    [InlineData(RowSpacing.Compact, 22)]
    [InlineData(RowSpacing.Standard, 28)]
    [InlineData(RowSpacing.Spacious, 36)]
    public void HeightRespectsIconSize(RowSpacing spacing, int minimum)
    {
        var rules = new DisplayRules([], spacing);
        Assert.Equal(minimum, rules.RowHeight(16));
        Assert.True(rules.RowHeight(48) >= 48);
    }
}
