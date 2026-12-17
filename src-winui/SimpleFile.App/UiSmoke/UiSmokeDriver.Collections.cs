#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeCollectionsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var search = _searchUi.Search!;
        var store = new CollectionStore(workspace.FileOps!);
        var pane = PaneId.Primary;
        var bar = _panes.PrimaryPane.ContextBar;
        // Start with two sets of identical filenames prepared for Flat view.
        await _commands.RunAppCommandAsync("flat-view");
        bar.ProjectionBox.Text = "Page 0??.txt";
        await SmokeWaitAsync(() => search.ResultCount == 198, "filtered collection input");
        var ordered = search.Results.Select(hit => hit.Path).ToArray();
        const string name = "Issue 17 · Proofs";
        SmokeInvoke(bar.Collections);
        var dialog = (CollectionsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "File collections");
        T Part<T>(string key) where T : FrameworkElement => (T)dialog.FindName(key);
        void Press(string key) => SmokeInvoke(Part<Button>(key));
        ListView Rows() => Part<ListView>("References");
        var first = Guid.Empty;
        try
        {
            await SmokeWaitAsync(() => Rows().Items.Count == 160, "collection first page");
            Press("Next");
            SmokeAssert(Rows().Items.Count == 38, "The last page should have the remaining 38 references.");
            Press("Previous");
            Part<TextBox>("ListName").Text = name;
            await SmokeWaitAsync(() => Part<Button>("SaveName").IsEnabled, "name accepted");
            Press("SaveName");
            await SmokeWaitAsync(() => dialog.Selected?.Paths.Length == 198 && dialog.IsPrimaryButtonEnabled,
                "saving the filtered result list");
            first = dialog.Selected!.Id;
            SmokeAssert(dialog.Selected.Paths.SequenceEqual(ordered), "Saved order or paths differ from the filtered results.");
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await SmokeWaitAsync(() => _searchUi.ActiveCollection(pane) == first && !search.CanCancel && search.ResultCount == 198,
                "opening a saved collection");
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }

        var proof = Directory.CreateDirectory(Path.Combine(root, "Proofreading")).FullName;
        var extra = Path.Combine(proof, "Review.md");
        var note = Path.Combine(proof, "Index.md");
        await File.WriteAllTextAsync(extra, "Ready to publish");
        await File.WriteAllTextAsync(note, "Edits pending");
        await workspace.NavigatePaneAsync(pane, proof);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => !search.IsActive && _panes.PrimaryFiles.Count == 2, "leave collection for another folder");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        var adding = _commands.RunAppCommandAsync("collect-selection");
        dialog = (CollectionsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "File collections");
        try
        {
            Part<ComboBox>("Library").SelectedIndex = 1;
            await SmokeWaitAsync(() => dialog.Selected?.Id == first, "choose the original collection");
            Press("AddButton");
            await SmokeWaitAsync(() => dialog.Selected?.Paths.Length == 200 && dialog.IsPrimaryButtonEnabled, "add files from another folder");
            Press("AddButton");
            await SmokeWaitAsync(() => Part<TextBlock>("Status").Text.Contains("already"), "skip duplicate additions");
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await adding;
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }

        var persisted = (await store.LoadAsync()).Single(list => list.Id == first);
        SmokeAssert(persisted.Paths.Length == 200 && search.ResultCount == 200 && search.Results.Any(row => row.Path == extra),
            "The combined collection is incomplete.");
        var shortcut = _layout.SidebarPanel.SavedCollections.Items.OfType<CollectionShortcut>().Single(item => item.Id == first);
        SmokeAssert(shortcut.Name == name && shortcut.Count == "200", "Collection sidebar shortcut is stale.");
        await _navigation.ReturnToFolderAsync(pane);
        await _searchUi.OpenCollectionShortcutAsync(shortcut.Id);
        bar.ProjectionBox.Text = "*.md";
        await SmokeWaitAsync(() => search.ResultCount == 2 && _panes.PrimaryFiles.Count == 2, "filter the reopened collection");
        await File.AppendAllTextAsync(extra, " today");
        await _commands.RunAppCommandAsync("refresh");
        SmokeAssert(search.Projection.Filter == "*.md" && search.ResultCount == 2
            && search.Results.Single(item => item.Path == extra).Size == (ulong)new FileInfo(extra).Length,
            "Refreshing the collection lost its projection or retained stale metadata.");

        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => row.Path == extra).ToHashSet());
        await SmokeWaitAsync(() => _selection.SelectedPaths is [var selected] && selected == extra, "select a reference to remove");
        var removing = _commands.RunAppCommandAsync("delete");
        var prompt = await SmokeOpenDialogAsync(_window.Content.XamlRoot, $"Remove from {name}?");
        SmokeAssert(prompt.PrimaryButtonText == "Remove from list" && prompt.DefaultButton == ContentDialogButton.Primary,
            "Delete in a collection must default to removing references.");
        SmokeInvoke(SmokeDialogButton(prompt, "PrimaryButton"));
        await removing;
        SmokeAssert(await File.ReadAllTextAsync(extra) == "Ready to publish today" && search.ResultCount == 1 &&
            search.Results[0].Path == note, "Removing a reference affected the original or retained its row.");

        File.Move(note, note + ".away");
        await _commands.RunAppCommandAsync("refresh");
        SmokeAssert(search.SourceCount == 198 && search.CoverageNote.Contains("1 unavailable"), "Missing reference not recorded.");
        var managing = _commands.RunAppCommandAsync("file-collections");
        dialog = (CollectionsDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "File collections");
        try
        {
            Press("CheckButton");
            var failures = Part<CheckBox>("Problems");
            await SmokeWaitAsync(() => failures.Visibility == Visibility.Visible && dialog.IsPrimaryButtonEnabled, "check availability");
            Part<TextBox>("Find").Text = "Page 012";
            await SmokeWaitAsync(() => Rows().Items.Count == 2, "filter identical names inside a collection");
            await Task.Delay(220);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "collections.png"));
            Part<TextBox>("Find").Text = "";
            failures.IsChecked = true;
            await SmokeWaitAsync(() => Rows().Items.Count == 1 && ((CollectionLine)Rows().Items[0]).FullPath == note, "inspect missing path");
            Rows().SelectedIndex = 0;
            Press("RemoveButton");
            await SmokeWaitAsync(() => dialog.Selected?.Paths.Length == 198 && dialog.IsPrimaryButtonEnabled, "remove missing path");
            Press("UndoButton");
            await SmokeWaitAsync(() => dialog.Selected?.Paths.Length == 199 && dialog.IsPrimaryButtonEnabled, "undo removal");
            SmokeCloseDialog(dialog);
            await managing;
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        File.Move(note + ".away", note);
        await _commands.RunAppCommandAsync("refresh");
        SmokeAssert(search.ResultCount == 1 && search.Results.Single().Path == note, "The item did not return after the file came back.");
        bar.ProjectionBox.Text = "Page 012";
        await SmokeWaitAsync(() => search.ResultCount == 2, "show matching paths from two folders");
        await Task.Delay(180);
        await SmokeCaptureAsync(_panes.PrimaryPaneRoot, Path.Combine(root, "collection-pane.png"));
        await _navigation.ReturnToFolderAsync(pane);
        SmokeAssert(workspace.Active.Path == proof, "The collection changed the original folder.");
        results.Add(new { scenario = "file-collections", collected = 198, added = 2, folders = 3, persisted = true,
            protectedDelete = true, unavailable = 1, undo = true, refreshFilter = true });
    }
}
#endif
