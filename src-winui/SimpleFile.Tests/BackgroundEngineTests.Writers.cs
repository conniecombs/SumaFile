using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private static string WriterEvent(string token, string step) => @"Local\SumaFile.WriterTest." + token + "." + step;

    private static ProcessStartInfo WriterStart(string token, string role) => new("dotnet")
    {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = BackgroundTransfers.Install,
        ArgumentList = { typeof(BackgroundEngineTests).Assembly.Location, "--writer-process", token, role },
    };

    internal static int WriterProcess(string token, string role)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT");
        if (!Guid.TryParseExact(token, "N", out _) || root is null || Path.GetFileName(root) != token
            || BackgroundTransfers.Install != Path.Combine(root, "app")
            || SumaFilePaths.DataDirectory != Path.Combine(root, "writer-owner")) return 2;
        EventWaitHandle Open(string step) => EventWaitHandle.OpenExisting(WriterEvent(token, step));
        if (role == "owner")
        {
            using var start = Open("start");
            using var attached = Open("attached");
            if (!start.WaitOne(15000)) return 3;
            WriterModeGate.ProtectProcess(engine: false);
            using var writer = new Process { StartInfo = WriterStart(token, "child") };
            WriterChild.Start(writer);
            File.WriteAllText(Path.Combine(root, "writer.pid"), writer.Id.ToString());
            attached.Set();
            return writer.WaitForExit(30000) ? 4 : 5;
        }
        if (role != "child") return 6;

        // This process never registers itself. Its only gate references
        // are the two that the launcher transferred before it was killed.
        using var write = Open("write");
        using var wrote = Open("wrote");
        using var finish = Open("finish");
        if (!write.WaitOne(15000)) return 7;
        using (var file = File.Open(Path.Combine(root, "after-owner"), FileMode.CreateNew, FileAccess.Write))
            file.WriteByte(42);
        wrote.Set();
        return finish.WaitOne(15000) ? 0 : 8;
    }

    [StagedFact]
    public async Task WriterLeaseSurvivesOwnerDeathAndExcludesMaintenanceUntilChildExit()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var profile = new TestProfile(root, "writer-owner");
        var token = Path.GetFileName(root);
        EventWaitHandle Signal(string step) => new(false, EventResetMode.ManualReset, WriterEvent(token, step));
        using var start = Signal("start");
        using var attached = Signal("attached");
        using var write = Signal("write");
        using var wrote = Signal("wrote");
        using var finish = Signal("finish");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var owner = Process.Start(WriterStart(token, "owner"))!;
        job.Assign(owner);
        start.Set();
        Assert.True(attached.WaitOne(15000));
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(root, "writer.pid"))));
        Assert.False(child.HasExited);
        owner.Kill(entireProcessTree: false);
        await owner.WaitForExitAsync(ct);

        Assert.Throws<IOException>(WriterModeGate.EnterBackground);
        Assert.Throws<IOException>(WriterModeGate.EnterEngine);
        await ProbeInstallationAsync(3);
        write.Set();
        Assert.True(wrote.WaitOne(15000));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(root, "after-owner")));
        Assert.Throws<IOException>(WriterModeGate.EnterBackground);
        Assert.False(child.HasExited);
        finish.Set();
        await child.WaitForExitAsync(ct);
        Assert.Equal(0, child.ExitCode);
        await ProbeInstallationAsync(0);
        using var newOwner = WriterModeGate.EnterBackground();

        async Task ProbeInstallationAsync(int expected)
        {
            if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_GATE_PROBE") != "1") return;
            using var probe = Process.Start(new ProcessStartInfo(Path.Combine(BackgroundTransfers.Install, "installation-probe.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = BackgroundTransfers.Install,
            })!;
            await probe.WaitForExitAsync(ct);
            Assert.Equal(expected, probe.ExitCode);
        }
    }
}
