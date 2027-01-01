using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<PilotSelection> SwitchTwiceAsync(ManagedSetup setup, bool rollback = false)
    {
        await setup.StartAsync();
        var first = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(first.Phase == PilotPhase.Stable, first.Result);
        Assert.False(setup.Install.RetireGeneration(setup.Build, setup.Baseline.Digest));
        await setup.LaunchAsync(setup.Profiles.Single());
        var next = setup.Stage(3);
        var consent = setup.Install.Consent(next, DateTimeOffset.UtcNow.AddMinutes(2));
        var outcome = await setup.Install.ActivateAsync(setup.Build, next, consent, setup.Ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.Equal(rollback ? PilotPhase.RolledBack : PilotPhase.Stable, outcome.Phase);
        return outcome;
    }

    [Fact]
    public async Task ManagedTransactionRetentionCollectsOnlyVerifiedPriorSelection()
    {
        using var setup = new ManagedSetup();
        var stable = await SwitchTwiceAsync(setup);
        var old = setup.Baseline.Digest;
        var unknown = setup.Stage(4);
        Assert.Equal(old, stable.Retention?.Obsolete?.Release.Digest);
        Assert.False(setup.Install.RetireGeneration(setup.Build, stable.Selected.Digest));
        Assert.False(setup.Install.RetireGeneration(setup.Build, setup.Candidate.Digest));
        Assert.False(setup.Install.RetireGeneration(setup.Build, unknown.Digest));
        var directory = Path.Combine(setup.Root, "generations", old);
        using (File.Open(Path.Combine(directory, PilotInventory.Executable),
            FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Throws<IOException>(() => setup.Install.RetireGeneration(setup.Build, old));
        }
        using (setup.Baseline.Verify(setup.Root, stable.Publisher, 0)) { }
        Assert.True(setup.Install.RetireGeneration(setup.Build, old));
        Assert.False(Directory.Exists(directory));
        Assert.False(setup.Install.RetireGeneration(setup.Build, old));
        var current = setup.Install.Read();
        Assert.Null(current.Retention?.Obsolete);
        using var active = current.Selected.Verify(setup.Root, current.Publisher, 2);
        using var prior = current.Predecessor!.Verify(setup.Root, current.Publisher, 1);
        using var pending = unknown.Verify(setup.Root, current.Publisher, 3);
        Assert.Equal(stable.Selected.Digest, active.Digest);
        Assert.Equal(setup.Candidate.Digest, prior.Digest);
    }

    private sealed class RetentionInterrupted : Exception;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ManagedTransactionRetentionConsumesPermissionBeforeDeletion(int interruptedAfter)
    {
        using var setup = new ManagedSetup();
        var stable = await SwitchTwiceAsync(setup);
        var old = setup.Baseline.Digest;
        var root = Path.Combine(setup.Root, "generations", old);
        var original = Directory.GetFiles(root).ToDictionary(path => path, Hash);
        Assert.Equal(4, original.Count);
        Assert.Throws<RetentionInterrupted>(() => setup.Install.RetireGeneration(setup.Build, old, removed =>
        {
            if (removed != interruptedAfter) return;
            Assert.Null(setup.Install.Read().Retention?.Obsolete);
            throw new RetentionInterrupted();
        }));

        // Simulate an operator placing a note next to the interrupted files.
        // Neither recovery nor a repeat request may finish the old deletion.
        var remaining = Directory.GetFiles(root);
        Assert.Equal(original.Count - interruptedAfter, remaining.Length);
        var note = Path.Combine(root, "review.txt");
        File.WriteAllText(note, "preserve");
        var record = setup.SelectionBytes();
        var recovery = new PilotInstallation(setup.Root);
        var result = await recovery.RecoverAsync(setup.Build);
        Assert.True(result.AllowsLaunch);
        Assert.Equal(stable.Selected.Digest, result.Selected.Digest);
        Assert.Equal(stable.SequenceFloor, result.SequenceFloor);
        Assert.False(recovery.RetireGeneration(setup.Build, old));
        Assert.Equal(record, setup.SelectionBytes());
        Assert.Equal("preserve", File.ReadAllText(note));
        foreach (var path in remaining) Assert.Equal(original[path], Hash(path));
        using var active = result.Selected.Verify(setup.Root, result.Publisher, 2);
        using var fallback = result.Predecessor!.Verify(setup.Root, result.Publisher, 1);
        Assert.Equal(setup.Candidate.Digest, fallback.Digest);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("replacement")]
    [InlineData("fallback")]
    [InlineData("rollback")]
    [InlineData("relaunched")]
    public async Task ManagedTransactionRetentionRefusesDriftAndUnsettledOwners(string reason)
    {
        using var setup = new ManagedSetup();
        var stable = await SwitchTwiceAsync(setup, reason == "rollback");
        var old = setup.Baseline.Digest;
        var directory = Path.Combine(setup.Root, "generations", old);
        var exe = Path.Combine(directory, PilotInventory.Executable);
        var stray = Path.Combine(directory, "keep.txt");
        if (reason == "unknown") File.WriteAllText(stray, "unrelated");
        if (reason is "replacement" or "fallback")
        {
            var original = Path.Combine(setup.Root, "original.exe");
            var replaced = reason == "replacement" ? exe :
                Path.Combine(setup.Root, "generations", setup.Candidate.Digest, PilotInventory.Executable);
            File.Move(replaced, original);
            File.Copy(original, replaced);
        }
        if (reason == "relaunched") await setup.LaunchAsync(setup.Profiles.Single());
        if (reason == "rollback") Assert.False(setup.Install.RetireGeneration(setup.Build, old));
        else
        {
            var error = Record.Exception(() => { setup.Install.RetireGeneration(setup.Build, old); });
            Assert.True(error is IOException or InvalidDataException, error?.Message);
            Assert.Equal(old, setup.Install.Read().Retention?.Obsolete?.Release.Digest);
        }
        Assert.True(File.Exists(exe));
        Assert.Equal(reason == "unknown" ? 5 : 4, Directory.GetFileSystemEntries(directory).Length);
        if (reason == "unknown") Assert.Equal("unrelated", File.ReadAllText(stray));
        Assert.Equal(stable.Selected.Digest, setup.Install.Read().Selected.Digest);
    }
}
