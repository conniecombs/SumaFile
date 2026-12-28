using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        // A publisher may offer the old code again under a fresh sequence.
        // Never reset the installed sequence floor or reuse the old signature.
        internal PilotRelease ReissueBaseline(bool compatible)
        {
            var source = Path.Combine(Build.Root, "trial-baseline");
            if (!compatible) source = LegacyReaderSource(source, TrialReader.Move);
            var release = StageSource(source, 3, includeData: false);
            static PilotInventoryEntry[] Inventory(PilotRelease r) =>
                JsonSerializer.Deserialize<PilotInventoryManifest>(r.Manifest)!.Files;
            if (compatible) Assert.Equal(Inventory(Baseline), Inventory(release));
            Assert.NotEqual(Baseline.Digest, release.Digest);
            return release;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionJourneyReturnsToOldCodeWithNewData(bool compatible)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var profile = f.Profile;
        var copy = f.Reserve("first.txt");
        await using (var first = await PilotRuntime.ConnectAsync(setup.Build.Root, profile, ct))
        {
            await OpenManagedAdmission(first.Client, ct);
            await LocalCopyPilot.SubmitAsync(first.Client, profile, copy, ct);
        }
        SeedPinnedBackup(f, copy);
        var updated = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(updated.Phase == PilotPhase.Stable, updated.Result);
        Assert.Equal(setup.Candidate.Digest, updated.Selected.Digest);

        await setup.LaunchAsync(f);
        var move = new EnrolledMove(f);
        LocalCopyReceipt receipt;
        var undo = HistoryCommand();
        await using (var second = await PilotRuntime.ConnectAsync(setup.Build.Root, profile, ct))
        {
            var epoch = await OpenManagedAdmission(second.Client, ct);
            receipt = await move.Submit(second.Client, epoch, ct);
            await ApplyHistory(second.Client, epoch, receipt, undo, 0, "undo", ct);
        }
        move.Check(undone: true);
        var commands = new SavedCommands(f);
        var workspace = Path.Combine(profile, PilotWorkspaceCheckpoint.FileName);
        Guid[] jobs = [move.Id, copy];
        PilotWorkspaceCheckpoint.Save(profile, PilotWorkspaceCheckpoint.Load(profile).Layout!, jobs);
        var saved = WorkspaceHashes(workspace);
        Assert.NotNull(saved.Current);
        Assert.NotNull(saved.Backup);
        var history = Hash(Path.Combine(profile, "copy-history.db"));

        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        Assert.Throws<InvalidOperationException>(() => setup.Install.Consent(setup.Baseline, deadline));
        var target = setup.ReissueBaseline(compatible);
        var consent = setup.Install.Consent(target, deadline);
        var state = await setup.Install.ActivateAsync(setup.Build, target, consent, ct);
        Assert.True(state.Phase == (compatible ? PilotPhase.Stable : PilotPhase.RolledBack), state.Result);
        Assert.Equal(compatible ? target.Digest : updated.Selected.Digest, state.Selected.Digest);
        Assert.Equal(compatible ? 3 : 2, state.SequenceFloor);
        var proof = Assert.Single(state.Evidence);
        Assert.Equal(7, proof.MaxTicketVersion);
        if (!compatible) Assert.Null(proof.TrialProof);
        Assert.Equal(64, (compatible ? proof.StartupProof : proof.RollbackProof)?.Length);
        Assert.Throws<InvalidOperationException>(() => setup.Install.Consent(setup.Candidate, deadline));
        Assert.Equal(history, Hash(Path.Combine(profile, "copy-history.db")));
        Assert.Equal(saved, WorkspaceHashes(workspace));
        var restored = PilotWorkspaceCheckpoint.Load(profile);
        Assert.False(restored.FromBackup);
        Assert.Equal(jobs, restored.OperationIds);
        CheckPinnedPanes(f, restored);
        commands.Check();

        // Replay the command across generations. It must still resolve to
        // the already applied Undo and permit exactly one subsequent Redo.
        await setup.LaunchAsync(f);
        await using var next = await PilotRuntime.ConnectAsync(setup.Build.Root, profile, ct);
        var current = await OpenManagedAdmission(next.Client, ct);
        Assert.Equal(receipt, await move.Submit(next.Client, current, ct));
        await ApplyHistory(next.Client, current, receipt, undo, 0, "undo", ct);
        move.Check(undone: true);
        var redo = await ApplyHistory(next.Client, current, receipt, HistoryCommand(), 1, "redo", ct);
        Assert.Equal("restored", redo.State);
        move.Check(undone: false);
        Assert.Equal(Hash(f.Input("first.txt")), Hash(f.Output("first.txt")));
        f.CheckHistory(2, 2);
        commands.Check();
    }
}
