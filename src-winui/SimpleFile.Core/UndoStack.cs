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
}

/// <summary>
/// File operation undo stack matching the README Ctrl+Z/Ctrl+Y contract.
/// </summary>
public sealed class UndoStack
{
    private readonly Stack<UndoEntry> _undo = new();
    private readonly Stack<UndoEntry> _redo = new();

    // An Undo runs its file work off the UI thread and comes back on any thread, while the UI thread records the
    // actions that finish meanwhile: the two stacks are only touched under this lock.
    private readonly object _gate = new();

    // How many actions were recorded. An Undo or a Redo that was at work while one was recorded sees it changed.
    private long _recorded;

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
        lock (_gate)
        {
            return _undo.Count > 0 ? _undo.Pop().Description : null;
        }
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
        // The copies that are gone: removed by an Undo, or missing when it ran. Redo makes each of them again.
        var removed = new bool[items.Length];
        Push(new UndoEntry
        {
            Description = $"Copy {Items(items.Length)}",
            Undo = async ct =>
            {
                var pending = Enumerable.Range(0, items.Length).Where(index => !removed[index]).ToArray();
                if (pending.Length == 0)
                {
                    return;
                }

                try
                {
                    await ops.TrashAsync(pending.Select(index => currentDestinations[index]).ToArray(), ct)
                        .ConfigureAwait(false);
                    foreach (var index in pending)
                    {
                        removed[index] = true;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The service goes on past a copy it cannot remove. A copy that is missing by now needs
                    // nothing more; asked for again, it would fail this step every time. One that could not be
                    // checked may still be there.
                    foreach (var index in pending)
                    {
                        removed[index] = Missing(currentDestinations[index]);
                    }

                    if (pending.All(index => removed[index]))
                    {
                        return;
                    }

                    throw;
                }
            },
            Redo = async ct =>
            {
                for (var index = 0; index < items.Length; index++)
                {
                    // A copy an Undo that failed left in place is still there.
                    if (!removed[index])
                    {
                        continue;
                    }

                    var item = items[index];
                    var parent = PathRules.GetParentPath(item.Destination) ?? item.Destination;
                    var recreated = await ops.CopyEntryResolvedAsync(item.Source, parent, "rename", ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(recreated))
                    {
                        currentDestinations[index] = recreated;
                    }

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
        string? identity = null)
    {
        var currentPath = createdPath;
        string? recyclePath = null;
        Push(new UndoEntry
        {
            Description = isDirectory ? "Create folder" : "Create file",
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

                currentPath = isDirectory
                    ? await ops.CreateFolderAsync(parentPath, name, ct).ConfigureAwait(false)
                    : await ops.CreateFileAsync(parentPath, name, ct).ConfigureAwait(false);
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

    public void PushMove(IReadOnlyList<TransferResult> transferred, FileOperationService ops)
    {
        if (transferred.Any(item => item.Changes is not null))
        {
            var entry = MergeTransferUndo.Create(transferred, ops, move: true, Existence);
            if (entry is not null) Push(entry);
            return;
        }

        var items = transferred.ToArray();
        var currentSources = items.Select(item => item.Source).ToArray();
        var currentDestinations = items.Select(item => item.Destination).ToArray();
        // Per-item bookkeeping lets a failed undo be retried for the items still in place
        // instead of failing forever on the ones already restored.
        var restored = new bool[items.Length];
        // Items that were no longer at their destination when Undo ran: Undo and Redo leave them alone.
        var gone = new bool[items.Length];
        Push(new UndoEntry
        {
            Description = $"Move {Items(items.Length)}",
            Undo = async ct =>
            {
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
                        currentSources[index] = movedBack;
                    }

                    restored[index] = true;
                }
            },
            Redo = async ct =>
            {
                for (var index = 0; index < items.Length; index++)
                {
                    if (!restored[index])
                    {
                        continue;
                    }

                    var item = items[index];
                    var parent = PathRules.GetParentPath(item.Destination) ?? item.Destination;
                    var movedAgain = await ops.MoveEntryResolvedAsync(currentSources[index], parent, "rename", ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(movedAgain))
                    {
                        currentDestinations[index] = movedAgain;
                    }

                    restored[index] = false;
                }
            },
        });
    }

    public void PushRename(string originalPath, string renamedPath, FileOperationService ops)
    {
        PushRename([originalPath], [renamedPath], ops);
    }

    public void PushRename(
        IReadOnlyList<string> originalPaths,
        IReadOnlyList<string> renamedPaths,
        FileOperationService ops)
    {
        var originals = originalPaths.ToArray();
        var renamed = renamedPaths.ToArray();
        if (originals.Length == 0 || originals.Length != renamed.Length)
        {
            return;
        }

        var currentPaths = renamed.ToArray();
        Push(new UndoEntry
        {
            Description = $"Rename {Items(originals.Length)}",
            Undo = async ct =>
            {
                currentPaths = await RenameAllAsync(
                    currentPaths,
                    originals.Select(PathRules.Basename).ToArray(),
                    ops,
                    ct).ConfigureAwait(false);
            },
            Redo = async ct =>
            {
                currentPaths = await RenameAllAsync(
                    currentPaths,
                    renamed.Select(PathRules.Basename).ToArray(),
                    ops,
                    ct).ConfigureAwait(false);
            },
        });
    }

    public void PushTrash(
        IReadOnlyList<string> originalPaths,
        IReadOnlyList<string> recycleBinPaths,
        FileOperationService ops)
    {
        var currentPaths = originalPaths.ToArray();
        var recyclePaths = recycleBinPaths.ToArray();
        if (currentPaths.Length == 0 || recyclePaths.Length != currentPaths.Length)
        {
            return;
        }

        Push(new UndoEntry
        {
            Description = $"Move to Recycle Bin {Items(currentPaths.Length)}",
            Undo = async ct =>
            {
                currentPaths = await ops.RestoreRecycleBinAsync(recyclePaths, ct).ConfigureAwait(false);
            },
            Redo = async ct =>
            {
                recyclePaths = await ops.TrashAsync(currentPaths, ct).ConfigureAwait(false);
                if (recyclePaths.Length != currentPaths.Length)
                {
                    throw new InvalidOperationException("Redo could not locate the Recycle Bin items.");
                }
            },
        });
    }

    private static async Task<string[]> RenameAllAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> newNames,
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
        }).ToArray();
        return await ops.BatchRenameAsync(requests, cancellationToken).ConfigureAwait(false);
    }

    public async Task UndoAsync(CancellationToken cancellationToken = default)
    {
        UndoEntry entry;
        long recorded;
        lock (_gate)
        {
            if (_undo.Count == 0)
            {
                return;
            }

            entry = _undo.Pop();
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
                for (var newer = _recorded - recorded; newer > 0 && _undo.Count > 0; newer--)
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
    }

    public async Task RedoAsync(CancellationToken cancellationToken = default)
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
