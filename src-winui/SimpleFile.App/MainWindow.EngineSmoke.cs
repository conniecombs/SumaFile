#if SUMAFILE_PILOT_DESKTOP
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private bool _explorerSmoke;

    // Keep the real browser startup and pane controls, but stay offscreen.
    internal void RunEngineExplorerSmoke()
    {
        _explorerSmoke = true;
        Activated -= OnActivated;
        Closed -= OnClosed;
        AppWindow.Closing -= FinishQueueOnClosing;
        AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        RootGrid.Loaded += CheckEngineExplorer;
        AppWindow.Show(false);
    }

    private async void CheckEngineExplorer(object sender, RoutedEventArgs args)
    {
        RootGrid.Loaded -= CheckEngineExplorer;
        var engine = _engineRoute!;
        var layout = engine.InitialLayout;
        var report = Path.Combine(Path.GetDirectoryName(layout.Primary.Path)!, "explorer-result.json");
        string? failure = null;
        string? operationId = null;
        var denials = 0;
        try
        {
            var observer = Environment.GetEnvironmentVariable("SUMAFILE_EXPLORER_OBSERVER");
            var nonce = observer is null ? null : Guid.ParseExact(observer, "N").ToString("N");
            if (nonce is not null)
                report = Path.Combine(Path.GetDirectoryName(layout.Primary.Path)!, $"explorer-result-{nonce}.json");
            await StartEngineBrowserAsync(engine);
            var workspace = _workspace ?? throw new IOException("No browser workspace.");
            var backend = _backend ?? throw new IOException("No browser session.");
            if (nonce is not null)
            {
                operationId = await ObserveExistingEngineCopyAsync(nonce);
                return;
            }
            RefreshGeneratedThemeResources();
            if (_classicMenu is not null || _pluginIntegration.Manager is not null ||
                PrimaryFileList.AllowDrop || SecondaryDetailsFileList.MarqueeList.CanDragItems ||
                PrimaryPane.BreadcrumbHost.Children.Count != 1 || PrimaryPane.BreadcrumbHost.Children[0] is not TextBlock ||
                SecondaryPane.BreadcrumbHost.Children.Count != 1 || SecondaryPane.BreadcrumbHost.Children[0] is not TextBlock ||
                PrimaryTabHost.Children.Count != 0 || SecondaryTabHost.Children.Count != 0 ||
                PrimaryToolbarPanel.Visibility != Visibility.Collapsed || StatusCenterButton.Visibility != Visibility.Collapsed)
                throw new IOException("An ordinary writer or unreviewed command surface was attached.");
            async Task RejectAsync(Func<Task> execute)
            {
                StatusText.Text = "";
                await execute();
                if (StatusText.Text != EngineCommandUnavailable || _commandDispatcher is not null)
                    throw new IOException("A restricted action reached the ordinary command dispatcher.");
                denials++;
            }
            foreach (var id in new[] { "sync-folders", "workflows", "workflow:probe", "plugin-marketplace",
                "export-file-list", "edit-metadata", "terminal", "new-window", "unfinished-transfers", "settings",
                "move-to-pane", "profile-save", "command-palette", "unregistered" })
                await RejectAsync(() => RunAppCommandAsync(id));
            await RejectAsync(() => RunContextCommandAsync("ctx-paste-as-file", engine.Output));
            await RejectAsync(() => RunKeyboardShortcutAsync("file.delete.permanent"));
            await RejectAsync(() => NavigateEngineFolderAsync(PaneId.Primary, engine.Output));
            await RejectAsync(() => NavigateEngineFolderAsync(PaneId.Secondary, Path.Combine(engine.Output, "..")));
            if (workspace.Primary.Path != engine.Input || workspace.Secondary.Path != engine.Output)
                throw new IOException("Explorer left the staged roots.");

            var input = Path.Combine(engine.Input, "source");
            var output = Path.Combine(engine.Output, "target");
            var source = Path.Combine(input, "explorer-smoke.bin");
            SelectRow(PaneId.Primary, input);
            await RunKeyboardShortcutAsync("file.open");
            if (workspace.Primary.Path != input) throw new IOException("Could not enter the input subfolder.");
            SelectRow(PaneId.Primary, source);
            await RunAppCommandAsync("copy");
            if (workspace.Clipboard.IsSystemSynced || workspace.Clipboard.SourcePaths.Single() != source)
                throw new IOException("Copy did not keep the selected source private to Explorer.");
            workspace.ActivatePane(PaneId.Secondary);
            SelectRow(PaneId.Secondary, output);
            await OpenSelectedFile(PaneId.Secondary);
            if (workspace.Secondary.Path != output) throw new IOException("Could not enter the output subfolder.");
            workspace.Secondary.RefreshError = "simulated stale listing";
            await RunKeyboardShortcutAsync("file.paste");
            if (_transfer!.Operations.Count != 0) throw new IOException("Accepted a copy into an unverified folder.");
            workspace.Secondary.RefreshError = null;
            await RunKeyboardShortcutAsync("file.paste");
            var row = _transfer!.Operations.Single();
            if (!row.EngineCopy || row.Status != TransferOperationStatus.Completed ||
                !Guid.TryParseExact(row.OperationId, "N", out _))
                throw new IOException($"Explorer copy returned {row.Status}. {row.ErrorMessage}");
            operationId = row.OperationId;
            await RunAppCommandAsync("go-up");
            if (workspace.Secondary.Path != engine.Output) throw new IOException("Could not return to output.");

            // Explicit replacement must retain the restricted browser role.
            await backend.ReconnectAsync();
            var client = backend.Client ?? throw new IOException("No browser service.");
            var listing = await client.ListDirectoryAsync(layout.Primary.Path);
            if (listing.Entries.Single().Name != "source")
                throw new IOException("Cannot browse the input folder.");
            try
            {
                await client.CreateDirectoryAsync(layout.Secondary.Path, "forbidden");
                throw new IOException("The browser service accepted a file mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            try
            {
                await client.InvokeAsync(Protocol.CreateDirectoryMethod, new { path = layout.Secondary.Path, name = "raw" });
                throw new IOException("The browser service accepted a raw mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            if ((await client.ListDirectoryAsync(layout.Secondary.Path)).Entries.Count() != 2)
                throw new IOException("Unexpected write through the browser service.");
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            try { await CleanupSessionAsync(saveWorkspace: false, unwatchDirectory: false); }
            catch (Exception error) { failure ??= error.ToString(); }
            using var file = File.Open(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new { operationId, failure, denials });
            file.Flush(true);
            Close();
        }
    }

    private async Task<string> ObserveExistingEngineCopyAsync(string nonce)
    {
        var expected = Guid.ParseExact(Environment.GetEnvironmentVariable("SUMAFILE_EXPLORER_OPERATION")!, "N").ToString("N");
        var manager = _transfer ?? throw new IOException("No transfer queue.");
        var observed = manager.Operations.Single();
        if (!observed.EngineCopy || observed.OperationId != expected || observed.Status != TransferOperationStatus.Running ||
            observed.CompletionTask.IsCompleted || observed.CanCancel || observed.CanPause ||
            observed.CanRetry || observed.CanChangeOptions)
            throw new IOException("The restored transfer does not match the live, engine-owned copy.");

        // The harness kills the first window at this point and resumes the
        // original runner only after a fresh process has restored its row.
        using var ready = EventWaitHandle.OpenExisting(@"Local\SumaFile.ExplorerReady." + nonce);
        ready.Set();
        var result = await observed.CompletionTask.WaitAsync(TimeSpan.FromSeconds(40));
        if (result != TransferOperationStatus.Completed || observed.Status != result || observed.OperationId != expected ||
            !ReferenceEquals(manager.Operations.Single(), observed) || observed.CanRetry)
            throw new IOException($"The restored copy returned {result}. {observed.ErrorMessage}");
        return expected;
    }
}
#endif
