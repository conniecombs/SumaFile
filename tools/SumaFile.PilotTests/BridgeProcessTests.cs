using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [BridgeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionBridgeWaitsForNormalExitOrDefersWithoutStoppingTheOwner(bool exitInTime)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        setup.PrepareLegacy();
        const string fixture = "SumaFile.PilotLegacyOwner.exe";
        var source = Path.Combine(setup.Build.Root, fixture);
        var path = Path.Combine(setup.Legacy, "SumaFile.exe");
        using var payload = FileRevision.OpenOrdinaryFile(source);
        var digest = PilotInventory.Fingerprint(payload);
        Assert.Equal(fixture, FileVersionInfo.GetVersionInfo(source).OriginalFilename);
        File.Copy(source, path, overwrite: true);
        var approval = setup.ApproveBridge();
        var before = setup.SelectionBytes();

        // New participants fence the whole tree, including writers with
        // names a legacy process scan cannot recognize.
        using (WriterModeGate.EnterInstallation(setup.Legacy))
            Assert.Equal(3, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(before, setup.SelectionBytes());
        var nonce = Guid.NewGuid().ToString("N");
        using var waiting = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SumaFile.Bridge.Waiting." + nonce);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SumaFile.Bridge.Release." + nonce);
        using var owner = new Process
        {
            StartInfo = new(path) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = setup.Legacy },
        };
        owner.StartInfo.Environment["SUMAFILE_BRIDGE_WAIT_PROBE"] = nonce;
        using (var image = FileRevision.OpenOrdinaryFile(path))
        {
            Assert.Equal(digest, PilotInventory.Fingerprint(image));
            Assert.True(owner.Start());
            setup.Job.Assign(owner);
        }

        try
        {
            var bridge = setup.LaunchBridgeAsync(approval, waitProbe: nonce);
            // The adapter signals only after checking the process image on
            // the handle it will wait on. No sleeps or PID guesses.
            Assert.True(await Task.Run(() => waiting.WaitOne(TimeSpan.FromSeconds(10)), setup.Ct));
            Assert.False(owner.HasExited);
            Assert.Throws<IOException>(() => WriterModeGate.EnterInstallation(setup.Legacy));
            using (WriterModeGate.EnterInstallation(setup.Root)) { }
            if (exitInTime) release.Set();
            Assert.Equal(exitInTime ? 0 : 3, await bridge);
            if (!exitInTime)
            {
                Assert.False(owner.HasExited);
                Assert.False(setup.Supervisors.Single().HasExited);
                Assert.Equal(before, setup.SelectionBytes());
            }
        }
        finally
        {
            release.Set();
            await owner.WaitForExitAsync(setup.Ct);
        }
        Assert.Equal(19, owner.ExitCode);
        using (WriterModeGate.EnterInstallation(setup.Legacy)) { }
        if (!exitInTime) Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(setup.Candidate.Digest, setup.Install.Read().Selected.Digest);
    }
}
