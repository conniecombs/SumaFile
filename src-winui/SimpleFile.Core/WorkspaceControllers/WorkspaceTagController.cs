using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed class WorkspaceTagController
{
    public string? ReadError { get; private set; }

    private readonly SemaphoreSlim _reads = new(1, 1);
    private volatile LabelSnapshot _snapshot = new();
    public List<Tag> AllTags => _snapshot.Tags;
    public Dictionary<string, Tag[]> FileTags => _snapshot.Assignments;
    public long? ActiveTagFilter { get; private set; }

    public async Task LoadTagsAsync(
        FileOperationService? fileOps,
        CancellationToken cancellationToken = default)
    {
        await _reads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = fileOps is null ? new LabelSnapshot()
                : await _snapshot.ReadAsync(fileOps, cancellationToken).ConfigureAwait(false);
            _snapshot = next;
            if (ActiveTagFilter is long id && !next.Tags.Any(tag => tag.Id == id)) ActiveTagFilter = null;
            ReadError = null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReadError = exception.Message;
        }
        finally { _reads.Release(); }
    }

    /// <summary>
    /// Reads the labels again after files were renamed, moved or deleted. The service carries a
    /// label along with its file and drops it with a file deleted for good; the map held here is
    /// by path and would go on showing the old places. Nothing is read when no path has a label.
    /// </summary>
    public async Task RefreshFileTagsAsync(
        FileOperationService? fileOps,
        CancellationToken cancellationToken = default)
    {
        if (fileOps is null || FileTags.Count == 0)
        {
            return;
        }

        await LoadTagsAsync(fileOps, cancellationToken).ConfigureAwait(false);
    }

    public Task SetColorLabelAsync(FileOperationService fileOps, string[] paths, long tagId,
        CancellationToken cancellationToken = default) =>
        EditLabelsAsync(fileOps, paths, [tagId], "replace", cancellationToken);

    public Task RemoveColorLabelAsync(FileOperationService fileOps, string[] paths,
        CancellationToken cancellationToken = default) =>
        EditLabelsAsync(fileOps, paths, [], "replace", cancellationToken);

    public async Task EditLabelsAsync(FileOperationService fileOps, string[] paths, long[] ids, string mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileOps);
        if (mode is not ("add" or "remove" or "replace")) throw new ArgumentException("Choose a label action.", nameof(mode));
        if (paths.Length == 0 || ids.Length == 0 && mode != "replace") return;
        cancellationToken.ThrowIfCancellationRequested();
        // One SQLite transaction. Once submitted, wait for its outcome even if the dialog closes.
        await fileOps.SetTagsForPathsAsync(paths, ids, mode, CancellationToken.None).ConfigureAwait(false);
        await LoadTagsAsync(fileOps, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task UpdateTagAsync(
        FileOperationService fileOps,
        long id,
        string name,
        string color,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileOps);
        await fileOps.UpdateTagAsync(id, name, color, cancellationToken).ConfigureAwait(false);
        await LoadTagsAsync(fileOps, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTagDefinitionAsync(
        FileOperationService fileOps,
        long id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileOps);
        await fileOps.DeleteTagAsync(id, cancellationToken).ConfigureAwait(false);
        if (ActiveTagFilter == id)
        {
            ActiveTagFilter = null;
        }

        await LoadTagsAsync(fileOps, cancellationToken).ConfigureAwait(false);
    }

    public void SetTagFilter(long? tagId)
    {
        ActiveTagFilter = tagId;
    }

    public IReadOnlyList<string> FilesWithTag(long tagId)
    {
        return FileTags
            .Where(pair => pair.Value.Any(tag => tag.Id == tagId))
            .Select(pair => pair.Key)
            .ToList();
    }

    public IReadOnlyList<FileEntry> FilterEntries(IReadOnlyList<FileEntry> entries)
    {
        if (ActiveTagFilter is not long tagId)
        {
            return entries;
        }

        return entries.Where(entry => FileTags.TryGetValue(entry.Path, out var tags)
            && Array.Exists(tags, tag => tag.Id == tagId)).ToList();
    }

    public async Task SetColorLabelAsync(
        ExplorerWorkspace workspace,
        string[] paths,
        long tagId,
        CancellationToken cancellationToken = default)
    {
        await SetColorLabelAsync(workspace.RequireFileOps(), paths, tagId, cancellationToken).ConfigureAwait(false);
        workspace.NotifyChanged();
    }

    public async Task RemoveColorLabelAsync(
        ExplorerWorkspace workspace,
        string[] paths,
        CancellationToken cancellationToken = default)
    {
        await RemoveColorLabelAsync(workspace.RequireFileOps(), paths, cancellationToken).ConfigureAwait(false);
        workspace.NotifyChanged();
    }

    public void SetTagFilter(ExplorerWorkspace workspace, long? tagId)
    {
        SetTagFilter(tagId);
        workspace.NotifyChanged();
    }

    public async Task UpdateTagAsync(
        ExplorerWorkspace workspace,
        long id,
        string name,
        string color,
        CancellationToken cancellationToken = default)
    {
        await UpdateTagAsync(workspace.RequireFileOps(), id, name, color, cancellationToken).ConfigureAwait(false);
        workspace.NotifyChanged();
    }

    public async Task DeleteTagDefinitionAsync(
        ExplorerWorkspace workspace,
        long id,
        CancellationToken cancellationToken = default)
    {
        await DeleteTagDefinitionAsync(workspace.RequireFileOps(), id, cancellationToken).ConfigureAwait(false);
        workspace.NotifyChanged();
    }
}
