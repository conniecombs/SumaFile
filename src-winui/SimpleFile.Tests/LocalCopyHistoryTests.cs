using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static string HistoryCommand() => Guid.NewGuid().ToString("N");

    private static Task<LocalCopyHistory> ApplyHistory(NamedPipeJsonClient client, string epoch,
        LocalCopyReceipt receipt, string command, long version, string action, CancellationToken ct) =>
        client.ApplyLocalCopyHistoryAsync(epoch, receipt.OperationId, command, version, action,
            receipt.ReceiptId, receipt.IntentDigest, ct);

    [LocalCopyServiceTheory]
    [InlineData(32)]
    public async Task CopyHistoryRetainsTheFirstCommandAndStopsAtTheRestoredRevision(int pairs)
    {
        var f = new ProfileFixture();
        const string name = "retained.bin";
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var index = Path.Combine(f.Profile, "transfer-queue", "copy-index.db");
        var hash = Hash(f.Input(name));
        var output = f.Output(name);
        var kept = Path.Combine(f.Profile, $"undo-{op}.kept");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        LocalCopyHistory? first = null;
        LocalCopyHistory? last = null;
        var publications = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var state = await client.GetLocalCopyHistoryAsync(epoch, op, ct);
            Assert.Equal("copied", state.State);
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "redo", ct));
            // A status query and a rejected request must leave older readers compatible.
            using (var before = new LocalDatabase(index, ct, readOnly: true))
            {
                Assert.Equal(1, before.Scalar("PRAGMA user_version"));
                Assert.Equal(0, before.Scalar("SELECT count(*) FROM sqlite_schema WHERE name IN ('history_actions','history_heads')"));
            }

            for (var n = 0; n < pairs; n++)
            {
                var undone = await ApplyHistory(client, epoch, receipt, HistoryCommand(), 2 * n, "undo", ct);
                first ??= undone;
                Assert.Equal(2 * n + 1, undone.Version);
                Assert.Equal("undone", undone.State);
                Assert.False(File.Exists(output));
                Assert.Equal(hash, Hash(kept));
                state = await ApplyHistory(client, epoch, receipt, HistoryCommand(), undone.Version, "redo", ct);
                Assert.Equal(2 * n + 2, state.Version);
                Assert.Equal("restored", state.State);
                Assert.False(File.Exists(kept));
                Assert.Equal(hash, Hash(output));
            }
            last = state;
            await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, receipt, HistoryCommand(), state.Version, "undo", ct));
            Assert.Equal(state, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
        }, ct, shared: true);
        Assert.Equal(1, publications);
        var revision = FileRevision.Read(output);
        Assert.Equal(Assert.IsType<LocalCopyHistory>(last).Revision, revision);

        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = await client.GetLocalCopyReceiptAsync(op, ct);
            var original = Assert.IsType<LocalCopyHistory>(first);
            var replay = await ApplyHistory(client, epoch, receipt, original.CommandId!, 0, "undo", ct);
            Assert.Equal(original with { Epoch = epoch }, replay);
            var final = Assert.IsType<LocalCopyHistory>(last);
            Assert.Equal(final with { Epoch = epoch }, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
        }, ct, shared: true));
        Assert.Equal(revision, FileRevision.Read(output));
        Assert.Equal(hash, Hash(output));
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.False(File.Exists(kept));
        using (var after = new LocalDatabase(index, ct, readOnly: true))
        {
            Assert.Equal(2, after.Scalar("PRAGMA user_version"));
            Assert.Equal(64, after.Scalar("SELECT count(*) FROM history_actions WHERE revision IS NOT NULL"));
            Assert.Equal(1, after.Scalar("""
                SELECT count(*) FROM history_heads h JOIN history_actions a
                ON a.operation=h.operation AND h.version=a.version
                WHERE h.version=64 AND h.pending=0 AND length(h.checksum)>0
                """));
        }
        f.CheckHistory(1, 1);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("downgrade")]
    [InlineData("deleted-tail")]
    [InlineData("changed-revision")]
    [InlineData("missing-head")]
    [InlineData("missing-table")]
    [InlineData("changed-head")]
    [InlineData("empty-ledger")]
    public async Task CopyHistoryStartupRefusesAnInconsistentLedgerWithoutRepairingIt(string damage)
    {
        var f = new ProfileFixture();
        const string name = "ledger.bin";
        var id = f.Reserve(name);
        var hash = Hash(f.Input(name));
        var index = Path.Combine(f.Profile, "transfer-queue", "copy-index.db");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct);
        }, ct, shared: true));
        using (var db = new LocalDatabase(index, ct))
        {
            Assert.Equal(2, db.Scalar("PRAGMA user_version"));
            Assert.Equal(2, db.Scalar("SELECT count(*) FROM history_actions"));
            Assert.Equal(2, db.Scalar("SELECT version FROM history_heads"));
            db.Execute(damage switch
            {
                "downgrade" => "PRAGMA user_version=1",
                "empty-ledger" => "DELETE FROM history_heads; DELETE FROM history_actions",
                // The remaining prefix alone looks valid. Only the head can detect the lost tail.
                "deleted-tail" => "DELETE FROM history_actions WHERE version=2",
                // Corrupt an older revision while keeping its original checksum and the latest result.
                "changed-revision" => "UPDATE history_actions SET revision=revision||'0' WHERE version=1",
                "missing-head" => "DELETE FROM history_heads",
                "missing-table" => "DROP TABLE history_heads",
                "changed-head" => "UPDATE history_heads SET pending=1",
                _ => throw new ArgumentOutOfRangeException(nameof(damage)),
            });
        }
        var damagedHash = Hash(index);
        var revision = FileRevision.Read(f.Output(name));
        var start = StartInfo(f.Profile, id, null, $"SumaFile.HistoryTest.{Guid.NewGuid():N}");
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        using (var job = JobObject.CreateKillOnCloseOnly())
        using (var service = Process.Start(start)!)
        {
            job.Assign(service);
            service.StandardInput.Close();
            await service.WaitForExitAsync(ct);
            var error = await service.StandardError.ReadToEndAsync(ct);
            Assert.Equal(1, service.ExitCode);
            Assert.DoesNotContain("auth token is required", error);
            Assert.Contains("history", error, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(damagedHash, Hash(index));
        Assert.Equal(revision, FileRevision.Read(f.Output(name)));
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.Equal(hash, Hash(f.Output(name)));
        Assert.Empty(Directory.GetFiles(f.Profile, "undo-*.kept"));
        f.CheckHistory(1, 1);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task CopyHistoryRacingUndoAndRestartRestoreTheSameFileExactlyOnce(int pageSize)
    {
        var f = new ProfileFixture();
        const string name = "round-trip.bin";
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var output = f.Output(name);
        var kept = Path.Combine(f.Profile, $"undo-{op}.kept");
        var hash = Hash(f.Input(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyHistory? saved = null;
        LocalCopyReceipt? original = null;

        var publications = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = await f.Submit(client, id, name, ct);
            original = receipt;
            Assert.True(receipt.UndoEligible);
            // Even a projected receipt cannot authorize a move before its ACK.
            LocalCopyPilot.Project(f.Profile, id, receipt, ct);
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
            Assert.Equal(hash, Hash(output));
            Assert.False(File.Exists(kept));
            await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct);
            var initial = await client.GetLocalCopyHistoryAsync(epoch, op, ct);
            Assert.Equal(epoch, initial.Epoch);
            Assert.Equal(op, initial.OperationId);
            Assert.Equal("copied", initial.State);
            Assert.Equal(0, initial.Version);
            Assert.Null(initial.CommandId);
            Assert.Equal(receipt.Revision, initial.Revision);

            async Task<LocalCopyHistory?> TryUndo(string command)
            {
                try { return await ApplyHistory(client, epoch, receipt, command, 0, "undo", ct); }
                catch (IpcException error) when (error.Kind != IpcErrorKind.Transport) { return null; }
            }

            var commands = new[] { HistoryCommand(), HistoryCommand() };
            var results = await Task.WhenAll(commands.Select(TryUndo));
            var undone = Assert.Single(results.OfType<LocalCopyHistory>());
            Assert.Equal(commands[Array.IndexOf(results, undone)], undone.CommandId);
            Assert.Equal(1, undone.Version);
            Assert.Equal("undone", undone.State);
            Assert.Equal(undone, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
            Assert.Equal(undone, await ApplyHistory(client, epoch, receipt, undone.CommandId!, 0, "undo", ct));
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt, undone.CommandId!, 1, "redo", ct));
            Assert.False(File.Exists(output));
            Assert.Equal(hash, Hash(kept));
            Assert.Equal(FileRevision.Read(kept), undone.Revision);
            saved = undone;
        }, ct, shared: true);
        Assert.Equal(1, publications);

        var replayed = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = await client.GetLocalCopyReceiptAsync(op, ct);
            Assert.Equal(original, receipt);
            var prior = Assert.IsType<LocalCopyHistory>(saved);
            Assert.NotEqual(prior.Epoch, epoch);
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, prior.Epoch, receipt, HistoryCommand(), 1, "redo", ct));
            var current = await client.GetLocalCopyHistoryAsync(epoch, op, ct);
            Assert.Equal(prior with { Epoch = epoch }, current);
            Assert.Equal(current, await ApplyHistory(client, epoch, receipt, prior.CommandId!, 0, "undo", ct));
            var redo = HistoryCommand();
            var restored = await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct);
            Assert.Equal(2, restored.Version);
            Assert.Equal("restored", restored.State);
            Assert.Equal(redo, restored.CommandId);
            Assert.Equal(restored, await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct));
            // An old button may still request Undo after Redo has made the action legal again.
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
            Assert.Equal(restored, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
            Assert.False(File.Exists(kept));
            Assert.Equal(hash, Hash(output));
            Assert.Equal(FileRevision.Read(output), restored.Revision);
            // A fresh copy with identical bytes would still have a different volume/file ID.
            var identity = string.Join(".", receipt.Revision!.Split('.').Take(2)) + ".";
            Assert.StartsWith(identity, restored.Revision!);
            await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct);
            Assert.Equal(receipt, await client.GetLocalCopyReceiptAsync(op, ct));
            f.CheckHistory(1, 1);
        }, ct, shared: true);
        Assert.Equal(0, replayed);
        Assert.Equal(hash, Hash(f.Input(name)));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyHistoryRequiresAnEligibleBoundReceiptAndOpenAdmission(bool collision)
    {
        var f = new ProfileFixture();
        const string name = "bound.bin";
        var id = f.Reserve(name);
        var other = f.Reserve("other.bin");
        if (collision) File.WriteAllText(f.Output(name), "pre-existing destination");
        var expected = Hash(collision ? f.Output(name) : f.Input(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var sibling = await LocalCopyPilot.SubmitAsync(client, f.Profile, other, ct);
            Assert.Equal(!collision, receipt.UndoEligible);
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            var epoch = state.Epoch;
            Task<LocalCopyHistory> Undo(LocalCopyReceipt offered) =>
                ApplyHistory(client, epoch, offered, HistoryCommand(), 0, "undo", ct);
            await Assert.ThrowsAsync<IpcException>(() => Undo(receipt with { ReceiptId = sibling.ReceiptId }));
            await Assert.ThrowsAsync<IpcException>(() => Undo(receipt with { IntentDigest = sibling.IntentDigest }));
            await Assert.ThrowsAsync<IpcException>(() => Undo(receipt with { OperationId = sibling.OperationId }));
            if (collision) await Assert.ThrowsAsync<IpcException>(() => Undo(receipt));
            var freeze = HistoryCommand();
            var frozen = await client.SetLocalCopyAdmissionAsync(epoch, freeze, state.Version, true, ct);
            Assert.True(frozen.Frozen);
            await Assert.ThrowsAsync<IpcException>(() => Undo(sibling));
            await client.SetLocalCopyAdmissionAsync(epoch, HistoryCommand(), frozen.Version, false, ct);
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, sibling, freeze, 0, "undo", ct));
            Assert.Equal("copied", (await client.GetLocalCopyHistoryAsync(epoch, sibling.OperationId, ct)).State);
            Assert.Equal(Hash(f.Input("other.bin")), Hash(f.Output("other.bin")));
        }, ct, shared: true);
        Assert.Equal(collision ? 1 : 2, count);
        Assert.Equal(expected, Hash(f.Output(name)));
        Assert.Empty(Directory.GetFiles(f.Profile, "undo-*.kept"));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("undo", "source")]
    [InlineData("undo", "published")]
    [InlineData("undo", "collision")]
    [InlineData("redo", "source")]
    [InlineData("redo", "kept")]
    [InlineData("redo", "collision")]
    public async Task CopyHistoryNeverMovesReplacementsOrOverwritesAnOccupiedName(string action, string change)
    {
        var f = new ProfileFixture();
        const string name = "changed.bin";
        var id = f.Reserve(name);
        var source = f.Input(name);
        var output = f.Output(name);
        var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        var redo = action == "redo";
        var from = redo ? kept : output;
        var to = redo ? output : kept;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            if (change == "collision") File.WriteAllText(to, "another owner's bytes");
            else
            {
                var path = change == "source" ? source : from;
                var stamp = File.GetLastWriteTimeUtc(path);
                var bytes = File.ReadAllBytes(path);
                bytes[0] ^= 1;
                var replacement = Path.Combine(f.Root, "replacement.bin");
                File.WriteAllBytes(replacement, bytes);
                File.SetLastWriteTimeUtc(replacement, stamp);
                File.Move(replacement, path, overwrite: true);
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            }
            var sourceHash = Hash(source);
            var fromHash = Hash(from);
            await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, receipt, HistoryCommand(), redo ? 1 : 0, action, ct));
            Assert.Equal(sourceHash, Hash(source));
            Assert.Equal(fromHash, Hash(from));
            if (change == "collision") Assert.Equal("another owner's bytes", File.ReadAllText(to));
            else Assert.False(File.Exists(to));
        }, ct, shared: true);
        Assert.Equal(1, count);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("undo", "after-history-intent")]
    [InlineData("undo", "before-history-rename")]
    [InlineData("undo", "after-history-rename")]
    [InlineData("undo", "after-history-commit")]
    [InlineData("redo", "after-history-intent")]
    [InlineData("redo", "before-history-rename")]
    [InlineData("redo", "after-history-rename")]
    [InlineData("redo", "after-history-commit")]
    public async Task CopyHistoryRecoversOnlyCommittedCommandsAndNeverRepeatsARename(string action, string cut)
    {
        var f = new ProfileFixture();
        const string name = "interrupted.bin";
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var output = f.Output(name);
        var kept = Path.Combine(f.Profile, $"undo-{op}.kept");
        var expected = Hash(f.Input(name));
        var redo = action == "redo";
        var version = redo ? 1L : 0L;
        var command = HistoryCommand();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            if (redo)
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            }
        }, ct, shared: true);
        Assert.Equal(1, count);
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = await client.GetLocalCopyReceiptAsync(op, ct);
            var error = await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, receipt, command, version, action, ct));
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, ct, shared: true));

        var moved = cut is "after-history-rename" or "after-history-commit";
        var from = redo ? kept : output;
        var to = redo ? output : kept;
        var survivor = moved ? to : from;
        var absent = moved ? from : to;
        var stamp = FileRevision.Read(survivor);
        Assert.Equal(expected, Hash(survivor));
        Assert.False(File.Exists(absent));
        for (var restart = 0; restart < 2; restart++)
        {
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                var receipt = await client.GetLocalCopyReceiptAsync(op, ct);
                var state = await client.GetLocalCopyHistoryAsync(epoch, op, ct);
                Task<LocalCopyHistory> Retry() => ApplyHistory(client, epoch, receipt, command, version, action, ct);
                if (cut == "after-history-commit")
                {
                    Assert.Equal(redo ? "restored" : "undone", state.State);
                    Assert.Equal(version + 1, state.Version);
                    Assert.Equal(command, state.CommandId);
                    Assert.Equal(state, await Retry());
                }
                else
                {
                    Assert.Equal("needsReview", state.State);
                    Assert.Null(state.Revision);
                    await Assert.ThrowsAsync<IpcException>(Retry);
                    if (!File.Exists(output))
                    {
                        // An empty destination after interruption is still reserved.
                        var rival = f.Reserve(name);
                        await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, name, ct));
                        Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(rival.ToString("N"), ct)).State);
                    }
                }
                await Assert.ThrowsAsync<IpcException>(() =>
                    ApplyHistory(client, epoch, receipt, HistoryCommand(), version, action, ct));
                if (restart == 1)
                {
                    var open = await client.GetLocalCopyAdmissionAsync(ct);
                    var frozen = await client.SetLocalCopyAdmissionAsync(epoch, HistoryCommand(), open.Version, true, ct);
                    Assert.Equal(cut == "after-history-commit", frozen.Drained);
                }
            }, ct, shared: true));
            Assert.Equal(expected, Hash(f.Input(name)));
            Assert.Equal(expected, Hash(survivor));
            Assert.Equal(stamp, FileRevision.Read(survivor));
            Assert.False(File.Exists(absent));
        }
        Directory.Delete(f.Root, recursive: true);
    }
}
