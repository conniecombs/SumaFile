using SimpleFile.Core;
using SimpleFile.Ipc;
using System.Text.Json;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateInstallGuardTests
{
    private static UpdateInfo Installable() => new()
    {
        Installable = true,
        InstallationSha256 = new string('f', 64),
        Version = "v2.3.4",
        Channel = "stable",
        Url = "https://example.invalid/SumaFile_2.3.4_x64-winui-setup.exe",
        Sha256 = new string('A', 64),
        Size = 2048
    };

    [Theory]
    [InlineData(null)]
    [InlineData("stable")]
    public void OfferKeepsTheExactCheckedValuesAcrossConfirmation(string? channel)
    {
        var update = Installable();
        update.Channel = channel;
        var offer = UpdateInstallGuard.Capture(update);
        update.Version = "v2.4.0";
        update.Channel = "preview";
        update.Url = null;
        update.Sha256 = new string('b', 64);
        update.InstallationSha256 = null;
        update.Size = 5;
        Assert.Equal(new UpdateOffer("v2.3.4", channel,
            "https://example.invalid/SumaFile_2.3.4_x64-winui-setup.exe", new string('A', 64), 2048)
            { InstallationSha256 = new string('f', 64) }, offer);
    }

    [Fact]
    public void InstallationProofTravelsFromTheResultToTheCheckedCommand()
    {
        // IPC results use snake_case. Command parameters use camelCase.
        var checkedUpdate = JsonSerializer.Deserialize<UpdateInfo>("""
            {"installable":true,"installation_sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
             "version":"2.3.4","url":"https://example.invalid/update.exe","size":42,
             "sha256":"123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0"}
            """)!;
        var offer = Assert.IsType<UpdateOffer>(UpdateInstallGuard.Capture(checkedUpdate));
        var wire = JsonSerializer.SerializeToElement(offer with { TransfersSha256 = new string('a', 64) });
        Assert.Equal(checkedUpdate.InstallationSha256, wire.GetProperty("installationSha256").GetString());
        Assert.Equal(new string('a', 64), wire.GetProperty("transfersSha256").GetString());
        Assert.False(wire.TryGetProperty("installation_sha256", out _));
    }

    [Fact]
    public void IncompleteOrNonInstallableReleasesOnlyOfferTheDownloadPage()
    {
        static void Reject(Action<UpdateInfo> change)
        {
            var update = Installable();
            change(update);
            Assert.Null(UpdateInstallGuard.Capture(update));
        }

        Reject(update => update.Installable = false);
        Reject(update => update.InstallationSha256 = null);
        Reject(update => update.InstallationSha256 = new string('c', 63));
        Reject(update => update.InstallationSha256 = new string('C', 64));
        Reject(update => update.InstallationSha256 = new string('z', 64));
        Reject(update => update.Version = " ");
        Reject(update => update.Channel = "");
        Reject(update => update.Url = null);
        Reject(update => update.Url = "setup.exe");
        Reject(update => update.Url = "http://example.invalid/setup.exe");
        Reject(update => update.Sha256 = null);
        Reject(update => update.Sha256 = new string('a', 63));
        Reject(update => update.Sha256 = new string('x', 64));
        Reject(update => update.Size = null);
        Reject(update => update.Size = 0);
        Reject(update => update.Size = ulong.MaxValue);
    }

    [Fact]
    public void OnlyKnownIdleCountsPermitAnUpdate()
    {
        Assert.Null(UpdateInstallGuard.TransferBlock(0, 0));
        Assert.NotNull(UpdateInstallGuard.TransferBlock(-1, 0));
        Assert.NotNull(UpdateInstallGuard.TransferBlock(0, -1));
    }

    [Theory]
    [InlineData(1, 0, "1 transfer is running. ")]
    [InlineData(3, 0, "3 transfers are running. ")]
    [InlineData(0, 1, "1 transfer is waiting. ")]
    [InlineData(0, 4, "4 transfers are waiting. ")]
    [InlineData(2, 1, "2 transfers are running and 1 is waiting. ")]
    public void BlockCountsRunningAndWaitingTransfers(int active, int queued, string start)
    {
        var text = UpdateInstallGuard.TransferBlock(active, queued);

        Assert.NotNull(text);
        Assert.StartsWith(start, text);
        Assert.Contains("Finish or cancel transfers", text);
    }

    [Fact]
    public async Task RechecksAfterSavingAndDownloadingBeforeVoluntaryShutdown()
    {
        int queued = 1, saved = 0, closed = 0;
        using var work = new UtilityOperationRegistry();
        var settings = work.Begin("Settings");
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, queued), () => work.HasOtherOperations(settings),
            () => Task.FromResult(new string('c', 64)),
            () => { if (++saved == 1) queued++; return SavedWorkspace(); }, () => closed++);
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.Equal(0, saved);
        queued = 0;
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.Equal(1, saved);
        queued = 0;
        Assert.Null(await handoff.PrepareAsync());
        queued = 1;
        Assert.NotNull(await handoff.CloseAfterLaunchAsync());
        queued = 0;
        var activity = work.Begin("Checksum");
        activity.Cancel();
        Assert.NotNull(await handoff.CloseAfterLaunchAsync());
        Assert.Equal(0, closed);
        work.Finish(activity);
        Assert.Null(await handoff.CloseAfterLaunchAsync());
        Assert.Equal(1, closed);
        work.Finish(settings);
    }

    [Fact]
    public async Task FailedSaveStopsTheUpdateBeforeLaunch()
    {
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, 0), () => false,
            () => Task.FromResult(new string('c', 64)),
            () => throw new IOException("Save failed"), () => Assert.Fail("Unexpected close"));
        await Assert.ThrowsAsync<IOException>(handoff.PrepareAsync);
    }

    [Fact]
    public async Task OnlyTheExactSettingsOperationMayBeExcludedFromTheHandoff()
    {
        using var work = new UtilityOperationRegistry();
        var old = work.Begin("Settings");
        var current = work.Begin("Settings");
        Assert.True(old.IsCancellationRequested);
        var update = new WindowHandoff(HandoffTarget.Update, () => (0, 0), () => work.HasOtherOperations(current),
            () => Task.FromResult(new string('c', 64)),
            SavedWorkspace, () => Assert.Fail("Unexpected close"));
        Assert.NotNull(await update.PrepareAsync());
        work.Finish(old);
        Assert.Null(await update.PrepareAsync());
        Assert.True(work.HasOtherOperations());
        work.Finish(current);
        Assert.False(work.HasOtherOperations());
    }

    [Fact]
    public async Task BackgroundSwitchRequiresCurrentWorkspaceAndIdleCountsThroughClose()
    {
        int active = -1, queued = 0, saved = 0, closed = 0;
        bool reconnected = false;
        var handoff = new WindowHandoff(HandoffTarget.BackgroundTransfers, () => (active, queued), () => reconnected,
            () => throw new InvalidOperationException("Background activation must not run the Setup check."),
            async () => { await Task.Yield(); reconnected = ++saved == 1; return null; }, () => closed++);
        Assert.NotNull(await handoff.PrepareAsync());
        active = 0;
        queued = 1;
        Assert.Contains("switching", await handoff.PrepareAsync());
        Assert.Equal(0, saved);
        queued = 0;
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.True(reconnected);
        reconnected = false;
        Assert.Null(await handoff.PrepareAsync());
        active = 1;
        Assert.NotNull(await handoff.CloseAfterLaunchAsync());
        Assert.Equal(0, closed);
        active = 0;
        Assert.Null(await handoff.CloseAfterLaunchAsync());
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task TransferReadinessIsRequiredBeforeSavingAndClosingAndMayChangeDuringInspection()
    {
        int attempts = 0, saves = 0, closes = 0, queued = 0;
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, queued), () => false, async () =>
        {
            await Task.Yield();
            if (++attempts is 1 or 4) throw new InvalidDataException("Bad transfer catalog");
            if (attempts == 2) queued++;
            return new string('c', 64);
        }, () => { saves++; return SavedWorkspace(); }, () => closes++);
        Assert.Equal(UpdateTransferCheckpoint.Unavailable, await handoff.PrepareAsync());
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.Equal(0, saves);
        queued = 0;
        Assert.Null(await handoff.PrepareAsync());
        Assert.Equal(1, saves);
        Assert.Equal(UpdateTransferCheckpoint.Unavailable, await handoff.CloseAfterLaunchAsync());
        Assert.Equal(0, closes);
    }

    private static Task<UpdateWorkspaceCheckpoint?> SavedWorkspace() =>
        Task.FromResult<UpdateWorkspaceCheckpoint?>(new(new string('a', 64), () => true));
}
