using System.Diagnostics;

namespace SimpleFile.Core;

// Only the child listing service sees this metadata directory. The parent
// continues to use the original transfer profile for receipts and recovery.
internal sealed class BackgroundBrowser : IDisposable
{
    private readonly IDisposable _folder;
    private readonly FileStream _database;
    private readonly string _session;
    private readonly string _path;
    private readonly string _binding;

    internal BackgroundBrowser(string profile)
    {
        BackgroundTransfers.RequireProfile(profile);
        _session = LocalCopyPilot.Checksum("browser-v1", PilotEndpoint.Identity(profile))[..32];
        _path = Path.Combine(Path.GetDirectoryName(profile)!, "explorer-" + _session);
        Directory.CreateDirectory(_path);
        _folder = FileRevision.HoldCopyFolder(_path);
        try
        {
            var path = Path.Combine(_path, "metadata.db");
            if (LocalCopyScope.Vacant(path)) File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose();
            _database = FileRevision.PinBrowserDatabase(path);
            try
            {
                var identity = FileRevision.ReadIdentity(_database);
                if (identity.Length == 0) throw new IOException("Cannot identify the Explorer database.");
                _binding = LocalCopyScope.Identity(path) + ":" + identity;
            }
            catch { _database.Dispose(); throw; }
        }
        catch { _folder.Dispose(); throw; }
    }

    internal string Service => Path.Combine(BackgroundTransfers.Install, ServiceLocator.ExecutableName);

    internal void Configure(ProcessStartInfo start)
    {
        start.Environment["SUMAFILE_ENGINE_EXPLORER_BINDING"] = _binding;
        start.Environment["SUMAFILE_ENGINE_EXPLORER_SESSION"] = _session;
        start.Environment["SUMAFILE_BACKGROUND_BROWSER"] = _session;
        start.Environment["SIMPLEFILE_APP_DATA_DIR"] = _path;
        start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(_path, "metadata.db");
    }

    public void Dispose()
    {
        _database.Dispose();
        _folder.Dispose();
    }
}
