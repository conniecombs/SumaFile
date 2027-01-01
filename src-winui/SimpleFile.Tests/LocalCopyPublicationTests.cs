using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // The fixture closes its SQLite transaction before signalling. Use an
    // independent connection to simulate damage while the worker is parked.
    private static async Task ChangeBeforePublicationAsync(Task pending, string profile, string marker,
        string database, string sql, CancellationToken ct)
    {
        var path = Path.Combine(profile, marker);
        while (!File.Exists(path) && !pending.IsCompleted) await Task.Delay(10, ct);
        Assert.False(pending.IsCompleted);
        try
        {
            Assert.True(File.Exists(database), "Expected the existing transfer database");
            using var db = new LocalDatabase(database, ct);
            db.Execute(sql);
            Assert.Equal(1, db.Scalar("SELECT changes()"));
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckLostAcceptanceAsync(NamedPipeJsonClient client, Task<LocalCopyReceipt> pending,
        string profile, Guid id, string marker, bool catalog, CancellationToken ct)
    {
        var database = catalog ? Path.Combine(profile, "transfer-queue", "copy-index.db")
            : new TransferQueueStore(profile).TicketPrefix(id) + ".queue";
        var table = catalog ? "changes" : "copy_attempt";
        await ChangeBeforePublicationAsync(pending, profile, marker, database,
            $"UPDATE {table} SET checksum='!'||checksum", ct);
        var error = await Assert.ThrowsAsync<IpcException>(() => pending);
        Assert.NotEqual(IpcErrorKind.Transport, error.Kind);

        // Restore only this fixture's single acceptance. With the worker
        // gone, recovery may settle it but must never rerun the operation.
        using (var db = new LocalDatabase(database, ct))
            db.Execute($"UPDATE {table} SET checksum=substr(checksum,2)");
        var receipt = await client.GetLocalCopyReceiptAsync(id.ToString("N"), ct);
        Assert.Equal("needsReview", receipt.Status);
        Assert.Equal("interrupted", receipt.Reason);
        Assert.False(receipt.UndoEligible);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalPublicationRechecksAcceptanceBeforeRename(bool catalog)
    {
        var f = new MoveFixture(nested: true);
        try
        {
            await f.RunAsync((client, epoch, ct) => CheckLostAcceptanceAsync(client, f.Move(client, epoch, ct),
                f.Profile, f.Id, "move.ready", catalog, ct), "hold-before-move-rename");
            f.CheckLocation(atTarget: false);
            Assert.Equal(f.Revision, FileRevision.Read(f.Source));
        }
        finally { Directory.Delete(f.Files.Root, recursive: true); }
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalPublicationRechecksAcceptanceBeforeFolderCreation(bool catalog)
    {
        using var f = new FolderCreation(nested: true);
        await f.RunAsync((client, epoch, ct) => CheckLostAcceptanceAsync(client, f.Submit(client, epoch, ct),
            f.Profile, f.Id, "folder.ready", catalog, ct), "hold-before-folder-create");
        Assert.False(Directory.Exists(f.Target));
        Assert.Equal(f.Revision, FileRevision.Read(f.Source));
    }

    [LocalCopyServiceTheory]
    [InlineData(true, "DELETE FROM copy_stage")]
    [InlineData(true, "UPDATE copy_stage SET file_id='1.2'")]
    [InlineData(true, "UPDATE copy_stage SET path=path||'.other.sumafile-partial'")]
    [InlineData(false, "UPDATE copy_stage SET intent_digest='another'")]
    public async Task LocalPublicationRechecksTheCommittedStageAfterAWait(bool shared, string damage)
    {
        var f = new ProfileFixture(shared);
        try
        {
            const string name = "stage.bin";
            File.WriteAllText(f.Input(name), "only this input");
            var id = shared ? f.Reserve(name) : LocalCopyPilot.Reserve(f.Profile, f.Input(name), f.Output(name));
            var ticket = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            LocalCopyReceipt result = null!;
            var promotions = await WithServiceAsync(f.Profile, id, "hold-before-promotion", async client =>
            {
                var pending = LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
                await ChangeBeforePublicationAsync(pending, f.Profile, "promotion.ready", ticket, damage, ct);
                result = await pending;
            }, ct, shared);
            Assert.Equal("needsReview", result.Status);
            Assert.False(result.UndoEligible);
            Assert.Equal(0, promotions);
            var partial = Assert.Single(Directory.EnumerateFiles(f.Output(""), "*.sumafile-partial"));
            Assert.Equal("only this input", File.ReadAllText(partial));
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
                Assert.Equal(result, receipt);
                Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            }, ct, shared));
            Assert.False(File.Exists(f.Output(name)));
            Assert.Equal("only this input", File.ReadAllText(f.Input(name)));
            Assert.Equal("only this input", File.ReadAllText(partial));
            f.CheckHistory(1, 0);
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [LocalCopyServiceTheory]
    [InlineData("UPDATE copy_stage SET file_id='1.2'")]
    [InlineData("DELETE FROM copy_stage")]
    public async Task LocalPublicationKeepsTheSourceWhenMoveEvidenceChanges(string damage)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        LocalCopyReceipt result = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Move(client, epoch, ct);
            await ChangeBeforePublicationAsync(pending, f.Profile, "retirement.ready", f.Ticket, damage, ct);
            result = await pending;
            Assert.Equal(result, await f.Move(client, epoch, ct));
        }, promotions: 1, cut: "hold-before-source-retirement");
        Assert.Equal("needsReview", result.Status);
        Assert.False(result.UndoEligible);
        Assert.Equal(f.Original, FileRevision.Read(f.Source));
        Assert.Equal(Hash(f.Source), Hash(f.Target));
        Assert.False(File.Exists(f.Retained) || File.Exists(f.Parked));
    }

    [LocalCopyServiceTheory]
    [InlineData("DELETE FROM copy_stage")]
    [InlineData("DELETE FROM replacement_steps WHERE phase='prepared'")]
    [InlineData("UPDATE replacement_steps SET checksum='wrong' WHERE phase='parked'")]
    public async Task LocalPublicationPreservesBothObjectsIfTheExchangeJournalChanges(string damage)
    {
        using var f = new ReplaceFixture(nested: true);
        LocalCopyReceipt result = null!;
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(f.Id) + ".queue";
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Submit(client, epoch, ct);
            await ChangeBeforePublicationAsync(pending, f.Profile, "replace.ready", ticket, damage, ct);
            result = await pending;
            Assert.Equal(result, await f.Submit(client, epoch, ct));
        }, promotions: 1, cut: "hold-after-replace-park");
        Assert.Equal("needsReview", result.Status);
        Assert.False(result.UndoEligible);
        f.CheckFiles(f.Original, f.Ready);
    }
}
