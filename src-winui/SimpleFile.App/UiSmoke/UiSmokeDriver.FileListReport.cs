#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFileListReportAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Design review")).FullName;
        string[] names = ["Cover copy.txt", "Final notes.txt", "Illustrations.md", "Index.csv", "Schedule.md", "Summary.md"];
        foreach (var name in names) await File.WriteAllTextAsync(Path.Combine(folder, name), "Review " + name);
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == names.Length, "report folder");
        _selection.ClearSelectionForPane(PaneId.Primary);
        var selected = _panes.PrimaryFiles.Where((_, i) => i % 2 == 0).ToArray();
        _panes.PrimaryDetailsFileList.SelectRows(selected.ToHashSet());
        await SmokeWaitAsync(() => _selection.ActiveSelectedRows.Count == selected.Length, "report selection");
        string? copied = null;
        var opening = _files.ExportFileListAsync(() => table => copied = table);
        var dialog = (FileListReportDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Export file list");
        T Part<T>(string key) => (T)dialog.FindName(key);
        try
        {
            var scope = Part<ComboBox>("Scope");
            var columns = Part<ListView>("Included");
            SmokeAssert(scope.SelectedIndex == 1, "A selection did not become the default report scope.");
            Part<ComboBox>("Preset").SelectedIndex = 2;
            await SmokeWaitAsync(() => dialog.IsSecondaryButtonEnabled && columns.Items.Count == 1, "full paths preview");
            SmokeInvoke(SmokeDialogButton(dialog, "SecondaryButton"));
            await SmokeWaitAsync(() => copied != null, "copy a tabular file list");
            SmokeAssert(copied == string.Concat(selected.Select(item => item.Path + "\r\n")), "Copied paths were not in listing order.");
            scope.SelectedIndex = 0;
            Part<ComboBox>("Preset").SelectedIndex = 0;
            Part<ComboBox>("Format").SelectedIndex = 2;
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && columns.Items.Count == 4, "inventory preview");
            var available = Part<ListView>("Choices");
            available.SelectedItem = available.Items.Cast<string>().Single(text => text == "Extension");
            SmokeInvoke(Part<Button>("Add"));
            await SmokeWaitAsync(() => columns.Items.Count == 5 && Part<Button>("Up").IsEnabled, "add an export column");
            SmokeInvoke(Part<Button>("Up"));
            Part<TextBox>("FileName").Text = "Inventory.json";
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && (string)columns.Items[3] == "Extension", "reorder export columns");
            await Task.Delay(280);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "file-list-report.png"));
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await SmokeWaitWithinAsync(() => Task.FromResult(opening.IsCompleted), TimeSpan.FromSeconds(12),
                () => "saving a report. " + Part<TextBlock>("Status").Text);
            await opening;
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, "Inventory.json")));
            var rows = json.RootElement;
            SmokeAssert(rows.GetArrayLength() == names.Length && rows[0].EnumerateObject().Select(field => field.Name)
                .SequenceEqual(["name", "type", "size", "extension", "modified"]), "Saved report did not match its preview.");
            SmokeAssert(workspace.Undo.NextUndoDescription == "Export file list · Inventory.json", "Missing file list Undo.");
            results.Add(new { scenario = "file-list-report", copied = selected.Length, rows = rows.GetArrayLength(),
                reordered = true, undo = true });
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
    }

    private static async Task SmokePagedReportAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        var source = workspace.CaptureSelectionSource(PaneId.Primary);
        var report = new FileListReport(source, IndexRanges.Of((0, source.Count)), [new ReportColumn("name", "Name")], false);
        var timer = Stopwatch.StartNew();
        var (file, totals) = await report.SaveAsync(Path.Combine(root, "large-inventory.csv"), ListFormat.Csv, null, default);
        var elapsed = timer.ElapsedMilliseconds;
        var count = await Task.Run(() =>
        {
            var line = 0;
            foreach (var name in File.ReadLines(file.Path))
                if (name != $"row-{line++:D6}.txt") throw new IOException($"Incorrect report entry at row {line}.");
            return line;
        });
        SmokeAssert(count == 100000 && totals.Count == count && workspace.Primary.Entries.Count <= 2304,
            "The file list export lost records or loaded the whole folder into the view.");
        results.Add(new { scenario = "paged-file-list-report", rows = count, resident = workspace.Primary.Entries.Count,
            elapsedMs = elapsed });
    }
}
#endif
