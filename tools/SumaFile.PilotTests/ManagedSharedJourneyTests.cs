using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task<LocalCopyReceipt> InterruptManagedCopyAsync(ManagedSetup setup, bool publish = false)
    {
        var f = Assert.Single(setup.Profiles);
        const string name = "active.txt";
        var ct = setup.Ct;
        var endpoint = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(f.Profile, setup.Build.Digest));
        await using (var first = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            await OpenManagedAdmission(first.Client, ct);
            using var engine = endpoint.OpenEngine(setup.Build.Root);
            Assert.NotNull(engine);
            Assert.Equal(first.EngineId, engine.Id);
            var pending = f.Submit(first.Client, setup.Held, name, ct);
            var marker = Path.Combine(f.Profile, "acceptance.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);

            // Keep the catalog readable while preventing the final commit.
            // The engine records its stage in the separate ticket first.
            using var reader = publish ? new LocalDatabase(Path.Combine(f.Profile, "transfer-queue", "copy-index.db"),
                ct, readOnly: true) : null;
            if (reader is not null)
            {
                reader.Execute("BEGIN");
                Assert.Equal(1, reader.Scalar("SELECT count(*) FROM pending"));
                File.Delete(marker);
                while (!File.Exists(f.Output(name)) && !pending.IsCompleted) await Task.Delay(10, ct);
                Assert.True(File.Exists(f.Output(name)));
                Assert.False(pending.IsCompleted);
            }
            else
            {
                // An external provider may publish before the reply is lost.
                File.Copy(f.Input(name), f.Output(name));
            }

            engine.Kill(entireProcessTree: false);
            await engine.WaitForExitAsync(ct);
            reader?.Execute("ROLLBACK");
            Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => pending)).Kind);
            File.Delete(marker);
        }

        LocalCopyReceipt review;
        await using (var survivor = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            Assert.NotEqual(endpoint.Epoch, survivor.Epoch);
            review = await LocalCopyPilot.GetReceiptAsync(survivor.Client, f.Profile, setup.Held, ct);
            Assert.Equal("needsReview", review.Status);
            Assert.Equal("interrupted", review.Reason);
            Assert.False(review.UndoEligible);
        }
        return review;
    }

    [Fact]
    public async Task ManagedTransactionJourneyUncertainPublicationBlocksRivalWriterAndMaintenance()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(hold: true);
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        const string name = "active.txt";
        var source = f.Input(name);
        var target = f.Output(name);
        var member = Path.Combine(f.Profile, "pilot-member.bin");
        var membership = Hash(member);
        var original = Hash(source);
        var review = await InterruptManagedCopyAsync(setup);
        var visible = FileRevision.Read(target);

        // A second local service stands in for a competing installation.
        // Test the maintenance prerequisite for removal, never an uninstaller.
        await AssertLaunchRefusedAsync(f.Profile, "Cannot claim local copy profile", ct);
        Assert.Null(await PilotMaintenance.TryAcquireAsync(setup.Build, f.Profile, ct));
        var deferred = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.True(deferred.Phase == PilotPhase.Deferred, deferred.Result);
        Assert.Equal(setup.Baseline.Digest, deferred.Selected.Digest);
        Assert.False(Assert.Single(deferred.Evidence).Exited);

        await using var current = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var client = current.Client;
        Assert.False((await client.GetLocalCopyAdmissionAsync(ct)).Frozen);
        Assert.Equal(review, await f.Submit(client, setup.Held, name, ct));
        var rival = f.Reserve(name);
        var denied = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, name, ct));
        Assert.NotEqual(IpcErrorKind.Transport, denied.Kind);
        Assert.Equal("proposed", (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, rival, ct)).State);
        Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
        f.CheckHistory(1, 0);

        // A review hold is scoped to its resources. The surviving owner
        // continues to serve unrelated work without replaying the publication.
        var independent = f.Reserve("independent.txt");
        Assert.Equal("published", (await LocalCopyPilot.SubmitAsync(client, f.Profile, independent, ct)).Reason);
        f.CheckHistory(2, 1);
        Assert.Equal(membership, Hash(member));
        Assert.Equal(visible, FileRevision.Read(target));
        Assert.Equal(original, Hash(source));
        Assert.Equal(original, Hash(target));
    }
}
