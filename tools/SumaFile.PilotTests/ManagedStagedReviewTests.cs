using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionCarriesAnAcknowledgedStagedInterruptionWithoutGrantingUndo(bool rollback)
    {
        using var setup = new ManagedSetup();
        var receipt = await PreserveInterruptionAsync(setup, publish: true);
        var f = Assert.Single(setup.Profiles);
        var ticket = Path.Combine(f.Profile, "transfer-queue", receipt.OperationId + ".queue");
        using (var db = new LocalDatabase(ticket, readOnly: true))
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_stage"));
        var input = FileRevision.Read(receipt.Source);
        var output = FileRevision.Read(receipt.Destination);
        var before = Hash(ticket);
        var contents = Hash(receipt.Source);
        Assert.Equal(contents, Hash(receipt.Destination));
        if (rollback)
        {
            await InterruptAsync(setup, setup.Request(), "Committed");
            var result = await setup.Install.RecoverAsync(setup.Build);
            Assert.True(result.Phase == PilotPhase.RolledBack, result.Result);
            Assert.Equal(64, Assert.Single(result.Evidence).RollbackProof?.Length);
        }
        else
        {
            var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
            Assert.True(result.Phase == PilotPhase.Stable, result.Result);
            Assert.Equal(64, Assert.Single(result.Evidence).StartupProof?.Length);
        }
        Assert.Equal(before, Hash(ticket));
        Assert.Equal(input, FileRevision.Read(receipt.Source));
        Assert.Equal(output, FileRevision.Read(receipt.Destination));
        Assert.Equal(contents, Hash(receipt.Destination));
        await setup.LaunchAsync(f);
        await using var reopened = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        Assert.Empty(await reopened.Client.GetLocalCopyReviewsAsync(reopened.Epoch, setup.Ct));
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(reopened.Client, f.Profile, setup.Held, setup.Ct));
        f.CheckHistory(1, 0);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("sidecar")]
    [InlineData("folder journal")]
    [InlineData("folder journal after commit")]
    [InlineData("intent")]
    [InlineData("redirect")]
    [InlineData("identity")]
    [InlineData("changed bytes")]
    [InlineData("changed after commit")]
    public async Task ManagedTransactionStagedInterruptionRefusesChangedEvidence(string change)
    {
        using var setup = new ManagedSetup();
        var receipt = await PreserveInterruptionAsync(setup, publish: true);
        var f = Assert.Single(setup.Profiles);
        var ticket = Path.Combine(f.Profile, "transfer-queue", receipt.OperationId + ".queue");
        var source = FileRevision.Read(receipt.Source);
        var target = receipt.Destination;
        var committed = change.EndsWith(" after commit", StringComparison.Ordinal);
        if (committed) await InterruptAsync(setup, setup.Request(), "Committed");
        string? occupied = null;
        using (var db = new LocalDatabase(ticket))
        {
            var shared = change.StartsWith("folder journal", StringComparison.Ordinal);
            if (change is "stage" or "sidecar" || shared)
            {
                using var stage = db.Prepare("SELECT path FROM copy_stage");
                Assert.True(stage.Read());
                occupied = change switch
                {
                    "stage" => stage.Text(0),
                    "sidecar" => stage.Text(0) + ".state",
                    _ => Path.Combine(Path.GetDirectoryName(target)!, ".sumafile-transfer.0123456789abcdef.0.sumafile-partial.state"),
                };
                Assert.Equal(Path.GetDirectoryName(target), Path.GetDirectoryName(occupied));
                using (var file = File.Open(occupied, FileMode.CreateNew)) file.WriteByte(42);
                if (shared) File.SetAttributes(occupied, FileAttributes.Hidden);
            }
            else if (change == "intent") db.Execute("UPDATE copy_stage SET intent_digest='other'");
            else if (change == "redirect") db.Execute("UPDATE copy_stage SET path=path||'.other'");
            else if (change == "identity") db.Execute("UPDATE copy_stage SET file_id='1.2'");
            else
            {
                var stamp = File.GetLastWriteTimeUtc(target);
                var bytes = File.ReadAllBytes(target);
                bytes[0] ^= 1;
                File.WriteAllBytes(target, bytes);
                File.SetLastWriteTimeUtc(target, stamp);
                Assert.True(LocalCopyPilot.VerifiedPublication(source, FileRevision.Read(target)));
            }
        }
        var current = Hash(target);
        var original = Hash(ticket);
        var result = committed ? await setup.Install.RecoverAsync(setup.Build)
            : await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.Equal(committed ? PilotPhase.Rescue : PilotPhase.Deferred, result.Phase);
        if (committed) Assert.False(result.AllowsLaunch);
        else Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.Equal(original, Hash(ticket));
        Assert.Equal(source, FileRevision.Read(receipt.Source));
        Assert.Equal(current, Hash(target));
        if (occupied is not null) Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(occupied));
        f.CheckHistory(1, 0);
    }
}
