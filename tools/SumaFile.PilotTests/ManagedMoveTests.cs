using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal int LegacyReaderSequence { get; init; }
        internal bool OmitKeepBothReader { get; init; }

        // Model an otherwise valid trial missing one required reader declaration.
        // Only change this fixture's private copy, before describing and signing it.
        private string LegacyReaderSource(string source)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Root, "legacy-reader")).FullName;
            foreach (var path in Directory.GetFiles(source))
                File.Copy(path, Path.Combine(folder, Path.GetFileName(path)));
            var assembly = Path.Combine(folder, "SumaFile.PilotTrial.dll");
            var bytes = File.ReadAllBytes(assembly);
            var key = OmitKeepBothReader ? "SumaFile.PilotTrial.KeepBothTicket"u8 : "SumaFile.PilotTrial.MoveTicket"u8;
            var offset = bytes.AsSpan().IndexOf(key);
            Assert.True(offset >= 0);
            Assert.Equal(-1, bytes.AsSpan(offset + key.Length).IndexOf(key));
            bytes[offset] = (byte)'X';
            File.WriteAllBytes(assembly, bytes);
            return folder;
        }
    }

    private sealed class EnrolledMove
    {
        private readonly ProfileFixture _files;
        internal readonly string Source, Target, Original;
        internal readonly Guid Id;
        internal string Kept => Path.Combine(_files.Profile, $"undo-{Id:N}.kept");

        internal EnrolledMove(ProfileFixture files, bool nested = false)
        {
            _files = files;
            Source = files.Input(nested ? @"inbox\move.txt" : "move.txt");
            Target = files.Output(nested ? @"archive\move.txt" : "move.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Source, "original managed file");
            Original = FileRevision.Read(Source);
            Id = LocalCopyPilot.ReserveMove(files.Profile, Source, Target, Original);
        }

        internal Task<LocalCopyReceipt> Submit(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitMoveAsync(client, _files.Profile, Id, epoch, ct);

        internal void Check(bool undone)
        {
            var path = undone ? Source : Target;
            Assert.False(File.Exists(undone ? Target : Source));
            Assert.Equal("original managed file", File.ReadAllText(path));
            Assert.Equal(Original.Split('.').Take(5), FileRevision.Read(path).Split('.').Take(5));
            Assert.False(File.Exists(Kept));
        }
    }

    private static async Task<string> OpenManagedAdmission(NamedPipeJsonClient client, CancellationToken ct)
    {
        var state = await client.GetLocalCopyAdmissionAsync(ct);
        Assert.True(state.Frozen && state.Drained);
        await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, false, ct);
        return state.Epoch;
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(5, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task ManagedTransactionMovePreservesMixedHistoryAndRestoresRedo(int minTicket, bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var mixed = minTicket != 7;
        var move = new EnrolledMove(f, nested: mixed);
        LocalCopyReceipt receipt;
        string? copyKept = null;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var client = session.Client;
            var epoch = await OpenManagedAdmission(client, ct);
            receipt = await move.Submit(client, epoch, ct);
            Assert.Equal("moved", receipt.Reason);
            if (mixed)
            {
                Directory.CreateDirectory(f.Output("inbox"));
                var copyId = f.Reserve(@"inbox\copy.txt");
                var copy = await LocalCopyPilot.SubmitAsync(client, f.Profile, copyId, ct);
                copyKept = Path.Combine(f.Profile, $"undo-{copyId:N}.kept");
                await ApplyHistory(client, epoch, copy, HistoryCommand(), 0, "undo", ct);
                await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
                if (minTicket == 4) await LocalCopyPilot.SubmitAsync(client, f.Profile, f.Reserve("flat.txt"), ct);
            }
        }
        move.Check(undone: mixed);
        var revision = FileRevision.Read(mixed ? move.Source : move.Target);
        var outcome = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(outcome.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), outcome.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, outcome.Selected.Digest);
        var evidence = Assert.Single(outcome.Evidence);
        Assert.Equal(minTicket, evidence.MinTicketVersion);
        Assert.Equal(7, evidence.MaxTicketVersion);
        Assert.Equal(mixed ? 2 : 1, evidence.CatalogVersion);
        Assert.Equal(64, evidence.TrialProof?.Length);
        Assert.Equal(64, (rollback ? evidence.RollbackProof : evidence.StartupProof)?.Length);
        Assert.Equal(revision, FileRevision.Read(mixed ? move.Source : move.Target));
        if (copyKept is not null) Assert.Equal(Hash(f.Input(@"inbox\copy.txt")), Hash(copyKept));

        await setup.LaunchAsync(f);
        await using var next = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var current = await OpenManagedAdmission(next.Client, ct);
        Assert.NotEqual(evidence.Epoch, current);
        Assert.Equal(receipt, await move.Submit(next.Client, current, ct));
        if (!mixed) await ApplyHistory(next.Client, current, receipt, HistoryCommand(), 0, "undo", ct);
        move.Check(undone: true);
        var redo = await ApplyHistory(next.Client, current, receipt, HistoryCommand(), 1, "redo", ct);
        Assert.Equal("restored", redo.State);
        move.Check(undone: false);
        if (copyKept is not null) Assert.Equal(Hash(f.Input(@"inbox\copy.txt")), Hash(copyKept));
    }

    [Fact]
    public async Task ManagedTransactionMoveRollsBackCompactedUndoAfterCommitInterruption()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f);
        var ct = setup.Ct;
        await WithServiceAsync(f.Profile, move.Id, null, async client =>
        {
            var epoch = await OpenManagedAdmission(client, ct);
            Assert.Equal("moved", (await move.Submit(client, epoch, ct)).Reason);
        }, ct, shared: true);
        await WithServiceAsync(f.Profile, move.Id, null, async client =>
        {
            var admission = await client.GetLocalCopyAdmissionAsync(ct);
            TerminalBody(f, move.Id, 3, 1, true);
            var frozen = await client.SetLocalCopyAdmissionAsync(admission.Epoch, HistoryCommand(), admission.Version, true, ct);
            Assert.True(frozen.Drained);
        }, ct, shared: true, compact: true);

        await setup.LaunchAsync(f);
        LocalCopyReceipt receipt;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(session.Client, ct);
            receipt = await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, move.Id, ct);
            await ApplyHistory(session.Client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
        }
        var retained = TerminalBody(f, move.Id, 4, 1, true);
        await InterruptAsync(setup, setup.Request(), "Committed");
        move.Check(undone: true);
        Assert.Throws<IOException>(() => LocalCopyPilot.ReserveMove(f.Profile, move.Source, move.Target,
            FileRevision.Read(move.Source)));
        var result = await setup.Install.RecoverAsync(setup.Build);
        Assert.True(result.Phase == PilotPhase.RolledBack, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(64, Assert.Single(result.Evidence).RollbackProof?.Length);
        Assert.Equal(retained, TerminalBody(f, move.Id, 4, 1, true));
        move.Check(undone: true);
        await setup.LaunchAsync(f);
        await using var restored = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var current = await OpenManagedAdmission(restored.Client, ct);
        await ApplyHistory(restored.Client, current, receipt, HistoryCommand(), 1, "redo", ct);
        move.Check(undone: false);
    }

    [Theory]
    [InlineData("unacknowledged")]
    [InlineData("projection")]
    [InlineData("forged-kept")]
    public async Task ManagedTransactionMoveDefersWhenEvidenceIsIncomplete(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f);
        var ct = setup.Ct;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(session.Client, ct);
            if (fault == "unacknowledged")
            {
                var receipt = await session.Client.SubmitLocalMoveAsync(epoch, move.Id.ToString("N"),
                    move.Source, move.Target, move.Original, ct);
                Assert.Equal("moved", receipt.Reason);
                // Leave an exact projection. Only the acknowledgement is missing.
                LocalCopyPilot.Project(f.Profile, move.Id, receipt, ct);
            }
            else
            {
                var receipt = await move.Submit(session.Client, epoch, ct);
                if (fault == "forged-kept")
                    await ApplyHistory(session.Client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            }
        }
        var projection = Path.Combine(f.Profile, "copy-history.db");
        if (fault == "projection")
        {
            using var db = new LocalDatabase(projection, ct);
            db.Execute("UPDATE copy_history SET reason='published' WHERE reason='moved'");
            Assert.Equal(1, db.Changes);
        }
        if (fault == "forged-kept") File.WriteAllText(move.Kept, "unrelated file");
        var before = Hash(projection);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(result.Phase == PilotPhase.Deferred, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(before, Hash(projection));
        if (fault == "forged-kept")
        {
            Assert.Equal("unrelated file", File.ReadAllText(move.Kept));
            Assert.Equal("original managed file", File.ReadAllText(move.Source));
            Assert.False(File.Exists(move.Target));
        }
        else move.Check(undone: false);
    }

    [Theory]
    [InlineData("after-move-rename")]
    [InlineData("after-history-rename")]
    public async Task ManagedTransactionMoveBlocksUnsettledAdapterHandoff(string cut)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f, nested: true);
        var ct = setup.Ct;
        var history = cut == "after-history-rename";
        await WithServiceAsync(f.Profile, move.Id, cut, async client =>
        {
            var epoch = await OpenManagedAdmission(client, ct);
            var error = await Assert.ThrowsAsync<IpcException>(async () =>
            {
                var receipt = await move.Submit(client, epoch, ct);
                if (history) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            });
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, ct, shared: true);
        move.Check(undone: history);
        await WithServiceAsync(f.Profile, move.Id, null, async client =>
        {
            var admission = await client.GetLocalCopyAdmissionAsync(ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(admission.Epoch, HistoryCommand(),
                admission.Version, true, ct);
            Assert.True(frozen.Frozen);
            Assert.False(frozen.Drained);
        }, ct, shared: true);
        using var refused = await PilotRuntime.StartAsync(setup.Build.Root, f.Profile, ct, setup.Job);
        await refused.WaitForExitAsync(ct);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Equal("shared-v1", File.ReadAllText(Path.Combine(f.Profile, "local-copy.owner")));
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
        move.Check(undone: history);
    }

    [Fact]
    public async Task ManagedTransactionMoveDefersAfterSupervisedLossWithoutRetryingAcceptance()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f);
        var ct = setup.Ct;
        await setup.LaunchAsync(f, move.Id.ToString("N"));
        string epoch;
        await using (var first = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            epoch = await OpenManagedAdmission(first.Client, ct);
            using var engine = Process.GetProcessById(first.EngineId);
            _ = engine.SafeHandle;
            var pending = move.Submit(first.Client, epoch, ct);
            var marker = Path.Combine(f.Profile, "acceptance.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            engine.Kill(entireProcessTree: false);
            await engine.WaitForExitAsync(ct);
            Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => pending)).Kind);
            File.Delete(marker);
        }
        await using (var restored = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            Assert.NotEqual(epoch, restored.Epoch);
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(restored.Client, f.Profile, move.Id, ct);
            Assert.Equal("needsReview", snapshot.Receipt?.Status);
            Assert.Equal("interrupted", snapshot.Receipt?.Reason);
        }
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(result.Phase == PilotPhase.Deferred, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(move.Original, FileRevision.Read(move.Source));
        Assert.False(File.Exists(move.Target));
        Assert.False(File.Exists(move.Kept));
    }

    [Fact]
    public async Task ManagedTransactionMoveLegacyBaselineStillAcceptsCopiesButCannotReserveMoves()
    {
        using var setup = new ManagedSetup { LegacyReaderSequence = 1 };
        await setup.StartAsync();
        Assert.Equal(1, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        await OpenManagedAdmission(session.Client, ct);
        var copy = await LocalCopyPilot.SubmitAsync(session.Client, f.Profile, f.Reserve("copy.txt"), ct);
        Assert.Equal("published", copy.Reason);
        Assert.Equal(Hash(f.Input("copy.txt")), Hash(f.Output("copy.txt")));
        var source = f.Input("move.txt");
        File.WriteAllText(source, "preserve");
        Assert.Throws<IOException>(() =>
            LocalCopyPilot.ReserveMove(f.Profile, source, f.Output("move.txt"), FileRevision.Read(source)));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Assert.Equal("preserve", File.ReadAllText(source));
        Assert.False(File.Exists(f.Output("move.txt")));
    }

    [Fact]
    public async Task ManagedTransactionMoveRejectsLegacyCandidateBeforeTrialAndRollsBackToCompatibleReader()
    {
        using var setup = new ManagedSetup { LegacyReaderSequence = 2 };
        await setup.StartAsync();
        Assert.Equal(2, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var move = new EnrolledMove(f);
        var ct = setup.Ct;
        LocalCopyReceipt receipt;
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var epoch = await OpenManagedAdmission(session.Client, ct);
            receipt = await move.Submit(session.Client, epoch, ct);
        }
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(result.Phase == PilotPhase.RolledBack, result.Result);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        var proof = Assert.Single(result.Evidence);
        Assert.Equal(7, proof.MaxTicketVersion);
        Assert.Null(proof.TrialProof);
        Assert.Equal(64, proof.RollbackProof?.Length);
        move.Check(undone: false);
        await setup.LaunchAsync(f);
        await using var previous = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var current = await OpenManagedAdmission(previous.Client, ct);
        await ApplyHistory(previous.Client, current, receipt, HistoryCommand(), 0, "undo", ct);
        move.Check(undone: true);
    }

    [Fact]
    public async Task ManagedTransactionMoveRejectsDamagedMembershipBeforeWritingATicket()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var f = Assert.Single(setup.Profiles);
        var source = f.Input("move.txt");
        File.WriteAllText(source, "preserve");
        File.WriteAllText(Path.Combine(f.Profile, "pilot-member.bin"), "damaged");
        Assert.Throws<InvalidDataException>(() =>
            LocalCopyPilot.ReserveMove(f.Profile, source, f.Output("move.txt"), FileRevision.Read(source)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Assert.Equal("preserve", File.ReadAllText(source));
        Assert.False(File.Exists(f.Output("move.txt")));
    }
}
