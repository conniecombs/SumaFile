using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private const string SetupVersion = "0.65535.0";
    private const string SetupUrl = "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_0.65535.0_x64-winui-setup.exe";

    private static void PublishLocalSetup(ProfileFixture fixture, bool ready, char digest)
    {
        var package = new { url = SetupUrl, sha256 = new string(digest, 64), size = 17, signature = Convert.ToBase64String(new byte[64]) };
        File.WriteAllBytes(Path.Combine(fixture.Root, "local-update.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = SetupVersion, channel = "beta", install_ready = ready,
            platforms = new Dictionary<string, object> { ["windows-x86_64"] = package },
        }));
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckedUpdateOfferRefusesDriftOverTheOrdinaryPipe(bool withdraw)
    {
        var fixture = new ProfileFixture();
        PublishLocalSetup(fixture, true, 'a');
        await WithOrdinaryServiceAsync(fixture, async (client, ct) =>
        {
            var check = Assert.IsType<UpdateInfo>(await client.CheckForUpdateAsync(ct));
            Assert.Equal(SetupVersion, check.Version);
            Assert.Equal(SetupUrl, check.Url);
            Assert.Equal(17UL, check.Size);
            // The test service is uninstalled. Force the stale request over
            // the real pipe to prove the service independently refuses it.
            check.Installable = true;
            check.InstallationSha256 = new string('f', 64);
            var offer = Assert.IsType<UpdateOffer>(UpdateInstallGuard.Capture(check));
            PublishLocalSetup(fixture, !withdraw, withdraw ? 'a' : 'b');
            var error = await Assert.ThrowsAsync<IpcException>(() => client.InstallUpdateAsync(offer, ct));
            Assert.Contains(withdraw ? "not available for automatic installation" : "update changed", error.Message);
        });
    }

    private static async Task<UpdateWorkspaceCheckpoint> SaveUpdateWorkspaceAsync(
        ISimpleFileIpc client, CancellationToken ct)
    {
        // Use fixture listings. The ordinary service saves the settings and
        // verifies the digest of all six documents before checking the publisher.
        var folders = FakeExplorerBackend.Typical();
        folders.Home = @"R:\Café\📁";
        folders.Listings[folders.Home] = new DirectoryListing { Path = folders.Home };
        var previous = new WorkspaceLayout { Primary = new() { Path = @"R:\Earlier" } };
        var json = JsonSerializer.Serialize(previous);
        await client.SetDbSettingAsync(WorkspaceLayout.SettingsKey, json, ct);
        var profiles = new WorkspaceProfilesDocument
            { Profiles = [new() { Id = "work", Name = "Work", Layout = previous }] }.ToJson();
        var layouts = new SavedWorkspaceLayoutsDocument
            { Layouts = [new() { Id = "recent", Name = "Recent", Layout = previous }] }.ToJson();
        await client.SetDbSettingAsync(WorkspaceProfilesDocument.SettingsKey, profiles, ct);
        await client.SetDbSettingAsync(SavedWorkspaceLayoutsDocument.SettingsKey, layouts, ct);

        var workspace = new ExplorerWorkspace(folders, new FileOperationService(client));
        await workspace.InitializeAsync(ct);
        workspace.Settings.ShortcutOverrides["file.rename"] = ["Ctrl+R"];
        workspace.Settings.CommandSurface.ContextMenus[ContextMenuLayout.Folder] =
            [ContextMenuLayoutEntry.PluginGroup("example.inspector")];
        var checkpoint = await UpdateWorkspaceCheckpoint.SaveAsync(workspace, ct);
        var values = await client.GetDbSettingsAsync(UpdateProfileSettings.Keys.ToArray(), ct);
        Assert.Equal(profiles, values[WorkspaceProfilesDocument.SettingsKey]);
        Assert.Equal(layouts, values[SavedWorkspaceLayoutsDocument.SettingsKey]);
        Assert.Equal(folders.Home, JsonSerializer.Deserialize<WorkspaceLayout>(values[WorkspaceLayout.SettingsKey]!)!.Primary.Path);
        Assert.Contains("Ctrl", values[KeyboardShortcutMap.SettingsKey]);
        Assert.Contains("example.inspector", values[CommandSurfaceLayout.SettingsKey]);
        Assert.Equal(checkpoint.ProfileSha256, UpdateWorkspaceCheckpoint.Digest(values));
        return checkpoint;
    }

    [LocalCopyServiceTheory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("missing-queue")]
    [InlineData("queue-changed")]
    [InlineData("current")]
    public async Task CheckedUpdateOfferBindsTheSavedProfileOverTheOrdinaryPipe(string state)
    {
        var fixture = new ProfileFixture();
        PublishLocalSetup(fixture, true, 'a');
        await WithOrdinaryServiceAsync(fixture, async (client, ct) =>
        {
            var info = Assert.IsType<UpdateInfo>(await client.CheckForUpdateAsync(ct));
            Assert.False(info.Installable);
            info.Installable = true;
            info.InstallationSha256 = new string('f', 64);
            var offer = Assert.IsType<UpdateOffer>(UpdateInstallGuard.Capture(info));
            var saved = await SaveUpdateWorkspaceAsync(client, ct);
            if (state != "missing") offer = offer with { ProfileSha256 = saved.ProfileSha256 };
            var data = Path.Combine(fixture.Root, "independent");
            var queue = new TransferQueueStore(data);
            using (queue.Reserve([fixture.Input("offline")], Path.Combine(fixture.Root, "output"), false)) { }
            if (state != "missing-queue")
                offer = offer with { TransfersSha256 = UpdateTransferCheckpoint.Capture(data, ct) };
            if (state == "queue-changed")
                using (queue.Reserve([fixture.Input("next")], Path.Combine(fixture.Root, "output"), false)) { }
            if (state == "changed") await client.SetDbSettingAsync("lastPath", "newer", ct);
            var error = await Assert.ThrowsAsync<IpcException>(() => client.InstallUpdateAsync(offer, ct));
            // A matching profile must still pass the publisher checks.
            // The local manifest has no signed generation declaration.
            if (state == "current")
                Assert.True(error.Message.Contains("not configured") ||
                    error.Message.Contains("does not confirm compatibility"), error.Message);
            else
                Assert.Contains(state switch
                {
                    "missing" => "Save the workspace",
                    "missing-queue" => "Check saved transfers",
                    "queue-changed" => "Saved transfers changed",
                    _ => "workspace or settings changed",
                }, error.Message);
            Assert.Equal(state == "changed" ? "newer" : @"R:\Café\📁", await client.GetDbSettingAsync("lastPath", ct));
        });
    }
}
