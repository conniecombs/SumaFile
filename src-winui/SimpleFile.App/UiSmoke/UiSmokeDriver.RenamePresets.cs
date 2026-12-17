#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using System.Text.Json;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeRenamePresetsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Batch rename")).FullName;
        string Source(int n) => Path.Combine(folder, $"Photo {n}.jpg");
        string Output(int n) => Path.Combine(folder, n == 1 ? "Studio_001 (1).jpg" : $"Studio_{n:000}.jpg");
        var reserved = Path.Combine(folder, "Studio_001.jpg");
        await Task.Run(() =>
        {
            File.WriteAllText(reserved, "original");
            for (int n = 1; n <= 510; ++n) File.WriteAllBytes(Source(n), new byte[n <= 12 ? 1024 + n : 21]);
        });
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 511, "the rename fixture");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => row.Name.StartsWith("Photo ")).ToHashSet());
        await SmokeWaitAsync(() => _selection.ActiveSelectedRows.Count == 510, "510 rename selections");
        var opening = _commands.RunAppCommandAsync("advanced-rename");
        await SmokeWaitAsync(() => _files.AdvancedRenameWindow?.AllRows.Count == 510, "a complete preview");
        var editor = _files.AdvancedRenameWindow!;
        var body = (FrameworkElement)editor.Content;
        T Control<T>(string name) where T : FrameworkElement => (T)body.FindName(name);
        try
        {
            var preview = Control<ListView>("PreviewList");
            SmokeAssert(preview.Items.Count == 500, "Expected a 500-row preview page.");
            SmokeInvoke(Control<Button>("NextPage"));
            await SmokeWaitAsync(() => preview.Items.Count == 10, "the final ten preview rows");
            var report = await RenamePreviewReport.WriteAsync(root, editor.AllRows);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(report));
            SmokeAssert(document.RootElement.GetProperty("items").GetArrayLength() == 510, "Only the visible page was exported.");
            File.Delete(report);
            var presets = Control<ComboBox>("Presets");
            Control<CheckBox>("TemplateEnabledCheck").IsChecked = true;
            Control<TextBox>("TemplatePatternBox").Text = "{=title('studio')}_{n}";
            Control<ComboBox>("OrderCombo").SelectedIndex = 1;
            Control<CheckBox>("MatchesOnlyCheck").IsChecked = true;
            Control<TextBox>("WhenBox").Text = "!isFolder && size >= 1KiB";
            await SmokeWaitAsync(() => editor.AllRows.Count == 12 && editor.AllRows[0].Error is not null, "existing output conflict");
            SmokeAssert(!Control<Button>("RenameButton").IsEnabled, "A rename would replace an unrelated file.");
            Control<ComboBox>("ReviewFilter").SelectedIndex = 2;
            await SmokeWaitAsync(() => preview.Items.Count == 1, "only the conflict");
            Control<ComboBox>("ReviewFilter").SelectedIndex = 0;
            Control<CheckBox>("NumberConflictsCheck").IsChecked = true;
            await SmokeWaitAsync(() => editor.RenameRequests.Length == 12 && editor.RenameRequests[0].NewName == "Studio_001 (1).jpg",
                "numbering around the unselected file");
            SmokeInvoke(Control<Button>("SavePreset"));
            var prompt = await SmokeOpenDialogAsync(body.XamlRoot, "Save rename preset");
            SmokeDescendants<TextBox>(prompt).First(box => box.Header as string == "Preset name").Text = "Studio selects";
            await SmokeWaitAsync(() => prompt.IsPrimaryButtonEnabled, "saving a valid preset");
            SmokeInvoke(SmokeDescendants<Button>(prompt).First(b => b.Name == "PrimaryButton"));
            await SmokeWaitAsync(() => presets.SelectedItem is RenamePreset { Name: "Studio selects" }, "saved preset");
            var saved = (RenamePreset)presets.SelectedItem;
            presets.SelectedIndex = 0;
            await SmokeWaitAsync(() => editor.AllRows.Count == 510 && editor.AllRows.All(x => !x.Changed), "original names");
            presets.SelectedItem = saved;
            await SmokeWaitAsync(() => editor.RenameRequests.Length == 12 && Control<Button>("RenameButton").IsEnabled, "reloaded preset");
            await Task.Delay(180);
            await SmokeCaptureAsync(body, Path.Combine(root, "rename-presets.png"));
            SmokeInvoke(Control<Button>("RenameButton"));
            await opening;
            SmokeAssert(Enumerable.Range(1, 12).All(i => File.Exists(Output(i)) && new FileInfo(Output(i)).Length == 1024 + i)
                && File.Exists(Source(13)) && File.ReadAllText(reserved) == "original", "Unexpected output after batch rename.");
            await _files.UndoLastAsync();
            SmokeAssert(Enumerable.Range(1, 12).All(i => File.Exists(Source(i)) && !File.Exists(Output(i))), "Undo did not restore the photo names.");
            await _files.RedoLastAsync();
            SmokeAssert(Enumerable.Range(1, 12).All(i => !File.Exists(Source(i)) && File.Exists(Output(i)))
                && File.ReadAllText(reserved) == "original", "Redo damaged a pre-existing file.");
            await RenamePreset.SaveAsync(workspace.FileOps!, saved, remove: true);
            results.Add(new { scenario = "rename-presets", selected = 510, changed = 12, reportRows = 510,
                collisionResolved = true, undo = true, redo = true });
        }
        finally
        {
            if (_files.AdvancedRenameWindow is not null) editor.Close();
        }
    }
}
#endif
