using SimpleFile.PluginSdk;

namespace SumaFile.TextInspector;

public sealed class Plugin : IPlugin, ICommandHandler
{
    private IPluginHost? _host;

    public Task ActivateAsync(IPluginHost host, CancellationToken ct)
    {
        _host = host;
        return Task.CompletedTask;
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public async Task ExecuteAsync(PluginCommandContext context, CancellationToken ct)
    {
        if (_host is not { } host || context.CommandId != "plugin:com.sumafile.textinspector:inspect") return;
        try
        {
            var message = await Task.Run(() => Report.Describe(context.ActivePath, context.SelectedPaths, ct), ct);
            await host.Dialogs.ShowMessageAsync("Text inspector", message, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            host.Dialogs.Notify(ex.Message, isError: true);
        }
    }
}
