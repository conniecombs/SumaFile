using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{

    private HelpWindow? _help;

    private Task ShowKeyboardHelpAsync() => ShowHelpAsync(shortcuts: true);

    private Task ShowHelpAsync(bool shortcuts)
    {
        if (_help is null)
        {
            _help = new HelpWindow(() => new HelpCatalog(_workspace?.Settings.ShortcutOverrides,
                _workflows.Where(recipe => _activeWorkflowShortcuts.Contains(recipe.Id))), action =>
            {
                if (_workspace is null || DialogHost.IsDialogOpen) return;
                if (HomeOpen && action != CommandIds.HomeDashboard) CloseHome();
                Activate();
                if (HomeOpen) return;
                _ = RunUiActionAsync("SumaFile Help", () => action == "customize-shortcuts"
                    ? _fileOperationDialogs.ShowSettingsAsync("Shortcuts") : RunAppCommandAsync(action));
            });
            _help.Closed += (_, _) => _help = null;
        }
        _help.ShowSection(shortcuts);
        return Task.CompletedTask;
    }

    private QuickLookPresenter? _quickLook;
    private PropertiesPresenter? _properties;

    private PropertiesPresenter PropertiesDialogs => _properties ??= new(
        RootGrid, () => _workspace, _utilityOperations, _uiActions, SetStatusText, ShowMessage);

    private Task ShowQuickLookAsync()
    {
        if (ActiveSelectedRow is not { } row) return Task.CompletedTask;
        if (row.IsDir) return ShowPropertiesAsync();

        _quickLook ??= new QuickLookPresenter(RootGrid, () => _workspace, _utilityOperations, _uiActions,
            pane => (pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList)
                .ItemsSource as System.Collections.IList ?? (pane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles),
            pane => SelectedRowsForPane(pane).Count == 1,
            (pane, item) =>
            {
                SelectRow(pane, item.Path);
                MarqueeParts(pane).List.ScrollIntoView(item);
            }, SyncFromWorkspace);
        return _quickLook.ShowQuickLookAsync(row);
    }

    private Task ShowPropertiesAsync() =>
        _workspace is { } workspace && ActiveSelectedRow is { } row
            ? PropertiesDialogs.ShowPropertiesForRowAsync(workspace, row) : Task.CompletedTask;

    private Task ShowCurrentFolderPropertiesAsync() => PropertiesDialogs.ShowCurrentFolderPropertiesAsync();

    private Task ShowFolderMetricsAsync() => PropertiesDialogs.ShowFolderMetricsAsync(ActiveSelectedRows);

    private async Task OpenPowershellAdminAsync()
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        var utilityCts = BeginUtilityOperation("OpenPowershellAdminAsync");
        try
        {
            await fileOps.OpenPowershellAdminAsync(workspace.Active.Path, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("PowerShell", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

}
