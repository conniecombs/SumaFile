using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class ProfileFixture
    {
        public string Root { get; }
        public string Profile => Path.Combine(Root, "profile");
        public string Input(string name) => Path.Combine(Root, "input", name);
        public string Output(string name) => Path.Combine(Root, "output", name);
        public ProfileFixture(bool shared = true, string? stage = null, bool managed = false)
        {
            Root = stage is null ? Directory.CreateTempSubdirectory("sumafile-shared-").FullName
                : Path.Combine(stage, managed ? Guid.NewGuid().ToString("N") : $"smoke-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Profile);
            Directory.CreateDirectory(Path.Combine(Root, "input"));
            Directory.CreateDirectory(Path.Combine(Root, "output"));
            if (shared) LocalCopyPilot.CreateSharedProfile(Profile);
        }
        public Guid Reserve(string name)
        {
            if (!File.Exists(Input(name))) File.WriteAllText(Input(name), $"original bytes of {name}");
            return LocalCopyPilot.ReserveShared(Profile, Input(name), Output(name));
        }
        public Task<LocalCopyReceipt> Submit(NamedPipeJsonClient client, Guid id, string name, CancellationToken token) =>
            client.SubmitLocalCopyAsync(id.ToString("N"), Input(name), Output(name), token);
        public void CheckHistory(long total, long eligible)
        {
            using var db = new LocalDatabase(Path.Combine(Profile, "copy-history.db"), readOnly: true);
            Assert.Equal(total, db.Scalar("SELECT count(*) FROM copy_history"));
            Assert.Equal(eligible, db.Scalar("SELECT count(*) FROM copy_history WHERE undo_eligible=1"));
        }
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedProfilesRefuseTheEntireLegacyCommandSurface(bool shared)
    {
        var f = new ProfileFixture(shared);
        const string name = "isolation.bin";
        File.WriteAllText(f.Input(name), "must survive");
        var id = shared ? f.Reserve(name) : LocalCopyPilot.Reserve(f.Profile, f.Input(name), f.Output(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            foreach (var method in Protocol.DomainMethods)
            {
                var error = await Assert.ThrowsAsync<IpcException>(() => client.InvokeAsync(method, new { }, ct));
                Assert.Equal(IpcErrorKind.MethodNotFound, error.Kind);
            }
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct)).State);
            if (!shared)
                await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyAdmissionAsync(ct));
        }, ct, shared);
        Assert.Equal(0, count);
        Assert.Equal("must survive", File.ReadAllText(f.Input(name)));
        Assert.False(File.Exists(f.Output(name)));
        Assert.Empty(Directory.EnumerateFiles(f.Profile, "metadata.db*"));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(8)]
    public async Task BoundedListenersCanMissHintsAndReplayEveryChange(int slots)
    {
        var f = new ProfileFixture();
        var id = f.Reserve("watch.bin");
        var legacy = new TransferQueueStore(f.Profile);
        Assert.Throws<InvalidDataException>(() => legacy.Reserve([f.Input("watch.bin")], Path.GetDirectoryName(f.Output("watch.bin"))!, false));
        Assert.Throws<InvalidDataException>(() => legacy.Claim(id));
        Assert.Empty(legacy.Available());
        Assert.Single(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await AssertLaunchRefusedAsync(f.Profile, "Mismatched local copy profile", ct);
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            await AssertLaunchRefusedAsync(f.Profile, "Cannot claim local copy profile", ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            await Assert.ThrowsAsync<IpcException>(() => client.WaitLocalCopyChangeAsync("old", 0, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.WaitLocalCopyChangeAsync(epoch, 1, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.WaitLocalCopyChangeAsync(epoch, -1, ct));
            var listeners = Enumerable.Range(0, slots).Select(_ => client.WaitLocalCopyChangeAsync(epoch, 0, ct)).ToArray();
            await Assert.ThrowsAsync<IpcException>(() => client.WaitLocalCopyChangeAsync(epoch, 0, ct));
            Assert.Equal("completed", (await f.Submit(client, id, "watch.bin", ct)).Status);
            Assert.All(await Task.WhenAll(listeners), value => Assert.InRange(value, 1L, 2L));
            // A listener attaching after both commits can skip straight to the
            // latest hint. It still projects every entry through the page API.
            Assert.Equal(2, await client.WaitLocalCopyChangeAsync(epoch, 0, ct));
            var ack = client.WaitLocalCopyChangeAsync(epoch, 2, ct);
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(3, await ack);
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(3, await client.WaitLocalCopyChangeAsync(epoch, 3, ct));
            f.CheckHistory(1, 1);
        }, ct, shared: true);
        Assert.Equal(1, count);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task SharedClaimsFreezeAndReplaySurviveRestart(int pageSize)
    {
        var f = new ProfileFixture();
        var first = f.Reserve("a.bin");
        var rival = f.Reserve("a.bin");
        var other = f.Reserve("b.bin");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var oldEpoch = "";
        var command = Guid.NewGuid().ToString("N");
        var inWorker = pageSize == 2;
        var hold = inWorker ? "hold-before-promotion" : "hold-after-acceptance";
        var count = await WithServiceAsync(f.Profile, first, hold, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            Assert.False(open.Frozen);
            Assert.False(open.Drained);
            Assert.Equal(0, open.Version);
            oldEpoch = open.Epoch;
            Assert.Equal(0, await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
            var pending = f.Submit(client, first, "a.bin", ct);
            var marker = Path.Combine(f.Profile, inWorker ? "promotion.ready" : "acceptance.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
            var before = await client.GetLocalCopyPageAsync("", 0, 0, 1, ct);
            Assert.Equal("accepted", Assert.Single(before.Entries).State);
            Assert.Equal(1, before.HighWater);
            await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, "a.bin", ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(rival.ToString("N"), ct)).State);

            // A worker already publishing may own the drive's only I/O slot.
            // Path admission for a sibling is independent of that resource limit.
            var independent = f.Submit(client, other, "b.bin", ct);
            if (inWorker)
            {
                while (!independent.IsCompleted &&
                       (await client.GetLocalCopySnapshotAsync(other.ToString("N"), ct)).State == "proposed")
                    await Task.Delay(10, ct);
            }
            else Assert.Equal("completed", (await independent).Status);
            Assert.False(File.Exists(f.Output("a.bin")));
            var frozen = await client.SetLocalCopyAdmissionAsync(open.Epoch, command, 0, true, ct);
            Assert.True(frozen.Frozen);
            Assert.False(frozen.Drained);
            Assert.Equal(1, frozen.Version);
            Assert.Equal(frozen, await client.SetLocalCopyAdmissionAsync(open.Epoch, command, 0, true, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyAdmissionAsync(open.Epoch, command, 0, false, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"), 0, false, ct));
            var waiting = f.Reserve("c.bin");
            await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, waiting, "c.bin", ct));
            Assert.False(File.Exists(f.Output("c.bin")));
            File.Delete(marker);
            Assert.Equal("completed", (await pending).Status);
            Assert.Equal("completed", (await independent).Status);
            Assert.Equal(Hash(f.Input("b.bin")), Hash(f.Output("b.bin")));
            Assert.True((await client.GetLocalCopyAdmissionAsync(ct)).Drained);
            Assert.Empty((await client.GetLocalCopyPageAsync(open.Epoch, 1, before.HighWater, 2, ct)).Entries);
            var firstScan = await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct);
            Assert.Equal(4, firstScan);
            Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
            f.CheckHistory(2, 2);
        }, ct, shared: true, expectedAcks: 2);
        Assert.Equal(2, count);
        Assert.Equal(Hash(f.Input("a.bin")), Hash(f.Output("a.bin")));

        count = await WithServiceAsync(f.Profile, rival, null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(state.Frozen && state.Drained);
            Assert.NotEqual(oldEpoch, state.Epoch);
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyPageAsync(oldEpoch, 1, 4, 2, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyPageAsync(state.Epoch, 0, 99, 1, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SetLocalCopyAdmissionAsync(oldEpoch, Guid.NewGuid().ToString("N"), 1, false, ct));
            await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, "a.bin", ct));
            var resumed = await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"), 1, false, ct);
            Assert.False(resumed.Frozen);
            Assert.Equal(2, resumed.Version);
            // Replaying an earlier freeze must not undo a later thaw.
            Assert.Equal(resumed, await client.SetLocalCopyAdmissionAsync(state.Epoch, command, 0, true, ct));
            Assert.Equal("failed", (await f.Submit(client, rival, "a.bin", ct)).Status);
            Assert.Equal("completed", (await f.Submit(client, first, "a.bin", ct)).Status);
            Assert.Equal(8, await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
            Assert.Equal(9, await LocalCopyReplay.CatchUpAsync(client, f.Profile, pageSize, ct));
            f.CheckHistory(3, 2);
        }, ct, shared: true, expectedAcks: 1);
        Assert.Equal(0, count);
        Assert.Equal(Hash(f.Input("a.bin")), Hash(f.Output("a.bin")));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("after-acceptance")]
    [InlineData("before-promotion")]
    [InlineData("after-promotion")]
    [InlineData("after-receipt")]
    public async Task SharedCrashRetainsTheClaimAndOneOrderedOutcome(string cut)
    {
        var f = new ProfileFixture();
        var first = f.Reserve("held.txt");
        var rival = f.Reserve("held.txt");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var published = await WithServiceAsync(f.Profile, first, cut, async client =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, first, "held.txt", ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true);
        Assert.Equal(cut is "after-promotion" or "after-receipt" ? 1 : 0, published);
        var complete = cut == "after-receipt";
        var next = await WithServiceAsync(f.Profile, first, null, async client =>
        {
            var page = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(complete ? 2 : 1, page.HighWater);
            if (!complete) await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, "held.txt", ct));
            var receipt = await client.GetLocalCopyReceiptAsync(first.ToString("N"), ct);
            Assert.Equal(complete ? "completed" : "needsReview", receipt.Status);
            Assert.Equal(receipt, await f.Submit(client, first, "held.txt", ct));
            Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            if (!complete) await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, "held.txt", ct));
            var next = f.Reserve("other.txt");
            Assert.Equal("completed", (await f.Submit(client, next, "other.txt", ct)).Status);
            Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            f.CheckHistory(2, complete ? 2 : 1);
            var frozen = await client.SetLocalCopyAdmissionAsync(page.Epoch, Guid.NewGuid().ToString("N"), 0, true, ct);
            Assert.True(frozen.Frozen);
            Assert.Equal(complete, frozen.Drained);
        }, ct, shared: true);
        Assert.Equal(1, next);
        Assert.Equal(published == 1, File.Exists(f.Output("held.txt")));
        if (published == 1) Assert.Equal(Hash(f.Input("held.txt")), Hash(f.Output("held.txt")));
        Directory.Delete(f.Root, recursive: true);
    }
}
