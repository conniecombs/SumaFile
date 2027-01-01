using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData("after-acceptance")]
    [InlineData("before-promotion")]
    [InlineData("after-promotion")]
    public async Task LocalMoveRejectsRenamedEvidenceOfAnInterruptedCopy(string cut)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var f = new ProfileFixture();
        const string name = "held.txt";
        var copy = f.Reserve(name);
        var source = f.Input(name);
        var destination = f.Output(name);
        var original = FileRevision.Read(source);
        var contents = Hash(source);
        var published = await WithServiceAsync(f.Profile, copy, cut, async client =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, copy, name, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true);
        Assert.Equal(cut == "after-promotion" ? 1 : 0, published);

        // Change the leaf so a path claim alone cannot protect the original
        // source, the verified stage or the already published object.
        var evidence = source;
        if (cut != "after-acceptance")
        {
            var ticket = new TransferQueueStore(f.Profile).TicketPrefix(copy) + ".queue";
            using var db = new LocalDatabase(ticket, ct, readOnly: true);
            using var stage = db.Prepare("SELECT path,file_id FROM copy_stage JOIN copy_attempt USING(intent_digest)");
            Assert.True(stage.Read());
            evidence = cut == "before-promotion" ? stage.Text(0) : destination;
            Assert.StartsWith(stage.Text(1) + ".", FileRevision.Read(evidence));
            Assert.False(stage.Read());
        }
        var alternate = f.Input("renamed.txt");
        var output = f.Output("renamed.txt");
        File.Move(evidence, alternate);
        var revision = FileRevision.Read(alternate);
        var move = LocalCopyPilot.ReserveMove(f.Profile, alternate, output, revision);
        Assert.Equal(0, await WithServiceAsync(f.Profile, copy, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            async Task RejectMoveAsync(long highWater)
            {
                var error = await Assert.ThrowsAsync<IpcException>(() =>
                    LocalCopyPilot.SubmitMoveAsync(client, f.Profile, move, epoch, ct));
                Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
                var proposal = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, move, ct);
                Assert.Equal("proposed", proposal.State);
                Assert.Equal(0, proposal.HighWater);
                var page = await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct);
                Assert.Equal(highWater, page.HighWater);
                Assert.All(page.Entries, entry => Assert.Equal(copy.ToString("N"), entry.OperationId));
                Assert.Equal(revision, FileRevision.Read(alternate));
                Assert.Equal(contents, Hash(alternate));
                Assert.False(File.Exists(evidence) || File.Exists(destination) || File.Exists(output));
                if (cut != "after-acceptance")
                {
                    Assert.Equal(original, FileRevision.Read(source));
                    Assert.Equal(contents, Hash(source));
                }
            }

            await RejectMoveAsync(1);
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, copy, ct);
            Assert.Equal("needsReview", receipt.Status);
            Assert.Equal("interrupted", receipt.Reason);
            Assert.False(receipt.UndoEligible);
            await RejectMoveAsync(3);
            f.CheckHistory(1, 0);
        }, ct, shared: true));
        Directory.Delete(f.Root, recursive: true);
    }
}
