using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class ExplorerWorkspace
{
    public ClipboardHistory ClipboardHistory => _operationLog.ClipboardHistory;
    public List<OperationRecord> OperationLog => _operationLog.Entries;

    public string SuggestedNameForNewItem(NewItemTemplate template, PaneId? pane = null) =>
        _fileOpsController.SuggestedNameForNewItem(this, template, pane);

    public string SuggestedShortcutNameForTarget(string targetPath, PaneId? pane = null) =>
        _fileOpsController.SuggestedShortcutNameForTarget(this, targetPath, pane);

    public Task<string> CreateNewItemInCurrentPaneAsync(
        NewItemTemplate template,
        CancellationToken cancellationToken = default) =>
        _fileOpsController.CreateNewItemInCurrentPaneAsync(this, template, cancellationToken);

    public Task<string> CreateFolderInCurrentPaneAsync(string name, CancellationToken cancellationToken = default) =>
        _fileOpsController.CreateEntryInCurrentPaneAsync(this, name, isDirectory: true, cancellationToken);

    public Task<string> CreateFileInCurrentPaneAsync(string name, CancellationToken cancellationToken = default) =>
        _fileOpsController.CreateEntryInCurrentPaneAsync(this, name, isDirectory: false, cancellationToken);

    /// <summary>
    /// Makes each link on its own, so one that is refused does not stop the rest; the links made are one Undo entry,
    /// and the pane shows them selected.
    /// </summary>
    public Task<LinksOutcome> CreateLinksAsync(
        PaneId pane,
        IReadOnlyList<LinkRequest> requests,
        CancellationToken cancellationToken = default) =>
        _fileOpsController.CreateLinksAsync(this, pane, requests, cancellationToken);

    public Task<string> CreateShortcutInCurrentPaneAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default) =>
        _fileOpsController.CreateShortcutInCurrentPaneAsync(
            this,
            name,
            targetPath,
            arguments,
            workingDirectory,
            iconPath,
            cancellationToken);

    public Task TrashSelectedAsync(string[] selectedPaths, CancellationToken cancellationToken = default) =>
        _fileOpsController.TrashSelectedAsync(this, selectedPaths, cancellationToken);

    internal async Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await RequireFileOps().DeleteArchiveMembersAsync(paths, ct).ConfigureAwait(false);
        }
        finally
        {
            // A ZIP can have successfully removed entries alongside a missing one.
            await RefreshAffectedPanesAsync(paths, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal Task<int> RemoveCleanupFileAsync(CleanupSelection review, bool permanent, CancellationToken token) =>
        _fileOpsController.RemoveCleanupFileAsync(this, review, permanent, token);

    internal Task<int> RemoveDuplicatesAsync(DuplicateGroupToCheck[] groups, bool permanent, CancellationToken token) =>
        _fileOpsController.RemoveDuplicatesAsync(this, groups, permanent, token);

    public Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken cancellationToken = default) =>
        _fileOpsController.RestoreRecycleBinAsync(this, paths, cancellationToken);

    /// <summary>Restores each item, and answers with what came back and what did not; see the controller.</summary>
    public Task<RecycleBinRestoreOutcome> RestoreRecycleBinEachAsync(string[] paths, CancellationToken cancellationToken = default) =>
        _fileOpsController.RestoreRecycleBinEachAsync(this, paths, cancellationToken);

    public Task EmptyRecycleBinAsync(CancellationToken cancellationToken = default) =>
        _fileOpsController.EmptyRecycleBinAsync(this, cancellationToken);

    public Task DeleteSelectedAsync(string path, CancellationToken cancellationToken = default) =>
        _fileOpsController.DeleteSelectedAsync(this, path, cancellationToken);

    /// <summary>Deletes several items for good with one refresh of the panes; see the controller.</summary>
    public Task<int> DeleteEachAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        _fileOpsController.DeleteEachAsync(this, paths, cancellationToken);

    public Task<string> RenameSelectedAsync(string path, string newName, CancellationToken cancellationToken = default) =>
        _fileOpsController.RenameSelectedAsync(this, path, newName, cancellationToken);

    public Task OpenFileAsync(string path, CancellationToken cancellationToken = default) =>
        RequireFileOps().OpenFileAsync(path, cancellationToken);

    public Task RevealInFolderAsync(string path, CancellationToken cancellationToken = default) =>
        RequireFileOps().RevealInFolderAsync(path, cancellationToken);

    public Task PackIntoFolderAsync(string[] sources, string folderName, CancellationToken cancellationToken = default) =>
        _fileOpsController.PackIntoFolderAsync(this, sources, folderName, cancellationToken);

    /// <summary>
    /// Unpacks the folders, which lie beside each other, as one action with one Undo step. A null answer of
    /// <paramref name="askAboutCollisions"/> stops it with nothing changed.
    /// </summary>
    public Task<UnpackOutcome> UnpackFoldersAsync(
        IReadOnlyList<string> folders,
        Func<UnpackCollisions, Task<UnpackCollisionAnswer?>> askAboutCollisions,
        CancellationToken cancellationToken = default) =>
        _fileOpsController.UnpackFoldersAsync(this, folders, askAboutCollisions, cancellationToken);

    public void RememberClipboard() =>
        _operationLog.RememberClipboard(Clipboard);

    public void RememberOperation(
        string kind,
        string description,
        string[] sources,
        string destination,
        bool move,
        string status = "completed") =>
        _operationLog.RememberOperation(kind, description, sources, destination, move, status);

    public void AddBookmark(string path) =>
        _places.AddBookmark(this, path);

    public void RemoveBookmark(string path) =>
        _places.RemoveBookmark(this, path);

    public void ClearRecentHistory() =>
        _places.ClearRecentHistory(this);

    public Task SaveSmartFolderAsync(SmartFolder folder, CancellationToken cancellationToken = default) =>
        _places.SaveSmartFolderAsync(this, folder, cancellationToken);

    public Task DeleteSmartFolderAsync(string id, CancellationToken cancellationToken = default) =>
        _places.DeleteSmartFolderAsync(this, id, cancellationToken);

    public Task SaveCurrentSearchAsSmartFolderAsync(
        string name,
        SearchOptions options,
        CancellationToken cancellationToken = default) =>
        _places.SaveSearchAsSmartFolderAsync(this, name, options, cancellationToken);

    public async Task EditLabelsAsync(string[] paths, long[] ids, string mode, CancellationToken token = default)
    {
        await _tags.EditLabelsAsync(RequireFileOps(), paths, ids, mode, token).ConfigureAwait(false);
        NotifyChanged();
    }

    public Task SetColorLabelAsync(string[] paths, long tagId, CancellationToken cancellationToken = default) =>
        _tags.SetColorLabelAsync(this, paths, tagId, cancellationToken);

    public Task RemoveColorLabelAsync(string[] paths, CancellationToken cancellationToken = default) =>
        _tags.RemoveColorLabelAsync(this, paths, cancellationToken);

    public void SetTagFilter(long? tagId) =>
        _tags.SetTagFilter(this, tagId);

    public Task UpdateTagAsync(long id, string name, string color) =>
        _tags.UpdateTagAsync(this, id, name, color);

    public Task DeleteTagDefinitionAsync(long id) =>
        _tags.DeleteTagDefinitionAsync(this, id);

    public IReadOnlyList<string> FilesWithTag(long tagId) =>
        _tags.FilesWithTag(tagId);

    public Task LoadTreeChildrenAsync(string path, CancellationToken cancellationToken = default) =>
        _folderTree.ReadAsync(this, path, root: _folderTree.Root is null, cancellationToken);

    public Task ShowFolderTreeAsync(string path, CancellationToken cancellationToken = default) =>
        _folderTree.ReadAsync(this, path, root: true, cancellationToken);

    public string? FolderTreeRoot => _folderTree.Root;
    public string? FolderTreeMessage => _folderTree.Message;
    public bool IsReadingTree => _folderTree.Busy;

    public void ResetFolderTree() => _folderTree.Reset();

    public void ToggleTreeExpanded(string path) =>
        _folderTree.ToggleExpanded(this, path);

    public bool IsTreeExpanded(string path) =>
        _folderTree.IsExpanded(path);

}
