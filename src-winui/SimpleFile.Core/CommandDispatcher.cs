namespace SimpleFile.Core;

/// <summary>Routes commands for one window, including commands contributed after startup.</summary>
internal sealed class CommandDispatcher(
    IReadOnlyDictionary<string, Func<Task>> handlers,
    Func<string, Task> openFilter,
    Func<string, Task> selectPreset,
    Func<string, Task> runWorkflow,
    Predicate<string> isPluginCommand,
    Func<string, Task> runPlugin)
{
    // False leaves context-only operations to the caller. A failed handler must propagate
    // its exception instead of falling through and executing the command a second time.
    internal async Task<bool> TryExecuteAsync(string id)
    {
        if (id.StartsWith(FolderFilterPreset.CommandPrefix, StringComparison.Ordinal))
            await openFilter(id);
        else if (id.StartsWith(SelectionPreset.CommandPrefix, StringComparison.Ordinal))
            await selectPreset(id);
        else if (id.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal))
            await runWorkflow(id);
        else if (isPluginCommand(id))
            await runPlugin(id);
        else if (handlers.TryGetValue(CommandAliasCatalog.Normalize(id), out var handler))
            await handler();
        else
            return false;

        return true;
    }
}
