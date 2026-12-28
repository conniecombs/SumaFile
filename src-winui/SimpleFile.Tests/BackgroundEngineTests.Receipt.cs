using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task InterruptedReceiptCanBeCheckedWithoutRestartingOrRepeatingPublication()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "receipt-profile");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var input = Directory.CreateDirectory(Path.Combine(root, "receipt-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "receipt-output")).FullName;
        var source = Path.Combine(input, "report.bin");
        var target = Path.Combine(output, "report.bin");
        WriteSample(source);
        var hash = Fingerprint(source);
        var profile = BackgroundTransfers.Profile;
        await using var sender = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var peer = await PilotRuntime.ConnectAsync(BackgroundTransfers.Install, profile, ct);
        await using var view = new BackgroundMonitor(false, containment);
        var id = LocalCopyPilot.ReserveShared(profile, source, target);
        var key = id.ToString("N");
        var send = sender.Client.SubmitLocalCopyAsync(key, source, target, ct);
        await ParkAsync(peer, key, send, ct);
        var busy = Assert.Single((await view.UpdateAsync(true, null, ct)).Copies);
        Assert.True(busy.CanPauseOrResume);
        Assert.False(busy.AwaitingReceipt);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            view.UpdateAsync(true, (owner, token) => owner.CheckReceiptAsync(busy, token), ct));
        await Assert.ThrowsAsync<IpcException>(() => peer.Client.GetLocalCopyReceiptAsync(key, ct));

        // A real reader blocks the final SQLite commit after the stage is
        // recorded. Neither a production fault hook nor a full volume is needed.
        var ticket = Path.Combine(profile, "transfer-queue", $"{key}.queue");
        using (var held = new LocalDatabase(ticket, ct, readOnly: true))
        {
            held.Execute("BEGIN");
            Assert.Equal(1, held.Scalar("SELECT count(*) FROM copy_stage"));
            await peer.Client.SetLocalCopyPauseAsync(peer.Epoch, key, Guid.NewGuid().ToString("N"), 1, false, ct);
            var error = await Assert.ThrowsAsync<IpcException>(() => send);
            Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
            Assert.Equal(hash, Fingerprint(target));
            held.Execute("ROLLBACK");
        }
        var published = FileRevision.Read(target);
        var shown = Assert.Single((await view.UpdateAsync(true, null, ct)).Copies);
        Assert.True(shown.AwaitingReceipt);
        Assert.False(shown.CanControl || shown.UndoEligible || shown.RequiresReview);
        Assert.Equal("Waiting for a receipt", shown.Status);
        await using (var safe = new BackgroundMonitor(true, containment))
        {
            var row = Assert.Single((await safe.UpdateAsync(true, null, ct)).Copies);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                safe.UpdateAsync(true, (owner, token) => owner.CheckReceiptAsync(row, token), ct));
        }
        var before = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, profile, id, ct);
        Assert.Equal("accepted", before.State);
        Assert.Equal(0, before.ReceiptCount);
        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            using var window = await LaunchWindowAsync(BackgroundTransfers.Install, input, output,
                WindowProbe.CheckReceipt, containment, ct);
            Assert.True(window.CloseMainWindow());
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
            Checked("desktop receipt");
        }
        else
            await view.UpdateAsync(true, (owner, token) => owner.CheckReceiptAsync(shown, token), ct);
        var reviewed = Assert.Single((await view.UpdateAsync(true, null, ct)).Copies);
        Assert.True(reviewed.RequiresReview);
        Assert.False(reviewed.AwaitingReceipt);
        Assert.False(reviewed.UndoEligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            view.UpdateAsync(true, (owner, token) => owner.CheckReceiptAsync(shown, token), ct));
        await view.UpdateAsync(true, (owner, token) => owner.PreserveAsync(reviewed, token), ct);
        var after = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, profile, id, ct);
        Assert.Equal(before.Epoch, after.Epoch);
        Assert.Equal(1, after.ReceiptCount);
        Assert.Equal("needsReview", after.State);
        Assert.Equal("interrupted", after.Receipt?.Reason);
        Assert.True(after.Acknowledged);
        Assert.Equal(published, FileRevision.Read(target));
        Assert.Equal(hash, Fingerprint(target));
        Assert.Equal(hash, Fingerprint(source));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }
}
