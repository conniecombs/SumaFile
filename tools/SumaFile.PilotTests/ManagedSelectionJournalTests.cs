using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public async Task ManagedTransactionEnrollmentPreservesAnOrphanedJournal()
    {
        using var setup = new ManagedSetup();
        var path = Path.Combine(setup.Root, "selection.bin");
        byte[] orphan = [5, 6, 7];
        File.WriteAllBytes(path, orphan);
        var stamp = FileRevision.Read(path);

        await Assert.ThrowsAnyAsync<IOException>(() => setup.EnrollAsync());

        Assert.Equal(stamp, FileRevision.Read(path));
        Assert.Equal(orphan, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(setup.Root, "selection.lock")));
        Assert.False(File.Exists(Path.Combine(setup.Root, "launch.lock")));
        Assert.False(File.Exists(Path.Combine(setup.Profiles.Single().Profile, "pilot-member.bin")));
    }

    [Theory]
    [InlineData("Quiescing", "missing")]
    [InlineData("Draining", "substitute")]
    [InlineData("Ready", "damaged")]
    [InlineData("Trial", "substitute")]
    [InlineData("Committed", "missing")]
    [InlineData("RollingBack", "substitute")]
    public async Task ManagedTransactionRefusesToReplaceAChangedSelection(string phase, string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var path = Path.Combine(setup.Root, "selection.bin");
        string? observed = null;
        byte[]? changed = null;
        var failure = await Record.ExceptionAsync(() => setup.Install.ActivateAsync(
            setup.Build, setup.Candidate, setup.Request(), setup.Ct, cut: Interfere,
            startupMode: phase == "RollingBack" ? "fail" : "normal"));

        Assert.NotNull(observed);
        Assert.IsAssignableFrom<IOException>(failure);
        Assert.Equal(observed, FileRevision.Read(path));
        if (changed is null) Assert.False(File.Exists(path));
        else Assert.Equal(changed, File.ReadAllBytes(path));
        AssertNoPendingSelection(setup.Root);

        void Interfere(PilotPhase checkpoint)
        {
            if (checkpoint.ToString() != phase || observed is not null) return;
            var prior = FileRevision.Read(path);
            if (fault == "missing") File.Delete(path);
            else
            {
                changed = File.ReadAllBytes(path);
                if (fault == "damaged")
                {
                    changed[changed.Length / 2] ^= 1;
                    File.WriteAllBytes(path, changed);
                }
                else FileRevision.PublishPilotRecord(path, changed);
            }
            observed = FileRevision.Read(path);
            if (fault != "damaged") Assert.NotEqual(prior, observed);
        }
    }

    private static void AssertNoPendingSelection(string root) =>
        Assert.DoesNotContain(Directory.GetFiles(root),
            file => Path.GetFileName(file).StartsWith("selection.bin.", StringComparison.OrdinalIgnoreCase));

    private sealed class SelectionInterrupted : Exception;

    [Fact]
    public async Task ManagedTransactionRecoveryStopsIfTheRollbackSelectionIsReplaced()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var request = setup.Request();
        await Assert.ThrowsAsync<SelectionInterrupted>(() => setup.Install.ActivateAsync(
            setup.Build, setup.Candidate, request, setup.Ct, cut: phase =>
            {
                if (phase == PilotPhase.Committed) throw new SelectionInterrupted();
            }));

        var path = Path.Combine(setup.Root, "selection.bin");
        string? replacement = null;
        var recovery = new PilotInstallation(setup.Root)
        {
            ShadowReady = phase =>
            {
                Assert.Equal(PilotPhase.RollingBack, phase);
                FileRevision.PublishPilotRecord(path, File.ReadAllBytes(path));
                replacement = FileRevision.Read(path);
            },
        };
        await Assert.ThrowsAnyAsync<IOException>(() => recovery.RecoverAsync(setup.Build, request));
        Assert.NotNull(replacement);
        Assert.Equal(replacement, FileRevision.Read(path));
        Assert.Equal(PilotPhase.RollingBack, setup.Install.Read().Phase);
        Assert.False(setup.Install.Read().AllowsLaunch);

        // Only a fresh coordinator can validate and finish the interrupted rollback.
        var restored = await setup.Install.RecoverAsync(setup.Build, request);
        Assert.Equal(PilotPhase.RolledBack, restored.Phase);
        Assert.Equal(setup.Baseline.Digest, restored.Selected.Digest);
        Assert.Equal(setup.Candidate.Sequence, restored.SequenceFloor);
    }

    [Fact]
    public async Task ManagedTransactionPreservesUnexpectedSelectionStreams()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var path = Path.Combine(setup.Root, "selection.bin");
        var original = File.ReadAllBytes(path);
        File.WriteAllText(path + ":unowned", "keep");

        Assert.Throws<InvalidDataException>(() => setup.Install.Read());
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.Install.RecoverAsync(setup.Build));
        Assert.Equal("keep", File.ReadAllText(path + ":unowned"));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManagedTransactionPublicationPreservesLateArrivals(bool enrolling)
    {
        using var setup = new ManagedSetup();
        var path = Path.Combine(setup.Root, "selection.bin");
        File.WriteAllText(path, "previous");
        var prior = FileRevision.Read(path);
        var attempts = 0;
        using var held = enrolling ? null : FileRevision.OpenOrdinaryFile(path);
        if (enrolling) FileRevision.PublishPilotRecord(path, "arrived"u8.ToArray());

        Assert.ThrowsAny<IOException>(() =>
            FileRevision.PublishSelectionRecord(path, "ours"u8.ToArray(), enrolling ? null : RequirePrior));

        Assert.Equal(enrolling ? 0 : 2, attempts);
        Assert.NotEqual(prior, FileRevision.Read(path));
        Assert.Equal("arrived", File.ReadAllText(path));
        AssertNoPendingSelection(setup.Root);

        void RequirePrior()
        {
            // The first rename is blocked by our read handle. Substitute a
            // different record before the retry and keep that new file intact.
            if (++attempts == 2)
            {
                held!.Dispose();
                FileRevision.PublishPilotRecord(path, "arrived"u8.ToArray());
            }
            FileRevision.Require(path, prior);
        }
    }
}
