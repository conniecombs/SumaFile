using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnginePilotAnotherClientCanReviewAnAbandonedConflict(bool useFreshClient)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct);
        const string name = "occupied.bin";
        const string other = "unrelated.bin";
        var operation = f.Reserve(name).ToString("N");
        var sibling = f.Reserve(other);
        File.WriteAllText(f.Output(name), "existing file");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, sibling.ToString("N"));
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var worker = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var epoch = worker.Epoch;
        var initial = await worker.Client.GetLocalCopyAdmissionAsync(ct);
        var open = await worker.Client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"),
            initial.Version, false, ct);

        LocalCopyConflict abandoned;
        Task<LocalCopyReceipt> pending;
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        await using (var reviewer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            abandoned = await reviewer.Client.GetLocalCopyConflictAsync(epoch, operation, ct);
            pending = LocalCopyPilot.SubmitAsync(worker.Client, f.Profile, sibling, ct);
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
        }

        // The prompt disappeared while the other client was copying. No default answer is implied.
        File.WriteAllText(f.Output(name), "external edit after disconnect");
        File.Delete(marker);
        Assert.Equal("completed", (await pending).Status);
        Assert.Equal(Hash(f.Input(other)), Hash(f.Output(other)));
        f.CheckHistory(1, 1);

        LocalCopyReceipt skipped;
        await using (var newcomer = useFreshClient ? await PilotRuntime.ConnectAsync(root, f.Profile, ct) : null)
        {
            var session = newcomer ?? worker;
            Assert.Equal(worker.EngineId, session.EngineId);
            Assert.Equal(epoch, session.Epoch);
            var client = session.Client;
            Task<LocalCopyReceipt> SkipAsync(LocalCopyConflict review) => client.ResolveLocalCopyConflictAsync(
                epoch, operation, Guid.NewGuid().ToString("N"), review.ConflictId, review.Version, "skip", ct);
            var stale = await Assert.ThrowsAsync<IpcException>(() => SkipAsync(abandoned));
            Assert.Contains("files changed", stale.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(operation, ct)).State);
            var fresh = await client.GetLocalCopyConflictAsync(epoch, operation, ct);
            Assert.NotEqual(abandoned.DestinationRevision, fresh.DestinationRevision);
            skipped = await SkipAsync(fresh);
            Assert.Equal("destinationExists", skipped.Reason);
        }
        Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(worker.Client, f.Profile, 1, ct));
        var page = await worker.Client.GetLocalCopyPageAsync(epoch, 0, 0, 64, ct);
        var events = page.Entries.Where(e => e.OperationId == operation).ToArray();
        Assert.Equal(["accepted", "failed", "acknowledged"], events.Select(e => e.State));
        Assert.Equal(skipped, events[1].Receipt);
        Assert.Equal("external edit after disconnect", File.ReadAllText(f.Output(name)));
        f.CheckHistory(2, 1);
        var frozen = await worker.Client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(frozen.Frozen && frozen.Drained);
        await worker.Client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }
}
