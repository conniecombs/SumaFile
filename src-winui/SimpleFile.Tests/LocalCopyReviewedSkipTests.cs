using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class ReviewedSkipTicket(bool nested)
    {
        internal ProfileFixture Fixture { get; } = new();
        internal string Source => Fixture.Input(nested ? @"source\page.txt" : "page.txt");
        internal string Target => Fixture.Output(nested ? @"target\page.txt" : "page.txt");
        internal Guid Id { get; private set; }
        internal string Operation => Id.ToString("N");
        internal string PathOnDisk => new TransferQueueStore(Fixture.Profile).TicketPrefix(Id) + ".queue";
        internal LocalCopyPilot.SkipChoice Choice { get; private set; } = null!;

        internal void Prepare()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Source, "source");
            File.WriteAllText(Target, "target");
            Choice = new(Guid.NewGuid().ToString("N"), FileRevision.Read(Source), FileRevision.Read(Target));
            Id = LocalCopyPilot.ReserveShared(Fixture.Profile, Source, Target, Choice);
        }

        internal void AssertPending(CancellationToken ct)
        {
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReadProposal(Fixture.Profile, Id, ct));
            using var db = new LocalDatabase(PathOnDisk, ct, readOnly: true);
            Assert.Equal(6, db.Scalar("PRAGMA user_version"));
            Assert.Equal(0, db.Scalar("SELECT accepted FROM proposal"));
            Assert.Equal(nested ? 5 : 4, db.Scalar("SELECT layout FROM skip_choice"));
        }

        internal Task<LocalCopyReceipt> Resolve(NamedPipeJsonClient client, string epoch, CancellationToken ct,
            string? command = null, string? version = null) => client.ResolveLocalCopyConflictAsync(
                epoch, Operation, command ?? Choice.CommandId, Operation + "-destination",
                version ?? Choice.Version(Operation), "skip", ct);

        internal async Task RefuseSubmitAsync(NamedPipeJsonClient client, CancellationToken ct)
        {
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(Operation, Source, Target, ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        }
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedSkipSurvivesReopenAndOnlyAnExactConfirmationConvertsTheTicket(bool nested)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var ticket = new ReviewedSkipTicket(nested);
        ticket.Prepare();
        var f = ticket.Fixture;
        ticket.AssertPending(ct);
        string? firstEpoch = null;
        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            firstEpoch = epoch;
            var evidence = await client.GetLocalCopyConflictAsync(epoch, ticket.Operation, ct);
            Assert.Equal(ticket.Choice.Version(ticket.Operation), evidence.Version);
            Assert.Equal(ticket.Choice.SourceRevision, evidence.SourceRevision);
            Assert.Equal(ticket.Choice.DestinationRevision, evidence.DestinationRevision);
            await Assert.ThrowsAsync<IpcException>(() =>
                ticket.Resolve(client, epoch, ct, command: Guid.NewGuid().ToString("N")));
            await Assert.ThrowsAsync<IpcException>(() =>
                ticket.Resolve(client, epoch, ct, version: new string('0', 64)));
            await ticket.RefuseSubmitAsync(client, ct);
            ticket.AssertPending(ct);
        }, ct, shared: true));

        LocalCopyReceipt? saved = null;
        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.NotEqual(firstEpoch, epoch);
            await Assert.ThrowsAsync<IpcException>(() => ticket.Resolve(client, firstEpoch!, ct));
            ticket.AssertPending(ct);
            var receipt = await LocalCopyPilot.SkipReviewedAsync(client, f.Profile, ticket.Id, epoch, ticket.Choice, ct);
            saved = receipt;
            Assert.Equal("failed", receipt.Status);
            Assert.Equal("destinationExists", receipt.Reason);
            Assert.False(receipt.UndoEligible);
            Assert.True(LocalCopyPilot.ReadProposal(f.Profile, ticket.Id, ct).Accepted);
            var state = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, ticket.Id, ct);
            Assert.True(state.Acknowledged);
            Assert.Equal(receipt, state.Receipt);
            using var db = new LocalDatabase(ticket.PathOnDisk, ct, readOnly: true);
            Assert.Equal(nested ? 5 : 4, db.Scalar("PRAGMA user_version"));
            Assert.Equal(1, db.Scalar("SELECT accepted FROM proposal"));
            Assert.Equal(0, db.Scalar("SELECT count(*) FROM sqlite_schema WHERE name='skip_choice'"));
        }, ct, shared: true));
        f.CheckHistory(1, 0);

        File.Move(ticket.Target, ticket.Target + ".preserved");
        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal(saved, await ticket.Resolve(client, epoch, ct));
            await Assert.ThrowsAsync<IpcException>(() =>
                ticket.Resolve(client, epoch, ct, command: Guid.NewGuid().ToString("N")));
            Assert.Equal(saved, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, ticket.Id, ct));
            Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(client, f.Profile, 1, ct));
            var changes = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(["accepted", "failed", "acknowledged"], changes.Entries.Select(entry => entry.State));
            Assert.Equal(saved, changes.Entries[1].Receipt);
        }, ct, shared: true));
        Assert.False(File.Exists(ticket.Target));
        Assert.Equal("target", File.ReadAllText(ticket.Target + ".preserved"));
        Assert.Equal("source", File.ReadAllText(ticket.Source));
        f.CheckHistory(1, 0);
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "source")]
    [InlineData(true, "destination")]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    public async Task ReviewedSkipCannotBeRetargetedOrReusedForCopyAfterReopen(bool nested, string change)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var ticket = new ReviewedSkipTicket(nested);
        ticket.Prepare();
        var f = ticket.Fixture;
        var kept = Path.Combine(f.Root, "preserved");
        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var original = await client.GetLocalCopyConflictAsync(epoch, ticket.Operation, ct);
            if (change != "missing")
            {
                var path = change == "source" ? ticket.Source : ticket.Target;
                var replacement = Path.Combine(f.Root, "replacement");
                File.WriteAllText(replacement, "edited");
                File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
                File.Move(replacement, path, true);
                // A caller who can read the new revisions cannot reuse the old decision.
                var fresh = new LocalCopyPilot.SkipChoice(ticket.Choice.CommandId,
                    FileRevision.Read(ticket.Source), FileRevision.Read(ticket.Target));
                Assert.NotEqual(original.Version, fresh.Version(ticket.Operation));
                await Assert.ThrowsAsync<IpcException>(() => ticket.Resolve(client, epoch, ct,
                    version: fresh.Version(ticket.Operation)));
                await Assert.ThrowsAsync<IpcException>(() => ticket.Resolve(client, epoch, ct, version: original.Version));
            }
            File.Move(ticket.Target, kept);
            await Assert.ThrowsAsync<IpcException>(() => ticket.Resolve(client, epoch, ct));
            await ticket.RefuseSubmitAsync(client, ct);
            ticket.AssertPending(ct);
        }, ct, shared: true));

        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            await ticket.RefuseSubmitAsync(client, ct);
            ticket.AssertPending(ct);
        }, ct, shared: true));
        Assert.False(File.Exists(ticket.Target));
        Assert.Equal(change == "source" ? "edited" : "source", File.ReadAllText(ticket.Source));
        Assert.Equal(change == "destination" ? "edited" : "target", File.ReadAllText(kept));
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedSkipCannotBeDowngradedIntoAnOrdinaryCopy(bool nested)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var ticket = new ReviewedSkipTicket(nested);
        ticket.Prepare();
        var f = ticket.Fixture;
        Assert.Equal(0, await WithServiceAsync(f.Profile, ticket.Id, null, async client =>
        {
            File.Move(ticket.Target, ticket.Target + ".held");
            using (var db = new LocalDatabase(ticket.PathOnDisk, ct))
                db.Execute(nested ? "PRAGMA user_version=5" : "PRAGMA user_version=4");
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReadProposal(f.Profile, ticket.Id, ct));
            await ticket.RefuseSubmitAsync(client, ct);

            // Stripping the choice table as well cannot turn the sealed
            // checksum into an ordinary copy proposal.
            using (var db = new LocalDatabase(ticket.PathOnDisk, ct)) db.Execute("DROP TABLE skip_choice");
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReadProposal(f.Profile, ticket.Id, ct));
            await ticket.RefuseSubmitAsync(client, ct);
        }, ct, shared: true));
        Assert.False(File.Exists(ticket.Target));
        Assert.Equal("target", File.ReadAllText(ticket.Target + ".held"));
        Assert.Equal("source", File.ReadAllText(ticket.Source));
        Directory.Delete(f.Root, true);
    }
}
