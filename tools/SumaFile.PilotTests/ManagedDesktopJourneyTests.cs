using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public async Task ManagedTransactionJourneyKeepsPausedCopyBeyondRecentHistory()
    {
        using var setup = new ManagedSetup();
        await PauseManagedCopyAsync(setup);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var root = setup.Build.Root;
        await using var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var operation = setup.Held.ToString("N");
        var old = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 1, ct);
        Assert.Equal(operation, Assert.Single(old.ActiveOperations!));
        for (var i = 0; i < 65; i++)
        {
            var name = $"later-{i}.txt";
            var receipt = await LocalCopyPilot.SubmitAsync(peer.Client, f.Profile, f.Reserve(name), ct);
            Assert.Equal("published", receipt.Reason);
        }
        var cursor = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 1, ct);
        Assert.Equal(196, cursor.HighWater);
        Assert.Equal(operation, Assert.Single(cursor.ActiveOperations!));
        var prior = await peer.Client.GetLocalCopyPageAsync(peer.Epoch, 0, old.HighWater, 1, ct);
        Assert.Null(prior.ActiveOperations);

        await using (var safe = new PilotDesktopController(root, f.Profile, safeMode: true))
        {
            var before = await safe.RefreshAsync(true, ct);
            var paused = Assert.Single(before.Copies, row => row.Id == setup.Held);
            Assert.True(paused.Pause?.Paused);
            Assert.False(paused.CanControl);
        }
        await using var reopened = new PilotDesktopController(root, f.Profile, safeMode: false);
        var state = await reopened.RefreshAsync(true, ct);
        Assert.Equal(64, state.Copies.Count(row => row.UndoEligible));
        var running = Assert.Single(state.Copies, row => row.Active);
        Assert.Equal(setup.Held, running.Id);
        Assert.True(running.Pause?.Paused);
        await reopened.ControlAsync(running, false, ct);
        // A snapshot may see publication one refresh before replay sees its
        // terminal event. Wait for the acknowledged projection and its Undo.
        while (!(await reopened.RefreshAsync(false, ct)).Copies.Any(row => row.Id == setup.Held && row.UndoEligible))
            await Task.Delay(20, ct);
        Assert.Equal(Hash(f.Input("active.txt")), Hash(f.Output("active.txt")));
        var settled = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
        Assert.Empty(settled.ActiveOperations!);
        Assert.Equal(198, settled.HighWater);
        f.CheckHistory(66, 66);
    }

    [Fact]
    public async Task ManagedTransactionJourneyRestoresPinnedPanesAndFencesDesktopCommands()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var root = setup.Build.Root;
        var ct = setup.Ct;
        var first = f.Reserve("first.txt");
        File.WriteAllText(f.Input("next.txt"), "next copy");
        await using (var owner = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            await OpenManagedAdmission(owner.Client, ct);
            await LocalCopyPilot.SubmitAsync(owner.Client, f.Profile, first, ct);
        }
        SeedPinnedBackup(f, first);
        var commands = new SavedCommands(f);
        var workspace = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName);
        var damaged = Hash(workspace);
        var backup = Hash(workspace + ".bak");
        PilotCopy previous;
        PilotFile file;
        await using (var desktop = new PilotDesktopController(root, f.Profile, safeMode: false))
        {
            var before = await desktop.RefreshAsync(true, ct);
            Assert.True(before.FromBackup);
            previous = Assert.Single(before.Copies);
            Assert.True(previous.UndoEligible);
            file = Assert.Single(before.Input.Files, item => item.Name == "next.txt");
            Assert.True(before.CanStart(file));
        }
        await CheckReadOnlyDesktopAsync(setup, f, file, previous, offline: false);

        // Leave the engine alive with its admission frozen by the coordinator.
        // A new window may browse offline, but neither desktop nor Explorer
        // may join the engine or turn a previously enabled command into a job.
        await InterruptAsync(setup, setup.Request(), "Draining");
        var endpoint = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(f.Profile, setup.Build.Digest));
        using (var explorer = new PilotGeneration(root))
            Assert.Throws<IOException>(() => PilotExplorerParticipant.Join(f.Profile, explorer, endpoint));
        await using (var late = new PilotDesktopController(root, f.Profile, safeMode: false))
            await Assert.ThrowsAsync<IOException>(() => late.RefreshAsync(true, ct));
        Assert.Throws<IOException>(() => PilotDesktopController.Reserve(f.Profile, file));
        await CheckReadOnlyDesktopAsync(setup, f, file, previous, offline: true);
        Assert.Equal(PilotPhase.Deferred, (await setup.Install.RecoverAsync(setup.Build)).Phase);

        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(setup.Candidate.Digest, state.Selected.Digest);
        commands.Check();
        await setup.LaunchAsync(f);
        await using (var owner = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
            await OpenManagedAdmission(owner.Client, ct);
        await CheckReadOnlyDesktopAsync(setup, f, file, previous, offline: false);
        Assert.Equal(damaged, Hash(workspace));
        Assert.Equal(backup, Hash(workspace + ".bak"));
        Assert.Single(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));

        await using var current = new PilotDesktopController(root, f.Profile, safeMode: false);
        var restored = await current.RefreshAsync(true, ct);
        Assert.True(restored.FromBackup);
        Assert.NotEqual(previous.Epoch, restored.Epoch);
        Assert.True(Assert.Single(restored.Copies).UndoEligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => current.ChangeHistoryAsync(previous, ct));

        // A new submission persists the recovered layout with a new job ID.
        // It must preserve the good backup instead of rotating the damaged file.
        await current.StartAsync(Assert.Single(restored.Input.Files, item => item.Name == file.Name), ct);
        while ((await current.RefreshAsync(false, ct)).Submitting) await Task.Delay(20, ct);
        var saved = PilotWorkspaceCheckpoint.Load(f.Profile);
        Assert.False(saved.FromBackup);
        Assert.Equal(backup, Hash(workspace + ".bak"));
        Assert.Equal(2, saved.OperationIds.Length);
        Assert.Equal(first, saved.OperationIds[1]);
        Assert.Equal(Hash(f.Input(file.Name)), Hash(f.Output(file.Name)));
        Assert.Equal(Hash(f.Input("first.txt")), Hash(f.Output("first.txt")));
        f.CheckHistory(2, 2);
        CheckPinnedPanes(f, saved);
        commands.Check();
    }

    private static async Task CheckReadOnlyDesktopAsync(ManagedSetup setup, ProfileFixture f,
        PilotFile file, PilotCopy previous, bool offline)
    {
        var ct = setup.Ct;
        var history = Path.Combine(f.Profile, "copy-history.db");
        var before = Hash(history);
        await using var readOnly = new PilotDesktopController(setup.Build.Root, f.Profile, safeMode: true, offline: offline);
        var state = await readOnly.RefreshAsync(true, ct);
        Assert.True(state.SafeMode && state.Input.Available && state.Output.Available);
        Assert.Contains(file, state.Input.Files);
        Assert.False(state.CanStart(file));
        if (offline)
        {
            Assert.True(state.Frozen);
            Assert.Empty(state.Copies);
        }
        else
        {
            var row = Assert.Single(state.Copies);
            Assert.Equal(previous.Id, row.Id);
            Assert.True(state.FromBackup);
            Assert.False(row.UndoEligible || row.RedoEligible || row.CanControl);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => readOnly.StartAsync(file, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => readOnly.ChangeHistoryAsync(previous, ct));
        Assert.False(File.Exists(f.Output(file.Name)));
        Assert.Equal(before, Hash(history));
    }

    private static void SeedPinnedBackup(ProfileFixture f, Guid first)
    {
        var input = Path.Combine(f.Root, "input");
        var output = Path.Combine(f.Root, "output");
        var layout = new WorkspaceLayout
        {
            DualPaneEnabled = true, ActivePane = PaneId.Secondary,
            Primary = new()
            {
                Path = input, ActiveTabId = "source", View = "tiles",
                Tabs = [new() { Id = "pin", Path = output, Pinned = true }, new() { Id = "source", Path = input }],
            },
            Secondary = new()
            {
                Path = output, ActiveTabId = "target",
                Tabs = [new() { Id = "target", Path = output, Pinned = true }],
            },
        };
        PilotWorkspaceCheckpoint.Save(f.Profile, layout, [first]);
        PilotWorkspaceCheckpoint.Save(f.Profile, layout, [first]);
        File.WriteAllBytes(Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName), [1, 2, 3]);
        CheckPinnedPanes(f, PilotWorkspaceCheckpoint.Load(f.Profile));
    }

    private static void CheckPinnedPanes(ProfileFixture f, PilotWorkspaceCheckpoint checkpoint)
    {
        var layout = Assert.IsType<WorkspaceLayout>(checkpoint.Layout);
        Assert.True(layout.DualPaneEnabled);
        Assert.Equal(PaneId.Secondary, layout.ActivePane);
        Assert.Equal("tiles", layout.Primary.View);
        Assert.Equal(Path.Combine(f.Root, "input"), layout.Primary.Path);
        Assert.Equal(Path.Combine(f.Root, "output"), layout.Secondary.Path);
        Assert.Equal([layout.Secondary.Path, layout.Primary.Path], layout.Primary.Tabs.Select(tab => tab.Path));
        Assert.True(layout.Primary.Tabs[0].Pinned);
        Assert.Equal(layout.Primary.Tabs[1].Id, layout.Primary.ActiveTabId);
        Assert.True(Assert.Single(layout.Secondary.Tabs).Pinned);
    }
}
