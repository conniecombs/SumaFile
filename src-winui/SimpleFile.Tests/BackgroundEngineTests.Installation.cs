using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact(installationGate: true)]
    public async Task InstallationExcludesMaintenanceAndWaitsForVoluntaryExit()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_GATE_PROBE"));
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        var app = BackgroundTransfers.Install;
        using var profile = new TestProfile(root, "installation-gate");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var containment = JobObject.CreateKillOnCloseOnly();
        var ct = timeout.Token;
        var key = @"Local\SumaFile.Probe." + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, key + ".ready");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, key + ".stop");

        Process StartProbe(bool update = false)
        {
            var start = new ProcessStartInfo(Path.Combine(app, "installation-probe.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = app,
            };
            if (update) start.Arguments = "/S /SumaFileUpdate /D=" + app;
            start.Environment["SUMAFILE_PROBE_EVENTS"] = update ? key : "";
            return Process.Start(start)!;
        }

        async Task Probe(int expected)
        {
            using var probe = StartProbe();
            await probe.WaitForExitAsync(ct);
            Assert.Equal(expected, probe.ExitCode);
        }

        async Task RejectService(string reason)
        {
            using var service = Process.Start(new ProcessStartInfo(Path.Combine(app, "simplefile-service.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
                ArgumentList = { "--pipe-name", "SumaFile.Test." + Guid.NewGuid().ToString("N") },
            })!;
            containment.Assign(service);
            service.StandardInput.Close();
            await service.WaitForExitAsync(ct);
            Assert.NotEqual(0, service.ExitCode);
            Assert.Contains(reason, await service.StandardError.ReadToEndAsync(ct));
        }

        Assert.Equal(FileRevision.InstallationKey(app), FileRevision.InstallationKey(Path.Combine(app, "..", "APP")));
        Assert.NotEqual(FileRevision.InstallationKey(app), FileRevision.InstallationKey(root));
        await Probe(0);
        using (WriterModeGate.EnterInstallation()) await Probe(3);
        // The ordinary Rust service opens the same shared event itself.
        using var handoff = WriterModeGate.EnterInstallation();
        await using (var session = new BackendSession { PreloadShellLocations = false })
        {
            await session.StartAsync(ct);
            handoff.Dispose();
            await Probe(3);
            using var another = WriterModeGate.EnterInstallation();
            using var setup = StartProbe(update: true);
            try
            {
                Assert.False(ready.WaitOne(500));
                Assert.False(setup.HasExited);
                await session.DisposeAsync();
                Assert.False(ready.WaitOne(350));
                another.Dispose();
                Assert.True(ready.WaitOne(5000));
                Assert.Throws<IOException>(WriterModeGate.EnterInstallation);
                await Probe(3);
                await RejectService("maintenance");
            }
            finally
            {
                stop.Set();
                await setup.WaitForExitAsync(ct);
            }
            Assert.Equal(0, setup.ExitCode);
        }
        await Probe(0);
        // Simulate loss of Setup's exclusive handle during replacement.
        // Neither launcher may consume the marker or prevent repair.
        var pending = Path.Combine(app, "SumaFile.Setup.pending");
        Assert.Equal(PathExistence.Missing, NativePath.Existence(pending));
        Directory.CreateDirectory(pending);
        try
        {
            Assert.Contains("signed SumaFile Setup", Assert.Throws<IOException>(WriterModeGate.EnterInstallation).Message);
            await RejectService("signed SumaFile Setup");
            await Probe(0);
        }
        finally { Directory.Delete(pending); }
        using (WriterModeGate.EnterInstallation()) { }
        Checked("installation gate");
        await CheckSetupCheckpointAsync(root, app, ct);
        Checked("post-exit checkpoint");
    }

    // Exercise the exact parser and the service extracted by Setup under
    // the real installation mutex. The probe has no installation section.
    private static async Task CheckSetupCheckpointAsync(string root, string app, CancellationToken ct)
    {
        using var profile = new TestProfile(root, "checkpoint # 📁");
        var data = SumaFilePaths.DataDirectory;
        var path = Path.Combine(data, "metadata.db");
        using (var db = new LocalDatabase(path))
            db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)");
        var settings = UpdateWorkspaceCheckpoint.Digest(
            UpdateProfileSettings.Keys.ToDictionary(key => key, _ => (string?)null));
        // No installation is registered by the non-installing gate probe.
        string Current() => settings + UpdateTransferCheckpoint.Capture(data, ct) + new string('a', 64);
        async Task Check(string value, int expected, string prefix = "")
        {
            var start = new ProcessStartInfo(Path.Combine(app, "installation-probe.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = app,
                Arguments = "/S " + prefix + "/SumaFileUpdateV2=" + value + " /D=" + app,
            };
            start.Environment["SUMAFILE_PROBE_EVENTS"] = "";
            using var probe = Process.Start(start)!;
            await probe.WaitForExitAsync(ct);
            Assert.Equal(expected, probe.ExitCode);
            using var released = WriterModeGate.EnterInstallation();
        }
        var empty = Current();
        await Check(empty, 0);
        await Check(empty[..128], 6);
        await Check(empty[..^1], 6);
        await Check(empty.ToUpperInvariant(), 6);
        await Check(empty + " /Git=0", 6);
        await Check(empty, 6, "/SumaFileUpdate ");
        var store = new TransferQueueStore(data);
        using (store.Reserve([@"Q:\offline\file"], @"Z:\offline", false)) { }
        await Check(empty, 6);
        var saved = Current();
        await Check(saved, 0);
        using (var db = new LocalDatabase(path))
            db.Execute("INSERT INTO settings VALUES('lastPath','changed after launch')");
        await Check(saved, 6);
        Assert.Equal(saved, Current());
    }
}
