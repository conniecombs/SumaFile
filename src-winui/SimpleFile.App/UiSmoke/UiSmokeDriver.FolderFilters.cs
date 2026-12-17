#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFolderFiltersAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var split = workspace.DualPaneEnabled;
        if (!split) await workspace.ToggleDualPaneAsync();
        var peer = workspace.FilterQueryFor(PaneId.Secondary);
        workspace.SetFilterQuery(PaneId.Secondary, "*.csv");
        workspace.ActivatePane(PaneId.Primary);
        _layout.ApplyDualPaneLayout();
        _session.SyncFromWorkspace();
        const string expression = "*.md;!Design*;size:>8KiB";
        const string title = "Folder filters";
        const string name = "Editorial handoff";
        bool Matches() => _panes.PrimaryFiles.Select(row => row.Name).Order().SequenceEqual(["Annual report.md", "Illustrations.md"]);
        await _commands.RunAppCommandAsync("filter");
        await SmokeWaitAsync(() => _navigation.OmnibarFocused && _commands.PrimaryToolbarPanel.FolderFilters.ActualWidth > 0, "enter Filter mode");
        _navigation.OmnibarInput.Text = expression;
        await SmokeWaitAsync(Matches, "live filter with an exclusion and size");
        SmokeInvoke(_commands.PrimaryToolbarPanel.FolderFilters);
        var dialog = (FilterLibraryDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
        try
        {
            var query = (TextBox)dialog.FindName("Expression");
            var list = (ListView)dialog.FindName("Filters");
            var put = (Button)dialog.FindName("Put");
            SmokeAssert(query.Text == expression, "The editor did not use the current filter.");
            SmokeInvoke((Button)dialog.FindName("Images"));
            SmokeAssert(query.Text.Contains("*.png"), "An example did not fill the query.");
            query.Text = "size:bad";
            SmokeAssert(!dialog.IsPrimaryButtonEnabled && ((TextBlock)dialog.FindName("Status")).Text.Contains("size"),
                "The editor allowed an invalid size.");
            query.Text = expression;
            ((TextBox)dialog.FindName("FilterName")).Text = name;
            await SmokeWaitAsync(() => put.IsEnabled, "name the filter");
            SmokeInvoke(put);
            await SmokeWaitAsync(() => list.SelectedItem is FolderFilterPreset { Name: name } &&
                dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Save and apply", "stage the filter");
            await SmokeWaitAsync(() => list.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 } row &&
                SmokeDescendants<TextBlock>(row).Any(text => text.Text == name), "render the named filter");
            await Task.Delay(220);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "folder-filters.png"));
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await SmokeWaitAsync(() => _searchUi.FolderFilters is [{ Name: name }] && !DialogHost.IsDialogOpen, "commit folder filters");
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }

        SmokeInvoke(_panes.PrimaryPane.ContextBar.ClearButton);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 16 && workspace.FilterQuery.Length == 0, "clear compound filter");
        _commands.OpenCommandPalette("filter handoff");
        await SmokeWaitAsync(() => _commands.CommandPaletteList.SelectedItem is AppCommand selected && selected.Id == _searchUi.FolderFilters.Single().CommandId,
            "find the saved filter in the palette");
        await SmokePressKeyAsync(_commands.CommandPaletteInput, SmokeVkEnter, "apply named filter");
        await SmokeWaitAsync(Matches, "apply a saved filter");
        SmokeAssert(workspace.DualPaneEnabled && workspace.FilterQueryFor(PaneId.Secondary) == "*.csv", "The other pane changed.");
        foreach (var cancel in new[] { true, false })
        {
            var opening = _searchUi.OpenFolderFiltersAsync();
            dialog = (FilterLibraryDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            try
            {
                var remove = (Button)dialog.FindName("Remove");
                SmokeAssert(remove.IsEnabled, "Reopening did not select the active filter.");
                SmokeInvoke(remove);
                if (cancel) SmokeCloseDialog(dialog);
                else SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
                await opening.WaitAsync(TimeSpan.FromSeconds(10));
                SmokeAssert(_searchUi.FolderFilters.Length == (cancel ? 1 : 0), "The saved filters did not respect cancellation.");
            }
            finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        }
        SmokeInvoke(_panes.PrimaryPane.ContextBar.ClearButton);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 16 && workspace.FilterQuery.Length == 0, "restore original folder");
        workspace.SetFilterQuery(PaneId.Secondary, peer);
        if (!split) await workspace.ToggleDualPaneAsync();
        _layout.ApplyDualPaneLayout();
        _session.SyncFromWorkspace();
        _navigation.SetOmnibarMode(OmnibarMode.Navigate, false);
        results.Add(new { scenario = "folder-filters", matches = 2, palette = true, cancel = true, saved = true });
    }
}
#endif
