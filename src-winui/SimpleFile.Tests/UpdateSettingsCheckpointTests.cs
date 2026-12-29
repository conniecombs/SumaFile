using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateSettingsCheckpointTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("setup # %α ").FullName;
    private string Metadata => Path.Combine(_folder, "metadata.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string[] Snapshot() => Directory.GetFiles(_folder).Order(StringComparer.Ordinal)
        .Select(path => path + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();

    [Fact]
    public void ReadsClosedAndUncheckpointedWorkspacesWithoutCreatingOrModifyingSidecars()
    {
        const string value = @"Q:\Café\📁";
        var closed = Path.Combine(_folder, "stopped.db");
        using (var db = new LocalDatabase(Metadata))
        {
            db.Execute($"""
                PRAGMA journal_mode=WAL;
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT);
                PRAGMA wal_checkpoint(TRUNCATE);
                INSERT INTO settings VALUES('lastPath','{value}');
                """);
            // A stopped writer can leave a committed value only in its WAL.
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Copy(Metadata + suffix, closed + suffix);
        }
        var expected = UpdateWorkspaceCheckpoint.Digest(UpdateProfileSettings.Keys.ToDictionary(
            key => key, key => key == "lastPath" ? value : null));
        var before = Snapshot();
        Assert.Equal(expected, UpdateSettingsCheckpoint.Digest(Metadata, default));
        Assert.Equal(expected, UpdateSettingsCheckpoint.Digest(closed, default));
        Assert.Equal(before, Snapshot());
        File.Delete(closed + "-shm");
        before = Snapshot();
        Assert.Throws<InvalidDataException>(() => UpdateSettingsCheckpoint.Digest(closed, default));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("INSERT INTO settings VALUES('lastPath', CAST('path' AS BLOB))")]
    [InlineData("INSERT INTO settings VALUES('lastPath','path'||char(0)||'another')")]
    [InlineData("INSERT INTO settings VALUES('lastPath','one'),('lastPath','two')")]
    [InlineData("INSERT INTO settings VALUES('workspace-layout','{\"version\":99}')")]
    [InlineData("INSERT INTO settings VALUES('commandSurface.layout','{\"Version\":2,\"Version\":1}')")]
    public void NewDesktopCannotAcceptAmbiguousSettingsOrUseStartupDefaults(string damage)
    {
        using (var db = new LocalDatabase(Metadata))
        {
            db.Execute("CREATE TABLE settings(key TEXT,value TEXT)");
            db.Execute(damage);
        }
        var before = Snapshot();
        Assert.Throws<InvalidDataException>(() => UpdateSettingsCheckpoint.Digest(Metadata, default));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void MissingDatabaseAndPendingJournalNeverCreateOrRepairAProfile()
    {
        Assert.ThrowsAny<IOException>(() => UpdateSettingsCheckpoint.Digest(Metadata, default));
        Assert.Empty(Snapshot());
        using (var db = new LocalDatabase(Metadata)) db.Execute("CREATE TABLE settings(key TEXT,value TEXT)");
        File.WriteAllBytes(Metadata + "-journal", [1]);
        var before = Snapshot();
        Assert.Throws<InvalidDataException>(() => UpdateSettingsCheckpoint.Digest(Metadata, default));
        Assert.Equal(before, Snapshot());
    }
}
