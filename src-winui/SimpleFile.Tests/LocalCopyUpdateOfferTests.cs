using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckedUpdateOfferRefusesDriftOverTheOrdinaryPipe(bool withdraw)
    {
        var fixture = new ProfileFixture();
        var path = Path.Combine(fixture.Root, "local-update.json");
        const string version = "0.65535.0";
        const string url = "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_0.65535.0_x64-winui-setup.exe";
        void Publish(bool ready, char digest)
        {
            var package = new { url, sha256 = new string(digest, 64), size = 17, signature = Convert.ToBase64String(new byte[64]) };
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new
            {
                version, channel = "beta", install_ready = ready,
                platforms = new Dictionary<string, object> { ["windows-x86_64"] = package },
            }));
        }

        Publish(true, 'a');
        await WithOrdinaryServiceAsync(fixture, async (client, ct) =>
        {
            var check = Assert.IsType<UpdateInfo>(await client.CheckForUpdateAsync(ct));
            Assert.Equal(version, check.Version);
            Assert.Equal(url, check.Url);
            Assert.Equal(17UL, check.Size);
            // The test service is uninstalled. Force the stale request over
            // the real pipe to prove the service independently refuses it.
            check.Installable = true;
            var offer = Assert.IsType<UpdateOffer>(UpdateInstallGuard.Capture(check));
            Publish(!withdraw, withdraw ? 'a' : 'b');
            var error = await Assert.ThrowsAsync<IpcException>(() => client.InstallUpdateAsync(offer, ct));
            Assert.Contains(withdraw ? "not available for automatic installation" : "update changed", error.Message);
        });
    }
}
