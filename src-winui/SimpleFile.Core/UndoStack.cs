using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed class UndoEntry
{
    public required string Description { get; init; }
    public required Func<CancellationToken, Task> Undo { get; init; }
    public required Func<CancellationToken, Task> Redo { get; init; }

    /// <summary>
    /// What the last run of <see cref="Undo"/> or <see cref="Redo"/> left out, in a sentence for the status line;
    /// null when it did everything.
    /// </summary>
    public string? Notice { get; set; }
    internal Action<Func<string, string, string>>? VisitRevisions { get; init; }
}

/// <summary>
/// File operation undo stack matching the README Ctrl+Z/Ctrl+Y contract.
/// </summary>
public sealed partial class UndoStack
{
    private readonly Stack<UndoEntry> _undo = new();
    private readonly Stack<UndoEntry> _redo = new();

    // An Undo runs its file work off the UI thread and comes back on any thread, while the UI thread records the
    // actions that finish meanwhile: the two stacks are only touched under this lock.
    private readonly object _gate = new();

    // How many actions were recorded. An Undo or a Redo that was at work while one was recorded sees it changed.
    private long _recorded;

    // How many entries below the running Undo still remain. Drops can remove older or newer actions.
    private int _remainingOlder;

    private static string Items(int count) => count == 1 ? "1 item" : $"{count} items";

    /// <summary>How Undo and Redo check whether a path is there; tests give their own.</summary>
    internal Func<string, PathExistence> Existence { get; init; } = NativePath.Existence;

    /// <summary>
    /// Whether the file system says nothing is at <paramref name="path"/>. A check that fails (access denied, a
    /// share that is offline) is not "missing": the item may still be there.
    /// </summary>
    private bool Missing(string path) => Existence(path) == PathExistence.Missing;

    public bool CanUndo { get { lock (_gate) return _undo.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0; } }
    /// <summary>The entry Undo would run next.</summary>
    public UndoEntry? NextUndo { get { lock (_gate) return _undo.Count > 0 ? _undo.Peek() : null; } }
    public string? NextUndoDescription => NextUndo?.Description;
    public string? NextRedoDescription { get { lock (_gate) return _redo.Count > 0 ? _redo.Peek().Description : null; } }
    /// <summary>What the last Undo or Redo that succeeded left out (<see cref="UndoEntry.Notice"/>); null when nothing.</summary>
    public string? LastNotice { get; private set; }
    public IReadOnlyList<string> History => Entries.Select(entry => entry.Description).ToList();
    public IReadOnlyList<UndoEntry> Entries { get { lock (_gate) return _undo.Reverse().ToList(); } }

    /// <summary>
    /// Records an action that was just done. Nothing that was undone before it can be redone after it, so what
    /// could be redone is cleared, and an Undo or Redo that is at work right now adds nothing to it either.
    /// </summary>
    public void Push(UndoEntry entry)
    {
        lock (_gate)
        {
            _undo.Push(entry);
            _redo.Clear();
            _recorded++;
        }
    }

    /// <summary>
    /// Removes the entry that Undo would run next, without running it, and returns its description. For an
    /// entry that cannot be undone any more: it would otherwise stand before every older entry for good.
    /// What can be redone stays.
    /// </summary>
    public string? DropNextUndo()
    {
        lock (_gate) return PopUndoLocked(null)?.Description;
    }

    internal bool DropIfCurrent(UndoEntry expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (_gate) return PopUndoLocked(expected) is not null;
    }

    // Push can run even while we own _replay. Match the entry and pop under the same lock.
    private UndoEntry? PopUndoLocked(UndoEntry? expected)
    {
        if (_undo.Count == 0 || (expected is not null && !ReferenceEquals(_undo.Peek(), expected)))
            return null;

        var entry = _undo.Pop();
        _remainingOlder = Math.Min(_remainingOlder, _undo.Count);
        return entry;
    }

    public void PushCopy(IReadOnlyList<TransferResult> transferred, FileOperationService ops)
    {
        if (transferred.Any(item => item.Changes is not null))
        {
            var entry = MergeTransferUndo.Create(transferred, ops, move: false, Existence);
            if (entry is not null) Push(entry);
            return;
        }

        var items = transferred.ToArray();
        var currentDestinations = items.Select(item => item.Destination).ToArray();
        var revisions = items.Select(item => item.Revision ?? FileRevision.Read(item.Destination)).ToArray();
        var recycle = new string?[items.Length];
        // The copies that are gone: removed by an Undo, or missing when it ran. Redo makes each of them again.
        var removed = new bool[items.Length];
        Push(new UndoEntry
        {
            VisitRevisions = change => Visit(currentDestinations, revisions, change),
            Description = $"Copy {Items(items.Length)}",
            Undo = async ct =>
            {
                foreach (var batch in Enumerable.Range(0, items.Length).Where(i => !removed[i]).Chunk(128))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var index in batch)
                    {
                        var path = currentDestinations[index];
                        if (Missing(path)) removed[index] = true;
                        else FileRevision.Require(path, revisions[index]);
                    }
                    var pending = batch.Where(index => !removed[index]).ToArray();
                    if (pending.Length == 0) continue;
                    try
                    {
                        var paths = await ops.TrashAsync(pending.Select(index => currentDestinations[index]).ToArray(), ct)
                            .ConfigureAwait(false);
                        for (var i = 0; i < pending.Length; i++)
                        {
                            var index = pending[i];
                            removed[index] = true;
                            recycle[index] = paths.Length == pending.Length ? paths[i] : null;
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // Only a definite absence counts. Unknown includes an offline share.
                        foreach (var index in pending) removed[index] = Missing(currentDestinations[index]);
                        if (pending.Any(index => !removed[index])) throw;
                    }
                }
            },
            Redo = async ct =>
            {
                using var returned = new ReturnedItems(this);
                for (var index = 0; index < items.Length; index++)
                {
                    // A copy an Undo that failed left in place is still there.
                    if (!removed[index])
                    {
                        continue;
                    }

                    var item = items[index];
                    var parent = PathRules.GetParentPath(item.Destination) ?? item.Destination;
                    string? recreated;
                    if (recycle[index] is { Length: > 0 } original && !Missing(original))
                    {
                        var restored = await ops.RestoreRecycleBinAsync([original], ct).ConfigureAwait(false);
                        recreated = restored.Single();
                    }
                    else
                    {
                        recreated = await ops.CopyEntryResolvedAsync(item.Source, parent, "rename", ct).ConfigureAwait(false);
                    }
                    recycle[index] = null;
                    if (!string.IsNullOrEmpty(recreated))
                    {
                        currentDestinations[index] = recreated;
                    }

                    var stamp = FileRevision.Read(currentDestinations[index]);
                    returned.Add(currentDestinations[index], revisions[index], stamp);
                    revisions[index] = stamp;
                    removed[index] = false;
                }
            },
        });
    }

    /// <summary>
    /// Refuses to undo a create when the path names something else by now. <paramref name="identity"/> is what
    /// the file service said of the created item (null where the drive cannot tell files apart: there is then
    /// nothing to go by, as before). A path that is gone, or cannot be asked about, is not refused here: the
    /// recycle that follows says so itself.
    /// </summary>
    private static async Task RefuseAnotherItemAsync(FileOperationService ops, string path, string? identity, CancellationToken ct)
    {
        if (identity is null)
        {
            return;
        }

        var now = await ops.GetFileIdentityAsync(path, ct).ConfigureAwait(false);
        if (now is not null && !string.Equals(now, identity, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{PathRules.Basename(path)} is not the file that was created: another one has its name now. It was left where it is.");
        }
    }

    /// <param name="identity">
    /// What the file service said of the created item right after it was made
    /// (<see cref="FileOperationService.GetFileIdentityAsync"/>), or null.
    /// </param>
    public void PushCreate(
        string parentPath,
        string name,
        string createdPath,
        bool isDirectory,
        FileOperationService ops,
        string? identity = null,
        string? capturedRevision = null,
        string? contentAction = null)
    {
        var currentPath = createdPath;
        var revision = capturedRevision ?? FileRevision.Read(createdPath);
        string? recyclePath = null;
        Push(new UndoEntry
        {
            VisitRevisions = change => revision = change(currentPath, revision),
            Description = contentAction != null ? $"{contentAction} · {name}" : isDirectory ? "Create folder" : "Create file",
            Undo = async ct =>
            {
                await RefuseAnotherItemAsync(ops, currentPath, identity, ct).ConfigureAwait(false);
                if (!Missing(currentPath))
                {
                    if (isDirectory) FileRevision.RequireEmptyFolder(currentPath, revision);
                    else FileRevision.Require(currentPath, revision);
                }
                try
                {
                    var recyclePaths = await ops.TrashAsync([currentPath], ct).ConfigureAwait(false);
                    recyclePath = recyclePaths.FirstOrDefault();
                }
                catch (Exception exception) when (exception is not OperationCanceledException
                    && Missing(currentPath))
                {
                    // Gone by now: there is nothing to remove, and Redo creates it again.
                    recyclePath = null;
                }
            },
            Redo = async ct =>
            {
                if (!string.IsNullOrEmpty(recyclePath))
                {
                    var restored = await ops.RestoreRecycleBinAsync([recyclePath], ct).ConfigureAwait(false);
                    currentPath = restored.FirstOrDefault() ?? currentPath;
                    recyclePath = null;
                    // Restored by a rename it is the same item; restored by a copy it is a new one.
                    var stamp = FileRevision.Read(currentPath);
                    using var returned = new ReturnedItems(this);
                    returned.Add(currentPath, revision, stamp);
                    revision = stamp;
                    identity = await ops.GetFileIdentityAsync(currentPath, ct).ConfigureAwait(false);
                    return;
                }

                if (contentAction != null)
                    throw new IOException("Cannot restore this file without its Recycle Bin entry. Create it again from the original source.");

                currentPath = isDirectory
                    ? await ops.CreateFolderAsync(parentPath, name, ct).ConfigureAwait(false)
                    : await ops.CreateFileAsync(parentPath, name, ct).ConfigureAwait(false);
                revision = FileRevision.Read(currentPath);
                // Made anew: it is another file than the first.
                identity = await ops.GetFileIdentityAsync(currentPath, ct).ConfigureAwait(false);
            },
        });
    }

    /// <summary>One made link while its batch is undone and redone.</summary>
    private sealed class MadeLink(LinkRequest request, string path, string? identity)
    {
        public LinkRequest Request { get; } = request;
        public string Path { get; set; } = path;
        public string? Identity { get; set; } = identity;
        public string? RecyclePath { get; set; }
        public bool Removed { get; set; }
    }

    /// <summary>
    /// The links of one paste or one dialog as one entry. Undo checks each name's identity and sends the link to the
    /// Recycle Bin, which removes the link and never its target; a name that holds another item by now is left, and
    /// the entry's notice says so. Redo brings each removed link back from the Recycle Bin, or makes it again.
    /// </summary>
    public void PushCreateLinks(IReadOnlyList<LinkMade> made, FileOperationService ops)
    {
        ArgumentNullException.ThrowIfNull(made);
        ArgumentNullException.ThrowIfNull(ops);
        if (made.Count == 0)
        {
            return;
        }

        var links = made.Select(link => new MadeLink(link.Request, link.Path, link.Identity)).ToList();
        UndoEntry? self = null;
        var entry = new UndoEntry
        {
            Description = links.Count == 1 ? "Create link" : $"Create {links.Count} links",
            Undo = async ct =>
            {
                var left = new List<string>();
                foreach (var link in links)
                {
                    link.Removed = false;
                    link.RecyclePath = null;
                    try
                    {
                        await RefuseAnotherItemAsync(ops, link.Path, link.Identity, ct).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        left.Add(PathRules.Basename(link.Path));
                        continue;
                    }

                    try
                    {
                        var recyclePaths = await ops.TrashAsync([link.Path], ct).ConfigureAwait(false);
                        link.RecyclePath = recyclePaths.FirstOrDefault();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException && Missing(link.Path))
                    {
                        // Gone by now: nothing to remove, and Redo makes it again.
                    }

                    link.Removed = true;
                }

                if (left.Count > 0 && self is not null)
                {
                    self.Notice = left.Count == 1
                        ? $"{left[0]} was left where it is: another item has its name now."
                        : $"{left.Count} names were left where they are: other items have them now.";
                }
            },
            Redo = async ct =>
            {
                foreach (var link in links.Where(link => link.Removed))
                {
                    if (!string.IsNullOrEmpty(link.RecyclePath))
                    {
                        var restored = await ops.RestoreRecycleBinAsync([link.RecyclePath], ct).ConfigureAwait(false);
                        link.Path = restored.FirstOrDefault() ?? link.Path;
                    }
                    else
                    {
                        var again = await ops.CreateLinkAsync(link.Request.Kind, link.Request.Target, link.Path, ct).ConfigureAwait(false);
                        link.Path = again.Path;
                    }

                    link.Identity = await ops.GetFileIdentityAsync(link.Path, ct).ConfigureAwait(false);
                    link.Removed = false;
                    link.RecyclePath = null;
                }
            },
        };
        self = entry;
        Push(entry);
    }

    public void PushCreateShortcut(
        string parentPath,
        string name,
        string targetPath,
        string? arguments,
        string? workingDirectory,
        string? iconPath,
        string createdPath,
        FileOperationService ops,
        string? identity = null)
    {
        var currentPath = createdPath;
        string? recyclePath = null;
        Push(new UndoEntry
        {
            Description = "Create shortcut",
            Undo = async ct =>
            {
                await RefuseAnotherItemAsync(ops, currentPath, identity, ct).ConfigureAwait(false);
                try
                {
                    var recyclePaths = await ops.TrashAsync([currentPath], ct).ConfigureAwait(false);
                    recyclePath = recyclePaths.FirstOrDefault();
                }
                catch (Exception exception) when (exception is not OperationCanceledException
                    && Missing(currentPath))
                {
                    // Gone by now: there is nothing to remove, and Redo creates it again.
                    recyclePath = null;
                }
            },
            Redo = async ct =>
            {
                if (!string.IsNullOrEmpty(recyclePath))
                {
                    var restored = await ops.RestoreRecycleBinAsync([recyclePath], ct).ConfigureAwait(false);
                    currentPath = restored.FirstOrDefault() ?? currentPath;
                    recyclePath = null;
                    // Restored by a rename it is the same item; restored by a copy it is a new one.
                    identity = await ops.GetFileIdentityAsync(currentPath, ct).ConfigureAwait(false);
                    return;
                }

                currentPath = await ops.CreateShortcutAsync(
                    parentPath,
                    name,
                    targetPath,
                    arguments,
                    workingDirectory,
                    iconPath,
                    ct).ConfigureAwait(false);
                identity = await ops.GetFileIdentityAsync(currentPath, ct).ConfigureAwait(false);
            },
        });
    }

    public void PushMove(IReadOnlyList<TransferResult> transferred, FileOperationService ops,
        IReadOnlyDictionary<string, string>? previous = null)
    {
        if (transferred.Any(item => item.Changes is not null))
        {
            var entry = MergeTransferUndo.Create(transferred, ops, move: true, Existence);
            if (entry is not null) Push(entry);
            return;
        }

        var items = transferred.ToArray();
        var revisions = items.Select(item => item.Revision ?? FileRevision.Read(item.Destination)).ToArray();
        var currentSources = items.Select(item => item.Source).ToArray();
        var inverse = items.Select(item => previous?.GetValueOrDefault(item.Source)).ToArray();
        var currentDestinations = items.Select(item => item.Destination).ToArray();
        // Per-item bookkeeping lets a failed undo be retried for the items still in place
        // instead of failing forever on the ones already restored.
        var restored = new bool[items.Length];
        // Items that were no longer at their destination when Undo ran: Undo and Redo leave them alone.
        var gone = new bool[items.Length];
        Push(new UndoEntry
        {
            VisitRevisions = change =>
            {
                for (var i = 0; i < items.Length; i++)
                    revisions[i] = change(restored[i] ? currentSources[i] : currentDestinations[i], revisions[i]);
            },
            Description = $"Move {Items(items.Length)}",
            Undo = async ct =>
            {
                using var returned = new ReturnedItems(this);
                for (var index = items.Length - 1; index >= 0; index--)
                {
                    if (restored[index] || gone[index])
                    {
                        continue;
                    }

                    var originalSource = items[index].Source;
                    var parent = PathRules.GetParentPath(originalSource);
                    if (parent is null)
                    {
                        restored[index] = true;
                        continue;
                    }

                    string movedBack;
                    try
                    {
                        FileRevision.Require(currentDestinations[index], revisions[index]);
                        movedBack = await ops.MoveEntryResolvedAsync(currentDestinations[index], parent, "rename", ct).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException
                        && Missing(currentDestinations[index]))
                    {
                        // No longer where the move put it: there is nothing to move back.
                        gone[index] = true;
                        continue;
                    }

                    var desiredName = PathRules.Basename(originalSource);
                    if (!string.IsNullOrEmpty(movedBack)
                        && !string.Equals(PathRules.Basename(movedBack), desiredName, StringComparison.Ordinal))
                    {
                        try
                        {
                            var renamed = await ops.RenameAsync(movedBack, desiredName, ct).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(renamed))
                            {
                                movedBack = renamed;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Keep the non-colliding name if originalSource is now occupied,
                            // and record it so Redo moves the restored item.
                        }
                    }

                    if (!string.IsNullOrEmpty(movedBack))
                    {
                        var stamp = FileRevision.Read(movedBack);
                        if (currentSources[index] == movedBack) returned.Add(movedBack, inverse[index], stamp);
                        currentSources[index] = movedBack;
                        inverse[index] = revisions[index];
                        revisions[index] = stamp;
                    }

                    restored[index] = true;
                }
            },
            Redo = async ct =>
            {
                using var returned = new ReturnedItems(this);
                for (var index = 0; index < items.Length; index++)
                {
                    if (!restored[index])
                    {
                        continue;
                    }

                    var item = items[index];
                    var parent = PathRules.GetParentPath(item.Destination) ?? item.Destination;
                    FileRevision.Require(currentSources[index], revisions[index]);
                    var movedAgain = await ops.MoveEntryResolvedAsync(currentSources[index], parent, "rename", ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(movedAgain))
                    {
                        var stamp = FileRevision.Read(movedAgain);
                        if (currentDestinations[index] == movedAgain) returned.Add(movedAgain, inverse[index], stamp);
                        currentDestinations[index] = movedAgain;
                        inverse[index] = revisions[index];
                        revisions[index] = stamp;
                    }

                    restored[index] = false;
                }
            },
        });
    }

    public void PushRename(string originalPath, string renamedPath, FileOperationService ops,
        IReadOnlyDictionary<string, string>? previous = null)
    {
        PushRename([originalPath], [renamedPath], ops, previous);
    }

    public void PushRename(
        IReadOnlyList<string> originalPaths,
        IReadOnlyList<string> renamedPaths,
        FileOperationService ops,
        IReadOnlyDictionary<string, string>? previous = null)
    {
        var originals = originalPaths.ToArray();
        var renamed = renamedPaths.ToArray();
        if (originals.Length == 0 || originals.Length != renamed.Length)
        {
            return;
        }

        var currentPaths = renamed.ToArray();
        var revisions = currentPaths.Select(FileRevision.Read).ToArray();
        string?[] inverse = originals.Select(path => previous?.GetValueOrDefault(path)).ToArray();
        Push(new UndoEntry
        {
            Description = $"Rename {Items(originals.Length)}",
            VisitRevisions = change => Visit(currentPaths, revisions, change),
            Undo = ct => RenameToAsync(originals, ct),
            Redo = ct => RenameToAsync(renamed, ct),
        });

        async Task RenameToAsync(string[] targets, CancellationToken ct)
        {
            CheckBatch(currentPaths, revisions);
            var names = targets.Select(PathRules.Basename).ToArray();
            currentPaths = await RenameAllAsync(currentPaths, names, revisions, ops, ct).ConfigureAwait(false);
            var fresh = currentPaths.Select(FileRevision.Read).ToArray();
            using var returned = new ReturnedItems(this);
            for (var i = 0; i < Math.Min(currentPaths.Length, inverse.Length); i++)
                if (currentPaths[i] == targets[i]) returned.Add(currentPaths[i], inverse[i], fresh[i]);
            inverse = revisions;
            revisions = fresh;
        }
    }

    public void PushTrash(
        IReadOnlyList<string> originalPaths,
        IReadOnlyList<string> recycleBinPaths,
        FileOperationService ops,
        IReadOnlyDictionary<string, string>? previous = null)
    {
        var currentPaths = originalPaths.ToArray();
        var recyclePaths = recycleBinPaths.ToArray();
        string[] revisions = [];
        var beforeTrash = currentPaths.Select(path => previous?.GetValueOrDefault(path)).ToArray();
        if (currentPaths.Length == 0 || recyclePaths.Length != currentPaths.Length)
        {
            return;
        }

        Push(new UndoEntry
        {
            Description = $"Move to Recycle Bin {Items(currentPaths.Length)}",
            VisitRevisions = change => Visit(currentPaths, revisions, change),
            Undo = async ct =>
            {
                var original = currentPaths;
                currentPaths = await ops.RestoreRecycleBinAsync(recyclePaths, ct).ConfigureAwait(false);
                revisions = currentPaths.Select(FileRevision.Read).ToArray();
                using var returned = new ReturnedItems(this);
                for (var i = 0; i < Math.Min(original.Length, currentPaths.Length); i++)
                    if (original[i] == currentPaths[i]) returned.Add(currentPaths[i], beforeTrash[i], revisions[i]);
            },
            Redo = async ct =>
            {
                CheckBatch(currentPaths, revisions);
                recyclePaths = await ops.TrashAsync(currentPaths, ct).ConfigureAwait(false);
                beforeTrash = revisions;
                if (recyclePaths.Length != currentPaths.Length)
                {
                    throw new InvalidOperationException("Redo could not locate the Recycle Bin items.");
                }
            },
        });
    }

    private void CheckBatch(string[] paths, string[] revisions)
    {
        if (paths.Length != revisions.Length) throw new IOException("The set of items changed.");
        for (var index = 0; index < paths.Length; index++)
            if (revisions[index].Length != 0 || !Missing(paths[index]))
                FileRevision.Require(paths[index], revisions[index]);
    }

    private static async Task<string[]> RenameAllAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> newNames,
        IReadOnlyList<string> revisions,
        FileOperationService ops,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 1)
        {
            return
            [
                await ops.RenameAsync(paths[0], newNames[0], cancellationToken).ConfigureAwait(false),
            ];
        }

        var requests = paths.Select((path, index) => new RenameRequest
        {
            Path = path,
            NewName = newNames[index],
            ReviewedRevision = revisions[index] is { Length: > 0 } stamp ? stamp : null,
        }).ToArray();
        return await ops.BatchRenameAsync(requests, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> UndoOneAsync(UndoEntry? expected, CancellationToken cancellationToken)
    {
        UndoEntry entry;
        long recorded;
        lock (_gate)
        {
            if (PopUndoLocked(expected) is not { } selected) return false;
            entry = selected;
            _remainingOlder = _undo.Count;
            recorded = _recorded;
        }

        LastNotice = null;
        entry.Notice = null;
        try
        {
            await entry.Undo(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                // Not undone: it is still to undo, below the actions that were recorded while it was tried.
                var since = new Stack<UndoEntry>();
                while (_undo.Count > _remainingOlder)
                {
                    since.Push(_undo.Pop());
                }

                _undo.Push(entry);
                while (since.Count > 0)
                {
                    _undo.Push(since.Pop());
                }
            }

            throw;
        }

        LastNotice = entry.Notice;
        lock (_gate)
        {
            // An action recorded meanwhile cleared what can be redone. This entry was undone before that action:
            // redone after it, it would be done over a state it was never done in.
            if (_recorded == recorded)
            {
                _redo.Push(entry);
            }
        }
        return true;
    }

    private async Task RedoOneAsync(CancellationToken cancellationToken)
    {
        UndoEntry entry;
        long recorded;
        lock (_gate)
        {
            if (_redo.Count == 0)
            {
                return;
            }

            entry = _redo.Pop();
            recorded = _recorded;
        }

        LastNotice = null;
        entry.Notice = null;
        try
        {
            await entry.Redo(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                // Not redone. It is offered again only while nothing was recorded since.
                if (_recorded == recorded)
                {
                    _redo.Push(entry);
                }
            }

            throw;
        }

        LastNotice = entry.Notice;
        lock (_gate)
        {
            // Done again, last of all: it is the next to undo.
            _undo.Push(entry);
        }
    }
}
