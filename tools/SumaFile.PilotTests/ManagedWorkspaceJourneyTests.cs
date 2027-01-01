using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("current")]
    [InlineData("backup")]
    [InlineData("both")]
    [InlineData("future")]
    [InlineData("future-backup")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    public async Task ManagedTransactionJourneyRequiresAReadableWorkspaceBeforeTrial(string failure)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var current = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName);
        var backup = current + ".bak";
        if (failure is "current" or "backup" or "both")
        {
            if (failure != "backup") File.WriteAllBytes(current, [1, 2, 3]);
            if (failure != "current") File.WriteAllBytes(backup, [4, 5, 6]);
        }
        else
        {
            // A usable old layout cannot vouch for an unsupported document
            // in the other slot. Both slots must be checked independently.
            SeedPinnedBackup(f, Guid.NewGuid());
            File.Copy(backup, current, overwrite: true);
            var key = Encoding.UTF8.GetBytes("SumaFile.workspace.v1\0" + PilotEndpoint.Identity(f.Profile));
            const DataProtectionScope scope = DataProtectionScope.CurrentUser;
            var document = JsonNode.Parse(ProtectedData.Unprotect(File.ReadAllBytes(backup), key, scope))!;
            document["Version"] = 99;
            var json = failure == "malformed" ? "{" : document.ToJsonString();
            var data = failure == "oversized" ? new byte[32769] :
                ProtectedData.Protect(Encoding.UTF8.GetBytes(json), key, scope);
            File.WriteAllBytes(failure == "future-backup" ? backup : current, data);
            CheckPinnedPanes(f, PilotWorkspaceCheckpoint.Load(f.Profile));
        }
        var before = WorkspaceHashes(current);
        var trial = false;
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
            cut: phase => trial |= phase == PilotPhase.Trial);
        Assert.Equal(PilotPhase.Deferred, state.Phase);
        Assert.True(state.AllowsLaunch);
        Assert.False(trial);
        Assert.Equal(before, WorkspaceHashes(current));
    }

    [Theory]
    [InlineData("backup-only")]
    [InlineData("torn-backup")]
    [InlineData("changed-during-trial")]
    public async Task ManagedTransactionJourneyProtectsReadableWorkspaceCopies(string scenario)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var current = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName);
        var backup = current + ".bak";
        var first = Guid.NewGuid();
        SeedPinnedBackup(f, first);
        if (scenario == "backup-only") File.Delete(current);
        else
        {
            File.Copy(backup, current, overwrite: true);
            if (scenario == "torn-backup") File.WriteAllBytes(backup, [1, 2, 3]);
        }
        var expected = WorkspaceHashes(current);
        var changed = scenario == "changed-during-trial";
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
            cut: phase =>
            {
                if (!changed || phase != PilotPhase.Trial) return;
                // Reprotect the same content. Reading the pinned handle must
                // not leave the digest at EOF and hide this byte change.
                var saved = PilotWorkspaceCheckpoint.Load(f.Profile);
                PilotWorkspaceCheckpoint.Save(f.Profile, saved.Layout!, saved.OperationIds);
                Assert.NotEqual(expected.Current, Hash(current));
                expected = WorkspaceHashes(current);
            });
        Assert.Equal(changed ? PilotPhase.Rescue : PilotPhase.Stable, state.Phase);
        Assert.Equal(!changed, state.AllowsLaunch);
        Assert.Equal(expected, WorkspaceHashes(current));
        var after = PilotWorkspaceCheckpoint.Load(f.Profile);
        Assert.Equal(scenario == "backup-only", after.FromBackup);
        Assert.Equal(first, Assert.Single(after.OperationIds));
        CheckPinnedPanes(f, after);
    }

    private static (string? Current, string? Backup) WorkspaceHashes(string current)
    {
        static string? Digest(string path) => File.Exists(path) ? Hash(path) : null;
        return (Digest(current), Digest(current + ".bak"));
    }
}
