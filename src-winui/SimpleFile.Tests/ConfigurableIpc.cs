using SimpleFile.Ipc;

namespace SimpleFile.Tests;

internal sealed class ConfigurableIpc : NullIpc
{
    private readonly Dictionary<string, List<object>> _handlers = new(StringComparer.Ordinal);

    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, FileEntry> EntryInfo { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ulong> FolderSizes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ulong> FolderItemCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FolderMetrics> FolderMetrics { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> OpenedFiles { get; } = [];
    public Func<string, string, CancellationToken, Task<string>>? ReviewTransferHoldHandler { get; set; }
    public override Task<string> ReviewTransferHoldAsync(string destination, string expected, CancellationToken ct = default)
        => ReviewTransferHoldHandler?.Invoke(destination, expected, ct) ?? throw NotConfigured();

    public Func<string, string, CancellationToken, Task<string>>? CreateDirectoryHandler { get; set; }
    public Func<string, string, CancellationToken, Task<string>>? CreateFileHandler { get; set; }
    public Func<string, CancellationToken, Task<string?>>? FileIdentityHandler { get; set; }
    public Func<string, CancellationToken, Task<LinkInfo>>? LinkInfoHandler { get; set; }
    public Func<string, string, string, CancellationToken, Task<CreatedLink>>? CreateLinkHandler { get; set; }
    public Func<string, string, string, string?, string?, string?, CancellationToken, Task<string>>? CreateShortcutHandler { get; set; }
    public Func<string, string, CancellationToken, Task<string>>? RenameEntryHandler { get; set; }
    public Func<RenameRequest[], CancellationToken, Task<string[]>>? BatchRenameHandler { get; set; }
    public Func<string, CancellationToken, Task<string?>>? GetDbSettingHandler { get; set; }
    public Func<string, string, CancellationToken, Task>? SetDbSettingHandler { get; set; }
    public Func<string[], CancellationToken, Task<string[]>>? MoveToTrashHandler { get; set; }
    public Func<string[], CancellationToken, Task<string[]>>? RestoreRecycleBinHandler { get; set; }
    /// <summary>Without it, <c>move_to_trash_each</c> sends each path alone to <see cref="MoveToTrashHandler"/>.</summary>
    public Func<string[], CancellationToken, Task<PathOutcome[]>>? MoveToTrashEachHandler { get; set; }
    /// <summary>Without it, <c>restore_recycle_bin_each</c> sends each item alone to <see cref="RestoreRecycleBinHandler"/>.</summary>
    public Func<string[], CancellationToken, Task<PathOutcome[]>>? RestoreRecycleBinEachHandler { get; set; }
    public Func<CancellationToken, Task>? EmptyRecycleBinHandler { get; set; }
    public Func<string, string, string, CancellationToken, Task<string>>? CopyEntryResolvedHandler { get; set; }
    public Func<string, string, string, CancellationToken, Task<string>>? MoveEntryResolvedHandler { get; set; }
    public Func<string, CancellationToken, Task>? DeleteEntryHandler { get; set; }
    public Func<string[], string, string?, string, CancellationToken, Task<TransferResult[]>>? CopyWithProgressHandler { get; set; }
    public Func<string[], string, string?, string, CancellationToken, Task<TransferResult[]>>? MoveWithProgressHandler { get; set; }
    public Func<string[], CancellationToken, Task<Dictionary<string, string?>>>? GetDbSettingsHandler { get; set; }
    public Func<string, CancellationToken, Task>? CancelOperationHandler { get; set; }
    public Func<string, CancellationToken, Task<bool>>? PauseOperationHandler { get; set; }
    public Func<string, CancellationToken, Task<bool>>? ResumeOperationHandler { get; set; }
    public Func<string[], string, CancellationToken, Task<TransferDrive[]>>? TransferDrivesHandler { get; set; }
    public Func<RetryFile[], string, bool, CancellationToken, Task<TransferPreflight>>? PreflightRetryHandler { get; set; }
    public Func<string[], string, string, CancellationToken, Task<TransferPreflight>>? PreflightTransferHandler { get; set; }
    public Func<string[], string, string?, CancellationToken, Task<TransferComparison>>? CompareWithProgressHandler { get; set; }
    public Func<SearchOptions, Action<SearchResult[]>?, Action<int>?, CancellationToken, Task<SearchResult[]>>? SearchFilesHandler { get; set; }
    public Func<string, CancellationToken, Task>? CancelSearchHandler { get; set; }
    public Func<string, CancellationToken, Task>? WatchDirectoryHandler { get; set; }
    public Func<CancellationToken, Task>? UnwatchDirectoryHandler { get; set; }
    public Func<string, ulong?, CancellationToken, Task<FilePreview>>? ReadFilePreviewHandler { get; set; }
    public Func<string, CancellationToken, Task<Checksums>>? ComputeChecksumHandler { get; set; }
    public Func<string, CancellationToken, Task<FileMetadata>>? GetFileMetadataHandler { get; set; }
    public Func<string, string, CancellationToken, Task<FileComparison>>? CompareFilesHandler { get; set; }
    public Func<string, CancellationToken, Task<ArchiveInfo>>? ListArchiveHandler { get; set; }
    public Func<CancellationToken, Task<ArchiveCapabilities>>? GetArchiveCapabilitiesHandler { get; set; }
    public Func<string, string, string?, CancellationToken, Task>? ExtractArchiveHandler { get; set; }
    public Func<string[], string, string, string?, CancellationToken, Task>? CreateArchiveHandler { get; set; }
    public Func<string, ulong?, string?, CancellationToken, Task<CleanupResult>>? DiskCleanupHandler { get; set; }
    public Func<string?, CancellationToken, Task>? CancelDiskCleanupHandler { get; set; }
    public Func<string, DuplicateScanOptions?, string?, CancellationToken, Task<DuplicateCheckResult>>? DuplicateCheckHandler { get; set; }
    public Func<CleanupFile, bool, CancellationToken, Task<PathOutcome>>? RemoveCleanupFileHandler { get; set; }
    public Func<DuplicateGroupToCheck[], bool, string, CancellationToken, Task<PathOutcome[]>>? DuplicateRemoveHandler { get; set; }
    public Func<string?, CancellationToken, Task>? CancelDuplicateCheckHandler { get; set; }
    public Func<UpdateOffer, CancellationToken, Task>? InstallUpdateHandler { get; set; }
    public Func<string, CancellationToken, Task<FileEntry>>? GetEntryInfoHandler { get; set; }
    public Func<string, CancellationToken, Task>? OpenFileHandler { get; set; }
    public Func<string, CancellationToken, Task<ulong>>? CalculateFolderSizeHandler { get; set; }
    public Func<string, CancellationToken, Task<ulong>>? CountFolderItemsHandler { get; set; }
    public Func<string, CancellationToken, Task<FolderMetrics>>? GetFolderMetricsHandler { get; set; }
    public Func<CancellationToken, Task>? CancelFolderSizeHandler { get; set; }
    public Func<CancellationToken, Task>? CancelFolderItemCountHandler { get; set; }
    public Func<CancellationToken, Task>? CancelFolderMetricsHandler { get; set; }
    public Func<CancellationToken, Task<SmartFolder[]>>? LoadSmartFoldersHandler { get; set; }

    public int MoveWithProgressCalls { get; private set; }
    public int GetDbSettingCalls { get; private set; }
    public int GetDbSettingsCalls { get; private set; }
    public int CancelFolderSizeCalls { get; private set; }
    public int CancelFolderItemCountCalls { get; private set; }
    public int CancelFolderMetricsCalls { get; private set; }
    public int CancelDiskCleanupCalls { get; private set; }
    public int CancelDuplicateCheckCalls { get; private set; }
    public SearchOptions? LastSearchOptions { get; private set; }
    public string? LastCancelledOperationId { get; private set; }
    public string? LastCancelledSearchId { get; private set; }
    public string? LastDiskCleanupCancelOperationId { get; private set; }
    public string? LastDuplicateCancelOperationId { get; private set; }
    public string[] LastGetDbSettingsKeys { get; private set; } = [];

    public override bool IsConnected => true;

    public int SubscriptionCount(string eventName)
        => _handlers.TryGetValue(eventName, out var handlers) ? handlers.Count : 0;

    public void Emit<T>(string eventName, T payload)
    {
        if (!_handlers.TryGetValue(eventName, out var handlers))
        {
            return;
        }

        foreach (var handler in handlers.OfType<Action<T>>().ToArray())
        {
            handler(payload);
        }
    }

    public override IDisposable On<T>(string eventName, Action<T> handler)
    {
        if (!_handlers.TryGetValue(eventName, out var handlers))
        {
            handlers = [];
            _handlers[eventName] = handlers;
        }

        handlers.Add(handler);
        return new ActionSubscription(() => handlers.Remove(handler));
    }

    public override Task<string?> GetDbSettingAsync(string key, CancellationToken ct = default)
    {
        GetDbSettingCalls += 1;
        if (GetDbSettingHandler is not null)
        {
            return GetDbSettingHandler(key, ct);
        }

        Settings.TryGetValue(key, out var value);
        return Task.FromResult<string?>(value);
    }

    public override async Task<Dictionary<string, string?>> GetDbSettingsAsync(string[] keys, CancellationToken ct = default)
    {
        GetDbSettingsCalls += 1;
        LastGetDbSettingsKeys = [.. keys];
        if (GetDbSettingsHandler is not null)
        {
            return await GetDbSettingsHandler(keys, ct).ConfigureAwait(false);
        }

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            Settings.TryGetValue(key, out var value);
            result[key] = value;
        }

        return result;
    }

    public int UpdateDbSettingsCalls { get; private set; }
    public Action<IReadOnlyDictionary<string, string?>>? BeforeSettingsUpdate { get; set; }

    public override Task<bool> UpdateDbSettingsAsync(IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        UpdateDbSettingsCalls++;
        BeforeSettingsUpdate?.Invoke(changes);
        lock (Settings)
        {
            if (expected.Any(item => Settings.GetValueOrDefault(item.Key) != item.Value)) return Task.FromResult(false);
            foreach (var (key, value) in changes)
            {
                if (value == null) Settings.Remove(key);
                else Settings[key] = value;
            }
        }
        return Task.FromResult(true);
    }

    public override Task SetDbSettingAsync(string key, string value, CancellationToken ct = default)
    {
        if (SetDbSettingHandler is not null)
        {
            return SetDbSettingHandler(key, value, ct);
        }

        Settings[key] = value;
        return Task.CompletedTask;
    }

    public override Task<string> CreateDirectoryAsync(string path, string name, CancellationToken ct = default)
        => CreateDirectoryHandler?.Invoke(path, name, ct) ?? throw NotConfigured();

    public override Task<string> CreateFileAsync(string path, string name, CancellationToken ct = default)
        => CreateFileHandler?.Invoke(path, name, ct) ?? throw NotConfigured();

    public override Task<string?> GetFileIdentityAsync(string path, CancellationToken ct = default)
        => FileIdentityHandler?.Invoke(path, ct) ?? Task.FromResult<string?>(null);

    public override Task<LinkInfo> GetLinkInfoAsync(string path, CancellationToken ct = default)
        => LinkInfoHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default)
        => CreateLinkHandler?.Invoke(kind, target, linkPath, ct) ?? throw NotConfigured();

    public override Task<string> CreateShortcutAsync(
        string path,
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken ct = default)
        => CreateShortcutHandler?.Invoke(path, name, targetPath, arguments, workingDirectory, iconPath, ct)
            ?? throw NotConfigured();

    public override Task<string[]> MoveToTrashAsync(string[] paths, CancellationToken ct = default)
        => MoveToTrashHandler?.Invoke(paths, ct) ?? throw NotConfigured();

    public override Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken ct = default)
        => RestoreRecycleBinHandler?.Invoke(paths, ct) ?? throw NotConfigured();

    public override Task<PathOutcome[]> MoveToTrashEachAsync(string[] paths, CancellationToken ct = default)
        => MoveToTrashEachHandler?.Invoke(paths, ct)
            ?? (MoveToTrashHandler is { } trash ? EachAlone(paths, trash, ct) : throw NotConfigured());

    public override Task<PathOutcome[]> RestoreRecycleBinEachAsync(string[] paths, CancellationToken ct = default)
        => RestoreRecycleBinEachHandler?.Invoke(paths, ct)
            ?? (RestoreRecycleBinHandler is { } restore ? EachAlone(paths, restore, ct) : throw NotConfigured());

    /// <summary>A call that goes on past a failed path, made of one call per path.</summary>
    private static async Task<PathOutcome[]> EachAlone(
        string[] paths,
        Func<string[], CancellationToken, Task<string[]>> handler,
        CancellationToken ct)
    {
        var outcomes = new List<PathOutcome>();
        foreach (var path in paths)
        {
            try
            {
                var results = await handler([path], ct).ConfigureAwait(false);
                outcomes.Add(new PathOutcome { Path = path, Result = results.FirstOrDefault() });
            }
            catch (IpcException exception)
            {
                outcomes.Add(new PathOutcome { Path = path, Error = exception.Message });
            }
        }

        return [.. outcomes];
    }

    public override Task EmptyRecycleBinAsync(CancellationToken ct = default)
        => EmptyRecycleBinHandler?.Invoke(ct) ?? throw NotConfigured();

    public override Task<string> RenameEntryAsync(string path, string newName, CancellationToken ct = default)
        => RenameEntryHandler?.Invoke(path, newName, ct) ?? throw NotConfigured();

    public override Task<string[]> BatchRenameAsync(RenameRequest[] entries, CancellationToken ct = default)
        => BatchRenameHandler?.Invoke(entries, ct) ?? throw NotConfigured();

    public override Task<string> CopyEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default)
        => CopyEntryResolvedHandler?.Invoke(source, destination, conflictAction, ct) ?? throw NotConfigured();

    public override Task<string> MoveEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default)
        => MoveEntryResolvedHandler?.Invoke(source, destination, conflictAction, ct) ?? throw NotConfigured();

    public override Task DeleteEntryAsync(string path, CancellationToken ct = default)
        => DeleteEntryHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task<TransferResult[]> CopyWithProgressAsync(
        string[] sources,
        string destination,
        string? operationId,
        string conflictAction,
        CancellationToken ct = default)
        => CopyWithProgressHandler?.Invoke(sources, destination, operationId, conflictAction, ct) ?? throw NotConfigured();

    public override Task<TransferResult[]> MoveWithProgressAsync(
        string[] sources,
        string destination,
        string? operationId,
        string conflictAction,
        CancellationToken ct = default)
    {
        MoveWithProgressCalls += 1;
        return MoveWithProgressHandler?.Invoke(sources, destination, operationId, conflictAction, ct) ?? throw NotConfigured();
    }

    public Func<TransferItemRequest[], string, string?, CancellationToken, Task<TransferResult[]>>? CopyItemsWithProgressHandler { get; set; }
    public Func<TransferItemRequest[], string, string?, CancellationToken, Task<TransferResult[]>>? MoveItemsWithProgressHandler { get; set; }
    public List<TransferItemRequest[]> ItemRetries { get; } = new();

    public override Task<TransferResult[]> CopyItemsWithProgressAsync(
        TransferItemRequest[] items,
        string destination,
        string? operationId,
        CancellationToken ct = default)
    {
        ItemRetries.Add(items);
        return CopyItemsWithProgressHandler?.Invoke(items, destination, operationId, ct) ?? throw NotConfigured();
    }

    public override Task<TransferResult[]> MoveItemsWithProgressAsync(
        TransferItemRequest[] items,
        string destination,
        string? operationId,
        CancellationToken ct = default)
    {
        ItemRetries.Add(items);
        return MoveItemsWithProgressHandler?.Invoke(items, destination, operationId, ct) ?? throw NotConfigured();
    }

    /// <summary>
    /// A copy that goes by the saved scan is the same copy to most tests: without a handler of its own it is
    /// answered by the plain one.
    /// </summary>
    public override Task<TransferResult[]> CopyWithSavedScanAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default)
        => CopyWithSavedScanHandler?.Invoke(sources, destination, operationId, conflictAction, ct)
            ?? CopyWithProgressAsync(sources, destination, operationId, conflictAction, ct);

    public override Task<TransferResult[]> CopyItemsWithSavedScanAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default)
        => CopyItemsWithSavedScanHandler?.Invoke(items, destination, operationId, ct)
            ?? CopyItemsWithProgressAsync(items, destination, operationId, ct);

    public Func<string[], string, string?, string, CancellationToken, Task<TransferResult[]>>? CopyWithSavedScanHandler { get; set; }
    public Func<TransferItemRequest[], string, string?, CancellationToken, Task<TransferResult[]>>? CopyItemsWithSavedScanHandler { get; set; }

    public override Task<TransferComparison> CompareWithProgressAsync(string[] sources, string destination, string? operationId, CancellationToken ct = default)
        => CompareWithProgressHandler?.Invoke(sources, destination, operationId, ct) ?? throw NotConfigured();

    /// <summary>Nothing in the way, unless a test says otherwise: most tests transfer without a check in mind.</summary>
    public override Task<TransferPreflight> PreflightTransferAsync(string[] sources, string destination, string operation, CancellationToken ct = default)
        => PreflightTransferHandler?.Invoke(sources, destination, operation, ct)
            ?? Task.FromResult(new TransferPreflight { Complete = true });

    public override Task<TransferPreflight> PreflightRetryAsync(RetryFile[] files, string destination, bool moving, CancellationToken ct = default)
        => PreflightRetryHandler?.Invoke(files, destination, moving, ct)
            ?? Task.FromResult(new TransferPreflight { Complete = true });

    public override Task<bool> PauseOperationAsync(string operationId, CancellationToken ct = default)
        => PauseOperationHandler?.Invoke(operationId, ct) ?? Task.FromResult(false);

    public override Task<bool> ResumeOperationAsync(string operationId, CancellationToken ct = default)
        => ResumeOperationHandler?.Invoke(operationId, ct) ?? Task.FromResult(false);

    public override Task<TransferDrive[]> TransferDrivesAsync(string[] sources, string destination, CancellationToken ct = default)
        => TransferDrivesHandler?.Invoke(sources, destination, ct) ?? Task.FromResult(Array.Empty<TransferDrive>());

    public override async Task<bool> CancelOperationAsync(string operationId, CancellationToken ct = default)
    {
        LastCancelledOperationId = operationId;
        if (CancelOperationHandler is not null)
        {
            await CancelOperationHandler(operationId, ct);
        }

        return true;
    }

    public override Task<SearchResult[]> SearchFilesAsync(
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        Action<int>? onComplete = null,
        CancellationToken ct = default)
    {
        LastSearchOptions = options;
        return SearchFilesHandler?.Invoke(options, onBatch, onComplete, ct)
            ?? Task.FromResult(Array.Empty<SearchResult>());
    }

    public override Task CancelSearchAsync(string searchId, CancellationToken ct = default)
    {
        LastCancelledSearchId = searchId;
        return CancelSearchHandler?.Invoke(searchId, ct) ?? Task.CompletedTask;
    }

    public override Task WatchDirectoryAsync(string path, CancellationToken ct = default)
        => WatchDirectoryHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task UnwatchDirectoryAsync(CancellationToken ct = default)
        => UnwatchDirectoryHandler?.Invoke(ct) ?? throw NotConfigured();

    public override Task<FilePreview> ReadFilePreviewAsync(string path, ulong? maxSize = null, CancellationToken ct = default)
        => ReadFilePreviewHandler?.Invoke(path, maxSize, ct) ?? throw NotConfigured();

    public override Task<Checksums> ComputeChecksumAsync(string path, CancellationToken ct = default)
        => ComputeChecksumHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task<FileMetadata> GetFileMetadataAsync(string path, CancellationToken ct = default)
        => GetFileMetadataHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task<FileComparison> CompareFilesAsync(string pathA, string pathB, CancellationToken ct = default)
        => CompareFilesHandler?.Invoke(pathA, pathB, ct) ?? throw NotConfigured();

    public override Task<ArchiveInfo> ListArchiveAsync(string path, CancellationToken ct = default)
        => ListArchiveHandler?.Invoke(path, ct) ?? throw NotConfigured();

    public override Task<ArchiveCapabilities> GetArchiveCapabilitiesAsync(CancellationToken ct = default)
        => GetArchiveCapabilitiesHandler?.Invoke(ct) ?? throw NotConfigured();

    public override Task ExtractArchiveAsync(
        string archivePath,
        string destination,
        string? operationId = null,
        CancellationToken ct = default)
        => ExtractArchiveHandler?.Invoke(archivePath, destination, operationId, ct) ?? throw NotConfigured();

    public override Task CreateArchiveAsync(
        string[] paths,
        string archivePath,
        string format,
        string? operationId = null,
        string? compression = null,
        CancellationToken ct = default)
        => CreateArchiveHandler?.Invoke(paths, archivePath, format, operationId, ct) ?? throw NotConfigured();

    public override Task<CleanupResult> DiskCleanupAsync(
        string directory,
        ulong? sizeThreshold,
        string? operationId,
        CancellationToken ct = default)
        => DiskCleanupHandler?.Invoke(directory, sizeThreshold, operationId, ct) ?? throw NotConfigured();

    public override Task CancelDiskCleanupAsync(string? operationId = null, CancellationToken ct = default)
    {
        CancelDiskCleanupCalls += 1;
        LastDiskCleanupCancelOperationId = operationId;
        return CancelDiskCleanupHandler?.Invoke(operationId, ct) ?? Task.CompletedTask;
    }

    public override Task<DuplicateCheckResult> DuplicateCheckAsync(
        string directory,
        DuplicateScanOptions? options,
        string? operationId,
        CancellationToken ct = default)
        => DuplicateCheckHandler?.Invoke(directory, options, operationId, ct) ?? throw NotConfigured();

    public override Task<PathOutcome> RemoveCleanupFileAsync(CleanupFile file, bool permanent, CancellationToken ct = default)
        => RemoveCleanupFileHandler?.Invoke(file, permanent, ct) ?? throw NotConfigured();

    public override Task<PathOutcome[]> DuplicateRemoveAsync(
        DuplicateGroupToCheck[] groups, bool permanent, string operationId, CancellationToken ct = default)
        => DuplicateRemoveHandler?.Invoke(groups, permanent, operationId, ct) ?? throw NotConfigured();

    public override Task CancelDuplicateCheckAsync(string? operationId = null, CancellationToken ct = default)
    {
        CancelDuplicateCheckCalls += 1;
        LastDuplicateCancelOperationId = operationId;
        return CancelDuplicateCheckHandler?.Invoke(operationId, ct) ?? Task.CompletedTask;
    }

    public override Task InstallUpdateAsync(UpdateOffer offer, CancellationToken ct = default)
        => InstallUpdateHandler?.Invoke(offer, ct) ?? throw NotConfigured();

    public override Task<FileEntry> GetEntryInfoAsync(string path, CancellationToken ct = default)
    {
        if (GetEntryInfoHandler is not null)
        {
            return GetEntryInfoHandler(path, ct);
        }

        if (EntryInfo.TryGetValue(path, out var entry))
        {
            return Task.FromResult(entry);
        }

        throw new IpcException(Protocol.ErrApplication, $"Path does not exist: {path}");
    }

    public override Task OpenFileAsync(string path, CancellationToken ct = default)
    {
        if (OpenFileHandler is not null)
        {
            return OpenFileHandler(path, ct);
        }

        OpenedFiles.Add(path);
        return Task.CompletedTask;
    }

    public override Task<ulong> CalculateFolderSizeAsync(string path, CancellationToken ct = default)
        => CalculateFolderSizeHandler?.Invoke(path, ct)
            ?? Task.FromResult(FolderSizes.TryGetValue(path, out var size) ? size : 0UL);

    public override Task<ulong> CountFolderItemsAsync(string path, CancellationToken ct = default)
        => CountFolderItemsHandler?.Invoke(path, ct)
            ?? Task.FromResult(FolderItemCounts.TryGetValue(path, out var count) ? count : 0UL);

    public override Task<FolderMetrics> GetFolderMetricsAsync(string path, CancellationToken ct = default)
        => GetFolderMetricsHandler?.Invoke(path, ct)
            ?? Task.FromResult(FolderMetrics.TryGetValue(path, out var metrics)
                ? metrics
                : new FolderMetrics
                {
                    Size = FolderSizes.TryGetValue(path, out var size) ? size : 0UL,
                    ItemCount = FolderItemCounts.TryGetValue(path, out var count) ? count : 0UL,
                });

    public override Task CancelFolderSizeAsync(string? path = null, CancellationToken ct = default)
    {
        CancelFolderSizeCalls += 1;
        CancelFolderSizePaths.Add(path);
        return CancelFolderSizeHandler?.Invoke(ct) ?? Task.CompletedTask;
    }

    public override Task CancelFolderItemCountAsync(string? path = null, CancellationToken ct = default)
    {
        CancelFolderItemCountCalls += 1;
        CancelFolderItemCountPaths.Add(path);
        return CancelFolderItemCountHandler?.Invoke(ct) ?? Task.CompletedTask;
    }

    public override Task CancelFolderMetricsAsync(string? path = null, CancellationToken ct = default)
    {
        CancelFolderMetricsCalls += 1;
        CancelFolderMetricsPaths.Add(path);
        return CancelFolderMetricsHandler?.Invoke(ct) ?? Task.CompletedTask;
    }

    /// <summary>The folder each cancel call named, in call order; null for a cancel of every request.</summary>
    public List<string?> CancelFolderSizePaths { get; } = [];

    public List<string?> CancelFolderItemCountPaths { get; } = [];

    public List<string?> CancelFolderMetricsPaths { get; } = [];

    public List<Tag> Tags { get; } =
    [
        new() { Id = 1, Name = "Important", Color = "#ff3b30" },
        new() { Id = 2, Name = "Work", Color = "#ff9500" },
        new() { Id = 3, Name = "Personal", Color = "#4cd964" },
        new() { Id = 4, Name = "To Do", Color = "#5ac8fa" },
        new() { Id = 5, Name = "Later", Color = "#007aff" },
    ];
    public Dictionary<string, Tag[]> FileTags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override Task<Tag[]> GetAllTagsAsync(CancellationToken ct = default)
        => Task.FromResult(Tags.ToArray());

    public override Task<Tag> CreateTagAsync(string name, string color, CancellationToken ct = default)
    {
        var tag = new Tag
        {
            Id = Tags.Select(item => item.Id).DefaultIfEmpty(0).Max() + 1,
            Name = name,
            Color = color,
        };
        Tags.Add(tag);
        return Task.FromResult(tag);
    }

    public override Task<Tag> UpdateTagAsync(long id, string name, string color, CancellationToken ct = default)
    {
        var tag = Tags.First(candidate => candidate.Id == id);
        tag.Name = name;
        tag.Color = color;
        return Task.FromResult(tag);
    }

    public override Task DeleteTagAsync(long id, CancellationToken ct = default)
    {
        Tags.RemoveAll(candidate => candidate.Id == id);
        foreach (var key in FileTags.Keys.ToArray())
        {
            var remaining = FileTags[key].Where(tag => tag.Id != id).ToArray();
            if (remaining.Length == 0)
            {
                FileTags.Remove(key);
            }
            else
            {
                FileTags[key] = remaining;
            }
        }

        return Task.CompletedTask;
    }

    public override async Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken ct = default)
    {
        foreach (var group in changes)
            foreach (var path in group.Paths)
                if (!(FileTags.GetValueOrDefault(path) ?? []).Select(x => x.Id).Order().SequenceEqual(group.Before))
                    throw new IOException("The labels changed.");
        foreach (var group in changes)
            foreach (var path in group.Paths) await SetTagsForPathAsync(path, group.After, ct);
        LabelBatches++;
    }

    public int LabelBatches { get; private set; }
    public override async Task SetTagsForPathsAsync(string[] paths, long[] tagIds, string mode, CancellationToken ct = default)
    {
        LabelBatches++;
        foreach (var path in paths)
        {
            var current = FileTags.GetValueOrDefault(path)?.Select(tag => tag.Id) ?? [];
            await SetTagsForPathAsync(path, mode switch
            {
                "add" => current.Union(tagIds).ToArray(),
                "remove" => current.Except(tagIds).ToArray(),
                "replace" => tagIds,
                _ => throw new ArgumentException(nameof(mode)),
            }, ct);
        }
    }

    public override Task SetTagsForPathAsync(string path, long[] tagIds, CancellationToken ct = default)
    {
        if (tagIds.Length == 0)
        {
            FileTags.Remove(path);
        }
        else
        {
            var tags = tagIds
                .Select(id => Tags.FirstOrDefault(candidate => candidate.Id == id))
                .Where(tag => tag is not null)
                .Select(tag => tag!)
                .ToArray();
            if (tags.Length > 0)
            {
                FileTags[path] = tags;
            }
        }

        return Task.CompletedTask;
    }

    public Func<long, long, bool, CancellationToken, Task<LabelPage>>? LabelPageHandler { get; set; }
    private long _labelsRevision;
    public override Task<LabelPage> GetLabelPageAsync(long after, long known, bool definitions, CancellationToken ct = default)
    {
        if (LabelPageHandler is { } read) return read(after, known, definitions, ct);
        return Task.FromResult(definitions
            ? new LabelPage { Revision = ++_labelsRevision, Tags = Tags.ToArray() }
            : new LabelPage
            {
                Revision = _labelsRevision,
                Items = FileTags.SelectMany(pair => pair.Value.Select(tag => new LabelAssignment
                    { Path = pair.Key, Id = tag.Id })).ToArray(),
            });
    }

    public override Task<Dictionary<string, Tag[]>> GetAllFileTagsAsync(CancellationToken ct = default)
        => Task.FromResult(new Dictionary<string, Tag[]>(FileTags, StringComparer.OrdinalIgnoreCase));

    public override Task<SmartFolder[]> LoadSmartFoldersAsync(CancellationToken ct = default)
        => LoadSmartFoldersHandler?.Invoke(ct) ?? throw NotConfigured();

    private sealed class ActionSubscription : IDisposable
    {
        private readonly Action _dispose;
        private bool _disposed;

        public ActionSubscription(Action dispose)
        {
            _dispose = dispose;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dispose();
        }
    }
}
