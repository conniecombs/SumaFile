using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly HashSet<FilePartsWindow> _partsWindows = [];

    private Task ShowFilePartsAsync()
    {
        if (_workspace is not { } workspace) return Task.CompletedTask;
        var pane = workspace.ActivePane;
        var path = ActiveSelectedRows is [{ IsDir: false, IsSymlink: false } row]
            && !PathRules.IsRecycleBinPath(workspace.Active.Path) ? row.Path : "";
        var window = new FilePartsWindow(path, workspace.Active.Path, async result =>
        {
            if (_workspace != workspace || result.Output is not { } output) return;
            var folder = Path.GetDirectoryName(output)!;
            if (result.Revision is { } stamp && workspace.FileOps is { } ops)
                await FinishDocumentAsync(workspace, pane, ops, folder, new(output, stamp), "Join files");
            else
                await workspace.RefreshAffectedPanesAsync([folder, output]);
        }, async (output, directory) =>
        {
            if (_workspace != workspace) return;
            if (HomeOpen) CloseHome();
            var active = workspace.ActivePane;
            var parent = directory ? output : Path.GetDirectoryName(output)!;
            ClearSearchState();
            workspace.SetFilterQuery(active, "");
            workspace.SetTagFilter(null);
            Activate();
            await workspace.NavigatePaneAsync(active, parent);
            if (_workspace == workspace && !directory && active == workspace.ActivePane
                && PathRules.SameListedPath(workspace.Active.Path, parent))
                await RevealListedPathAsync(workspace, active, output);
        });
        _partsWindows.Add(window);
        window.Closed += (_, _) => _partsWindows.Remove(window);
        window.Activate();
        return Task.CompletedTask;
    }
}
