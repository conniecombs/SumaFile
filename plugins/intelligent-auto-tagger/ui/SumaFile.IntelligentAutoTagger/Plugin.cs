using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

public sealed class Plugin : IPlugin, ICommandHandler
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SiglipEngine _engine = new();
    private IPluginHost? _host;
    private int _active;

    public Task ActivateAsync(IPluginHost host, CancellationToken ct)
    {
        _host = host;
        return Task.CompletedTask;
    }

    public async Task DeactivateAsync()
    {
        _host = null;
        _lifetime.Cancel();
        await _engine.DisposeAsync();
    }

    public async Task ExecuteAsync(PluginCommandContext context, CancellationToken ct)
    {
        const string prefix = "plugin:com.sumafile.intelligentautotagger:";
        if (_host is not { } host || !context.CommandId.StartsWith(prefix, StringComparison.Ordinal)) return;
        var command = context.CommandId[prefix.Length..];
        if (command is not ("suggest" or "automatic" or "folder" or "auto-folder" or "resume" or "models")) return;
        if (Interlocked.Exchange(ref _active, 1) != 0)
        {
            host.Dialogs.Notify("Finish or cancel the current tagging operation first.", false);
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try
        {
            if (command == "models")
            {
                await ModelManager.ShowAsync(host, _engine, lifetime.Token);
                return;
            }
            bool folder = command is "folder" or "auto-folder" or "resume";
            using var job = host.Progress.Begin(folder ? "Tag folder images" : "Suggest image labels");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, job.CancellationToken);
            var token = stop.Token;
            try
            {
                var options = await Options.ReadAsync(host.Settings, token);
                if (host.Workspace is not IPluginLabels labels)
                    throw new InvalidDataException("This host needs SDK 1.2 label support.");
                var library = await labels.ListLabelsAsync(token);
                options = options.Bind(library.Select(label => (label.Id, label.Name)));
                if (folder)
                    await RunFolderAsync(host, context.ActivePath, command, options, job, token);
                else
                    await RunSelectionAsync(host, context.SelectedPaths, command == "automatic", options, labels, job, token);
                job.Complete();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { job.Complete(); }
            catch (Exception ex)
            {
                job.Fail(Message(ex));
                host.Dialogs.Notify(Message(ex), true);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { host.Dialogs.Notify(Message(ex), true); }
        finally { Interlocked.Exchange(ref _active, 0); }
    }

    private async Task RunSelectionAsync(IPluginHost host, IReadOnlyList<string> selected, bool automatic,
        Options options, IPluginLabels labels, IPluginOperation job, CancellationToken ct)
    {
        if (selected.Count is < 1 or > Options.MaxFiles)
            throw new InvalidDataException($"Select 1 to {Options.MaxFiles} local images or use a folder command.");
        var paths = selected.Distinct(StringComparer.Ordinal).ToArray();
        if (automatic)
        {
            options = AutomaticLabels.Scoring(options);
            if (!await host.Dialogs.ConfirmAsync("Auto-tag selected images?",
                $"Add the strongest matching library label on up to {paths.Length} files without individual review? " +
                $"Minimum score {options.AutoFloor / 1000d:G3}, lead {options.Margin / 1000d:G3}. Use Undo to reverse the edit.",
                "Auto-tag", ct)) return;
        }
        var batch = await AnalyzeAsync(options, paths, 0, paths.Length, job, ct);
        job.Report(paths.Length, paths.Length, automatic ? "Checking automatic matches" : "Waiting for review");
        var choices = automatic ? AutomaticLabels.Select(options, batch) : await Review.ShowAsync(host.Dialogs, batch, true, ct);
        if (choices == null) return;
        if (choices.Length == 0)
        {
            int failed = batch.Images.Count(photo => photo.Error != null);
            host.Dialogs.Notify($"No qualifying labels. Could not read {failed} of {paths.Length} images.", failed != 0);
            return;
        }
        job.Report(paths.Length, paths.Length, "Rechecking photos and adding labels");
        var count = await ApplyAsync(labels, choices, ct);
        host.Dialogs.Notify(count == 0 ? "The selected labels were already present."
            : $"Updated labels on {count} file(s). Use Undo to revert.", false);
    }

    private async Task RunFolderAsync(IPluginHost host, string? root, string command, Options options,
        IPluginOperation job, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(root) || host.Dialogs is not IPluginFolderLabels folders)
            throw new InvalidDataException("Open a local folder in a version of SumaFile with folder tagging support.");
        await Task.Run(() => LocalImage.RequireLocal(root), ct);
        var key = RunBookmark.Key(root);
        bool resume = command == "resume";
        var prior = resume ? await RunBookmark.ReadAsync(host.Settings, key, ct) : null;
        if (resume && prior == null) throw new InvalidDataException("There is no paused run for this folder.");
        bool automatic = resume ? prior!.Automatic : command == "auto-folder";
        if (automatic) options = AutomaticLabels.Scoring(options);
        using var scope = await folders.ConfirmLabelFolderAsync(root, options.Recursive, automatic, ct);
        if (scope == null) return;
        job.Report(0, 0, "Listing local photos");
        var queue = await Task.Run(() => PhotoQueue.Scan(root, options, automatic, ct,
            ModelPacks.Identify(options.Folder).Graph.Digest), ct);
        int total = queue.Paths.Length;
        if (total == 0) throw new InvalidDataException("No supported local photos were found.");
        var run = resume ? prior! : new RunBookmark(queue.Signature, 0, automatic, 0, 0);
        run.Check(queue);
        if (!resume && !string.IsNullOrEmpty(await host.Settings.GetAsync(key, ct)) && !await host.Dialogs.ConfirmAsync("Replace paused run?",
            "A checkpoint exists for this folder. Starting again replaces it and keeps all previous label additions.",
            "Start again", ct)) return;
        ct.ThrowIfCancellationRequested();
        await run.SaveAsync(host.Settings, key, false);
        while (run.Next < total)
        {
            ct.ThrowIfCancellationRequested();
            int end = run.Next + Math.Min(Options.MaxFiles, total - run.Next);
            var paths = queue.Paths[run.Next..end];
            var batch = await AnalyzeAsync(options, paths, run.Next, total, job, ct);
            job.Report(end, total, automatic ? "Checking automatic matches" : "Waiting for review");
            var choices = automatic ? AutomaticLabels.Select(options, batch) :
                await Review.ShowAsync(host.Dialogs, batch, true, ct, $"Images {run.Next + 1:N0}–{end:N0} of {total:N0}");
            if (choices == null)
            {
                host.Dialogs.Notify($"Paused after {run.Next:N0} images. Run Resume tagging this folder to continue.", false);
                return;
            }
            ct.ThrowIfCancellationRequested();
            job.Report(end, total, "Rechecking photos and adding labels");
            int updated = await ApplyAsync(scope, choices, ct);
            run = run with { Next = end, Updated = run.Updated + updated,
                Errors = run.Errors + batch.Images.Count(image => image.Error != null) };
            await run.SaveAsync(host.Settings, key, end == total);
        }
        host.Dialogs.Notify($"Checked {total:N0} images. Updated {run.Updated:N0}, unreadable {run.Errors:N0}. " +
            "Undo reverses one changed group at a time.", false);
    }

    private Task<Batch> AnalyzeAsync(Options options, string[] paths, int start, int total,
        IPluginOperation job, CancellationToken ct)
    {
        job.Report(start, total, "Preparing the local model");
        return Task.Run(() => _engine.AnalyzeAsync(options, paths,
            count => job.Report(start + count, total, "Analyzing photos"), ct, options.Device), ct);
    }

    private static Task<int> ApplyAsync(IPluginLabels labels, Selection[] choices, CancellationToken ct) =>
        Task.Run(() => LabelWriter.AddAsync(labels, choices, ct), ct);

    private static string Message(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        FileNotFoundException or DirectoryNotFoundException => "Check the model folder and selected files. Use a complete SigLIP 2 pack.",
        UnauthorizedAccessException => "Access denied. Check the model folder and selected files.",
        System.Runtime.InteropServices.COMException => $"Windows ML or WinUI failed (0x{ex.HResult:X8}). Check Windows compatibility.",
        _ => $"Could not complete the operation ({ex.GetType().Name}). Check the active folder and labels before retrying."
    };
}
