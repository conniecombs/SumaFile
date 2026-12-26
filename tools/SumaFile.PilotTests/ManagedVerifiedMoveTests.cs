using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<(EnrolledMove Move, LocalCopyReceipt Receipt)> PublishVerifiedMoveAsync(
        ManagedSetup setup, int historyVersion = 0, int minimumTicket = 10)
    {
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var move = new EnrolledMove(f, nested: true, verified: true);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var client = session.Client;
        var epoch = await OpenManagedAdmission(client, ct);
        var receipt = await move.Submit(client, epoch, ct);
        move.CheckVerified(receipt, undone: false);
        for (var i = 0; i < historyVersion; i++)
        {
            var undo = i % 2 == 0;
            await ApplyHistory(client, epoch, receipt, HistoryCommand(), i, undo ? "undo" : "redo", ct);
            move.CheckVerified(receipt, undone: undo);
        }
        if (minimumTicket <= 9)
        {
            var pair = new ManagedConflict(f);
            var replacement = await LocalCopyPilot.SubmitReplaceAsync(client, f.Profile, pair.ReserveReplacement(), epoch, ct);
            pair.CheckReplacement(replacement, undone: false);
        }
        if (minimumTicket == 4) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve("flat.txt"), ct);
        return (move, receipt);
    }

    private static async Task CheckVerifiedRelaunchAsync(ManagedSetup setup, EnrolledMove move,
        LocalCopyReceipt receipt, int version)
    {
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(session.Client, ct);
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, move.Id, ct));
        var history = await session.Client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct);
        Assert.Equal(version, history.Version);
        Assert.True(LocalCopyPilot.CanChangeVerifiedMove(f.Profile, move.Id, receipt, history, ct));
        for (var i = version; i < version + 2; i++)
        {
            var undo = i % 2 == 0;
            await ApplyHistory(session.Client, epoch, receipt, HistoryCommand(), i, undo ? "undo" : "redo", ct);
            move.CheckVerified(receipt, undone: undo);
        }
    }

    [Theory]
    [InlineData(0, 10, false)]
    [InlineData(1, 10, true)]
    [InlineData(1, 9, false)]
    [InlineData(2, 4, true)]
    public async Task ManagedTransactionVerifiedMoveSealsBothObjectsAndReopensHistory(
        int version, int minTicket, bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        Assert.Equal(PilotSelection.FolderCreation, setup.Install.Read().Version);
        var (move, receipt) = await PublishVerifiedMoveAsync(setup, version, minTicket);
        var undone = version % 2 == 1;
        var original = undone ? move.Source : move.Retained;
        var copy = undone ? move.Parked : move.Target;
        var before = (FileRevision.Read(original), FileRevision.Read(copy));
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, state.Selected.Digest);
        var proof = Assert.Single(state.Evidence);
        Assert.Equal(minTicket, proof.MinTicketVersion);
        Assert.Equal(10, proof.MaxTicketVersion);
        Assert.Equal(64, proof.TrialProof?.Length);
        Assert.Equal(64, (rollback ? proof.RollbackProof : proof.StartupProof)?.Length);
        Assert.Equal(before, (FileRevision.Read(original), FileRevision.Read(copy)));
        move.CheckVerified(receipt, undone);
        await CheckVerifiedRelaunchAsync(setup, move, receipt, version);
    }

    // The newer operation owns the visible destination. The original v10
    // publication must still be provable via the exact parked or archived object.
    private static async Task<LocalCopyReceipt> SupersedeVerifiedMoveAsync(PilotSession session, ProfileFixture files,
        EnrolledMove move, int ticket, CancellationToken ct)
    {
        var profile = files.Profile;
        var source = move.Source;
        if (ticket == 9)
        {
            Assert.False(File.Exists(source));
            source = files.Input(@"other\move.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(source, "replacement");
        }
        var revision = FileRevision.Read(source);
        var id = ticket switch
        {
            5 => LocalCopyPilot.ReserveShared(profile, source, move.Target),
            7 => LocalCopyPilot.ReserveMove(profile, source, move.Target, revision),
            9 => LocalCopyPilot.ReserveReplace(profile, source, move.Target, revision, FileRevision.Read(move.Target)),
            10 => LocalCopyPilot.ReserveVerifiedMove(profile, source, move.Target, revision),
            _ => throw new ArgumentOutOfRangeException(nameof(ticket)),
        };
        var next = await (ticket switch
        {
            5 => LocalCopyPilot.SubmitAsync(session.Client, profile, id, ct),
            9 => LocalCopyPilot.SubmitReplaceAsync(session.Client, profile, id, session.Epoch, ct),
            _ => LocalCopyPilot.SubmitMoveAsync(session.Client, profile, id, session.Epoch, ct),
        });
        Assert.Equal("completed", next.Status);
        Assert.Equal(revision, next.SourceRevision);
        Assert.Equal(move.Target, next.Destination);
        Assert.Equal(FileRevision.Read(move.Target), next.Revision);
        return next;
    }

    [Theory]
    [InlineData(5, null)]
    [InlineData(7, null)]
    [InlineData(10, null)]
    [InlineData(9, null)]
    [InlineData(10, "parked")]
    [InlineData(5, "target")]
    [InlineData(5, "missing")]
    [InlineData(7, "target")]
    [InlineData(9, "archive")]
    public async Task ManagedTransactionVerifiedMoveSealsOnlyProvenSuccessors(int ticket, string? substituted)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var undone = ticket != 9;
        var (move, receipt) = await PublishVerifiedMoveAsync(setup, undone ? 1 : 0);
        LocalCopyReceipt next;
        LocalCopyHistory prior, current;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            prior = await session.Client.GetLocalCopyHistoryAsync(session.Epoch, receipt.OperationId, ct);
            Assert.Equal(undone ? "undone" : "moved", prior.State);
            next = await SupersedeVerifiedMoveAsync(session, f, move, ticket, ct);
            current = await session.Client.GetLocalCopyHistoryAsync(session.Epoch, next.OperationId, ct);
            Assert.Equal(0, current.Version);
        }
        var previous = undone ? move.Parked : Path.Combine(f.Profile, $"replace-{next.OperationId}.kept");
        Assert.True(LocalCopyPilot.SameMovedFile(Assert.IsType<string>(prior.Revision), FileRevision.Read(previous)));
        Assert.Equal("original managed file", File.ReadAllText(previous));
        if (substituted is not null)
        {
            // Identical contents do not establish ownership of either object.
            var path = substituted is "target" or "missing" ? move.Target : previous;
            File.Move(path, path + ".original");
            if (substituted != "missing") File.Copy(path + ".original", path);
        }
        var before = (FileRevision.Read(previous), FileRevision.Read(move.Target));
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.Equal(before, (FileRevision.Read(previous), FileRevision.Read(move.Target)));
        var evidence = Assert.Single(state.Evidence);
        if (substituted is not null)
        {
            Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
            Assert.False(evidence.Exited);
            Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
            return;
        }

        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(ticket, evidence.MinTicketVersion);
        Assert.Equal(10, evidence.MaxTicketVersion);
        Assert.Equal(6, evidence.CatalogWatermark);
        Assert.Equal(64, evidence.TrialProof?.Length);
        Assert.Equal(64, evidence.StartupProof?.Length);
        await setup.LaunchAsync(f);
        await using var reopened = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(reopened.Client, ct);
        foreach (var history in new[] { prior, current })
            Assert.Equal(history with { Epoch = epoch },
                await reopened.Client.GetLocalCopyHistoryAsync(epoch, history.OperationId, ct));
        Assert.Equal(next.Revision, FileRevision.Read(move.Target));
        Assert.Equal(before, (FileRevision.Read(previous), FileRevision.Read(move.Target)));
        Assert.Equal("original managed file", File.ReadAllText(previous));
        f.CheckHistory(2, 2);
    }

    [Fact]
    public async Task ManagedTransactionVerifiedMoveReopensCompactedUndoAfterInterruptedSwitch()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f, verified: true);
        var ct = setup.Ct;
        LocalCopyReceipt receipt = null!;
        await WithServiceAsync(f.Profile, move.Id, null, async client =>
        {
            var epoch = await OpenManagedAdmission(client, ct);
            receipt = await move.Submit(client, epoch, ct);
        }, ct, shared: true);
        await WithServiceAsync(f.Profile, move.Id, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            TerminalBody(f, move.Id, 3, 1, true);
            await ApplyHistory(client, state.Epoch, receipt, HistoryCommand(), 0, "undo", ct);
            state = await client.GetLocalCopyAdmissionAsync(ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, true, ct);
            Assert.True(frozen.Drained);
        }, ct, shared: true, compact: true);
        var body = TerminalBody(f, move.Id, 4, 1, true);
        await setup.LaunchAsync(f);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(64, Assert.Single(state.Evidence).RollbackProof?.Length);
        Assert.Equal(body, TerminalBody(f, move.Id, 4, 1, true));
        move.CheckVerified(receipt, undone: true);
        await CheckVerifiedRelaunchAsync(setup, move, receipt, 1);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("substitute", false)]
    [InlineData("substitute", true)]
    [InlineData("edit", false)]
    [InlineData("edit", true)]
    [InlineData("lost-bytes", false)]
    [InlineData("lost-bytes", true)]
    [InlineData("vacancy", false)]
    [InlineData("vacancy", true)]
    [InlineData("parent", false)]
    [InlineData("journal", true)]
    [InlineData("receipt", false)]
    public async Task ManagedTransactionVerifiedMoveDefersBeforeExitOnChangedEvidence(string fault, bool undone)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var (move, _) = await PublishVerifiedMoveAsync(setup, undone ? 1 : 0);
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(move.Id) + ".queue";
        var retained = undone ? move.Parked : move.Retained;
        var other = retained + ".original";
        switch (fault)
        {
            case "missing":
            case "substitute":
                File.Move(retained, other);
                if (fault == "substitute") File.Copy(other, retained);
                break;
            case "edit":
                File.WriteAllText(undone ? move.Source : move.Target, "another revision");
                break;
            case "lost-bytes":
                // Before Undo this is the retained original. After Undo
                // this is the parked copy on the destination volume.
                DamageVerifiedPayload(retained);
                break;
            case "vacancy":
                File.WriteAllText(undone ? move.Target : move.Source, "new occupant");
                break;
            case "parent":
                // Replace the empty input parent without touching either file.
                var parent = Path.GetDirectoryName(move.Source)!;
                Directory.Move(parent, parent + ".previous");
                Directory.CreateDirectory(parent);
                break;
            default:
            {
                using var db = new LocalDatabase(ticket, setup.Ct);
                db.Execute(fault == "journal"
                    ? "DELETE FROM replacement_steps WHERE version=1 AND phase='parked'"
                    : "UPDATE copy_attempt SET checksum='damaged'");
                Assert.Equal(1, db.Changes);
                break;
            }
        }
        (string Path, string Revision, string Digest)[] Capture() =>
            new[] { move.Source, move.Target, move.Retained, move.Parked, other, ticket }
                .Where(File.Exists).Select(path => (path, FileRevision.Read(path), Hash(path))).ToArray();
        var before = Capture();
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
        Assert.False(Assert.Single(state.Evidence).Exited);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.Equal(before, Capture());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionVerifiedMoveWaitsForTheOriginalOutputToReturn(bool undone)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var version = undone ? 1 : 0;
        var (move, receipt) = await PublishVerifiedMoveAsync(setup, version);
        var path = undone ? move.Parked : move.Target;
        var parent = Path.GetDirectoryName(path)!;
        var away = parent + ".away";
        var saved = Path.Combine(away, Path.GetFileName(path));
        var original = FileRevision.Read(path);

        async Task Deferred()
        {
            var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
            Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
            Assert.False(Assert.Single(state.Evidence).Exited);
            Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
            Assert.Equal(original, FileRevision.Read(saved));
        }

        Directory.Move(parent, away);
        await Deferred();
        Assert.False(Directory.Exists(parent));
        Directory.CreateDirectory(parent);
        File.Copy(saved, path);
        var other = FileRevision.Read(path);
        Assert.NotEqual(original, other);
        await Deferred();
        Assert.Equal(other, FileRevision.Read(path));
        File.Delete(path);
        Directory.Delete(parent);
        Directory.Move(away, parent);

        var accepted = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(accepted.Phase == PilotPhase.Stable, accepted.Result);
        Assert.Equal(setup.Candidate.Digest, accepted.Selected.Digest);
        move.CheckVerified(receipt, undone);
        await CheckVerifiedRelaunchAsync(setup, move, receipt, version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionVerifiedMoveProtectsRetainedFilesDuringOfflineRollback(bool undone)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var (move, _) = await PublishVerifiedMoveAsync(setup, undone ? 1 : 0);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var retained = undone ? move.Parked : move.Retained;
        File.WriteAllText(retained, "foreign contents");
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, state.Phase);
        Assert.False(state.AllowsLaunch);
        Assert.Equal("foreign contents", File.ReadAllText(retained));
    }

    [Fact]
    public async Task ManagedTransactionVerifiedMoveRejectsMissingReaderBeforeTrial()
    {
        using var setup = new ManagedSetup { MissingReader = (2, TrialReader.VerifiedMove) };
        await setup.StartAsync();
        var (move, receipt) = await PublishVerifiedMoveAsync(setup, 1);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Null(evidence.TrialProof);
        Assert.Equal(64, evidence.RollbackProof?.Length);
        move.CheckVerified(receipt, undone: true);
    }

    [Fact]
    public async Task ManagedTransactionVerifiedMovePreservesLegacyReplacementOnlyEnrollment()
    {
        using var setup = new ManagedSetup { MissingReader = (1, TrialReader.VerifiedMove) };
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var source = f.Input("local.txt");
        File.WriteAllText(source, "stay here");
        void RejectVerifiedMove() => Assert.Throws<IOException>(() => LocalCopyPilot.ReserveVerifiedMove(
            f.Profile, source, f.Output("local.txt"), FileRevision.Read(source)));
        Assert.Equal(3, setup.Install.Read().Version);
        RejectVerifiedMove();
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        var (pair, _, receipt) = await PublishReplacementAsync(setup);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(3, state.Version);
        RejectVerifiedMove();
        Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        pair.CheckReplacement(receipt, undone: false);
        Assert.Equal("stay here", File.ReadAllText(source));
    }
}
