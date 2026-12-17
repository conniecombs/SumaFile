#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeMetadataAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Studio photos")).FullName;
        var files = Enumerable.Range(1, 14).Select(i => Path.Combine(folder, $"Camera B {i:000}.jpg")).ToArray();
        var time = new DateTime(2026, 3, 21, 19, 28, 37, DateTimeKind.Utc);
        for (var i = 0; i < files.Length; i++)
        {
            await File.WriteAllTextAsync(files[i], $"sample {i}");
            File.SetLastWriteTimeUtc(files[i], time.AddMinutes(i));
        }
        var originals = MetadataSource.ReadSelection(files, default);
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == files.Length, "date editor fixtures");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        var opening = _commands.RunAppCommandAsync("edit-metadata");
        var dialog = (MetadataDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Edit dates and attributes");
        try
        {
            ((ComboBox)dialog.FindName("CreatedMode")).SelectedIndex = (int)DateAction.Other;
            ((ComboBox)dialog.FindName("ModifiedMode")).SelectedIndex = (int)DateAction.Shift;
            ((ComboBox)dialog.FindName("ReadOnlyFlag")).SelectedIndex = 1;
            ((ComboBox)dialog.FindName("ArchiveFlag")).SelectedIndex = 2;
            var shift = (TextBox)dialog.FindName("ModifiedInput");
            shift.Text = "+26:60";
            SmokeAssert(!dialog.IsPrimaryButtonEnabled, "Malformed shifts must not be applied.");
            shift.Text = "-01:30";
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.Plan.Length == files.Length &&
                dialog.Plan.All(item => item.After.ModifiedUtc == item.Source.Before.ModifiedUtc.AddMinutes(-90)),
                "original and proposed metadata");
            ((ListView)dialog.FindName("Items")).SelectedIndex = 2;
            await Task.Delay(225);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "edit-dates.png"));
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await opening;
            bool Edited() => originals.All(item =>
            {
                var after = FileRevision.ReadMetadata(item.Path).Before;
                return after.Flags == FileAttributes.ReadOnly && after.ModifiedUtc == item.Before.ModifiedUtc.AddMinutes(-90)
                    && after.CreatedUtc == item.Before.ModifiedUtc;
            });
            SmokeAssert(Edited(), "Unexpected values after batch metadata edit.");
            await _files.UndoLastAsync();
            SmokeAssert(originals.All(row => row.Before == FileRevision.ReadMetadata(row.Path).Before), "Undo missed a file.");
            await _files.RedoLastAsync();
            SmokeAssert(Edited(), "Redo lost a date or attribute.");
            await _files.UndoLastAsync();
            results.Add(new { scenario = "dates-attributes", files = files.Length, minutes = -90, originalModifiedToCreated = true,
                readOnly = true, undo = true, redo = true });
        }
        finally
        {
            if (dialog.IsLoaded) SmokeCloseDialog(dialog);
            foreach (var file in files)
                if (File.Exists(file) && new FileInfo(file).IsReadOnly) new FileInfo(file).IsReadOnly = false;
        }
        _selection.ClearSelectionForPane(PaneId.Primary);
    }
}
#endif
