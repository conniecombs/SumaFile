using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// "Unpack folder here" for one or several folders: one move, one Undo step, a question when names collide, and
/// folders that stay when something is left in them. The tests work on real folders; the fake service moves real
/// files to the exact paths it is given, as the file service does (see <see cref="MoveLikeTheService"/>).
/// </summary>
public sealed class UnpackFoldersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-unpack-").FullName;
    private readonly string _elsewhere = Directory.CreateTempSubdirectory("sumafile-unpack-elsewhere-").FullName;

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _elsewhere })
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
        }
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
        Assert.Equal(new UnpackOutcome(3, [], 4, 0, 0, false), outcome, SameOutcome);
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
            Assert.Equal(new UnpackOutcome(2, folders, 1, 2, 0, false), outcome, SameOutcome);
            Assert.Equal(["cover.jpg"], Names(folders[0]));
            Assert.Equal(["cover.jpg"], Names(folders[1]));
        }
        else
        {
            Assert.Equal(new UnpackOutcome(2, [], 3, 0, 0, false), outcome, SameOutcome);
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

        Assert.Equal(new UnpackOutcome(2, folders, 0, 0, 0, true), outcome, SameOutcome);
        Assert.Empty(service.Moves);
        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.False(workspace.Undo.CanUndo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheSelectionCannotRedirectCleanupOrRedo(bool duringQuestion)
    {
        var album = Folder("Album", "cover.jpg");
        var unrelated = Folder("Unrelated");
        File.WriteAllText(Path.Combine(_root, "cover.jpg"), "existing");
        var selection = new[] { album };
        var workspace = await WorkspaceAsync(RealService());

        var outcome = await workspace.UnpackFoldersAsync(selection, _ =>
        {
            if (duringQuestion) selection[0] = unrelated;
            return Task.FromResult<UnpackCollisionAnswer?>(UnpackCollisionAnswer.KeepBothNumbered);
        });

        Assert.True(Directory.Exists(unrelated));
        Assert.False(Directory.Exists(album));
        Assert.Empty(outcome.Remaining);
        selection[0] = unrelated;
        await workspace.Undo.UndoAsync();
        Assert.Equal(["cover.jpg"], Names(album));
        await workspace.Undo.RedoAsync();
        Assert.True(Directory.Exists(unrelated));
        Assert.False(Directory.Exists(album));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(_root, "cover.jpg")));
        Assert.Equal("cover.jpg", File.ReadAllText(Path.Combine(_root, "cover (1).jpg")));
    }

    [Fact]
    public async Task CancellingWhileAnsweringDoesNotStartTheMoveOrRemoveEmptyFolders()
    {
        var folders = new[] { Folder("Empty"), Folder("Album", "cover.jpg") };
        File.WriteAllText(Path.Combine(_root, "cover.jpg"), "existing");
        using var stop = new CancellationTokenSource();
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.UnpackFoldersAsync(folders, _ =>
            {
                stop.Cancel();
                return Task.FromResult<UnpackCollisionAnswer?>(UnpackCollisionAnswer.KeepBothNumbered);
            }, stop.Token));

        Assert.Empty(service.Moves);
        Assert.True(Directory.Exists(folders[0]));
        Assert.Equal(["cover.jpg"], Names(folders[1]));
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
    public async Task RedoKeepsAnEmptyFolderTheUserRecreatedBeforeUndo()
    {
        var album = Folder("Album", "cover.jpg");
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync([album], NotAsked);
        Directory.CreateDirectory(album);

        await workspace.Undo.UndoAsync();
        Assert.Equal(["cover.jpg"], Names(album));
        await workspace.Undo.RedoAsync();

        Assert.Equal(["Album", "cover.jpg"], Names(_root));
        Assert.Empty(Names(album));
    }

    [Fact]
    public async Task RedoLeavesAFolderThatTheOriginalUnpackDidNotRemove()
    {
        var first = Folder("Album 1", "cover.jpg");
        var second = Folder("Album 2", "cover.jpg");
        var service = RealService();
        service.Refuse = item => item.Source == Path.Combine(second, "cover.jpg") ? "in use" : null;
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync([first, second], Answer(UnpackCollisionAnswer.KeepBothNumbered));
        Assert.Equal(new UnpackOutcome(2, [second], 1, 0, 1, false), outcome, SameOutcome);
        await workspace.Undo.UndoAsync();
        Assert.Equal(["cover.jpg"], Names(first));
        Assert.Equal(["cover.jpg"], Names(second));

        // The user empties the failed folder independently of the unpack.
        File.Move(Path.Combine(second, "cover.jpg"), Path.Combine(_root, "saved.jpg"));
        await workspace.Undo.RedoAsync();

        Assert.Equal(["Album 2", "cover.jpg", "saved.jpg"], Names(_root));
        Assert.Empty(Names(second));
    }

    [Fact]
    public async Task AnItemThatCannotBeMovedStaysWithItsFolder_AndTheRestIsOneUndo()
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "stuck.mp3"), Folder("Album 2", "b.mp3") };
        var service = RealService();
        service.Refuse = item => Path.GetFileName(item.Source) == "stuck.mp3" ? "in use" : null;
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        Assert.Equal(new UnpackOutcome(2, [folders[0]], 2, 0, 1, false), outcome, SameOutcome);
        Assert.Equal("stuck.mp3", outcome.NotMovedName);
        Assert.Equal("in use", outcome.NotMovedReason);
        Assert.Equal(["Album 1", "a.mp3", "b.mp3"], Names(_root));
        Assert.Equal(["stuck.mp3"], Names(folders[0]));
        Assert.Equal(0, service.Deletes);

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a.mp3", "stuck.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3"], Names(folders[1]));
    }

    /// <summary>
    /// The file service can stop answering in the middle of a move (it crashed, its pipe broke): then it says
    /// nothing of what moved. What did move is found on disk and is in the Undo step all the same.
    /// </summary>
    [Fact]
    public async Task WhenTheServiceStopsAnsweringWhatMovedIsStillOneUndo()
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "b.mp3"), Folder("Album 2", "c.mp3") };
        var service = RealService();
        service.BreakAfter = 1;
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        Assert.Equal(new UnpackOutcome(2, [.. folders], 1, 0, 2, false), outcome, SameOutcome);
        Assert.Equal("the file service stopped", outcome.NotMovedReason);
        Assert.Null(outcome.NotMovedName);
        Assert.Equal(["Album 1", "Album 2", "a.mp3"], Names(_root));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album 1", "Album 2"], Names(_root));
        Assert.Equal(["a.mp3", "b.mp3"], Names(folders[0]));
    }

    /// <summary>
    /// Undo is run from the window's thread. Asking the file system about each item there would hold the
    /// window up on a slow share, so it is asked elsewhere.
    /// </summary>
    [Fact]
    public async Task UndoAsksTheFileSystemOffTheCallersThread()
    {
        var folders = new[] { Folder("Album 1", "a.mp3"), Folder("Album 2", "b.mp3") };
        var window = new SynchronizationContext();
        var recording = false;
        var seen = new List<SynchronizationContext?>();
        var undo = new UndoStack
        {
            Existence = path =>
            {
                if (recording) lock (seen) seen.Add(SynchronizationContext.Current);
                return NativePath.Existence(path);
            },
        };
        var workspace = await WorkspaceAsync(RealService(), undo);
        await workspace.UnpackFoldersAsync(folders, NotAsked);
        recording = true;
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(window);
        Task undoing;
        try
        {
            undoing = workspace.Undo.UndoAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        await undoing;

        Assert.NotEmpty(seen);
        Assert.DoesNotContain(window, seen);
        Assert.Equal(["Album 1", "Album 2"], Names(_root));
    }

    [Fact]
    public async Task ACancelledMoveKeepsWhatMovedInTheUndoStep()
    {
        var folders = new[] { Folder("Album 1", "a1.mp3", "a2.mp3"), Folder("Album 2", "b.mp3") };
        var service = RealService();
        service.StopAfter = 2;
        var workspace = await WorkspaceAsync(service);

        var outcome = await workspace.UnpackFoldersAsync(folders, NotAsked);

        // Stopped is not failed: the item that never moved is not counted as one that could not be.
        Assert.Equal(new UnpackOutcome(2, [folders[1]], 2, 0, 0, true), outcome, SameOutcome);
        Assert.Equal(["Album 2", "a1.mp3", "a2.mp3"], Names(_root));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a1.mp3", "a2.mp3"], Names(folders[0]));
        Assert.Equal(["b.mp3"], Names(folders[1]));
    }

    /// <summary>
    /// Between an unpack and its Undo the user deleted one of the items and made a folder with the name of one
    /// that was removed. The rest goes back, into the folder that is there, and the status line says what was
    /// no longer there.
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
        Assert.Equal("1 item was no longer where the unpack put it.", workspace.Undo.LastNotice);
    }

    /// <summary>
    /// An item Undo could not check (its drive is not ready, a share is offline) may still be there: it is not
    /// taken for gone and dropped from the step. The Undo fails and changes nothing, and works once the item can
    /// be reached again.
    /// </summary>
    [Fact]
    public async Task UndoDoesNotTakeAnItemItCouldNotCheckForGone()
    {
        var album = Folder("Album", "a.mp3", "b.mp3");
        var offline = false;
        var unpacked = Path.Combine(_root, "a.mp3");
        var away = Path.Combine(_elsewhere, "a.mp3");
        var undo = new UndoStack
        {
            Existence = path => offline && PathRules.PathsEqual(path, unpacked) ? PathExistence.Unknown : NativePath.Existence(path),
        };
        var workspace = await WorkspaceAsync(RealService(), undo);
        await workspace.UnpackFoldersAsync([album], NotAsked);
        // Its drive is not ready: the file cannot be reached, and asking about it gives no answer.
        File.Move(unpacked, away);
        offline = true;

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.Undo.UndoAsync());

        Assert.True(workspace.Undo.CanUndo, "the step is kept");
        Assert.Equal(["b.mp3"], Names(_root));
        File.Move(away, unpacked);
        offline = false;

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a.mp3", "b.mp3"], Names(album));
        Assert.Equal(["Album"], Names(_root));
    }

    /// <summary>
    /// A Redo that fails for one item changes nothing: the items that moved out again go back, so none is left
    /// outside its folder while the step waits on the Redo side. Run again once the name is free, it unpacks all.
    /// </summary>
    [Fact]
    public async Task ARedoThatFailsForOneItemChangesNothing_AndCanBeRunAgain()
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "b.mp3"), Folder("Album 2", "c.mp3") };
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync(folders, NotAsked);
        await workspace.Undo.UndoAsync();
        // Another b.mp3 appears beside the folders.
        var theirs = Path.Combine(_root, "b.mp3");
        File.WriteAllText(theirs, "somebody else's b");

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.Undo.RedoAsync());

        Assert.Equal(["Album 1", "Album 2", "b.mp3"], Names(_root));
        Assert.Equal(["a.mp3", "b.mp3"], Names(folders[0]));
        Assert.Equal(["c.mp3"], Names(folders[1]));
        Assert.Equal("somebody else's b", File.ReadAllText(theirs));
        Assert.True(workspace.Undo.CanRedo);
        File.Delete(theirs);

        await workspace.Undo.RedoAsync();

        Assert.Equal(["a.mp3", "b.mp3", "c.mp3"], Names(_root));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["Album 1", "Album 2"], Names(_root));
    }

    /// <summary>
    /// An Undo that fails for one item changes nothing either: the items that went back go out again, and the
    /// folder made for them goes again. Run again, it puts back everything; a Redo then unpacks every item.
    /// </summary>
    [Fact]
    public async Task AnUndoThatFailsForOneItemChangesNothing_AndRedoThenUnpacksEverything()
    {
        var folders = new[] { Folder("Album 1", "a.mp3", "b.mp3"), Folder("Album 2", "c.mp3") };
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync(folders, NotAsked);
        // Album 1 is made again by hand, with a file of one of the names that go back into it.
        Directory.CreateDirectory(folders[0]);
        File.WriteAllText(Path.Combine(folders[0], "a.mp3"), "a new a");

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.Undo.UndoAsync());

        Assert.Equal(["Album 1", "a.mp3", "b.mp3", "c.mp3"], Names(_root));
        Assert.Equal("a new a", File.ReadAllText(Path.Combine(folders[0], "a.mp3")));
        File.Delete(Path.Combine(folders[0], "a.mp3"));

        await workspace.Undo.UndoAsync();

        Assert.Equal(["a.mp3", "b.mp3"], Names(folders[0]));
        Assert.Equal(["c.mp3"], Names(folders[1]));

        await workspace.Undo.RedoAsync();

        // The retry reused the user's Album 1 and recreated only Album 2.
        Assert.Equal(["Album 1", "a.mp3", "b.mp3", "c.mp3"], Names(_root));
        Assert.Empty(Names(folders[0]));
    }

    /// <summary>
    /// The file service merges a folder into one that is there when it is asked to with "error", as a retry
    /// does. A Redo must not: the folder there is the user's, and the next Undo would take all of it.
    /// </summary>
    [Fact]
    public async Task RedoNeverMergesIntoAFolderTheUserMade()
    {
        var album = Folder("Album", "x.txt");
        Directory.CreateDirectory(Path.Combine(album, "Scans"));
        File.WriteAllText(Path.Combine(album, "Scans", "front.png"), "front");
        var workspace = await WorkspaceAsync(RealService());
        await workspace.UnpackFoldersAsync([album], NotAsked);
        await workspace.Undo.UndoAsync();
        Directory.CreateDirectory(Path.Combine(_root, "Scans"));
        File.WriteAllText(Path.Combine(_root, "Scans", "back.png"), "back");

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.Undo.RedoAsync());

        Assert.Equal(["back.png"], Names(Path.Combine(_root, "Scans")));
        Assert.Equal(["front.png"], Names(Path.Combine(album, "Scans")));
    }

    /// <summary>Something that appears beside the folders while the question is open is not merged into either.</summary>
    [Fact]
    public async Task TheMoveNeverMergesIntoAFolderThatAppearedWhileTheQuestionWasOpen()
    {
        var folders = new[] { Folder("Album 1", "cover.jpg"), Folder("Album 2", "cover.jpg") };
        Directory.CreateDirectory(Path.Combine(folders[0], "Scans"));
        File.WriteAllText(Path.Combine(folders[0], "Scans", "front.png"), "front");
        var workspace = await WorkspaceAsync(RealService());

        var outcome = await workspace.UnpackFoldersAsync(folders, _ =>
        {
            Directory.CreateDirectory(Path.Combine(_root, "Scans"));
            File.WriteAllText(Path.Combine(_root, "Scans", "back.png"), "back");
            return Task.FromResult<UnpackCollisionAnswer?>(UnpackCollisionAnswer.FolderNameInFront);
        });

        Assert.Equal(["back.png"], Names(Path.Combine(_root, "Scans")));
        Assert.Equal(["front.png"], Names(Path.Combine(folders[0], "Scans")));
        Assert.Equal(1, outcome.NotMoved);
        Assert.Equal([folders[0]], outcome.Remaining);
    }

    /// <summary>
    /// A link to a folder (a junction, a symbolic link) is removed as a link whatever the folder it points to
    /// holds. With an item left in that folder, the link stays: it is how the user finds that item.
    /// </summary>
    [Fact]
    public async Task AFolderThatIsALinkStaysWhileTheFolderItPointsToHoldsWhatWasLeft()
    {
        var target = Directory.CreateDirectory(Path.Combine(_elsewhere, "Live")).FullName;
        File.WriteAllText(Path.Combine(target, "cover.jpg"), "the live cover");
        File.WriteAllText(Path.Combine(target, "a.flac"), "a");
        File.WriteAllText(Path.Combine(_root, "cover.jpg"), "another cover");
        var link = Path.Combine(_root, "Live");
        Directory.CreateSymbolicLink(link, target);
        var workspace = await WorkspaceAsync(RealService());

        var outcome = await workspace.UnpackFoldersAsync([link], Answer(UnpackCollisionAnswer.LeaveInFolders));

        Assert.True(Directory.Exists(link), "the link is still there");
        Assert.Equal(["cover.jpg"], Names(link));
        Assert.Equal([link], outcome.Remaining);
        Assert.Equal("another cover", File.ReadAllText(Path.Combine(_root, "cover.jpg")));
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

    /// <summary>Folders from a search can lie in different places: that is said, and nothing moves.</summary>
    [Fact]
    public async Task FoldersInDifferentPlacesAreRefused()
    {
        var here = Folder("Album", "a.mp3");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "Other", "Album 2")).FullName;
        var service = RealService();
        var workspace = await WorkspaceAsync(service);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workspace.UnpackFoldersAsync([here, elsewhere], NotAsked));

        Assert.Equal(UnpackText.NotInOnePlace, refused.Message);
        Assert.Empty(service.Moves);
        Assert.True(File.Exists(Path.Combine(here, "a.mp3")));
        Assert.True(Directory.Exists(elsewhere));
        Assert.False(workspace.Undo.CanUndo);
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
            && a.Moved == b.Moved && a.LeftForNames == b.LeftForNames && a.NotMoved == b.NotMoved
            && a.Cancelled == b.Cancelled);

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

    private async Task<ExplorerWorkspace> WorkspaceAsync(Service service, UndoStack? undo = null)
    {
        var backend = new FakeExplorerBackend
        {
            Home = _root,
            ListDirectoryHandler = (path, _) => Task.FromResult(ListRealFolder(path)),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(service.Ipc), undo: undo);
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

    /// <summary>
    /// One item as the file service moves an exact pair (crates/simplefile-service/src/progress.rs). A free
    /// destination: the item is renamed there. A taken one: "create-only" refuses it
    /// (<c>create_only_refuses_a_folder_whose_destination_is_there</c>,
    /// <c>create_only_refuses_a_file_whose_destination_holds_the_same_bytes</c>); "error", the action of a
    /// retry, merges a folder into the folder there and finishes a file whose bytes are there by deleting its
    /// source (<c>retry_accepts_a_directory_and_copies_only_what_is_missing</c>,
    /// <c>retry_finishes_a_move_whose_destination_already_holds_the_file</c>). Null: refused.
    /// </summary>
    private static TransferResult? MoveLikeTheService(TransferItemRequest item)
    {
        var taken = File.Exists(item.Destination) || Directory.Exists(item.Destination);
        if (!File.Exists(item.Source) && !Directory.Exists(item.Source))
        {
            return null;
        }

        if (!taken)
        {
            Directory.Move(item.Source, item.Destination);
        }
        else if (item.Action == "create-only")
        {
            return null;
        }
        else if (Directory.Exists(item.Source) && Directory.Exists(item.Destination))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(item.Source).ToArray())
            {
                Directory.Move(entry, Path.Combine(item.Destination, Path.GetFileName(entry)));
            }

            Directory.Delete(item.Source);
        }
        else if (File.Exists(item.Source) && File.Exists(item.Destination)
            && File.ReadAllBytes(item.Source).SequenceEqual(File.ReadAllBytes(item.Destination)))
        {
            File.Delete(item.Source);
        }
        else
        {
            return null;
        }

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
            var committed = new List<TransferResult>();
            var failed = new List<TransferFailure>();
            foreach (var item in items)
            {
                if (service.BreakAfter is { } broken && committed.Count == broken)
                {
                    service.BreakAfter = null;
                    throw new IOException("the file service stopped");
                }

                if (service.StopAfter is { } stop && committed.Count == stop)
                {
                    service.StopAfter = null;
                    throw new TransferCanceledException(
                        "op", [.. committed], [.. items.Skip(committed.Count + failed.Count).Select(rest => rest.Source)], CancellationToken.None);
                }

                var reason = service.Refuse?.Invoke(item);
                var moved = reason is null ? MoveLikeTheService(item) : null;
                if (moved is null)
                {
                    failed.Add(new TransferFailure
                    {
                        Source = item.Source,
                        Destination = item.Destination,
                        Kind = reason is null ? "conflict" : "error",
                        Error = reason ?? "destination exists",
                    });
                }
                else
                {
                    committed.Add(moved);
                }
            }

            if (failed.Count > 0)
            {
                // As the file service fails a transfer in which some items could not be moved.
                throw new TransferOperationException(
                    $"{failed.Count} item(s) could not be moved",
                    new TransferBatchOutcome { Status = "failed", Committed = [.. committed], Failed = [.. failed] },
                    new IOException(failed[0].Error));
            }

            return Task.FromResult(committed.ToArray());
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

        /// <summary>Why an item is refused, or null: the move then goes as the file service's would.</summary>
        public Func<TransferItemRequest, string?>? Refuse { get; set; }

        /// <summary>The next move is stopped after this many items.</summary>
        public int? StopAfter { get; set; }

        /// <summary>The next move stops answering after this many items, with nothing said of what moved.</summary>
        public int? BreakAfter { get; set; }
    }
}
