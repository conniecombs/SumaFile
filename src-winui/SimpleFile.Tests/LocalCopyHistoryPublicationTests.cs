using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private const string HoldHistory = "hold-after-history-intent";
    private const string HoldParkedHistory = "hold-after-history-park";

    // Use a second connection once the command is committed. Restore just the
    // damaged checksum after the worker returns so its original pending row
    // can be read and checked for refusal of the same command.
    private static async Task InterruptHistoryAsync(NamedPipeJsonClient client, string epoch, CancellationToken ct,
        string profile, LocalCopyReceipt receipt, bool redo, string damage)
    {
        var command = HistoryCommand();
        var index = Path.Combine(profile, "transfer-queue", "copy-index.db");
        var ticket = new TransferQueueStore(profile).TicketPrefix(Guid.ParseExact(receipt.OperationId, "N")) + ".queue";
        var (database, table, where) = damage switch
        {
            "receipt" => (ticket, "copy_attempt", "sequence=2"),
            "exchange" => (ticket, "replacement_steps", $"phase='published' AND version={(redo ? 2 : 1)}"),
            "catalog" => (index, "changes", "phase=2"),
            "action" => (index, "history_actions", "revision IS NULL"),
            "prior" => (index, "history_actions", "version=1"),
            "head" => (index, "history_heads", "pending=1"),
            _ => throw new ArgumentException(nameof(damage)),
        };
        Task<LocalCopyHistory> Apply() => ApplyHistory(client, epoch, receipt, command,
            redo ? 1 : 0, redo ? "redo" : "undo", ct);

        var pending = Apply();
        await ChangeBeforePublicationAsync(pending, profile, "history.ready", database,
            $"UPDATE {table} SET checksum='!'||checksum WHERE {where}", ct);
        var failure = await Record.ExceptionAsync(() => pending);
        using (var db = new LocalDatabase(database, ct))
        {
            db.Execute($"UPDATE {table} SET checksum=substr(checksum,2) WHERE {where} AND substr(checksum,1,1)='!'");
            Assert.Equal(1, db.Scalar("SELECT changes()"));
        }
        Assert.NotEqual(IpcErrorKind.Transport, Assert.IsType<IpcException>(failure).Kind);
        var state = await client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct);
        Assert.Equal("needsReview", state.State);
        Assert.Equal(command, state.CommandId);
        Assert.Equal(redo ? 2 : 1, state.Version);
        Assert.NotEqual(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(Apply)).Kind);
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "action")]
    [InlineData(true, "prior")]
    public async Task LocalPublicationProtectsCopyHistoryBeforeRename(bool redo, string damage)
    {
        var f = new ProfileFixture();
        try
        {
            const string name = "history.bin";
            var id = f.Reserve(name);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            LocalCopyReceipt receipt = null!;
            Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            }, ct, shared: true));
            var parked = Path.Combine(f.Profile, $"undo-{id:N}.kept");
            var before = FileRevision.Read(redo ? parked : f.Output(name));
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, HoldHistory, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await InterruptHistoryAsync(client, epoch, ct, f.Profile, receipt, redo, damage);
            }, ct, shared: true));
            Assert.Equal(before, FileRevision.Read(redo ? parked : f.Output(name)));
            Assert.False(File.Exists(redo ? f.Output(name) : parked));
            Assert.Equal(Hash(f.Input(name)), Hash(redo ? parked : f.Output(name)));
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "action")]
    [InlineData(false, "receipt")]
    [InlineData(true, "catalog")]
    [InlineData(true, "head")]
    public async Task LocalPublicationProtectsMoveHistoryBeforeRename(bool redo, string damage)
    {
        var f = new MoveFixture(nested: true);
        try
        {
            LocalCopyReceipt receipt = null!;
            await f.RunAsync(async (client, epoch, ct) =>
            {
                receipt = await f.Move(client, epoch, ct);
                if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            });
            var before = FileRevision.Read(redo ? f.Source : f.Target);
            await f.RunAsync((client, epoch, ct) =>
                InterruptHistoryAsync(client, epoch, ct, f.Profile, receipt, redo, damage), HoldHistory);
            f.CheckLocation(atTarget: !redo);
            Assert.Equal(before, FileRevision.Read(redo ? f.Source : f.Target));
        }
        finally { Directory.Delete(f.Files.Root, recursive: true); }
    }

    [LocalCopyServiceTheory]
    [InlineData(false, false, "head")]
    [InlineData(true, false, "prior")]
    [InlineData(false, true, "receipt")]
    [InlineData(true, true, "action")]
    public async Task LocalPublicationProtectsReplacementHistoryAtBothRenames(bool redo, bool parked, string damage)
    {
        using var f = new ReplaceFixture(nested: true);
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            receipt = await f.Submit(client, epoch, ct);
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
        }, promotions: 1);
        var before = f.Snapshot();
        await f.RunAsync((client, epoch, ct) =>
            InterruptHistoryAsync(client, epoch, ct, f.Profile, receipt, redo, damage),
            cut: parked ? HoldParkedHistory : HoldHistory);
        if (parked) f.CheckFiles(f.Original, f.Undo, receipt.Revision);
        else Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "catalog")]
    [InlineData(true, "receipt")]
    [InlineData(false, "exchange")]
    [InlineData(true, "exchange")]
    public async Task LocalPublicationLeavesHistoryPendingIfEvidenceChangesAfterRename(bool redo, string damage)
    {
        using var f = new ReplaceFixture(nested: true);
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            receipt = await f.Submit(client, epoch, ct);
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
        }, promotions: 1);
        await f.RunAsync((client, epoch, ct) =>
            InterruptHistoryAsync(client, epoch, ct, f.Profile, receipt, redo, damage),
            cut: "hold-before-history-outcome");
        // Both renames already ran. A missing outcome cannot authorize another.
        f.CheckFiles(redo ? f.Original : f.Target, redo ? f.Target : f.Undo, receipt.Revision);
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "catalog")]
    [InlineData(true, "head")]
    public async Task LocalPublicationProtectsVerifiedMoveHistoryBeforeRestore(bool redo, string damage)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var receipt = await f.PublishAsync(undo: redo);
        await f.RunAsync((client, epoch, ct) =>
            InterruptHistoryAsync(client, epoch, ct, f.Profile, receipt, redo, damage), cut: HoldParkedHistory);
        f.CheckFiles(sourceVisible: false, copyParked: true, receipt.Revision);
    }
}
