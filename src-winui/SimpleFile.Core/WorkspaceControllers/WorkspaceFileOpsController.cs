using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed class WorkspaceFileOpsController
{
    public string SuggestedNameForNewItem(
        ExplorerWorkspace workspace,
        NewItemTemplate template,
        PaneId? pane = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(template);
        var target = workspace.Normalize(pane.GetValueOrDefault(workspace.ActivePane));
        List<FileEntry> entries;
        lock (workspace.Gate)
        {
            entries = [.. workspace.Pane(target).Entries];
        }

        return template.SuggestedName(entries);
    }

    public string SuggestedShortcutNameForTarget(
        ExplorerWorkspace workspace,
        string targetPath,
        PaneId? pane = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var target = workspace.Normalize(pane.GetValueOrDefault(workspace.ActivePane));
        List<FileEntry> entries;
        lock (workspace.Gate)
        {
            entries = [.. workspace.Pane(target).Entries];
        }

        return NewItemTemplate.SuggestedShortcutName(targetPath, entries);
    }

    public Task<string> CreateNewItemInCurrentPaneAsync(
        ExplorerWorkspace workspace,
        NewItemTemplate template,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(template);
        if (template.IsShortcut)
        {
            throw new InvalidOperationException("Shortcut creation requires a target path.");
        }

        var name = SuggestedNameForNewItem(workspace, template, workspace.ActivePane);
        return template.IsDirectory
            ? CreateEntryInCurrentPaneAsync(workspace, name, isDirectory: true, cancellationToken)
            : CreateEntryInCurrentPaneAsync(workspace, name, isDirectory: false, cancellationToken);
    }

    public async Task<string> CreateShortcutInCurrentPaneAsync(
        ExplorerWorkspace workspace,
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ops = workspace.RequireFileOps();
        var target = workspace.Normalize(workspace.ActivePane);
        var path = workspace.Pane(target).Path;
        var result = await ops.CreateShortcutAsync(
            path,
            name,
            targetPath,
            arguments,
            workingDirectory,
            iconPath,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        workspace.Undo.PushCreateShortcut(path, name, targetPath, arguments, workingDirectory, iconPath, result, ops);
        workspace.SelectionController.SelectPathForRefresh(workspace, target, result);
        await workspace.RefreshAffectedPanesAsync([path, result], cancellationToken).ConfigureAwait(false);
        workspace.SelectionController.MarkPathSelectedAfterRefresh(workspace, target, result, $"Created {PathRules.Basename(result)}");
        return result;
    }

    public async Task<string> CreateEntryInCurrentPaneAsync(
        ExplorerWorkspace workspace,
        string name,
        bool isDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ops = workspace.RequireFileOps();
        var target = workspace.Normalize(workspace.ActivePane);
        var path = workspace.Pane(target).Path;
        var result = isDirectory
            ? await ops.CreateFolderAsync(path, name, cancellationToken).ConfigureAwait(false)
            : await ops.CreateFileAsync(path, name, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        workspace.Undo.PushCreate(path, name, result, isDirectory, ops);
        workspace.SelectionController.SelectPathForRefresh(workspace, target, result);
        await workspace.RefreshAffectedPanesAsync([path, result], cancellationToken).ConfigureAwait(false);
        workspace.SelectionController.MarkPathSelectedAfterRefresh(workspace, target, result, $"Created {PathRules.Basename(result)}");
        return result;
    }

    public async Task TrashSelectedAsync(
        ExplorerWorkspace workspace,
        string[] selectedPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ops = workspace.RequireFileOps();
        var recycleBinPaths = await ops.TrashAsync(selectedPaths, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        workspace.Undo.PushTrash(selectedPaths, recycleBinPaths, ops);
        await workspace.RefreshAffectedPanesAsync([.. selectedPaths, .. recycleBinPaths], cancellationToken).ConfigureAwait(false);
    }

    public async Task<string[]> RestoreRecycleBinAsync(
        ExplorerWorkspace workspace,
        string[] paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var restored = await workspace.RequireFileOps().RestoreRecycleBinAsync(paths, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await workspace.RefreshAffectedPanesAsync([.. paths, .. restored], cancellationToken).ConfigureAwait(false);
        return restored;
    }

    public async Task EmptyRecycleBinAsync(
        ExplorerWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        await workspace.RequireFileOps().EmptyRecycleBinAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await workspace.RefreshAffectedPanesAsync([PathRules.RecycleBinPath], cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSelectedAsync(
        ExplorerWorkspace workspace,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        await workspace.RequireFileOps().DeleteAsync(path, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await workspace.RefreshAffectedPanesAsync([path], cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> RenameSelectedAsync(
        ExplorerWorkspace workspace,
        string path,
        string newName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ops = workspace.RequireFileOps();
        var target = workspace.Normalize(workspace.ActivePane);
        var result = await ops.RenameAsync(path, newName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        workspace.Undo.PushRename(path, result, ops);
        workspace.SelectionController.SelectPathForRefresh(workspace, target, result);
        await workspace.RefreshAffectedPanesAsync([path, result], cancellationToken).ConfigureAwait(false);
        workspace.SelectionController.MarkPathSelectedAfterRefresh(workspace, target, result, $"Renamed to {PathRules.Basename(result)}");
        return result;
    }

    public async Task PackIntoFolderAsync(
        ExplorerWorkspace workspace,
        string[] sources,
        string folderName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.FileOps is not { } ops || sources.Length == 0 || string.IsNullOrWhiteSpace(folderName))
        {
            return;
        }

        var parentDir = workspace.Active.Path;
        var created = await ops.CreateFolderAsync(parentDir, folderName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var moved = await ops.MoveAsync(sources, created, "keep-both", ct: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var currentFolder = created;
        var folderRemoved = false;
        var currentSources = sources.ToArray();
        var currentMoved = moved.ToArray();
        workspace.Undo.Push(new UndoEntry
        {
            Description = "Pack into folder",
            Undo = async ct =>
            {
                for (var i = currentMoved.Length - 1; i >= 0; i--)
                {
                    var item = currentMoved[i];
                    var sourceParent = PathRules.GetParentPath(item.Source);
                    if (sourceParent is null) continue;
                    var movedBack = await ops.MoveEntryResolvedAsync(item.Destination, sourceParent, "rename", ct).ConfigureAwait(false);
                    var desiredName = PathRules.Basename(item.Source);
                    if (!string.IsNullOrEmpty(movedBack)
                        && !string.Equals(PathRules.Basename(movedBack), desiredName, StringComparison.Ordinal))
                    {
                        try
                        {
                            var renamed = await ops.RenameAsync(movedBack, desiredName, ct).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(renamed)) movedBack = renamed;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    }

                    if (!string.IsNullOrEmpty(movedBack) && i < currentSources.Length)
                    {
                        currentSources[i] = movedBack;
                    }
                }

                // The folder may hold items that were put into it after the pack: those stay, with the folder.
                folderRemoved = await RemoveFolderIfEmptyAsync(workspace, ops, currentFolder, ct).ConfigureAwait(false);
            },
            Redo = async ct =>
            {
                if (folderRemoved)
                {
                    currentFolder = await ops.CreateFolderAsync(parentDir, folderName, ct).ConfigureAwait(false);
                    folderRemoved = false;
                }

                currentMoved = await ops.MoveAsync(currentSources, currentFolder, "keep-both", ct: ct).ConfigureAwait(false);
            },
        });

        await workspace.RefreshAffectedPanesAsync([parentDir, created, .. sources], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// "Unpack folder here" for one or several folders that lie beside each other: what is directly inside them
    /// moves up one level in one move, each folder that is then empty is removed, and all of it is one Undo
    /// step. When names collide, <paramref name="askAboutCollisions"/> is asked once, before anything moves; a
    /// null answer stops the unpack with nothing changed.
    /// </summary>
    public async Task<UnpackOutcome> UnpackFoldersAsync(
        ExplorerWorkspace workspace,
        IReadOnlyList<string> folders,
        Func<UnpackCollisions, Task<UnpackCollisionAnswer?>> askAboutCollisions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(askAboutCollisions);
        var nothing = new UnpackOutcome(0, [], 0, 0, false);
        if (workspace.FileOps is not { } ops || folders.Count == 0)
        {
            return nothing;
        }

        var parent = PathRules.GetParentPath(folders[0]);
        if (parent is null
            || folders.Any(folder => PathRules.GetParentPath(folder) is not { } other || !PathRules.PathsEqual(other, parent)))
        {
            return nothing;
        }

        if (ArchivePaths.IsInsideArchivePath(folders[0]))
        {
            // Nothing inside an archive is on disk, and the move of exact pairs works on disk only.
            if (folders.Count > 1)
            {
                throw new InvalidOperationException("Several folders inside an archive cannot be unpacked at once.");
            }

            await UnpackFolderInsideArchiveAsync(workspace, ops, folders[0], cancellationToken).ConfigureAwait(false);
            return new UnpackOutcome(1, [], 0, 0, false);
        }

        var listings = new List<UnpackFolderListing>(folders.Count);
        foreach (var folder in folders)
        {
            var inside = await workspace.Backend.ListDirectoryAsync(folder, cancellationToken: cancellationToken).ConfigureAwait(false);
            listings.Add(new UnpackFolderListing(folder, [.. inside.Entries.Select(entry => PathRules.Basename(entry.Path))]));
        }

        var beside = await workspace.Backend.ListDirectoryAsync(parent, cancellationToken: cancellationToken).ConfigureAwait(false);
        var namesBeside = beside.Entries.Select(entry => PathRules.Basename(entry.Path)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        // Without a collision no name is made up, and the answer is never looked at.
        var answer = UnpackCollisionAnswer.KeepBothNumbered;
        if (UnpackPlanner.Collisions(listings, namesBeside) is { } collisions)
        {
            if (await askAboutCollisions(collisions).ConfigureAwait(false) is not { } chosen)
            {
                return new UnpackOutcome(folders.Count, [.. folders], 0, 0, true);
            }

            answer = chosen;
            cancellationToken.ThrowIfCancellationRequested();
        }

        var plan = UnpackPlanner.Plan(parent, listings, namesBeside, answer);
        var (moved, cancelled) = await MoveExactlyAsync(
            ops, plan.Moves.Select(move => (move.Source, move.Destination)), parent, cancellationToken).ConfigureAwait(false);

        // A folder goes only when nothing is left in it: an item that stayed, for whatever reason, keeps it.
        var removed = new List<string>();
        foreach (var folder in folders)
        {
            if (await RemoveFolderIfEmptyAsync(workspace, ops, folder, CancellationToken.None).ConfigureAwait(false))
            {
                removed.Add(folder);
            }
        }

        if (moved.Length > 0 || removed.Count > 0)
        {
            // Out of their folders now: where each item came from, and where it is.
            var outside = moved;
            var inside = Array.Empty<TransferResult>();
            workspace.Undo.Push(new UndoEntry
            {
                Description = UnpackText.Title(folders.Count),
                Undo = async ct =>
                {
                    foreach (var folder in removed.ToArray())
                    {
                        // A folder of that name that is there again is used as it is.
                        if (NativePath.Existence(folder) == PathExistence.Missing)
                        {
                            await ops.CreateFolderAsync(parent, PathRules.Basename(folder), ct).ConfigureAwait(false);
                        }

                        removed.Remove(folder);
                    }

                    // An item that is no longer where the unpack put it counts as undone.
                    var there = outside.Where(item => NativePath.ExistsNoFollow(item.Destination)).ToArray();
                    var (back, _) = await MoveExactlyAsync(
                        ops, there.Select(item => (item.Destination, item.Source)), parent, ct, rethrow: true).ConfigureAwait(false);
                    inside = [.. back.Select(item => new TransferResult { Source = item.Destination, Destination = item.Source })];
                    outside = [];
                },
                Redo = async ct =>
                {
                    var there = inside.Where(item => NativePath.ExistsNoFollow(item.Source)).ToArray();
                    var (again, _) = await MoveExactlyAsync(
                        ops, there.Select(item => (item.Source, item.Destination)), parent, ct, rethrow: true).ConfigureAwait(false);
                    outside = again;
                    inside = [];
                    foreach (var folder in folders)
                    {
                        if (!removed.Contains(folder)
                            && await RemoveFolderIfEmptyAsync(workspace, ops, folder, ct).ConfigureAwait(false))
                        {
                            removed.Add(folder);
                        }
                    }
                },
            });
        }

        await workspace.RefreshAffectedPanesAsync([parent, .. folders], CancellationToken.None).ConfigureAwait(false);
        return new UnpackOutcome(
            folders.Count,
            [.. folders.Where(folder => !removed.Contains(folder))],
            plan.Left.Count,
            // Stopped is not failed: what a cancelled move never reached is not counted as refused.
            cancelled ? 0 : plan.Moves.Count - moved.Length,
            cancelled);
    }

    /// <summary>
    /// Moves each item to exactly the path given, in one request, and answers what moved. An existing
    /// destination is never replaced: that item fails by itself. A transfer that failed for some items, or was
    /// stopped, still answers the ones that moved; with <paramref name="rethrow"/> any other outcome than
    /// "all moved" is thrown, for Undo and Redo, which report a failure.
    /// </summary>
    private static async Task<(TransferResult[] Moved, bool Cancelled)> MoveExactlyAsync(
        FileOperationService ops,
        IEnumerable<(string From, string To)> moves,
        string folder,
        CancellationToken cancellationToken,
        bool rethrow = false)
    {
        var items = moves
            .Select(move => new TransferItemRequest { Source = move.From, Destination = move.To, Action = "error" })
            .ToArray();
        if (items.Length == 0)
        {
            return ([], false);
        }

        try
        {
            return (await ops.MoveItemsAsync(items, folder, ct: cancellationToken).ConfigureAwait(false), false);
        }
        catch (TransferOperationException exception) when (!rethrow)
        {
            return (exception.Outcome.Committed, false);
        }
        catch (TransferCanceledException exception) when (!rethrow)
        {
            return (exception.Committed, true);
        }
    }

    /// <summary>
    /// The unpack of one folder inside an archive, as it was before several folders could be unpacked: the items
    /// move with "keep both", nobody is asked, and Redo lists the folder again.
    /// </summary>
    private async Task UnpackFolderInsideArchiveAsync(
        ExplorerWorkspace workspace,
        FileOperationService ops,
        string folderPath,
        CancellationToken cancellationToken)
    {
        var listing = await workspace.Backend.ListDirectoryAsync(folderPath, cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var parent = PathRules.GetParentPath(folderPath);
        if (parent is null)
        {
            return;
        }

        var folderName = PathRules.Basename(folderPath);
        var children = listing.Entries.Select(entry => entry.Path).ToArray();
        var moved = Array.Empty<TransferResult>();
        if (children.Length > 0)
        {
            moved = await ops.MoveAsync(children, parent, "keep-both", ct: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Only the listed items that moved are out of the folder. One that could not be moved, or that was put
        // into the folder meanwhile, stays in it, and the folder stays with it.
        var folderRemoved = await RemoveFolderIfEmptyAsync(workspace, ops, folderPath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var currentFolder = folderPath;
        var currentMoved = moved.ToArray();
        workspace.Undo.Push(new UndoEntry
        {
            Description = UnpackText.Title(1),
            Undo = async ct =>
            {
                if (folderRemoved)
                {
                    currentFolder = await ops.CreateFolderAsync(parent, folderName, ct).ConfigureAwait(false);
                    folderRemoved = false;
                }

                for (var i = currentMoved.Length - 1; i >= 0; i--)
                {
                    var item = currentMoved[i];
                    var movedBack = await ops.MoveEntryResolvedAsync(item.Destination, currentFolder, "rename", ct).ConfigureAwait(false);
                    var desiredName = PathRules.Basename(item.Source);
                    if (!string.IsNullOrEmpty(movedBack)
                        && !string.Equals(PathRules.Basename(movedBack), desiredName, StringComparison.Ordinal))
                    {
                        try
                        {
                            await ops.RenameAsync(movedBack, desiredName, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    }
                }
            },
            Redo = async ct =>
            {
                var relisting = await workspace.Backend.ListDirectoryAsync(currentFolder, cancellationToken: ct).ConfigureAwait(false);
                var nextChildren = relisting.Entries.Select(entry => entry.Path).ToArray();
                currentMoved = nextChildren.Length > 0
                    ? await ops.MoveAsync(nextChildren, parent, "keep-both", ct: ct).ConfigureAwait(false)
                    : [];
                folderRemoved = await RemoveFolderIfEmptyAsync(workspace, ops, currentFolder, ct).ConfigureAwait(false);
            },
        });

        await workspace.RefreshAffectedPanesAsync([folderPath, parent, .. children], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes <paramref name="folder"/> when nothing is in it, and says whether it is gone. Pack and Flatten
    /// use this instead of a delete, which would take everything in the folder with it, for good.
    /// </summary>
    private static async Task<bool> RemoveFolderIfEmptyAsync(
        ExplorerWorkspace workspace,
        FileOperationService ops,
        string folder,
        CancellationToken cancellationToken)
    {
        if (!ArchivePaths.IsInsideArchivePath(folder))
        {
            return EmptyFolder.Remove(folder);
        }

        // A folder inside an archive is not on disk. Only this app changes the archive, so listing it first
        // is enough.
        var listing = await workspace.Backend.ListDirectoryAsync(folder, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (listing.Entries.Count != 0)
        {
            return false;
        }

        await ops.DeleteAsync(folder, cancellationToken).ConfigureAwait(false);
        return true;
    }

}
