using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private ExplorerEngineRoute? _engineRoute;

    private BackendSession CreateBrowserSession() => new() { EngineExplorer = _engineRoute is not null };

    internal static MainWindow OpenEngineExplorer(Guid? fixture = null)
    {
        var desktop = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var stage = Path.GetDirectoryName(desktop) ?? throw new InvalidDataException();
        if (Path.GetFileName(desktop) != "desktop" || Environment.ProcessPath != Path.Combine(desktop, "SumaFile.exe") ||
            stage != Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT") ||
            Environment.GetEnvironmentVariable("SUMAFILE_COPY_PILOT_ID") is not null || !StartedWithoutPlugins)
            throw new InvalidDataException("The staged desktop and a live engine are required.");

        var workspace = fixture is { } probe ? Path.Combine(stage, $"smoke-{probe:N}") : Path.Combine(stage, "workspace");
        var engine = new ExplorerEngineRoute(stage, Path.Combine(workspace, "profile"));
        try
        {
            // The general service gets a new profile, separate from both the
            // engine's queue and the user's normal settings and workspaces.
            var instance = Guid.NewGuid().ToString("N");
            var shell = Directory.CreateDirectory(Path.Combine(fixture is null ? stage : workspace, "explorer-" + instance)).FullName;
            SyncPaths.VerifyRoot(shell);
            Environment.SetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_SESSION", instance);
            Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", shell);
            Environment.SetEnvironmentVariable("SIMPLEFILE_METADATA_DB", Path.Combine(shell, "metadata.db"));
            Environment.SetEnvironmentVariable("SIMPLEFILE_SERVICE_PATH", Path.Combine(stage, ServiceLocator.ExecutableName));
            var window = new MainWindow { _engineRoute = engine, Title = "SumaFile · Engine copy test" };
            window.Closed += (_, _) => engine.Dispose();
            return window;
        }
        catch { engine.Dispose(); throw; }
    }

    private async Task<TransferRunStatus> CopyWithEngineAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace,
        TransferManagerViewModel manager, string[] sources, string destination, bool move, TransferTarget? chosen, bool fresh)
    {
        TransferOperationViewModel row;
        try { row = engine.Enqueue(manager, sources, destination, move, fresh, chosen); }
        catch (InvalidOperationException error)
        {
            ShowMessage("Engine copy", error.Message, InfoBarSeverity.Warning);
            return TransferRunStatus.NoOp;
        }

#if SUMAFILE_PILOT_DESKTOP
        if (!_explorerSmoke)
#endif
            ShowTransferProgressWindow(activate: false);
        var result = await row.CompletionTask;
        if (row.EndedByReset || !ReferenceEquals(_workspace, workspace)) return TransferRunStatus.NoOp;
        if (result == TransferOperationStatus.Completed)
        {
            SetStatusText($"Copied {Path.GetFileName(sources[0])}. Undo is available in the copy window.");
            try { await workspace.RefreshAffectedPanesAsync([destination], CancellationToken.None); }
            catch (Exception error) { ShowMessage("Refresh the output folder", error.Message, InfoBarSeverity.Warning); }
        }
        else if (result == TransferOperationStatus.Failed)
            ShowMessage("Engine copy", row.ErrorMessage, InfoBarSeverity.Warning);
        return TransferStatusToRunStatus(result);
    }
}
