#if DEBUG
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFileInspectorAsync(string root, List<object> results)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "file-inspector")).FullName;
        var path = Path.Combine(folder, "December transfers.log");
        const int size = FileInspector.SearchChunk * 64;
        const int offset = FileInspector.SearchChunk * 41 - 4;
        const string query = "retry queued";
        await Task.Run(() =>
        {
            var line = Encoding.UTF8.GetBytes("2026-12-15  09:45:11    INFO    Checksums matched   ·   280 files verified\n");
            var data = new byte[size];
            for (var i = 0; i < size; i += line.Length) line.AsSpan(0, Math.Min(line.Length, size - i)).CopyTo(data.AsSpan(i));
            Encoding.UTF8.GetBytes("\n2026-12-15  09:45:12    WARN    ").CopyTo(data.AsSpan(offset - 34));
            Encoding.UTF8.GetBytes(query + "   ·   Connection interrupted\n").CopyTo(data.AsSpan(offset));
            File.WriteAllBytes(path, data);
        });
        var workspace = _session.Workspace!;
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        workspace.SetFileListView(PaneId.Primary, "details");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == path, "file for large viewer");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        await _commands.RunAppCommandAsync("view-file");
        await SmokeWaitAsync(() => _tools.Viewers.Count == 1, "file viewer");
        var viewer = _tools.Viewers.Single();
        var body = (FrameworkElement)viewer.Content;
        T Part<T>(string name) where T : FrameworkElement => (T)body.FindName(name);
        var status = Part<TextBlock>("Status");
        Task WaitAsync(Func<bool> ready, string label) => SmokeWaitWithinAsync(
            () => Task.FromResult(!viewer.Reading && ready()), TimeSpan.FromSeconds(10), () => $"{label}. {status.Text}");
        try
        {
            await WaitAsync(() => viewer.Page is { Length: size, Mode: InspectMode.Utf8, Start: 0, End: 8192 }, "opening the log");
            Part<TextBox>("Address").Text = "L5000";
            SmokeInvoke(Part<Button>("Go"));
            await WaitAsync(() => status.Text.Contains($"Line {5000:N0}") && viewer.Page!.Display.StartsWith("2026-12-15"),
                "jump to line 5000");
            Part<TextBox>("Query").Text = query;
            SmokeInvoke(Part<Button>("FindNext"));
            await WaitAsync(() => viewer.Page?.Match?.Offset == offset && Part<TextBlock>("PageText").TextHighlighters.Count == 1,
                "matched across a read boundary");
            await Task.Delay(250);
            await SmokeCaptureAsync(body, Path.Combine(root, "file-viewer.png"));
            Part<ComboBox>("Format").SelectedIndex = (int)InspectMode.Hex;
            await WaitAsync(() => viewer.Page?.Mode == InspectMode.Hex, "switching to hex");
            Part<TextBox>("Address").Text = $"0x{offset:X}";
            SmokeInvoke(Part<Button>("Go"));
            await WaitAsync(() => viewer.Page?.Start == offset / 16 * 16, "hex jump");
            Part<TextBox>("Query").Text = "72 65 74 72 79";
            SmokeInvoke(Part<Button>("FindNext"));
            await WaitAsync(() => viewer.Page?.Match == new FileHit(offset, 5) && viewer.Page.Highlights.Length == 10, "hex search");
            await Task.Delay(200);
            await SmokeCaptureAsync(body, Path.Combine(root, "file-viewer-hex.png"));

            await File.AppendAllTextAsync(path, "\nRotated transfer log");
            SmokeInvoke(Part<Button>("NextPage"));
            await WaitAsync(() => status.Text.Contains("file changed"), "stale page rejected");
            SmokeInvoke(Part<Button>("Reload"));
            await WaitAsync(() => viewer.Page!.Length > size, "updated log size");
            Part<ComboBox>("Format").SelectedIndex = (int)InspectMode.Utf8;
            await WaitAsync(() => viewer.Page?.Mode == InspectMode.Utf8, "returning to text");
            var follow = Part<CheckBox>("Follow");
            ((IToggleProvider)new CheckBoxAutomationPeer(follow).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitAsync(() => viewer.Page!.Last && viewer.Page.Display.EndsWith("Rotated transfer log"), "follow end");
            await File.AppendAllTextAsync(path, "\nAll 280 files transferred.");
            await WaitAsync(() => viewer.Page!.Display.EndsWith("All 280 files transferred."), "live appended log");
            results.Add(new { scenario = "file-viewer", size, offset, line = 5000, hex = true, rejectedChange = true, follow = true,
                pageBytes = viewer.Page!.End - viewer.Page.Start });
        }
        finally { viewer.Close(); }
    }
}
#endif
