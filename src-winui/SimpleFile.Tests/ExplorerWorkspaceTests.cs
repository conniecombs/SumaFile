using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class ExplorerWorkspaceTests
{
    /// <summary>UI audit C24: a path that differs from the current entry only in case added a second Back entry.</summary>
    [Fact]
    public void RecordHistory_TreatsAPathThatDiffersOnlyInCaseAsTheCurrentEntry()
    {
        var pane = new ExplorerPane(PaneId.Primary);
        pane.RecordHistory(@"C:\Users\test", HistoryMode.Push);
        pane.RecordHistory(@"c:\users\TEST\", HistoryMode.Push);

        Assert.Single(pane.History);
        Assert.False(pane.CanGoBack);

        pane.RecordHistory(@"C:\Users\test\Desktop", HistoryMode.Push);
        Assert.Equal(2, pane.History.Count);
        Assert.True(pane.CanGoBack);
    }

    [Fact]
    public async Task Initialize_NavigatesHomeAndRecordsHistory()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        Assert.Equal(@"C:\Users\test", workspace.HomePath);
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
        Assert.Equal(["Desktop", "notes.txt"], workspace.VisibleEntries.Select(entry => entry.Name));
        Assert.Equal([@"C:\Users\test"], workspace.History);
        Assert.False(workspace.CanGoBack);
        Assert.True(workspace.CanGoUp);
    }

    [Fact]
    public async Task Initialize_CanDeferSlowStartupListing()
    {
        var backend = FakeExplorerBackend.Typical();
        var listing = backend.Listings[backend.Home];
        var pending = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending[backend.Home] = pending.Task;
        var workspace = new ExplorerWorkspace(backend);

        await workspace.InitializeAsync(deferInitialNavigation: true);

        Assert.Equal(backend.Home, workspace.CurrentPath);
        Assert.True(workspace.ListingInProgress);
        Assert.Empty(workspace.VisibleEntries);
        Assert.Equal(0, backend.ListDirectoryCalls);

        var load = workspace.RunDeferredStartupNavigationAsync();
        Assert.Equal(1, backend.ListDirectoryCalls);

        pending.SetResult(listing);
        await load;
        await WaitUntilAsync(() => !workspace.ListingInProgress);

        Assert.Equal(["Desktop", "notes.txt"], workspace.VisibleEntries.Select(entry => entry.Name));
        Assert.Equal([backend.Home], workspace.History);
    }

    [Fact]
    public async Task Initialize_UsesStartupCachedHomeAndDrives()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.ListDrivesHandler = _ => throw new InvalidOperationException("Initialize should use cached startup drives.");
        var workspace = new ExplorerWorkspace(backend);

        await workspace.InitializeAsync();

        Assert.Equal(0, backend.GetHomeDirCalls);
        Assert.Equal(0, backend.ListDrivesCalls);
        Assert.Equal(0, backend.ListDrivesLightCalls);
        Assert.Equal(@"C:\Users\test", workspace.HomePath);
        Assert.Equal("Windows (C:)", Assert.Single(workspace.Drives).Name);
    }

    [Fact]
    public async Task Initialize_UsesLightDriveRefreshWhenNoStartupCacheExists()
    {
        var backend = new FakeExplorerBackend();
        backend.Listings[@"C:\Users\test"] = FakeExplorerBackend.Typical().Listings[@"C:\Users\test"];
        backend.ListDrivesHandler = _ => throw new InvalidOperationException("Initialize should not use the full drive refresh.");
        backend.ListDrivesLightHandler = _ => Task.FromResult<IReadOnlyList<DriveInfo>>(
        [
            new DriveInfo
            {
                Name = "Startup Light (Z:)",
                Path = @"Z:\",
                DriveType = "Network",
                DriveStatus = "unknown",
            },
        ]);
        var workspace = new ExplorerWorkspace(backend);

        await workspace.InitializeAsync();

        Assert.Equal(0, backend.GetHomeDirCalls);
        Assert.Equal(0, backend.ListDrivesCalls);
        Assert.Equal(1, backend.ListDrivesLightCalls);
        Assert.Equal("Startup Light (Z:)", Assert.Single(workspace.Drives).Name);
    }

    [Fact]
    public async Task CreateFileInCurrentPane_RefreshesAllVisiblePanesShowingAffectedFolder()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        ipc.CreateFileHandler = (path, name, _) =>
        {
            var createdPath = PathRules.JoinPath(path, name);
            var listing = backend.Listings[path];
            backend.Listings[path] = new DirectoryListing
            {
                Path = listing.Path,
                Parent = listing.Parent,
                Entries =
                [
                    .. listing.Entries,
                    new FileEntry { Name = name, Path = createdPath, Extension = "txt" },
                ],
            };

            return Task.FromResult(createdPath);
        };

        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        await workspace.ToggleDualPaneAsync();

        await workspace.CreateFileInCurrentPaneAsync("draft.txt");

        Assert.Contains(workspace.VisibleEntriesFor(PaneId.Primary), entry => entry.Name == "draft.txt");
        Assert.Contains(workspace.VisibleEntriesFor(PaneId.Secondary), entry => entry.Name == "draft.txt");
    }

    [Fact]
    public async Task TrashSelected_RefreshesAllVisiblePanesShowingAffectedFolder()
    {
        var backend = FakeExplorerBackend.Typical();
        var ipc = new ConfigurableIpc();
        ipc.MoveToTrashHandler = (paths, _) =>
        {
            var trashedPath = Assert.Single(paths);
            var parent = PathRules.GetParentPath(trashedPath)!;
            var listing = backend.Listings[parent];
            backend.Listings[parent] = new DirectoryListing
            {
                Path = listing.Path,
                Parent = listing.Parent,
                Entries =
                [
                    .. listing.Entries.Where(entry => !PathRules.PathsEqual(entry.Path, trashedPath)),
                ],
            };

            return Task.FromResult(new[] { @"recycle-bin:\notes.txt" });
        };

        var workspace = new ExplorerWorkspace(backend, new FileOperationService(ipc));
        await workspace.InitializeAsync();
        await workspace.ToggleDualPaneAsync();

        await workspace.TrashSelectedAsync([@"C:\Users\test\notes.txt"]);

        Assert.DoesNotContain(workspace.VisibleEntriesFor(PaneId.Primary), entry => entry.Name == "notes.txt");
        Assert.DoesNotContain(workspace.VisibleEntriesFor(PaneId.Secondary), entry => entry.Name == "notes.txt");
    }

    // An eventual-state wait, not a speed bound: the continuations it waits for run on the thread pool, which under
    // full-suite load on a CI runner can take seconds to grow (InvalidateDecorations_SlowSourceThatAnswersNothing
    // timed out at 2 s once on windows-2025). A passing test still finishes as soon as the state arrives.
    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!predicate())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public void RememberOperation_StoresStatusNewestFirstAndCapsHistory()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());

        for (var index = 0; index < 55; index++)
        {
            workspace.RememberOperation(
                "copy",
                $"Copy {index}",
                [$@"C:\src\{index}.txt"],
                @"C:\dest",
                move: false,
                status: index == 54 ? "failed" : "completed");
        }

        Assert.Equal(50, workspace.OperationLog.Count);
        Assert.Equal("Copy 54", workspace.OperationLog[0].Description);
        Assert.Equal("failed", workspace.OperationLog[0].Status);
        Assert.Equal(@"C:\dest", workspace.OperationLog[0].Destination);
        Assert.False(workspace.OperationLog[0].Move);
        Assert.DoesNotContain(workspace.OperationLog, entry => entry.Description == "Copy 0");
    }

    [Fact]
    public async Task Navigate_PushesHistoryAndBackRestores()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");

        Assert.Equal(@"C:\Users\test\Desktop", workspace.CurrentPath);
        Assert.True(workspace.CanGoBack);
        await workspace.GoBackAsync();
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
        Assert.True(workspace.CanGoForward);
        await workspace.GoForwardAsync();
        Assert.Equal(@"C:\Users\test\Desktop", workspace.CurrentPath);
    }

    [Fact]
    public async Task GoUp_UsesParentAndDoesNothingAtRoot()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");
        await workspace.GoUpAsync();
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);

        await workspace.NavigateToAsync(@"C:\");
        await workspace.GoUpAsync();
        Assert.Equal(@"C:\", workspace.CurrentPath);
        Assert.False(workspace.CanGoUp);
    }

    [Fact]
    public async Task OpenFolder_Navigates_OpenFile_ReportsMissingFileService()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        var folder = workspace.VisibleEntries.First(entry => entry.IsDir);
        await workspace.OpenEntryAsync(folder);
        Assert.Equal(@"C:\Users\test\Desktop", workspace.CurrentPath);

        await workspace.NavigateToAsync(@"C:\Users\test");
        var file = workspace.VisibleEntries.First(entry => !entry.IsDir);
        await workspace.OpenEntryAsync(file);
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
        Assert.True(workspace.FileOpenUnsupported);
        Assert.Contains("No file operation service", workspace.StatusMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pack.zip", "zip")]
    public async Task OpenArchiveFile_NavigatesIntoArchive(string archiveName, string extension)
    {
        var backend = FakeExplorerBackend.Typical();
        var archivePath = $@"C:\Users\test\{archiveName}";
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = archiveName,
            Path = archivePath,
            Extension = extension,
            Size = 100,
        });
        backend.Listings[archivePath] = new DirectoryListing
        {
            Path = archivePath,
            Parent = @"C:\Users\test",
            Entries =
            [
                new FileEntry { Name = "inside.txt", Path = archivePath + @"\inside.txt", Size = 5 },
            ],
        };
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        var archive = workspace.VisibleEntries.First(entry => entry.Name == archiveName);
        await workspace.OpenEntryAsync(archive);

        Assert.Equal(archivePath, workspace.CurrentPath);
        Assert.Equal("inside.txt", workspace.VisibleEntries.Single().Name);
        Assert.False(workspace.FileOpenUnsupported);
    }

    [Fact]
    public async Task OpenPath_UnknownDirectoryType_ProbesEntryInfoAndNavigates()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.EntryInfo[@"C:\Users\test\Desktop"] = new FileEntry
        {
            Name = "Desktop",
            Path = @"C:\Users\test\Desktop",
            IsDir = true,
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.OpenPathAsync(@"C:\Users\test\Desktop", isDirectory: null);

        Assert.Empty(settingsIpc.OpenedFiles);
        Assert.Equal(@"C:\Users\test\Desktop", workspace.CurrentPath);
        Assert.Equal("shot.png", workspace.VisibleEntries.Single().Name);
    }

    [Fact]
    public async Task OpenPath_UnknownFileType_ProbesEntryInfoAndOpensFile()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.EntryInfo[@"C:\Users\test\notes.txt"] = new FileEntry
        {
            Name = "notes.txt",
            Path = @"C:\Users\test\notes.txt",
            Extension = "txt",
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.OpenPathAsync(@"C:\Users\test\notes.txt", isDirectory: null);

        Assert.Equal([@"C:\Users\test\notes.txt"], settingsIpc.OpenedFiles);
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
        Assert.Equal(@"C:\Users\test\notes.txt", workspace.SelectedPath);
        Assert.Equal("Opened notes.txt", workspace.StatusMessage);
        Assert.Null(workspace.ErrorMessage);
    }

    [Fact]
    public async Task OpenPath_FilePreservesAndPersistsPaneViewOptions()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();
        workspace.SetFileListView(PaneId.Primary, "tiles");
        workspace.SetFileListIconSize(PaneId.Primary, 224);

        await workspace.OpenPathAsync(@"C:\Users\test\notes.txt", isDirectory: false, PaneId.Primary);
        await workspace.SaveWorkspaceLayoutAsync();

        Assert.Equal([@"C:\Users\test\notes.txt"], settingsIpc.OpenedFiles);
        Assert.Equal("tiles", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(256, workspace.IconSizeFor(PaneId.Primary));
        Assert.Contains("\"view\":\"tiles\"", settingsIpc.Settings[WorkspaceLayout.SettingsKey]);
        Assert.Contains("\"iconSize\":256", settingsIpc.Settings[WorkspaceLayout.SettingsKey]);
    }

    [Fact]
    public async Task CreateFolder_CancellationAfterMutationSkipsRefresh()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        using var cts = new CancellationTokenSource();
        var createTokenWasUsable = false;
        settingsIpc.CreateDirectoryHandler = (path, name, ct) =>
        {
            Assert.Equal(@"C:\Users\test", path);
            Assert.Equal("New Folder", name);
            createTokenWasUsable = !ct.IsCancellationRequested;
            cts.Cancel();
            return Task.FromResult(@"C:\Users\test\New Folder");
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();
        var listCallsAfterInitialize = backend.ListDirectoryCalls;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => workspace.CreateFolderInCurrentPaneAsync("New Folder", cts.Token));

        Assert.True(createTokenWasUsable);
        Assert.Equal(listCallsAfterInitialize, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task CreateFolder_PushesUndoEntryAfterSuccess()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc
        {
            CreateDirectoryHandler = (path, name, ct) => Task.FromResult($@"{path}\{name}"),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.CreateFolderInCurrentPaneAsync("New Folder");

        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal("Create folder", workspace.Undo.NextUndoDescription);
    }

    [Fact]
    public async Task CreateFile_PushesUndoEntryAfterSuccess()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc
        {
            CreateFileHandler = (path, name, ct) => Task.FromResult($@"{path}\{name}"),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.CreateFileInCurrentPaneAsync("notes-2.txt");

        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal("Create file", workspace.Undo.NextUndoDescription);
    }

    [Fact]
    public async Task CreateNewItem_UsesUniqueTemplateNameAndSelectsCreatedEntry()
    {
        var backend = FakeExplorerBackend.Typical();
        var root = backend.Listings[@"C:\Users\test"];
        root.Entries.Add(new FileEntry
        {
            Name = "New Text Document.txt",
            Path = @"C:\Users\test\New Text Document.txt",
            Extension = "txt",
        });
        var settingsIpc = new ConfigurableIpc
        {
            CreateFileHandler = (path, name, ct) =>
            {
                var created = $@"{path}\{name}";
                backend.Listings[path].Entries.Add(new FileEntry
                {
                    Name = name,
                    Path = created,
                    Extension = Path.GetExtension(name).TrimStart('.'),
                });
                return Task.FromResult(created);
            },
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        var result = await workspace.CreateNewItemInCurrentPaneAsync(NewItemTemplate.TextFile);

        Assert.Equal(@"C:\Users\test\New Text Document (2).txt", result);
        Assert.Equal(result, workspace.SelectedPath);
        Assert.Contains(workspace.VisibleEntries, entry => entry.Path == result);
        Assert.Equal("Created New Text Document (2).txt", workspace.StatusMessage);
    }

    [Fact]
    public async Task CreateShortcut_SelectsCreatedEntryAndPushesShortcutUndo()
    {
        var backend = FakeExplorerBackend.Typical();
        var targetPath = @"C:\Users\test\notes.txt";
        string? receivedArguments = null;
        string? receivedWorkingDirectory = null;
        string? receivedIconPath = null;
        var settingsIpc = new ConfigurableIpc
        {
            CreateShortcutHandler = (path, name, target, arguments, workingDirectory, iconPath, ct) =>
            {
                Assert.Equal(@"C:\Users\test", path);
                Assert.Equal("Notes", name);
                Assert.Equal(targetPath, target);
                receivedArguments = arguments;
                receivedWorkingDirectory = workingDirectory;
                receivedIconPath = iconPath;
                var created = $@"{path}\{name}.lnk";
                backend.Listings[path].Entries.Add(new FileEntry
                {
                    Name = $"{name}.lnk",
                    Path = created,
                    Extension = "lnk",
                });
                return Task.FromResult(created);
            },
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        var result = await workspace.CreateShortcutInCurrentPaneAsync(
            "Notes",
            targetPath,
            "--safe",
            @"C:\Users\test",
            @"C:\Users\test\notes.ico");

        Assert.Equal(@"C:\Users\test\Notes.lnk", result);
        Assert.Equal(result, workspace.SelectedPath);
        Assert.Equal("Created Notes.lnk", workspace.StatusMessage);
        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal("Create shortcut", workspace.Undo.NextUndoDescription);
        Assert.Equal("--safe", receivedArguments);
        Assert.Equal(@"C:\Users\test", receivedWorkingDirectory);
        Assert.Equal(@"C:\Users\test\notes.ico", receivedIconPath);
    }

    [Fact]
    public async Task RenameSelected_PushesUndoEntryAfterSuccess()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc
        {
            RenameEntryHandler = (path, name, ct) => Task.FromResult($@"C:\Users\test\{name}"),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.RenameSelectedAsync(@"C:\Users\test\notes.txt", "renamed.txt");

        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal("Rename 1 item", workspace.Undo.NextUndoDescription);
    }

    [Fact]
    public async Task RenameSelected_SelectsRenamedEntryAfterRefresh()
    {
        var backend = FakeExplorerBackend.Typical();
        var original = @"C:\Users\test\notes.txt";
        var settingsIpc = new ConfigurableIpc
        {
            RenameEntryHandler = (path, name, ct) =>
            {
                var renamed = $@"C:\Users\test\{name}";
                var listing = backend.Listings[@"C:\Users\test"];
                var entry = listing.Entries.Single(item => item.Path == path);
                listing.Entries.Remove(entry);
                listing.Entries.Add(new FileEntry
                {
                    Name = name,
                    Path = renamed,
                    Extension = Path.GetExtension(name).TrimStart('.'),
                    Size = entry.Size,
                });
                return Task.FromResult(renamed);
            },
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        var result = await workspace.RenameSelectedAsync(original, "renamed.txt");

        Assert.Equal(@"C:\Users\test\renamed.txt", result);
        Assert.Equal(result, workspace.SelectedPath);
        Assert.Contains(workspace.VisibleEntries, entry => entry.Path == result);
        Assert.Equal("Renamed to renamed.txt", workspace.StatusMessage);
    }

    [Fact]
    public async Task TrashSelected_PushesUndoEntryWhenRecyclePathIsReturned()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc
        {
            MoveToTrashHandler = (paths, ct) => Task.FromResult(new[] { @"C:\$Recycle.Bin\S-1-5-21-1\$R123" }),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();

        await workspace.TrashSelectedAsync([@"C:\Users\test\notes.txt"]);

        Assert.True(workspace.Undo.CanUndo);
        Assert.Equal("Move to Recycle Bin 1 item", workspace.Undo.NextUndoDescription);
    }

    [Fact]
    public async Task PackIntoFolder_CancellationAfterCreateSkipsMoveAndRefresh()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        using var cts = new CancellationTokenSource();
        settingsIpc.CreateDirectoryHandler = (_, _, _) =>
        {
            cts.Cancel();
            return Task.FromResult(@"C:\Users\test\Packed");
        };
        settingsIpc.MoveWithProgressHandler = (_, _, _, _, _) =>
            throw new InvalidOperationException("move should not run after cancellation");
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        await workspace.InitializeAsync();
        var listCallsAfterInitialize = backend.ListDirectoryCalls;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => workspace.PackIntoFolderAsync([@"C:\Users\test\notes.txt"], "Packed", cts.Token));

        Assert.Equal(0, settingsIpc.MoveWithProgressCalls);
        Assert.Equal(listCallsAfterInitialize, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task Initialize_CancellationFromSmartFolderLoadPropagates()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc
        {
            LoadSmartFoldersHandler = ct => Task.FromCanceled<SmartFolder[]>(ct),
        };
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(settingsIpc));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.InitializeAsync(cts.Token));
    }

    [Fact]
    public async Task RefreshDrives_CancellationAfterListSkipsDriveMutation()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        var originalDrive = workspace.Drives.Single();

        using var cts = new CancellationTokenSource();
        backend.ListDrivesHandler = _ =>
        {
            cts.Cancel();
            return Task.FromResult<IReadOnlyList<DriveInfo>>(
            [
                new DriveInfo
                {
                    Name = "Stale replacement",
                    Path = @"Z:\",
                    DriveType = "Network",
                    DriveStatus = "available",
                },
            ]);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => workspace.RefreshDrivesAsync(cancellationToken: cts.Token));

        Assert.Same(originalDrive, workspace.Drives.Single());
    }

    [Fact]
    public async Task RefreshDrive_UpdatesOnlyRequestedDrive()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Add(new DriveInfo
        {
            Name = "Network Drive (X:)",
            Path = @"X:\",
            DriveType = "Network",
            DriveStatus = "unknown",
            StatusDetail = "Network drive details will refresh on demand.",
        });
        backend.ListDriveHandler = (path, _) => Task.FromResult<IReadOnlyList<DriveInfo>>(
        [
            new DriveInfo
            {
                Name = "Team Share (X:)",
                Path = path,
                DriveType = "Network",
                DriveStatus = "available",
                StatusDetail = "Connected to \\\\server\\team",
                RemotePath = @"\\server\team",
                TotalSpace = 1000,
                FreeSpace = 750,
            },
        ]);
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        var cDrive = workspace.Drives.Single(drive => drive.Path == @"C:\");

        await workspace.RefreshDriveAsync(@"X:\", quiet: true);

        Assert.Equal(0, backend.ListDrivesCalls);
        Assert.Equal(1, backend.ListDriveCalls);
        Assert.Same(cDrive, workspace.Drives.Single(drive => drive.Path == @"C:\"));
        var refreshed = workspace.Drives.Single(drive => drive.Path == @"X:\");
        Assert.Equal("available", refreshed.DriveStatus);
        Assert.Equal(750UL, refreshed.FreeSpace);
        Assert.Equal(@"\\server\team", refreshed.RemotePath);
    }

    [Fact]
    public async Task NavigateNetworkFailure_CanceledBeforeRecoverySkipsDriveRefreshAndError()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Add(new DriveInfo
        {
            Name = "Team Share",
            Path = @"Z:\",
            DriveType = "Network",
            DriveStatus = "offline",
            StatusDetail = "Network path unavailable",
        });
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        using var cts = new CancellationTokenSource();
        var driveCallsAfterInitialize = backend.ListDrivesCalls;
        backend.ListDirectoryHandler = (path, _) =>
        {
            if (string.Equals(path, @"Z:\Projects", StringComparison.OrdinalIgnoreCase))
            {
                cts.Cancel();
                throw new IpcException(Protocol.ErrApplication, "Path is not available");
            }

            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => workspace.NavigateToAsync(@"Z:\Projects", cancellationToken: cts.Token));

        Assert.Equal(driveCallsAfterInitialize, backend.ListDrivesCalls);
        Assert.Null(workspace.ErrorMessage);
    }

    [Fact]
    public async Task NavigateSpecial_HomeAndDesktop()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        await workspace.NavigateSpecialAsync("navigateDesktop");
        Assert.Equal(@"C:\Users\test\Desktop", workspace.CurrentPath);
        await workspace.NavigateSpecialAsync("navigateHome");
        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
    }

    [Fact]
    public async Task ListDirectoryChunks_PaintBeforeFinalResult()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.EmitChunks = true;
        var workspace = new ExplorerWorkspace(backend);
        var paints = 0;
        workspace.Changed += (_, _) =>
        {
            if (workspace.VisibleEntries.Count > 0)
            {
                paints += 1;
            }
        };

        await workspace.NavigateToAsync(@"C:\Users\test");
        Assert.True(paints >= 1);
        Assert.Equal(2, workspace.VisibleEntries.Count);
        Assert.Equal("light", backend.LastListDirectoryOptions?.Mode);
        Assert.False(backend.LastListDirectoryOptions?.FinalEntries ?? true);
    }

    [Fact]
    public async Task ListDirectoryChunks_CoalescesIntermediateRepaintRequests()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.EmitChunks = true;
        backend.ChunkSize = 1;
        backend.Listings[@"C:\Many"] = new DirectoryListing
        {
            Path = @"C:\Many",
            Parent = @"C:\",
            Entries = Enumerable.Range(1, 8)
                .Select(index => new FileEntry
                {
                    Name = $"file-{index}.txt",
                    Path = $@"C:\Many\file-{index}.txt",
                    Extension = "txt",
                    Size = (ulong)index,
                })
                .ToList(),
        };
        var workspace = new ExplorerWorkspace(backend);
        var listingRepaints = 0;
        workspace.Changed += (_, _) =>
        {
            if (workspace.Primary.ListingInProgress && workspace.Primary.Entries.Count > 0)
            {
                listingRepaints += 1;
            }
        };

        await workspace.NavigateToAsync(@"C:\Many");

        Assert.Equal(2, listingRepaints);
        Assert.Equal(8, workspace.VisibleEntries.Count);
    }

    [Fact]
    public async Task NavigateRemoteLikeFixedDrive_UsesLightChunkOnlyListing()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Add(new DriveInfo
        {
            Name = "Mounted Mirror (S:)",
            Path = @"S:\",
            DriveType = "Fixed",
            FileSystem = "AirLiveDrive-7",
            DriveStatus = "available",
        });
        backend.Listings[@"S:\Movies"] = new DirectoryListing
        {
            Path = @"S:\Movies",
            Entries =
            [
                new FileEntry { Name = "Clip.mkv", Path = @"S:\Movies\Clip.mkv", Extension = "mkv" },
            ],
        };
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        await workspace.NavigateToAsync(@"S:\Movies");

        Assert.True(workspace.PathIsNetwork);
        Assert.Equal("light", backend.LastListDirectoryOptions?.Mode);
        Assert.False(backend.LastListDirectoryOptions?.FinalEntries ?? true);
    }

    [Fact]
    public async Task ResultTooLarge_KeepsStreamedChunks()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.ThrowTooLargeAfterChunks = true;
        var workspace = new ExplorerWorkspace(backend);
        await workspace.NavigateToAsync(@"C:\Users\test");
        Assert.NotEmpty(workspace.VisibleEntries);
        Assert.Contains(@"C:\Users\test", workspace.History);
        Assert.Contains("RESULT_TOO_LARGE", workspace.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaleNavigation_IsIgnored()
    {
        var backend = FakeExplorerBackend.Typical();
        var first = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending["slow"] = first.Task;
        var workspace = new ExplorerWorkspace(backend);

        var slow = workspace.NavigateToAsync("slow");
        await workspace.NavigateToAsync(@"C:\Users\test");
        first.SetResult(new DirectoryListing
        {
            Path = "slow",
            Entries = [new FileEntry { Name = "stale", Path = @"slow\stale" }],
        });
        await slow;

        Assert.Equal(@"C:\Users\test", workspace.CurrentPath);
        Assert.DoesNotContain(workspace.VisibleEntries, entry => entry.Name == "stale");
    }

    [Fact]
    public async Task OfflineNetworkDrive_SetsPendingReconnect()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Add(new DriveInfo
        {
            Name = "Share (Z:)",
            Path = @"Z:\",
            DriveType = "Network",
            DriveStatus = "offline",
            StatusDetail = "The network path was not found",
        });
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        await workspace.OpenPathAsync(@"Z:\", isDirectory: true);
        Assert.NotNull(workspace.PendingReconnect);
        Assert.Equal(@"Z:\", workspace.PendingReconnect!.Path);
        Assert.NotEqual(@"Z:\", workspace.CurrentPath);
    }

    [Fact]
    public async Task RefreshDrives_UsesFallbackWhenEmpty()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Drives.Clear();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        Assert.Single(workspace.Drives);
        Assert.Equal(@"C:\", workspace.Drives[0].Path);
    }

    [Fact]
    public async Task Initialize_RestoresSavedWorkspaceLayoutFromIpcSettings()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.Settings["startLocation"] = "last";
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        await first.OpenNewTabAsync(PaneId.Primary, @"C:\Users\test\Desktop");
        await first.ToggleDualPaneAsync();
        await first.NavigatePaneAsync(PaneId.Secondary, @"C:\", HistoryMode.ReplaceCurrent);
        first.SetFileListView(PaneId.Primary, "content");
        first.SetFileListIconSize(PaneId.Primary, 48);
        first.SetSort(PaneId.Primary, "size");
        first.SetFileListView(PaneId.Secondary, "tiles");
        first.SetFileListIconSize(PaneId.Secondary, 96);
        first.SetSort(PaneId.Secondary, "date");
        first.SetSort(PaneId.Secondary, "date");
        await first.SaveWorkspaceLayoutAsync();

        var second = new ExplorerWorkspace(backend, fileOps);
        await second.InitializeAsync();

        Assert.True(second.DualPaneEnabled);
        Assert.Equal(@"C:\Users\test\Desktop", second.Primary.Path);
        Assert.Equal(@"C:\", second.Secondary.Path);
        Assert.Equal("content", second.ViewFor(PaneId.Primary));
        Assert.Equal(48, second.IconSizeFor(PaneId.Primary));
        Assert.Equal("size", second.SortByFor(PaneId.Primary));
        Assert.True(second.SortAscendingFor(PaneId.Primary));
        Assert.Equal("tiles", second.ViewFor(PaneId.Secondary));
        Assert.Equal(96, second.IconSizeFor(PaneId.Secondary));
        Assert.Equal("date", second.SortByFor(PaneId.Secondary));
        Assert.False(second.SortAscendingFor(PaneId.Secondary));
        Assert.Equal(PaneId.Secondary, second.ActivePane);
        Assert.Equal("date", second.SortBy);
        Assert.True(second.Primary.Tabs.Count >= 1);
        var activePrimaryTab = second.Primary.Tabs.First(tab => tab.Id == second.Primary.ActiveTabId);
        Assert.Equal(second.Primary.Path, activePrimaryTab.Path);
    }

    [Fact]
    public async Task Initialize_DeferStartupRestoresLayoutWithoutListingUntilDeferredNavigationRuns()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.Settings["startLocation"] = "last";
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        await first.OpenNewTabAsync(PaneId.Primary, @"C:\Users\test\Desktop");
        await first.ToggleDualPaneAsync();
        await first.NavigatePaneAsync(PaneId.Secondary, @"C:\", HistoryMode.ReplaceCurrent);
        first.SetFileListView(PaneId.Primary, "content");
        first.SetFileListIconSize(PaneId.Primary, 48);
        first.SetFileListView(PaneId.Secondary, "tiles");
        first.SetFileListIconSize(PaneId.Secondary, 96);
        await first.SaveWorkspaceLayoutAsync();

        var second = new ExplorerWorkspace(backend, fileOps);
        var callsBeforeDeferredInit = backend.ListDirectoryCalls;

        await second.InitializeAsync(deferInitialNavigation: true);

        Assert.Equal(callsBeforeDeferredInit, backend.ListDirectoryCalls);
        Assert.True(second.DualPaneEnabled);
        Assert.Equal(@"C:\Users\test\Desktop", second.Primary.Path);
        Assert.Equal(@"C:\", second.Secondary.Path);
        Assert.True(second.Primary.ListingInProgress);
        Assert.True(second.Secondary.ListingInProgress);
        Assert.Empty(second.Primary.Entries);
        Assert.Empty(second.Secondary.Entries);
        Assert.Equal("content", second.ViewFor(PaneId.Primary));
        Assert.Equal(48, second.IconSizeFor(PaneId.Primary));
        Assert.Equal("tiles", second.ViewFor(PaneId.Secondary));
        Assert.Equal(96, second.IconSizeFor(PaneId.Secondary));

        await second.RunDeferredStartupNavigationAsync();

        Assert.Equal(callsBeforeDeferredInit + 2, backend.ListDirectoryCalls);
        Assert.False(second.Primary.ListingInProgress);
        Assert.False(second.Secondary.ListingInProgress);
        Assert.Equal(["shot.png"], second.VisibleEntriesFor(PaneId.Primary).Select(entry => entry.Name));
        Assert.Equal(["Users"], second.VisibleEntriesFor(PaneId.Secondary).Select(entry => entry.Name));
    }

    [Fact]
    public async Task WorkspaceProfiles_SaveApplyDuplicateExportResetAndDelete()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var fileOps = new FileOperationService(settingsIpc);
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        var builtIns = await workspace.ListWorkspaceProfilesAsync();
        Assert.Equal(
            ["Standard", "Developer", "Photos", "Transfer", "Minimal"],
            builtIns.Take(5).Select(profile => profile.Name));
        Assert.All(builtIns.Take(5), profile => Assert.True(profile.IsBuiltIn));

        await workspace.ApplyWorkspaceProfileAsync(WorkspaceProfileTemplates.DeveloperId);

        Assert.Equal(WorkspaceProfileTemplates.DeveloperId, workspace.ActiveProfileId);
        Assert.False(workspace.DualPaneEnabled);
        Assert.Equal("details", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(16, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("developer", workspace.Settings.ColumnPreset);
        Assert.Contains("git", workspace.Columns.VisibleIds);
        Assert.Equal(
            WorkspaceProfileTemplates.DeveloperId,
            WorkspaceProfilesDocument.FromJson(settingsIpc.Settings[WorkspaceProfilesDocument.SettingsKey]).ActiveProfileId);

        await workspace.OpenNewTabAsync(PaneId.Primary, @"C:\Users\test\Desktop");
        await workspace.ToggleDualPaneAsync();
        await workspace.NavigatePaneAsync(PaneId.Secondary, @"C:\", HistoryMode.ReplaceCurrent);
        workspace.SetFileListView(PaneId.Primary, "content");
        workspace.SetFileListIconSize(PaneId.Primary, 48);
        workspace.SetFileListView(PaneId.Secondary, "tiles");
        workspace.SetFileListIconSize(PaneId.Secondary, 96);
        workspace.SetSort(PaneId.Secondary, "date");
        workspace.SetSort(PaneId.Secondary, "date");

        var settings = workspace.Settings;
        settings.KeepFoldersOnTop = false;
        settings.ProgressQueueVisible = true;
        settings.PreviewVisible = false;
        settings.PreviewWidth = 420;
        settings.SidebarVisible = false;
        settings.SidebarWidth = 344;
        settings.DualPanePrimaryPercent = 35;
        settings.DualPanePrimaryWidth = 410;
        settings.QuickAccessCollapsed = true;
        settings.MyPcCollapsed = true;
        settings.ColumnPreset = "developer";
        workspace.ApplyUiSettings(settings, applyViewDefaultsToPanes: false);
        workspace.Columns.RestoreVisibleIds(["name", "path", "git"]);
        workspace.Columns.Resize("path", 360);

        var saved = await workspace.SaveWorkspaceProfileAsync("  Code    review  ");
        var document = WorkspaceProfilesDocument.FromJson(settingsIpc.Settings[WorkspaceProfilesDocument.SettingsKey]);
        var stored = Assert.Single(document.Profiles);

        Assert.Equal("Code review", saved.Name);
        Assert.Equal(saved.Id, workspace.ActiveProfileId);
        Assert.Equal(saved.Id, document.ActiveProfileId);
        Assert.Equal(["name", "path", "git"], stored.Chrome!.VisibleColumnIds);
        Assert.False(stored.Chrome.KeepFoldersOnTop);
        Assert.True(stored.Chrome.ProgressQueueVisible);

        await workspace.ApplyWorkspaceProfileAsync(WorkspaceProfileTemplates.MinimalId);
        await workspace.ApplyWorkspaceProfileAsync(saved.Id);

        Assert.True(workspace.DualPaneEnabled);
        Assert.Equal(@"C:\Users\test\Desktop", workspace.Primary.Path);
        Assert.Equal(@"C:\", workspace.Secondary.Path);
        Assert.Equal("content", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(48, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("tiles", workspace.ViewFor(PaneId.Secondary));
        Assert.Equal(96, workspace.IconSizeFor(PaneId.Secondary));
        Assert.Equal("date", workspace.SortByFor(PaneId.Secondary));
        Assert.False(workspace.SortAscendingFor(PaneId.Secondary));
        Assert.False(workspace.Settings.KeepFoldersOnTop);
        Assert.True(workspace.Settings.ProgressQueueVisible);
        Assert.False(workspace.Settings.PreviewVisible);
        Assert.Equal(420, workspace.Settings.PreviewWidth);
        Assert.False(workspace.Settings.SidebarVisible);
        Assert.Equal(344, workspace.Settings.SidebarWidth);
        Assert.Equal(35, workspace.Settings.DualPanePrimaryPercent);
        Assert.Equal(410, workspace.Settings.DualPanePrimaryWidth);
        Assert.Equal("developer", workspace.Settings.ColumnPreset);
        Assert.Equal(["name", "path", "git"], workspace.Columns.SnapshotVisibleIds());
        Assert.Equal(360, workspace.Columns.WidthOf("path"));
        Assert.False(settingsIpc.Settings.ContainsKey("enableGitIntegration"));
        Assert.Equal("true", settingsIpc.Settings["progressQueue.visible"]);

        var duplicate = await workspace.DuplicateWorkspaceProfileAsync(WorkspaceProfileTemplates.PhotosId, "Vacation photos");
        Assert.False(duplicate.IsBuiltIn);
        Assert.Equal(WorkspaceProfileTemplates.PhotosId, duplicate.SourceProfileId);
        Assert.Equal(duplicate.Id, workspace.ActiveProfileId);

        var renamed = await workspace.RenameWorkspaceProfileAsync(duplicate.Id, "Vacation review");
        Assert.Equal("Vacation review", renamed.Name);
        var exported = await workspace.ExportWorkspaceProfileAsync(renamed.Id);
        Assert.Contains("sumafile.workspace-profile", exported);
        Assert.Contains("Vacation review", exported);

        await workspace.OverwriteWorkspaceProfileAsync(renamed.Id);
        var reset = await workspace.ResetWorkspaceProfileAsync(renamed.Id);
        Assert.Equal("photo", reset.Chrome!.ColumnPreset);

        await workspace.ApplyWorkspaceProfileAsync(renamed.Id);
        Assert.Equal("tiles", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(256, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("photo", workspace.Settings.ColumnPreset);
        Assert.Contains("date", workspace.Columns.VisibleIds);

        await workspace.DeleteWorkspaceProfileAsync(renamed.Id);

        Assert.Equal("", workspace.ActiveProfileId);
        Assert.DoesNotContain(
            await workspace.ListWorkspaceProfilesAsync(),
            profile => string.Equals(profile.Id, renamed.Id, StringComparison.OrdinalIgnoreCase));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => workspace.DeleteWorkspaceProfileAsync(WorkspaceProfileTemplates.StandardId));
    }

    [Fact]
    public async Task WorkspaceProfiles_MigrateLegacySavedLayouts()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var fileOps = new FileOperationService(settingsIpc);
        var legacy = new SavedWorkspaceLayoutsDocument
        {
            Layouts =
            [
                new SavedWorkspaceLayout
                {
                    Id = "legacy-id",
                    Name = "  Legacy    layout  ",
                    CreatedAt = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00"),
                    UpdatedAt = DateTimeOffset.Parse("2026-01-02T00:00:00+00:00"),
                    Layout = new WorkspaceLayout
                    {
                        DualPaneEnabled = true,
                        Primary = new WorkspacePaneLayout
                        {
                            Path = @"C:\Users\test\Desktop",
                            View = "tiles",
                            IconSize = 96,
                        },
                        Secondary = new WorkspacePaneLayout
                        {
                            Path = @"C:\",
                            View = "details",
                            IconSize = 32,
                        },
                    },
                    Chrome = new WorkspaceChromeLayout
                    {
                        PreviewVisible = false,
                        SidebarVisible = false,
                        ColumnPreset = "developer",
                        VisibleColumnIds = ["name", "git"],
                    },
                },
            ],
        };
        settingsIpc.Settings[SavedWorkspaceLayoutsDocument.SettingsKey] = legacy.ToJson();
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        var profiles = await workspace.ListWorkspaceProfilesAsync();
        var migrated = Assert.Single(profiles, profile => !profile.IsBuiltIn);

        Assert.True(settingsIpc.Settings.ContainsKey(WorkspaceProfilesDocument.SettingsKey));
        Assert.Equal("legacy-id", migrated.Id);
        Assert.Equal("Legacy layout", migrated.Name);
        Assert.Equal(@"C:\Users\test\Desktop", migrated.Layout.Primary.Path);
        Assert.False(migrated.Chrome!.PreviewVisible);
        Assert.Equal(["name", "git"], migrated.Chrome.VisibleColumnIds);

        await workspace.ApplyWorkspaceProfileAsync(migrated.Id);

        Assert.True(workspace.DualPaneEnabled);
        Assert.Equal(@"C:\Users\test\Desktop", workspace.Primary.Path);
        Assert.Equal(@"C:\", workspace.Secondary.Path);
        Assert.Equal("tiles", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(96, workspace.IconSizeFor(PaneId.Primary));
        Assert.False(workspace.Settings.PreviewVisible);
        Assert.False(workspace.Settings.SidebarVisible);
        Assert.Equal("developer", workspace.Settings.ColumnPreset);
        Assert.Equal(["name", "git"], workspace.Columns.SnapshotVisibleIds());
    }

    [Fact]
    public async Task Initialize_HomeStartLocationIgnoresSavedWorkspaceLayout()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.Settings["startLocation"] = "last";
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        await first.OpenNewTabAsync(PaneId.Primary, @"C:\Users\test\Desktop");
        await first.ToggleDualPaneAsync();
        await first.NavigatePaneAsync(PaneId.Secondary, @"C:\", HistoryMode.ReplaceCurrent);
        await first.SaveWorkspaceLayoutAsync();

        settingsIpc.Settings["startLocation"] = "home";
        var second = new ExplorerWorkspace(backend, fileOps);
        await second.InitializeAsync();

        Assert.False(second.DualPaneEnabled);
        Assert.Equal(@"C:\Users\test", second.Primary.Path);
        Assert.Equal([@"C:\Users\test"], second.Primary.History);
    }

    [Fact]
    public async Task Initialize_CustomStartLocationIgnoresSavedWorkspaceLayout()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.Settings["startLocation"] = "last";
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        await first.OpenNewTabAsync(PaneId.Primary, @"C:\Users\test\Desktop");
        await first.SaveWorkspaceLayoutAsync();

        settingsIpc.Settings["startLocation"] = "custom";
        settingsIpc.Settings["customPath"] = @"C:\";
        var second = new ExplorerWorkspace(backend, fileOps);
        await second.InitializeAsync();

        Assert.False(second.DualPaneEnabled);
        Assert.Equal(@"C:\", second.Primary.Path);
        Assert.Equal([@"C:\"], second.Primary.History);
    }

    [Fact]
    public async Task UiSettings_RestoresColumnPresetAndWidths()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        var settings = UiSettings.CreateDefault();
        settings.ColumnPreset = "developer";
        settings.SecondaryColumnPreset = "photo";
        settings.DefaultView = "tiles";
        settings.DefaultIconSize = 96;
        settings.ShowQuickAccess = false;
        settings.ShowFolderTree = true;
        settings.ShowBookmarks = false;
        settings.ShowRecentLocations = false;
        settings.ShowSmartFolders = false;
        settings.ShowTags = false;
        settings.SidebarVisible = false;
        settings.SidebarWidth = 344;
        settings.PreviewWidth = 420;
        settings.DualPanePrimaryPercent = 35;
        settings.DualPanePrimaryWidth = 410;
        settings.QuickAccessCollapsed = true;
        settings.MyPcCollapsed = true;
        settings.TagsCollapsed = true;
        first.ApplyUiSettings(settings);
        first.PrimaryColumns.Resize("path", 360);
        first.SecondaryColumns.Resize("name", 275);
        await first.SaveUiSettingsAsync();

        var second = new ExplorerWorkspace(backend, fileOps);
        await second.InitializeAsync();

        Assert.Equal("developer", second.Settings.ColumnPreset);
        Assert.Equal("photo", second.Settings.SecondaryColumnPreset);
        Assert.Equal("tiles", second.Settings.DefaultView);
        Assert.Equal(96, second.Settings.DefaultIconSize);
        Assert.Equal("tiles", second.ViewFor(PaneId.Primary));
        Assert.Equal(96, second.IconSizeFor(PaneId.Primary));
        Assert.Equal(["name", "size", "date", "extension", "git", "symlink", "path"], second.PrimaryColumns.VisibleColumns.Select(column => column.Id));
        Assert.Equal(360, second.PrimaryColumns.WidthOf("path"));
        Assert.Contains("date", second.SecondaryColumns.VisibleIds);
        Assert.DoesNotContain("git", second.SecondaryColumns.VisibleIds);
        Assert.Equal(275, second.SecondaryColumns.WidthOf("name"));
        Assert.False(second.Settings.ShowQuickAccess);
        Assert.True(second.Settings.ShowFolderTree);
        Assert.False(second.Settings.ShowBookmarks);
        Assert.False(second.Settings.ShowRecentLocations);
        Assert.False(second.Settings.ShowSmartFolders);
        Assert.False(second.Settings.ShowTags);
        Assert.False(second.Settings.SidebarVisible);
        Assert.Equal(344, second.Settings.SidebarWidth);
        Assert.Equal(420, second.Settings.PreviewWidth);
        Assert.Equal(35, second.Settings.DualPanePrimaryPercent);
        Assert.Equal(410, second.Settings.DualPanePrimaryWidth);
        Assert.True(second.Settings.QuickAccessCollapsed);
        Assert.True(second.Settings.MyPcCollapsed);
        Assert.True(second.Settings.TagsCollapsed);
        Assert.Equal("tiles", settingsIpc.Settings["defaultView"]);
        Assert.Equal("96", settingsIpc.Settings["defaultIconSize"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.showQuickAccess"]);
        Assert.Equal("true", settingsIpc.Settings["sidebar.showFolders"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.showBookmarks"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.showRecent"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.showSmartFolders"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.showTags"]);
        Assert.Equal("false", settingsIpc.Settings["sidebar.visible"]);
        Assert.Equal("344", settingsIpc.Settings["sidebar.width"]);
        Assert.Equal("true", settingsIpc.Settings["sidebar.tagsCollapsed"]);
        Assert.Equal("420", settingsIpc.Settings["preview.width"]);
        Assert.Equal("35", settingsIpc.Settings["dualPane.primaryPercent"]);
    }

    [Fact]
    public async Task UiSettings_RestoresBookmarksAndRecentPaths()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var fileOps = new FileOperationService(settingsIpc);
        var first = new ExplorerWorkspace(backend, fileOps);
        await first.InitializeAsync();
        first.AddBookmark(@"C:\Users\test\Desktop");
        await first.NavigateToAsync(@"C:\Users\test\Desktop");
        await first.NavigateToAsync(@"C:\");
        await first.SaveUiSettingsAsync();

        Assert.True(settingsIpc.Settings.ContainsKey("places.bookmarks"));
        Assert.True(settingsIpc.Settings.ContainsKey("places.recents"));

        var second = new ExplorerWorkspace(backend, fileOps);
        await second.InitializeAsync();

        Assert.Equal([@"C:\Users\test\Desktop"], second.Bookmarks.Select(bookmark => bookmark.Path));
        Assert.Equal(
            [@"C:\Users\test", @"C:\", @"C:\Users\test\Desktop"],
            second.RecentPaths.Take(3));

        second.ClearRecentHistory();
        await second.SaveUiSettingsAsync();

        Assert.Empty(second.RecentPaths);
        Assert.Equal("[]", settingsIpc.Settings["places.recents"]);
    }

    [Fact]
    public async Task PaneViewOptions_ArePaneLocalAndCanApplyToBothPanes()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        var fileOps = new FileOperationService(settingsIpc);
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        var settings = UiSettings.CreateDefault();
        settings.DefaultView = "tiles";
        settings.DefaultIconSize = 96;
        workspace.ApplyUiSettings(settings);
        await workspace.ToggleDualPaneAsync();

        workspace.SetFileListView(PaneId.Primary, "content");
        workspace.SetFileListIconSize(PaneId.Primary, 48);
        workspace.SetSort(PaneId.Primary, "size");
        workspace.SetFileListView(PaneId.Secondary, "details");
        workspace.SetFileListIconSize(PaneId.Secondary, 16);
        workspace.SetSort(PaneId.Secondary, "date");
        workspace.SetSort(PaneId.Secondary, "date");

        Assert.Equal("content", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(48, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("size", workspace.SortByFor(PaneId.Primary));
        Assert.True(workspace.SortAscendingFor(PaneId.Primary));
        Assert.Equal("details", workspace.ViewFor(PaneId.Secondary));
        Assert.Equal(16, workspace.IconSizeFor(PaneId.Secondary));
        Assert.Equal("date", workspace.SortByFor(PaneId.Secondary));
        Assert.False(workspace.SortAscendingFor(PaneId.Secondary));

        await workspace.SaveUiSettingsAsync();
        Assert.Equal("tiles", settingsIpc.Settings["defaultView"]);
        Assert.Equal("96", settingsIpc.Settings["defaultIconSize"]);

        workspace.ApplyViewOptionsToBothPanes(PaneId.Secondary);

        Assert.Equal("details", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(16, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("date", workspace.SortByFor(PaneId.Primary));
        Assert.False(workspace.SortAscendingFor(PaneId.Primary));
        Assert.Equal("details", workspace.ViewFor(PaneId.Secondary));
        Assert.Equal(16, workspace.IconSizeFor(PaneId.Secondary));
        Assert.Equal("date", workspace.SortByFor(PaneId.Secondary));
        Assert.False(workspace.SortAscendingFor(PaneId.Secondary));
    }

    [Fact]
    public async Task ApplyingDefaultViewSettingsCanPreserveCurrentPaneViewOptions()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        workspace.SetFileListView(PaneId.Primary, "content");
        workspace.SetFileListIconSize(PaneId.Primary, 48);
        var settings = workspace.Settings;
        settings.DefaultView = "tiles";
        settings.DefaultIconSize = 96;

        workspace.ApplyUiSettings(settings, applyViewDefaultsToPanes: false);

        Assert.Equal("tiles", workspace.Settings.DefaultView);
        Assert.Equal(96, workspace.Settings.DefaultIconSize);
        Assert.Equal("content", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(48, workspace.IconSizeFor(PaneId.Primary));
    }

    [Fact]
    public async Task ColumnLayouts_ResizingPrimaryDoesNotAffectSecondary()
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();

        var secondaryName = workspace.SecondaryColumns.WidthOf("name");
        var secondaryVisible = workspace.SecondaryColumns.SnapshotVisibleIds();

        workspace.PrimaryColumns.Resize("name", 350);
        workspace.PrimaryColumns.ApplyPreset("developer");
        workspace.PrimaryColumns.RestoreVisibleIds(["name", "git", "path"]);

        Assert.Equal(350, workspace.PrimaryColumns.WidthOf("name"));
        Assert.Equal(["name", "git", "path"], workspace.PrimaryColumns.SnapshotVisibleIds());
        Assert.Equal(secondaryName, workspace.SecondaryColumns.WidthOf("name"));
        Assert.Equal(secondaryVisible, workspace.SecondaryColumns.SnapshotVisibleIds());

        workspace.SecondaryColumns.Resize("size", 155);
        workspace.SecondaryColumns.ApplyPreset("photo");

        Assert.Equal(350, workspace.PrimaryColumns.WidthOf("name"));
        Assert.Equal(["name", "git", "path"], workspace.PrimaryColumns.SnapshotVisibleIds());
        Assert.Equal(155, workspace.SecondaryColumns.WidthOf("size"));
        Assert.Contains("date", workspace.SecondaryColumns.VisibleIds);
        Assert.DoesNotContain("git", workspace.SecondaryColumns.VisibleIds);
    }

    [Fact]
    public async Task FolderViewSettings_ApplyDescendantRuleBeforeListing()
    {
        var backend = FakeExplorerBackend.Typical();
        var fileOps = new FileOperationService(new ConfigurableIpc());
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        workspace.SetFileListView(PaneId.Primary, "content");
        workspace.SetFileListIconSize(PaneId.Primary, 48);
        workspace.SetSort(PaneId.Primary, "date");
        workspace.SetSort(PaneId.Primary, "date");
        workspace.SetShowHidden(true);
        workspace.Settings.PreviewVisible = false;
        workspace.Settings.ColumnPreset = "developer";
        workspace.Columns.ApplyPreset("developer");
        workspace.Columns.RestoreVisibleIds(["name", "git", "path"]);
        workspace.Columns.Resize("path", 360);

        var saved = await workspace.SaveFolderViewSettingsAsync(FolderViewScope.Descendants, PaneId.Primary);

        Assert.Equal(FolderViewRuleScope.Descendants, saved.Scope);
        Assert.Equal(@"C:\Users\test", saved.Path);

        workspace.SetFileListView(PaneId.Primary, "details");
        workspace.SetFileListIconSize(PaneId.Primary, 16);
        workspace.SetSort(PaneId.Primary, "name");
        workspace.SetShowHidden(false);
        workspace.Settings.PreviewVisible = true;
        workspace.Settings.ColumnPreset = "default";
        workspace.Columns.ApplyPreset("default");
        workspace.Columns.Resize("path", 220);

        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");

        Assert.Equal("content", workspace.ViewFor(PaneId.Primary));
        Assert.Equal(48, workspace.IconSizeFor(PaneId.Primary));
        Assert.Equal("date", workspace.SortByFor(PaneId.Primary));
        Assert.False(workspace.SortAscendingFor(PaneId.Primary));
        Assert.True(workspace.ShowHiddenFiles);
        Assert.True(workspace.Settings.PreviewVisible);
        Assert.Equal("developer", workspace.Settings.ColumnPreset);
        Assert.Equal(["name", "git", "path"], workspace.Columns.SnapshotVisibleIds());
        Assert.Equal(360, workspace.Columns.WidthOf("path"));
        Assert.Equal("date", backend.LastListDirectoryOptions?.SortBy);
        Assert.False(backend.LastListDirectoryOptions?.SortAscending);
    }

    [Fact]
    public async Task FolderViewSettings_IgnoreLegacyPreviewVisibility()
    {
        var backend = FakeExplorerBackend.Typical();
        var settingsIpc = new ConfigurableIpc();
        settingsIpc.Settings[FolderViewSettingsDocument.SettingsKey] = """
            {
              "version": 1,
              "rules": [
                {
                  "id": "legacy-preview",
                  "scope": "descendants",
                  "path": "C:\\Users\\test",
                  "options": {
                    "view": "content",
                    "previewVisible": false
                  }
                }
              ]
            }
            """;
        var fileOps = new FileOperationService(settingsIpc);
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        workspace.Settings.PreviewVisible = true;

        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");

        Assert.Equal("content", workspace.ViewFor(PaneId.Primary));
        Assert.True(workspace.Settings.PreviewVisible);
    }

    [Fact]
    public async Task FolderViewSettings_SaveAllThreeScopes()
    {
        var backend = FakeExplorerBackend.Typical();
        var fileOps = new FileOperationService(new ConfigurableIpc());
        var workspace = new ExplorerWorkspace(backend, fileOps);
        await workspace.InitializeAsync();

        await workspace.SaveFolderViewSettingsAsync(FolderViewScope.Global, PaneId.Primary);
        await workspace.SaveFolderViewSettingsAsync(FolderViewScope.Folder, PaneId.Primary);
        await workspace.SaveFolderViewSettingsAsync(FolderViewScope.Descendants, PaneId.Primary);

        Assert.Contains(workspace.Settings.FolderViewSettings.Rules, rule => rule.Scope == FolderViewRuleScope.Global);
        Assert.Contains(workspace.Settings.FolderViewSettings.Rules, rule => rule.Scope == FolderViewRuleScope.Folder);
        Assert.Contains(workspace.Settings.FolderViewSettings.Rules, rule => rule.Scope == FolderViewRuleScope.Descendants);
    }

    [Fact]
    public async Task KeepFoldersOnTop_CanBeTurnedOffToMixFiles()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Listings[@"C:\Users\test"].Entries =
        [
            new FileEntry { Name = "zoo", Path = @"C:\Users\test\zoo", IsDir = true },
            new FileEntry { Name = "alpha.txt", Path = @"C:\Users\test\alpha.txt" },
            new FileEntry { Name = "beta", Path = @"C:\Users\test\beta", IsDir = true },
        ];
        var workspace = new ExplorerWorkspace(backend);
        await workspace.InitializeAsync();
        Assert.True(workspace.Settings.KeepFoldersOnTop);
        Assert.Equal(["beta", "zoo", "alpha.txt"], workspace.VisibleEntries.Select(entry => entry.Name));

        workspace.Settings.KeepFoldersOnTop = false;
        workspace.ApplyUiSettings(workspace.Settings, applyViewDefaultsToPanes: false);
        Assert.Equal(["alpha.txt", "beta", "zoo"], workspace.VisibleEntries.Select(entry => entry.Name));
    }

    private const string DecoratedHome = @"C:\Users\test";
    private const string DecoratedNotes = @"C:\Users\test\notes.txt";

    // As in RowDecorationCoordinatorTests: each source call starts through Task.Run, and under full-suite load the pool
    // can take longer than 50 ms to start an instant one. So an instant source's answer is only asserted in a merge the
    // budget could have cut when the budget is DecorationPendingBudget, which a test with a pending source waits in full.
    private static readonly TimeSpan DecorationPendingBudget = TimeSpan.FromSeconds(2);

    // Capture the first pending request before starting the newer one. Completing just the fake
    // provider does not mean the coordinator has finished deciding whether to call the workspace.
    private static Task ObserveNextPendingDecoration(ExplorerWorkspace workspace, Action? beforePublish = null)
    {
        var pending = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.RowDecorations.ObservePending = task =>
        {
            workspace.RowDecorations.ObservePending = null;
            pending.TrySetResult(task);
            beforePublish?.Invoke();
        };
        return pending.Task.Unwrap();
    }

    private static async Task WaitForDecorationAsync(Task completion, string operation)
    {
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Still waiting for row decorations after 15 seconds ({operation}).", error);
        }
    }

    private static async Task WaitForBadgeAsync(ExplorerWorkspace workspace, ExplorerPane pane, string path, string badge)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs args)
        {
            lock (workspace.Gate)
            {
                if (pane.Decorations.For(path)?.Text == badge) shown.TrySetResult();
            }
        }

        workspace.Changed += Check;
        try
        {
            Check(null, EventArgs.Empty);
            await WaitForDecorationAsync(shown.Task, $"showing '{badge}' on {path} in {pane.Id}");
        }
        finally { workspace.Changed -= Check; }
    }

    private static (FakeExplorerBackend Backend, ExplorerWorkspace Workspace, FakeRowDecorationSource Source) DecoratedWorkspace(
        TimeSpan budget,
        bool ready = true,
        params string[] pluginIds)
    {
        var backend = FakeExplorerBackend.Typical();
        var workspace = new ExplorerWorkspace(backend, rowDecorations: new RowDecorationCoordinator(budget));
        var source = new FakeRowDecorationSource(pluginIds.Length == 0 ? ["com.a"] : pluginIds);
        foreach (var pluginId in source.PluginIds)
        {
            source.Results[pluginId] = FakeRowDecorationSource.Batch(pluginId, [(DecoratedNotes, "M")], pluginId + ":inRepository");
        }

        workspace.RowDecorations.SetSource(source);
        if (ready)
        {
            workspace.RowDecorations.MarkStartupReady();
        }

        return (backend, workspace, source);
    }

    [Fact]
    public async Task Navigate_PublishesTheListingWithItsDecorations()
    {
        var (_, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2));
        var publishedUndecorated = 0;
        workspace.Changed += (_, _) =>
        {
            lock (workspace.Gate)
            {
                if (workspace.Primary.Entries.Count == 2 && workspace.Primary.Decorations.For(DecoratedNotes) is null)
                {
                    Interlocked.Increment(ref publishedUndecorated);
                }
            }
        };

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);

        Assert.Equal(0, Volatile.Read(ref publishedUndecorated));
        Assert.Equal("M", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Equal("com.a", workspace.Primary.Decorations.For(DecoratedNotes)?.PluginId);
        Assert.Contains("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal(DecoratedHome, workspace.Primary.Decorations.FolderPath);
        var call = Assert.Single(source.Calls);
        Assert.Equal(DecoratedHome, call.FolderPath);
    }

    [Fact]
    public async Task LateDecorations_ForAnOlderNavigation_AreDropped()
    {
        var (_, workspace, source) = DecoratedWorkspace(TimeSpan.Zero);
        var processed = ObserveNextPendingDecoration(workspace);
        var slowHome = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = (_, folder, _, _) => PathRules.PathsEqual(folder, DecoratedHome) ? slowHome.Task : desktop.Task;

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.Null(workspace.Primary.Decorations.For(DecoratedNotes));

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedDesktop);
        const string shot = @"C:\Users\test\Desktop\shot.png";
        desktop.SetResult(FakeRowDecorationSource.Batch("com.a", [(shot, "D")]));
        await WaitForBadgeAsync(workspace, workspace.Primary, shot, "D");
        var desktopDecorations = workspace.Primary.Decorations;
        var version = workspace.Primary.ContentVersion;

        Assert.False(processed.IsCompleted);
        slowHome.SetResult(FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "late")], "com.a:inRepository"));
        await WaitForDecorationAsync(processed, "old Home navigation after Desktop opened");

        Assert.Equal(DecoratedDesktop, workspace.Primary.Path);
        Assert.Equal("D", workspace.Primary.Decorations.For(shot)?.Text);
        Assert.Same(desktopDecorations, workspace.Primary.Decorations);
        Assert.Equal(version, workspace.Primary.ContentVersion);
        Assert.Null(workspace.Primary.Decorations.For(DecoratedNotes));
        Assert.DoesNotContain("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
    }

    [Fact]
    public async Task LateDecorations_FromAnOlderRequest_AreDroppedOnceANewerOneApplied()
    {
        // The navigation's instant answer must win its budget, so the budget is ample; the older invalidation ends early,
        // cancelled by the newer one, and the newer one waits the budget in full before its answer arrives late.
        var (backend, workspace, source) = DecoratedWorkspace(DecorationPendingBudget);
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.Equal("M", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);

        var processed = ObserveNextPendingDecoration(workspace);
        var older = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        source.Handler = (_, _, _, _) =>
        {
            var firstCall = Interlocked.Increment(ref calls) == 1;
            (firstCall ? firstStarted : secondStarted).TrySetResult();
            return firstCall ? older.Task : newer.Task;
        };

        var first = workspace.InvalidateDecorationsAsync();
        await WaitForDecorationAsync(firstStarted.Task, "starting the first Home refresh");
        var second = workspace.InvalidateDecorationsAsync();
        await WaitForDecorationAsync(first, "cancelling the first Home refresh");
        await WaitForDecorationAsync(second, "publishing the second Home refresh");
        await WaitForDecorationAsync(secondStarted.Task, "starting the second Home refresh");
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(newer.Task.IsCompleted);

        newer.SetResult(FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "newer")]));
        await WaitForBadgeAsync(workspace, workspace.Primary, DecoratedNotes, "newer");
        var applied = workspace.Primary.Decorations;
        var version = workspace.Primary.ContentVersion;

        Assert.False(processed.IsCompleted);
        older.SetResult(FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "older")]));
        await WaitForDecorationAsync(processed, "old Home refresh after the newer badge appeared");

        Assert.Equal(DecoratedHome, workspace.Primary.Path);
        Assert.Equal("newer", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Same(applied, workspace.Primary.Decorations);
        Assert.Equal(version, workspace.Primary.ContentVersion);
        Assert.Equal(1, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task LateDecorations_AlreadyDispatchedBeforeCancellation_CannotReplaceANewerBadge()
    {
        var (_, workspace, source) = DecoratedWorkspace(DecorationPendingBudget);
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        var pane = workspace.Primary;
        var navigation = pane.NavigationToken;
        var request = pane.AppliedDecorationRequest;
        var stale = PaneDecorations.Merge(DecoratedHome, ["com.a"],
            [FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "stale")], "com.a:obsolete")]);

        source.Results["com.a"] = FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "current")]);
        await workspace.InvalidateDecorationsAsync();
        await WaitForBadgeAsync(workspace, pane, DecoratedNotes, "current");
        Assert.True(pane.AppliedDecorationRequest > request);
        var version = pane.ContentVersion;

        // A callback may have crossed the coordinator's cancellation check before the refresh.
        workspace.ApplyLateDecorations(PaneId.Primary, navigation, request, DecoratedHome, stale);

        Assert.Equal(DecoratedHome, pane.Path);
        Assert.Equal("current", pane.Decorations.For(DecoratedNotes)?.Text);
        Assert.DoesNotContain("com.a:obsolete", pane.Decorations.FolderFlags);
        Assert.Equal(version, pane.ContentVersion);
    }

    [Fact]
    public async Task InvalidateDecorations_RedecoratesTheShownFoldersWithoutRelisting()
    {
        var (backend, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2));
        workspace.SetDualPaneEnabledCore(true);
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        await workspace.NavigatePaneAsync(PaneId.Secondary, @"C:\Users\test\Desktop");
        var listings = backend.ListDirectoryCalls;
        source.Results["com.a"] = FakeRowDecorationSource.Batch(
            "com.a",
            [(DecoratedNotes, "staged"), (@"C:\Users\test\Desktop\shot.png", "new")]);
        var changes = 0;
        workspace.Changed += (_, _) => Interlocked.Increment(ref changes);

        await workspace.InvalidateDecorationsAsync();

        Assert.Equal("staged", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Equal("new", workspace.Secondary.Decorations.For(@"C:\Users\test\Desktop\shot.png")?.Text);
        Assert.Equal(listings, backend.ListDirectoryCalls);
        Assert.True(Volatile.Read(ref changes) >= 1);
    }

    [Fact]
    public async Task InvalidateDecorations_SkipsAPaneStillListing()
    {
        var (backend, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2));
        var listing = backend.Listings[DecoratedHome];
        var pending = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Pending[DecoratedHome] = pending.Task;

        var navigation = workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.True(workspace.Primary.ListingInProgress);

        await workspace.InvalidateDecorationsAsync();
        Assert.Empty(source.Calls);

        pending.SetResult(listing);
        await navigation;

        Assert.Single(source.Calls);
        Assert.Equal("M", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
    }

    [Fact]
    public async Task InvalidateDecorations_NeverRunsTheSourceOnTheCallingThread()
    {
        // The invalidation must still wait for the blocked source when it is checked, and its answer must land inside
        // the budget once released, so the budget is one the pool always meets.
        var (_, workspace, source) = DecoratedWorkspace(DecorationPendingBudget);
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        using var release = new ManualResetEventSlim(false);
        var sourceThread = -1;
        source.Handler = (pluginId, _, _, _) =>
        {
            Volatile.Write(ref sourceThread, Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(10));
            return Task.FromResult<FolderDecorationBatch?>(FakeRowDecorationSource.Batch(pluginId, [(DecoratedNotes, "after")]));
        };

        try
        {
            Task? invalidation = null;
            var callerThread = -1;
            using var returned = new ManualResetEventSlim(false);
            var caller = new Thread(() =>
            {
                callerThread = Environment.CurrentManagedThreadId;
                invalidation = workspace.InvalidateDecorationsAsync();
                returned.Set();
            })
            {
                IsBackground = true,
            };
            caller.Start();

            Assert.True(returned.Wait(TimeSpan.FromSeconds(2)), "InvalidateDecorationsAsync blocked its caller.");
            Assert.NotNull(invalidation);
            Assert.False(invalidation!.IsCompleted);
            await WaitUntilAsync(() => Volatile.Read(ref sourceThread) != -1);
            Assert.NotEqual(callerThread, Volatile.Read(ref sourceThread));

            release.Set();
            await invalidation.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("after", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task MarkStartupReady_RedecoratesTheShownFolders()
    {
        var (backend, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2), ready: false);

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.Equal(2, workspace.Primary.Entries.Count);
        Assert.Null(workspace.Primary.Decorations.For(DecoratedNotes));
        Assert.Empty(workspace.Primary.Decorations.FolderFlags);
        Assert.Empty(source.Calls);
        var listings = backend.ListDirectoryCalls;

        // What the App's ready callback does.
        workspace.RowDecorations.MarkStartupReady();
        await workspace.InvalidateDecorationsAsync();

        Assert.Equal("M", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Contains("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal(listings, backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task PublishedListing_AskedBeforeTheGenerationChanged_IsDecoratedAgain()
    {
        // Change the plugin set as soon as the coordinator defers A, before the listing is published.
        // The test no longer needs to beat the listing's time budget on a busy thread pool.
        var (backend, workspace, sourceA) = DecoratedWorkspace(TimeSpan.Zero, true, "com.a");
        var aResult = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        sourceA.Handler = (_, _, _, _) => aResult.Task;
        var sourceB = new FakeRowDecorationSource("com.b");
        sourceB.Results["com.b"] = FakeRowDecorationSource.Batch("com.b", [(DecoratedNotes, "B")], "com.b:inRepository");

        var generation = workspace.RowDecorations.Generation;
        var processed = ObserveNextPendingDecoration(workspace, () => workspace.RowDecorations.SetSource(sourceB));
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.NotEqual(generation, workspace.RowDecorations.Generation);

        await WaitForBadgeAsync(workspace, workspace.Primary, DecoratedNotes, "B");
        Assert.Contains("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal(1, backend.ListDirectoryCalls);
        Assert.Single(sourceB.Calls);

        var version = workspace.Primary.ContentVersion;
        Assert.False(processed.IsCompleted);
        aResult.SetResult(FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "A")], "com.a:inRepository"));
        await WaitForDecorationAsync(processed, "old com.a result after switching to com.b");

        Assert.Single(sourceA.Calls);
        Assert.Equal(DecoratedHome, workspace.Primary.Path);
        Assert.Equal(version, workspace.Primary.ContentVersion);
        Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.DoesNotContain("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal(1, backend.ListDirectoryCalls);
    }

    private const string DecoratedDesktop = @"C:\Users\test\Desktop";

    // Plugins com.a (decorates notes.txt) and com.b (decorates Desktop), both shown on the home folder.
    private static async Task<(ExplorerWorkspace Workspace, FakeRowDecorationSource Source)> TwoPluginsShownAsync()
    {
        // Both answer at once on the navigation; the invalidations that follow leave one pending and assert the other's
        // instant answer, so they wait this budget in full.
        var (_, workspace, source) = DecoratedWorkspace(DecorationPendingBudget, true, "com.a", "com.b");
        source.Results["com.a"] = FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "A")], "com.a:inRepository");
        source.Results["com.b"] = FakeRowDecorationSource.Batch("com.b", [(DecoratedDesktop, "B")], "com.b:inRepository");
        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        Assert.Equal("A", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedDesktop)?.Text);
        Assert.Contains("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);
        return (workspace, source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidateDecorations_SlowSourceThatAnswersNothing_ClearsItsStaleDecorations(bool throws)
    {
        var (workspace, source) = await TwoPluginsShownAsync();
        var slow = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = (pluginId, _, _, _) => pluginId == "com.b" ? slow.Task : null;
        source.Results["com.a"] = FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "A2")], "com.a:inRepository");

        await workspace.InvalidateDecorationsAsync();

        // The fast plugin's fresh result shows at once; the slow one keeps its shown decorations while it is pending.
        Assert.Equal("A2", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedDesktop)?.Text);
        Assert.Contains("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);

        if (throws)
        {
            slow.SetException(new InvalidOperationException("git status failed"));
        }
        else
        {
            slow.SetResult(null);
        }

        await WaitUntilAsync(() => workspace.Primary.Decorations.For(DecoratedDesktop) is null);
        Assert.DoesNotContain("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal("A2", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Contains("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
    }

    [Fact]
    public async Task InvalidateDecorations_FastResultApplies_WhileASlowSourceHangs()
    {
        var (workspace, source) = await TwoPluginsShownAsync();
        var hang = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = (pluginId, _, _, _) => pluginId == "com.b" ? hang.Task : null;
        source.Results["com.a"] = FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "A2")]);

        try
        {
            await workspace.InvalidateDecorationsAsync();

            Assert.Equal("A2", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
            Assert.DoesNotContain("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
            Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedDesktop)?.Text);
        }
        finally
        {
            hang.TrySetResult(null);
        }
    }

    [Fact]
    public async Task InvalidateDecorations_PluginThatLeftTheSet_IsClearedWhileTheRestArePending()
    {
        var (workspace, _) = await TwoPluginsShownAsync();
        var hang = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onlyB = new FakeRowDecorationSource("com.b") { Handler = (_, _, _, _) => hang.Task };
        Assert.True(workspace.RowDecorations.SetSource(onlyB));

        try
        {
            await workspace.InvalidateDecorationsAsync();

            Assert.Null(workspace.Primary.Decorations.For(DecoratedNotes));
            Assert.DoesNotContain("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
            Assert.Empty(workspace.Primary.Decorations.PluginsFor([DecoratedNotes]));
            Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedDesktop)?.Text);
            Assert.Contains("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);
        }
        finally
        {
            hang.TrySetResult(null);
        }

        await WaitUntilAsync(() => workspace.Primary.Decorations.For(DecoratedDesktop) is null);
        Assert.Empty(workspace.Primary.Decorations.FolderFlags);
    }

    [Fact]
    public async Task Refresh_SlowSource_KeepsItsShownDecorationsWhileItIsPending()
    {
        // A same-folder re-list (after a rename, delete or create) publishes like an invalidation: the slow plugin keeps
        // its shown badges and folder flags until its answer lands, instead of blanking them in the budget-cut publish.
        var (workspace, source) = await TwoPluginsShownAsync();
        var slow = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = (pluginId, _, _, _) => pluginId == "com.b" ? slow.Task : null;
        source.Results["com.a"] = FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "A2")], "com.a:inRepository");

        await workspace.RefreshAsync(PaneId.Primary);

        Assert.Equal("A2", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Equal("B", workspace.Primary.Decorations.For(DecoratedDesktop)?.Text);
        Assert.Contains("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);

        slow.SetResult(FakeRowDecorationSource.Batch("com.b", [(DecoratedDesktop, "B2")]));
        await WaitUntilAsync(() => workspace.Primary.Decorations.For(DecoratedDesktop)?.Text == "B2");
        Assert.DoesNotContain("com.b:inRepository", workspace.Primary.Decorations.FolderFlags);
        Assert.Equal("A2", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
    }

    [Fact]
    public async Task SwapFilePanes_DecoratesBothPanesAgain()
    {
        // A swap starts new navigation tokens, so the late merge a pane was waiting for is dropped. Both panes are
        // decorated again, or the home folder's pending plugin would stay without its answer after the swap.
        // Keep the Home budget short. The other answers can arrive in the immediate result or the late merge.
        var shot = @"C:\Users\test\Desktop\shot.png";
        var (_, workspace, source) = DecoratedWorkspace(TimeSpan.FromMilliseconds(50));
        workspace.SetDualPaneEnabledCore(true);
        var processed = ObserveNextPendingDecoration(workspace);
        var slowHome = new TaskCompletionSource<FolderDecorationBatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var homeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktopRefreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var homeCalls = 0;
        var desktopCalls = 0;
        source.Handler = (pluginId, folder, _, _) =>
        {
            if (PathRules.PathsEqual(folder, DecoratedHome))
            {
                if (Interlocked.Increment(ref homeCalls) == 1)
                {
                    homeStarted.TrySetResult();
                    return slowHome.Task;
                }

                return Task.FromResult<FolderDecorationBatch?>(
                    FakeRowDecorationSource.Batch(pluginId, [(DecoratedNotes, "M2")], "com.a:inRepository"));
            }

            if (Interlocked.Increment(ref desktopCalls) >= 2) desktopRefreshed.TrySetResult();
            return Task.FromResult<FolderDecorationBatch?>(FakeRowDecorationSource.Batch(pluginId, [(shot, "D")]));
        };

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);
        await WaitForDecorationAsync(homeStarted.Task, "starting Home before the pane swap");
        await workspace.NavigatePaneAsync(PaneId.Secondary, DecoratedDesktop);
        await WaitForBadgeAsync(workspace, workspace.Secondary, shot, "D");
        Assert.Null(workspace.Primary.Decorations.For(DecoratedNotes));

        workspace.SwapFilePanes();

        await WaitForBadgeAsync(workspace, workspace.Secondary, DecoratedNotes, "M2");
        Assert.Contains("com.a:inRepository", workspace.Secondary.Decorations.FolderFlags);
        await WaitForDecorationAsync(desktopRefreshed.Task, "requesting Desktop again after the pane swap");
        Assert.Equal("D", workspace.Primary.Decorations.For(shot)?.Text);

        var version = workspace.Secondary.ContentVersion;
        Assert.False(processed.IsCompleted);
        slowHome.SetResult(FakeRowDecorationSource.Batch("com.a", [(DecoratedNotes, "late")]));
        await WaitForDecorationAsync(processed, "old Home navigation after the panes swapped");
        Assert.Equal(DecoratedDesktop, workspace.Primary.Path);
        Assert.Equal("D", workspace.Primary.Decorations.For(shot)?.Text);
        Assert.Equal(DecoratedHome, workspace.Secondary.Path);
        Assert.Equal(version, workspace.Secondary.ContentVersion);
        Assert.Equal("M2", workspace.Secondary.Decorations.For(DecoratedNotes)?.Text);
    }

    [Fact]
    public async Task Navigate_DecoratesWhateverTheColumnLayout()
    {
        var (_, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2));
        Assert.False(workspace.PrimaryColumns.IsVisible(ColumnLayout.DecorationColumnId));
        Assert.False(workspace.SecondaryColumns.IsVisible(ColumnLayout.DecorationColumnId));

        await workspace.NavigatePaneAsync(PaneId.Primary, DecoratedHome);

        Assert.Single(source.Calls);
        Assert.Equal("M", workspace.Primary.Decorations.For(DecoratedNotes)?.Text);
        Assert.Contains("com.a:inRepository", workspace.Primary.Decorations.FolderFlags);
    }

    [Fact]
    public async Task Sort_ByTheStatusColumn_UsesTheDecorationText()
    {
        var (backend, workspace, source) = DecoratedWorkspace(TimeSpan.FromSeconds(2));
        backend.Listings[@"C:\Repo"] = new DirectoryListing
        {
            Path = @"C:\Repo",
            Entries =
            [
                new FileEntry { Name = "alpha.txt", Path = @"C:\Repo\alpha.txt", GitStatus = "a" },
                new FileEntry { Name = "beta.txt", Path = @"C:\Repo\beta.txt", GitStatus = "z" },
                new FileEntry { Name = "gamma.txt", Path = @"C:\Repo\gamma.txt" },
            ],
        };
        source.Results["com.a"] = FakeRowDecorationSource.Batch(
            "com.a",
            [("C:/Repo/alpha.txt", "M"), (@"C:\Repo\GAMMA.txt", "A")]);

        await workspace.NavigatePaneAsync(PaneId.Primary, @"C:\Repo");
        workspace.SetSort(PaneId.Primary, ColumnLayout.DecorationColumnId);

        // The decoration text decides, not the retired FileEntry.GitStatus: "" < "A" < "M".
        Assert.Equal(["beta.txt", "gamma.txt", "alpha.txt"], workspace.VisibleEntriesFor(PaneId.Primary).Select(entry => entry.Name));
        workspace.SetSort(PaneId.Primary, ColumnLayout.DecorationColumnId);
        Assert.Equal(["alpha.txt", "gamma.txt", "beta.txt"], workspace.VisibleEntriesFor(PaneId.Primary).Select(entry => entry.Name));
    }

}
