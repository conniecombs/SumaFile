using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private IReadOnlyList<Workflow> _workflows = [];
    private int _workflowsVersion;

    private async Task ReloadWorkflowsAsync(FileOperationService service)
    {
        var version = ++_workflowsVersion;
        try
        {
            var recipes = await Workflow.LoadAsync(service);
            if (version != _workflowsVersion || _workspace?.FileOps != service) return;
            _workflows = recipes;
            _fileOperationDialogs.SetWorkflowKeys(recipes);
            _workflowBindings = recipes.Where(w => w.Trigger != WorkflowTrigger.Manual).Select(w => new WorkflowBinding(w)).ToArray();
            _workflowArrivals.Clear();
            _arrivalChecks.Clear();
            _shownWorkflowButtons = null;
            ApplyKeyboardShortcuts();
            UpdateSelectionStatus();
            if (_commandPaletteOpen) RefreshCommandPalette(CommandPaletteInput.Text);
        }
        catch (Exception e) { App.LogCrash("Loading workflows", e); }
    }

    private Task ShowWorkflowsAsync() => EditWorkflowsAsync(null);

    private async Task EditWorkflowsAsync(string? commandId)
    {
        if (_workspace is not { FileOps: { } operations } workspace || _transfer is not { } transfers) return;
        IReadOnlyList<string> selection = SelectedPaths ?? [];
        if (commandId != null && _workflows.FirstOrDefault(w => w.CommandId == commandId) is
                { Trigger: WorkflowTrigger.NewFile, Input: WorkflowInput.Selection } offered
            && _workflowFolder != null && PathRules.PathsEqual(_workflowFolder, workspace.Active.Path)
            && _workflowArrivals.TryGetValue(offered.Id, out var arrivals))
            selection = arrivals.ToArray();
        var context = new WorkflowContext(workspace.Active.Path, workspace.OtherPanePath(), selection,
            Annotations: workspace.Annotations.Index, FileTags: workspace.FileTags);
        var dialog = new WorkflowDialog(Content.XamlRoot, operations, context, PickFolderAsync, PickOpenWithApplicationAsync, PickFileAsync, commandId,
            KeyboardShortcutMap.EffectiveShortcuts(workspace.Settings.ShortcutOverrides));
        await DialogHost.ShowAsync(dialog);
        await ReloadWorkflowsAsync(operations);
        if (_workspace != workspace || dialog.Accepted is not { } plan) return;
        var task = transfers.EnqueueExternal($"Workflow · {plan.Name}", plan.Folder, async (row, token) =>
        {
            var progress = new Progress<WorkflowProgress>(p =>
            {
                if (!row.IsTerminal) row.ApplyExternalProgress(p.Done, p.Total, p.Detail);
            });
            try
            {
                await plan.RunAsync(operations, workspace.Undo, dialog.AllowsPrograms, CopyAsync, progress, token);
                if (_workspace == workspace)
                    ShowMessage(plan.Name, $"Completed {plan.Operations:N0} actions.", InfoBarSeverity.Success);
                return TransferOperationStatus.Completed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return TransferOperationStatus.Cancelled; }
            catch (Exception ex)
            {
                row.SetErrorMessage(ex.Message);
                if (workspace == _workspace) ShowMessage($"Stopped {plan.Name}", ex.Message, InfoBarSeverity.Error);
                return TransferOperationStatus.Failed;
            }
            finally
            {
                if (_workspace == workspace)
                {
                    var locations = await Task.Run(() => plan.Affected.Select(path => Path.GetDirectoryName(path) ?? path)
                        .Append(plan.Folder).Distinct(PathRules.PathComparer).ToArray());
                    if (_workspace == workspace) await workspace.RefreshAffectedPanesAsync(locations);
                }
            }
        });
        ScheduleTransferWindowReveal(task);

        Task CopyAsync(string text, CancellationToken token) => PluginUiDispatch.EnqueueAsync(DispatcherQueue, () =>
        {
            token.ThrowIfCancellationRequested();
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            return Task.FromResult(true);
        });
    }
}
