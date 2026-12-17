using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SelectionPresetTests
{
    private readonly ISettingsBackend _backend = new FileOperationService(new ConfigurableIpc());
    private SelectionPresets Library => new(_backend);

    private static SelectionPreset Item(string name) =>
        new(Guid.NewGuid(), name, new("*.md;*.txt", "draft*", "!isFolder && size > 1KiB", SelectionModeKind.Add));

    [Fact]
    public async Task ReloadedRulesAreCommandsThatPreviewTheCurrentViewWithoutStoringTheResult()
    {
        var notes = Item("Research notes");
        await Library.SaveAsync(null, notes);
        await Library.SaveAsync(null, Item("Articles"));
        var list = await Library.LoadAsync();
        Assert.Equal(["Articles", "Research notes"], list.Select(rule => rule.Name));
        var command = Assert.Single(AppCommandCatalog.PaletteMatches(list.Select(item => item.Command), "notes select"));
        Assert.Equal(notes.CommandId, command.Id);
        var current = SelectionSource.FromList([
            new FileEntry { Name = "draft.txt", Path = @"C:\Secret\draft.txt", Size = 2048 },
            new FileEntry { Name = "New.md", Path = @"C:\Secret\New.md", Size = 2048 },
            new FileEntry { Name = "small.md", Path = @"C:\Secret\small.md", Size = 1 },
        ], () => true);
        var preview = await current.PreviewAsync(list[1].Rule, IndexRanges.Of((2, 1)));
        Assert.Equal(["New.md", "small.md"], preview.Sample);
        Assert.Equal(1, preview.Matches);
        var json = await _backend.GetSettingAsync(SelectionPresets.SettingKey);
        Assert.DoesNotContain("Secret", json);
        Assert.DoesNotContain("New.md", json);
        Assert.DoesNotContain("Command", json);
    }

    [Fact]
    public async Task ConcurrentAddsSurviveAndSameRuleEditsRequireTheExpectedOriginal()
    {
        var jobs = Enumerable.Range(0, 10).Select(i => Library.SaveAsync(null, Item($"Set {i}")));
        await Task.WhenAll(jobs);
        var list = await Library.LoadAsync();
        Assert.Equal(10, list.Length);
        var first = list[0];
        var changed = first with { Name = "Renamed", Rule = first.Rule with { Mode = SelectionModeKind.Intersect } };
        await Library.SaveAsync(first, changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Library.SaveAsync(first, first with { Name = "Old" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Library.DeleteAsync(first));
        await Assert.ThrowsAsync<InvalidDataException>(() => Library.SaveAsync(changed, Item("Other")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Library.SaveAsync(null, Item("RENAMED")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Library.SaveAsync(null, changed with { Name = "Repeat ID" }));
        Assert.Contains(changed, await Library.LoadAsync());
        Assert.Equal(9, (await Library.DeleteAsync(changed)).Length);
        Assert.DoesNotContain(changed, await Library.LoadAsync());
    }

    [Fact]
    public async Task BadRulesAndCancellationLeaveTheLastValidVersionAlone()
    {
        var item = Item("Team");
        await Library.SaveAsync(null, item);
        foreach (var invalid in new SelectionPreset[]
        {
            item with { Name = "  " }, item with { Name = "left\u202eright" }, item with { Name = new string('X', 81) },
            item with { Id = Guid.Empty }, item with { Rule = null! },
            item with { Rule = new("folder/*.md") }, item with { Rule = new(new string('*', 1025)) },
            item with { Rule = new("*", When: "size > ") }, item with { Rule = new("*", When: "name") },
            item with { Rule = new("*", Mode: (SelectionModeKind)99) }, item with { Rule = new("*.jpg\r\n*.png") },
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Library.SaveAsync(item, invalid));
            Assert.Throws<InvalidDataException>(() => SelectionPresets.Parse(JsonSerializer.Serialize(new[] { invalid })));
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Library.DeleteAsync(item, new CancellationToken(true)));
        Assert.Equal(item, Assert.Single(await Library.LoadAsync()));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("[{\"Name\":\"N\",\"Name\":\"K\"}]")]
    public async Task MalformedLibrariesNeverBecomeEmptyDuringAWrite(string value)
    {
        await _backend.SetSettingAsync(SelectionPresets.SettingKey, value);
        await Assert.ThrowsAsync<InvalidDataException>(() => Library.SaveAsync(null, Item("New")));
        Assert.Equal(value, await _backend.GetSettingAsync(SelectionPresets.SettingKey));
    }

    [Fact]
    public void RejectsRepeatedNamesAndLimitsUntrustedSettings()
    {
        var item = Item("Work");
        Assert.Throws<InvalidDataException>(() => SelectionPresets.Parse(JsonSerializer.Serialize(new[] { item, Item("WORK") })));
        Assert.Throws<InvalidDataException>(() => SelectionPresets.Parse(JsonSerializer.Serialize(new[] { item, item with { Name = "Repeat" } })));
        Assert.Throws<InvalidDataException>(() => SelectionPresets.Parse(new string(' ', 512 * 1024) + "[]"));
        var tooMany = Enumerable.Range(0, SelectionPresets.Maximum + 1).Select(i => Item($"Group {i}")).ToArray();
        Assert.Throws<InvalidDataException>(() => SelectionPresets.Parse(JsonSerializer.Serialize(tooMany)));
        Assert.Equal(SelectionPresets.Maximum, SelectionPresets.Parse(JsonSerializer.Serialize(tooMany[..^1])).Length);
    }
}
