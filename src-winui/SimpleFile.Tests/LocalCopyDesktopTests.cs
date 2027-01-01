using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("catalogFull")]
    [InlineData("pendingFull")]
    [InlineData("unknownFutureLimit")]
    public void DesktopStopsNewProposalsAtCapacityWithoutFreezingExistingWork(string reason)
    {
        var file = new PilotFile("next.txt", "revision", 3);
        var state = new PilotDesktopState(new("input", [file], true, false), new("output", [], true, false),
            [], false, false, false, false, false, 1, reason);
        Assert.False(state.Frozen);
        Assert.False(state.CanStart(file));
        Assert.True((state with { CapacityBlock = null }).CanStart(file));
    }

    [Fact]
    public async Task OfflineWindowListsBothFoldersWithoutConnectingOrSubmitting()
    {
        var f = new ProfileFixture();
        try
        {
            File.WriteAllText(f.Input("in.txt"), "data");
            File.WriteAllText(f.Output("out.txt"), "other");
            var before = Directory.GetFileSystemEntries(f.Profile).Order().ToArray();
            await using var desktop = new PilotDesktopController(f.Root, f.Profile, safeMode: true, offline: true);
            var state = await desktop.RefreshAsync(true, default);
            Assert.True(state.SafeMode && state.Frozen && state.EngineId == 0);
            var file = Assert.Single(state.Input.Files);
            Assert.Equal("out.txt", Assert.Single(state.Output.Files).Name);
            Assert.False(state.CanStart(file));
            await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.StartAsync(file, default));
            Assert.Equal(before, Directory.GetFileSystemEntries(f.Profile).Order().ToArray());
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [Fact]
    public void DesktopRefusesAChangedFileOrEscapedSelectionBeforeReserving()
    {
        var f = new ProfileFixture();
        try
        {
            File.WriteAllText(f.Input("report.txt"), "original");
            var file = Assert.Single(PilotDesktopController.ListFolder(f.Profile, true, default).Files);
            File.WriteAllText(f.Input(file.Name), "different length");
            Assert.Throws<IOException>(() => PilotDesktopController.Reserve(f.Profile, file));
            Assert.Throws<InvalidDataException>(() => PilotDesktopController.Reserve(f.Profile,
                file with { Name = @"..\outside.txt" }));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue")));
            Directory.Delete(Path.Combine(f.Root, "output"));
            var missing = PilotDesktopController.ListFolder(f.Profile, false, default);
            Assert.False(missing.Available);
            Assert.False(Directory.Exists(missing.Path));
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [Fact]
    public void DesktopDistinguishesAPauseRequestFromAnObservedStopAndRejectsStaleControls()
    {
        var id = Guid.NewGuid();
        var snapshot = new LocalCopySnapshot
        {
            Epoch = "current", OperationId = id.ToString("N"), HighWater = 1, State = "accepted",
            Receipt = null, Acknowledged = false, ReceiptCount = 0,
        };
        var requested = new LocalCopyPause
        {
            Epoch = snapshot.Epoch, OperationId = snapshot.OperationId, Version = 1,
            Active = true, Requested = true, Paused = false,
        };
        PilotCopy Show(LocalCopyPause control, bool safe = false) =>
            PilotDesktopController.Present(id, snapshot, "image.jpg", null, control, safe, false);
        Assert.Equal("Pausing…", Show(requested).Status);
        Assert.Equal("Paused", Show(requested with { Paused = true }).Status);
        Assert.True(Show(requested).CanControl);
        Assert.False(Show(requested, safe: true).CanControl);
        Assert.False(Show(requested, safe: true).CanPauseOrResume);
        Assert.True(Show(requested with { Version = 62, Requested = false }).CanPauseOrResume);
        Assert.True(Show(requested with { Version = 63, Paused = true }).CanPauseOrResume);
        var exhausted = Show(requested with { Version = 64, Requested = false });
        Assert.False(exhausted.CanPauseOrResume);
        Assert.True(exhausted.CanControl);
        Assert.False(Show(requested with { Requested = false, Active = false }).CanControl);
        Assert.Throws<InvalidDataException>(() => Show(requested with { Epoch = "previous" }));
        Assert.Throws<InvalidDataException>(() => Show(requested with { OperationId = Guid.NewGuid().ToString("N") }));
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopReattachesWithoutSubmittingAndSafeModeDoesNotProjectOrAcknowledge(bool safeMode)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        var original = f.Reserve("first.bin");
        var unsubmitted = f.Reserve("waiting.bin");
        File.WriteAllText(f.Input("next.bin"), "explicit desktop copy");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await WithServiceAsync(f.Profile, original, null, async client =>
        {
            Assert.Equal("completed", (await f.Submit(client, original, "first.bin", ct)).Status);
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            var frozen = await client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(frozen.Frozen && frozen.Drained);
        }, ct, shared: true);
        PilotWorkspaceCheckpoint.Save(f.Profile, new WorkspaceLayout
        {
            DualPaneEnabled = true, Primary = new() { Path = Path.Combine(f.Root, "input") },
            Secondary = new() { Path = Path.Combine(f.Root, "output") },
        }, [unsubmitted]);
        var workspace = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName);
        var before = File.ReadAllBytes(workspace);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var owner = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            var frozen = await owner.Client.GetLocalCopyAdmissionAsync(ct);
            var open = await owner.Client.SetLocalCopyAdmissionAsync(owner.Epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            await using (var desktop = new PilotDesktopController(root, f.Profile, safeMode))
            {
                var state = await desktop.RefreshAsync(true, ct);
                Assert.Equal(owner.EngineId, state.EngineId);
                Assert.Equal("Not accepted", state.Copies.Single(c => c.Id == unsubmitted).Status);
                Assert.Equal(!safeMode, state.Copies.Single(c => c.Id == original).UndoEligible);
                var file = state.Input.Files.Single(item => item.Name == "next.bin");
                Assert.Equal(!safeMode, state.CanStart(file));
                Assert.False(state.CanStart(state.Input.Files.Single(item => item.Name == "first.bin")));
                if (safeMode)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.StartAsync(file, ct));
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        desktop.ChangeHistoryAsync(state.Copies.Single(c => c.Id == original), ct));
                    Assert.False(File.Exists(f.Output(file.Name)));
                    Assert.False(File.Exists(Path.Combine(f.Profile, "copy-history.db")));
                    Assert.Equal(before, File.ReadAllBytes(workspace));
                }
                else
                {
                    var copied = state.Copies.Single(c => c.Id == original);
                    await using (var peer = new PilotDesktopController(root, f.Profile, false))
                    {
                        var stale = (await peer.RefreshAsync(true, ct)).Copies.Single(c => c.Id == original);
                        await desktop.ChangeHistoryAsync(copied, ct);
                        Assert.False(File.Exists(f.Output("first.bin")));
                        var undone = (await desktop.RefreshAsync(true, ct)).Copies.Single(c => c.Id == original);
                        Assert.True(undone.RedoEligible);
                        Assert.False(undone.UndoEligible);
                        var fresh = await desktop.RefreshAsync(true, ct);
                        var waiting = undone with
                        {
                            History = undone.History! with { State = "needsReview", Revision = null },
                            RedoEligible = false,
                        };
                        var reviewing = fresh with { Copies = [waiting] };
                        Assert.False(reviewing.CanStart(fresh.Input.Files.Single(i => i.Name == waiting.Name)));
                        Assert.True(reviewing.CanStart(file));
                        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.ChangeHistoryAsync(stale, ct));
                        var seen = (await peer.RefreshAsync(true, ct)).Copies.Single(c => c.Id == original);
                        Assert.Equal(undone.History, seen.History);
                        await peer.ChangeHistoryAsync(seen, ct);
                    }
                    state = await desktop.RefreshAsync(true, ct);
                    var restored = state.Copies.Single(c => c.Id == original);
                    Assert.True(restored.UndoEligible);
                    Assert.False(restored.RedoEligible);
                    Assert.Equal("Restored", restored.Status);
                    Assert.Equal(Hash(f.Input("first.bin")), Hash(f.Output("first.bin")));
                    f.CheckHistory(1, 1);
                    await desktop.StartAsync(file, ct);
                    var id = PilotWorkspaceCheckpoint.Load(f.Profile).OperationIds[0];
                    do
                    {
                        await Task.Delay(30, ct);
                        state = await desktop.RefreshAsync(false, ct);
                    } while (state.Submitting);
                    Assert.Equal("Copied", state.Copies.Single(c => c.Id == id).Status);
                    Assert.Equal(Hash(f.Input(file.Name)), Hash(f.Output(file.Name)));
                    f.CheckHistory(2, 2);
                }
            }
            // Desktop disposal detaches. Another verified connection still controls the same engine.
            Assert.Equal(open, await owner.Client.GetLocalCopyAdmissionAsync(ct));
            Assert.Equal(!safeMode, (await LocalCopyPilot.ReadSnapshotAsync(owner.Client, f.Profile, original, ct)).Acknowledged);
            Assert.False(File.Exists(f.Output("waiting.bin")));
            var stopped = await owner.Client.SetLocalCopyAdmissionAsync(owner.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(stopped.Frozen && stopped.Drained);
            await owner.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }
}
