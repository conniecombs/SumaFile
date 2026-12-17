#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSessionMemoryAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Session memory")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "sample.txt"), "visible");
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        await SmokeWaitAsync(() => workspace.Primary.Path == folder && _panes.PrimaryFiles.Count == 1, "visible folder");
        await Task.Run(() =>
        {
            _searchUi.NameCatalog.Refresh(folder);
            _searchUi.NameCatalog.Find("sample.txt");
            _searchUi.NameCatalog.Find("sample.txt");
        });
        var dialog = new SessionMemoryDialog(_window.Content.XamlRoot, _session.SessionMemory!);
        var shown = DialogHost.ShowAsync(dialog);
        await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Memory and performance");
        await SmokeWaitAsync(() => dialog.Snapshot != null, "cache statistics");
        var original = dialog.Snapshot!;
        SmokeAssert(original.Rows.Select(row => row.Name).Distinct().Count() == 12, "Missing cache statistics.");
        await Task.Delay(300);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "session-memory.png"));
        var choice = SmokeDescendants<ComboBox>(dialog).Single(box => box.Name == "BudgetChoice");
        async Task ClickAsync(string name)
        {
            int before = dialog.Refreshes;
            SmokeInvoke(SmokeDescendants<Button>(dialog).Single(b => b.Name == name));
            await SmokeWaitAsync(() => dialog.Refreshes > before, name);
        }
        async Task ApplyAsync(string value)
        {
            choice.SelectedIndex = Array.IndexOf(SessionCachePolicy.Choices, value);
            await ClickAsync("ApplyBudget");
            SmokeAssert(dialog.Snapshot!.Choice == value &&
                await workspace.FileOps!.GetSettingAsync(SessionCachePolicy.Setting) == value, "Budget was not saved.");
        }
        await ApplyAsync(SessionCachePolicy.Off);
        SmokeAssert(_panes.FileContainers.Suspended && _panes.FileContainers.Retained == 0, "The detached file rows were not released.");
        await ClickAsync("ClearMemory");
        await ClickAsync("RefreshStats");
        SmokeAssert(dialog.Snapshot!.Rows.All(row => row.EstimatedBytes == 0 && row.MaxBytes == 0 && row.Count == 0),
            "A cache admitted data while disabled.");
        SmokeAssert(workspace.Primary.Path == folder && _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "sample.txt",
            "The current view changed when reusable data was released.");
        await ApplyAsync("64");
        SmokeAssert(_panes.FileContainers.Suspended == dialog.Snapshot!.Low, "File row recycling ignored memory pressure.");
        var bytes = dialog.Snapshot!.Rows.Sum(row => row.MaxBytes);
        SmokeAssert(bytes > 0 && bytes <= 64 * SessionCachePolicy.MiB, "Memory exceeded the chosen budget.");
        SmokeAssert(File.Exists(Path.Combine(folder, "sample.txt")) &&
            (await Task.Run(() => _searchUi.NameCatalog.Find("sample.txt"))).Items.Any(hit => hit.Path == Path.Combine(folder, "sample.txt")),
            "Clearing reusable data discarded the index or the file.");
        await Task.Run(() => _searchUi.NameCatalog.Remove(folder));
        await ApplyAsync(original.Choice);
        dialog.Hide();
        await shown;
        if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_MEMORY") == "1")
        {
            var size = _window.AppWindow.Size;
            var scale = _window.Content.XamlRoot.RasterizationScale;
            try
            {
                foreach (var (w, h) in new[] { (900, 720), (780, 620), (620, 540) })
                {
                    _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(w * scale), (int)(h * scale)));
                    await Task.Delay(160);
                    dialog = new SessionMemoryDialog(_window.Content.XamlRoot, _session.SessionMemory!);
                    shown = DialogHost.ShowAsync(dialog);
                    await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Memory and performance");
                    await SmokeWaitAsync(() => dialog.Snapshot?.Choice == original.Choice, "saved memory policy");
                    await Task.Delay(550);
                    await SmokeCaptureAsync(dialog, Path.Combine(root, $"session-memory-{w}.png"));
                    dialog.Hide();
                    await shown;
                }
            }
            finally { _window.AppWindow.Resize(size); }
        }
        results.Add(new { scenario = "session-memory", caches = original.Rows.Length, original.BudgetMiB, bytes, passed = true });
    }
}
#endif
