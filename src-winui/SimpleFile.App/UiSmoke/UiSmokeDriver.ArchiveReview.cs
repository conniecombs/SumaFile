#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using System.IO.Compression;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeArchiveReviewAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Archive review")).FullName;
        var source = Path.Combine(folder, "Location recordings.zip");
        var output = Path.Combine(folder, "Location recordings");
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            foreach (var (name, data) in new (string, byte[])[]
            {
                ("Logs/12:30.txt", "at noon"u8.ToArray()),
                ("Logs/12_30.txt", "original"u8.ToArray()),
                ("Logs/Evening.txt", "after dark"u8.ToArray()),
                ("Audio/Waterfront.wav", new byte[921_700]),
                ("Audio/Forest at night.wav", new byte[782_900]),
                ("Project notes.md", new byte[1620]),
                ("Credits.txt", new byte[921]),
            })
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        }
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        _session.SyncFromWorkspace();
        _selection.SelectRow(PaneId.Primary, source, replaceSelection: true);
        var inspecting = _commands.RunAppCommandAsync("view-archive");
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Inspect archive");
        var list = (ListView)dialog.FindName("EntriesList");
        await SmokeWaitAsync(() => list.Items.Count == 7, "all paths in the archive");
        SmokeAssert(dialog.IsPrimaryButtonEnabled && ((ArchiveMember)list.Items[0]).Output == "Logs/12_30 (1).txt",
            "The planned Windows name did not give way to the existing entry.");
        await Task.Delay(150);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "archive-review.png"));
        var search = (TextBox)dialog.FindName("Search");
        search.Text = "_30 (1)";
        await SmokeWaitAsync(() => list.Items.Count == 1, "search for the planned name");
        SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton"));
        var extract = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Extract archive");
        var custom = (RadioButton)extract.FindName("RadioCustom");
        custom.IsChecked = true;
        SmokeAssert(!extract.IsPrimaryButtonEnabled && string.IsNullOrEmpty(((ExtractArchiveDialog)extract).Destination),
            "A custom destination cannot reuse a previous target.");
        ((RadioButton)extract.FindName("RadioSubfolder")).IsChecked = true;
        SmokeAssert(custom.IsChecked == false && ((RadioButton)extract.FindName("RadioHere")).IsChecked == false,
            "Several destinations appear selected.");
        SmokeAssert(extract.IsPrimaryButtonEnabled && PathRules.PathsEqual(output, ((ExtractArchiveDialog)extract).Destination),
            "The extraction destination is incorrect.");
        await Task.Delay(160);
        await SmokeCaptureAsync(extract, Path.Combine(root, "archive-extract.png"));
        var before = _transfers.Transfer!.Operations.ToArray();
        SmokeInvoke(SmokeDescendants<Button>(extract).First(b => b.Name == "PrimaryButton"));
        await inspecting;
        var operation = _transfers.Transfer.Operations.FirstOrDefault(o => !before.Contains(o))
            ?? throw new InvalidOperationException("ZIP extraction did not create a transfer.");
        await SmokeAwaitRowAsync(operation, TimeSpan.FromSeconds(20), "ZIP extraction");
        SmokeAssert(operation.Status == TransferOperationStatus.Completed && operation.ProgressPercent >= 100,
            $"Extraction status {operation.Status} at {operation.ProgressPercent}% {operation.ErrorMessage}");
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(output, "Logs", "12_30 (1).txt")) == "at noon" &&
            await File.ReadAllTextAsync(Path.Combine(output, "Logs", "12_30.txt")) == "original" &&
            Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Count() == 7,
            "The extracted names or content did not match the review.");
        results.Add(new { scenario = "archive-review", entries = 7, remapped = "Logs/12_30 (1).txt",
            operation.Status, operation.ProgressPercent, customRequiresDestination = true });
        _selection.ClearSelectionForPane(PaneId.Primary);

        var levels = Path.Combine(folder, "Recording levels.txt");
        await File.WriteAllTextAsync(levels, new string('5', 520_000));
        await workspace.RefreshAffectedPanesAsync([folder]);
        _session.SyncFromWorkspace();
        _selection.SelectRow(PaneId.Primary, levels, replaceSelection: true);
        var creating = _commands.RunAppCommandAsync("create-archive");
        var create = (CreateArchiveDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Create archive");
        var compression = (ComboBox)create.FindName("Compression");
        ((TextBox)create.FindName("NameInput")).Text = @"..\outside.zip";
        SmokeAssert(!create.IsPrimaryButtonEnabled && create.ArchiveName.Length == 0, "A relative path left Create enabled.");
        create.ArchiveName = "Sound check";
        create.ArchiveFormat = "tar.gz";
        SmokeAssert(create.ArchiveName == "Sound check.tar.gz" && compression.Items.Count == 3, "Wrong gzip options.");
        create.ArchiveFormat = "zip";
        compression.SelectedIndex = 3;
        SmokeAssert(create.ArchiveName == "Sound check.zip" && create.CompressionPreset == "store"
            && create.IsPrimaryButtonEnabled, "The ZIP preset was unavailable.");
        await Task.Delay(150);
        await SmokeCaptureAsync(create, Path.Combine(root, "archive-create.png"));
        var seen = _transfers.Transfer.Operations.ToArray();
        SmokeInvoke(SmokeDescendants<Button>(create).First(b => b.Name == "PrimaryButton"));
        await creating;
        var packed = _transfers.Transfer.Operations.FirstOrDefault(o => !seen.Contains(o))
            ?? throw new InvalidOperationException("ZIP creation did not create a transfer.");
        await SmokeAwaitRowAsync(packed, TimeSpan.FromSeconds(20), "ZIP creation");
        SmokeAssert(packed.Status == TransferOperationStatus.Completed && packed.ProgressPercent >= 100,
            $"Archive creation status {packed.Status} at {packed.ProgressPercent}% {packed.ErrorMessage}");
        using var result = ZipFile.OpenRead(Path.Combine(folder, "Sound check.zip"));
        var track = result.Entries.Single();
        SmokeAssert(track.Length == 520_000 && track.Length == track.CompressedLength, "The archive did not use the selected Store preset.");
        results.Add(new { scenario = "archive-creation", track.Length, track.CompressedLength,
            packed.Status, packed.ProgressPercent, compression = "store" });
        _selection.ClearSelectionForPane(PaneId.Primary);
        await SmokeArchiveRemovalAsync(folder, results);
    }

    private async Task SmokeArchiveRemovalAsync(string folder, List<object> results)
    {
        var workspace = _session.Workspace!;
        var source = Path.Combine(folder, "Meeting notes.zip");
        string[] names = ["Outline.md", "Decisions.txt", "Keep.txt"];
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write("Notes for the next meeting"u8);
            }
        }
        var original = await File.ReadAllBytesAsync(source);
        var confirm = workspace.Settings.ConfirmDelete;
        try
        {
            workspace.Settings.ConfirmDelete = true;
            await workspace.RefreshAffectedPanesAsync([folder]);
            _session.SyncFromWorkspace();
            _selection.SelectRow(PaneId.Primary, source, replaceSelection: true);
            var recycling = _files.TrashSelected();
            var recycle = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Move to Recycle Bin");
            SmokeCloseDialog(recycle);
            await recycling;
            SmokeAssert((await File.ReadAllBytesAsync(source)).SequenceEqual(original), "Cancelling changed the ZIP");
            workspace.Settings.ConfirmDelete = false;
            await workspace.NavigatePaneAsync(PaneId.Primary, source);
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 3, "the three entries in the ZIP");
            foreach (var cancel in new[] { true, false })
            {
                _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => row.Name != "Keep.txt").ToHashSet());
                var removing = _files.TrashSelected();
                var prompt = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Delete from the archive");
                SmokeAssert(prompt.DefaultButton == ContentDialogButton.Close &&
                    prompt.Content?.ToString()?.Contains("2 items", StringComparison.Ordinal) == true,
                    "The archive warning must name the selection and default to Cancel.");
                if (cancel) SmokeCloseDialog(prompt);
                else SmokeInvoke(SmokeDescendants<Button>(prompt).First(b => b.Name == "PrimaryButton"));
                await removing;
                if (cancel)
                    SmokeAssert((await File.ReadAllBytesAsync(source)).SequenceEqual(original), "Cancel rewrote the ZIP");
            }
            using var remaining = ZipFile.OpenRead(source);
            SmokeAssert(remaining.Entries.Count == 1 && remaining.Entries.Single().FullName == "Keep.txt",
                "ZIP removal affected a different selection.");
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "Keep.txt", "the updated archive");
            results.Add(new { scenario = "archive-removal", prompts = 3, deleted = 2, remaining = 1 });
        }
        finally
        {
            workspace.Settings.ConfirmDelete = confirm;
            await workspace.NavigatePaneAsync(PaneId.Primary, folder);
            _session.SyncFromWorkspace();
        }
    }
}
#endif
