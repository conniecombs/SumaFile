using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileNameCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-catalog-").FullName;
    private string Database => Path.Combine(_root, "profile", "names.db");
    private string Tree => Directory.CreateDirectory(Path.Combine(_root, "tree")).FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void PersistentSnapshotMatchesLiteralNamesAndRefreshesDeletions()
    {
        var catalog = new FileNameCatalog(Database);
        var sub = Directory.CreateDirectory(Path.Combine(Tree, "Álbum")).FullName;
        var file = Path.Combine(sub, "Wild 100%_Flöwer's🌷.jpg");
        File.WriteAllText(file, "no text indexing");
        Assert.Equal(2, catalog.Refresh(Tree).Entries);
        var reopened = new FileNameCatalog(Database);
        Assert.Equal(file, Assert.Single(reopened.Find("100%_flÖ").Items).Path);
        Assert.Equal(file, Assert.Single(reopened.Find("er's🌷").Items).Path);
        Assert.True(Assert.Single(reopened.Find("álb").Items).IsFolder);
        Assert.True(reopened.Find("wi").PrefixOnly);
        Assert.Empty(reopened.Find("no text").Items);
        Assert.Empty(reopened.Find("  ").Items);
        Assert.Empty(reopened.Find("' OR 1=1").Items);
        File.Delete(file);
        Assert.Equal(1, catalog.Refresh(Tree).Entries);
        Assert.Empty(reopened.Find("wild").Items);
        Assert.Single(reopened.Locations());
        reopened.Remove(Tree);
        Assert.Empty(catalog.Locations());
        Assert.Empty(catalog.Find("album").Items);
    }

    [Fact]
    public void InterruptedRescanKeepsTheLastCompleteIndex()
    {
        var catalog = new FileNameCatalog(Database);
        for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(Tree, $"match-{i}.txt"), "");
        catalog.Refresh(Tree);
        Assert.True(catalog.Find("match", 2).Limited);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => catalog.Refresh(Tree, token: cancel.Token));
        Assert.Equal(5, catalog.Find("match").Items.Count);
        Assert.ThrowsAny<OperationCanceledException>(() => catalog.Find("match", token: cancel.Token));
    }

    [Fact]
    public void DoesNotDescendIntoReparsePointsOrVersions()
    {
        var versions = Directory.CreateDirectory(Path.Combine(Tree, ".sumafile-versions")).FullName;
        File.WriteAllText(Path.Combine(versions, "old.txt"), "history");
        try { Directory.CreateSymbolicLink(Path.Combine(Tree, "loop"), Tree); }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        var catalog = new FileNameCatalog(Database);
        Assert.Equal(0, catalog.Refresh(Tree).Entries);
        Assert.Empty(catalog.Find("old.txt").Items);
    }

    [Fact]
    public void RecoverySiblingsStayOutOfTheCatalogAlongsideSimilarUserFiles()
    {
        var prefix = $".sumafile-{Guid.NewGuid():N}";
        foreach (var suffix in new[] { ".ready", ".original", ".UNDO", ".undo.txt" })
            File.WriteAllText(Path.Combine(Tree, prefix + suffix), "data");
        var catalog = new FileNameCatalog(Database);
        Assert.Equal(1, catalog.Refresh(Tree).Entries);
        var match = Assert.Single(catalog.Find(prefix, filters: new(IncludeHidden: true)).Items);
        Assert.Equal(Path.Combine(Tree, prefix + ".undo.txt"), match.Path);
    }

    [Fact]
    public void FiltersBeforeTheLimitAndExcludesMatchingTreesWithoutHidingSiblings()
    {
        var catalog = new FileNameCatalog(Database);
        var hidden = Directory.CreateDirectory(Path.Combine(Tree, ".hidden")).FullName;
        File.WriteAllText(Path.Combine(hidden, "test.png"), "test");
        var skipped = Directory.CreateDirectory(Path.Combine(Tree, "Cache")).FullName;
        File.WriteAllText(Path.Combine(skipped, "test.png"), "test");
        File.WriteAllText(Path.Combine(Tree, "test.tmp"), "test");
        File.WriteAllText(Path.Combine(Tree, "test.zip"), "12");
        var first = Path.Combine(Tree, "test.JPG");
        File.WriteAllText(first, "Hello");
        var oldest = DateTimeOffset.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(first, oldest.UtcDateTime);
        var folder = Directory.CreateDirectory(Path.Combine(Tree, "test-folder"));
        var second = Path.Combine(folder.FullName, "test.JPG");
        File.WriteAllText(second, "12345678");
        var initial = catalog.Refresh(Tree, exclusions: @"Cache\;*.tmp");
        Assert.Equal(6, initial.Entries);
        Assert.True(catalog.DiskBytes > 0);
        Assert.Equal(4, catalog.Find("test").Items.Count);
        Assert.Equal(5, catalog.Find("test", filters: new(IncludeHidden: true)).Items.Count);
        Assert.Equal(folder.FullName, Assert.Single(catalog.Find("test", filters: new(Folders: true)).Items).Path);
        Assert.Equal(second, Assert.Single(catalog.Find("test", filters: new(Minimum: 6)).Items).Path);
        Assert.Equal(first, Assert.Single(catalog.Find("test", filters: new(Extension: ".jpg", Maximum: 5)).Items).Path);
        Assert.Equal(second, Assert.Single(catalog.Find("test", 1, filters: new(Extension: "jpg", Since: oldest.ToUnixTimeSeconds() + 5)).Items).Path);
        Assert.Equal(first, Assert.Single(catalog.Find("test", filters: new(Before: oldest.ToUnixTimeSeconds() + 5)).Items).Path);
        catalog.Refresh(folder.FullName);
        Assert.Equal(2, catalog.Find("test.jpg").Items.Count);
        Assert.Equal(initial.Exclusions, catalog.Refresh(Tree).Exclusions);
        Assert.False(catalog.Find("test.jpg", 2).Limited);
    }

    [Fact]
    public void BatchedChangesConvergeAcrossRenameReplacementAndRemoval()
    {
        var catalog = new FileNameCatalog(Database);
        var a = Directory.CreateDirectory(Path.Combine(Tree, "batch-a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(Tree, "batch-ab")).FullName;
        var item = Path.Combine(a, "batch-a.txt");
        File.WriteAllText(item, "old");
        catalog.Refresh(Tree, live: true);
        var renamed = Path.Combine(a, "batch-A.TXT");
        File.Move(item, renamed);
        var changed = catalog.UpdateLive(Tree, new Dictionary<string, bool> { [item] = true, [renamed] = true }, null, default);
        Assert.Equal(3, changed!.Entries);
        Assert.Equal(renamed, Assert.Single(catalog.Find("batch-a.txt").Items).Path);
        var next = Path.Combine(Tree, "batch-b");
        Directory.Move(a, next);
        var last = Path.Combine(next, "batch-A.TXT");
        File.AppendAllText(last, "12345");
        var news = new Dictionary<string, bool> { [a] = true, [last] = false, [next] = true };
        Assert.Equal(3, catalog.UpdateLive(Tree, news, null, default)!.Entries);
        Assert.Equal(8, Assert.Single(catalog.Find("batch-a.txt").Items).Size);
        Assert.Contains(catalog.Find("batch-").Items, hit => hit.Path == b);
        catalog.Remove(Tree);
        Assert.Null(catalog.UpdateLive(Tree, news, null, default));
        Assert.Empty(catalog.Locations());
        Assert.Empty(catalog.Find("batch-").Items);
    }

    [Fact]
    public void LiveDirectoryVisibilityChangesReindexDescendantsAndRespectExclusions()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Directory.CreateDirectory(Path.Combine(Tree, "reports"));
        var item = Path.Combine(folder.FullName, "summary.txt");
        File.WriteAllText(item, "keep");
        File.WriteAllText(Path.Combine(folder.FullName, "summary.tmp"), "skip");
        var initial = catalog.Refresh(Tree, live: true, exclusions: "*.tmp");
        Assert.Equal(item, Assert.Single(catalog.Find("summary").Items).Path);

        // A metadata-only notification can still change every child's visibility.
        folder.Attributes |= FileAttributes.Hidden;
        var changes = new Dictionary<string, bool> { [folder.FullName] = false };
        var hidden = catalog.UpdateLive(Tree, changes, null, default)!;
        Assert.Equal(initial.Generation + 1, hidden.Generation);
        Assert.Equal(2, hidden.Entries);
        Assert.Empty(catalog.Find("summary").Items);
        Assert.Equal(item, Assert.Single(catalog.Find("summary", filters: new(IncludeHidden: true)).Items).Path);

        folder.Attributes &= ~FileAttributes.Hidden;
        Assert.Equal(2, catalog.UpdateLive(Tree, changes, null, default)!.Entries);
        Assert.Equal(item, Assert.Single(catalog.Find("summary").Items).Path);
    }

    [Fact]
    public async Task WatcherPicksUpRenamesAndStandbyWindowTakesOver()
    {
        var catalog = new FileNameCatalog(Database);
        var tree = Tree;
        catalog.Refresh(tree, live: true);
        // Keep one reader open across the handoff. Polling Find would repeatedly open and
        // close the last WAL connection while the watcher is trying to publish a snapshot.
        using var observer = new LocalDatabase(Database, readOnly: true);
        long Version() => observer.Scalar("PRAGMA data_version");
        var seen = Version();
        Task UntilCommitted(Func<bool> matches) => Until(() =>
        {
            var current = Version();
            if (current == seen) return false;
            seen = current;
            return matches();
        });

        using var first = new FileNameMonitor(catalog) { Transferring = true };
        using var next = new FileNameMonitor(catalog);
        try
        {
            first.Start();
            await Until(() => File.Exists(catalog.LeasePath));
            File.WriteAllText(Path.Combine(tree, "watch-1.txt"), "new");
            await Task.Delay(750);
            Assert.Equal(seen, Version());
            Assert.Empty(catalog.Find("watch").Items);
            first.Transferring = false;
            await UntilCommitted(() => catalog.Find("watch-1").Items.Count == 1);
            var moved = Path.Combine(tree, "watch-2.txt");
            File.Move(Path.Combine(tree, "watch-1.txt"), moved);
            await UntilCommitted(() => catalog.Find("watch").Items is [{ Name: "watch-2.txt" }]);
            next.Start();
            await Until(() => next.Status?.Contains("another window") == true);
            await first.StopAsync();
            File.Delete(moved);
            await UntilCommitted(() => catalog.Find("watch").Items.Count == 0);
            catalog.SetLive(tree, false);
            Assert.False(Assert.Single(catalog.Locations()).Live);
            File.WriteAllText(moved, "new after stop");
            Assert.Null(catalog.UpdateLive(tree, null, null, default));
            Assert.Empty(catalog.Find("watch").Items);
        }
        finally
        {
            await first.StopAsync();
            await next.StopAsync();
        }
    }

    private static async Task Until(Func<bool> check)
    {
        var timeout = DateTime.UtcNow.AddSeconds(18);
        while (!check())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for index updates.");
            await Task.Delay(60);
        }
    }

    [Fact]
    public void ADisconnectedRootKeepsTheCommittedSnapshot()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Tree;
        File.WriteAllText(Path.Combine(folder, "present.txt"), "old");
        catalog.Refresh(folder);
        Directory.Move(folder, Path.Combine(_root, "unavailable"));
        Assert.ThrowsAny<IOException>(() => catalog.Refresh(folder));
        Assert.Single(catalog.Find("present").Items);
        Assert.ThrowsAny<IOException>(() => catalog.Refresh(@"\\offline.example.invalid\share"));
    }

    [Fact]
    public void AFailedPassLeavesParallelReadersOnTheLastCommittedSnapshot()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Tree;
        File.WriteAllText(Path.Combine(folder, "snapshot.txt"), "old");
        catalog.Refresh(folder);
        for (var n = 0; n < 2100; n++) File.WriteAllText(Path.Combine(folder, $"name-{n:0000}.txt"), "");
        using var cancellation = new CancellationTokenSource();
        var callback = new ProgressCheck(() =>
        {
            Assert.Single(catalog.Find("snapshot").Items);
            Assert.Empty(catalog.Find("name").Items);
            cancellation.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() => catalog.Refresh(folder, callback, cancellation.Token));
        Assert.Single(catalog.Find("snapshot").Items);
        Assert.Empty(catalog.Find("name").Items);
    }

    [Fact]
    public void FirstScanCancellationRestoresSchemaAndLeavesNoHalfIndex()
    {
        var writer = new FileNameCatalog(Database);
        var viewer = new FileNameCatalog(Database);
        var file = Path.Combine(Tree, "recordings.flac");
        File.WriteAllText(file, "hello");
        using var cancellation = new CancellationTokenSource();
        var progress = new ProgressCheck(() =>
        {
            Assert.Empty(viewer.Find("recordings").Items);
            Assert.Empty(viewer.Locations());
            cancellation.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() => writer.Refresh(Tree, progress, cancellation.Token));
        using (var db = new LocalDatabase(Database, readOnly: true))
        {
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='by_name'"));
            if (db.Scalar("PRAGMA user_version") == 4)
                Assert.Equal(1, db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='name_added'"));
        }
        Assert.Empty(viewer.Locations());
        Assert.Equal(1, writer.Refresh(Tree).Entries);
        Assert.Equal(file, Assert.Single(viewer.Find("re").Items).Path);
        Assert.Equal(file, Assert.Single(viewer.Find("ordings").Items).Path);
    }

    [Fact]
    public void BuildingASecondRootKeepsTheFirstSearchableAndRestoresIncrementalUpdates()
    {
        var writer = new FileNameCatalog(Database);
        var reader = new FileNameCatalog(Database);
        var extra = Directory.CreateDirectory(Path.Combine(_root, "more")).FullName;
        var first = Path.Combine(Tree, "documentary.mp4");
        var second = Path.Combine(extra, "documentation.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        writer.Refresh(Tree, live: true);
        var progress = new ProgressCheck(() =>
        {
            Assert.Equal(first, Assert.Single(reader.Find("document").Items).Path);
            Assert.Empty(reader.Find("documentation").Items);
        });
        writer.Refresh(extra, progress, live: true);
        Assert.Equal(2, reader.Find("document").Items.Count);
        var moved = Path.Combine(extra, "recording.txt");
        File.Move(second, moved);
        var updates = new Dictionary<string, bool> { [second] = true, [moved] = true };
        writer.UpdateLive(extra, updates, null, default);
        Assert.Single(reader.Find("document").Items);
        Assert.Equal(moved, Assert.Single(reader.Find("cording").Items).Path);
        var added = Path.Combine(Tree, "appendix.pdf");
        File.WriteAllText(added, "extra");
        writer.Refresh(Tree);
        Assert.Equal(added, Assert.Single(reader.Find("PENDIX").Items).Path);
        writer.Remove(extra);
        Assert.Empty(reader.Find("cording").Items);
        Assert.Equal(first, Assert.Single(reader.Find("document").Items).Path);
    }

    [Fact]
    public void LegacyCatalogKeepsOldRowsSearchableAfterGainingTextSearch()
    {
        var oldFile = Path.Combine(Tree, "Legacy report.pdf");
        using (var db = new LocalDatabase(Database))
        {
            db.Execute("""
                CREATE TABLE roots (id INTEGER PRIMARY KEY, path TEXT NOT NULL, canonical TEXT NOT NULL UNIQUE,
                    count INTEGER NOT NULL DEFAULT 0, scanned INTEGER NOT NULL DEFAULT 0,
                    skipped INTEGER NOT NULL DEFAULT 0, generation INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE names (id INTEGER PRIMARY KEY, root INTEGER NOT NULL REFERENCES roots(id) ON DELETE CASCADE,
                    path TEXT NOT NULL, folded TEXT NOT NULL, directory INTEGER NOT NULL,
                    bytes INTEGER NOT NULL, generation INTEGER NOT NULL, UNIQUE(root,path));
                PRAGMA user_version=1;
                """);
            using var root = db.Prepare("INSERT INTO roots (id,path,canonical,count,generation) VALUES(1,?,?,1,1)");
            root.Bind(1, Tree).Bind(2, Tree.ToUpperInvariant()).Run();
            using var name = db.Prepare("INSERT INTO names(root,path,folded,directory,bytes,generation) VALUES(1,?,'LEGACY REPORT.PDF',0,24,1)");
            name.Bind(1, oldFile).Run();
        }

        var reader = new FileNameCatalog(Database);
        Assert.Equal(oldFile, Assert.Single(reader.Find("report").Items).Path);
        var writer = new FileNameCatalog(Database);
        writer.Refresh(Directory.CreateDirectory(Path.Combine(_root, "other")).FullName);
        Assert.Equal(oldFile, Assert.Single(reader.Find("report").Items).Path);
        writer.Refresh(Tree);
        Assert.Empty(reader.Find("report").Items);
    }

    private sealed class ProgressCheck(Action check) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => check();
    }

    [Fact]
    public void RepeatedNamesRespectSnapshotLimitFiltersAndCancellation()
    {
        var catalog = new FileNameCatalog(Database);
        File.WriteAllText(Path.Combine(Tree, "ABCD.JPG"), "large");
        File.WriteAllText(Path.Combine(Tree, "ABCD.PNG"), "a");
        catalog.Refresh(Tree);
        var first = catalog.Find(" abcd ", 1);
        Assert.True(first.Limited);
        Assert.Same(first, catalog.Find("ABCD", 1));
        Assert.Equal(1, catalog.CacheStats.Hits);
        var both = catalog.Find("abcd");
        Assert.False(both.Limited);
        Assert.Equal(2, both.Items.Count);
        Assert.Equal("ABCD.PNG", Assert.Single(catalog.Find("abcd", filters: new(Maximum: 2)).Items).Name);
        Assert.Empty(catalog.Find("abcd", filters: new(Folders: true)).Items);
        Assert.Equal(4, catalog.CacheStats.Count);
        Assert.ThrowsAny<OperationCanceledException>(() => catalog.Find("abcd", token: new(true)));
        Assert.Throws<NotSupportedException>(() => ((IList<FileNameHit>)both.Items).Clear());
        catalog.SetCacheLimit(0, false);
        Assert.Equal(0, catalog.CacheStats.Count);
        Assert.Equal(2, catalog.Find("abcd").Items.Count);
        Assert.Equal(1, catalog.CacheStats.Bypasses);
        catalog.SetCacheLimit(1024 * 1024, false);
        Assert.Equal(2, catalog.Find("abcd").Items.Count);
        Assert.Equal(1, catalog.CacheStats.Count);
        catalog.SetCacheLimit(1024 * 1024, true);
        Assert.Equal(0, catalog.CacheStats.Count);
    }

    [Fact]
    public void OtherWindowCanRefreshOrReplaceALocationWithoutReusingStaleAnswers()
    {
        var writer = new FileNameCatalog(Database);
        var reader = new FileNameCatalog(Database);
        string before = Path.Combine(Tree, "garden-one.png"), after = Path.Combine(Tree, "garden-two.png");
        File.WriteAllText(before, "a");
        writer.Refresh(Tree);
        Assert.Equal(before, Assert.Single(reader.Find("garden").Items).Path);
        Assert.Empty(reader.Find("garden-two").Items);
        writer.Remove(Tree);
        File.Move(before, after);
        writer.Refresh(Tree, live: true);
        Assert.Equal(after, Assert.Single(reader.Find("garden").Items).Path);
        Assert.Single(reader.Find("garden-two").Items);
        File.WriteAllText(after, "increased");
        Assert.NotNull(writer.UpdateLive(Tree, new Dictionary<string, bool> { [after] = false }, null, default));
        var fresh = reader.Find("garden");
        Assert.Equal(9, Assert.Single(fresh.Items).Size);
        Assert.Same(fresh, reader.Find("garden"));
        writer.Remove(Tree);
        Assert.Empty(reader.Find("garden").Items);
        Assert.Equal(1, reader.CacheStats.Hits);
    }

    [Fact]
    public async Task LiveRootReattachesAfterRenameAndImmediateReplacement()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Tree;
        File.WriteAllText(Path.Combine(folder, "previous.txt"), "before");
        catalog.Refresh(folder, live: true);
        using var monitor = new FileNameMonitor(catalog);
        try
        {
            monitor.Start();
            await Until(() => catalog.Locations().Single().Generation > 1);
            Directory.Move(folder, Path.Combine(_root, "renamed"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "replacement.txt"), "new");
            await Until(() => catalog.Find("replacement").Items.Count == 1);
            Assert.Empty(catalog.Find("previous").Items);
            File.WriteAllText(Path.Combine(folder, "subsequent.txt"), "after");
            await Until(() => catalog.Find("subsequent").Items.Count == 1);
            Assert.Equal(2, Assert.Single(catalog.Locations()).Entries);
        }
        finally { await monitor.StopAsync(); }
    }

    [Fact]
    public void ReplacingTheRootDuringAnUpdateCannotCommitAMixedSnapshot()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Tree;
        for (var i = 0; i < 2047; i++) File.WriteAllText(Path.Combine(folder, $"old-{i}.txt"), "");
        var before = catalog.Refresh(folder, live: true);
        var item = Path.Combine(folder, "final-entry.txt");
        File.WriteAllText(item, "old");
        var error = Assert.ThrowsAny<IOException>(() =>
            catalog.UpdateLive(folder, new Dictionary<string, bool> { [item] = true }, _ =>
            {
                Directory.Move(folder, Path.Combine(_root, "renamed"));
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "rebuilt.txt"), "new");
            }, default));
        Assert.Contains("replaced", error.Message);
        Assert.Equal(before.Generation, Assert.Single(catalog.Locations()).Generation);
        Assert.Single(catalog.Find("old-0.txt").Items);
        Assert.Empty(catalog.Find("final-entry").Items);
        Assert.Equal(1, catalog.Refresh(folder).Entries);
        Assert.Single(catalog.Find("rebuilt").Items);
        Assert.Empty(catalog.Find("old-0.txt").Items);
    }

    [Fact]
    public async Task LiveRefreshKeepsExistingSubscriptionsAndDoesNotStartADuplicateScan()
    {
        var folder = Tree;
        var catalog = new FileNameCatalog(Path.Combine(folder, "names.db"));
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        File.WriteAllText(Path.Combine(folder, "names.db-photo.jpg"), "sibling");
        using var monitor = new FileNameMonitor(catalog);
        try
        {
            await monitor.RefreshAsync(folder, null, default, true, "");
            await Until(() => File.Exists(catalog.LeasePath));
            await monitor.RefreshAsync(other, null, default, true, "");
            await Until(() => File.Exists(catalog.LeasePath));
            await Task.Delay(1400);
            var roots = catalog.Locations();
            Assert.Equal(2, roots.Count);
            Assert.All(roots, item => Assert.Equal(1, item.Generation));
            Assert.Equal("names.db-photo.jpg", Assert.Single(catalog.Find("names.db").Items).Name);
            await monitor.RemoveAsync(other, default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                monitor.RefreshAsync(folder, null, new(true), true, "*.jpg"));
            File.WriteAllText(Path.Combine(folder, "another.jpg"), "change");
            await Until(() => catalog.Find("another").Items.Count == 1);
            var remaining = Assert.Single(catalog.Locations());
            Assert.Equal(2, remaining.Generation);
            Assert.Equal(2, remaining.Entries);
            Assert.Equal("", remaining.Exclusions);
        }
        finally { await monitor.StopAsync(); }
    }

    [Fact]
    public async Task LiveWatchCapturesAnEditWhileTheFirstScanIsInProgress()
    {
        var catalog = new FileNameCatalog(Database);
        var folder = Tree;
        for (var i = 0; i < 2048; i++) File.WriteAllText(Path.Combine(folder, $"name-{i}.txt"), "first");
        using var monitor = new FileNameMonitor(catalog) { Transferring = true };
        try
        {
            var first = Path.Combine(folder, "name-0.txt");
            var progress = new ProgressCheck(() => File.WriteAllText(first, "second value"));
            await monitor.RefreshAsync(folder, progress, default, true, "");
            Assert.Equal(5, Assert.Single(catalog.Find("name-0.txt").Items).Size);
            monitor.Transferring = false;
            await Until(() => catalog.Find("name-0.txt").Items.Single().Size == 12);
            await monitor.SetLiveAsync(folder, false, default);
            await Until(() => !File.Exists(catalog.LeasePath));
            Assert.False(Assert.Single(catalog.Locations()).Live);
        }
        finally { await monitor.StopAsync(); }
    }

    [Fact]
    public void PrivateProfileExclusionIncludesLauncherPackagesAndScratchOnlyForTheLauncher()
    {
        Assert.Equal(@"D:\Project\.sumafile-local", SumaFilePaths.PrivateArea(@"D:\Project\.sumafile-local\profile\"));
        Assert.Equal(@"D:\App\profile", SumaFilePaths.PrivateArea(@"D:\App\profile\"));
        Assert.Equal(@"D:\Data\SumaFile", SumaFilePaths.PrivateArea(@"D:\Data\SumaFile"));
    }
}
