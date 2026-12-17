using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FolderFilterPresetTests
{
    [Fact]
    public async Task AFilterCanBeEditedRemovedAndRestoredWithoutLosingItsPaletteCommand()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var first = new FolderFilterPreset(Guid.NewGuid(), "Photo edit", "*.jpg;!draft*;size:>2MiB");
        var library = await FolderFilterPresets.ReadAsync(ops);
        library.Put(first);
        Assert.True(library.Changed);
        Assert.Empty(ipc.Settings);
        await library.CommitAsync(ops);
        Assert.DoesNotContain("Command", ipc.Settings[FolderFilterPresets.SettingKey]);
        var edit = await FolderFilterPresets.ReadAsync(ops);
        Assert.Equal(first, Assert.Single(edit.Items));
        Assert.False(edit.Changed);
        var renamed = first with { Name = "Final selects", Query = "*.jpg;*.jpeg" };
        edit.Put(renamed);
        await edit.CommitAsync(ops);
        var saved = await FolderFilterPresets.ReadAsync(ops);
        Assert.Equal(renamed, Assert.Single(saved.Items));
        Assert.Equal(first.Command.Id, saved.Items[0].CommandId);
        var file = await SettingsArchive.ExportAsync(ops, "3", DateTimeOffset.Now);
        saved.Remove(first.Id);
        await saved.CommitAsync(ops);
        Assert.Empty((await FolderFilterPresets.ReadAsync(ops)).Items);
        Assert.Equal(1, (await SettingsArchive.ImportAsync(ops, file, "3", DateTimeOffset.Now)).Applied);
        Assert.Equal(renamed, Assert.Single((await FolderFilterPresets.ReadAsync(ops)).Items));
        Assert.True(await SettingsArchive.UndoImportAsync(ops));
        Assert.Empty((await FolderFilterPresets.ReadAsync(ops)).Items);
    }

    [Fact]
    public async Task TheLibraryDoesNotOverwriteASecondWindowsEdits()
    {
        var ops = new FileOperationService(new ConfigurableIpc());
        var mine = await FolderFilterPresets.ReadAsync(ops);
        var other = await FolderFilterPresets.ReadAsync(ops);
        mine.Put(new(Guid.NewGuid(), "Pictures", "*.jpg"));
        other.Put(new(Guid.NewGuid(), "PDF", "*.pdf"));
        await other.CommitAsync(ops);
        await Assert.ThrowsAsync<IOException>(() => mine.CommitAsync(ops));
        Assert.Equal("PDF", Assert.Single((await FolderFilterPresets.ReadAsync(ops)).Items).Name);
    }

    [Fact]
    public void InvalidChangesCannotPoisonTheWorkingCopy()
    {
        var saved = new FolderFilterPresets(null);
        var first = new FolderFilterPreset(Guid.NewGuid(), "Reports", "*.pdf");
        saved.Put(first);
        Assert.Throws<InvalidDataException>(() => saved.Put(first with { Name = " " }));
        Assert.Throws<InvalidDataException>(() => saved.Put(first with { Query = "size:3X" }));
        Assert.Throws<InvalidDataException>(() => saved.Put(first with { Id = Guid.NewGuid(), Name = "reports" }));
        Assert.Throws<InvalidDataException>(() => FolderFilterPresets.Parse("[{}]"));
        Assert.Equal(first, Assert.Single(saved.Items));
        saved.Remove(first.Id);
        Assert.False(saved.Changed);
    }

    [Fact]
    public void QuestionMarkIsALiveMaskOnlyInFilterMode()
    {
        Assert.Equal(OmnibarIntentKind.Filter, OmnibarIntentParser.Parse("?og.*", OmnibarMode.Filter).Kind);
        Assert.Equal(OmnibarIntentKind.Search, OmnibarIntentParser.Parse("?og.*", OmnibarMode.Navigate).Kind);
    }
}
