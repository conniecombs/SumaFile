using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private async Task ChooseDestinationsAsync()
    {
        var workspace = _workspace;
        var sources = SelectedPaths;
        if (workspace?.FileOps is null || _transfer is null || sources is not { Length: > 0 })
        {
            SetStatusText("Select files or folders to copy or move.");
            return;
        }

        var folder = workspace.Active.Path;
        var pane = workspace.ActivePane;
        bool SameSelection() => _workspace == workspace && workspace.ActivePane == pane && workspace.Active.Path == folder
            && SelectedPaths is { } current && current.Length == sources.Length
            && (current.SequenceEqual(sources) || sources.ToHashSet(StringComparer.Ordinal).SetEquals(current));

        TransferDestinations plan;
        try
        {
            if (PathRules.IsRecycleBinPath(folder) || await PathProbe.Shared.ReadAsync(folder,
                () => ArchivePaths.IsInsideArchivePath(folder), TimeSpan.FromSeconds(5), default))
                throw new InvalidDataException("Choose files outside the Recycle Bin or archive.");
            plan = await Task.Run(() => new TransferDestinations(sources));
        }
        catch (Exception error)
        {
            ShowMessage("Copy or move to", error.Message, InfoBarSeverity.Warning);
            return;
        }
        if (!SameSelection()) return;
        var dialog = new TransferDestinationsDialog(Content.XamlRoot, workspace, plan, PickFolderAsync);
        await DialogHost.ShowAsync(dialog);
        if (dialog.Confirmed.Length == 0) return;
        if (!SameSelection())
        {
            SetStatusText("The selection changed. Choose your files again before starting a transfer.");
            return;
        }

        var moving = dialog.Moving;
        var jobs = await Task.WhenAll(plan.Targets.Select(target =>
            TransferWithConflictAsync(plan.Sources, target.Path, moving, chosen: target)));
        if (jobs.Length > 1 && workspace == _workspace)
        {
            var copied = jobs.Count(job => job == TransferRunStatus.Completed);
            SetStatusText(copied == jobs.Length ? $"Copied to {copied} folders"
                : $"Completed {copied} of {jobs.Length} copies. See Transfers for details.");
        }
    }
}
