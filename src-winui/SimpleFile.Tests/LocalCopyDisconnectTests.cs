using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotDisconnectLeavesCancellationToAnExplicitCommand(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        const string name = "disconnect.bin";
        var id = f.Reserve(name);
        var operation = id.ToString("N");
        var hash = Hash(f.Input(name));
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, operation);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);

        int engineId;
        LocalCopyAdmission open;
        Task<LocalCopyReceipt> pending;
        await using (var submitter = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            engineId = submitter.EngineId;
            var initial = await submitter.Client.GetLocalCopyAdmissionAsync(ct);
            open = await submitter.Client.SetLocalCopyAdmissionAsync(submitter.Epoch, Guid.NewGuid().ToString("N"),
                initial.Version, false, ct);
            pending = LocalCopyPilot.SubmitAsync(submitter.Client, f.Profile, id, ct);
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
        }
        // Closing the pipe ends the local wait without sending a cancellation command.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);

        await using (var observer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            Assert.Equal(engineId, observer.EngineId);
            Assert.Equal(open.Epoch, observer.Epoch);
            var client = observer.Client;
            var monitor = new LocalCopyMonitor(id);
            await monitor.RefreshAsync(client, f.Profile, ct);
            var progress = Assert.IsType<LocalCopyProgress>(monitor.Progress);
            Assert.True(progress.Active);
            Assert.Equal(0, progress.BytesTransferred);
            Assert.Equal(new FileInfo(f.Input(name)).Length, progress.TotalBytes);
            var page = await client.GetLocalCopyPageAsync(open.Epoch, 0, 0, 64, ct);
            var accepted = Assert.Single(page.Entries);
            Assert.Equal(operation, accepted.OperationId);
            Assert.Equal("accepted", accepted.State);

            var frozen = await client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(frozen.Frozen);
            Assert.False(frozen.Drained);
            await Assert.ThrowsAsync<IpcException>(() => client.ShutdownAsync(ct));
            var command = Guid.NewGuid().ToString("N");
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync("stale", operation, command, 1, ct));
            if (cancel)
            {
                Assert.True(await client.CancelLocalCopyAsync(open.Epoch, operation, command, 1, ct));
                Assert.True(await client.CancelLocalCopyAsync(open.Epoch, operation, command, 1, ct));
            }
            // A confirmed request still needs the worker's terminal receipt.
            Assert.Equal("accepted", (await client.GetLocalCopySnapshotAsync(operation, ct)).State);
            Assert.False(File.Exists(f.Output(name)));
            File.Delete(marker);
            LocalCopyAdmission drained;
            while (!(drained = await client.GetLocalCopyAdmissionAsync(ct)).Drained) await Task.Delay(10, ct);
            Assert.Equal(frozen with { Drained = true }, drained);

            await monitor.RefreshAsync(client, f.Profile, ct);
            Assert.Null(monitor.Progress);
            var receipt = Assert.IsType<LocalCopyReceipt>(monitor.Snapshot?.Receipt);
            Assert.Equal(cancel ? "failed" : "completed", receipt.Status);
            Assert.Equal(cancel ? "cancelledBeforeStart" : "published", receipt.Reason);
            Assert.Equal(!cancel, receipt.UndoEligible);
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            var settled = await client.GetLocalCopyPageAsync(open.Epoch, 0, 0, 64, ct);
            Assert.Equal(["accepted", receipt.Status, "acknowledged"], settled.Entries.Select(e => e.State));
            Assert.Equal(receipt, settled.Entries[1].Receipt);
            await client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        f.CheckHistory(1, cancel ? 0 : 1);
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.Equal(!cancel, File.Exists(f.Output(name)));
        if (!cancel) Assert.Equal(hash, Hash(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }
}
