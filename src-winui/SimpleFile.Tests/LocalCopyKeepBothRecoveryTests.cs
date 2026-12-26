using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<Guid> InterruptKeepBothAsync(ProfileFixture f, string cut, CancellationToken ct)
    {
        var source = f.Input("photo.jpg");
        var original = f.Output("photo.jpg");
        var alternate = f.Output("photo (2).jpg");
        File.WriteAllText(source, "new photo");
        var id = LocalCopyPilot.ReserveKeepBoth(f.Profile, source, alternate, FileRevision.Read(source), FileRevision.Read(original));
        var promotions = await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true);
        Assert.Equal(cut == "before-promotion" ? 0 : 1, promotions);
        return id;
    }

    [LocalCopyServiceTheory]
    [InlineData("before-promotion", "original")]
    [InlineData("after-promotion", "original")]
    [InlineData("before-promotion", "source")]
    [InlineData("before-promotion", "stage")]
    [InlineData("after-promotion", "published")]
    public async Task ExplorerKeepBothRecoveryProtectsRenamedEvidenceAcrossRestartAndAcknowledgement(string cut, string evidence)
    {
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var original = f.Output("photo.jpg");
        var alternate = f.Output("photo (2).jpg");
        File.WriteAllText(original, "earlier photo");
        var copy = await InterruptKeepBothAsync(f, cut, ct);
        // Choose an unrelated name so the catalog's reserved leaf cannot
        // mask a missing identity check in the pending ticket.
        var from = evidence switch
        {
            "source" => f.Input("photo.jpg"),
            "original" => original,
            "stage" => Assert.Single(Directory.GetFiles(f.Output(""), "*.sumafile-partial")),
            _ => alternate,
        };
        var renamed = f.Input("renamed.jpg");
        var target = f.Output("renamed.jpg");
        File.Move(from, renamed);
        var revision = FileRevision.Read(renamed);
        var move = LocalCopyPilot.ReserveMove(f.Profile, renamed, target, revision);
        foreach (var acknowledged in new[] { false, true })
        {
            Assert.Equal(0, await WithServiceAsync(f.Profile, copy, null, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                var blocked = await Assert.ThrowsAsync<IpcException>(() =>
                    LocalCopyPilot.SubmitMoveAsync(client, f.Profile, move, epoch, ct));
                Assert.NotEqual(IpcErrorKind.Transport, blocked.Kind);
                Assert.Equal("proposed", (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, move, ct)).State);
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, copy, ct);
                Assert.Equal(acknowledged, snapshot.Acknowledged);
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, copy, ct);
                Assert.Equal("needsReview", receipt.Status);
                Assert.Equal("interrupted", receipt.Reason);
                Assert.Equal(alternate, receipt.Destination);
                Assert.False(receipt.UndoEligible);
                Assert.Equal(3, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 64, ct)).HighWater);

                // A verified pending stage protects only these identities.
                if (acknowledged)
                {
                    var other = f.Input("other.jpg");
                    File.WriteAllText(other, "independent");
                    var independent = LocalCopyPilot.ReserveMove(f.Profile, other, f.Output("other.jpg"), FileRevision.Read(other));
                    Assert.Equal("moved", (await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, independent, epoch, ct)).Reason);
                }
            }, ct, shared: true));
            Assert.Equal(revision, FileRevision.Read(renamed));
            Assert.Equal(evidence == "original" ? "earlier photo" : "new photo", File.ReadAllText(renamed));
            Assert.False(File.Exists(from) || File.Exists(target));
        }
        f.CheckHistory(2, 1);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplorerKeepBothRecoveryBlocksUndoOfAnEarlierPublication(bool originalWasMove)
    {
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Directory.CreateDirectory(f.Input("earlier"));
        var source = f.Input(@"earlier\photo.jpg");
        var target = f.Output("photo.jpg");
        File.WriteAllText(source, "earlier photo");
        var earlier = originalWasMove ? LocalCopyPilot.ReserveMove(f.Profile, source, target, FileRevision.Read(source))
            : LocalCopyPilot.ReserveShared(f.Profile, source, target);
        Assert.Equal(originalWasMove ? 0 : 1, await WithServiceAsync(f.Profile, earlier, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var published = originalWasMove ? await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, earlier, epoch, ct)
                : await LocalCopyPilot.SubmitAsync(client, f.Profile, earlier, ct);
            Assert.True(published.UndoEligible);
        }, ct, shared: true));
        var revision = FileRevision.Read(target);
        var copy = await InterruptKeepBothAsync(f, "before-promotion", ct);
        Assert.Equal(0, await WithServiceAsync(f.Profile, copy, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var published = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, earlier, ct);
            var history = await client.GetLocalCopyHistoryAsync(epoch, published.OperationId, ct);
            foreach (var settle in new[] { false, true })
            {
                if (settle) Assert.Equal("needsReview", (await LocalCopyPilot.GetReceiptAsync(client, f.Profile, copy, ct)).Status);
                var blocked = await Assert.ThrowsAsync<IpcException>(() =>
                    ApplyHistory(client, epoch, published, HistoryCommand(), 0, "undo", ct));
                Assert.NotEqual(IpcErrorKind.Transport, blocked.Kind);
                Assert.Equal(history, await client.GetLocalCopyHistoryAsync(epoch, published.OperationId, ct));
                Assert.Equal(revision, FileRevision.Read(target));
                Assert.Equal("earlier photo", File.ReadAllText(target));
                Assert.False(File.Exists(originalWasMove ? source : Path.Combine(f.Profile, $"undo-{earlier:N}.kept")));
            }
        }, ct, shared: true));
        f.CheckHistory(2, 1);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplorerKeepBothRecoveryReplaysOnlyTheCommittedAlternate(bool compact)
    {
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var original = f.Output("photo.jpg");
        var alternate = f.Output("photo (2).jpg");
        File.WriteAllText(original, "earlier photo");
        var id = await InterruptKeepBothAsync(f, "after-receipt", ct);
        var publication = FileRevision.Read(alternate);
        // The earlier file is no longer a dependency after settlement.
        File.WriteAllText(original, "later owner");
        var untouched = FileRevision.Read(original);
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("published", receipt.Reason);
            Assert.Equal(alternate, receipt.Destination);
            Assert.Equal(publication, receipt.Revision);
            Assert.Equal(publication, FileRevision.Read(alternate));
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct));
        }, ct, shared: true));
        // Only receipts without history actions can be compacted. Start
        // history after the optional compaction, then reopen it for Redo.
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            if (compact) TerminalBody(f, id, 3, 1, true);
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
            Assert.False(File.Exists(alternate));
        }, ct, shared: true, compact: compact));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            if (compact) TerminalBody(f, id, 4, 1, true);
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            Assert.Equal(publication, receipt.Revision);
            Assert.False(File.Exists(alternate));
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("restored", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct)).State);
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        }, ct, shared: true));
        Assert.Equal(untouched, FileRevision.Read(original));
        Assert.Equal("later owner", File.ReadAllText(original));
        Assert.Equal("new photo", File.ReadAllText(alternate));
        f.CheckHistory(1, 1);
        Directory.Delete(f.Root, recursive: true);
    }
}
