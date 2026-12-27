using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateInstallGuardTests
{
    private static UpdateInfo Installable() => new()
    {
        Installable = true,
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
        update.Size = 5;
        Assert.Equal(new UpdateOffer("v2.3.4", channel,
            "https://example.invalid/SumaFile_2.3.4_x64-winui-setup.exe", new string('A', 64), 2048), offer);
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
            () => { if (++saved == 1) queued++; return Task.CompletedTask; }, () => closed++);
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.Equal(0, saved);
        queued = 0;
        Assert.NotNull(await handoff.PrepareAsync());
        Assert.Equal(1, saved);
        queued = 0;
        Assert.Null(await handoff.PrepareAsync());
        queued = 1;
        Assert.NotNull(handoff.CloseAfterLaunch());
        queued = 0;
        var activity = work.Begin("Checksum");
        activity.Cancel();
        Assert.NotNull(handoff.CloseAfterLaunch());
        Assert.Equal(0, closed);
        work.Finish(activity);
        Assert.Null(handoff.CloseAfterLaunch());
        Assert.Equal(1, closed);
        work.Finish(settings);
    }

    [Fact]
    public async Task FailedSaveStopsTheUpdateBeforeLaunch()
    {
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, 0), () => false,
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
            () => Task.CompletedTask, () => Assert.Fail("Unexpected close"));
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
            async () => { await Task.Yield(); reconnected = ++saved == 1; }, () => closed++);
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
        Assert.NotNull(handoff.CloseAfterLaunch());
        Assert.Equal(0, closed);
        active = 0;
        Assert.Null(handoff.CloseAfterLaunch());
        Assert.Equal(1, closed);
    }
}
