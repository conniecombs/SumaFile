using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

public sealed class Plugin : IPlugin, ICommandHandler
{
    private readonly CancellationTokenSource _lifetime = new();
    private IPluginHost? _host;
    private int _active;

    public Task ActivateAsync(IPluginHost host, CancellationToken ct)
    {
        _host = host;
        return Task.CompletedTask;
    }

    public Task DeactivateAsync()
    {
        _host = null;
        _lifetime.Cancel();
        return Task.CompletedTask;
    }

    public async Task ExecuteAsync(PluginCommandContext context, CancellationToken ct)
    {
        if (_host is not { } host || context.CommandId != "plugin:com.sumafile.intelligentautotagger:suggest") return;
        if (context.SelectedPaths.Count is < 1 or > Options.MaxFiles)
        {
            host.Dialogs.Notify($"Select 1 to {Options.MaxFiles} local images.", true);
            return;
        }
        if (Interlocked.Exchange(ref _active, 1) != 0)
        {
            host.Dialogs.Notify("Finish the current photo review first.", false);
            return;
        }
        try
        {
            var paths = context.SelectedPaths.Distinct(StringComparer.Ordinal).ToArray();
            using var job = host.Progress.Begin("Suggest image labels");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token, job.CancellationToken);
            var token = stop.Token;
            try
            {
                var options = await Options.ReadAsync(host.Settings, token);
                bool canApply = false;
                var labels = host.Workspace as IPluginLabels;
                if (labels != null)
                {
                    options = options.Bind((await labels.ListLabelsAsync(token)).Select(label => (label.Id, label.Name)));
                    canApply = true;
                }
                job.Report(0, paths.Length, "Checking the local model");
                var batch = await Task.Run(() => Siglip.AnalyzeAsync(options, paths,
                    count => job.Report(count, paths.Length, "Analyzing selected images"), token), token);
                token.ThrowIfCancellationRequested();
                job.Report(paths.Length, paths.Length, "Waiting for review");
                var selected = await Review.ShowAsync(host.Dialogs, batch, canApply, token);
                token.ThrowIfCancellationRequested();
                if (labels != null && selected.Length > 0)
                {
                    job.Report(paths.Length, paths.Length, "Checking files and adding labels");
                    int count = await Task.Run(() => LabelWriter.AddAsync(labels, selected, token), token);
                    host.Dialogs.Notify(count == 0 ? "The selected labels were already present."
                        : $"Updated labels on {count} file(s). Use Undo to revert.", false);
                }
                job.Complete();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { job.Complete(); }
            catch (Exception ex)
            {
                var message = ex switch
                {
                    InvalidDataException => ex.Message,
                    FileNotFoundException or DirectoryNotFoundException => "Check the model folder and selected files. Use a complete SigLIP 2 pack.",
                    UnauthorizedAccessException => "Access denied. Check the model folder and selected files.",
                    System.Runtime.InteropServices.COMException => $"Windows ML or WinUI failed (0x{ex.HResult:X8}). Check Windows compatibility.",
                    _ => $"Could not complete the operation ({ex.GetType().Name}). Check the selection and reload labels before retrying."
                };
                job.Fail(message);
                host.Dialogs.Notify(message, true);
            }
        }
        finally { Interlocked.Exchange(ref _active, 0); }
    }
}
