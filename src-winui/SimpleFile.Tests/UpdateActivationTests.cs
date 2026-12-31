using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

// This suite changes process environment variables. Serialize with
// the other tests that launch services and disposable windows.
[Collection("Writer mode")]
public sealed class UpdateActivationTests
{
    private const string Variable = "SUMAFILE_SETUP_ACTIVATION";
    private static string InstalledService => Path.Combine(AppContext.BaseDirectory, "simplefile-service.exe");

    private static UpdateActivation? Take(string? token, params string[] options)
    {
        var previous = Environment.GetEnvironmentVariable(Variable);
        try
        {
            Environment.SetEnvironmentVariable(Variable, token);
            var activation = UpdateActivation.Take(["SumaFile.exe", .. options]);
            Assert.Null(Environment.GetEnvironmentVariable(Variable));
            return activation;
        }
        finally { Environment.SetEnvironmentVariable(Variable, previous); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("12345678-abcd-1234-abcd-123456789012")]
    [InlineData(" abcdef0123456789abcdef0123456789")]
    [InlineData("abcdef0123456789abcdef0123456789.Ready")]
    [InlineData(@"Local\SumaFile.Other")]
    public void RejectsMalformedOrMissingChallenge(string? value) => Assert.Null(Take(value));

    [Theory]
    [InlineData("--verify-setup-readers")]
    [InlineData("--background-transfers")]
    [InlineData("--copy-pilot")]
    [InlineData("--engine-explorer")]
    [InlineData("--shell-menu")]
    public void AlternateLaunchConsumesChallengeWithoutResponding(string option) =>
        Assert.Null(Take(Guid.NewGuid().ToString("N"), option));

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("extra:field")]
    public void DamagedCheckpointCannotBecomeAPortableLaunch(string checkpoint)
    {
        var activation = Assert.IsType<UpdateActivation>(Take($"{Guid.NewGuid():N}:{checkpoint}"));
        Assert.Throws<InvalidDataException>(() => activation.VerifyBeforeStartup("unused", default));
        Assert.Throws<InvalidDataException>(() => activation.VerifyBeforeStartup(null, default));
        Assert.IsType<UpdateActivation>(Take(Guid.NewGuid().ToString("N"))).VerifyBeforeStartup(null, default);
    }

    [Fact]
    public void InvalidCheckedLaunchCannotFallBackToAnotherWriter()
    {
        var checkpoint = new string('a', 128);
        Assert.Throws<InvalidDataException>(() => Take("bad:" + checkpoint));
        Assert.Throws<InvalidDataException>(() => Take($"{Guid.NewGuid():N}:{checkpoint}", "--background-transfers"));
    }

    [Fact]
    public void InterruptedSetupBlocksLaunchAndReleasesTheRepairGate()
    {
        var root = Directory.CreateTempSubdirectory("setup gate # ").FullName;
        var pending = Path.Combine(root, "SumaFile.Setup.pending");
        void Refused()
        {
            var failure = Assert.Throws<IOException>(() => WriterModeGate.EnterInstallation(Path.Combine(root, ".")));
            Assert.Contains("signed SumaFile Setup", failure.Message);
            using var repair = new Mutex(false, FileRevision.InstallationKey(root), out var created);
            Assert.True(created);
        }
        try
        {
            Directory.CreateDirectory(pending);
            Refused();
            Directory.Delete(pending);
            File.WriteAllText(pending, "unexpected");
            Refused();
            Assert.Equal("unexpected", File.ReadAllText(pending));
            File.Delete(pending);
            using var admitted = WriterModeGate.EnterInstallation(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void StartupRefusesStaleConsentAndPreservesTheLatestUserWrites()
    {
        const string variable = "SIMPLEFILE_APP_DATA_DIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        var root = Directory.CreateTempSubdirectory("activation # ").FullName;
        try
        {
            Environment.SetEnvironmentVariable(variable, root);
            var metadata = Path.Combine(root, "legacy.db");
            using (var db = new LocalDatabase(metadata))
                db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)");
            string Current() => UpdateSettingsCheckpoint.Digest(metadata, default)
                + UpdateTransferCheckpoint.Capture(root, default);
            UpdateActivation Start(string snapshot) =>
                Assert.IsType<UpdateActivation>(Take($"{Guid.NewGuid():N}:{snapshot}"));

            var original = Current();
            Start(original).VerifyBeforeStartup(metadata, default);
            using (var db = new LocalDatabase(metadata))
                db.Execute(@"INSERT INTO settings VALUES('lastPath','R:\after')");
            var changed = Current();
            Assert.NotEqual(original, changed);
            var latest = File.ReadAllBytes(metadata);
            Assert.Throws<InvalidDataException>(() => Start(original).VerifyBeforeStartup(metadata, default));
            var wrongTransfers = changed[..64] + new string('0', 64);
            Assert.Throws<InvalidDataException>(() => Start(wrongTransfers).VerifyBeforeStartup(metadata, default));
            Start(changed).VerifyBeforeStartup(metadata, default);
            Assert.Equal(latest, File.ReadAllBytes(metadata));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void FirstResultWinsEvenIfStartupAndCloseOverlap(bool connected, bool installed, bool closed)
    {
        var token = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\SumaFile.SetupActivation.v1.{token}.Ready");
        using var failed = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\SumaFile.SetupActivation.v1.{token}.Failed");
        var activation = Assert.IsType<UpdateActivation>(Take(token));
        if (closed) activation.Failed();
        activation.Connected(installed ? InstalledService : Path.Combine(AppContext.BaseDirectory,
            "other", "simplefile-service.exe"), connected);
        var success = !closed && installed && connected;
        Assert.Equal(success, ready.WaitOne(0));
        Assert.Equal(!success, failed.WaitOne(0));

        activation.Failed();
        activation.Connected(InstalledService, true);
        Assert.False(ready.WaitOne(0));
        Assert.False(failed.WaitOne(0));
    }

    [Fact]
    public void SetupCanExitBeforeTheDesktopIsReady()
    {
        var token = Guid.NewGuid().ToString("N");
        var activation = Assert.IsType<UpdateActivation>(Take(token));
        activation.Connected(InstalledService, true);
        using var late = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\SumaFile.SetupActivation.v1.{token}.Failed");
        activation.Failed();
        Assert.False(late.WaitOne(0));
    }
}
