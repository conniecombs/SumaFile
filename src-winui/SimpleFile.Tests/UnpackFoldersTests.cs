using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// "Unpack folder here" for one or several folders: one move, one Undo step, a question when names collide, and
/// folders that stay when something is left in them. The tests work on real folders; the fake service moves real
/// files to the exact paths it is given.
/// </summary>
public sealed class UnpackFoldersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-unpack-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static Task<UnpackCollisionAnswer?> NotAsked(UnpackCollisions collisions) =>
        throw new InvalidOperationException($"Nobody should be asked: {collisions.ExampleName}");

    private static Func<UnpackCollisions, Task<UnpackCollisionAnswer?>> Answer(UnpackCollisionAnswer? answer) =>
        _ => Task.FromResult(answer);

    [Fact]
    public async Task SeveralFoldersAreUnpackedByOneMoveAndRemoved()
    {
        var folders = new[] { Folder("Album 1", "a.mp3"), Folder("Album 2", "b.mp3", "c.mp3"), Folder("Album 3", "d.mp3") };
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        Assert.Single(service.Moves);
        Assert.Equal(["a.mp3", "b.mp3", "c.mp3", "d.mp3"], Names(_root));
        Assert.Equal(new UnpackOutcome(3, [], 0, 0, false), outcome, SameOutcome);
        Assert.Equal(0, service.Deletes);
        Assert.Equal("Unpack 3 folders", Assert.Single(workspace.Undo.Entries).Description);
    }

    [Fact]
    public async Task OneUndoPutsEveryItemBackIntoItsFolder()
    {
        var folders = new[] { Folder("Album 1", "a.mp3"), Folder("Album 2", "b.mp3", "c.mp3") };
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync(folders, NotAsked);

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.Equal(["a.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3", "c.mp3"], Names(folders[1]));
        Assert.False(workspace.Undo.CanUndo);

        await workspace.Undo.RedoAsync();

        Assert.Equal(["a.mp3", "b.mp3", "c.mp3"], Names(_root));
    }

    [Fact]
    public async Task ACollisionIsAskedAboutOnce_BeforeAnythingMoves()
    {
        var folders = new[] { Folder("Album 1", "cover.jpg"), Folder("Album 2", "cover.jpg") };
        var workspace = await WorkspaceAsync(RealService());
        var asked = new List<UnpackCollisions>();

        await workspace.UnpackFoldersAsync(folders, collisions =>
        {
            asked.Add(collisions);
            Assert.True(File.Exists(Path.Combine(folders[0], "cover.jpg")));
            Assert.True(File.Exists(Path.Combine(folders[1], "cover.jpg")));
            return Task.FromResult<UnpackCollisionAnswer?>(UnpackCollisionAnswer.KeepBothNumbered);
        });

        var collisions = Assert.Single(asked);
        Assert.Equal(2, collisions.ItemCount);
        Assert.Equal("cover.jpg", collisions.ExampleName);
    }

    [Theory]
    [InlineData(UnpackCollisionAnswer.FolderNameInFront, "Album 1 - cover.jpg|Album 2 - cover.jpg|a.mp3")]
    [InlineData(UnpackCollisionAnswer.KeepBothNumbered, "a.mp3|cover (1).jpg|cover.jpg")]
    [InlineData(UnpackCollisionAnswer.LeaveInFolders, "Album 1|Album 2|a.mp3")]
    public async Task TheAnswerDecidesTheNames(UnpackCollisionAnswer answer, string expected)
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "cover.jpg"), Folder("Album 2", "cover.jpg") };
        var workspace = await WorkspaceAsync(RealService());

        var outcome = await workspace.UnpackFoldersAsync(folders, Answer(answer));

        Assert.Equal(expected.Split('|'), Names(_root));
        if (answer == UnpackCollisionAnswer.LeaveInFolders)
        {
            Assert.Equal(new UnpackOutcome(2, folders, 2, 0, false), outcome, SameOutcome);
            Assert.Equal(["cover.jpg"], Names(folders[0]));
            Assert.Equal(["cover.jpg"], Names(folders[1]));
        }
        else
        {
            Assert.Equal(new UnpackOutcome(2, [], 0, 0, false), outcome, SameOutcome);
        }
    }

    [Fact]
    public async Task UndoGivesAnItemItsOwnNameBack()
    {
        var folders = new[] { Folder("Album 1", "cover.jpg"), Folder("Album 2", "cover.jpg") };
        File.WriteAllText(Path.Combine(folders[1], "cover.jpg"), "the second cover");
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync(folders, Answer(UnpackCollisionAnswer.FolderNameInFront));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.Equal("cover.jpg", File.ReadAllText(Path.Combine(folders[0], "cover.jpg")));
        Assert.Equal("the second cover", File.ReadAllText(Path.Combine(folders[1], "cover.jpg")));
    }

    [Fact]
    public async Task CancellingTheQuestionChangesNothing()
    {
        var folders = new[] { Folder("Album 1", "cover.jpg"), Folder("Album 2", "cover.jpg") };
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, Answer(null));

        Assert.Equal(new UnpackOutcome(2, folders, 0, 0, true), outcome, SameOutcome);
        Assert.Empty(service.Moves);
        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.False(workspace.Undo.CanUndo);
    }

    /// <summary>The folder's own name is taken while its items move: a single folder is asked about it too.</summary>
    [Fact]
    public async Task AFolderThatHoldsAFolderOfItsOwnNameIsUnpacked()
    {
        var album = Folder("Album", "x.txt");
        Directory.CreateDirectory(Path.Combine(album, "Album"));
        File.WriteAllText(Path.Combine(album, "Album", "inner.txt"), "inner");
        var workspace = await WorkspaceAsync(RealService());

        var outcome = await workspace.UnpackFoldersAsync([album], Answer(UnpackCollisionAnswer.FolderNameInFront));

        Assert.Equal(["Album - Album", "x.txt"], Names(_root));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(_root, "Album - Album", "inner.txt")));
        Assert.Empty(outcome.Remaining);
        Assert.Equal("Unpack folder", workspace.Undo.NextUndoDescription);
    }

    [Fact]
    public async Task AnItemThatCannotBeMovedStaysWithItsFolder_AndTheRestIsOneUndo()
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "stuck.mp3"), Folder("Album 2", "b.mp3") };
        var service = RealService();
        // As the file service fails a transfer in which one item could not be moved.
        service.Instead = items =>
        {
            service.Instead = null;
            var moved = items.Where(item => Path.GetFileName(item.Source) != "stuck.mp3").Select(MoveReal).ToArray();
            var stuck = items.Single(item => Path.GetFileName(item.Source) == "stuck.mp3");
            throw new TransferOperationException(
                "1 item could not be moved",
                new TransferBatchOutcome
                {
                    Status = "failed",
                    Committed = moved,
                    Failed = [new TransferFailure { Source = stuck.Source, Destination = stuck.Destination, Error = "in use" }],
                },
                new IOException("in use"));
        };
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        Assert.Equal(new UnpackOutcome(2, [folders[0]], 0, 1, false), outcome, SameOutcome);
        Assert.Equal(["Album 1", "a.mp3", "b.mp3"], Names(_root));
        Assert.Equal(["stuck.mp3"], Names(folders[0]));
        Assert.Equal(0, service.Deletes);

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a.mp3", "stuck.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3"], Names(folders[1]));
    }

    [Fact]
    public async Task ACancelledMoveKeepsWhatMovedInTheUndoStep()
    {
        var folders = new[] { Folder("Album 1", "a1.mp3", "a2.mp3"), Folder("Album 2", "b.mp3") };
        var service = RealService();
        service.Instead = items =>
        {
            service.Instead = null;
            var moved = items.Take(2).Select(MoveReal).ToArray();
            throw new TransferCanceledException("op", moved, [items[2].Source], CancellationToken.None);
        };
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        // Stopped is not failed: the item that never moved is not counted as one that could not be.
        Assert.Equal(new UnpackOutcome(2, [folders[1]], 0, 0, true), outcome, SameOutcome);
        Assert.Equal(["Album 2", "a1.mp3", "a2.mp3"], Names(_root));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a1.mp3", "a2.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3"], Names(folders[1]));
    }

    /// <summary>
    /// Between an unpack and its Undo the user deleted one of the items and made a folder with the name of one
    /// that was removed. The rest goes back, into the folder that is there.
    /// </summary>
    [Fact]
    public async Task UndoSkipsAnItemThatIsGoneAndUsesAFolderThatIsThereAgain()
    {
        var folders = new[] { Folder("Album 1", "a1.mp3", "a2.mp3"), Folder("Album 2", "b.mp3") };
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync(folders, NotAsked);
        File.Delete(Path.Combine(_root, "a1.mp3"));
        Directory.CreateDirectory(folders[1]);
        File.WriteAllText(Path.Combine(folders[1], "new.txt"), "new");

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.Equal(["a2.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3", "new.txt"], Names(folders[1]));
    }

    [Fact]
    public async Task AnEmptyFolderIsRemoved()
    {
        var folders = new[] { Folder("Empty"), Folder("Album", "a.mp3") };
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        Assert.Equal(["a.mp3"], Names(_root));
        Assert.Empty(outcome.Remaining);

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album", "Empty"], Names(_root));
    }

    [Fact]
    public async Task FoldersWithDifferentParentsAreRefused()
    {
        var here = Folder("Album", "a.mp3");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "Other", "Album 2")).FullName;
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync([here, elsewhere], NotAsked);

        Assert.Equal(new UnpackOutcome(0, [], 0, 0, false), outcome, SameOutcome);
        Assert.Empty(service.Moves);
        Assert.True(File.Exists(Path.Combine(here, "a.mp3")));
    }

    /// <summary>Inside an archive nothing is on disk: one folder is unpacked as it always was, and nobody is asked.</summary>
    [Fact]
    public async Task OneFolderInsideAnArchiveIsUnpackedAsBefore()
    {
        const string archive = @"C:\data\photos.zip";
        const string album = archive + @"\Album";
        var backend = FakeExplorerBackend.Typical();
        backend.Home = archive;
        backend.Listings[archive] = new DirectoryListing { Path = archive, Entries = [new FileEntry { Name = "Album", Path = album, IsDir = true }] };
        backend.Listings[album] = new DirectoryListing
        {
            Path = album,
            Parent = archive,
            Entries = [new FileEntry { Name = "a.jpg", Path = album + @"\a.jpg" }],
        };
        var ipc = new ConfigurableIpc();
        string[]? moved = null;
        string? conflict = null;
        ipc.MoveWithProgressHandler = (sources, destination, _, action, _) =>
        {
            moved = sources;
            conflict = action;
            return Task.FromResult(sources
                .Select(source => new TransferResult { Source = source, Destination = destination + "\\" + PathRules.Basename(source) })
                .ToArray());
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();

        var outcome = await workspace.UnpackFoldersAsync([album], NotAsked);

        Assert.Equal([album + @"\a.jpg"], moved!);
        Assert.Equal("keep-both", conflict);
        Assert.Equal(1, outcome.Folders);
    }

    [Fact]
    public async Task SeveralFoldersInsideAnArchiveAreRefused()
    {
        const string archive = @"C:\data\photos.zip";
        var backend = FakeExplorerBackend.Typical();
        backend.Home = archive;
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(new ConfigurableIpc()));
        await workspace.InitializeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workspace.UnpackFoldersAsync([archive + @"\A", archive + @"\B"], NotAsked));
    }

    private static readonly IEqualityComparer<UnpackOutcome> SameOutcome = EqualityComparer<UnpackOutcome>.Create(
        (a, b) => a is not null && b is not null && a.Folders == b.Folders && a.Remaining.SequenceEqual(b.Remaining)
            && a.LeftForNames == b.LeftForNames && a.NotMoved == b.NotMoved && a.Cancelled == b.Cancelled);

    /// <summary>A folder under the root with these files, each holding its own name.</summary>
    private string Folder(string name, params string[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(folder, file), file);
        }

        return folder;
    }

    private static string[] Names(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    private async Task<ExplorerWorkspace> WorkspaceAsync(Service service)
    {
        var backend = new FakeExplorerBackend
        {
            Home = _root,
            ListDirectoryHandler = (path, _) => Task.FromResult(ListRealFolder(path)),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(service.Ipc));
        await workspace.InitializeAsync();
        return workspace;
    }

    private static DirectoryListing ListRealFolder(string path) => new()
    {
        Path = path,
        Parent = Path.GetDirectoryName(path),
        Entries =
        [
            .. Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal).Select(entry => new FileEntry
            {
                Name = Path.GetFileName(entry),
                Path = entry,
                IsDir = Directory.Exists(entry),
            }),
        ],
    };

    /// <summary>Moves one item to the exact path it is given. A path that is taken is a fault of the plan.</summary>
    private static TransferResult MoveReal(TransferItemRequest item)
    {
        if (File.Exists(item.Destination) || Directory.Exists(item.Destination))
        {
            throw new InvalidOperationException($"{item.Destination} is taken");
        }

        Assert.Equal("error", item.Action);
        Directory.Move(item.Source, item.Destination);
        return new TransferResult { Source = item.Source, Destination = item.Destination };
    }

    /// <summary>A fake service that makes folders and moves real files, and counts the deletes it is asked for.</summary>
    private static Service RealService()
    {
        var service = new Service();
        service.Ipc.CreateDirectoryHandler = (parent, name, _) =>
        {
            var path = Path.Combine(parent, name);
            if (Directory.Exists(path))
            {
                throw new IpcException(Protocol.ErrApplication, $"Directory already exists: {name}");
            }

            Directory.CreateDirectory(path);
            return Task.FromResult(path);
        };
        service.Ipc.MoveItemsWithProgressHandler = (items, _, _, _) =>
        {
            service.Moves.Add(items);
            return Task.FromResult(service.Instead is { } instead ? instead(items) : items.Select(MoveReal).ToArray());
        };
        service.Ipc.DeleteEntryHandler = (_, _) =>
        {
            service.Deletes++;
            return Task.CompletedTask;
        };
        return service;
    }

    private sealed class Service
    {
        public ConfigurableIpc Ipc { get; } = new();
        public List<TransferItemRequest[]> Moves { get; } = [];
        public int Deletes { get; set; }

        /// <summary>What the next move does in place of moving everything; a test fails or stops a move with it.</summary>
        public Func<TransferItemRequest[], TransferResult[]>? Instead { get; set; }
    }
}
