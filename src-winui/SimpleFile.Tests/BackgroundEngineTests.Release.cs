using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task NewLoginRecoversOnlyAfterBothProtectedIdentitiesAreGone()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using (new TestProfile(root, "new-login"))
        {
            using var mode = WriterModeGate.EnterBackground();
            using var containment = JobObject.CreateKillOnCloseOnly();
            using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
            var profile = BackgroundTransfers.OpenOrCreate();
            using var current = Process.GetCurrentProcess();
            var created = current.StartTime.ToFileTimeUtc();
            // Reuse the test runner's PID for the *later*, unrelated occupant.
            // Keep a real protected record and never touch another process.
            void Previous(long engineTime, long supervisorTime) => new PilotEndpoint
            {
                ProfileId = PilotEndpoint.Identity(profile), Generation = new string('b', 64),
                Session = current.SessionId + 1, Pid = current.Id, Created = engineTime,
                Supervisor = current.Id, SupervisorCreated = supervisorTime,
                Token = new string('a', 64), Pipe = Guid.NewGuid().ToString("N"),
            }.Save(profile);
            Previous(created, created - 1);
            Assert.Throws<InvalidDataException>(() => PilotEndpoint.Read(profile, build.Digest));
            Previous(created - 1, created);
            Assert.Throws<InvalidDataException>(() => PilotEndpoint.Read(profile, build.Digest));
            Previous(created + 1, created - 1);
            Assert.Throws<InvalidDataException>(() => PilotEndpoint.Read(profile, build.Digest));
            Previous(created - 1, created - 1);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await using var session = await BackgroundRuntime.OpenAsync(deadline.Token, containment);
            var active = PilotEndpoint.Read(profile, build.Digest)!;
            Assert.NotEqual(current.Id, active.Pid);
            Assert.Equal(current.SessionId, active.Session);
            Assert.Equal(build.Digest, active.Generation);
            Assert.Single(active.Failures);
            Assert.True(await BackgroundRuntime.StopAsync(deadline.Token));
        }
    }

    [StagedFact]
    public async Task LossOfEveryParticipantDoesNotReleaseOrdinaryWriters()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using (new TestProfile(root, "all-interrupted"))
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
                await UpdateInstallGuard.VerifySavedTransfersAsync(ct);
                await using var service = new BackendSession { PreloadShellLocations = false };
                await service.StartAsync(ct);
                Assert.NotNull(service.Handshake);
            }
        }
    }
}
