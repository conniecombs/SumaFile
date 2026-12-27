using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task LossOfEveryParticipantDoesNotReleaseOrdinaryWriters()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        Assert.True(Guid.TryParseExact(Path.GetFileName(root), "N", out _));
        Assert.Equal(Path.Combine(root, "app"), BackgroundTransfers.Install, ignoreCase: true);
        var initial = Environment.GetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR");
        var state = Path.Combine(root, "all-interrupted");
        Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", state);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;
            using var containment = JobObject.CreateKillOnCloseOnly();
            using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
            var profile = BackgroundTransfers.Profile;
            using (WriterModeGate.EnterOrdinary()) { }
            using (WriterModeGate.EnterBackground())
            {
                await using var first = await BackgroundRuntime.OpenAsync(ct, containment);
                Assert.True(await BackgroundRuntime.StopAsync(ct));
            }
            using (WriterModeGate.EnterOrdinary()) { }
            using (WriterModeGate.EnterBackground())
            {
                await using var second = await BackgroundRuntime.OpenAsync(ct, containment);
                var owner = PilotEndpoint.Read(profile, build.Digest)!;
                using var supervisor = Process.GetProcessById(owner.Supervisor);
                Assert.Equal(owner.SupervisorCreated, supervisor.StartTime.ToFileTimeUtc());
                Assert.Equal(Path.Combine(build.Root, BackgroundTransfers.Supervisor),
                    supervisor.MainModule!.FileName, ignoreCase: true);
                using var engine = owner.OpenEngine(build.Root)!;
                supervisor.Kill();
                await supervisor.WaitForExitAsync(ct);
                engine.Kill();
                await engine.WaitForExitAsync(ct);
            }
            // No old OS handles survive. The previous release is still on
            // disk, but the protected registration has since been replaced.
            Assert.Throws<IOException>(WriterModeGate.EnterOrdinary);
            using (var service = Process.Start(new ProcessStartInfo(Path.Combine(build.Root, "simplefile-service.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
                ArgumentList = { "--pipe-name", "SumaFile.Test." + Guid.NewGuid().ToString("N") },
            })!)
            {
                containment.Assign(service);
                service.StandardInput.Close();
                await service.WaitForExitAsync(ct);
                Assert.NotEqual(0, service.ExitCode);
                Assert.Contains("Reopen background transfers", await service.StandardError.ReadToEndAsync(ct));
            }
            using (WriterModeGate.EnterBackground())
            {
                await using var recovered = await BackgroundRuntime.OpenAsync(ct, containment);
                Assert.True(await BackgroundRuntime.StopAsync(ct));
            }
            using (WriterModeGate.EnterOrdinary())
            {
                await using var service = new BackendSession();
                await service.StartAsync(ct);
                Assert.NotNull(service.Handshake);
            }
        }
        finally { Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", initial); }
    }
}
