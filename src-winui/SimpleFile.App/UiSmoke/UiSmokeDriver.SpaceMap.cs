#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSpaceMapAsync(string root, List<object> results)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "Photo archive")).FullName;
        foreach (var (name, size) in new (string, int)[] { ("Originals", 640), ("Exports", 330), ("Travel", 280),
            ("Projects", 170), ("Textures", 146), ("Scans", 127), ("References", 80), ("Drafts", 67), ("Links", 12) })
        {
            var dir = Directory.CreateDirectory(Path.Combine(path, name)).FullName;
            for (var i = 0; i < 4; i++)
            {
                using var sample = File.Create(Path.Combine(dir, $"Photo {i+1}.jpg"));
                sample.SetLength(size * 1024L * (i + 1));
            }
        }
        var dialog = new SpaceMapDialog(_window.Content.XamlRoot, path, _files.PickFolderAsync);
        var shown = DialogHost.ShowAsync(dialog);
        await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Disk space map");
        Button? Tile(string item) => SmokeDescendants<Button>(dialog)
            .FirstOrDefault(b => AutomationProperties.GetName(b).StartsWith(item + " · ", StringComparison.Ordinal));
        await SmokeWaitAsync(() => Tile("Originals") != null, "space grid");
        await Task.Delay(220);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "space-map.png"));
        SmokeInvoke(Tile("Originals")!);
        await SmokeWaitAsync(() => Tile("Photo 4.jpg") != null, "space zoom");
        SmokeInvoke(Tile("Photo 4.jpg")!);
        SmokeAssert(dialog.ShowFile && dialog.Target == Path.Combine(path, "Originals", "Photo 4.jpg"), "Wrong map file.");
        SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => AutomationProperties.GetName(b) == "Zoom out"));
        await SmokeWaitAsync(() => Tile("Originals") != null && dialog.Target == path, "space zoom out");
        dialog.Hide();
        await shown;
        results.Add(new { scenario = "disk-space-map", passed = true });
    }
}
#endif
