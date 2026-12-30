using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

// This suite changes one process environment variable. Serialize with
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
