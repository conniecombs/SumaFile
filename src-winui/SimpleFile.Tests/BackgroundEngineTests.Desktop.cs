using SimpleFile.Core;
using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private static void WriteSample(string path, int mebibytes = 96)
    {
        var block = new byte[1024 * 1024];
        new Random(47).NextBytes(block);
        using var file = File.Open(path, FileMode.CreateNew);
        for (var i = 0; i < mebibytes; i++) file.Write(block);
    }

    private static async Task ParkAsync(PilotSession peer, string id, Task send, CancellationToken ct)
    {
        while (!(await peer.Client.GetLocalCopyPauseAsync(peer.Epoch, id, ct)).Active)
        {
            Assert.False(send.IsCompleted, "The copy ended before it could be paused.");
            await Task.Delay(1, ct);
        }
        await peer.Client.SetLocalCopyPauseAsync(peer.Epoch, id, Guid.NewGuid().ToString("N"), 0, true, ct);
        while (!(await peer.Client.GetLocalCopyPauseAsync(peer.Epoch, id, ct)).Paused)
            await Task.Delay(5, ct);
    }

    private async Task TestDesktopAsync(PilotGeneration build, string profile, string input, string output,
        PilotSession peer, JobObject containment, CancellationToken ct)
    {
        static byte[] Hash(string path)
        {
            using var file = File.OpenRead(path);
            return SHA256.HashData(file);
        }

        var source = Path.Combine(input, "desktop-loss.bin");
        var target = Path.Combine(output, Path.GetFileName(source));
        WriteSample(source);
        var hash = Hash(source);
        BackgroundWindowSession.Save(input, output);
        using var desktop = await LaunchWindowAsync(build.Root, input, output, WindowProbe.Open, containment, ct);
        await VerifyWindowAsync(desktop, build.Root, containment, "-ExplorerReady", ct);
        await TestBrowserLossAsync(build, profile, input, output, peer, containment, desktop, ct);
        using var browser = await FindBrowserAsync(build.Root, desktop, ct);
        Assert.Equal(desktop.Id, PilotUiLifetime.Status(profile).Pid);
        Assert.Equal(output, PilotWorkspaceCheckpoint.Load(profile).Layout?.Secondary.Path);
        // Simulate an incomplete newest checkpoint. The relaunch must use
        // the prior verified document, without launching another Explorer.
        File.WriteAllBytes(Path.Combine(profile, PilotWorkspaceCheckpoint.FileName), [0,1,2]);
        Assert.True(PilotWorkspaceCheckpoint.Load(profile).FromBackup);
        // Use a separate submitting connection, then tear it down as well.
        // The surviving observer has no managed or native worker of its own.
        var operation = LocalCopyPilot.ReserveShared(profile, source, target);
        var id = operation.ToString("N");
        await using (var sender = await PilotRuntime.ConnectAsync(build.Root, profile, ct))
        {
            var send = sender.Client.SubmitLocalCopyAsync(id, source, target, ct);
            await ParkAsync(peer, id, send, ct);
            browser.Kill();
            await browser.WaitForExitAsync(ct);
            desktop.Kill();
            await desktop.WaitForExitAsync(ct);
            _ = send.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        Assert.False(File.Exists(target));
        await peer.Client.SetLocalCopyPauseAsync(peer.Epoch, id, Guid.NewGuid().ToString("N"), 1, false, ct);
        while ((await peer.Client.GetLocalCopySnapshotAsync(id, ct)).Receipt is null) await Task.Delay(25, ct);
        var complete = await peer.Client.GetLocalCopySnapshotAsync(id, ct);
        Assert.Equal("completed", complete.State);
        Assert.False(complete.Acknowledged);
        Assert.Equal(hash, Hash(target));
        Assert.Equal(hash, Hash(source));
        using var restored = await WaitForRecoveryAsync(build.Root, profile, desktop.Id, 1, containment, ct);
        while (!(await peer.Client.GetLocalCopySnapshotAsync(id, ct)).Acknowledged) await Task.Delay(50, ct);
        var after = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, profile, operation, ct);
        Assert.Equal(complete.Receipt, after.Receipt);
        Assert.Equal(1, after.ReceiptCount);
        Assert.True(LocalCopyPilot.HasProjectedCopy(profile, operation, after.Receipt!, ct));
        Assert.Equal(peer.EngineId, PilotEndpoint.Read(profile, build.Digest)!.Pid);
        restored.Kill();
        await restored.WaitForExitAsync(ct);
        using var safe = await WaitForRecoveryAsync(build.Root, profile, restored.Id, 2, containment, ct);
        safe.Kill();
        await safe.WaitForExitAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!PilotUiLifetime.Status(profile).ManualOnly || PilotUiLifetime.Status(profile).CrashCount != 3)
            await Task.Delay(50, limit.Token);
        Assert.False(PilotUiLifetime.Status(profile).CanRestart);
        using var manual = await LaunchWindowAsync(build.Root, input, output, WindowProbe.Safe, containment, ct);
        Assert.True(manual.CloseMainWindow());
        await manual.WaitForExitAsync(ct);
        Assert.Equal(0, manual.ExitCode);
        var closed = PilotUiLifetime.Status(profile);
        Assert.False(closed.Running || closed.CanRestart);
        Assert.Equal(0, closed.LastExitCode);
        Assert.Equal(complete.Receipt, (await peer.Client.GetLocalCopySnapshotAsync(id, ct)).Receipt);
    }

    private async Task TestBrowserLossAsync(PilotGeneration build, string profile, string input, string output,
        PilotSession peer, JobObject containment, Process desktop, CancellationToken ct)
    {
        const string name = "browser-loss.bin";
        var source = Path.Combine(input, name);
        var target = Path.Combine(output, name);
        var collision = Path.Combine(input, "collision.txt");
        var original = Path.Combine(output, "collision.txt");
        File.WriteAllText(collision, "new contents");
        File.WriteAllText(original, "keep these bytes");
        WriteSample(source, 512);
        var hash = FileRevision.Read(source);
        using var browser = await FindBrowserAsync(build.Root, desktop, ct);
        var endpoint = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(profile, build.Digest));
        using var engine = endpoint.OpenEngine(build.Root)!;
        using var route = new ExplorerEngineRoute(build.Root, profile, input, output);
        var before = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 1, ct);
        var rows = await route.EnqueueAsync(new(), [collision], output, false, true, null, async review =>
        {
            Assert.Single(review.Existing);
            Assert.True(BackgroundConflict.Pending);
            var id = LocalCopyPilot.ReserveShared(profile, source, target);
            var key = id.ToString("N");
            await using var sender = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
            var writes = new LiveCopyWrites(peer, engine, id, source, target);
            var send = sender.Client.SubmitLocalCopyAsync(key, source, target, ct);
            var prior = await writes.BeforeExitAsync(send, ct);
            browser.Kill();
            await browser.WaitForExitAsync(ct);
            var continued = await writes.AfterExitAsync(send, ct);
            testOutput.WriteLine($"Engine writes before interruption {prior}, after listing service exit {continued} bytes.");
            var result = await send;
            Assert.Equal("published", result.Reason);
            Assert.Equal(result, await LocalCopyPilot.GetReceiptAsync(peer.Client, profile, id, ct));
            await VerifyWindowAsync(desktop, build.Root, containment, "-Reconnected", ct);
            using var replacement = await FindBrowserAsync(build.Root, desktop, ct);
            Assert.NotEqual(browser.Id, replacement.Id);
            Assert.Equal(peer.EngineId, PilotEndpoint.Read(profile, build.Digest)!.Pid);
            Assert.Equal(desktop.Id, PilotUiLifetime.Status(profile).Pid);
            Assert.Equal(hash, FileRevision.Read(source));
            using var from = File.OpenRead(source);
            using var to = File.OpenRead(target);
            Assert.Equal(SHA256.HashData(from), SHA256.HashData(to));
            Assert.True(BackgroundConflict.Pending);
            return false;
        });
        Assert.Empty(rows);
        Assert.False(BackgroundConflict.Pending);
        var after = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 1, ct);
        Assert.Equal(before.Epoch, after.Epoch);
        Assert.Equal(before.HighWater + 3, after.HighWater);
        Assert.Equal("keep these bytes", File.ReadAllText(original));
        Checked("desktop live browser");
    }

    private static async Task<Process> WaitForRecoveryAsync(string root, string profile, int prior,
        int count, JobObject containment, CancellationToken ct, WindowProbe normal = WindowProbe.Restored)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            var next = PilotUiLifetime.Status(profile);
            if (next.Running && next.Pid is int id && id != prior)
            {
                var window = Process.GetProcessById(id);
                try
                {
                    Assert.Equal(next.Created, window.StartTime.ToFileTimeUtc());
                    Assert.Equal(Path.Combine(root, "SumaFile.exe"), window.MainModule!.FileName, ignoreCase: true);
                    Assert.Equal(count, next.CrashCount);
                    Assert.Equal(count > 1, next.SafeMode);
                    await VerifyWindowAsync(window, root, containment, "-" + (count == 1 ? normal : WindowProbe.Safe), ct);
                    return window;
                }
                catch { window.Dispose(); throw; }
            }
            await Task.Delay(100, ct);
        }
        throw new IOException($"The recovery window did not start: {PilotUiLifetime.Status(profile)}.");
    }

    private static async Task<Process> FindBrowserAsync(string root, Process desktop, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (!desktop.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            foreach (var process in Process.GetProcessesByName("simplefile-service"))
            {
                try
                {
                    if (process.StartTime >= desktop.StartTime &&
                        string.Equals(process.MainModule?.FileName, Path.Combine(root, "simplefile-service.exe"),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _ = process.SafeHandle;
                        return process;
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }
            await Task.Delay(80, ct);
        }
        throw new IOException("The staged Explorer did not start a listing service.");
    }

    private enum WindowProbe
    {
        Safe, Open, Conflict, Frozen, SavedMove, SavedCopy, CopyFinished, Restored, HistoryPages, CheckReceipt,
        LeavePaused, CancelPaused, ContinueOnClose, PauseOnClose,
    }

    private static Process StartWindow(string root, string input, string output, WindowProbe mode, JobObject containment)
    {
        var start = new ProcessStartInfo(Path.Combine(root, "SumaFile.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = root,
        };
        if (mode != WindowProbe.Safe) start.ArgumentList.Add("--background-transfers");
        start.Environment["SUMAFILE_BACKGROUND_INPUT"] = input;
        start.Environment["SUMAFILE_BACKGROUND_OUTPUT"] = output;
        var window = Process.Start(start)!;
        try { containment.Assign(window); return window; }
        catch { window.Dispose(); throw; }
    }

    private static async Task<Process> LaunchWindowAsync(string root, string input, string output, WindowProbe mode,
        JobObject containment, CancellationToken ct)
    {
        var window = StartWindow(root, input, output, mode, containment);
        try
        {
            await VerifyWindowAsync(window, root, containment, "-" + mode, ct);
            return window;
        }
        catch { window.Dispose(); throw; }
    }

    private static async Task VerifyWindowAsync(Process window, string root, JobObject containment, string mode,
        CancellationToken ct)
    {
        var probe = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(root, "smoke-background-window.ps1"), "-OwnerId", window.Id.ToString(), mode },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, WorkingDirectory = root,
        };
        using var ui = Process.Start(probe)!;
        containment.Assign(ui);
        var errors = ui.StandardError.ReadToEndAsync(ct);
        await ui.WaitForExitAsync(ct);
        Assert.True(ui.ExitCode == 0, await errors);
    }
}
