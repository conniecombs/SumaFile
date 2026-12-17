#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeAnnotationsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var ops = workspace.FileOps!;
        var pane = PaneId.Primary;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Autumn review")).FullName;
        var files = new[] { "Boardwalk", "Cedar grove", "Footbridge", "Overlook", "Riverside", "Trailhead" }
            .Select(name => Path.Combine(folder, name + ".txt")).ToArray();
        foreach (var path in files) await File.WriteAllTextAsync(path, "Keep this file intact.");
        var original = files.Select(File.GetLastWriteTimeUtc).ToArray();
        await workspace.NavigatePaneAsync(pane, folder);
        workspace.PrimaryColumns.ApplyPreset("review");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == files.Length, "annotation fixtures");
        const string first = "Print at 16 × 20. Check the shadows before delivery.";
        const string second = "Needs a second pass.";
        var data = workspace.Annotations;
        async Task RateAsync(int[] indices, int stars, string? note, bool mixed = false, bool capture = false)
        {
            _selection.ClearSelectionForPane(pane);
            _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => indices.Any(i => row.Path == files[i])).ToHashSet());
            var opening = _commands.RunAppCommandAsync("rate-files");
            var dialog = (RatingDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Edit rating and note");
            try
            {
                var rating = (RatingControl)dialog.FindName("Stars");
                var text = (TextBox)dialog.FindName("Note");
                SmokeAssert(!dialog.IsPrimaryButtonEnabled && text.IsEnabled != mixed, "Unsafe initial annotation values.");
                rating.Value = stars;
                if (mixed)
                {
                    SmokeInvoke((Button)dialog.FindName("ResetRating"));
                    SmokeAssert(!dialog.IsPrimaryButtonEnabled, "Reset must preserve mixed ratings.");
                    SmokeInvoke((Button)dialog.FindName("NoRating"));
                    SmokeAssert(dialog.IsPrimaryButtonEnabled, "Clear should propose removing existing ratings.");
                    rating.Value = stars;
                }
                if (note != null) text.Text = note;
                await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "annotation changes");
                if (capture)
                {
                    await Task.Delay(230);
                    await SmokeCaptureAsync(dialog, Path.Combine(root, "ratings.png"));
                }
                SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
                await opening;
                SmokeAssert(indices.All(i => data.Index.Find(files[i])?.Rating == stars),
                    $"Rating failed. {data.ReadError} {workspace.ErrorMessage}");
            }
            finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        }
        try
        {
            await RateAsync([0, 2], 5, first, capture: true);
            await RateAsync([1], 3, second);
            await RateAsync([0, 1, 3], 4, null, mixed: true);
            bool Mixed() => data.Index.Find(files[0])?.Note == first && data.Index.Find(files[1])?.Note == second
                && data.Index.Find(files[3]) is { Rating: 4, Note.Length: 0 };
            SmokeAssert(Mixed(), "Editing a rating changed other notes.");
            await _files.UndoLastAsync();
            SmokeAssert(data.Index.Find(files[0])?.Rating == 5 && data.Index.Find(files[1])?.Rating == 3
                && data.Index.Find(files[3]) == null, "Undo did not restore prior annotations.");
            await _files.RedoLastAsync();
            SmokeAssert(Mixed(), "Redo did not restore group ratings.");
            var fresh = new FileAnnotations();
            await fresh.RefreshAsync(ops);
            SmokeAssert(fresh.Index.Find(files[0]) == data.Index.Find(files[0]) &&
                fresh.Index.Search("shadows", 5, true).Single().Path == files[2], "Reading annotations from the service failed.");
            _selection.ClearSelectionForPane(pane);
            workspace.SetSort(pane, "rating");
            if (workspace.SortAscendingFor(pane)) workspace.SetSort(pane, "rating");
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => _panes.PrimaryFiles[0].Path == files[2] && _panes.PrimaryFiles[0].ColumnText("rating") == "★★★★★"
                && _panes.PrimaryFiles[0].ColumnText("note") == first && _panes.PrimaryFiles[^1].ColumnText("rating") == "",
                "rating order and columns");
            await Task.Delay(250);
            await SmokeCaptureAsync(_panes.PrimaryPaneRoot, Path.Combine(root, "rated-files.png"));
            var matched = await workspace.CaptureSelectionSource(pane).PreviewAsync(
                new("*", When: "rating >= 4 && note != ''"), IndexRanges.Empty);
            SmokeAssert(matched.Matches == 3 && matched.Paths[0] == files[2], "Selection rules did not see the edited values.");
            var renamed = await workspace.RenameSelectedAsync(files[2], "Creek crossing.txt");
            SmokeAssert(data.Index.Find(renamed)?.Note == first && data.Index.Find(files[2]) == null, "Note did not follow a rename.");
            await _files.UndoLastAsync();
            SmokeAssert(data.Index.Find(files[2])?.Note == first && data.Index.Find(renamed) == null, "Note did not follow undo.");
            for (var i = 0; i < files.Length; i++)
                SmokeAssert(File.GetLastWriteTimeUtc(files[i]) == original[i] && await File.ReadAllTextAsync(files[i]) == "Keep this file intact.",
                    "An annotation changed the source file.");
            results.Add(new { scenario = "ratings-and-notes", saved = 4, mixedNotesKept = true, matched = matched.Matches,
                undo = true, redo = true, rename = true, reloaded = true });
        }
        finally
        {
            workspace.PrimaryColumns.ApplyPreset("default");
            workspace.SetSort(pane, "name");
            _selection.ClearSelectionForPane(pane);
        }
    }
}
#endif
