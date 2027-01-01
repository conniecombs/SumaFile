using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<LocalCopyReceipt> PreserveInterruptionAsync(ManagedSetup setup,
        Func<ProfileFixture, Task>? beforeLaunch = null, bool publish = false)
    {
        await setup.StartAsync(hold: true, beforeLaunch: beforeLaunch);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var receipt = await InterruptManagedCopyAsync(setup, publish);
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var client = session.Client;
            Assert.Equal(beforeLaunch is null ? 3 : 6, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            var id = setup.Held.ToString("N");
            Assert.Equal([id], await client.GetLocalCopyReviewsAsync(session.Epoch, ct));
            Assert.True(await client.PreserveLocalCopyReviewAsync(session.Epoch, id, HistoryCommand(),
                receipt.ReceiptId, receipt.IntentDigest, 0, ct));
            Assert.Empty(await client.GetLocalCopyReviewsAsync(session.Epoch, ct));
        }
        return receipt;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPreservationKeepsCompactedResultsAfterRollback(bool undo)
    {
        using var setup = new ManagedSetup();
        var ct = setup.Ct;
        var id = Guid.Empty;
        var interrupted = await PreserveInterruptionAsync(setup, async files =>
        {
            id = files.Reserve("older.txt");
            await WithServiceAsync(files.Profile, id, null, async client =>
            {
                await OpenManagedAdmission(client, ct);
                await LocalCopyPilot.SubmitAsync(client, files.Profile, id, ct);
            }, ct, shared: true);
            await WithServiceAsync(files.Profile, id, null, async client =>
            {
                TerminalBody(files, id, 3, 1, true);
                var state = await client.GetLocalCopyAdmissionAsync(ct);
                var frozen = await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, true, ct);
                Assert.True(frozen.Drained);
            }, ct, shared: true, compact: true);
        });
        var f = Assert.Single(setup.Profiles);
        var body = TerminalBody(f, id, 7, 1, true);
        LocalCopyReceipt published;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            published = await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, id, ct);
            if (undo) await ApplyHistory(session.Client, session.Epoch, published, HistoryCommand(), 0, "undo", ct);
        }
        await InterruptAsync(setup, setup.Request(), "Committed");
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        var version = undo ? 8 : 7;
        Assert.Equal(version, Assert.Single(state.Evidence).CatalogVersion);
        Assert.Equal(body, TerminalBody(f, id, version, 1, true));
        TerminalBody(f, setup.Held, version, 1, false);
        await setup.LaunchAsync(f);
        await using var reopened = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        Assert.Empty(await reopened.Client.GetLocalCopyReviewsAsync(reopened.Epoch, ct));
        Assert.Equal(interrupted, await LocalCopyPilot.GetReceiptAsync(reopened.Client, f.Profile, setup.Held, ct));
        Assert.Equal(published, await LocalCopyPilot.GetReceiptAsync(reopened.Client, f.Profile, id, ct));
        var history = await reopened.Client.GetLocalCopyHistoryAsync(reopened.Epoch, published.OperationId, ct);
        Assert.Equal(undo ? "undone" : "copied", history.State);
        f.CheckHistory(2, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPreservedCopyKeepsBothFilesAndTheReviewThroughTrial(bool withHistory)
    {
        using var setup = new ManagedSetup();
        var receipt = await PreserveInterruptionAsync(setup);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var source = FileRevision.Read(receipt.Source);
        var destination = FileRevision.Read(receipt.Destination);
        if (withHistory)
        {
            await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
            var other = await LocalCopyPilot.SubmitAsync(session.Client, f.Profile, f.Reserve("other.txt"), ct);
            var undone = await session.Client.ApplyLocalCopyHistoryAsync(session.Epoch, other.OperationId,
                HistoryCommand(), 0, "undo", other.ReceiptId, other.IntentDigest, ct);
            Assert.Equal("undone", undone.State);
        }
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        var evidence = Assert.Single(result.Evidence);
        Assert.Equal(withHistory ? 6 : 5, evidence.CatalogVersion);
        Assert.Equal(64, evidence.StartupProof?.Length);
        Assert.Equal(source, FileRevision.Read(receipt.Source));
        Assert.Equal(destination, FileRevision.Read(receipt.Destination));
        f.CheckHistory(withHistory ? 2 : 1, withHistory ? 1 : 0);
    }

    [Fact]
    public async Task ManagedTransactionPreservationRespectsTheEnrolledReaderBeforeWriting()
    {
        using var setup = new ManagedSetup { MissingReader = (1, TrialReader.ReviewLedger) };
        await setup.StartAsync(hold: true);
        Assert.Equal(PilotSelection.FolderCreation, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var receipt = await InterruptManagedCopyAsync(setup);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var error = await Assert.ThrowsAsync<IpcException>(() => session.Client.PreserveLocalCopyReviewAsync(
            session.Epoch, receipt.OperationId, HistoryCommand(), receipt.ReceiptId, receipt.IntentDigest, 0, ct));
        Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
        Assert.Equal([receipt.OperationId], await session.Client.GetLocalCopyReviewsAsync(session.Epoch, ct));
        using var db = new LocalDatabase(Path.Combine(f.Profile, "transfer-queue", "copy-index.db"), readOnly: true);
        Assert.Equal(1, db.Scalar("PRAGMA user_version"));
        Assert.Equal(0, db.Scalar("SELECT count(*) FROM sqlite_master WHERE name='reviews'"));
    }

    [Fact]
    public async Task ManagedTransactionPreservationRequiresCandidateAndRollbackReaders()
    {
        using var setup = new ManagedSetup { MissingReader = (2, TrialReader.ReviewLedger) };
        var receipt = await PreserveInterruptionAsync(setup);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(result.Phase == PilotPhase.RolledBack, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        var evidence = Assert.Single(result.Evidence);
        Assert.Null(evidence.TrialProof);
        Assert.Equal(64, evidence.RollbackProof?.Length);
        var f = Assert.Single(setup.Profiles);
        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        Assert.Empty(await session.Client.GetLocalCopyReviewsAsync(session.Epoch, setup.Ct));
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, setup.Held, setup.Ct));
        f.CheckHistory(1, 0);
    }

    [Fact]
    public async Task ManagedTransactionPreservationDefersWithUnclassifiedStage()
    {
        using var setup = new ManagedSetup();
        var receipt = await PreserveInterruptionAsync(setup);
        var source = FileRevision.Read(receipt.Source);
        var destination = FileRevision.Read(receipt.Destination);
        var path = Path.Combine(Assert.Single(setup.Profiles).Profile, "transfer-queue", receipt.OperationId + ".queue");
        using (var ticket = new LocalDatabase(path, setup.Ct))
            ticket.Execute("INSERT INTO copy_stage VALUES('foreign','foreign','foreign')");
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(result.Phase == PilotPhase.Deferred, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(source, FileRevision.Read(receipt.Source));
        Assert.Equal(destination, FileRevision.Read(receipt.Destination));
        using var db = new LocalDatabase(path, readOnly: true);
        Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_stage"));
    }

    [Theory]
    [InlineData("stamp")]
    [InlineData("reservation")]
    [InlineData("attempt")]
    [InlineData("staged")]
    public async Task ManagedTransactionPreservationRejectsChangedEvidenceAfterCommit(string change)
    {
        using var setup = new ManagedSetup();
        var receipt = await PreserveInterruptionAsync(setup);
        var source = FileRevision.Read(receipt.Source);
        var destination = FileRevision.Read(receipt.Destination);
        var f = Assert.Single(setup.Profiles);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var name = change is "stamp" or "reservation" ? "copy-index.db" : receipt.OperationId + ".queue";
        using (var db = new LocalDatabase(Path.Combine(f.Profile, "transfer-queue", name), setup.Ct))
            db.Execute(change switch
            {
                "stamp" => "UPDATE reviews SET checksum='changed'",
                "reservation" => "DELETE FROM pending",
                "attempt" => "UPDATE copy_attempt SET acknowledged=0",
                _ => "INSERT INTO copy_stage VALUES('foreign','foreign','foreign')",
            });
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, state.Phase);
        Assert.False(state.AllowsLaunch);
        Assert.Equal(source, FileRevision.Read(receipt.Source));
        Assert.Equal(destination, FileRevision.Read(receipt.Destination));
        f.CheckHistory(1, 0);
    }
}
