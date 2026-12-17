#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeChecksumsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Press kit")).FullName;
        var covers = Directory.CreateDirectory(Path.Combine(folder, "Artwork")).FullName;
        var changed = Path.Combine(covers, "Front cover.tif");
        var removed = Path.Combine(folder, "Credits.txt");
        await File.WriteAllTextAsync(removed, "Credits");
        await File.WriteAllTextAsync(Path.Combine(folder, "Read me.md"), "Release package");
        await File.WriteAllBytesAsync(changed, new byte[524_288]);
        await File.WriteAllBytesAsync(Path.Combine(covers, "Back cover.tif"), new byte[316_416]);
        await File.WriteAllBytesAsync(Path.Combine(covers, "制作 notes.pdf"), new byte[18_432]);
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 3, "files for checksums");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        await _commands.RunAppCommandAsync("checksums");
        await SmokeWaitAsync(() => _tools.ChecksumWindows.Count == 1, "checksum window");
        var check = _tools.ChecksumWindows.Single();
        var body = (FrameworkElement)check.Content;
        T Control<T>(string name) where T : FrameworkElement => (T)body.FindName(name);
        try
        {
            var run = Control<Button>("Run");
            var list = Control<ListView>("Results");
            await SmokeWaitAsync(() => body.IsLoaded && run.IsEnabled && Control<RadioButton>("CreateMode").IsChecked == true, "create checksums");
            SmokeInvoke(run);
            await SmokeWaitWithinAsync(() => Task.FromResult(run.IsEnabled && check.Report is { Creating: true, Success: true }
                && list.Items.Count == 5), TimeSpan.FromSeconds(12), () => "checksum list " + Control<TextBlock>("Details").Text);
            var manifest = check.Report!.Manifest;
            SmokeAssert(File.Exists(manifest) && File.ReadAllLines(manifest).Length == 5, "Expected five portable digests.");
            await Task.Delay(180);
            await SmokeCaptureAsync(body, Path.Combine(root, "checksums-created.png"));

            Control<RadioButton>("VerifyMode").IsChecked = true;
            await SmokeWaitAsync(() => check.Report is null && run.IsEnabled, "enter verification");
            SmokeInvoke(run);
            await SmokeWaitAsync(() => run.IsEnabled && check.Report is { Creating: false, Success: true }, "verify all five checksums");
            var time = File.GetLastWriteTimeUtc(changed);
            using (var stream = new FileStream(changed, FileMode.Open, FileAccess.Write)) stream.WriteByte(0x37);
            File.SetLastWriteTimeUtc(changed, time);
            File.Delete(removed);
            await File.WriteAllTextAsync(Path.Combine(folder, "Late addition.txt"), "New file");
            Control<CheckBox>("Unlisted").IsChecked = true;
            SmokeInvoke(run);
            await SmokeWaitWithinAsync(() => Task.FromResult(run.IsEnabled && check.Report?.Problems == 3 &&
                list.Items.Count == 3 && list.SelectedItem is ChecksumItem), TimeSpan.FromSeconds(12),
                () => "mismatches " + Control<TextBlock>("Summary").Text + " " + Control<TextBlock>("Details").Text);
            var statuses = list.Items.Cast<ChecksumItem>().Select(row => row.Status).ToHashSet();
            SmokeAssert(statuses.SetEquals([ChecksumStatus.Changed, ChecksumStatus.Missing, ChecksumStatus.Unlisted]),
                "Expected changed, missing and unlisted results.");
            list.SelectedItem = list.Items.Cast<ChecksumItem>().Single(row => row.Status == ChecksumStatus.Changed);
            await Task.Delay(160);
            await SmokeCaptureAsync(body, Path.Combine(root, "checksums-problems.png"));
            Control<TextBox>("Search").Text = "Late";
            await SmokeWaitAsync(() => list.Items.Count == 1 && list.Items[0] is ChecksumItem { Status: ChecksumStatus.Unlisted }, "filter issues");
        }
        finally { check.Close(); }

        var outside = Directory.CreateDirectory(Path.Combine(root, "Unrelated")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "note.txt"), "A file outside the press kit");
        var junction = Path.Combine(folder, "Shortcut");
        await workspace.FileOps!.CreateLinkAsync("junction", outside, junction);
        try
        {
            var testList = Path.Combine(folder, "Links.sha256");
            await File.WriteAllTextAsync(testList, $"{new string('0', 64)}  Shortcut/note.txt\n");
            var refused = await ChecksumManifest.VerifyAsync(testList);
            var issue = refused.Items.Single();
            SmokeAssert(!refused.Success && issue.Actual is null && issue.Problem, "A checksum followed a directory junction.");
            var create = await ChecksumManifest.CreateAsync(folder, [junction], "should-not-exist");
            SmokeAssert(!File.Exists(create.Manifest) && create.Problems == 1, "A junction became a trusted input.");
            results.Add(new { scenario = "checksum-manifests", files = 5, problems = 3, preservedTimestamp = true,
                blockedJunction = true, issue = issue.Label });
        }
        finally
        {
            if (new DirectoryInfo(junction) is { Exists: true, LinkTarget: not null }) Directory.Delete(junction);
        }
        _selection.ClearSelectionForPane(PaneId.Primary);
    }
}
#endif
