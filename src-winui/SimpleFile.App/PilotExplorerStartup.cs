using SimpleFile.Core;

namespace SimpleFile.App;

// A staged Explorer receives a throwaway browser directory. Product windows
// instead configure the listing service per session in BackgroundBrowser.
internal static class PilotExplorerStartup
{
    internal static MainWindow Open(Guid? fixture)
    {
        var desktop = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var stage = Path.GetDirectoryName(desktop) ?? throw new InvalidDataException();
        if (Path.GetFileName(desktop) != "desktop" || Environment.ProcessPath != Path.Combine(desktop, "SumaFile.exe") ||
            stage != Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT") ||
            Environment.GetEnvironmentVariable("SUMAFILE_COPY_PILOT_ID") is not null || !MainWindow.StartedWithoutPlugins)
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
            var window = MainWindow.OpenTransferExplorer(engine);
            window.Closed += (_, _) =>
            {
                database.Dispose();
                shellPin.Dispose();
            };
            return window;
        }
        catch { database?.Dispose(); shellPin?.Dispose(); engine.Dispose(); throw; }
    }
}
