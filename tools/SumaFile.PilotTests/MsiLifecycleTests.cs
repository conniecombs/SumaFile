using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    public static TheoryData<int> MsiFeatureSelections()
    {
        var cases = new TheoryData<int>();
        for (int mask = 0; mask < (1 << 6); mask++) cases.Add(mask);
        return cases;
    }

    // The two actual WiX databases supply the feature and component map.
    // A fixture stands in for registration. No maintenance command runs.
    [MsiTheory]
    [MemberData(nameof(MsiFeatureSelections))]
    public async Task ManagedTransactionMsiPreservesEveryFeatureSelection(int mask)
    {
        using var f = new MsiFixture();
        var next = f.LoadDatabases();
        var original = f.State.Installed;
        Assert.Equal(original.ComponentMap, next.ComponentMap);
        var optional = original.Features.Except(["MainFeature"]).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(6, optional.Length);
        Assert.Equal(optional, next.Features.Except(["MainFeature"]).Order(StringComparer.Ordinal));
        var selected = optional.Where((_, i) => (mask & (1 << i)) != 0).Append("MainFeature").ToArray();
        f.State = f.State with { InstalledFeatures = selected };
        var consent = f.Update.Review();
        var outcome = await f.Update.ApplyAsync(consent, f.Download, request =>
        {
            Assert.Equal(selected.Order(StringComparer.Ordinal), request.ExpectedFeatures);
            Assert.Equal(f.Root, request.ExpectedLocation);
            Assert.Equal(original.ProductCode, request.InstalledProduct);
            Assert.Equal(next.ProductCode, request.TargetProduct);
            return 3010;
        });
        Assert.Equal(PilotMsiOutcome.RestartRequired, outcome.Outcome);
        // A repair can change the directory's contents and timestamps. An
        // unexpected default selection after migration still requires review.
        File.WriteAllText(Path.Combine(f.Root, "SimpleFileWinUIFiles.txt"), "restored");
        var changed = selected.Contains(optional[0])
            ? selected.Except([optional[0]]).ToArray() : selected.Append(optional[0]).ToArray();
        f.State = f.State with { Installed = next, InstalledFeatures = changed, SequenceFloor = f.Manifest.Sequence };
        Assert.Equal(PilotMsiOutcome.ReviewRequired, f.Reopen().Reconcile(consent));
        f.State = f.State with { InstalledFeatures = selected.Reverse().ToArray() };
        Assert.Equal(PilotMsiOutcome.Verified, f.Reopen().Reconcile(consent));
        Assert.Equal(1, f.Calls);
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }

    [MsiTheory]
    [InlineData("root")]
    [InlineData("parent")]
    [InlineData("claim")]
    [InlineData("components")]
    [InlineData("floor-rollback")]
    [InlineData("superseded")]
    [InlineData("overlap")]
    public async Task ManagedTransactionMsiRefusesUnrelatedRegistrationAfterRestart(string fault)
    {
        using var f = new MsiFixture();
        var next = f.LoadDatabases();
        var consent = f.Update.Review();
        await Assert.ThrowsAsync<IOException>(() => f.Update.ApplyAsync(consent, f.Download,
            _ => throw new IOException("Simulated reply loss.")));
        f.State = f.State with { Installed = next };
        Assert.Equal(PilotMsiOutcome.Verified, f.Reopen().Reconcile(consent));

        var parent = Directory.GetParent(f.Root)!.FullName;
        var pending = Path.Combine(parent, "msi-handoff.pending");
        var original = File.ReadAllBytes(pending);
        switch (fault)
        {
            case "root":
                Directory.Move(f.Root, Path.Combine(parent, "old"));
                Directory.CreateDirectory(f.Root);
                File.Copy(Path.Combine(parent, "old", Path.GetFileName(f.Notes)), f.Notes);
                break;
            case "parent":
                // Return both original entries to their original paths under
                // a different parent, without changing either entry's ID.
                var displaced = Path.Combine(Directory.CreateTempSubdirectory("sf-msi-held-").FullName, "old");
                Directory.Move(parent, displaced);
                Directory.CreateDirectory(parent);
                Directory.Move(Path.Combine(displaced, Path.GetFileName(f.Root)), f.Root);
                File.Move(Path.Combine(displaced, Path.GetFileName(pending)), pending);
                break;
            case "claim":
                File.Move(pending, pending + ".saved");
                File.WriteAllBytes(pending, original);
                break;
            case "components": f.State = f.State with { Installed = next with { ComponentMap = new string('0', 64) } }; break;
            case "floor-rollback": f.State = f.State with { SequenceFloor = f.State.SequenceFloor - 1 }; break;
            case "superseded": f.State = f.State with { SequenceFloor = f.Manifest.Sequence + 1 }; break;
            case "overlap": File.WriteAllText(Path.Combine(f.Root, "uninstall.exe"), "foreign"); break;
        }

        Assert.Equal(PilotMsiOutcome.ReviewRequired, f.Reopen().Reconcile(consent));
        Assert.Equal(original, File.ReadAllBytes(pending));
        Assert.Equal(1, f.Calls);
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }

    [MsiTheory]
    [InlineData("changed repair component")]
    public async Task ManagedTransactionMsiRequiresStableRepairComponents(string fixture)
    {
        using var f = new MsiFixture();
        f.LoadDatabases();
        f.State = f.State with { Installed = f.State.Installed with { ComponentMap = new string('0', 64) } };
        var consent = f.Update.Review();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Update.ApplyAsync(consent, f.Download,
            _ => throw new InvalidOperationException(fixture)));
        Assert.False(File.Exists(Path.Combine(Directory.GetParent(f.Root)!.FullName, "msi-handoff.pending")));
        Assert.Equal(1, f.Calls);
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }
}
