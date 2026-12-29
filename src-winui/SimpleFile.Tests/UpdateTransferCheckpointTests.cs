using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateTransferCheckpointTests : IDisposable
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
        Assert.Empty(Directory.EnumerateFileSystemEntries(_data));
        Assert.Throws<OperationCanceledException>(() => UpdateTransferCheckpoint.Verify(_data, new(true)));
    }

    [Theory]
    [InlineData("PRAGMA user_version=4;")]
    [InlineData("UPDATE job SET total=11;")]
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

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void AcceptedCrossVolumeFolderAndCatalogMustIdentifyTheSameOperation(int version)
    {
        var (id, path) = Proposal();
        // Construct the persisted production layout without touching either drive.
        var digest = LocalCopyPilot.Checksum("cross-folder-proposal-v1", id.ToString("N"), Source,
            Target, "a.1.0.1", "b.2.0.2", "a.3.0.3.0.4");
        using (var db = new LocalDatabase(path))
            db.Execute($"PRAGMA user_version=12; UPDATE proposal SET accepted=1, checksum='{digest}';");
        using (var db = new LocalDatabase(Catalog))
            db.Execute($"""
                PRAGMA user_version={version};
                UPDATE profile SET jobs=1, high_water=1;
                INSERT INTO changes VALUES(1,'{id:N}',1);
                """);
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
            CREATE TABLE profile(id INTEGER PRIMARY KEY, jobs INTEGER, high_water INTEGER);
            INSERT INTO profile VALUES(1,0,0);
            CREATE TABLE changes(seq INTEGER PRIMARY KEY, operation TEXT, phase INTEGER);
            """);
        return (id, path);
    }
}
