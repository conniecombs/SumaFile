using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static string TerminalBody(ProfileFixture f, Guid id, long schema, long compacted, bool retained)
    {
        using var db = new LocalDatabase(Path.Combine(f.Profile, "transfer-queue", "copy-index.db"), readOnly: true);
        Assert.Equal(schema, db.Scalar("PRAGMA user_version"));
        if (schema >= 3) Assert.Equal(compacted, db.Scalar("SELECT compacted FROM profile WHERE id=1"));
        using var query = db.Prepare("SELECT body FROM changes WHERE operation=? AND phase=2");
        Assert.True(query.Bind(1, id.ToString("N")).Read());
        var body = query.Text(0);
        Assert.False(query.Read());
        using var json = JsonDocument.Parse(body);
        Assert.Equal(retained, json.RootElement.TryGetProperty("retained", out _));
        return body;
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyRetentionPreservesPinnedReplayAndHistoryAcrossRestarts(bool previousUndo)
    {
        var f = new ProfileFixture();
        var older = previousUndo ? f.Reserve("older.bin") : Guid.Empty;
        const string name = "published.bin";
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var output = f.Output(name);
        var expected = Hash(f.Input(name));
        var kept = Path.Combine(f.Profile, $"undo-{op}.kept");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyPage? savedPage = null;
        LocalCopyReceipt? savedReceipt = null;
        Assert.Equal(previousUndo ? 2 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            if (previousUndo)
            {
                var olderReceipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, older, ct);
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await ApplyHistory(client, epoch, olderReceipt, HistoryCommand(), 0, "undo", ct);
            }
            savedReceipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            savedPage = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(previousUndo ? 6 : 3, savedPage.HighWater);
            Assert.Equal(savedPage.HighWater, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }, ct, shared: true));
        var before = Assert.IsType<LocalCopyPage>(savedPage);
        var receipt = Assert.IsType<LocalCopyReceipt>(savedReceipt);
        Assert.True(receipt.UndoEligible);
        Assert.Equal(receipt.Revision, FileRevision.Read(output));
        var original = TerminalBody(f, id, previousUndo ? 2 : 1, 0, false);
        var undo = HistoryCommand();
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            Assert.NotEqual(original, TerminalBody(f, id, previousUndo ? 4 : 3, 1, true));
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.NotEqual(before.Epoch, epoch);
            await Assert.ThrowsAsync<IpcException>(() =>
                client.GetLocalCopyPageAsync(before.Epoch, 1, before.HighWater, 1, ct));
            if (previousUndo)
            {
                // A ticket with its own outstanding Undo remains detailed.
                TerminalBody(f, older, 4, 1, false);
                var prior = await client.GetLocalCopyReceiptAsync(older.ToString("N"), ct);
                var state = await client.GetLocalCopyHistoryAsync(epoch, prior.OperationId, ct);
                Assert.Equal("undone", state.State);
                await ApplyHistory(client, epoch, prior, HistoryCommand(), state.Version, "redo", ct);
                Assert.Equal(Hash(f.Input("older.bin")), Hash(f.Output("older.bin")));
            }

            // Grow the stream. An old watermark still returns the same exact
            // changes in the new epoch, including a page with only phase two.
            var later = f.Reserve("later.bin");
            await LocalCopyPilot.SubmitAsync(client, f.Profile, later, ct);
            foreach (var change in before.Entries)
            {
                var after = change.Sequence - 1;
                var page = await client.GetLocalCopyPageAsync(epoch, after, before.HighWater, 1, ct);
                LocalCopyReplay.ValidatePage(page, epoch, after, before.HighWater, 1);
                Assert.Equal(change, Assert.Single(page.Entries));
            }
            Assert.Equal(before.HighWater + 3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            await LocalCopyPilot.AcknowledgeAsync(client, receipt, ct);
            await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, id, "later.bin", ct));
            await Assert.ThrowsAsync<IpcException>(() =>
                client.AcknowledgeLocalCopyAsync(op, receipt.ReceiptId, new string('0', 64), receipt.Sequence, ct));
            Assert.Equal(receipt.Revision, FileRevision.Read(output));
            Assert.NotNull(LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct));
            var undone = await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct);
            Assert.Equal("undone", undone.State);
            Assert.False(File.Exists(output));
            Assert.Equal(expected, Hash(kept));
        }, ct, shared: true, compact: true));
        var compactBody = TerminalBody(f, id, 4, 1, true);
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var current = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct);
            Assert.True(current.Acknowledged);
            Assert.Equal(receipt, current.Receipt);
            Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.False(File.Exists(output));
            var state = await client.GetLocalCopyHistoryAsync(current.Epoch, op, ct);
            Assert.Equal("undone", state.State);
            Assert.Equal(state, await ApplyHistory(client, current.Epoch, receipt, undo, 0, "undo", ct));
            var restored = await ApplyHistory(client, current.Epoch, receipt, HistoryCommand(), 1, "redo", ct);
            Assert.Equal("restored", restored.State);
            Assert.Equal(restored.Revision, FileRevision.Read(output));
            Assert.Equal(before.HighWater + 3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }, ct, shared: true));
        Assert.Equal(compactBody, TerminalBody(f, id, 4, 1, true));
        f.CheckHistory(previousUndo ? 3 : 2, previousUndo ? 3 : 2);
        Assert.Equal(expected, Hash(f.Input(name)));
        Assert.Equal(expected, Hash(output));
        Assert.False(File.Exists(kept));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyRetentionWaitsForANewOwnerAfterExplicitThaw(bool priorHistory)
    {
        var f = new ProfileFixture();
        var id = f.Reserve("frozen.bin");
        var older = priorHistory ? f.Reserve("prior.bin") : Guid.Empty;
        var index = Path.Combine(f.Profile, "transfer-queue", "copy-index.db");
        var ticket = Path.Combine(f.Profile, "transfer-queue", $"{id:N}.queue");
        var history = Path.Combine(f.Profile, "copy-history.db");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Assert.Equal(priorHistory ? 2 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            if (priorHistory)
            {
                var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, older, ct);
                await ApplyHistory(client, open.Epoch, receipt, HistoryCommand(), 0, "undo", ct);
                await ApplyHistory(client, open.Epoch, receipt, HistoryCommand(), 1, "redo", ct);
            }
            await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(open.Epoch, HistoryCommand(), open.Version, true, ct);
            Assert.True(frozen.Frozen && frozen.Drained);
        }, ct, shared: true));
        var unchanged = TerminalBody(f, id, priorHistory ? 2 : 1, 0, false);
        var before = (Hash(index), Hash(ticket), Hash(history));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(state.Frozen && state.Drained);
        }, ct, shared: true, compact: true));
        Assert.Equal(before, (Hash(index), Hash(ticket), Hash(history)));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            var open = await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, false, ct);
            Assert.False(open.Frozen);
        }, ct, shared: true, compact: true));
        Assert.Equal(unchanged, TerminalBody(f, id, priorHistory ? 2 : 1, 0, false));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            Assert.False(state.Frozen);
        }, ct, shared: true, compact: true));
        TerminalBody(f, id, priorHistory ? 4 : 3, 1, true);
        if (priorHistory) TerminalBody(f, older, 4, 1, false);
        Assert.Equal((before.Item2, before.Item3), (Hash(ticket), Hash(history)));
        Assert.Equal(Hash(f.Input("frozen.bin")), Hash(f.Output("frozen.bin")));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task CopyRetentionReplaysFailureEvenWhenDestinationBecomesFree(int pageSize)
    {
        var f = new ProfileFixture();
        const string name = "collision.bin";
        var id = f.Reserve(name);
        var expected = Hash(f.Input(name));
        File.WriteAllText(f.Output(name), "other owner's bytes");
        var original = Hash(f.Output(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyReceipt? saved = null;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            saved = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("failed", saved.Status);
            Assert.Equal("destinationExists", saved.Reason);
            Assert.False(saved.UndoEligible);
        }, ct, shared: true));
        var moved = Path.Combine(f.Root, "preserved.bin");
        File.Move(f.Output(name), moved);
        for (var restart = 0; restart < 2; restart++)
        {
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                TerminalBody(f, id, 3, 1, true);
                Assert.Equal(saved, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
                Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await Assert.ThrowsAsync<IpcException>(() =>
                    client.GetLocalCopyHistoryAsync(epoch, id.ToString("N"), ct));
            }, ct, shared: true, compact: true));
            Assert.False(File.Exists(f.Output(name)));
            Assert.Equal(original, Hash(moved));
            Assert.Equal(expected, Hash(f.Input(name)));
            f.CheckHistory(1, 0);
        }
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("unacknowledged")]
    [InlineData("missingProjection")]
    [InlineData("missingRow")]
    [InlineData("needsReview")]
    public async Task CopyRetentionPreservesUnresolvedOrUnprojectedReceipts(string reason)
    {
        var f = new ProfileFixture();
        const string name = "preserved.bin";
        var id = f.Reserve(name);
        var hash = Hash(f.Input(name));
        var review = reason == "needsReview";
        var unacked = reason == "unacknowledged";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        if (review)
        {
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, "after-acceptance", async client =>
            {
                var error = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, id, name, ct));
                Assert.Equal(IpcErrorKind.Transport, error.Kind);
            }, ct, shared: true));
        }
        LocalCopyReceipt? saved = null;
        Assert.Equal(review ? 0 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = review ? await client.GetLocalCopyReceiptAsync(id.ToString("N"), ct)
                : await f.Submit(client, id, name, ct);
            Assert.Equal(review ? "needsReview" : "completed", receipt.Status);
            LocalCopyPilot.Project(f.Profile, id, receipt, ct);
            if (!unacked) await LocalCopyPilot.AcknowledgeAsync(client, receipt, ct);
            saved = receipt;
        }, ct, shared: true));
        var history = Path.Combine(f.Profile, "copy-history.db");
        if (reason == "missingProjection") File.Move(history, history + ".saved");
        if (reason == "missingRow")
        {
            using var db = new LocalDatabase(history, ct);
            using var remove = db.Prepare("DELETE FROM copy_history WHERE operation_id=?");
            remove.Bind(1, id.ToString("N")).Run();
            Assert.Equal(1, db.Changes);
        }
        var original = TerminalBody(f, id, 1, 0, false);
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            Assert.Equal(original, TerminalBody(f, id, 1, 0, false));
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct);
            Assert.Equal(!unacked, snapshot.Acknowledged);
            Assert.Equal(saved, snapshot.Receipt);
            if (reason == "missingProjection") Assert.False(File.Exists(history));
            if (reason == "missingRow") f.CheckHistory(0, 0);
            if (review)
            {
                var rival = f.Reserve(name);
                await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, name, ct));
            }
            Assert.Equal(unacked ? 2 : 3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }, ct, shared: true, compact: true));
        f.CheckHistory(1, review ? 0 : 1);
        Assert.Equal(hash, Hash(f.Input(name)));
        if (review) Assert.False(File.Exists(f.Output(name)));
        else Assert.Equal(hash, Hash(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }
}
