using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class ManagedConflict
    {
        private readonly ProfileFixture _files;
        private readonly string _occupied, _original, _selected;
        internal readonly string Source, Destination;

        internal ManagedConflict(ProfileFixture files, bool nested = false)
        {
            _files = files;
            Source = files.Input(nested ? @"nested\name.txt" : "name.txt");
            _occupied = files.Output(nested ? @"nested\name.txt" : "name.txt");
            Destination = files.Output(nested ? @"nested\name (2).txt" : "name (2).txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(_occupied)!);
            File.WriteAllText(Source, "new contents");
            File.WriteAllText(_occupied, "old contents");
            _selected = FileRevision.Read(Source);
            _original = FileRevision.Read(_occupied);
        }

        internal Guid Reserve() =>
            LocalCopyPilot.ReserveKeepBoth(_files.Profile, Source, Destination, _selected, _original);

        internal void Check(bool published)
        {
            Assert.Equal(_selected, FileRevision.Read(Source));
            Assert.Equal("new contents", File.ReadAllText(Source));
            Assert.Equal(_original, FileRevision.Read(_occupied));
            Assert.Equal("old contents", File.ReadAllText(_occupied));
            if (published) Assert.Equal(Hash(Source), Hash(Destination));
            else Assert.False(File.Exists(Destination));
        }
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(7, true)]
    [InlineData(5, false)]
    [InlineData(4, true)]
    public async Task ManagedTransactionKeepBothRetainsIndependentCopyAndMoveHistory(int minTicket, bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var conflict = new ManagedConflict(f, nested: minTicket <= 5);
        var id = conflict.Reserve();
        var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        var move = minTicket < 8 ? new EnrolledMove(f) : null;
        LocalCopyReceipt copy;
        LocalCopyReceipt? moved = null;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var client = session.Client;
            var epoch = await OpenManagedAdmission(client, ct);
            copy = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("published", copy.Reason);
            Assert.Equal(conflict.Destination, copy.Destination);
            Assert.True(copy.UndoEligible);
            conflict.Check(published: true);
            if (move is not null)
            {
                moved = await move.Submit(client, epoch, ct);
                await ApplyHistory(client, epoch, moved, HistoryCommand(), 0, "undo", ct);
                await ApplyHistory(client, epoch, copy, HistoryCommand(), 0, "undo", ct);
                if (minTicket <= 5) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve(@"nested\plain.txt"), ct);
                if (minTicket == 4) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve("flat.txt"), ct);
            }
        }

        var activePath = move is null ? conflict.Destination : kept;
        var revision = FileRevision.Read(activePath);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, state.Selected.Digest);
        var proof = Assert.Single(state.Evidence);
        Assert.Equal(minTicket, proof.MinTicketVersion);
        Assert.Equal(8, proof.MaxTicketVersion);
        Assert.Equal(64, proof.TrialProof?.Length);
        Assert.Equal(64, (rollback ? proof.RollbackProof : proof.StartupProof)?.Length);
        Assert.Equal(revision, FileRevision.Read(activePath));
        Assert.Equal(Hash(conflict.Source), Hash(activePath));
        conflict.Check(published: move is null);
        move?.Check(undone: true);

        await setup.LaunchAsync(f);
        await using var next = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var current = await OpenManagedAdmission(next.Client, ct);
        Assert.Equal(copy, await LocalCopyPilot.GetReceiptAsync(next.Client, f.Profile, id, ct));
        if (move is null) await ApplyHistory(next.Client, current, copy, HistoryCommand(), 0, "undo", ct);
        conflict.Check(published: false);
        Assert.Equal(Hash(conflict.Source), Hash(kept));
        await ApplyHistory(next.Client, current, copy, HistoryCommand(), 1, "redo", ct);
        Assert.False(File.Exists(kept));
        conflict.Check(published: true);
        if (move is not null)
        {
            move.Check(undone: true);
            await ApplyHistory(next.Client, current, moved!, HistoryCommand(), 1, "redo", ct);
            move.Check(undone: false);
            conflict.Check(published: true);
        }
    }

    [Fact]
    public async Task ManagedTransactionKeepBothReplaysCompactedReceiptAfterActivation()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var conflict = new ManagedConflict(f, nested: true);
        var id = conflict.Reserve();
        var ct = setup.Ct;
        LocalCopyReceipt? receipt = null;
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            await OpenManagedAdmission(client, ct);
            receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
        }, ct, shared: true);
        await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var before = await client.GetLocalCopyAdmissionAsync(ct);
            await client.SetLocalCopyAdmissionAsync(before.Epoch, HistoryCommand(), before.Version, true, ct);
        }, ct, shared: true, compact: true);
        var body = TerminalBody(f, id, 3, 1, true);
        await setup.LaunchAsync(f);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(3, Assert.Single(state.Evidence).CatalogVersion);
        Assert.Equal(body, TerminalBody(f, id, 3, 1, true));
        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(session.Client, ct);
        var replay = await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, id, ct);
        Assert.Equal(receipt, replay);
        await ApplyHistory(session.Client, epoch, replay, HistoryCommand(), 0, "undo", ct);
        conflict.Check(published: false);
        await ApplyHistory(session.Client, epoch, replay, HistoryCommand(), 1, "redo", ct);
        conflict.Check(published: true);
    }

    [Fact]
    public async Task ManagedTransactionKeepBothDefersUntilAnExactProjectionIsAcknowledged()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var conflict = new ManagedConflict(f);
        var id = conflict.Reserve();
        var ct = setup.Ct;
        LocalCopyReceipt copy;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            await OpenManagedAdmission(session.Client, ct);
            copy = await session.Client.SubmitLocalCopyAsync(id.ToString("N"), conflict.Source, conflict.Destination, ct);
            Assert.Equal("published", copy.Reason);
            LocalCopyPilot.Project(f.Profile, id, copy, ct);
        }
        var deferred = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(deferred.Phase == PilotPhase.Deferred, deferred.Result);
        Assert.Equal(setup.Baseline.Digest, deferred.Selected.Digest);
        conflict.Check(published: true);
        await using (var again = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
            await LocalCopyPilot.AcknowledgeAsync(again.Client, copy, ct);
        var accepted = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(accepted.Phase == PilotPhase.Stable, accepted.Result);
        Assert.Equal(8, Assert.Single(accepted.Evidence).MaxTicketVersion);
        conflict.Check(published: true);
    }

    [Fact]
    public async Task ManagedTransactionKeepBothRollsBackCandidateWithOnlyMoveReaderSupport()
    {
        using var setup = new ManagedSetup { LegacyReaderSequence = 2, OmitKeepBothReader = true };
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var conflict = new ManagedConflict(f);
        var id = conflict.Reserve();
        var ct = setup.Ct;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            await OpenManagedAdmission(session.Client, ct);
            await LocalCopyPilot.SubmitAsync(session.Client, f.Profile, id, ct);
        }
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        var proof = Assert.Single(state.Evidence);
        Assert.Equal(8, proof.MaxTicketVersion);
        Assert.Null(proof.TrialProof);
        Assert.Equal(64, proof.RollbackProof?.Length);
        conflict.Check(published: true);
    }

    [Fact]
    public async Task ManagedTransactionKeepBothRequiresAnEnrolledReaderBeforeReservation()
    {
        using var setup = new ManagedSetup { LegacyReaderSequence = 1, OmitKeepBothReader = true };
        await setup.EnrollAsync();
        Assert.Equal(1, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var conflict = new ManagedConflict(f);
        Assert.Throws<IOException>(() => conflict.Reserve());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        conflict.Check(published: false);
    }
}
