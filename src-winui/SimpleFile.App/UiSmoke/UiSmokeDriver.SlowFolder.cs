#if DEBUG
using System.Diagnostics;
using System.IO.Compression;
using Microsoft.UI.Xaml;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSlowFolderAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var home = workspace.Primary.Path;
        var slow = Directory.CreateDirectory(Path.Combine(root, "Project archive")).FullName;
        await File.WriteAllTextAsync(Path.Combine(slow, "Archive notes.txt"), "ready");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new Stopwatch();
        try
        {
            // Deliberately uncooperative. Stop must release the UI even while the
            // simulated provider ignores its token. The real service handles Retry.
            workspace.Navigator.BeforeRead = (path, _) => path == slow ? held.Task : Task.CompletedTask;
            var opening = workspace.NavigatePaneAsync(PaneId.Primary, slow);
            await SmokeWaitAsync(() => _panes.PrimaryPane.StopFolder.ActualWidth > 0 &&
                _panes.PrimaryPane.StopFolder.Visibility == Visibility.Visible, "stop button on a slow folder");
            timer.Start();
            SmokeInvoke(_panes.PrimaryPane.StopFolder);
            await opening.WaitAsync(TimeSpan.FromSeconds(3));
            timer.Stop();
            await SmokeWaitAsync(() => SmokeShown(_panes.PrimaryPane.RetryFolder, _layout.RootGrid) && SmokeShown(_panes.PrimaryPane.ReturnFolder, _layout.RootGrid),
                "retry and return after stop");
            SmokeAssert(_panes.PrimaryFiles.Count == 0 && workspace.Primary.OpenProblem?.Stopped == true, "Stopped folder still showed rows.");
            await Task.Delay(180);
            SmokeAssert(_layout.CountText.Text.Contains("Opening stopped"), "Stopped folder was labelled empty.");
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "stopped-folder.png"));
            SmokeInvoke(_panes.PrimaryPane.ReturnFolder);
            await SmokeWaitAsync(() => !workspace.Primary.ListingInProgress && workspace.Primary.Path == home,
                "return to last successful folder");

            opening = workspace.NavigatePaneAsync(PaneId.Primary, slow);
            await SmokeWaitAsync(() => _panes.PrimaryPane.StopFolder.Visibility == Visibility.Visible, "delayed Escape test");
            await SmokePressKeyAsync(_panes.PrimaryPane.StopFolder, SmokeVkEscape, "stop opening folder");
            await opening.WaitAsync(TimeSpan.FromSeconds(3));
            await SmokeWaitAsync(() => SmokeShown(_panes.PrimaryPane.RetryFolder, _layout.RootGrid) && workspace.Primary.OpenProblem?.Stopped == true,
                "Escape keeps the retry action");
            workspace.Navigator.BeforeRead = null;
            SmokeInvoke(_panes.PrimaryPane.RetryFolder);
            await SmokeWaitAsync(() => !workspace.Primary.ListingInProgress && workspace.Primary.Path == slow &&
                _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "Archive notes.txt", "retry stopped folder");
            held.SetResult();
            await Task.Delay(200);
            SmokeAssert(workspace.Primary.Path == slow && _panes.PrimaryFiles.Count == 1 && workspace.Primary.OpenProblem == null,
                "Late read replaced the new listing.");
        }
        finally
        {
            workspace.Navigator.BeforeRead = null;
            held.TrySetResult();
        }

        var missing = Path.Combine(root, "Waiting for files");
        await workspace.NavigatePaneAsync(PaneId.Primary, missing);
        await SmokeWaitAsync(() => SmokeShown(_panes.PrimaryPane.RetryFolder, _layout.RootGrid) && workspace.Primary.OpenProblem?.Stopped == false,
            "retry for unavailable folder");
        Directory.CreateDirectory(missing);
        await File.WriteAllTextAsync(Path.Combine(missing, "Arrived.txt"), "arrived");
        SmokeInvoke(_panes.PrimaryPane.RetryFolder);
        await SmokeWaitAsync(() => workspace.Primary.OpenProblem == null && workspace.Primary.Path == missing
            && _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "Arrived.txt", "retry after reconnect");
        // Exercise an actual provider error without depending on a network share.
        var archive = Path.Combine(root, "Monthly reports.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) zip.CreateEntry("October.txt");
        await workspace.NavigatePaneAsync(PaneId.Primary, archive);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "October.txt", "archive before outage");
        var rev = workspace.Primary.Listing!.Revision;
        File.Move(archive, archive + ".held");
        try
        {
            await workspace.RefreshAsync(PaneId.Primary);
            await SmokeWaitAsync(() => SmokeShown(_panes.PrimaryPane.RetryRefresh, _layout.RootGrid) &&
                workspace.Primary.RefreshError != null, "old snapshot warning");
            SmokeAssert(workspace.Primary.Listing!.Revision > rev && _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "October.txt"
                && _layout.CountText.Text.Contains("Last known"), "Lost the last good snapshot.");
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "stale-folder.png"));
        }
        finally { File.Move(archive + ".held", archive); }
        SmokeInvoke(_panes.PrimaryPane.RetryRefresh);
        await SmokeWaitAsync(() => workspace.Primary.RefreshError == null && !SmokeShown(_panes.PrimaryPane.RetryRefresh, _layout.RootGrid)
            && _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Name == "October.txt" && !_layout.CountText.Text.Contains("Last known"),
            "same files verified after reconnect");
        results.Add(new { scenario = "refresh-outage", snapshotRetained = true, retryVerified = true });
        results.Add(new { scenario = "slow-folder", simulatedDelay = true, stopMs = timer.Elapsed.TotalMilliseconds,
            escape = true, back = true, lateResultIgnored = true, missingThenAvailable = true });
    }
}
#endif
