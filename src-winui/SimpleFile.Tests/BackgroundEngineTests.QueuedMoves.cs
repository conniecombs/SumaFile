using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [Fact]
    public void DriveChangesRequireVerifiedMoveEvenForMatchingSerials()
    {
        const string source = @"E:\from\item.bin", target = @"D:\to\item.bin";
        var parents = new TransferParents("a.11.0.1", "a.22.0.2");
        Assert.False(parents.CrossVolume);
        Assert.True(parents.RequiresVerifiedMove(source, target));
        Assert.False(parents.RequiresVerifiedMove(source, @"E:\to"));
        Assert.True(new TransferParents(parents.Source, "b.22.0.2").RequiresVerifiedMove(source, @"E:\to"));
        var draft = new LocalCopyPilot.Intent(source, target, false, "", parents.Source, parents.Destination,
            "a.12.1.1.1.1", 7, null);
        Assert.False(draft.IsUnacceptedHandoff(source, target, move: true));
        Assert.True((draft with { Layout = 10 }).IsUnacceptedHandoff(source, target, move: true));
        Assert.False((draft with { Layout = 10 }).IsUnacceptedHandoff(source, target, move: false));
    }

    [StagedFact]
    public async Task QueuedMoveNeedsFreshConsentAndSurvivesRestartWithOneUndoableReceipt()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "legacy-moves");
        await ExerciseQueuedMoveAsync(root);
        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            // All owners, including the background-mode lease, have exited.
            await VerifyStoppedMoveAsync();
            Checked("desktop move checkpoint");
        }
    }

    private async Task ExerciseQueuedMoveAsync(string root)
    {
        var input = Directory.CreateDirectory(Path.Combine(root, "saved-move-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "saved-move-target")).FullName;
        var source = Path.Combine(input, "move-Δ.txt");
        var target = Path.Combine(output, Path.GetFileName(source));
        File.WriteAllText(source, "original");
        NtfsTestFile.SetDistinctAccess(source, new DirectoryInfo(output));
        var store = new TransferQueueStore();
        Guid id;
        using (WriterModeGate.EnterOrdinary())
        using (var ticket = store.Reserve([source], output, true, null, FileRevision.CheckTransferFolder(output)))
            id = ticket.Header.Id;
        var ordinary = store.TicketPrefix(id) + ".queue";
        var hash = Fingerprint(ordinary);
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var profile = BackgroundTransfers.Profile;
        var app = BackgroundTransfers.Install;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        var candidate = Assert.Single(BackgroundQueue.Available(ct));
        Assert.Equal(id, candidate.Job.Id);
        Assert.True(candidate.Job.Move);
        var first = BackgroundQueue.Prepare(candidate, ct);
        File.WriteAllText(source, "updated after review");
        var expectedEa = NtfsTestFile.WriteTestEa(source, 42);
        var expectedAccess = NtfsTestFile.OwnerAndAccess(source);
        void CheckMovedFile(string path)
        {
            Assert.Equal("updated after review", File.ReadAllText(path));
            NtfsTestFile.AssertTestEa(path, expectedEa);
            Assert.Equal(expectedAccess, NtfsTestFile.OwnerAndAccess(path));
        }
        Assert.Throws<IOException>(() => BackgroundQueue.TransferOwnership(first, ct));
        var updated = BackgroundQueue.Prepare(candidate, ct);
        Assert.False(updated.VerifiedMove);
        File.WriteAllText(target, "foreign");
        Assert.Throws<IOException>(() => BackgroundQueue.TransferOwnership(updated, ct));
        Assert.Equal("foreign", File.ReadAllText(target));
        FileRevision.DeleteConfirmed(target, FileRevision.Read(target));
        Assert.Equal(hash, Fingerprint(ordinary));
        Assert.Throws<InvalidDataException>(() => BackgroundQueue.Prepare(
            candidate with { Job = candidate.Job with { Move = false } }, ct));

        await InterruptHandoffAsync(root, id, "published", containment, ct);
        Assert.False(File.Exists(ordinary));
        var archive = Path.Combine(profile, $"legacy-{id:N}.saved");
        Assert.Equal(hash, Fingerprint(archive));
        var pending = Assert.Single(BackgroundQueue.Available(ct));
        Assert.True(pending.Archived);
        var review = BackgroundQueue.Prepare(pending, ct);
        var draft = LocalCopyPilot.ReadIntent(profile, id, ct);
        Assert.Equal(7, draft.Layout);
        review.RequireProposal(draft);
        Assert.Throws<IOException>(() => review.RequireProposal(draft with { Layout = 5 }));
        Assert.Throws<IOException>(() => review.RequireProposal(draft with { Layout = 10 }));
        Assert.Throws<IOException>(() => review.RequireProposal(draft with { Revision = first.Revision }));
        Assert.Throws<IOException>(() => review.RequireProposal(draft with { Accepted = true }));
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(session.Client, profile, id, ct));
        await using (var monitor = new PilotDesktopController(app, profile, false))
        {
            var shown = await monitor.RefreshAsync(true, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.ImportAsync(review, "stale", ct));
            Assert.Empty(shown.Copies);
            Assert.False(File.Exists(target));
            CheckMovedFile(source);
            if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
            {
                using var window = await LaunchWindowAsync(app, input, output, WindowProbe.SavedMove, containment, ct);
                while (!(await session.Client.GetLocalCopySnapshotAsync(id.ToString("N"), ct)).Acknowledged)
                    await Task.Delay(50, ct);
                Assert.True(window.CloseMainWindow());
                await window.WaitForExitAsync(ct);
                Assert.Equal(0, window.ExitCode);
                Checked("desktop saved move");
            }
            else
            {
                Assert.Equal(id, await monitor.ImportAsync(review, shown.Epoch!, ct));
                while ((await monitor.RefreshAsync(true, ct)).Submitting) await Task.Delay(20, ct);
            }
        }
        Assert.False(File.Exists(source));
        CheckMovedFile(target);
        Assert.Throws<IOException>(() => BackgroundQueue.ReturnUnaccepted(pending, ct));
        Assert.Empty(BackgroundQueue.Available(ct));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await using var reopened = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var view = new PilotDesktopController(app, profile, false);
        var moved = Assert.Single((await view.RefreshAsync(true, ct)).Copies);
        Assert.Equal(id, moved.Id);
        Assert.True(moved.Move && moved.UndoEligible);
        await view.ChangeHistoryAsync(moved, ct);
        CheckMovedFile(source);
        Assert.False(File.Exists(target));
        var undone = Assert.Single((await view.RefreshAsync(true, ct)).Copies);
        Assert.True(undone.RedoEligible);
        await view.ChangeHistoryAsync(undone, ct);
        Assert.False(File.Exists(source));
        CheckMovedFile(target);
        var snapshot = await LocalCopyPilot.ReadSnapshotAsync(reopened.Client, profile, id, ct);
        Assert.Equal("moved", snapshot.Receipt?.Reason);
        Assert.Equal(1, snapshot.ReceiptCount);
        Assert.True(snapshot.Acknowledged);
        Assert.Equal(hash, Fingerprint(archive));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        Assert.Empty(store.Available());
        UpdateTransferCheckpoint.Verify(SumaFilePaths.DataDirectory, ct);
        Assert.Equal(hash, Fingerprint(archive));
    }
}
