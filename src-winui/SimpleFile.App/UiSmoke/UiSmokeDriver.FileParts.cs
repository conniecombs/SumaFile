#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFilePartsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Parts")).FullName;
        var source = Path.Combine(folder, "Studio mix.flac");
        byte[] data = new byte[4 * 1024 * 1024 + 11890];
        new Random(73).NextBytes(data);
        await File.WriteAllBytesAsync(source, data);
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        workspace.SetFileListView(PaneId.Primary, "details");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == source, "sample for splitting");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        await _commands.RunAppCommandAsync("file-parts");
        await SmokeWaitAsync(() => _tools.PartsWindows.Count == 1, "split or join window");
        var window = _tools.PartsWindows.Single();
        var body = (FrameworkElement)window.Content;
        T Part<T>(string name) where T : FrameworkElement => (T)body.FindName(name);
        var run = Part<Button>("Run");
        var mode = Part<ComboBox>("Mode");
        Task WaitAsync(Func<bool> done, string stage) => SmokeWaitWithinAsync(() => Task.FromResult(done()),
            TimeSpan.FromSeconds(12), () => $"{stage}. {Part<TextBlock>("Summary").Text} {Part<TextBlock>("Details").Text}");
        try
        {
            Part<TextBox>("PartSize").Text = "1";
            await WaitAsync(() => run.IsEnabled && Part<TextBlock>("Summary").Text.Contains("5 parts"), "preview split");
            SmokeInvoke(run);
            await WaitAsync(() => window.Result?.Output != null && mode.IsEnabled, "split into five parts");
            var result = window.Result!;
            var second = Path.Combine(result.Output!, "Studio mix.flac.002");
            SmokeAssert(Directory.EnumerateFiles(result.Output!).Count() == 6, "Expected five data files and a manifest.");
            var reveal = Part<Button>("Reveal");
            SmokeAssert(reveal.Visibility == Visibility.Visible && run.Visibility == Visibility.Collapsed,
                "Opening the saved folder was unavailable.");
            SmokeInvoke(reveal);
            await WaitAsync(() => reveal.IsEnabled && workspace.Active.Path == result.Output && _panes.PrimaryFiles.Count == 6,
                "open the output folder in SumaFile");
            window.Activate();
            mode.SelectedIndex = 2;
            Part<TextBox>("SourcePath").Text = second;
            await WaitAsync(() => run.IsEnabled && window.Result == null, "select a part");
            SmokeInvoke(run);
            await WaitAsync(() => mode.IsEnabled && window.Result?.Sha256 == result.Sha256, "verify parts");
            mode.SelectedIndex = 1;
            await WaitAsync(() => !run.IsEnabled && Part<TextBlock>("Details").Text.Contains("taken"), "protect existing original");
            Part<TextBox>("OutputName").Text = "Reassembled mix.flac";
            await WaitAsync(() => run.IsEnabled, "join preview");
            await SmokeCaptureAsync(body, Path.Combine(root, "join-files.png"));
            SmokeInvoke(run);
            await WaitAsync(() => window.Result?.Output != null && mode.IsEnabled, "joining");
            var combined = window.Result!.Output!;
            SmokeAssert(File.ReadAllBytes(combined).SequenceEqual(data) && File.ReadAllBytes(source).SequenceEqual(data),
                "The joined copy or original did not match.");
            SmokeInvoke(reveal);
            await WaitAsync(() => reveal.IsEnabled && workspace.Active.Path == folder
                && _selection.ActiveSelectedRows is [{ } file] && file.Path == combined, "reveal joined file in SumaFile");
            window.Activate();
            var damaged = await File.ReadAllBytesAsync(second);
            damaged[4] ^= 1;
            await File.WriteAllBytesAsync(second, damaged);
            Part<TextBox>("OutputName").Text = "Rejected mix.flac";
            await WaitAsync(() => window.Result == null && run.IsEnabled, "changed set");
            SmokeInvoke(run);
            await WaitAsync(() => mode.IsEnabled && Part<TextBlock>("Details").Text.Contains("mismatch in Studio mix.flac.002"),
                "identify damaged part");
            SmokeAssert(!File.Exists(Path.Combine(folder, "Rejected mix.flac")), "A corrupt joined file appeared.");
            results.Add(new { scenario = "file-parts", parts = 5, bytes = data.Length, sha256 = result.Sha256,
                verified = true, revealed = true, rejectedDamage = true, protectedOriginal = true });
        }
        finally { window.RequestClose(); }
    }
}
#endif
