using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Exercise the actual opt-in startup path. Never rewrite the old binding in the client.
    private static async Task MigrationLaunchAsync(string profile, Guid id, int expectedExit, CancellationToken ct,
        string? cut = null, bool singleTicket = false)
    {
        var pipe = $"SumaFile.MigrationTest.{Guid.NewGuid():N}";
        var start = StartInfo(profile, id, cut, pipe);
        if (singleTicket)
            start.Environment.Remove("SUMAFILE_COPY_MIGRATE_FROM");
        else
        {
            start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
            start.Environment["SUMAFILE_COPY_MIGRATE_FROM"] = id.ToString("N");
        }
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start)!;
        job.Assign(process);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        if (expectedExit == 0)
        {
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await process.StandardInput.WriteLineAsync(secret);
            process.StandardInput.Close();
            await using var client = await NamedPipeJsonClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10),
                PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                    BackendSession.ServerProcessId(stream), process.Id), ct);
            var handshake = await client.HandshakeAsync(secret, ct);
            Assert.Equal(Protocol.PilotDomainMethodCount, handshake.MethodCount);
            Assert.False(string.IsNullOrWhiteSpace((await client.GetLocalCopyAdmissionAsync(ct)).Epoch));
            await client.ShutdownAsync(ct);
        }
        else process.StandardInput.Close();
        await process.WaitForExitAsync(ct);
        var error = await stderr;
        Assert.True(process.ExitCode == expectedExit, $"Migration exited with {process.ExitCode}. {error}");
        Assert.DoesNotContain("auth token is required", error);
        Assert.DoesNotContain("after-promotion", await stdout);
    }

    [LocalCopyServiceTheory]
    [InlineData("claimed")]
    [InlineData("live-owner")]
    [InlineData("wrong-guid")]
    [InlineData("damaged")]
    [InlineData("legacy-v1")]
    [InlineData("legacy-v2")]
    [InlineData("legacy-v3")]
    public async Task MigrationRefusesUnownedOrIncompatibleQueuesWithoutChangingFiles(string scenario)
    {
        var f = new ProfileFixture(shared: false);
        var source = f.Input("one.bin");
        var target = f.Output("one.bin");
        File.WriteAllText(source, "source must survive");
        var id = LocalCopyPilot.Reserve(f.Profile, source, target);
        var queue = new TransferQueueStore(f.Profile);
        var prefix = queue.TicketPrefix(id);
        var owner = Path.Combine(f.Profile, "local-copy.owner");
        var folder = Path.GetDirectoryName(prefix)!;
        if (scenario == "damaged")
        {
            using var db = new LocalDatabase(prefix + ".queue");
            db.Execute("UPDATE proposal SET checksum='wrong'");
        }
        if (scenario.StartsWith("legacy-", StringComparison.Ordinal))
        {
            // Seed a mixed queue with the ordinary writer's real header and item checksums.
            var legacy = Guid.NewGuid();
            var destination = Path.GetDirectoryName(target)!;
            using var ticket = new TransferTicket(legacy, queue.TicketPrefix(legacy));
            ticket.Create([source], destination, false,
                scenario == "legacy-v3" ? [new() { Source = source, Destination = target }] : null,
                scenario == "legacy-v2" ? new TransferTarget(destination, destination, "original") : null,
                null, syncReview: scenario == "legacy-v3");
        }
        var originals = Directory.GetFiles(folder, "*.queue").Append(owner).Append(source)
            .ToDictionary(path => path, Hash);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        Task Refused() => MigrationLaunchAsync(f.Profile, scenario == "wrong-guid" ? Guid.NewGuid() : id, 1, ct);
        if (scenario == "live-owner")
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, _ => Refused(), ct));
        else
        {
            using var claim = scenario == "claimed" ? TransferTicket.AcquireLease(prefix) : null;
            await Refused();
        }
        foreach (var (path, hash) in originals) Assert.Equal(hash, Hash(path));
        Assert.False(File.Exists(Path.Combine(folder, "copy-index.db")));
        Assert.False(File.Exists(target));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("proposed", null)]
    [InlineData("acknowledged", "migration-before-fence")]
    [InlineData("after-acceptance", "migration-fenced")]
    [InlineData("after-acceptance", "migration-created")]
    [InlineData("acknowledged", "migration-committed")]
    [InlineData("after-promotion", "migration-indexed")]
    [InlineData("reviewed", null)]
    [InlineData("collision", null)]
    [InlineData("unacknowledged", null)]
    [InlineData("unacknowledged", "migration-before-truncate")]
    [InlineData("projected", "migration-bound")]
    [InlineData("acknowledged", null)]
    [InlineData("acknowledged", "migration-before-commit")]
    [InlineData("replaced", null)]
    public async Task MigrationPreservesOperationReceiptAndUndoAcrossRestarts(string scenario, string? cut)
    {
        var f = new ProfileFixture(shared: false);
        const string name = "original.bin";
        var source = f.Input(name);
        var target = f.Output(name);
        File.WriteAllText(source, "original bytes");
        var inputHash = Hash(source);
        var id = LocalCopyPilot.Reserve(f.Profile, source, target);
        var queue = new TransferQueueStore(f.Profile);
        var ticket = queue.TicketPrefix(id) + ".queue";
        var owner = Path.Combine(f.Profile, "local-copy.owner");
        var history = Path.Combine(f.Profile, "copy-history.db");
        var abandoned = scenario is "after-acceptance" or "after-promotion";
        var review = abandoned || scenario == "reviewed";
        var acknowledged = scenario is "acknowledged" or "replaced" or "reviewed";
        var expected = review ? "needsReview" : scenario == "collision" ? "failed" : "completed";
        var eligible = expected == "completed" ? 1 : 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        LocalCopyReceipt? original = null;
        if (scenario != "proposed")
        {
            if (scenario == "collision") File.WriteAllText(target, "existing file");
            var stop = abandoned ? scenario : review ? "after-acceptance" : null;
            var published = await WithServiceAsync(f.Profile, id, stop, async client =>
            {
                if (review)
                {
                    var lost = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, id, name, ct));
                    Assert.Equal(IpcErrorKind.Transport, lost.Kind);
                    return;
                }
                original = acknowledged
                    ? await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct)
                    : await f.Submit(client, id, name, ct);
                Assert.Equal(expected, original.Status);
                if (scenario == "projected") LocalCopyPilot.Project(f.Profile, id, original, ct);
            }, ct);
            Assert.Equal(scenario == "after-promotion" ? 1 : eligible, published);
            if (scenario == "reviewed")
            {
                Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
                {
                    original = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
                    Assert.Equal("needsReview", original.Status);
                }, ct));
            }
            if (acknowledged || scenario == "projected") f.CheckHistory(1, eligible);
        }
        if (scenario == "replaced")
        {
            File.Move(target, target + ".old");
            File.WriteAllText(target, "another owner's file");
        }
        var ticketHash = Hash(ticket);
        var historyHash = File.Exists(history) ? Hash(history) : null;
        var targetHash = File.Exists(target) ? Hash(target) : null;
        void AssertUnchanged()
        {
            Assert.Equal(ticketHash, Hash(ticket));
            Assert.Equal(historyHash, File.Exists(history) ? Hash(history) : null);
            Assert.Equal(inputHash, Hash(source));
            Assert.Equal(targetHash, File.Exists(target) ? Hash(target) : null);
        }

        if (cut is not null)
        {
            await MigrationLaunchAsync(f.Profile, id, 86, ct, cut);
            AssertUnchanged();
            if (cut == "migration-before-fence")
            {
                Assert.Equal(id.ToString("N"), File.ReadAllText(owner));
                Assert.False(File.Exists(Path.Combine(f.Profile, "transfer-queue", "copy-index.db")));
            }
            else await MigrationLaunchAsync(f.Profile, id, 1, ct, singleTicket: true);
        }
        await MigrationLaunchAsync(f.Profile, id, 0, ct);
        Assert.Equal("shared-v1", File.ReadAllText(owner));
        await MigrationLaunchAsync(f.Profile, id, 0, ct);
        await MigrationLaunchAsync(f.Profile, id, 1, ct, singleTicket: true);
        await AssertLaunchRefusedAsync(f.Profile, "reserved for an isolated local copy", ct, legacy: true);
        Assert.Empty(queue.Available());
        Assert.Throws<InvalidDataException>(() => queue.Claim(id));
        Assert.Throws<InvalidDataException>(() => queue.Reserve([source], Path.GetDirectoryName(target)!, false));
        AssertUnchanged();

        var before = scenario == "proposed" ? 0 : abandoned ? 1 : acknowledged ? 3 : 2;
        LocalCopyChange[] settled = [];
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var initial = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct);
            Assert.Equal(before, initial.HighWater);
            Assert.Equal(original, initial.Receipt);
            Assert.Equal(before, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            if (review)
            {
                var rival = f.Reserve(name);
                await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, rival, name, ct));
            }
            var receipt = scenario == "proposed"
                ? await f.Submit(client, id, name, ct)
                : await client.GetLocalCopyReceiptAsync(id.ToString("N"), ct);
            Assert.Equal(expected, receipt.Status);
            if (original is not null) Assert.Equal(original, receipt);
            original = receipt;
            Assert.Equal(acknowledged ? 3 : 2, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 2, ct));
            settled = (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).Entries;
            Assert.Equal(["accepted", expected, "acknowledged"], settled.Select(change => change.State));
            Assert.Equal(receipt, settled[1].Receipt);
            Assert.Equal(expected == "completed" && scenario != "replaced",
                LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct) is not null);
        }, ct, shared: true);
        Assert.Equal(scenario == "proposed" ? 1 : 0, count);
        var replayed = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            Assert.Equal(original, await f.Submit(client, id, name, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 64, ct));
            Assert.Equal(settled, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).Entries);
        }, ct, shared: true);
        Assert.Equal(0, replayed);
        f.CheckHistory(1, eligible);
        Assert.Equal(inputHash, Hash(source));
        Assert.Equal(scenario == "proposed" ? inputHash : targetHash, File.Exists(target) ? Hash(target) : null);
        Directory.Delete(f.Root, recursive: true);
    }
}
