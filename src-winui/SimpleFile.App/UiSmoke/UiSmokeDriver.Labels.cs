#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeLabelsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var paths = _panes.PrimaryFiles.Select(row => row.Path).Take(3).ToArray();
        const string name = "Needs retouching";
        const string renamed = "Ready for print";
        const string color = "#0D9488";
        var opening = _commands.RunAppCommandAsync("manage-labels");
        var manager = (LabelsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Manage labels");
        try
        {
            var title = (TextBox)manager.FindName("LabelName");
            var hex = (TextBox)manager.FindName("Hex");
            var save = (Button)manager.FindName("Save");
            title.Text = name;
            hex.Text = "#1";
            await Task.Delay(90);
            SmokeAssert(!save.IsEnabled, "Invalid color was accepted.");
            hex.Text = color;
            await SmokeWaitAsync(() => save.IsEnabled, "a valid label");
            SmokeInvoke(save);
            await SmokeWaitAsync(() => workspace.AllTags.Any(t => t.Name == name && t.Color == color)
                && ((ComboBox)manager.FindName("Library")).SelectedIndex > 0, "create a custom label");
            title.Text = renamed;
            await SmokeWaitAsync(() => save.IsEnabled, "label rename");
            SmokeInvoke(save);
            await SmokeWaitAsync(() => workspace.AllTags.Any(t => t.Name == renamed), "renamed label");
            await Task.Delay(220);
            await SmokeCaptureAsync(manager, Path.Combine(root, "manage-labels.png"));
            SmokeCloseDialog(manager);
            await opening;
        }
        finally { if (manager.IsLoaded) SmokeCloseDialog(manager); }
        var id = workspace.AllTags.Single(t => t.Name == renamed).Id;
        var important = workspace.AllTags.Single(t => t.Name == "Important").Id;
        await workspace.EditLabelsAsync([paths[0]], [important], "replace");
        await workspace.EditLabelsAsync([paths[1]], [id], "replace");
        _session.SyncFromWorkspace();

        async Task EditAsync(LabelAction action, bool capture, params long[] labelIds)
        {
            _selection.ClearSelectionForPane(PaneId.Primary);
            _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => paths.Contains(row.Path)).ToHashSet());
            var edit = _commands.RunAppCommandAsync("color-label");
            var picker = (TagPickerDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Edit labels");
            try
            {
                var mode = (ComboBox)picker.FindName("Action");
                if (capture) SmokeAssert(mode.SelectedIndex == 0, "Selecting mixed labels must default to Add.");
                mode.SelectedIndex = (int)action;
                var list = (ListView)picker.FindName("TagsList");
                list.SelectedItems.Clear();
                foreach (var label in list.Items.OfType<LabelItem>().Where(label => labelIds.Contains(label.Id)))
                    list.SelectedItems.Add(label);
                await SmokeWaitAsync(() => picker.IsPrimaryButtonEnabled, "previewing changes to labels");
                if (capture)
                {
                    await Task.Delay(220);
                    await SmokeCaptureAsync(picker, Path.Combine(root, "edit-labels.png"));
                }
                SmokeInvoke(SmokeDialogButton(picker, "PrimaryButton"));
                await edit;
            }
            finally { if (picker.IsLoaded) SmokeCloseDialog(picker); }
        }
        bool Has(int index, params long[] ids) =>
            (workspace.FileTags.GetValueOrDefault(paths[index]) ?? []).Select(t => t.Id).Order().SequenceEqual(ids.Order());
        await EditAsync(LabelAction.Add, true, id);
        SmokeAssert(Has(0, important, id) && Has(1, id) && Has(2, id), "Add overwrote existing labels.");
        var selection = workspace.CaptureSelectionSource(PaneId.Primary);
        var preview = await selection.PreviewAsync(new("*", When: "hasLabel('ready FOR print') && hasLabel('Important')"), IndexRanges.Empty);
        SmokeAssert(preview.Paths.SequenceEqual([paths[0]]), "Label condition did not test complete names.");
        await _files.UndoLastAsync();
        SmokeAssert(Has(0, important) && Has(1, id) && Has(2), "Label undo changed the original set.");
        await _files.RedoLastAsync();
        SmokeAssert(Has(0, important, id) && Has(1, id) && Has(2, id), "Label redo changed the reviewed set.");
        await EditAsync(LabelAction.Remove, false, id);
        SmokeAssert(Has(0, important) && Has(1) && Has(2), "Remove changed unrelated labels.");
        await EditAsync(LabelAction.Replace, false, important, id);
        SmokeAssert(Has(0, important, id) && Has(1, important, id) && Has(2, important, id), "Replacing labels failed.");
        await EditAsync(LabelAction.Clear, false);
        SmokeAssert(Has(0) && Has(1) && Has(2), "Clear left labels behind.");
        await _files.UndoLastAsync();
        workspace.SetTagFilter(id);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == paths.Length && _panes.PrimaryFiles.All(f => f.ColumnText("labels").Contains(renamed)),
            "label filter and column");
        workspace.SetTagFilter(null);
        _selection.ClearSelectionForPane(PaneId.Primary);
        results.Add(new { scenario = "file-labels", items = paths.Length, create = true, rename = true,
            modes = 4, undo = true, redo = true, filter = true });
    }
}
#endif
