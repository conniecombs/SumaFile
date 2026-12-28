using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    [Theory]
    [InlineData("refused")]
    [InlineData("missing")]
    [InlineData("verified")]
    [InlineData("changed-bin-item")]
    [InlineData("changed-version")]
    public async Task RecycleFallbackKeepsAConfirmedCopyAndNeverAcceptsAnUnrelatedBinItem(string behavior)
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(_root) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" }) return;
        const string relative = "travel.txt";
        var path = Right(relative);
        var bin = Path.Combine(_root, "simulated-bin");
        Write(path, "original");
        var run = SyncVersions.NewRun();
        var saved = Right(Path.Combine(SyncPaths.Versions, run, relative));
        var requests = 0;
        var ipc = new ConfigurableIpc
        {
            MoveToTrashHandler = (paths, _) =>
            {
                requests++;
                Assert.Equal(path, Assert.Single(paths));
                Assert.Equal("original", File.ReadAllText(saved));
                if (behavior == "refused") throw new IOException("No bin available");
                if (behavior == "missing") File.Delete(path);
                else File.Move(path, bin);
                if (behavior == "changed-bin-item")
                {
                    File.Move(bin, bin + ".kept");
                    Write(bin, "unrelated");
                }
                if (behavior == "changed-version")
                {
                    File.Move(saved, saved + ".kept");
                    Write(saved, "unrelated");
                }
                return Task.FromResult(behavior == "missing" ? Array.Empty<string>() : [bin]);
            },
        };
        using var db = new LocalDatabase(Path.Combine(_root, "versions.db"));
        SyncVersions.Prepare(db);
        var versions = new SyncVersions(db, _pair, new ServiceSyncTransport(new FileOperationService(ipc), new()), run);
        Task Retire() => versions.RetireAsync(_pair.Right, relative, SyncPaths.Current(_pair.Right, path), false, 0);
        if (behavior == "changed-version") await Assert.ThrowsAsync<IOException>(Retire);
        else await Retire();
        Assert.Equal(1, requests);
        Assert.False(File.Exists(path));
        var entries = SyncVersions.List(db, _pair, 0, "", run);
        if (behavior == "verified")
        {
            Assert.Equal(1, versions.Recycled);
            Assert.Empty(entries);
            Assert.False(File.Exists(saved));
            Assert.Equal("original", File.ReadAllText(bin));
        }
        else if (behavior == "changed-version")
        {
            Assert.Equal(0, versions.Recycled);
            Assert.Equal(0, versions.Versioned);
            Assert.True(Assert.Single(entries).Unconfirmed);
            Assert.Equal("unrelated", File.ReadAllText(saved));
            Assert.Equal("original", File.ReadAllText(saved + ".kept"));
        }
        else
        {
            Assert.Equal(0, versions.Recycled);
            Assert.Equal(1, versions.Versioned);
            var entry = Assert.Single(entries);
            Assert.False(entry.Unconfirmed);
            Assert.Equal(path, SyncVersions.Restore(db, new SyncStorage(_pair, _root), entry.Id, entry.Stored));
            Assert.Equal("original", File.ReadAllText(path));
            if (behavior == "changed-bin-item") Assert.Equal("unrelated", File.ReadAllText(bin));
        }
    }

    [Fact]
    public async Task ExpirationRemovesOnlyConfirmedFilesAndEmptyFoldersFromTheSameRun()
    {
        using var db = new LocalDatabase(Path.Combine(_root, "versions.db"));
        SyncVersions.Prepare(db);
        var run = SyncVersions.NewRun();
        var versions = new SyncVersions(db, _pair, _copies, run);
        string Saved(string relative) => Right(Path.Combine(SyncPaths.Versions, run, relative));
        Task Retire(string relative) => versions.RetireAsync(_pair.Right, relative,
            SyncPaths.Current(_pair.Right, Right(relative)), false, 0);
        foreach (var file in new[] { @"empty\prior.txt", @"occupied\prior.txt", "changed.txt", "replaced.txt", "unknown.txt" })
        {
            Write(Right(file), "prior");
            await Retire(file);
        }
        await Retire("empty");
        await Retire("occupied");
        Write(Saved(@"occupied\later.txt"), "outside the run");
        Write(Saved("changed.txt"), "changed by the user");
        File.Move(Saved("replaced.txt"), Saved("moved.txt"));
        Write(Saved("replaced.txt"), "other");
        db.Execute("UPDATE versions SET saved=0; UPDATE versions SET stamp='pending:' || stamp WHERE relative='unknown.txt'");
        versions.Prune(default);
        Assert.False(Directory.Exists(Saved("empty")));
        Assert.False(File.Exists(Saved(@"occupied\prior.txt")));
        Assert.Equal("outside the run", File.ReadAllText(Saved(@"occupied\later.txt")));
        Assert.Equal("changed by the user", File.ReadAllText(Saved("changed.txt")));
        Assert.Equal("other", File.ReadAllText(Saved("replaced.txt")));
        Assert.Equal("prior", File.ReadAllText(Saved("moved.txt")));
        Assert.Equal("prior", File.ReadAllText(Saved("unknown.txt")));
        Assert.Equal(4, SyncVersions.List(db, _pair, 0, "", run).Count);
    }
}
