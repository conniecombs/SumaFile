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
    public void NothingIsAskedWhenNoTransferIsRunningOrWaiting()
    {
        Assert.Null(UpdateInstallGuard.ConfirmText(0, 0));
        Assert.Null(UpdateInstallGuard.ConfirmText(-1, 0));
    }

    [Theory]
    [InlineData(1, 0, "1 transfer is running. ")]
    [InlineData(3, 0, "3 transfers are running. ")]
    [InlineData(0, 1, "1 transfer is waiting. ")]
    [InlineData(0, 4, "4 transfers are waiting. ")]
    [InlineData(2, 1, "2 transfers are running and 1 is waiting. ")]
    public void TheQuestionCountsRunningAndWaitingTransfers(int active, int queued, string start)
    {
        var text = UpdateInstallGuard.ConfirmText(active, queued);

        Assert.NotNull(text);
        Assert.StartsWith(start, text);
        Assert.Contains("closes SumaFile and stops them", text);
        Assert.Contains("offers to continue them", text);
    }
}
