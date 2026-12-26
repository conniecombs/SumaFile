using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class MoveFixture
    {
        internal ProfileFixture Files { get; } = new();
        internal string Profile => Files.Profile;
        internal string Source { get; }
        internal string Target { get; }
        internal string Revision { get; }
        internal Guid Id { get; }
        internal string Operation => Id.ToString("N");
        internal string Ticket => new TransferQueueStore(Profile).TicketPrefix(Id) + ".queue";

        internal MoveFixture(bool nested)
        {
            Source = Files.Input(nested ? @"chapter\写真.bin" : "page.txt");
            Target = Files.Output(nested ? @"archive\写真.bin" : "page.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Source, "one original");
            Revision = FileRevision.Read(Source);
            Id = LocalCopyPilot.ReserveMove(Profile, Source, Target, Revision);
        }

        internal void CheckLocation(bool atTarget)
        {
            var path = atTarget ? Target : Source;
            Assert.False(File.Exists(atTarget ? Source : Target));
            Assert.Equal("one original", File.ReadAllText(path));
            Assert.Equal(Revision.Split('.').Take(5), FileRevision.Read(path).Split('.').Take(5));
            Assert.False(File.Exists(Path.Combine(Profile, $"undo-{Operation}.kept")));
        }

        internal async Task RunAsync(Func<NamedPipeJsonClient, string, CancellationToken, Task> action,
            string? cut = null, bool compact = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            Assert.Equal(0, await WithServiceAsync(Profile, Id, cut, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await action(client, epoch, ct);
            }, ct, shared: true, compact: compact)); // No copy worker or staged promotion, even during recovery.
        }

        internal Task<LocalCopyReceipt> Move(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitMoveAsync(client, Profile, Id, epoch, ct);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalMoveRequiresItsOwnCommandAndReversesOnlyTheOriginalFile(bool nested)
    {
        var f = new MoveFixture(nested);
        var original = f.Revision;
        var op = f.Operation;
        using (var db = new LocalDatabase(f.Ticket, readOnly: true))
            Assert.Equal(7, db.Scalar("PRAGMA user_version"));
        Assert.Throws<InvalidDataException>(() => new TransferQueueStore(f.Profile).Claim(f.Id));
        Assert.True(LocalCopyPilot.IsMove(f.Profile, f.Id, default));

        LocalCopyReceipt? moved = null;
        var undo = HistoryCommand();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, f.Id, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(op, f.Source, f.Target, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyConflictAsync(epoch, op, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync("stale", op, f.Source, f.Target, original, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync(epoch, op, f.Source, f.Target, "stale", ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync(epoch, op, f.Source, f.Target + "x", original, ct));
            var other = f.Files.Reserve("ordinary");
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync(epoch, other.ToString("N"),
                f.Files.Input("ordinary"), f.Files.Output("ordinary"), FileRevision.Read(f.Files.Input("ordinary")), ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 8, ct)).HighWater);
            f.CheckLocation(false);
            moved = await f.Move(client, epoch, ct);
            Assert.Equal("completed", moved.Status);
            Assert.Equal("moved", moved.Reason);
            Assert.Equal(original, moved.SourceRevision);
            Assert.Equal(FileRevision.Read(f.Target), moved.Revision);
            Assert.True(moved.UndoEligible);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, f.Id, moved, ct));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.Project(f.Profile, f.Id, moved with { Reason = "published" }, ct));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.Project(f.Profile, f.Id, moved with { Revision = "1.2.3.4.5.6" }, ct));
            Assert.Equal("moved", (await client.GetLocalCopyHistoryAsync(epoch, op, ct)).State);
            Assert.Equal(moved, await f.Move(client, epoch, ct));
            f.CheckLocation(true);
        });
        await f.RunAsync(async (client, epoch, ct) =>
        {
            // Exercise the same history path from both a full receipt and
            // a compacted move. Both must retain the original command kind.
            if (nested) TerminalBody(f.Files, f.Id, 3, 1, true);
            Assert.Equal(moved, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct));
            File.WriteAllText(f.Source, "new owner");
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, moved!, undo, 0, "undo", ct));
            Assert.Equal("new owner", File.ReadAllText(f.Source));
            File.Delete(f.Source);
            var result = await ApplyHistory(client, epoch, moved!, undo, 0, "undo", ct);
            Assert.Equal("undone", result.State);
            f.CheckLocation(false);
            Assert.Equal(moved, await f.Move(client, epoch, ct));
            Assert.Equal(result, await ApplyHistory(client, epoch, moved!, undo, 0, "undo", ct));
            f.CheckLocation(false);
        }, compact: nested);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            File.WriteAllText(f.Target, "new destination");
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, moved!, HistoryCommand(), 1, "redo", ct));
            Assert.Equal("new destination", File.ReadAllText(f.Target));
            File.Delete(f.Target);
            var redo = await ApplyHistory(client, epoch, moved!, HistoryCommand(), 1, "redo", ct);
            Assert.Equal("restored", redo.State);
            f.CheckLocation(true);
            Assert.Equal("undone", (await ApplyHistory(client, epoch, moved!, undo, 0, "undo", ct)).State);
            f.CheckLocation(true);
            Assert.Equal(3, (await client.GetLocalCopyPageAsync("", 0, 0, 8, ct)).HighWater);
        });
        f.Files.CheckHistory(1, 1);
        Directory.Delete(f.Files.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("before-acceptance", false, 0)]
    [InlineData("after-acceptance", false, 1)]
    [InlineData("before-move-rename", false, 1)]
    [InlineData("after-move-rename", true, 1)]
    [InlineData("after-receipt", true, 2)]
    [InlineData("after-ack", true, 3)]
    public async Task LocalMoveSettlesOnceWithoutRepeatingAnInterruptedRename(string cut, bool renamed, int watermark)
    {
        var f = new MoveFixture(true);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var error = await Assert.ThrowsAsync<IpcException>(() => f.Move(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, cut);
        f.CheckLocation(renamed);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var state = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, f.Id, ct);
            Assert.Equal(watermark, state.HighWater);
            f.CheckLocation(renamed);
            if (watermark == 0)
            {
                await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyReceiptAsync(f.Operation, ct));
                return;
            }
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct);
            Assert.Equal(watermark == 1 ? "needsReview" : "completed", receipt.Status);
            Assert.Equal(watermark == 1 ? "interrupted" : "moved", receipt.Reason);
            Assert.Equal(watermark >= 2, receipt.UndoEligible);
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, f.Id, receipt, ct));
            f.CheckLocation(renamed);
        });
        if (watermark > 0) f.Files.CheckHistory(1, watermark >= 2 ? 1 : 0);
        Directory.Delete(f.Files.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("after-history-intent", true)]
    [InlineData("after-history-rename", false)]
    [InlineData("after-history-commit", false)]
    public async Task LocalMoveInterruptedUndoNeverRemovesOrDuplicatesTheOriginal(string cut, bool atTarget)
    {
        var f = new MoveFixture(false);
        var command = HistoryCommand();
        LocalCopyReceipt? moved = null;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            moved = await f.Move(client, epoch, ct);
            var error = await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, moved, command, 0, "undo", ct));
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, cut);
        f.CheckLocation(atTarget);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var history = await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct);
            if (cut == "after-history-commit")
            {
                Assert.Equal("undone", history.State);
                Assert.Equal(history, await ApplyHistory(client, epoch, moved!, command, 0, "undo", ct));
            }
            else
            {
                Assert.Equal("needsReview", history.State);
                await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, moved!, command, 0, "undo", ct));
                if (!atTarget)
                {
                    var next = LocalCopyPilot.ReserveMove(f.Profile, f.Source, f.Target, FileRevision.Read(f.Source));
                    await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, next, epoch, ct));
                }
            }
            f.CheckLocation(atTarget);
        });
        Directory.Delete(f.Files.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("after-acceptance", false)]
    [InlineData("after-move-rename", false)]
    [InlineData("after-history-rename", true)]
    public async Task LocalMoveKeepsInterruptedIdentityReservedEvenAfterAnExternalRename(string cut, bool history)
    {
        var f = new MoveFixture(true);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var error = await Assert.ThrowsAsync<IpcException>(async () =>
            {
                var receipt = await f.Move(client, epoch, ct);
                if (history) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            });
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, cut);

        // Choose a different leaf and parent, so only the volume and file ID
        // still connect this new request to the interrupted transfer.
        var alternate = f.Files.Input("different-name.txt");
        var output = f.Files.Output("different-name.txt");
        File.Move(cut == "after-move-rename" ? f.Target : f.Source, alternate);
        var next = LocalCopyPilot.ReserveMove(f.Profile, alternate, output, FileRevision.Read(alternate));
        await f.RunAsync(async (client, epoch, ct) =>
        {
            Task Block() => Assert.ThrowsAsync<IpcException>(() =>
                LocalCopyPilot.SubmitMoveAsync(client, f.Profile, next, epoch, ct));
            await Block();
            if (history)
                Assert.Equal("needsReview", (await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct)).State);
            else
                Assert.Equal("needsReview", (await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct)).Status);
            await Block();
            Assert.Equal(0, (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, next, ct)).HighWater);
            Assert.Equal("one original", File.ReadAllText(alternate));
            Assert.False(File.Exists(output));
        });
        Directory.Delete(f.Files.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalMoveReservesBothNamesAndClosesCancellationBeforeRename(bool early)
    {
        var f = new MoveFixture(false);
        var other = LocalCopyPilot.ReserveShared(f.Profile, f.Source, f.Target);
        var command = HistoryCommand();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Move(client, epoch, ct);
            var marker = Path.Combine(f.Profile, early ? "acceptance.ready" : "move.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, other, ct));
            var frozen = await client.SetLocalCopyAdmissionAsync(epoch, HistoryCommand(), 0, true, ct);
            Assert.False(frozen.Drained);
            if (early)
                Assert.True(await client.CancelLocalCopyAsync(epoch, f.Operation, command, 1, ct));
            else
                await Assert.ThrowsAsync<IpcException>(() => client.CancelLocalCopyAsync(epoch, f.Operation, command, 1, ct));
            File.Delete(marker);
            var receipt = await pending;
            Assert.Equal(early ? "cancelledBeforeStart" : "moved", receipt.Reason);
            Assert.Equal(!early, receipt.UndoEligible);
            Assert.True((await client.GetLocalCopyAdmissionAsync(ct)).Drained);
            f.CheckLocation(!early);
        }, early ? "hold-after-acceptance" : "hold-before-move-rename");
        Directory.Delete(f.Files.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("occupied")]
    [InlineData("late")]
    [InlineData("hardlink")]
    [InlineData("stream")]
    [InlineData("offline")]
    [InlineData("source")]
    [InlineData("parent")]
    [InlineData("downgrade")]
    public async Task LocalMoveRejectsRacesAliasesAndCopyFallback(string change)
    {
        var f = new MoveFixture(true);
        var sentinel = Path.Combine(f.Files.Root, "other");
        File.WriteAllText(sentinel, "preserve");
        if (change == "offline")
        {
            File.SetAttributes(f.Source, FileAttributes.Offline);
            Assert.True(File.GetAttributes(f.Source).HasFlag(FileAttributes.Offline));
        }
        await f.RunAsync(async (client, epoch, ct) =>
        {
            switch (change)
            {
                case "occupied": File.WriteAllText(f.Target, "occupied"); break;
                case "hardlink": Assert.True(CreateHardLinkW(sentinel + ".link", f.Source, IntPtr.Zero)); break;
                case "stream": File.WriteAllText(f.Source + ":extra", "stream"); break;
                case "offline":
                    // Use a fresh revision. Rejection must come from the live
                    // file attributes rather than a stale preflight stamp.
                    var offline = LocalCopyPilot.ReserveMove(f.Profile, f.Source, f.Target, FileRevision.Read(f.Source));
                    await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, offline, epoch, ct));
                    Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 8, ct)).HighWater);
                    return;
                case "source": File.WriteAllText(f.Source, "new owner"); break;
                case "parent":
                    var parent = Path.GetDirectoryName(f.Target)!;
                    Directory.Move(parent, parent + "-old");
                    Directory.CreateDirectory(parent);
                    break;
                case "downgrade":
                    using (var db = new LocalDatabase(f.Ticket, ct)) db.Execute("PRAGMA user_version=5");
                    await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, f.Id, ct));
                    await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(f.Operation, f.Source, f.Target, ct));
                    await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync(epoch, f.Operation, f.Source, f.Target, f.Revision, ct));
                    return;
            }

            if (change is "occupied" or "late")
            {
                var task = f.Move(client, epoch, ct);
                if (change == "late")
                {
                    var marker = Path.Combine(f.Profile, "move.ready");
                    while (!File.Exists(marker) && !task.IsCompleted) await Task.Delay(10, ct);
                    Assert.False(task.IsCompleted);
                    using (var file = File.Open(f.Target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        file.Write("occupied"u8);
                    File.Delete(marker);
                }
                var result = await task;
                Assert.False(result.UndoEligible);
                Assert.Equal("occupied", File.ReadAllText(f.Target));
                Assert.True(result.Status == "needsReview" || result is { Status: "failed", Reason: "destinationExists" });
                File.Delete(f.Target);
                Assert.Equal(result, await f.Move(client, epoch, ct));
            }
            else
            {
                await Assert.ThrowsAsync<IpcException>(() => f.Move(client, epoch, ct));
                Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 8, ct)).HighWater);
            }
        }, change == "late" ? "hold-before-move-rename" : null);
        if (change == "offline") File.SetAttributes(f.Source, FileAttributes.Normal);
        Assert.Equal(change == "source" ? "new owner" : "one original", File.ReadAllText(f.Source));
        Assert.False(File.Exists(f.Target));
        Assert.Equal("preserve", File.ReadAllText(sentinel));
        Directory.Delete(f.Files.Root, true);
    }
}
