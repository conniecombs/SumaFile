using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private FolderFilterPreset[] _folderFilters = [];
    private int _filterLibraryVersion;

    private async void OnFolderFiltersClicked(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Folder filters", () => OpenFolderFiltersAsync());

    private void ShowFolderFilters(FolderFilterPreset[] filters)
    {
        ++_filterLibraryVersion;
        _folderFilters = filters;
        if (_commandPaletteOpen) RefreshCommandPalette(CommandPaletteInput.Text);
    }

    private async Task ReadFolderFiltersAsync(FileOperationService store)
    {
        var version = ++_filterLibraryVersion;
        try
        {
            var saved = await FolderFilterPresets.ReadAsync(store);
            if (_workspace?.FileOps == store && version == _filterLibraryVersion) ShowFolderFilters(saved.Items);
        }
        catch (Exception error)
        {
            if (_workspace?.FileOps == store && version == _filterLibraryVersion) ShowFolderFilters([]);
            App.LogCrash("Loading saved filters", error);
        }
    }

    private async Task OpenFolderFiltersAsync(string? command = null)
    {
        if (_workspace is not { FileOps: { } store } workspace || DialogHost.IsDialogOpen) return;
        var pane = ActiveUiPane;
        if (ProviderFocused() || _search?.IsActiveForPane(pane) == true)
        {
            ShowMessage("Folder filters", "Return to a folder to apply a saved filter.", InfoBarSeverity.Informational);
            return;
        }
        var folder = workspace.Pane(pane).Path;
        var saved = await FolderFilterPresets.ReadAsync(store);
        if (_workspace != workspace || pane != ActiveUiPane || folder != workspace.Pane(pane).Path) return;
        ShowFolderFilters(saved.Items);
        string query;
        if (command == null)
        {
            var dialog = new FilterLibraryDialog(Content.XamlRoot, workspace.FilterQueryFor(pane), saved, store);
            if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || _workspace != workspace) return;
            ShowFolderFilters(saved.Items);
            query = dialog.Query;
        }
        else if (saved.Items.FirstOrDefault(item => item.CommandId == command) is { } selected)
        {
            query = selected.Query;
        }
        else
        {
            SetStatusText("That saved filter is no longer available.");
            return;
        }

        if (pane != ActiveUiPane || folder != workspace.Pane(pane).Path) return;
        workspace.SetFilterQuery(pane, query);
        if (_omnibarMode == OmnibarMode.Filter) SyncOmnibarFromWorkspace(force: true);
        SetStatusText(query.Length == 0 ? "Filter cleared" : $"Filtering this folder · {query}");
    }
}
