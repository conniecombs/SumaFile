#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// The duplicate checker with the real file service: its options page, a scan of a made-up folder, the results,
    /// a selection rule, the check before an action (and that it stops a group whose file changed after the scan),
    /// and a copy replaced by a hard link on this drive. The window is looked at for controls it cuts off at the size
    /// it opens at and at a small one. Nothing is moved to the Recycle Bin or deleted outside the folder made for it.
    /// </summary>
    private async Task SmokeDuplicateCheckerAsync(string root, List<object> results)
    {
        var workspace = _workspace ?? throw new InvalidOperationException("The workspace is not available");
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("The workspace has no file service");

        // Two folders: three copies of a photo, two of a video, two of a document, a file of the same size as the
        // photo with other contents, and a file with no copy.
        var photos = Path.Combine(root, "duplicates", "Photos");
        var backup = Path.Combine(root, "duplicates", "Backup");
        Directory.CreateDirectory(Path.Combine(photos, "2025"));
        Directory.CreateDirectory(Path.Combine(backup, "Videos"));
        var photo = Enumerable.Range(0, 48_000).Select(index => (byte)(index * 7)).ToArray();
        var other = photo.ToArray();
        other[^1] ^= 0xff;
        var video = Enumerable.Range(0, 300_000).Select(index => (byte)(index * 13)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(photos, "2025", "IMG_0001.jpg"), photo);
        await File.WriteAllBytesAsync(Path.Combine(photos, "copy of IMG_0001.jpg"), photo);
        await File.WriteAllBytesAsync(Path.Combine(backup, "IMG_0001.jpg"), photo);
        await File.WriteAllBytesAsync(Path.Combine(photos, "IMG_0002.jpg"), other);
        await File.WriteAllBytesAsync(Path.Combine(photos, "Holiday.mp4"), video);
        await File.WriteAllBytesAsync(Path.Combine(backup, "Videos", "Holiday.mp4"), video);
        await File.WriteAllTextAsync(Path.Combine(photos, "letter.txt"), "Dear duplicate checker, " + new string('x', 4000));
        await File.WriteAllTextAsync(Path.Combine(backup, "letter.txt"), "Dear duplicate checker, " + new string('x', 4000));
        await File.WriteAllTextAsync(Path.Combine(photos, "alone.txt"), "no copy");

        var dialog = new DuplicateCheckerDialog { PickFolderAsync = _ => Task.FromResult<string?>(null) };
        dialog.ConfigureForPath(photos, isNetwork: false, new DuplicateCheckerOptions { UseCache = false });
        dialog.ShowConfiguration();
        var host = dialog.ShowScanHostAsync();
        try
        {
            var page = (FrameworkElement)dialog.Content;
            await SmokeWaitAsync(() => page.IsLoaded && page.ActualWidth > 0, "the duplicate checker's options");
            // A second folder, as "Add folder…" adds one.
            var folders = SmokeDescendants<TextBox>(page).Single(box => box.Name == "FoldersTextBox");
            folders.Text = photos + Environment.NewLine + backup;
            await Task.Delay(300);
            SmokeAssert(dialog.Folders.Length == 2, $"The folders to scan are {string.Join(" | ", dialog.Folders)}");
            await SmokeHoldWindowAsync(dialog);
            await SmokeCaptureAsync(page, Path.Combine(root, "duplicates-options-polish.png"));

            dialog.ShowScanning();
            var result = await fileOps.DuplicateCheckAsync(dialog.Folders[0], dialog.ScanOptions);
            SmokeAssert(result.Roots.Count == 2, $"The scan's folders: {string.Join(" | ", result.Roots)}");
            var sizes = result.Groups.Select(group => group.Files.Count).Order().ToArray();
            SmokeAssert(sizes.SequenceEqual([2, 2, 3]), $"The groups have {string.Join(", ", sizes)} copies");
            SmokeAssert(result.Groups.All(group => group.Confirmed), "A group of copies was not compared by content");
            dialog.ShowResults(result);

            var list = SmokeDescendants<ListView>(page).Single(view => view.Name == "GroupsList");
            await SmokeWaitAsync(() => list.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 }, "the duplicate results' rows");
            var rows = dialog.Results!;
            SmokeAssert(rows.Keep(DuplicateKeepRule.Newest) == 3 && rows.SelectedCount == 4, $"Keep the newest selected {rows.SelectedCount}");
            await Task.Delay(300);
            SmokeAssert(SmokeDescendants<Button>(page).Single(button => button.Name == "ApplyButton").IsEnabled, "Apply is not enabled with copies selected");
            await SmokeHoldWindowAsync(dialog);
            await SmokeCaptureAsync(page, Path.Combine(root, "duplicates-results-polish.png"));

            // Each selected file and one kept copy are checked again by the file service; a file changed after the
            // scan stops its group, and only its group.
            var checks = await fileOps.DuplicateVerifyAsync(rows.ToVerify());
            SmokeAssert(checks.Length == 3 && checks.All(check => check.Ok), "A group as the scan found it was refused: " + string.Join("; ", checks.Select(check => check.Reason)));
            var changed = rows.Groups.SelectMany(group => group.Files).First(file => file.IsSelected);
            await File.AppendAllTextAsync(changed.Path, "changed after the scan");
            checks = await fileOps.DuplicateVerifyAsync(rows.ToVerify());
            SmokeAssert(checks.Count(check => !check.Ok) == 1, "A file changed after the scan did not stop its group, or stopped others");
            SmokeAssert(checks.Single(check => !check.Ok).Reason?.Contains("changed since the scan", StringComparison.Ordinal) == true,
                "The refusal does not say the file changed: " + checks.Single(check => !check.Ok).Reason);

            // A copy replaced by a hard link is one file under two names: a change under one name shows under the other.
            // The group is one of two copies that the change above did not touch, given to the file service as the
            // scan found it: the service checks its files itself as it links.
            var pair = result.Groups.First(group => group.Files.Count == 2
                && !group.Files.Any(file => string.Equals(file.Path, changed.Path, StringComparison.OrdinalIgnoreCase)));
            var keep = pair.Files[0].Path;
            var replace = pair.Files[1].Path;
            DuplicateFileAsScanned Scanned(DuplicateCheckFile file) =>
                new() { Path = file.Path, Size = file.Size, ModifiedMs = file.ModifiedMs, CheckContent = true };
            var toLink = new DuplicateGroupToCheck { Hash = pair.Hash, Keep = [Scanned(pair.Files[0])], ActOn = [Scanned(pair.Files[1])] };
            var besideBefore = Directory.GetFiles(Path.GetDirectoryName(replace)!).Length;
            var outcomes = await fileOps.DuplicateHardLinkAsync(toLink);
            SmokeAssert(outcomes.Single().Error is null, "The copy was not replaced by a hard link: " + outcomes.Single().Error);
            await File.AppendAllTextAsync(keep, " P.S.");
            SmokeAssert((await File.ReadAllTextAsync(replace)).EndsWith(" P.S.", StringComparison.Ordinal), "The hard link is not the kept file");
            SmokeAssert(
                Directory.GetFiles(Path.GetDirectoryName(replace)!).Length == besideBefore,
                "The hard link left a temporary name behind: " + string.Join(", ", Directory.GetFiles(Path.GetDirectoryName(replace)!)));
            // Asked again, the kept copy is no longer as the scan found it (it was just written to): nothing is linked.
            outcomes = await fileOps.DuplicateHardLinkAsync(toLink);
            SmokeAssert(outcomes.Single().Error is not null, "A group whose kept copy changed after the scan was linked again");

            // A small window: everything is still in it, the list scrolls.
            SecondaryWindowChrome.Resize(dialog, 620, 520);
            await Task.Delay(500);
            var (cutOff, held) = SmokeFindings(page, content: null);
            SmokeAssert(held >= 8, $"Only {held} controls of the duplicate checker were held to the rules");
            SmokeAssert(cutOff.Count == 0, "At 620 by 520 the duplicate checker cuts off: " + string.Join("; ", cutOff));
            await SmokeHoldWindowAsync(dialog);
            await SmokeCaptureAsync(page, Path.Combine(root, "duplicates-small-polish.png"));
            results.Add(new
            {
                scenario = "duplicate-checker",
                groups = result.Groups.Count,
                held,
                passed = true,
            });
        }
        finally
        {
            dialog.CloseScanHost();
            await host;
        }
    }
}
#endif
