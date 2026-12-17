using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly HashSet<FileInspectorWindow> _viewers = [];

    private Task InspectFileAsync()
    {
        if (ActiveSelectedRows is not [{ IsDir: false, IsSymlink: false } file]
            || !Path.IsPathFullyQualified(file.Path)
            || PathRules.IsRecycleBinPath(_workspace?.Active.Path))
        {
            ShowMessage("File viewer", "Select one ordinary file outside an archive or the Recycle Bin.", InfoBarSeverity.Informational);
            return Task.CompletedTask;
        }
        // The background reader validates the open file handle. This also
        // permits viewing an archive itself as bytes, and files inside real
        // directories whose names happen to end in .zip.
        var viewer = new FileInspectorWindow(file.Path, file.Hit);
        _viewers.Add(viewer);
        viewer.Closed += (_, _) => _viewers.Remove(viewer);
        viewer.Activate();
        return Task.CompletedTask;
    }
}
