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

    public async Task<LinksOutcome> CreateLinksAsync(
        ExplorerWorkspace workspace,
        PaneId pane,
        IReadOnlyList<LinkRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(requests);
        var ops = workspace.RequireFileOps();
        var target = workspace.Normalize(pane);
        var made = new List<LinkMade>();
        var notMade = new List<LinkNotMade>();
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var link = await ops.CreateLinkAsync(request.Kind, request.Target, request.LinkPath, cancellationToken).ConfigureAwait(false);
                made.Add(new LinkMade(request, link.Path, link.Identity));
            }
            catch (IpcException error)
            {
                notMade.Add(new LinkNotMade(
                    request,
                    LinkMessages.ForPerson(error.Message),
                    FileOperationService.IsNeedsElevation(error),
                    error.IsConflict));
            }
        }

        if (made.Count == 0)
        {
            return new LinksOutcome(made, notMade);
        }

        workspace.Undo.PushCreateLinks(made, ops);
        var last = made[^1].Path;
        var affected = made
            .Select(link => PathRules.GetParentPath(link.Path))
            .Concat(made.Select(link => (string?)link.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        workspace.SelectionController.SelectPathForRefresh(workspace, target, last);
        await workspace.RefreshAffectedPanesAsync(affected, cancellationToken).ConfigureAwait(false);
        var said = made.Count == 1 ? $"Made {PathRules.Basename(last)}" : $"Made {made.Count} links";
        if (notMade.Count > 0)
        {
            said += notMade.Count == 1 ? "; 1 was not made" : $"; {notMade.Count} were not made";
        }

        workspace.SelectionController.MarkPathSelectedAfterRefresh(workspace, target, last, said);
        return new LinksOutcome(made, notMade);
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
        var identity = await ops.GetFileIdentityAsync(result, cancellationToken).ConfigureAwait(false);
        workspace.Undo.PushCreateShortcut(path, name, targetPath, arguments, workingDirectory, iconPath, result, ops, identity);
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
        // What was made, so that Undo removes that and not whatever has its name later.
        var identity = await ops.GetFileIdentityAsync(result, cancellationToken).ConfigureAwait(false);
        var revision = await Task.Run(() => FileRevision.Read(result)).ConfigureAwait(false);
        workspace.Undo.PushCreate(path, name, result, isDirectory, ops, identity, revision);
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
        // Item by item: one that cannot be recycled neither hides what became of the others nor costs them their
        // Undo. The call for the whole selection answered with an error alone as soon as one item failed.
        var previous = await workspace.Undo.CapturePreviousAsync(selectedPaths, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // The shell batch cannot be interrupted once sent. Keep its receipts even if the caller leaves.
        var response = await ops.TrashEachAsync(selectedPaths, CancellationToken.None).ConfigureAwait(false);
        var outcomes = FileActionResults.Match(selectedPaths, response);
        await RecordTrashAsync(workspace, ops, outcomes, CancellationToken.None, previous).ConfigureAwait(false);
    }

    public async Task<int> RemoveCleanupFileAsync(
        ExplorerWorkspace workspace, CleanupSelection review, bool permanent, CancellationToken token)
    {
        var ops = workspace.RequireFileOps();
        var file = review.LargeFile;
        var previous = permanent ? null : await workspace.Undo.CapturePreviousAsync([file.Path], token).ConfigureAwait(false);
        var outcome = await ops.RemoveCleanupFileAsync(file, permanent, token).ConfigureAwait(false);
        if (!permanent)
            await RecordTrashAsync(workspace, ops, [outcome], CancellationToken.None, previous).ConfigureAwait(false);
        else if (outcome.Error is { } reason)
            throw new DeleteStoppedException(0, new IOException(reason));
        else
            await workspace.RefreshAffectedPanesAsync([file.Path], CancellationToken.None).ConfigureAwait(false);
        return 1;
    }

    public async Task<int> RemoveDuplicatesAsync(
        ExplorerWorkspace workspace,
        DuplicateGroupToCheck[] groups,
        bool permanent,
        CancellationToken token)
    {
        if (groups.Length == 0)
        {
            return 0;
        }

        var ops = workspace.RequireFileOps();
        var requested = groups.SelectMany(group => group.ActOn).Select(file => file.Path).ToArray();
        var previous = permanent ? null : await workspace.Undo.CapturePreviousAsync(requested, token).ConfigureAwait(false);
        var response = await ops.DuplicateRemoveAsync(groups, permanent, token).ConfigureAwait(false);
        var outcomes = FileActionResults.Match(requested, response);
        var failed = outcomes.FirstOrDefault(item => !item.Done);
        var interrupted = token.IsCancellationRequested && failed is not null;
        var completed = outcomes.Where(item => item.Done).ToArray();
        if (!permanent)
        {
            // Always retain the receipts, even if Cancel arrived while the shell was recycling a file.
            await RecordTrashAsync(workspace, ops, interrupted ? completed : outcomes, CancellationToken.None, previous)
                .ConfigureAwait(false);
        }
        else if (completed.Length > 0)
        {
            await workspace.RefreshAffectedPanesAsync([.. completed.Select(item => item.Path)], CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (interrupted)
        {
            var failure = outcomes.FirstOrDefault(item => !item.Done && item.Error != "cancelled")?.Error;
            var undoable = permanent ? 0 : completed.Count(item => !string.IsNullOrEmpty(item.Result));
            throw new DuplicateRemovalCancelledException(completed.Length, outcomes.Length, undoable, failure, token)
                { PathOutcomes = outcomes };
        }

        if (permanent && failed is not null)
        {
            throw new DeleteStoppedException(completed.Length, new IOException(failed.Error))
                { PathOutcomes = outcomes };
        }

        return completed.Length;
    }

    private static async Task RecordTrashAsync(
        ExplorerWorkspace workspace,
        FileOperationService ops,
        PathOutcome[] outcomes,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? previous = null)
    {
        var went = outcomes.Where(outcome => outcome.Error is null).ToArray();
        var failed = outcomes.Where(outcome => outcome.Error is not null).ToArray();
        // Undo for what is found in the Recycle Bin; an item that went and is not found there has none, as before.
        var found = went.Where(outcome => !string.IsNullOrEmpty(outcome.Result)).ToArray();
        if (found.Length > 0)
        {
            workspace.Undo.PushTrash([.. found.Select(outcome => outcome.Path)], [.. found.Select(outcome => outcome.Result!)], ops, previous);
        }

        if (went.Length > 0)
        {
            await workspace.RefreshAffectedPanesAsync(
                [.. went.Select(outcome => outcome.Path), .. found.Select(outcome => outcome.Result!)],
                cancellationToken).ConfigureAwait(false);
        }

        if (failed.Length == 0)
        {
            return;
        }

        if (went.Length == 0)
        {
            // Nothing went: the answer the call for the whole selection gave, which a caller reads to offer a
            // permanent delete of the whole selection when there is no Recycle Bin. Only when that is why every item
            // failed: an item that is in use or protected would be deleted for good with the rest.
            var unavailable = failed.All(outcome => outcome.Error!.StartsWith(Protocol.PrefixTrashUnavailable, StringComparison.Ordinal));
            var reasons = FileActionResults.SummarizeFailures(failed);
            throw new IpcException(Protocol.ErrApplication, unavailable ? $"{Protocol.PrefixTrashUnavailable} {reasons}" : $"Nothing was recycled. {reasons}")
                { PathOutcomes = outcomes };
        }

        throw new IpcException(
            Protocol.ErrApplication,
            $"{went.Length:N0} of {outcomes.Length:N0} items went to the Recycle Bin. Not moved: "
            + FileActionResults.SummarizeFailures(failed))
            { PathOutcomes = outcomes };
    }

    /// <summary>
    /// Restores Recycle Bin items one by one: an item that cannot be restored neither stops the others nor hides
    /// what came back, and the panes are refreshed for what did.
    /// </summary>
    public async Task<RecycleBinRestoreOutcome> RestoreRecycleBinEachAsync(
        ExplorerWorkspace workspace,
        string[] paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        cancellationToken.ThrowIfCancellationRequested();
        var response = await workspace.RequireFileOps().RestoreRecycleBinEachAsync(paths, CancellationToken.None).ConfigureAwait(false);
        var outcomes = FileActionResults.Match(paths, response);
        var came = outcomes.Where(outcome => outcome.Error is null).ToArray();
        var restored = came.Where(outcome => !string.IsNullOrEmpty(outcome.Result)).Select(outcome => outcome.Result!).ToArray();
        if (came.Length > 0)
        {
            await workspace.RefreshAffectedPanesAsync(
                [.. came.Select(outcome => outcome.Path), .. restored],
                CancellationToken.None).ConfigureAwait(false);
        }

        return new RecycleBinRestoreOutcome(restored, [.. outcomes.Where(outcome => outcome.Error is not null)])
            { PathOutcomes = outcomes };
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

    /// <summary>
    /// Deletes <paramref name="paths"/> for good, in order, and lists the panes they were shown in again once,
    /// when the deleting is over: also when it failed or was cancelled part-way, since what came before is
    /// gone. Deleted one call at a time, each item listed its panes again, N listings for N items. Returns how
    /// many were deleted; a failure is a <see cref="DeleteStoppedException"/> that says how many were.
    /// </summary>
    public async Task<int> DeleteEachAsync(
        ExplorerWorkspace workspace,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(paths);
        var ops = workspace.RequireFileOps();
        var touched = new List<string>(paths.Count);
        var deleted = 0;
        try
        {
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                touched.Add(path);
                await ops.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
                deleted++;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new DeleteStoppedException(deleted, exception);
        }
        finally
        {
            if (touched.Count > 0)
            {
                try
                {
                    await workspace.RefreshAffectedPanesAsync([.. touched], CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // What the deleting did or met is what is reported; the panes list again on the next change.
                }
            }
        }

        return deleted;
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
        var previous = await workspace.Undo.CapturePreviousAsync([path], cancellationToken).ConfigureAwait(false);
        var result = await ops.RenameAsync(path, newName, cancellationToken).ConfigureAwait(false);
        await Task.Run(() => workspace.Undo.PushRename(path, result, ops, previous)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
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
        // A move that fails or is cancelled part-way has still moved what it reports as committed. That
        // part gets its Undo step and its refresh like a whole pack, and then the failure is passed on.
        TransferResult[] moved;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? stopped = null;
        try
        {
            moved = await ops.MoveAsync(sources, created, "keep-both", ct: cancellationToken).ConfigureAwait(false);
        }
        catch (TransferOperationException exception)
        {
            moved = exception.Outcome.Committed;
            stopped = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }
        catch (TransferCanceledException exception)
        {
            moved = exception.Committed;
            stopped = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }

        if (stopped is null) cancellationToken.ThrowIfCancellationRequested();
        if (moved.Length == 0 && stopped is not null) stopped.Throw();

        var currentFolder = created;
        var folderRemoved = false;
        // Undo pairs each moved item with where it came from, so both lists hold exactly what moved.
        var currentSources = moved.Select(item => item.Source).ToArray();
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

        await workspace.RefreshAffectedPanesAsync(
            [parentDir, created, .. sources],
            stopped is null ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
        stopped?.Throw();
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
        // The caller can change its selection while the question is open. Use the same paths for
        // validation, planning, cleanup and refresh, even if the caller reuses its list.
        var selection = folders.ToArray();
        if (workspace.FileOps is not { } ops || selection.Length == 0 || PathRules.GetParentPath(selection[0]) is not { } parent)
        {
            return new UnpackOutcome(0, [], 0, 0, 0, false);
        }

        // Folders from a search can lie in different places; their items would have no one place to go.
        if (!PathRules.AllLieDirectlyIn(selection, parent))
        {
            throw new InvalidOperationException(UnpackText.NotInOnePlace);
        }

        if (ArchivePaths.IsInsideArchivePath(selection[0]))
        {
            // Nothing inside an archive is on disk, and the move of exact pairs works on disk only.
            if (selection.Length > 1)
            {
                throw new InvalidOperationException("Several folders inside an archive cannot be unpacked at once.");
            }

            await UnpackFolderInsideArchiveAsync(workspace, ops, selection[0], cancellationToken).ConfigureAwait(false);
            return new UnpackOutcome(1, [], 0, 0, 0, false);
        }

        var plan = await PlanUnpackAsync(workspace.Backend, parent, selection, askAboutCollisions, cancellationToken).ConfigureAwait(false);
        if (plan is null)
        {
            return new UnpackOutcome(selection.Length, selection, 0, 0, 0, true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await ExecuteUnpackAsync(workspace, ops, parent, selection, plan, cancellationToken).ConfigureAwait(false);
    }

    // Only read directory listings and ask about names. A declined plan must leave even empty folders alone.
    private static async Task<UnpackPlan?> PlanUnpackAsync(
        IExplorerBackend backend,
        string parent,
        IReadOnlyList<string> folders,
        Func<UnpackCollisions, Task<UnpackCollisionAnswer?>> askAboutCollisions,
        CancellationToken cancellationToken)
    {
        var listings = new List<UnpackFolderListing>(folders.Count);
        foreach (var folder in folders)
        {
            var inside = await backend.ListDirectoryAsync(folder, cancellationToken: cancellationToken).ConfigureAwait(false);
            listings.Add(new UnpackFolderListing(
                folder,
                [.. inside.Entries.Select(entry => PathRules.Basename(entry.Path))],
                inside.Entries.Where(entry => entry.IsHidden).Select(entry => PathRules.Basename(entry.Path))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)));
        }

        var beside = await backend.ListDirectoryAsync(parent, cancellationToken: cancellationToken).ConfigureAwait(false);
        var namesBeside = beside.Entries.Select(entry => PathRules.Basename(entry.Path)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        // Without a collision no name is made up, and the answer is never looked at.
        var answer = UnpackCollisionAnswer.KeepBothNumbered;
        if (UnpackPlanner.Collisions(listings, namesBeside) is { } collisions)
        {
            if (await askAboutCollisions(collisions).ConfigureAwait(false) is not { } chosen)
            {
                return null;
            }

            answer = chosen;
            cancellationToken.ThrowIfCancellationRequested();
        }

        return UnpackPlanner.Plan(parent, listings, namesBeside, answer);
    }

    private static async Task<UnpackOutcome> ExecuteUnpackAsync(
        ExplorerWorkspace workspace,
        FileOperationService ops,
        string parent,
        IReadOnlyList<string> folders,
        UnpackPlan plan,
        CancellationToken cancellationToken)
    {
        var planned = plan.Moves.Select(move => new UnpackedItem(move.Source, move.Destination)).ToArray();
        var existence = workspace.Undo.Existence;
        var first = await MoveExactlyAsync(ops, planned, out_: true, parent, existence, cancellationToken).ConfigureAwait(false);

        // A folder goes only when nothing is left in it: an item that stayed, for whatever reason, keeps it.
        var removed = new List<string>();
        foreach (var folder in folders)
        {
            if (await RemoveFolderIfEmptyAsync(workspace, ops, folder, CancellationToken.None).ConfigureAwait(false))
            {
                removed.Add(folder);
            }
        }

        var whole = planned.Count(item => item.Out && !first.Failed.Contains(item.Source));
        var outcome = new UnpackOutcome(
            folders.Count,
            [.. folders.Where(folder => !removed.Contains(folder))],
            whole,
            plan.Left.Count,
            // Stopped is not failed: what a cancelled move never reached is not counted as refused.
            first.Cancelled ? first.Failed.Count : planned.Length - whole,
            first.Cancelled,
            first.FailedName,
            first.FailedReason);

        // The step holds each item that moved, even in part, and keeps, item by item, which side it is on. An Undo
        // or a Redo is all or nothing: when one item fails, what moved in that run is moved back, so the step
        // stays where it is on the stack with nothing changed, and can be run again.
        var recorded = planned.Where(item => item.Out).ToArray();
        if (recorded.Length > 0 || removed.Count > 0)
        {
            // Redo may clean up only folders created by the last successful Undo. A folder that
            // stayed behind or was recreated by the user never belongs to that cleanup.
            IReadOnlyList<string> restored = [];
            UndoEntry? entry = null;
            entry = new UndoEntry
            {
                Description = UnpackText.Title(folders.Count),
                Undo = async ct =>
                {
                    // Undo is run from the window's thread: the file system is asked elsewhere, as a slow share
                    // would hold the window up.
                    var (missing, gone) = await Task.Run(() => (
                        removed.Where(folder => existence(folder) == PathExistence.Missing).ToArray(),
                        MarkGone(recorded.Where(item => item.Out), item => item.Destination, existence))).ConfigureAwait(false);
                    var created = new List<string>();
                    foreach (var folder in removed.ToArray())
                    {
                        // A folder of that name that is there again is used as it is.
                        if (missing.Contains(folder))
                        {
                            await ops.CreateFolderAsync(parent, PathRules.Basename(folder), ct).ConfigureAwait(false);
                            created.Add(folder);
                        }

                        removed.Remove(folder);
                    }

                    var moving = recorded.Where(item => item.Out && !item.Gone).ToArray();
                    var back = await MoveExactlyAsync(ops, moving, out_: false, parent, existence, ct).ConfigureAwait(false);
                    if (back.Failure is not null)
                    {
                        await RollBackAsync(ops, moving.Where(item => !item.Out), out_: true, parent, existence).ConfigureAwait(false);
                        foreach (var folder in created)
                        {
                            if (await RemoveFolderIfEmptyAsync(workspace, ops, folder, CancellationToken.None).ConfigureAwait(false))
                            {
                                removed.Add(folder);
                            }
                        }

                        back.ThrowIfIncomplete();
                    }

                    restored = created;
                    entry!.Notice = gone switch
                    {
                        0 => null,
                        1 => "1 item was no longer where the unpack put it.",
                        _ => $"{gone} items were no longer where the unpack put them.",
                    };
                },
                Redo = async ct =>
                {
                    var gone = await Task.Run(() => MarkGone(recorded.Where(item => !item.Out), item => item.Source, existence)).ConfigureAwait(false);
                    var moving = recorded.Where(item => !item.Out && !item.Gone).ToArray();
                    var again = await MoveExactlyAsync(ops, moving, out_: true, parent, existence, ct).ConfigureAwait(false);
                    if (again.Failure is not null)
                    {
                        await RollBackAsync(ops, moving.Where(item => item.Out), out_: false, parent, existence).ConfigureAwait(false);
                        again.ThrowIfIncomplete();
                    }

                    foreach (var folder in restored)
                    {
                        if (!removed.Contains(folder)
                            && await RemoveFolderIfEmptyAsync(workspace, ops, folder, ct).ConfigureAwait(false))
                        {
                            removed.Add(folder);
                        }
                    }

                    entry!.Notice = gone switch
                    {
                        0 => null,
                        1 => "1 item was no longer in its folder.",
                        _ => $"{gone} items were no longer in their folders.",
                    };
                },
            };
            workspace.Undo.Push(entry);
        }

        try
        {
            await workspace.RefreshAffectedPanesAsync([parent, .. folders], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The unpack is done and in the Undo history; a pane that could not be refreshed is refreshed by the
            // watcher, and must not hide what the unpack did.
            System.Diagnostics.Debug.WriteLine($"Unpack: refresh after the move: {exception.Message}");
        }

        return outcome;
    }

    /// <summary>One item of an unpack: where it lives in its folder, where it lives outside, and where it is now.</summary>
    private sealed class UnpackedItem(string source, string destination)
    {
        public string Source { get; } = source;

        public string Destination { get; } = destination;

        /// <summary>The item is out of its folder, at <see cref="Destination"/>.</summary>
        public bool Out { get; set; }

        /// <summary>The item is no longer at either place: an Undo or Redo leaves it alone.</summary>
        public bool Gone { get; set; }
    }

    /// <summary>
    /// Marks the items that are no longer at the place they would move from, and answers how many. Only what the
    /// file system says is missing counts: an item whose check failed (a drive that is not ready, a share that is
    /// offline) may still be there, and is moved, or fails, with the rest.
    /// </summary>
    private static int MarkGone(
        IEnumerable<UnpackedItem> items,
        Func<UnpackedItem, string> from,
        Func<string, PathExistence> existence)
    {
        var gone = 0;
        foreach (var item in items.Where(item => !item.Gone))
        {
            if (existence(from(item)) == PathExistence.Missing)
            {
                item.Gone = true;
                gone++;
            }
        }

        return gone;
    }

    /// <summary>What a move of exact pairs did: the sources it refused, whether it was stopped, and why it is incomplete.</summary>
    private sealed record ExactMove(
        IReadOnlySet<string> Failed,
        bool Cancelled,
        Exception? Failure,
        string? FailedName = null,
        string? FailedReason = null)
    {
        /// <summary>Throws what made the move incomplete, for Undo and Redo, which report it and keep their step.</summary>
        public void ThrowIfIncomplete()
        {
            if (Failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(Failure).Throw();
            }
        }
    }

    /// <summary>
    /// Moves the items to the other side in one request: out of their folders to their destinations with
    /// <paramref name="out_"/>, back into them otherwise. Each item goes to exactly the path given, with
    /// "create-only": a path that is taken is never replaced, merged into or taken for the item, and that item
    /// fails by itself. Items that are gone are left out. Each item that moved, even in part, is marked on its
    /// new side; a transfer that failed for some items or was stopped still marks the ones that moved.
    /// </summary>
    private static async Task<ExactMove> MoveExactlyAsync(
        FileOperationService ops,
        IEnumerable<UnpackedItem> items,
        bool out_,
        string folder,
        Func<string, PathExistence> existence,
        CancellationToken cancellationToken)
    {
        var moving = items.Where(item => !item.Gone).ToArray();
        if (moving.Length == 0)
        {
            return new ExactMove(new HashSet<string>(), false, null);
        }

        var requests = moving
            .Select(item => new TransferItemRequest
            {
                Source = out_ ? item.Source : item.Destination,
                Destination = out_ ? item.Destination : item.Source,
                Action = "create-only",
            })
            .ToArray();
        TransferResult[] committed;
        TransferFailure[] failed = [];
        var cancelled = false;
        Exception? failure = null;
        try
        {
            committed = await ops.MoveItemsAsync(requests, folder, ct: cancellationToken).ConfigureAwait(false);
        }
        catch (TransferOperationException exception)
        {
            (committed, failed, failure) = (exception.Outcome.Committed, exception.Outcome.Failed, exception);
        }
        catch (TransferCanceledException exception)
        {
            (committed, cancelled, failure) = (exception.Committed, true, exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The service stopped answering (it crashed, its pipe broke) and said nothing of what moved: what did
            // is found on disk, where it is at its new place and no longer at its old one.
            foreach (var item in moving)
            {
                var (to, from) = out_ ? (item.Destination, item.Source) : (item.Source, item.Destination);
                if (existence(to) == PathExistence.Exists && existence(from) == PathExistence.Missing)
                {
                    item.Out = out_;
                }
            }

            return new ExactMove(new HashSet<string>(), false, exception, null, exception.Message);
        }

        var moved = committed.Select(result => result.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in moving)
        {
            if (moved.Contains(out_ ? item.Source : item.Destination))
            {
                item.Out = out_;
            }
        }

        var refused = failed.Select(item => item.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return failed.Length == 0
            ? new ExactMove(refused, cancelled, failure)
            : new ExactMove(refused, cancelled, failure, PathRules.Basename(failed[0].Source), failed[0].Error);
    }

    /// <summary>
    /// Moves back what an Undo or a Redo moved before one of its items failed, so that the step changes nothing.
    /// What cannot be moved back stays where it is, and the record says so: the failure that is reported is the
    /// one of the Undo or Redo itself.
    /// </summary>
    private static async Task RollBackAsync(
        FileOperationService ops,
        IEnumerable<UnpackedItem> items,
        bool out_,
        string folder,
        Func<string, PathExistence> existence)
    {
        try
        {
            await MoveExactlyAsync(ops, items, out_, folder, existence, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Unpack: moving back after a failed step: {exception.Message}");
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
