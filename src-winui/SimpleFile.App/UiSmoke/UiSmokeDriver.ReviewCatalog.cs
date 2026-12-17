#if DEBUG
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeReviewCatalogAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var reports = Directory.CreateDirectory(Path.Combine(root, "Catalog export")).FullName;
        var opening = _tools.ShowReviewCatalogAsync(_ => Task.FromResult<string?>(reports));
        const string title = "Ratings, notes and labels";
        var dialog = (ReviewCatalogDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
        T Part<T>(string key) => (T)dialog.FindName(key);
        try
        {
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Paths.Length == 4, "persistent rated items");
            Part<ComboBox>("Minimum").SelectedIndex = 5;
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Paths.Length == 1, "minimum star filter");
            Part<ComboBox>("Minimum").SelectedIndex = 0;
            var tags = Part<ComboBox>("Label");
            tags.SelectedItem = tags.Items.Cast<string>().Single(text => text == "Ready for print");
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Paths.Length == 3, "custom label filter");
            await Task.Delay(225);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "review-catalog.png"));
            Part<TextBox>("Query").Text = "foot";
            Part<TextBox>("Query").Text = "shadows";
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Paths.Length == 2, "note search after rapid typing");
            SmokeInvoke(Part<Button>("ExportButton"));
            await SmokeWaitAsync(() => Part<TextBlock>("Status").Text.StartsWith("Saved "), "JSON catalog export");
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Directory.GetFiles(reports, "*.json").Single()));
            var exported = json.RootElement.GetProperty("items");
            SmokeAssert(exported.GetArrayLength() == 2 && exported[0].GetProperty("rating").GetInt32() == 5
                && exported[0].GetProperty("labels").GetArrayLength() == 2, "Export did not preserve the filtered annotations.");
            SmokeInvoke(SmokeDialogButton(dialog, "SecondaryButton"));
            var collection = (CollectionsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "File collections");
            try
            {
                await SmokeWaitAsync(() => ((ListView)collection.FindName("References")).Items.Count == 2, "collecting all matches");
                SmokeCloseDialog(collection);
                await opening;
            }
            finally { if (collection.IsLoaded) SmokeCloseDialog(collection); }
            opening = _commands.RunAppCommandAsync("find-annotations");
            dialog = (ReviewCatalogDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "open ratings in the command palette");
            Part<ListView>("Matches").SelectedIndex = 1;
            var first = dialog.Selected!.Path;
            SmokeInvoke(Part<Button>("Change"));
            var edit = (RatingDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Edit rating and note");
            ((TextBox)edit.FindName("Note")).Text = "Approved";
            await SmokeWaitAsync(() => edit.IsPrimaryButtonEnabled, "change a rating from the catalog");
            SmokeInvoke(SmokeDialogButton(edit, "PrimaryButton"));
            dialog = (ReviewCatalogDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Selected?.Note == "Approved" && dialog.Selected.Path == first, "saved note reselected");
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await opening;
            await SmokeWaitAsync(() => _selection.ActiveSelectedRows.Any(row => row.Path == first), "show matching file in its folder");
            _selection.ClearSelectionForPane(PaneId.Primary);
            var remove = _commands.RunAppCommandAsync("manage-labels");
            var manager = (LabelsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Manage labels");
            try
            {
                var label = workspace.AllTags.Single(tag => tag.Name == "Ready for print");
                var library = (ComboBox)manager.FindName("Library");
                library.SelectedItem = library.Items.Cast<string>().Single(text => text == label.Name);
                var affected = workspace.FilesWithTag(label.Id).ToArray();
                SmokeInvoke((Button)manager.FindName("Delete"));
                await SmokeWaitAsync(() => ((TextBlock)manager.FindName("Warning")).Text.Contains(label.Name),
                    "delete-label confirmation");
                SmokeAssert(affected.Length == 3 && workspace.AllTags.Contains(label), "Label removed before confirmation.");
                SmokeInvoke((Button)manager.FindName("DeleteNow"));
                await SmokeWaitAsync(() => workspace.AllTags.All(tag => tag.Id != label.Id)
                    && library.SelectedIndex == 0, "remove the label definition");
                SmokeCloseDialog(manager);
                await remove;
                await workspace.RefreshLabelsAsync();
                SmokeAssert(affected.All(path => File.Exists(path) && workspace.FileTags[path].Single().Name == "Important"),
                    "Removing one label affected a file or another assignment.");
            }
            finally { if (manager.IsLoaded) SmokeCloseDialog(manager); }
            results.Add(new { scenario = "review-library", saved = 4, stars = true, labels = true, deleteLabel = true, export = 2,
                collect = 2, edited = true, reveal = true });
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
    }
}
#endif
