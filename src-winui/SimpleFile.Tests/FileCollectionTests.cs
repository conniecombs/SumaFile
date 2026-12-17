using System.Text;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileCollectionTests
{
    private sealed class Store : ISettingsBackend
    {
        public string? Value { get; set; }
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult(Value);
        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => throw new NotSupportedException();
        public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            Assert.Equal(CollectionStore.SettingKey, key);
            await Task.Yield();
            Value = value;
        }
    }

    [Fact]
    public void PathsKeepOrderCaseAndSameNamesInDifferentFolders()
    {
        var collection = FileCollection.Create("  My review  ", [@"C:\B\Same.txt", "c:/B/Same.txt", @"C:\A\Same.txt"])
            .Add([@"C:\B\same.txt", @"\\?\C:\B\Same.txt", @"\\?\UNC\host\team\doc", @"\\host\team\doc", @"C:\A\"]);
        Assert.Equal("My review", collection.Name);
        Assert.Equal([@"C:\B\Same.txt", @"C:\A\Same.txt", @"C:\B\same.txt", @"\\host\team\doc", @"C:\A"], collection.Paths);
        Assert.Equal([@"C:\A\Same.txt", @"C:\B\same.txt", @"\\host\team\doc", @"C:\A"], collection.Remove(["C:/B/Same.txt"]).Paths);
        Assert.Equal(5, collection.Paths.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("c:relative")]
    [InlineData("C:/")]
    [InlineData("Z:/../abs")]
    [InlineData(@"C:\a\file:ads")]
    [InlineData(@"C:\a\COM¹.ini")]
    [InlineData(@"C:\a\foo.")]
    [InlineData(@"C:\a\bar ")]
    [InlineData("D:/one\ntwo.txt")]
    [InlineData(@"\\?\GLOBALROOT\Device\Volume\dir")]
    [InlineData(@"\\.\pipe\name")]
    [InlineData(@"\\example\pipe\name")]
    [InlineData(@"\\user@host\share\name")]
    [InlineData(@"\\example\share")]
    [InlineData(@"\\server\\share\path")]
    [InlineData("sftp://user:password@example/input")]
    [InlineData("recycle-bin:")]
    public void RejectsAmbiguousOrNonFilePaths(string? path) =>
        Assert.Throws<InvalidDataException>(() => FileCollection.Create("Set", [path!]));

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"format":"sumafile.collection.v2","name":"X","paths":[]}""")]
    [InlineData("""{"format":"sumafile.collection.v1","name":"X","name":"Y","paths":[]}""")]
    [InlineData("""{"format":"sumafile.collection.v1","name":"X","paths":[],"run":"program"}""")]
    [InlineData("""{"format":"sumafile.collection.v1","name":"X","paths":[null]}""")]
    [InlineData("""{"format":"sumafile.collection.v1","name":"X","paths":["../s"]}""")]
    public void RejectsMalformedImports(string input) =>
        Assert.Throws<InvalidDataException>(() => FileCollection.Parse(Encoding.UTF8.GetBytes(input)));

    [Fact]
    public async Task PortableListHasNoLocalIdentityAndNeverContactsReferencesOnImport()
    {
        var root = Directory.CreateTempSubdirectory("sf-list-");
        try
        {
            var items = new[] { @"C:\資料\Заметки.md", @"\\nonexistent.invalid\team\file.docx" };
            var list = FileCollection.Create("Plan 🎨", items);
            var db = new Store();
            var saved = Assert.Single(await new CollectionStore(db).SaveAsync(list));
            var file = saved.Export(root.FullName);
            Assert.EndsWith(".sfcollection.json", file);
            Assert.DoesNotContain(saved.Revision.ToString(), File.ReadAllText(file));
            var imported = FileCollection.Read(file);
            Assert.Equal(items, imported.Paths);
            Assert.Equal(list.Name, imported.Name);
            Assert.NotEqual(saved.Id, imported.Id);
            Assert.Equal(Guid.Empty, imported.Revision);
            Assert.DoesNotContain(CollectionStore.SettingKey, SettingsArchive.Keys);
            Assert.NotEqual(file, imported.Export(root.FullName));
            Assert.Throws<OperationCanceledException>(() => imported.Export(root.FullName, new(true)));
            Assert.Equal(2, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task TwoWindowsKeepIndependentUpdatesAndRejectStaleDeletesAndResurrections()
    {
        var db = new Store();
        var left = new CollectionStore(db);
        var right = new CollectionStore(db);
        await Task.WhenAll(left.SaveAsync(FileCollection.Create("A", [])), right.SaveAsync(FileCollection.Create("B", [])));
        var copy = (await left.LoadAsync()).First();
        Assert.Equal("A", copy.Name);
        var entries = await right.SaveAsync(copy.Add([@"C:\f1"]));
        Assert.Equal(2, entries.Length);
        Assert.NotEqual(copy.Revision, entries[0].Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => left.DeleteAsync(copy));
        await Assert.ThrowsAsync<InvalidOperationException>(() => left.SaveAsync(copy with { Name = "C" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => left.SaveAsync(FileCollection.Create("a", [])));
        Assert.Equal("B", Assert.Single(await right.DeleteAsync(entries[0])).Name);
        await Assert.ThrowsAsync<InvalidOperationException>(() => left.SaveAsync(entries[0]));
        Assert.Equal("B", Assert.Single(await left.LoadAsync()).Name);
    }

    [Fact]
    public async Task CorruptLibraryIsNeverSilentlyReplaced()
    {
        var db = new Store { Value = "broken" };
        await Assert.ThrowsAsync<JsonException>(() => new CollectionStore(db).SaveAsync(FileCollection.Create("X", [])));
        Assert.Equal("broken", db.Value);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new CollectionStore(db).LoadAsync(new(true)));
    }

    [Fact]
    public async Task MissingReferencesRemainSavedAndRemovingDoesNotDeleteFiles()
    {
        var root = Directory.CreateTempSubdirectory("sf-list-read-");
        try
        {
            var file = Path.Combine(root.FullName, "Notes.TXT");
            var missing = Path.Combine(root.FullName, "later.txt");
            File.WriteAllText(file, "Hello");
            var collection = FileCollection.Create("Set", [file, missing, root.FullName]);
            var reader = new CollectionReader();
            var found = await reader.ReadAsync(collection);
            Assert.Equal([file, root.FullName], found.Available.Select(row => row.Path));
            Assert.Equal(5UL, found.Available[0].Size);
            Assert.Equal("txt", found.Available[0].Extension);
            Assert.True(found.Available[1].IsDir);
            Assert.Equal("Path not found", found.Unavailable[missing]);
            File.WriteAllText(missing, "Here");
            var again = await reader.ReadAsync(collection.Remove([file]));
            Assert.Empty(again.Unavailable);
            Assert.Equal([missing, root.FullName], again.Available.Select(row => row.Path));
            Assert.Equal("Hello", File.ReadAllText(file));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task BlockedVolumeKeepsEarlierResultsAndDoesNotBlockOtherVolumes()
    {
        using var hold = new ManualResetEventSlim();
        var blocked = @"\\stall.invalid\volume\blocked";
        var later = @"\\stall.invalid\volume\later";
        var ok = @"\\stall.invalid\volume\ok";
        var reader = new CollectionReader
        {
            BatchTimeout = TimeSpan.FromMilliseconds(300),
            Probe = path =>
            {
                if (path == blocked) hold.Wait(TimeSpan.FromSeconds(5));
                if (path == @"C:\denied") throw new UnauthorizedAccessException();
                return new SearchResult { Path = path };
            },
        };
        var collection = FileCollection.Create("Set", [ok, blocked, later, @"C:\ok", @"C:\denied"]);
        try
        {
            var found = await reader.ReadAsync(collection).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal([ok, @"C:\ok"], found.Available.Select(row => row.Path));
            Assert.Equal("Access denied", found.Unavailable[@"C:\denied"]);
            Assert.Contains("timed out", found.Unavailable[blocked]);
            Assert.Contains("timed out", found.Unavailable[later]);
        }
        finally { hold.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(collection, token: new(true)));
    }

    [Fact]
    public async Task LargeLibraryPreservesFinalEntry()
    {
        var store = new CollectionStore(new Store());
        var full = FileCollection.Create("All results",
            Enumerable.Range(0, FileCollection.MaximumItems).Select(i => $@"R:\dataset\file{i}.txt"));
        await store.SaveAsync(full);
        var loaded = Assert.Single(await store.LoadAsync());
        Assert.Equal(250000, loaded.Paths.Length);
        Assert.Equal(@"R:\dataset\file249999.txt", loaded.Paths[^1]);
        Assert.Throws<InvalidDataException>(() => loaded.Add([@"C:\extra"]));
    }
}
