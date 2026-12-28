using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private static Guid SaveCopy(string source, string output)
    {
        using var ordinary = WriterModeGate.EnterOrdinary();
        using var ticket = new TransferQueueStore().Reserve([source], output, false, null, FileRevision.CheckTransferFolder(output));
        return ticket.Header.Id;
    }

    [StagedFact(desktop: true)]
    public async Task DesktopCloseLeavesWorkRunningOrWaitsForTheConfirmedPause()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        var input = Directory.CreateDirectory(Path.Combine(root, "choice-input")).FullName;
        var sample = TransferTestFile.Generate(input, "choice.bin", 1024 * 1024 * 1024);
        var source = sample.Source;
        await CheckAsync(WindowProbe.ContinueOnClose);
        await CheckAsync(WindowProbe.PauseOnClose);
        sample.RetireSource();
        Checked("desktop active close");

        async Task CheckAsync(WindowProbe choice)
        {
            using var state = new TestProfile(root, $"choice-{choice}");
            var output = Directory.CreateDirectory(Path.Combine(root, $"choice-output-{choice}")).FullName;
            var target = Path.Combine(output, Path.GetFileName(source));
            var id = SaveCopy(source, output);
            var key = id.ToString("N");
            using var mode = WriterModeGate.EnterBackground();
            using var containment = JobObject.CreateKillOnCloseOnly();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = limit.Token;
            var profile = BackgroundTransfers.Profile;
            await using var observer = await BackgroundRuntime.OpenAsync(ct, containment);
            using var desktop = await LaunchWindowAsync(BackgroundTransfers.Install, input, output, choice, containment, ct);
            await desktop.WaitForExitAsync(ct);
            Assert.Equal(0, desktop.ExitCode);
            var closed = PilotUiLifetime.Status(profile);
            Assert.False(closed.Running || closed.CanRestart);
            Assert.Equal(0, closed.LastExitCode);
            var pause = await observer.Client.GetLocalCopyPauseAsync(observer.Epoch, key, ct);
            if (choice == WindowProbe.PauseOnClose)
            {
                Assert.True(pause.Active && pause.Requested && pause.Paused && pause.Version == 1);
                Assert.False(File.Exists(target));
                await observer.Client.SetLocalCopyPauseAsync(observer.Epoch, key, Guid.NewGuid().ToString("N"),
                    pause.Version, false, ct);
            }
            else Assert.False(pause.Requested || pause.Paused);
            while ((await observer.Client.GetLocalCopySnapshotAsync(key, ct)).Receipt is null) await Task.Delay(25, ct);
            var receipt = await LocalCopyPilot.GetReceiptAsync(observer.Client, profile, id, ct);
            Assert.Equal("published", receipt.Reason);
            var result = await LocalCopyPilot.ReadSnapshotAsync(observer.Client, profile, id, ct);
            Assert.Equal(observer.Epoch, result.Epoch);
            Assert.Equal(1, result.ReceiptCount);
            Assert.True(result.Acknowledged);
            Assert.True(await BackgroundRuntime.StopAsync(ct));
            sample.RetireCopy(target, Assert.IsType<string>(receipt.Revision));
        }
    }

    [StagedFact(desktop: true)]
    public async Task UnpausedCopyKeepsWritingAfterTheSubmittingDesktopDies()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "live-copy-profile");
        var input = Directory.CreateDirectory(Path.Combine(root, "live-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "live-target")).FullName;
        var sample = TransferTestFile.Generate(input, "live.bin", 512 * 1024 * 1024);
        var source = sample.Source;
        var target = Path.Combine(output, Path.GetFileName(source));
        var id = SaveCopy(source, output);

        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var profile = BackgroundTransfers.Profile;
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        await using var observer = await BackgroundRuntime.OpenAsync(ct, containment);
        var endpoint = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(profile, build.Digest));
        using var engine = endpoint.OpenEngine(build.Root)!;
        Assert.Equal(observer.EngineId, engine.Id);

        // Only the desktop submits the saved job. The observer cannot resume,
        // acknowledge or otherwise help the copy while the window is absent.
        var writes = new LiveCopyWrites(observer, engine, id, source, target);
        const WindowProbe action = WindowProbe.SavedCopy;
        using var desktop = StartWindow(build.Root, input, output, action, containment);
        // Observe the actual copy concurrently. The automation helper's own
        // process teardown can take longer than a transfer on fast media.
        var submit = VerifyWindowAsync(desktop, build.Root, containment, "-" + action, ct);
        var before = await writes.BeforeExitAsync(submit, ct);
        Assert.Equal(desktop.Id, PilotUiLifetime.Status(profile).Pid);
        desktop.Kill();
        await desktop.WaitForExitAsync(ct);
        var after = await writes.AfterExitAsync(submit, ct);
        Assert.False(PilotUiLifetime.Status(profile).Running);
        await submit;
        testOutput.WriteLine($"Engine writes before interruption {before}, after desktop exit {after} bytes.");

        using var recovered = await WaitForRecoveryAsync(build.Root, profile, desktop.Id, 1, containment, ct,
            WindowProbe.CopyFinished);
        Assert.False(engine.HasExited);
        var snapshot = await LocalCopyPilot.ReadSnapshotAsync(observer.Client, profile, id, ct);
        Assert.Equal(observer.Epoch, snapshot.Epoch);
        Assert.Equal("completed", snapshot.State);
        Assert.True(snapshot.Acknowledged);
        Assert.Equal(1, snapshot.ReceiptCount);
        Assert.True(LocalCopyPilot.HasProjectedCopy(profile, id, snapshot.Receipt!, ct));
        using (var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct, readOnly: true))
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_history"));
        Assert.Empty(BackgroundQueue.Available(ct));
        Assert.True(recovered.CloseMainWindow());
        await recovered.WaitForExitAsync(ct);
        Assert.Equal(0, recovered.ExitCode);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        sample.RetireCopy(target, Assert.IsType<string>(snapshot.Receipt!.Revision));
        sample.RetireSource();
        Checked("desktop live copy");
    }

    private sealed class LiveCopyWrites(PilotSession observer, Process engine, Guid id, string source, string target)
    {
        private readonly ulong _initial = BytesWritten(engine);
        private readonly long _size = new FileInfo(source).Length;
        private readonly string _key = id.ToString("N");

        internal async Task<ulong> BeforeExitAsync(Task submit, CancellationToken ct)
        {
            Assert.Equal(observer.EngineId, engine.Id);
            var before = await WaitForWritesAsync(_initial, true, submit, ct);
            Assert.False(File.Exists(target));
            Assert.True(before < (ulong)_size, $"Engine had already written {before} bytes.");
            return before;
        }

        internal Task<ulong> AfterExitAsync(Task submit, CancellationToken ct) =>
            WaitForWritesAsync(BytesWritten(engine), false, submit, ct);

        // Progress can be coalesced on fast storage. An old IPC sample by
        // itself cannot establish new writes after the desktop was gone.
        private async Task<ulong> WaitForWritesAsync(ulong origin, bool starting, Task submit, CancellationToken ct)
        {
            while (true)
            {
                if (submit.IsCompleted) await submit;
                var sample = await observer.Client.GetLocalCopyProgressAsync(observer.Epoch, _key, ct);
                Assert.Equal(observer.Epoch, sample.Epoch);
                Assert.Equal(_key, sample.OperationId);
                if (sample.Active)
                {
                    Assert.Equal(_size, sample.TotalBytes);
                    var written = checked(BytesWritten(engine) - origin);
                    if (written >= 4 * 1024 * 1024) return written;
                }
                else
                {
                    Assert.True(starting && !File.Exists(target), "The job ended before independent writes were observed.");
                }
                await Task.Delay(5, ct);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);

    private static ulong BytesWritten(Process process) =>
        GetProcessIoCounters(process.SafeHandle, out var counters)
            ? counters.WriteBytes : throw new Win32Exception(Marshal.GetLastWin32Error());
}
