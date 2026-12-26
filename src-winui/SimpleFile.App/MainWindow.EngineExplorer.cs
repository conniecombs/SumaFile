using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly ExplorerEngineRoute? _engineRoute;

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
        IDisposable? shellPin = null;
        FileStream? database = null;
        try
        {
            // The general service gets a new profile, separate from both the
            // engine's queue and the user's normal settings and workspaces.
            var instance = Guid.NewGuid().ToString("N");
            var shell = Directory.CreateDirectory(Path.Combine(fixture is null ? stage : workspace, "explorer-" + instance)).FullName;
            shellPin = FileRevision.HoldCopyFolder(shell);
            var metadata = Path.Combine(shell, "metadata.db");
            database = File.Open(metadata, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            var identity = FileRevision.ReadIdentity(database);
            if (identity.Length == 0) throw new IOException("Cannot identify the Explorer database.");
            // Retain both handles across service reconnects. SQLite may change
            // the contents and timestamps, but neither name can be replaced.
            Environment.SetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_BINDING",
                LocalCopyScope.Identity(metadata) + ":" + identity);
            Environment.SetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_SESSION", instance);
            Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", shell);
            Environment.SetEnvironmentVariable("SIMPLEFILE_METADATA_DB", metadata);
            Environment.SetEnvironmentVariable("SIMPLEFILE_SERVICE_PATH", Path.Combine(stage, ServiceLocator.ExecutableName));
            var window = new MainWindow(engine) { Title = "SumaFile · Engine copy test" };
            window.Closed += (_, _) =>
            {
                window.ReleaseEngineFolders();
                database.Dispose();
                shellPin.Dispose();
                engine.Dispose();
            };
            return window;
        }
        catch { database?.Dispose(); shellPin?.Dispose(); engine.Dispose(); throw; }
    }

    private async Task<TransferRunStatus> CopyWithEngineAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace,
        TransferManagerViewModel manager, string[] sources, string destination, bool move, TransferTarget? chosen, bool fresh)
    {
        if (!EngineFoldersReady(workspace)) return TransferRunStatus.NoOp;
        if (destination != workspace.Secondary.Path)
        {
            SetStatusText(EngineCommandUnavailable);
            return TransferRunStatus.NoOp;
        }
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
