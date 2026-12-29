using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class UpdateTransferCheckpointTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("sumafile-setup-queue-").FullName;
    private string Profile => Path.Combine(_data, BackgroundTransfers.Workspace, "profile");
    private string Queue => Path.Combine(Profile, "transfer-queue");
    private string Catalog => Path.Combine(Queue, "copy-index.db");
    private const string Source = @"Q:\offline\child", Target = @"Z:\offline\child";

    public void Dispose() => Directory.Delete(_data, recursive: true);
    private void Verify() => UpdateTransferCheckpoint.Verify(_data, default);
    private string[] Snapshot() => Directory.EnumerateFiles(_data, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p => p + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Fact]
    public void EmptyProfileDoesNotCreateTransferState()
    {
        Verify();
        Assert.Equal("f5fc769ef4e86928a472f65adcb8539e89fe2963be6c7b3eca32a909d1ba57ba",
            UpdateTransferCheckpoint.Capture(_data, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_data));
        Assert.Throws<OperationCanceledException>(() => UpdateTransferCheckpoint.Verify(_data, new(true)));
    }

    [Fact]
    public void TransferInventoryMatchesTheServiceAcrossBothQueuesAndArchivedFiles()
    {
        const string id = "1234567890abcdef1234567890abcdef";
        var inventory = new UpdateTransferInventory(_data);
        foreach (var path in new[]
        {
            Path.Combine(Queue, "copy-index.db"),
            Path.Combine(Profile, "copy-history.db"),
            Path.Combine(_data, "transfer-queue", id + ".queue"),
            Path.Combine(Profile, "legacy-" + id + ".saved"),
            Path.Combine(Queue, id + ".queue"),
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, "fixture"u8.ToArray());
            inventory.Pin(path).Dispose();
        }
        Assert.Equal("804c24729f7d4dea556b6a99d7a3591eb5b4705b8f4c5b565d1e7f96e6a79d5c", inventory.Digest());
    }

    [Fact]
    public async Task AValidNewJobDuringDownloadPreventsClosingUntilAFreshHandoff()
    {
        var store = new TransferQueueStore(_data);
        var closed = 0;
        var handoff = new WindowHandoff(HandoffTarget.Update, () => (0, 0), () => false,
            () => Task.FromResult(UpdateTransferCheckpoint.Capture(_data, default)),
            () => Task.FromResult<UpdateWorkspaceCheckpoint?>(new(new string('a', 64), () => true)),
            () => closed++);
        Assert.Null(await handoff.PrepareAsync());
        using (store.Reserve([Source], Path.GetDirectoryName(Target)!, false)) { }
        var before = Snapshot();
        Assert.Contains("transfers changed", await handoff.CloseAfterLaunchAsync());
        Assert.Equal(0, closed);
        Assert.Null(await handoff.PrepareAsync());
        Assert.Null(await handoff.CloseAfterLaunchAsync());
        Assert.Equal(1, closed);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void AnArchivedOriginalCannotReplaceTheIdenticalLiveJobInACheckpoint()
    {
        var store = new TransferQueueStore(_data);
        Guid id;
        using (var job = store.Reserve([Source], Path.GetDirectoryName(Target)!, false))
            id = job.Header.Id;
        Directory.CreateDirectory(Queue);
        var first = UpdateTransferCheckpoint.Capture(_data, default);
        File.Move(store.TicketPrefix(id) + ".queue", Path.Combine(Profile, $"legacy-{id:N}.saved"));
        var second = UpdateTransferCheckpoint.Capture(_data, default);
        Assert.NotEqual(first, second);
        Assert.Equal(second, UpdateTransferCheckpoint.Capture(_data, default));
    }

    [Theory]
    [InlineData("PRAGMA user_version=4;")]
    [InlineData("UPDATE job SET total=11;")]
    [InlineData("UPDATE items SET target=target||char(0)||'different';")]
    [InlineData("UPDATE items SET source=CAST(source AS BLOB);")]
    [InlineData("CREATE TRIGGER changed AFTER INSERT ON job BEGIN SELECT 1; END;")]
    [InlineData("PRAGMA journal_mode=WAL;")]
    public void SavedJobsUseTheirRealHeaderAndLeaseWithoutResuming(string damage)
    {
        var store = new TransferQueueStore(_data);
        Guid id;
        using (var ticket = store.Reserve([Source], Path.GetDirectoryName(Target)!, false))
        {
            id = ticket.Header.Id;
            Assert.ThrowsAny<IOException>(Verify);
        }
        var snapshot = Snapshot();
        Verify();
        Assert.Equal(snapshot, Snapshot());
        using (var db = new LocalDatabase(store.TicketPrefix(id) + ".queue")) db.Execute(damage);
        snapshot = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(snapshot, Snapshot());
    }

    [Fact]
    public void AValidHeaderCannotHideDamageToALaterItemOrAnArchivedJob()
    {
        var store = new TransferQueueStore(_data);
        Guid id;
        using (var ticket = store.Reserve([Source, @"Q:\offline\second"], Path.GetDirectoryName(Target)!, false))
            id = ticket.Header.Id;
        var path = store.TicketPrefix(id) + ".queue";
        Verify();
        using (var db = new LocalDatabase(path)) db.Execute("UPDATE items SET checksum=checksum+1 WHERE position=1");
        var snapshot = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(snapshot, Snapshot());

        Directory.CreateDirectory(Queue);
        File.Move(path, Path.Combine(Profile, $"legacy-{id:N}.saved"));
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Fact]
    public void AProjectedReceiptWithoutAnEngineRecordCannotAuthorizeSetup()
    {
        Proposal();
        var history = Path.Combine(Profile, "copy-history.db");
        using (var db = new LocalDatabase(history))
        {
            LocalCopyPilot.EnsureHistory(db);
            db.Execute("""
                INSERT INTO copy_history(receipt_id,operation_id,attempt_id,intent_digest,status,source,
                    destination,revision,source_revision,sequence,reason,undo_eligible)
                VALUES('receipt','orphan','attempt','digest','completed','source','destination','revision','a',2,'published',1)
                """);
        }
        var snapshot = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(snapshot, Snapshot());
    }

    [Fact]
    public void ArchivedOriginalKeepsItsGuidAndMustRemainReadable()
    {
        var store = new TransferQueueStore(_data);
        Guid id;
        using (var ticket = store.Reserve([Source], Path.GetDirectoryName(Target)!, false))
            id = ticket.Header.Id;
        Directory.CreateDirectory(Queue);
        var archive = Path.Combine(Profile, $"legacy-{id:N}.saved");
        File.Move(store.TicketPrefix(id) + ".queue", archive);
        Verify();
        File.Move(archive, Path.Combine(Profile, $"legacy-{Guid.NewGuid():N}.saved"));
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Fact]
    public void AcceptedCrossVolumeFolderAndCatalogMustIdentifyTheSameOperation()
    {
        var (id, path) = Proposal();
        // Construct the persisted production layout without touching either drive.
        var digest = LocalCopyPilot.Checksum("cross-folder-proposal-v1", id.ToString("N"), Source,
            Target, "a.1.0.1", "b.2.0.2", "a.3.0.3.0.4");
        using (var db = new LocalDatabase(path))
            db.Execute($"PRAGMA user_version=12; UPDATE proposal SET checksum='{digest}';");
        Accept(id, path, "cross-folder-v1:create-only");
        File.WriteAllBytes(Path.ChangeExtension(path, ".busy"), []);
        var snapshot = Snapshot();
        Verify();
        Assert.Equal(snapshot, Snapshot());
        using (var db = new LocalDatabase(Catalog))
            db.Execute($"UPDATE changes SET operation='{Guid.NewGuid():N}';");
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("future")]
    [InlineData("pending-skip")]
    [InlineData("mismatch")]
    [InlineData("journal")]
    [InlineData("missing-index")]
    [InlineData("orphan-lease")]
    public void UnknownOrInterruptedStateMustReturnToItsOwner(string fault)
    {
        var (_, path) = Proposal();
        Verify(); // a preserved, unaccepted proposal
        switch (fault)
        {
            case "missing-index": File.Delete(Catalog); break;
            case "journal": File.WriteAllBytes(path + "-journal", [1]); break;
            case "orphan-lease": File.WriteAllBytes(Path.Combine(Queue, $"{Guid.NewGuid():N}.busy"), []); break;
            default:
                using (var db = new LocalDatabase(fault == "catalog" ? Catalog : path))
                    db.Execute(fault switch
                    {
                        "catalog" => "PRAGMA user_version=9;",
                        "future" => "PRAGMA user_version=13;",
                        "pending-skip" => "PRAGMA user_version=6;",
                        "mismatch" => "UPDATE proposal SET accepted=1;",
                        _ => throw new ArgumentException(fault),
                    });
                break;
        }
        var snapshot = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(snapshot, Snapshot());
    }

    [Fact]
    public void CompactionPreservesMoreThanTheTrialBudgetUpToTheProductionIdentityLimit()
    {
        Directory.CreateDirectory(Queue);
        using var db = new LocalDatabase(Catalog);
        db.Execute("""
            PRAGMA user_version=3;
            CREATE TABLE profile(id INTEGER PRIMARY KEY, jobs INTEGER, high_water INTEGER);
            INSERT INTO profile VALUES(1,16384,16384);
            CREATE TABLE changes(seq INTEGER PRIMARY KEY, operation TEXT, phase INTEGER);
            WITH RECURSIVE jobs(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM jobs WHERE n<16384)
            INSERT INTO changes SELECT n,printf('%032x',n),1 FROM jobs;
            """);
        var ids = UpdateTransferCheckpoint.ReadCatalog(db, TransferStorage.QueueVersion(db));
        Assert.Equal(16_384, ids.Count);
        Assert.Contains(4097.ToString("x32"), ids);
        Assert.Contains(16384.ToString("x32"), ids);
        db.Execute("""
            INSERT INTO changes VALUES(16385,printf('%032x',16385),1);
            UPDATE profile SET jobs=16385,high_water=16385;
            """);
        Assert.Throws<InvalidDataException>(() => UpdateTransferCheckpoint.ReadCatalog(db, 3));
    }

    private (Guid Id, string Path) Proposal()
    {
        Directory.CreateDirectory(Queue);
        var id = Guid.NewGuid();
        var path = Path.Combine(Queue, $"{id:N}.queue");
        LocalCopyPilot.CreateBackgroundProposal(path, id, Source, Target, "a.3.0.3.0.4",
            new TransferParents("a.1.0.1", "b.2.0.2"), move: false);
        using var db = new LocalDatabase(Catalog);
        db.Execute("""
            PRAGMA user_version=1;
            CREATE TABLE profile(id INTEGER PRIMARY KEY, jobs INTEGER, high_water INTEGER,version INTEGER,frozen INTEGER);
            INSERT INTO profile VALUES(1,0,0,0,0);
            CREATE TABLE changes(seq INTEGER PRIMARY KEY, operation TEXT, phase INTEGER,
                digest TEXT, body TEXT, checksum TEXT, UNIQUE(operation,phase));
            CREATE TABLE pending(operation TEXT PRIMARY KEY, destination TEXT, checksum TEXT);
            CREATE TABLE commands(id TEXT PRIMARY KEY, expected INTEGER, frozen INTEGER);
            CREATE TABLE cancellations(id TEXT PRIMARY KEY, operation TEXT UNIQUE, expected INTEGER);
            CREATE TABLE skips(id TEXT PRIMARY KEY, operation TEXT UNIQUE, version TEXT);
            CREATE TABLE pauses(id TEXT PRIMARY KEY, operation TEXT, expected INTEGER, paused INTEGER, UNIQUE(operation,expected));
            CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL SELECT id FROM cancellations
                UNION ALL SELECT id FROM skips UNION ALL SELECT id FROM pauses;
            """);
        return (id, path);
    }
}
