using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyUiLifetimeTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        private TimeSpan _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1000) + _elapsed;
        internal void Advance(int seconds) => _elapsed += TimeSpan.FromSeconds(seconds);
    }

    private readonly Clock _clock = new();
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-ui-lifetime-").FullName;
    private string Profile => Path.Combine(_root, "profile");
    private string Record => Path.Combine(Profile, PilotUiLifetime.FileName);
    private byte[] Key => Encoding.UTF8.GetBytes("SumaFile.ui-lifetime.v1\0" + PilotEndpoint.Identity(Profile));
    private PilotUiStatus Status => PilotUiLifetime.Status(Profile, _clock);

    public LocalCopyUiLifetimeTests() => Directory.CreateDirectory(Profile);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Hold a real child open on stdin so the launcher can pin it first.
    private static Process Start() =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        }) ?? throw new IOException("Could not start the UI lifetime test child.");

    private static async Task CloseAsync(Process process, int code)
    {
        await process.StandardInput.WriteLineAsync($"exit {code}");
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(code, process.ExitCode);
    }

    private async Task<PilotUiStatus> RunAsync(int code, bool logout = false)
    {
        using var child = Start();
        using var input = child.StandardInput;
        var launched = PilotUiLifetime.RecordLaunch(Profile, child, _clock);
        Assert.True(launched.Running);
        Assert.False(launched.CanRestart);
        Assert.Equal(child.Id, launched.Pid);
        Assert.Equal(child.StartTime.ToFileTimeUtc(), launched.Created);
        Assert.Equal(launched, Status);
        await CloseAsync(child, code);
        var result = PilotUiLifetime.RecordExit(Profile, child, logout, _clock);
        Assert.Equal(result, PilotUiLifetime.RecordExit(Profile, child, logout, _clock));
        Assert.Equal(result, Status);
        return result;
    }

    [Fact]
    public async Task OnlyObservedFatalExitsCanRequestRelaunch()
    {
        Assert.False(Status.Running || Status.CanRestart || Status.ManualOnly);
        Assert.False(File.Exists(Record));
        var clean = await RunAsync(0);
        Assert.False(clean.CanRestart || clean.LoggedOut || clean.SafeMode);
        Assert.Null(clean.CrashSignature);
        var logout = await RunAsync(19, logout: true);
        Assert.True(logout.LoggedOut);
        Assert.False(logout.CanRestart);
        Assert.Equal(0, logout.CrashCount);
        Assert.Null(logout.CrashSignature);

        var fatal = await RunAsync(19);
        Assert.Equal(19, fatal.LastExitCode);
        Assert.Equal("ui-exit-00000013", fatal.CrashSignature);
        Assert.Equal(1, fatal.CrashCount);
        Assert.True(fatal.CanRestart);
        Assert.Equal(TimeSpan.FromSeconds(1), fatal.RetryAfter);
        _clock.Advance(1);
        Assert.Equal(TimeSpan.Zero, Status.RetryAfter);
        Assert.False((await RunAsync(0)).CanRestart);
        _clock.Advance(300);
        Assert.Equal(0, Status.CrashCount);
        var afterWindow = await RunAsync(19);
        Assert.Equal(1, afterWindow.CrashCount);
        Assert.False(afterWindow.SafeMode);
        Assert.Equal(fatal.CrashSignature, afterWindow.CrashSignature);
    }

    [Fact]
    public async Task RepeatedFatalLaunchesRequireSafeModeThenManualRecoveryUntilSustainedHealth()
    {
        var first = await RunAsync(5);
        Assert.False(first.SafeMode);
        _clock.Advance(1);
        var second = await RunAsync(5);
        Assert.True(second.SafeMode && second.CanRestart);
        Assert.Equal(TimeSpan.FromSeconds(2), second.RetryAfter);
        _clock.Advance(2);
        var third = await RunAsync(6);
        Assert.True(third.SafeMode && third.ManualOnly);
        Assert.False(third.CanRestart);
        Assert.Equal(3, third.CrashCount);
        Assert.NotEqual(first.CrashSignature, third.CrashSignature);
        var fourth = await RunAsync(6);
        Assert.True(fourth.ManualOnly);
        Assert.Equal(3, fourth.CrashCount);

        using var ui = Process.GetCurrentProcess();
        var manual = PilotUiLifetime.RecordLaunch(Profile, ui, _clock);
        Assert.True(manual.SafeMode && manual.ManualOnly);
        PilotUiStatus Probe(int elapsed, bool ready = true)
        {
            _clock.Advance(elapsed);
            return PilotUiLifetime.Observe(Profile, ui, ready, _clock);
        }
        for (var i = 0; i < 8; i++) Assert.True(Probe(15).ManualOnly);
        Assert.True(Probe(15, ready: false).ManualOnly);
        Assert.True(Probe(15).ManualOnly);
        Assert.True(Probe(300).ManualOnly); // Sleep cannot count as sustained health.
        for (var i = 0; i < 7; i++) Assert.True(Probe(15).ManualOnly);
        var reset = Probe(15);
        Assert.False(reset.ManualOnly || reset.SafeMode || reset.CanRestart);
        Assert.Equal(0, reset.CrashCount);
        Assert.Equal(reset, Status);
    }

    [Fact]
    public async Task MissingSupervisorDoesNotAuthorizeDuplicateLaunchOrInventAnExit()
    {
        using var first = Start();
        using var input = first.StandardInput;
        using var replacement = Process.GetCurrentProcess();
        var alive = PilotUiLifetime.RecordLaunch(Profile, first, _clock);
        Assert.Throws<InvalidOperationException>(() => PilotUiLifetime.RecordExit(Profile, first));
        Assert.Throws<IOException>(() => PilotUiLifetime.RecordLaunch(Profile, replacement));
        Assert.Throws<InvalidDataException>(() => PilotUiLifetime.Observe(Profile, replacement, ready: true));
        Assert.Equal(alive, Status);
        await CloseAsync(first, 72);
        var missing = Status;
        Assert.False(missing.CanRestart || missing.Running);
        Assert.True(missing.ManualOnly && missing.SafeMode);
        Assert.Null(missing.LastExitCode);
        Assert.Equal(0, missing.CrashCount);
        var manual = PilotUiLifetime.RecordLaunch(Profile, replacement, _clock);
        Assert.True(manual.SafeMode && manual.Running && manual.ManualOnly);
        Assert.Throws<InvalidDataException>(() => PilotUiLifetime.RecordExit(Profile, first));
        Assert.Equal(manual, Status);
    }

    [Fact]
    public async Task ExitBeforeRegistrationStillUsesTheOriginalProcessHandle()
    {
        using var child = Start();
        _ = child.SafeHandle;
        await CloseAsync(child, 77);
        PilotUiLifetime.RecordLaunch(Profile, child, _clock);
        var crashed = PilotUiLifetime.RecordExit(Profile, child, clock: _clock);
        Assert.True(crashed.CanRestart);
        Assert.Equal(77, crashed.LastExitCode);
        Assert.Throws<InvalidDataException>(() => PilotUiLifetime.RecordExit(Profile, child, logout: true));
        Assert.Equal(crashed, Status);
    }

    [Fact]
    public async Task ProtectedRecordIsBoundedProfileSpecificAndNeverSilentlyReset()
    {
        var previous = await RunAsync(17);
        var bytes = File.ReadAllBytes(Record);
        Assert.InRange(bytes.Length, 1, 4096);
        var json = ProtectedData.Unprotect(bytes, Key, DataProtectionScope.CurrentUser);
        Assert.DoesNotContain(Profile, Encoding.UTF8.GetString(json));
        Assert.DoesNotContain("cmd.exe", Encoding.UTF8.GetString(json));
        var other = Directory.CreateDirectory(Path.Combine(_root, "other", "profile")).FullName;
        File.Copy(Record, Path.Combine(other, PilotUiLifetime.FileName));
        Assert.Throws<InvalidDataException>(() => PilotUiLifetime.Status(other));
        var document = JsonNode.Parse(json)!.AsObject();
        document["Failures"] = new JsonArray(1, 2, 3, 4);
        var invalid = ProtectedData.Protect(Encoding.UTF8.GetBytes(document.ToJsonString()), Key,
            DataProtectionScope.CurrentUser);
        using var ui = Process.GetCurrentProcess();
        foreach (var damaged in new[] { invalid, bytes[..10], new byte[4097] })
        {
            File.WriteAllBytes(Record, damaged);
            Assert.Throws<InvalidDataException>(() => PilotUiLifetime.RecordLaunch(Profile, ui));
            Assert.Equal(damaged, File.ReadAllBytes(Record));
        }
        File.WriteAllBytes(Record, bytes);
        using (File.Open(Record, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => PilotUiLifetime.RecordLaunch(Profile, ui));
        Assert.Equal(previous, Status);
        Assert.Equal(Record, Assert.Single(Directory.GetFiles(Profile)));
    }
}
