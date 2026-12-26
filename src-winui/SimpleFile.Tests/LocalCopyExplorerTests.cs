using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public async Task ExplorerQueueDoesNotDispatchLegacyControlsOrRetriesForAnEngineRow()
    {
        var manager = new TransferManagerViewModel();
        var finish = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.EnqueueEngineCopy(@"C:\input\item.txt", @"C:\output", (_, _) => finish.Task);
        Assert.Equal(TransferOperationStatus.Running, row.Status);
        Assert.False(row.CanCancel || row.CanPause || row.CanChangeOptions);
        manager.Cancel(row);
        Assert.False(row.CancellationToken.IsCancellationRequested);
        Assert.Equal(0, manager.ResetForServiceRestart());
        finish.SetResult(TransferOperationStatus.Failed);
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask);
        Assert.False(row.CanRetry);
    }

    [LocalEngineTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExplorerQueueUsesOnlyTheLiveOwnerAndRejectsFallback(bool occupied, bool nested)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var source = f.Input(nested ? @"A\写真\entry.bin" : "entry.bin");
        var target = f.Output(nested ? @"B\Hold here\entry.bin" : "entry.bin");
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(folder);
        File.WriteAllText(source, "unchanged source");
        if (occupied) File.WriteAllText(target, "sentinel");
        var original = Hash(source);
        await WithServiceAsync(f.Profile, Guid.NewGuid(), null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"), state.Version, true, ct);
        }, ct, shared: true);

        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            // A live engine alone cannot stand in for its recovery window.
            Assert.Throws<IOException>(() => new ExplorerEngineRoute(root, f.Profile));
            using var recovery = Process.GetCurrentProcess();
            PilotUiLifetime.RecordLaunch(f.Profile, recovery);
            using var route = new ExplorerEngineRoute(root, f.Profile);
            Assert.Throws<InvalidOperationException>(() => route.HoldFolder(f.Profile));
            using (route.HoldFolder(folder))
                Assert.Throws<IOException>(() => Directory.Move(folder, folder + ".moved"));
            var manager = new TransferManagerViewModel();
            TransferOperationViewModel Copy() => route.Enqueue(manager, [source], folder, false, true, null);
            Assert.Throws<InvalidOperationException>(() => route.Enqueue(manager, [source], folder, true, true, null));
            Assert.Throws<InvalidOperationException>(() => route.Enqueue(manager, [source], folder, false, false, null));
            Assert.Throws<InvalidOperationException>(() => route.Enqueue(manager, [source, source], folder, false, true, null));
            Assert.Throws<InvalidOperationException>(() => route.Enqueue(manager, [target], folder, false, true, null));
            Assert.Throws<InvalidOperationException>(() => route.Enqueue(manager, [source], f.Profile, false, true, null));
            Assert.Empty(manager.Operations);

            var frozen = await peer.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(frozen.Frozen);
            Assert.Equal(TransferOperationStatus.Failed, await Copy().CompletionTask.WaitAsync(ct));
            var tickets = Path.Combine(f.Profile, "transfer-queue");
            Assert.Empty(Directory.EnumerateFiles(tickets, "*.queue"));
            var open = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            var row = Copy();
            var outcome = await row.CompletionTask.WaitAsync(ct);
            Assert.False(row.CanRetry);
            if (occupied)
            {
                Assert.Equal(TransferOperationStatus.Failed, outcome);
                Assert.Equal("sentinel", File.ReadAllText(target));
                Assert.Empty(Directory.EnumerateFiles(tickets, "*.queue"));
            }
            else
            {
                Assert.True(outcome == TransferOperationStatus.Completed, row.ErrorMessage);
                Assert.Equal(original, Hash(target));
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                Assert.True(snapshot.Acknowledged && snapshot.Receipt!.UndoEligible);
                Assert.Equal(TransferOperationStatus.Failed, await Copy().CompletionTask.WaitAsync(ct));
                Assert.Single(Directory.EnumerateFiles(tickets, "*.queue"));
                f.CheckHistory(1, 1);
                await using var desktop = new PilotDesktopController(root, f.Profile, false);
                var entry = Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
                Assert.Equal(id, entry.Id);
                Assert.True(entry.UndoEligible);
                if (nested)
                {
                    Assert.Contains(@"input\A\写真\entry.bin", entry.Name);
                    Assert.Contains(@"output\B\Hold here\entry.bin", entry.Name);
                    Assert.False(File.Exists(f.Output("entry.bin")));
                }
            }
            Assert.Equal(original, Hash(source));
            var closed = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(closed.Frozen && closed.Drained);
            await peer.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }
}
