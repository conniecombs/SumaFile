using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly HashSet<ChecksumWindow> _checksumWindows = [];

    private Task ShowChecksumsAsync()
    {
        if (_workspace is not { } workspace) return Task.CompletedTask;
        var folder = workspace.Active.Path;
        var paths = ActiveSelectedRows.Select(row => row.Path).ToArray();
        if (!Path.IsPathFullyQualified(folder) || ArchivePaths.IsInsideArchivePath(folder) || PathRules.IsRecycleBinPath(folder))
        {
            ShowMessage("Checksums", "Open a file system folder first.", InfoBarSeverity.Informational);
            return Task.CompletedTask;
        }
        var window = new ChecksumWindow(folder, paths, async output =>
        {
            if (ReferenceEquals(workspace, _workspace))
                await workspace.RefreshAffectedPanesAsync([folder, output]);
        });
        _checksumWindows.Add(window);
        window.Closed += (_, _) => _checksumWindows.Remove(window);
        window.Activate();
        return Task.CompletedTask;
    }
}
