using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ShortcutControllerTests
{
    [Fact]
    public async Task EveryPaletteCommandAndItsSavedShortcutRunTheSameHandlerOnce()
    {
        var commands = new RecordingCommands();
        var shortcuts = new ShortcutController(commands.Dispatcher, new Dictionary<string, Func<Task>>(), _ => false);
        foreach (var command in AppCommandCatalog.BuiltIn)
        {
            var shortcutId = CommandShortcutMap.ShortcutIdFor(command.Id);
            Assert.NotNull(shortcutId);
            Assert.Equal(command.Id, CommandShortcutMap.CommandIdFor(shortcutId));
            await shortcuts.ExecuteAsync(shortcutId, default);
            Assert.Equal(command.Id, Assert.Single(commands.Calls));
            commands.Calls.Clear();
        }
    }

    [Fact]
    public async Task KeyboardOnlyActionsAndWorkflowsUseTheirOwnRoutes()
    {
        var commands = new RecordingCommands();
        var shortcuts = new ShortcutController(commands.Dispatcher,
            new Dictionary<string, Func<Task>> { ["tabs.next"] = () => commands.Record("next") }, _ => false);
        await shortcuts.ExecuteAsync("tabs.next", default);
        await shortcuts.ExecuteAsync("workflow:send", default);
        await shortcuts.ExecuteAsync("command.delete", default);
        await shortcuts.ExecuteAsync("command.plugin:example:action", default);
        Assert.Equal(["next", "workflow workflow:send"], commands.Calls);
    }

    [Theory]
    [InlineData("commandPalette.open", "command-palette")]
    [InlineData("search.everywhere", "search-everywhere")]
    public async Task HomeCanHandleItsOwnSearchAndPaletteWithoutDoubleDispatch(string id, string canonical)
    {
        var commands = new RecordingCommands();
        var shortcuts = new ShortcutController(commands.Dispatcher, new Dictionary<string, Func<Task>>(),
            key => { commands.Calls.Add("home " + key); return true; });
        var home = new ShortcutContext(HomeOpen: true);
        Assert.Equal(ShortcutTarget.Window, ShortcutController.Route(id, false, home));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("file.delete.trash", true, home));
        await shortcuts.ExecuteAsync(id, home);
        await shortcuts.ExecuteAsync(id, default);
        Assert.Equal(["home " + id, canonical], commands.Calls);
    }

    [Theory]
    [InlineData("file.delete.permanent")]
    [InlineData("tabs.jump")]
    [InlineData("workflow:send")]
    [InlineData("help.keyboard")]
    public void DialogsAndPaletteRetainTheirKeysEvenWithAnActiveProvider(string id)
    {
        var provider = new ShortcutContext(ProviderFocused: true);
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route(id, false, provider with { DialogOpen = true }));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route(id, false, provider with { PaletteOpen = true }));
    }

    [Fact]
    public void ProviderKeysNeverTargetLocalFiles()
    {
        var provider = new ShortcutContext(ProviderFocused: true);
        var editor = provider with { TextInputFocused = true };
        Assert.Equal(ShortcutTarget.Provider, ShortcutController.Route("file.delete.trash", true, provider));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("file.delete.trash", true, editor));
        Assert.Equal(ShortcutTarget.Provider, ShortcutController.Route("path.focus", false, editor));
    }

    [Theory]
    [InlineData("nav.back")]
    [InlineData("quickLook.toggle")]
    [InlineData("pane.switch")]
    [InlineData("command.file-parts")]
    [InlineData("workflow:send")]
    public void BareKeysRequireFileListFocus(string id)
    {
        var pane = new ShortcutContext(DualPaneEnabled: true);
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route(id, true, pane));
        Assert.Equal(ShortcutTarget.Window, ShortcutController.Route(id, true, pane with { FileListFocused = true }));
    }

    [Fact]
    public void ModifiedNavigationIsWindowWideButEditingAndPaneGuardsStillApply()
    {
        var text = new ShortcutContext(TextInputFocused: true);
        Assert.Equal(ShortcutTarget.Window, ShortcutController.Route("nav.back", false, text));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("nav.back", true, text));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("file.copy", false, text));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("file.rename", true, new(EditingPath: true)));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("pane.switch", true, new(FileListFocused: true)));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("workflow:send", false, default));
        Assert.Equal(ShortcutTarget.Yield, ShortcutController.Route("command.delete", false, default));
    }

    [Fact]
    public async Task EditingThePathDoesNotCloseOrReopenTabsOrRefresh()
    {
        var commands = new RecordingCommands();
        var shortcuts = new ShortcutController(commands.Dispatcher,
            new Dictionary<string, Func<Task>> { ["tabs.close"] = () => commands.Record("close") }, _ => false);
        foreach (var id in new[] { "tabs.close", "tabs.reopen", "directory.refresh" })
            await shortcuts.ExecuteAsync(id, new(EditingPath: true));
        Assert.Empty(commands.Calls);
    }
}
