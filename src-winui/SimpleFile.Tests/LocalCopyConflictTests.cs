using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedConflictRequiresFreshEvidenceAndReplaysOnlyTheExactSkip(bool replaceSource)
    {
        var f = new ProfileFixture();
        const string name = "conflict.bin";
        const string sibling = "independent.bin";
        var id = f.Reserve(name);
        var operation = id.ToString("N");
        var other = f.Reserve(sibling);
        var source = f.Input(name);
        var target = f.Output(name);
        File.WriteAllText(target, "already belongs to somebody");
        var sourceHash = Hash(source);
        var targetHash = Hash(target);
        var command = Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyConflict? reviewed = null;
        LocalCopyReceipt? skipped = null;
        LocalCopyChange[]? events = null;

        Task<LocalCopyReceipt> Resolve(NamedPipeJsonClient client, string epoch, LocalCopyConflict review,
            string commandId, string decision = "skip") => client.ResolveLocalCopyConflictAsync(
                epoch, operation, commandId, review.ConflictId, review.Version, decision, ct);

        var publications = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            var epoch = open.Epoch;
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyConflictAsync("stale", operation, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyConflictAsync(epoch, other.ToString("N"), ct));
            var initial = await client.GetLocalCopyConflictAsync(epoch, operation, ct);
            Assert.Equal(epoch, initial.Epoch);
            Assert.Equal(operation, initial.OperationId);
            Assert.False(string.IsNullOrWhiteSpace(initial.ConflictId));
            Assert.False(string.IsNullOrWhiteSpace(initial.Version));
            Assert.False(string.IsNullOrWhiteSpace(initial.SourceRevision));
            Assert.False(string.IsNullOrWhiteSpace(initial.DestinationRevision));

            // Review must return without retaining either file or the operation lease.
            using (TransferTicket.AcquireLease(new TransferQueueStore(f.Profile).TicketPrefix(id)))
            using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None))
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal("completed", (await LocalCopyPilot.SubmitAsync(client, f.Profile, other, ct)).Status);
            }
            Assert.Equal(Hash(f.Input(sibling)), Hash(f.Output(sibling)));
            var frozen = await client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"), open.Version, true, ct);
            Assert.True(frozen.Frozen && frozen.Drained);
            await Assert.ThrowsAsync<IpcException>(() => Resolve(client, epoch, initial, Guid.NewGuid().ToString("N")));
            var thawed = await client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"), frozen.Version, false, ct);
            Assert.False(thawed.Frozen);
            await Assert.ThrowsAsync<IpcException>(() => Resolve(client, epoch, initial, Guid.NewGuid().ToString("N"), "replace"));
            Assert.Equal(sourceHash, Hash(source));
            Assert.Equal(targetHash, Hash(target));

            // Replace the entry with different bytes, preserving both size and last-write time.
            var path = replaceSource ? source : target;
            var stamp = File.GetLastWriteTimeUtc(path);
            var replacement = Path.Combine(f.Root, "replacement.bin");
            var bytes = File.ReadAllBytes(path);
            bytes[0] ^= 1;
            File.WriteAllBytes(replacement, bytes);
            File.SetLastWriteTimeUtc(replacement, stamp);
            File.Move(replacement, path, overwrite: true);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            if (replaceSource) sourceHash = Hash(source);
            else targetHash = Hash(target);
            await Assert.ThrowsAsync<IpcException>(() => Resolve(client, epoch, initial, Guid.NewGuid().ToString("N")));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(operation, ct)).State);

            var current = await client.GetLocalCopyConflictAsync(epoch, operation, ct);
            Assert.NotEqual(initial.Version, current.Version);
            if (replaceSource) Assert.NotEqual(initial.SourceRevision, current.SourceRevision);
            else Assert.NotEqual(initial.DestinationRevision, current.DestinationRevision);
            reviewed = current;
            var receipt = await Resolve(client, epoch, current, command);
            Assert.Equal("failed", receipt.Status);
            Assert.Equal("destinationExists", receipt.Reason);
            Assert.Equal(current.SourceRevision, receipt.SourceRevision);
            Assert.False(receipt.UndoEligible);
            Assert.Null(receipt.Revision);
            Assert.Equal(receipt, await Resolve(client, epoch, current, command));
            await Assert.ThrowsAsync<IpcException>(() => Resolve(client, epoch, initial, command));
            skipped = receipt;
            Assert.Equal(5, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            var page = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(6, page.HighWater);
            Assert.Equal(["accepted", "failed", "acknowledged"],
                page.Entries.Where(change => change.OperationId == operation).Select(change => change.State));
            Assert.Equal(["accepted", "completed", "acknowledged"],
                page.Entries.Where(change => change.OperationId == other.ToString("N")).Select(change => change.State));
            events = page.Entries;
        }, ct, shared: true);
        Assert.Equal(1, publications);
        f.CheckHistory(2, 1);
        Assert.Equal(sourceHash, Hash(source));
        Assert.Equal(targetHash, Hash(target));

        var saved = Assert.IsType<LocalCopyConflict>(reviewed);
        var replayed = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.NotEqual(saved.Epoch, epoch);
            await Assert.ThrowsAsync<IpcException>(() => Resolve(client, saved.Epoch, saved, command));
            Assert.Equal(skipped, await Resolve(client, epoch, saved, command));
            Assert.Equal(6, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(events, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).Entries);
        }, ct, shared: true);
        Assert.Equal(0, replayed);
        f.CheckHistory(2, 1);
        Assert.Equal(sourceHash, Hash(source));
        Assert.Equal(targetHash, Hash(target));
        Directory.Delete(f.Root, recursive: true);
    }
}
