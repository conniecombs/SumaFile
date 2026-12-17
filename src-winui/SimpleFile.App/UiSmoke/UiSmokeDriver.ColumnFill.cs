#if DEBUG
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeWholeFolderSortAsync(string root, List<object> results)
    {
        const int files = 5_123;
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Dimensions")).FullName;
        await Task.Run(() =>
        {
            // A valid, uncompressed 24-bit BMP. The last file has the fewest pixels.
            static byte[] Bitmap(int width)
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                int pixels = (width * 3 + 3) & ~3;
                writer.Write((ushort)0x4d42);
                foreach (var value in new[] { 54 + pixels, 0, 54, 40, width, 1 }) writer.Write(value);
                writer.Write((ushort)1);
                writer.Write((ushort)24);
                foreach (var value in new[] { 0, pixels, 0, 0, 0, 0 }) writer.Write(value);
                writer.Write(new byte[pixels]);
                return stream.ToArray();
            }

            var wide = Bitmap(2);
            for (var i = 1; i <= files; i++)
                File.WriteAllBytes(Path.Combine(folder, $"Image {i:D5}.bmp"), i == files ? Bitmap(1) : wide);
        });
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == files, "images listed");
        workspace.SetColumnVisible(PaneId.Primary, "dimensions", true);
        workspace.SetSort(PaneId.Primary, "modified");
        await SmokeWaitAsync(() => workspace.Primary.Listing is { Pending: null, Request.SortBy: "modified" }, "date sort");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        workspace.SetSort(PaneId.Primary, "dimensions");
        await SmokeWaitAsync(() => workspace.LazyColumnFill is { Kind: "dimensions", Done: true }, "dimensions calculated");
        var ready = workspace.Primary.Entries.Count(entry => entry.FactFor(LazyColumns.Dimensions)?.State == EntryFact.Ready);
        SmokeAssert(ready == files, $"Calculated dimensions for {ready} of {files} files.");
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == files && _panes.PrimaryFiles[0].Name == $"Image {files:D5}.bmp", "smallest image first");
        results.Add(new { scenario = "whole-folder-sort", files, ready, first = _panes.PrimaryFiles[0].Name, elapsedMs = timer.ElapsedMilliseconds });

        var paths = workspace.Primary.Entries.Select(entry => entry.Path).ToArray();
        var selection = new LabelSelection(paths, workspace.FileTags);
        var id = workspace.AllTags.Single(tag => tag.Name == "Work").Id;
        timer.Restart();
        await workspace.ApplyLabelChangesAsync(selection.Changes(LabelAction.Add, [id]));
        var changed = timer.ElapsedMilliseconds;
        var snapshot = workspace.FileTags;
        SmokeAssert(paths.All(path => snapshot[path].Any(label => label.Id == id)), "Missing assignments across pages.");
        timer.Restart();
        await workspace.RefreshLabelsAsync();
        var unchanged = timer.Elapsed.TotalMilliseconds;
        SmokeAssert(ReferenceEquals(snapshot, workspace.FileTags), "An unchanged library was loaded again.");
        await workspace.Undo.UndoAsync();
        SmokeAssert(paths.All(path => !workspace.FileTags.ContainsKey(path)), "Undo left label assignments behind.");
        results.Add(new { scenario = "paged-labels", items = paths.Length, changedMs = changed, unchangedMs = unchanged, undo = true });
    }
}
#endif
