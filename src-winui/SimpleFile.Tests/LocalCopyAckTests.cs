using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task SharedReplaySurvivesLostAckReplyWithoutDuplicatingHistory(int pageSize)
    {
        var f = new ProfileFixture();
        const string name = "ack.bin";
        var id = f.Reserve(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyReceipt? submitted = null;
        var publications = await WithServiceAsync(f.Profile, id, "after-ack", async client =>
        {
            // Submit directly so replay owns the first projection and ACK.
            submitted = await f.Submit(client, id, name, ct);
            Assert.Equal("completed", submitted.Status);
            var lost = await Assert.ThrowsAsync<IpcException>(() =>
                LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true, expectedAcks: 1);
        Assert.Equal(1, publications);
        f.CheckHistory(1, 1);
        var history = Path.Combine(f.Profile, "copy-history.db");
        using (var db = new LocalDatabase(history, readOnly: true))
        {
            Assert.Equal(2, db.Scalar("SELECT count(*) FROM copy_replay_events"));
            // Only a separately completed acceptance page could have advanced the cursor.
            Assert.Equal(pageSize == 1 ? 1 : 0,
                db.Scalar("SELECT coalesce(max(through_sequence),0) FROM copy_replay_cursor"));
        }

        var replayed = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var page = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(3, page.HighWater);
            Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(change => change.State));
            var receipt = Assert.IsType<LocalCopyReceipt>(page.Entries[1].Receipt);
            Assert.Equal(submitted, receipt);
            Assert.Null(page.Entries[2].Receipt);

            // Two local readers can project and ACK the same immutable result.
            await Task.WhenAll(
                Task.Run(() => LocalCopyPilot.Project(f.Profile, id, receipt, ct), ct),
                Task.Run(() => LocalCopyPilot.Project(f.Profile, id, receipt, ct), ct));
            var cursors = await Task.WhenAll(LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct),
                LocalCopyReplay.CatchUpAsync(client, f.Profile, 64, ct));
            Assert.All(cursors, cursor => Assert.Equal(3, cursor));
            Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct));
            // An intact cursor alone cannot establish that the history projection still exists.
            using (var db = new LocalDatabase(history, ct))
                db.Execute("DELETE FROM copy_history");
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            f.CheckHistory(1, 1);
            var settled = await client.GetLocalCopyPageAsync(page.Epoch, 3, 0, 64, ct);
            Assert.Empty(settled.Entries);
            Assert.Equal(3, settled.HighWater);
        }, ct, shared: true, expectedAcks: 0);
        Assert.Equal(0, replayed);
        f.CheckHistory(1, 1);
        using (var db = new LocalDatabase(history, readOnly: true))
        {
            Assert.Equal(3, db.Scalar("SELECT count(*) FROM copy_replay_events"));
            Assert.Equal(3, db.Scalar("SELECT through_sequence FROM copy_replay_cursor WHERE id=1"));
        }
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }
}
