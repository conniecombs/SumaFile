using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateWorkspaceCheckpointTests
{
    [Fact]
    public async Task ActualWorkspaceAndCommandsCommitTogetherAndOnlyTheDigestTravelsWithTheOffer()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        workspace.Settings.ShortcutOverrides["file.rename"] = ["Ctrl+R"];
        workspace.Settings.CommandSurface.ContextMenus[ContextMenuLayout.File] =
            [ContextMenuLayoutEntry.PluginGroup("example.inspector")];
        workspace.SetFileListView(PaneId.Primary, "tiles");
        var calls = ipc.UpdateDbSettingsCalls;
        var closed = false;
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, 0), () => false,
            () => Task.FromResult(new string('c', 64)),
            async () => await UpdateWorkspaceCheckpoint.SaveAsync(workspace, default), () => closed = true);
        var offer = new UpdateOffer("2.0.0", null, "https://example.invalid", new string('b', 64), 1024);
        Assert.Throws<InvalidOperationException>(() => handoff.ForInstallation(offer));
        Assert.Null(await handoff.PrepareAsync());
        Assert.Equal(calls + 1, ipc.UpdateDbSettingsCalls);
        Assert.Equal(workspace.CurrentPath, ipc.Settings["lastPath"]);
        Assert.Contains("tiles", ipc.Settings[WorkspaceLayout.SettingsKey]);
        Assert.Contains("example.inspector", ipc.Settings[CommandSurfaceLayout.SettingsKey]);
        Assert.Contains("Ctrl", ipc.Settings[KeyboardShortcutMap.SettingsKey]);
        var checkedOffer = handoff.ForInstallation(offer);
        var values = await ipc.GetDbSettingsAsync(UpdateProfileSettings.Keys.ToArray());
        Assert.Equal(offer with { ProfileSha256 = UpdateWorkspaceCheckpoint.Digest(values), TransfersSha256 = new string('c', 64) }, checkedOffer);
        var wire = JsonSerializer.Serialize(checkedOffer);
        Assert.Contains("profileSha256", wire);
        Assert.Contains("transfersSha256", wire);
        Assert.DoesNotContain("example.inspector", wire);
        Assert.DoesNotContain("workspace-layout", wire);
        await workspace.SaveUiSettingsAsync();
        Assert.Equal(calls + 1, ipc.UpdateDbSettingsCalls);
        workspace.SetFileListView(PaneId.Primary, "details");
        Assert.Contains("changed", await handoff.CloseAfterLaunchAsync());
        Assert.False(closed);
    }

    [Theory]
    [InlineData(WorkspaceLayout.SettingsKey, """{"version":3,"primary":{"path":"test"}}""")]
    [InlineData(WorkspaceLayout.SettingsKey, """{"version":2,"primary":{"path":"test","tabs":[null]}}""")]
    [InlineData(WorkspaceLayout.SettingsKey, """{"version":2,"primary":{"path":"test","future":true}}""")]
    [InlineData(WorkspaceLayout.SettingsKey, """{"version":3,"version":2,"primary":{"path":"test"}}""")]
    [InlineData(WorkspaceProfilesDocument.SettingsKey, """{"version":1,"profiles":[null]}""")]
    [InlineData(WorkspaceProfilesDocument.SettingsKey, """{"version":1,"profiles":[{"id":"a","name":"x","layout":{"version":4,"primary":{"path":"a"}}}]}""")]
    [InlineData(SavedWorkspaceLayoutsDocument.SettingsKey, """{"version":99,"layouts":[]}""")]
    [InlineData(CommandSurfaceLayout.SettingsKey, """{"version":3,"primaryToolbar":[]}""")]
    [InlineData(KeyboardShortcutMap.SettingsKey, "{")]
    public async Task InvalidExistingDocumentsAreNotOverwrittenByStartupDefaults(string key, string raw)
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings.Add(key, raw);
        var backend = new FileOperationService(ipc);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateWorkspaceCheckpoint.PrepareAsync(backend, () => [("lastPath", "new")], default));
        Assert.Equal(raw, Assert.Single(ipc.Settings).Value);
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
    }

    [Theory]
    [InlineData(WorkspaceProfilesDocument.SettingsKey)]
    [InlineData(WorkspaceLayout.SettingsKey)]
    [InlineData(CommandSurfaceLayout.SettingsKey)]
    [InlineData("theme")]
    public async Task ConcurrentEditAbortsTheEntireBatchAndDoesNotMarkAnythingSaved(string key)
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.BeforeSettingsUpdate = _ => ipc.Settings[key] = "newer";
        await Assert.ThrowsAsync<IOException>(() =>
            UpdateWorkspaceCheckpoint.PrepareAsync(backend, () => [("lastPath", "a"), ("theme", "dark")], default));
        Assert.Equal("newer", Assert.Single(ipc.Settings).Value);
        Assert.Empty(WorkspaceSettingsStore.LastSaved(backend));
    }

    [Theory]
    [InlineData("home", false)]
    [InlineData("home", true)]
    [InlineData("custom", false)]
    [InlineData("custom", true)]
    public async Task StartupTracksThePreviousLayoutWithoutApplyingIt(string start, bool changedSinceStartup)
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings["startLocation"] = start;
        ipc.Settings["customPath"] = @"C:\Users\test\Desktop";
        var old = new WorkspaceLayout { Primary = new() { Path = @"R:\Previous session" } };
        ipc.Settings[WorkspaceLayout.SettingsKey] = JsonSerializer.Serialize(old);
        var service = new FileOperationService(ipc);
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), service);
        await workspace.InitializeAsync();
        Assert.Equal(start == "custom" ? @"C:\Users\test\Desktop" : @"C:\Users\test", workspace.Active.Path);

        if (changedSinceStartup)
        {
            old.Primary.Path = @"R:\Another window";
            var latest = JsonSerializer.Serialize(old);
            ipc.Settings[WorkspaceLayout.SettingsKey] = latest;
            await WorkspaceSettingsStore.LoadAsync(service, default); // Reload preferences without restoring tabs.
            await Assert.ThrowsAsync<IOException>(() => UpdateWorkspaceCheckpoint.SaveAsync(workspace, default));
            Assert.Equal(latest, ipc.Settings[WorkspaceLayout.SettingsKey]);
        }
        else
        {
            var saved = await UpdateWorkspaceCheckpoint.SaveAsync(workspace, default);
            Assert.True(saved.IsCurrent());
            var json = ipc.Settings[WorkspaceLayout.SettingsKey];
            Assert.Equal(workspace.Active.Path, JsonSerializer.Deserialize<WorkspaceLayout>(json!)!.Primary.Path);
            Assert.Equal(workspace.Active.Path, ipc.Settings["lastPath"]);
        }
    }

    [Fact]
    public async Task StaleWindowCannotReplaceAnAlreadyChangedSetting()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        WorkspaceSettingsStore.RecordSaved(backend, [("theme", "system")]);
        ipc.Settings.Add("theme", "light");
        await Assert.ThrowsAsync<IOException>(() =>
            UpdateWorkspaceCheckpoint.PrepareAsync(backend, () => [("theme", "dark")], default));
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
    }

    [Fact]
    public async Task IndependentWindowValidatesLegacyAndCurrentDocumentsWithoutRewritingTheOwnersTabs()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc))
            { InitialWindowLayout = new() };
        var layout = new WorkspaceLayout { Version = 1, Primary = new() { Path = @"R:\Café" } };
        ipc.Settings[WorkspaceLayout.SettingsKey] = JsonSerializer.Serialize(layout);
        ipc.Settings[WorkspaceProfilesDocument.SettingsKey] = new WorkspaceProfilesDocument
            { Profiles = [new() { Name = "Local", Id = "a", Layout = layout }] }.ToJson();
        ipc.Settings[SavedWorkspaceLayoutsDocument.SettingsKey] = new SavedWorkspaceLayoutsDocument
            { Layouts = [new() { Name = "Old", Id = "b", Layout = layout }] }.ToJson();
        ipc.Settings[KeyboardShortcutMap.SettingsKey] = """{"file.rename":"Ctrl+R"}""";
        ipc.Settings[CommandSurfaceLayout.SettingsKey] = """{"version":1,"primaryToolbar":[{"id":"rename"}]}""";
        var before = ipc.Settings.ToArray();
        var saved = await UpdateWorkspaceCheckpoint.SaveAsync(workspace, default);
        Assert.True(saved.IsCurrent());
        Assert.Equal(before, ipc.Settings.ToArray());
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
    }

    [Theory]
    [InlineData(null, "5120aaa44db5fe13396947fea3aaf55d871aeaf0dfe4234f56c86b2816ae2918")]
    [InlineData("", "5b9908f25809efd104f5fa828ee7988bb73629ac6b1120cc4853d8df8b0dfaea")]
    [InlineData(@"R:\Café\📁", "1f239ce92cd3c930e08907e367937a919f49a81a6979dd231214d5c8255873dc")]
    public void DigestMatchesTheRustService(string? path, string expected)
    {
        var values = UpdateProfileSettings.Keys.ToDictionary(key => key, key => key == "lastPath" ? path : null);
        Assert.Equal(expected, UpdateWorkspaceCheckpoint.Digest(values));
    }
}
