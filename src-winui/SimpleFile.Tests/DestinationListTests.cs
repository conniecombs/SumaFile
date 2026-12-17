using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class DestinationListTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sf-destinations-");
    private readonly Store _store = new();
    public void Dispose() => _root.Delete(true);

    private sealed class Store : ISettingsBackend
    {
        internal string? Value;
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult(Value);
        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => throw new NotSupportedException();
        public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            Assert.Equal(DestinationLists.SettingKey, key);
            await Task.Yield();
            Value = value;
        }
    }

    private string Folder(string name) => _root.CreateSubdirectory(name).FullName;
    private TransferDestinations Plan() => new([Path.Combine(Folder("Incoming"), "private filename.jpg")]);

    private async Task<(DestinationList List, TransferDestinations Plan)> CreateAsync()
    {
        var plan = Plan();
        foreach (var name in new[] { "Gallery", "Archive" }) await plan.AddAsync(Folder(name), false, default);
        var list = Assert.Single(await new DestinationLists(_store).SaveAsync("  Studio  ", plan));
        return (list, plan);
    }

    [Fact]
    public async Task OnlyDestinationsPersistAndManualAdditionsRetainTheirOrder()
    {
        var (list, plan) = await CreateAsync();
        Assert.Equal("Studio", list.Name);
        Assert.DoesNotContain("private filename", _store.Value);
        var another = Plan();
        var initial = await another.AddAsync(Folder("Review"), false, default);
        var reload = Assert.Single(await new DestinationLists(_store).LoadAsync());
        var added = await another.AddListAsync(reload, false, default);
        Assert.Equal(plan.Targets, added);
        Assert.Equal([initial, .. plan.Targets], another.Targets);
        Assert.False(File.Exists(Path.Combine(Folder("Gallery"), "private filename.jpg")));
    }

    [Fact]
    public async Task ChangedOrOfflineDestinationNeverAddsPartOfAList()
    {
        var (list, plan) = await CreateAsync();
        var another = Plan();
        var existing = await another.AddAsync(Folder("Review"), false, default);
        var archive = list.Folders.Last().Path;
        Directory.Move(archive, archive + "-old");
        var library = new DestinationLists(_store);
        Assert.Single(await library.LoadAsync());
        await Assert.ThrowsAsync<IOException>(() => another.AddListAsync(list, false, default));
        await Assert.ThrowsAsync<IOException>(() => library.SaveAsync("stale", plan));
        Directory.CreateDirectory(archive);
        if (OperatingSystem.IsWindows()) await Assert.ThrowsAsync<IOException>(() => another.AddListAsync(list, false, default));
        Assert.Equal(existing, Assert.Single(another.Targets));
        Assert.Empty(await library.RemoveAsync(list));
        Assert.True(Directory.Exists(archive));
        Assert.True(Directory.Exists(archive + "-old"));
    }

    [Fact]
    public async Task MoveOverlapAndCancellationKeepTheOriginalSelection()
    {
        var (list, _) = await CreateAsync();
        var plan = Plan();
        await Assert.ThrowsAsync<InvalidDataException>(() => plan.AddListAsync(list, true, default));
        Assert.Empty(plan.Targets);
        var child = await plan.AddAsync(Folder(@"Archive\Day"), false, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => plan.AddListAsync(list, false, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.AddListAsync(list, false, new(true)));
        Assert.Equal(child, Assert.Single(plan.Targets));
        var conflict = new TransferDestinations([Path.Combine(Folder("Archive"), "image.jpg")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => conflict.AddListAsync(list, false, default));
        Assert.Empty(conflict.Targets);
    }

    [Fact]
    public async Task ConcurrentSavesAndAStaleRemovalPreserveTheOtherWindow()
    {
        var (list, plan) = await CreateAsync();
        var library = new DestinationLists(_store);
        await Task.WhenAll(library.SaveAsync("A", plan), new DestinationLists(_store).SaveAsync("B", plan));
        await Assert.ThrowsAsync<InvalidDataException>(() => library.SaveAsync("sTUDio", plan));
        await library.RemoveAsync(list);
        await library.SaveAsync("Studio", plan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => library.RemoveAsync(list));
        Assert.Equal(["A", "B", "Studio"], (await library.LoadAsync()).Select(item => item.Name));
    }

    [Fact]
    public async Task RejectsCorruptEntriesBeforeContactingTheStoredLocations()
    {
        var (item, plan) = await CreateAsync();
        void Reject(DestinationList entry) => Assert.Throws<InvalidDataException>(() =>
            DestinationLists.Parse(JsonSerializer.Serialize(new[] { entry })));
        Reject(item with { Folders = [] });
        Reject(item with { Folders = [null!] });
        Reject(item with { Folders = [item.Folders[0], item.Folders[0]] });
        Reject(item with { Folders = [item.Folders[0] with { Identity = "fake" }] });
        Reject(item with { Folders = [item.Folders[0] with { Path = @"\\.\pipe\named" }] });
        Reject(item with { Name = "\u202etest" });
        Reject(item with { Id = Guid.Empty });
        _store.Value = "[{}";
        await Assert.ThrowsAsync<InvalidDataException>(() => new DestinationLists(_store).SaveAsync("another", plan));
        Assert.Equal("[{}", _store.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("photo\narchive")]
    public async Task BadNamesCannotReplaceAnySavedList(string name)
    {
        var (_, plan) = await CreateAsync();
        var before = _store.Value;
        await Assert.ThrowsAsync<InvalidDataException>(() => new DestinationLists(_store).SaveAsync(name, plan));
        Assert.Equal(before, _store.Value);
    }
}
