using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [BridgeTheory]
    [InlineData("registration", null)]
    [InlineData("app", null)]
    [InlineData("plugin", null)]
    [InlineData("registration", "Quiescing")]
    [InlineData("app", "Committed")]
    [InlineData("plugin", "RollingBack")]
    public async Task ManagedTransactionBridgeRejectsAnIdenticalCopyOfAnApprovedFile(string item, string? phase)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        setup.PrepareLegacy(alternate: true);
        var approval = setup.ApproveBridge();
        if (phase is not null)
            Assert.Equal(73, await setup.LaunchBridgeAsync(approval, phase));

        var path = item switch
        {
            "registration" => setup.Registry,
            "app" => Path.Combine(setup.Legacy, "SumaFile.exe"),
            "plugin" => Path.Combine(setup.Legacy, "plugins", "user.fixture", "plugin.json"),
            _ => throw new ArgumentException(nameof(item)),
        };
        var original = Hash(path);
        var identity = Identity(path);
        File.Copy(path, path + ".copy");
        File.Move(path + ".copy", path, overwrite: true);
        Assert.Equal(original, Hash(path));
        var substitute = Identity(path);
        Assert.NotEqual(identity, substitute);

        var before = setup.SelectionBytes();
        if (phase is null)
        {
            Assert.Equal(3, await setup.LaunchBridgeAsync(approval));
            Assert.Equal(before, setup.SelectionBytes());
            Assert.False(setup.Supervisors.Single().HasExited);
            Assert.True(setup.Install.Read().AllowsLaunch);
        }
        else
        {
            var recovered = await setup.Install.RecoverAsync(setup.Build);
            Assert.Equal(PilotPhase.Rescue, recovered.Phase);
            Assert.False(recovered.AllowsLaunch);
            Assert.Equal(phase == "Quiescing" ? 1 : 2, recovered.SequenceFloor);
            var settled = setup.SelectionBytes();
            await setup.Install.RecoverAsync(setup.Build);
            Assert.Equal(settled, setup.SelectionBytes());
        }
        Assert.Null(setup.Install.Read().Registration);
        Assert.Equal(substitute, Identity(path));
        Assert.Equal(original, Hash(path));

        static string Identity(string path)
        {
            using var file = File.OpenRead(path);
            return FileRevision.ReadIdentity(file);
        }
    }

    [BridgeTheory]
    [InlineData("Trial", 1)]
    [InlineData("Committed", 2)]
    public async Task ManagedTransactionBridgeRechecksThePinnedTreeBeforeSwitching(string phase, long floor)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        setup.PrepareLegacy(alternate: true);
        var approval = setup.ApproveBridge();
        var folder = Path.Combine(setup.Legacy, "plugins-data", "user.fixture");
        var notes = Path.Combine(folder, "notes.txt");
        var original = Hash(notes);
        // Even a change that leaves the directory listing unaltered must
        // invalidate the source snapshot before the next activation step.
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, approval, setup.Ct,
            cut: at =>
            {
                if (at.ToString() == phase) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-1));
            });
        Assert.Equal(PilotPhase.Rescue, result.Phase);
        Assert.Equal(floor, result.SequenceFloor);
        Assert.False(result.AllowsLaunch);
        Assert.Null(result.Registration);
        Assert.Equal(original, Hash(notes));
    }
}
