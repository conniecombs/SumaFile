using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreezeAllowsControlsButPublicationClosesCancellation(bool early)
    {
        var f = new ProfileFixture();
        const string name = "large.bin";
        var payload = new byte[2 * 1024 * 1024];
        new Random(4031).NextBytes(payload);
        File.WriteAllBytes(f.Input(name), payload);
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var control = Guid.NewGuid().ToString("N");
        var oldEpoch = "";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var cut = early ? "hold-after-acceptance" : "hold-before-promotion";
        var publications = await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var pending = f.Submit(client, id, name, ct);
            var marker = Path.Combine(f.Profile, early ? "acceptance.ready" : "promotion.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
            var monitor = new LocalCopyMonitor(id);
            Assert.Null(await monitor.RefreshAsync(client, f.Profile, ct));
            var sample = Assert.IsType<LocalCopyProgress>(monitor.Progress);
            Assert.True(sample.Active);
            Assert.Equal(payload.LongLength, sample.TotalBytes);
            Assert.Equal(early ? 0 : payload.LongLength, sample.BytesTransferred);
            Assert.Equal("accepted", monitor.Snapshot?.State);
            oldEpoch = sample.Epoch;
            var freeze = await client.SetLocalCopyAdmissionAsync(oldEpoch, Guid.NewGuid().ToString("N"), 0, true, ct);
            Assert.False(freeze.Drained);
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyProgressAsync("stale", op, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync("stale", op, control, 1, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(oldEpoch, op, control, 2, ct));
            if (early)
            {
                Assert.True(await client.CancelLocalCopyAsync(oldEpoch, op, control, 1, ct));
                Assert.True(await client.CancelLocalCopyAsync(oldEpoch, op, control, 1, ct));
                await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyAdmissionAsync(oldEpoch, control, 1, false, ct));
            }
            else
                await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(oldEpoch, op, control, 1, ct));
            File.Delete(marker);
            var receipt = await pending;
            Assert.Equal(early ? "cancelledBeforeStart" : "published", receipt.Reason);
            Assert.Equal(!early, receipt.UndoEligible);
            var transfer = await monitor.RefreshAsync(client, f.Profile, ct);
            Assert.Equal(LocalCopyPilot.ReadTransfer(f.Profile, id, ct), transfer);
            Assert.True(transfer!.Accepted);
            Assert.Equal(receipt, monitor.Snapshot?.Receipt);
            Assert.Null(monitor.Progress);
            Assert.True((await client.GetLocalCopyAdmissionAsync(ct)).Drained);
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }, ct, shared: true);
        Assert.Equal(early ? 0 : 1, publications);
        Assert.Equal(!early, File.Exists(f.Output(name)));
        Assert.Equal(payload, File.ReadAllBytes(f.Input(name)));
        if (!early) Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        var retried = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(state.Frozen);
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(oldEpoch, op, control, 1, ct));
            if (early) Assert.True(await client.CancelLocalCopyAsync(state.Epoch, op, control, 1, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(state.Epoch, op, Guid.NewGuid().ToString("N"), 1, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 64, ct));
        }, ct, shared: true);
        Assert.Equal(0, retried);
        f.CheckHistory(1, early ? 0 : 1);
        Directory.Delete(f.Root, recursive: true);
    }
}
