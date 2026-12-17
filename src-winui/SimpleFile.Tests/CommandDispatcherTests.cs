using SimpleFile.Core;
using SimpleFile.PluginHost;
using Xunit;

namespace SimpleFile.Tests;

internal sealed class RecordingCommands
{
    internal List<string> Calls { get; } = [];
    internal Dictionary<string, Func<Task>> Handlers { get; } = new(StringComparer.Ordinal);
    internal CommandDispatcher Dispatcher { get; }

    internal RecordingCommands()
    {
        foreach (var command in AppCommandCatalog.BuiltIn)
            Handlers.Add(command.Id, () => Record(command.Id));
        Dispatcher = new CommandDispatcher(Handlers,
            id => Record("filter " + id), id => Record("selection " + id), id => Record("workflow " + id),
            static id => PluginManager.TryParseHostCommandId(id, out _, out _), id => Record("plugin " + id));
    }

    internal Task Record(string value)
    {
        Calls.Add(value);
        return Task.CompletedTask;
    }
}

public sealed class CommandDispatcherTests
{
    [Theory]
    [InlineData("ctx-rename", "rename")]
    [InlineData("ctx-folder-info", "folder-properties")]
    [InlineData("overflow-settings", "settings")]
    [InlineData("overflow-new-folder", "new-folder")]
    [InlineData("preview", "preview")]
    public async Task AliasesAndDirectCommandsDispatchExactlyOnce(string id, string expected)
    {
        var commands = new RecordingCommands();
        Assert.True(await commands.Dispatcher.TryExecuteAsync(id));
        Assert.Equal([expected], commands.Calls);
    }

    [Theory]
    [InlineData("folder-filter:recent", "filter")]
    [InlineData("selection-preset:photos", "selection")]
    [InlineData("workflow:send", "workflow")]
    [InlineData("plugin:example.panel:show", "plugin")]
    public async Task DynamicCommandsKeepTheirFullIdAndTakePrecedence(string id, string route)
    {
        var commands = new RecordingCommands();
        commands.Handlers[id] = () => commands.Record("wrong");
        Assert.True(await commands.Dispatcher.TryExecuteAsync(id));
        Assert.Equal([route + " " + id], commands.Calls);
    }

    [Theory]
    [InlineData("ctx-open")]
    [InlineData("ctx-extract-folder")]
    [InlineData("plugin::show")]
    [InlineData("unknown")]
    public async Task UnregisteredIdsLeaveTheContextMenuFreeToHandleThem(string id)
    {
        var commands = new RecordingCommands();
        Assert.False(await commands.Dispatcher.TryExecuteAsync(id));
        Assert.Empty(commands.Calls);
    }

    [Fact]
    public async Task AFailedHandlerIsAwaitedAndDoesNotFallThrough()
    {
        var commands = new RecordingCommands();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Handlers["preview"] = () => saved.Task;
        var pending = commands.Dispatcher.TryExecuteAsync("preview");
        Assert.False(pending.IsCompleted);
        var error = new IOException("save failed");
        saved.SetException(error);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => pending));
    }
}
