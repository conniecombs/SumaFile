using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<(ManagedConflict Pair, Guid Id, LocalCopyReceipt Receipt)> PublishReplacementAsync(
        ManagedSetup setup, int historyVersion = 0, int minimumTicket = 9)
    {
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        Assert.True(PilotInstallation.SupportsReplacement(f.Profile));
        var pair = new ManagedConflict(f, nested: true);
        var id = pair.ReserveReplacement();
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var client = session.Client;
        var epoch = await OpenManagedAdmission(client, ct);
        var receipt = await LocalCopyPilot.SubmitReplaceAsync(client, f.Profile, id, epoch, ct);
        pair.CheckReplacement(receipt, undone: false);
        for (var i = 0; i < historyVersion; i++)
        {
            var undo = i % 2 == 0;
            await ApplyHistory(client, epoch, receipt, HistoryCommand(), i, undo ? "undo" : "redo", ct);
            pair.CheckReplacement(receipt, undone: undo);
        }

        // Exercise older tickets in the same catalog, with an independent retained file.
        if (minimumTicket <= 8)
        {
            var other = new ManagedConflict(f);
            var copy = await LocalCopyPilot.SubmitAsync(client, f.Profile, other.Reserve(), ct);
            await ApplyHistory(client, epoch, copy, HistoryCommand(), 0, "undo", ct);
        }
        if (minimumTicket <= 7) await new EnrolledMove(f).Submit(client, epoch, ct);
        if (minimumTicket <= 5) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve(@"nested\plain.txt"), ct);
        if (minimumTicket == 4) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve("flat.txt"), ct);
        return (pair, id, receipt);
    }

    [Theory]
    [InlineData(0, 9, false)]
    [InlineData(1, 8, true)]
    [InlineData(2, 7, false)]
    [InlineData(1, 5, false)]
    [InlineData(2, 4, true)]
    public async Task ManagedTransactionReplacementPreservesBothRevisionsAndHistory(
        int version, int minTicket, bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        Assert.Equal(PilotSelection.FolderCreation, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var (pair, id, receipt) = await PublishReplacementAsync(setup, version, minTicket);
        var undone = version % 2 == 1;
        var retained = pair.Retained(id, undone);
        var saved = FileRevision.Read(retained);
        var visible = FileRevision.Read(pair.Occupied);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Equal(minTicket, evidence.MinTicketVersion);
        Assert.Equal(9, evidence.MaxTicketVersion);
        Assert.Equal(64, evidence.TrialProof?.Length);
        Assert.Equal(64, (rollback ? evidence.RollbackProof : evidence.StartupProof)?.Length);
        Assert.Equal(saved, FileRevision.Read(retained));
        Assert.Equal(visible, FileRevision.Read(pair.Occupied));

        await setup.LaunchAsync(f);
        await using var next = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(next.Client, ct);
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(next.Client, f.Profile, id, ct));
        var history = await next.Client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct);
        Assert.Equal(version, history.Version);
        Assert.Equal(undone ? visible : saved, LocalCopyPilot.PublishedOriginal(f.Profile, id, history, ct));
        for (var i = version; i < version + 2; i++)
        {
            var undo = i % 2 == 0;
            await ApplyHistory(next.Client, epoch, receipt, HistoryCommand(), i, undo ? "undo" : "redo", ct);
            pair.CheckReplacement(receipt, undone: undo);
        }
    }

    [Fact]
    public async Task ManagedTransactionReplacementKeepsCompactedReceiptThroughInterruptedUpdate()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var pair = new ManagedConflict(f);
        var id = pair.ReserveReplacement();
        LocalCopyReceipt receipt = null!;
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = await OpenManagedAdmission(client, ct);
            receipt = await LocalCopyPilot.SubmitReplaceAsync(client, f.Profile, id, epoch, ct);
        }, ct, shared: true);
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var before = await client.GetLocalCopyAdmissionAsync(ct);
            await client.SetLocalCopyAdmissionAsync(before.Epoch, HistoryCommand(), before.Version, true, ct);
        }, ct, shared: true, compact: true);
        var body = TerminalBody(f, id, 3, 1, true);
        await setup.LaunchAsync(f);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(64, Assert.Single(state.Evidence).RollbackProof?.Length);
        Assert.Equal(body, TerminalBody(f, id, 3, 1, true));
        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var current = await OpenManagedAdmission(session.Client, ct);
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, id, ct));
        await ApplyHistory(session.Client, current, receipt, HistoryCommand(), 0, "undo", ct);
        pair.CheckReplacement(receipt, undone: true);
        await ApplyHistory(session.Client, current, receipt, HistoryCommand(), 1, "redo", ct);
        pair.CheckReplacement(receipt, undone: false);
    }

    [Theory]
    [InlineData("original", 0)]
    [InlineData("copy", 1)]
    [InlineData("missing-step", 2)]
    [InlineData("checksum", 1)]
    [InlineData("extra-step", 0)]
    public async Task ManagedTransactionReplacementDefersBeforeExitOnDamagedEvidence(string fault, int version)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var (pair, id, _) = await PublishReplacementAsync(setup, version);
        var retained = pair.Retained(id, version % 2 == 1);
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
        if (fault is "original" or "copy")
        {
            // Same bytes, different identity.
            var other = retained + ".original";
            File.Move(retained, other);
            File.Copy(other, retained);
        }
        else
        {
            using var db = new LocalDatabase(ticket, setup.Ct);
            db.Execute(fault switch
            {
                "missing-step" => "DELETE FROM replacement_steps WHERE version=0 AND phase='parked'",
                "checksum" => "UPDATE replacement_steps SET checksum='damaged' WHERE version=1 AND phase='prepared'",
                _ => "INSERT INTO replacement_steps SELECT 1,phase,original,replacement,checksum " +
                     "FROM replacement_steps WHERE version=0 AND phase='prepared'",
            });
            Assert.Equal(1, db.Changes);
        }
        var before = (FileRevision.Read(retained), FileRevision.Read(pair.Occupied), Hash(ticket));
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.False(Assert.Single(state.Evidence).Exited);
        Assert.Equal(before, (FileRevision.Read(retained), FileRevision.Read(pair.Occupied), Hash(ticket)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionReplacementRefusesRollbackWhenRetainedFileChanges(bool undone)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var (pair, id, _) = await PublishReplacementAsync(setup, undone ? 1 : 0);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var retained = pair.Retained(id, undone);
        File.WriteAllText(retained, "foreign contents");
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, state.Phase);
        Assert.False(state.AllowsLaunch);
        Assert.Equal("foreign contents", File.ReadAllText(retained));
    }

    [Theory]
    [InlineData("after-replace-park")]
    [InlineData("after-history-park")]
    public async Task ManagedTransactionReplacementCannotHandOffHalfAnExchange(string cut)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var pair = new ManagedConflict(f);
        var id = pair.ReserveReplacement();
        var ct = setup.Ct;
        await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var epoch = await OpenManagedAdmission(client, ct);
            var lost = await Assert.ThrowsAsync<IpcException>(async () =>
            {
                var receipt = await LocalCopyPilot.SubmitReplaceAsync(client, f.Profile, id, epoch, ct);
                await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            });
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true);

        var original = pair.Retained(id, false);
        var incoming = cut == "after-replace-park" ? f.Output($".sumafile-{id:N}.ready") : pair.Retained(id, true);
        var before = (FileRevision.Read(original), FileRevision.Read(incoming));
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, true, ct);
            Assert.True(frozen.Frozen);
            Assert.False(frozen.Drained);
        }, ct, shared: true);
        using var refused = await PilotRuntime.StartAsync(setup.Build.Root, f.Profile, ct, setup.Job);
        await refused.WaitForExitAsync(ct);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.False(File.Exists(pair.Occupied));
        Assert.Equal(before, (FileRevision.Read(original), FileRevision.Read(incoming)));
        Assert.Equal("old contents", File.ReadAllText(original));
        Assert.Equal("new contents", File.ReadAllText(incoming));
    }

    [Fact]
    public async Task ManagedTransactionReplacementRejectsCandidateMissingOnlyV9Reader()
    {
        using var setup = new ManagedSetup { MissingReader = (2, TrialReader.Replace) };
        await setup.StartAsync();
        var (pair, _, receipt) = await PublishReplacementAsync(setup);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Null(evidence.TrialProof);
        Assert.Equal(64, evidence.RollbackProof?.Length);
        pair.CheckReplacement(receipt, undone: false);
    }

    [Fact]
    public async Task ManagedTransactionReplacementLegacyV2AdmitsMoveAndKeepBothOnly()
    {
        using var setup = new ManagedSetup { MissingReader = (1, TrialReader.Replace) };
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        Assert.Equal(2, setup.Install.Read().Version);
        Assert.False(PilotInstallation.SupportsReplacement(f.Profile));
        var pair = new ManagedConflict(f);
        Assert.Throws<IOException>(() => pair.ReserveReplacement());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));

        var move = new EnrolledMove(f);
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(session.Client, ct);
            await move.Submit(session.Client, epoch, ct);
            await LocalCopyPilot.SubmitAsync(session.Client, f.Profile, pair.Reserve(), ct);
        }
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(2, state.Version);
        Assert.False(PilotInstallation.SupportsReplacement(f.Profile));
        Assert.Throws<IOException>(() => pair.ReserveReplacement());
        move.Check(undone: false);
        pair.Check(published: true);
    }
}
