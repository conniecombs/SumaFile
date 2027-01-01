using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private const string HoldReceipt = "hold-before-receipt";

    // The worker has already renamed its last file. A damaged record must
    // never turn that into an automatic retry or an actionable Undo.
    private static async Task<LocalCopyReceipt> DamageBeforeReceiptAsync(ProfileFixture files, Guid id,
        Task<LocalCopyReceipt> pending, string damage, CancellationToken ct)
    {
        var ticket = new TransferQueueStore(files.Profile).TicketPrefix(id) + ".queue";
        await ChangeBeforePublicationAsync(pending, files.Profile, "receipt.ready", ticket, damage, ct);
        return await pending;
    }

    private static async Task CheckUncertainReplayAsync(ProfileFixture files, Guid id, LocalCopyReceipt expected,
        bool shared = true)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Assert.Equal(0, await WithServiceAsync(files.Profile, id, null, async client =>
        {
            Assert.Equal(expected, await LocalCopyPilot.GetReceiptAsync(client, files.Profile, id, ct));
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, files.Profile, id, ct);
            Assert.Equal(expected, snapshot.Receipt);
            Assert.True(snapshot.Acknowledged);
            Assert.Equal(1, snapshot.ReceiptCount);
        }, ct, shared));
        Assert.Equal("needsReview", expected.Status);
        Assert.Equal("ownershipUncertain", expected.Reason);
        Assert.Null(expected.Revision);
        Assert.False(expected.UndoEligible);
        files.CheckHistory(1, 0);
    }

    [LocalCopyServiceTheory]
    [InlineData(true, "DELETE FROM copy_stage")]
    [InlineData(true, "UPDATE copy_stage SET file_id='1.2'")]
    [InlineData(false, "UPDATE copy_stage SET path=path||'.changed'")]
    public async Task LocalPublicationChecksStageAtReceiptCommit(bool shared, string damage)
    {
        var files = new ProfileFixture(shared);
        try
        {
            const string name = "delivered.txt";
            File.WriteAllText(files.Input(name), "copy me once");
            var id = shared ? files.Reserve(name) :
                LocalCopyPilot.Reserve(files.Profile, files.Input(name), files.Output(name));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            LocalCopyReceipt result = null!;
            Assert.Equal(1, await WithServiceAsync(files.Profile, id, HoldReceipt, async client =>
            {
                result = await DamageBeforeReceiptAsync(files, id,
                    LocalCopyPilot.SubmitAsync(client, files.Profile, id, ct), damage, ct);
            }, ct, shared));
            var published = FileRevision.Read(files.Output(name));
            await CheckUncertainReplayAsync(files, id, result, shared);
            Assert.Equal(published, FileRevision.Read(files.Output(name)));
            Assert.Equal("copy me once", File.ReadAllText(files.Input(name)));
            Assert.Equal("copy me once", File.ReadAllText(files.Output(name)));
        }
        finally { Directory.Delete(files.Root, recursive: true); }
    }

    [LocalCopyServiceTheory]
    [InlineData("DELETE FROM copy_stage")]
    [InlineData("DELETE FROM replacement_steps WHERE phase='prepared'")]
    [InlineData("UPDATE replacement_steps SET checksum='wrong' WHERE phase='published'")]
    public async Task LocalPublicationChecksReplacementAtReceiptCommit(string damage)
    {
        using var f = new ReplaceFixture(nested: true);
        LocalCopyReceipt result = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            result = await DamageBeforeReceiptAsync(f.Files, f.Id, f.Submit(client, epoch, ct), damage, ct);
        }, promotions: 1, cut: HoldReceipt);
        var before = f.Snapshot();
        await CheckUncertainReplayAsync(f.Files, f.Id, result);
        Assert.Equal(before, f.Snapshot());
        f.CheckFiles(f.Original, f.Target);
    }

    [LocalCopyServiceTheory]
    [InlineData("UPDATE copy_stage SET intent_digest='another'")]
    [InlineData("DELETE FROM replacement_steps WHERE phase='parked'")]
    [InlineData("UPDATE replacement_steps SET checksum='wrong' WHERE phase='published'")]
    public async Task LocalPublicationChecksRetiredSourceAtReceiptCommit(string damage)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        LocalCopyReceipt result = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            result = await DamageBeforeReceiptAsync(f.Files, f.Id, f.Move(client, epoch, ct), damage, ct);
        }, promotions: 1, cut: HoldReceipt);
        var before = f.Snapshot();
        await CheckUncertainReplayAsync(f.Files, f.Id, result);
        Assert.Equal(before, f.Snapshot());
        f.CheckFiles(sourceVisible: false, copyParked: false);
    }
}
