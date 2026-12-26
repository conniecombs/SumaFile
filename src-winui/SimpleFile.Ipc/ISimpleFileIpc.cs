namespace SimpleFile.Ipc;

public delegate Task<object?> InboundRequestHandler(System.Text.Json.JsonElement @params, CancellationToken ct);

public interface ISimpleFileIpc : IAsyncDisposable
{
    bool IsConnected { get; }

    event EventHandler<Exception?>? Disconnected;

    Task<HandshakeResult> HandshakeAsync(string authToken, CancellationToken cancellationToken = default);

    Task<TResult> InvokeAsync<TResult>(
        string method,
        object? args,
        CancellationToken cancellationToken = default);

    Task InvokeAsync(string method, object? args, CancellationToken cancellationToken = default);

    IDisposable On<T>(string eventName, Action<T> handler);

    IDisposable OnRequest(string method, InboundRequestHandler handler);

    Task<DirectoryListing> ListDirectoryAsync(
        string path,
        Action<DirectoryListingChunk>? onChunk = null,
        CancellationToken cancellationToken = default,
        ListDirectoryOptions? options = null);

    // Listing views are optional: a client that does not talk to a real service keeps these defaults, and the
    // workspace then lists folders with ListDirectoryAsync as before.
    Task<ListingViewPage> OpenListingViewAsync(
        ListingViewRequest request,
        Action<DirectoryListingChunk>? onPreview = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This IPC client has no listing views.");

    Task<ListingViewPage> GetListingViewRangeAsync(string viewId, uint offset, uint count, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client has no listing views.");

    Task<SessionCacheStats[]> SessionCacheAsync(ulong? budgetBytes = null, bool clear = false, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client has no file service cache controls.");

    Task<ListingPositions> GetListingPositionsAsync(string viewId, string[] names, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client cannot reselect files in a listing.");

    Task<ListingViewPage> LocateListingEntryAsync(string viewId, string name, bool prefix, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client cannot locate a listing row.");

    Task<ListingViewDelta> RefreshListingViewAsync(string viewId, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client has no listing views.");

    Task CloseListingViewAsync(string viewId, CancellationToken ct = default) =>
        throw new NotSupportedException("This IPC client has no listing views.");

    Task<HealthResult> HealthAsync(CancellationToken cancellationToken = default);

    Task<string> GetAppVersionAsync(CancellationToken cancellationToken = default);

    Task<string> GetHomeDirAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DriveInfo>> ListDrivesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DriveInfo>> ListDrivesLightAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DriveInfo>> ListDriveAsync(string path, CancellationToken cancellationToken = default);

    Task SelectDirectoryAsync(string? defaultPath = null, CancellationToken cancellationToken = default);

    Task ShowMainWindowAsync(CancellationToken cancellationToken = default);

    Task ShutdownAsync(CancellationToken cancellationToken = default);

    Task<string?> GetDbSettingAsync(string key, CancellationToken ct = default);
    Task<Dictionary<string, string?>> GetDbSettingsAsync(string[] keys, CancellationToken ct = default);
    Task<bool> UpdateDbSettingsAsync(IReadOnlyDictionary<string, string?> expected, IReadOnlyDictionary<string, string?> changes, CancellationToken ct = default);
    Task SetDbSettingAsync(string key, string value, CancellationToken ct = default);

    Task<string> CreateDirectoryAsync(string path, string name, CancellationToken ct = default);
    Task<string> CreateFileAsync(string path, string name, CancellationToken ct = default);
    Task<string> CreateShortcutAsync(
        string path,
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken ct = default);
    Task DeleteEntryAsync(string path, CancellationToken ct = default);
    Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct = default);
    Task<string[]> MoveToTrashAsync(string[] paths, CancellationToken ct = default);
    Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken ct = default);
    /// <summary>Trashes each path, going on past one that fails; one outcome per path, in order.</summary>
    Task<PathOutcome[]> MoveToTrashEachAsync(string[] paths, CancellationToken ct = default);
    /// <summary>Restores each Recycle Bin item, going on past one that fails; one outcome per item, in order.</summary>
    Task<PathOutcome[]> RestoreRecycleBinEachAsync(string[] paths, CancellationToken ct = default);
    Task EmptyRecycleBinAsync(CancellationToken ct = default);
    Task<string> RenameEntryAsync(string path, string newName, CancellationToken ct = default);
    Task<string[]> BatchRenameAsync(RenameRequest[] entries, CancellationToken ct = default);
    Task<string> CopyEntryAsync(string source, string destination, CancellationToken ct = default);
    Task<string> MoveEntryAsync(string source, string destination, CancellationToken ct = default);
    Task<string> CopyEntryResolvedAsync(string source, string destination, string conflictAction, CancellationToken ct = default);
    Task<string> MoveEntryResolvedAsync(string source, string destination, string conflictAction, CancellationToken ct = default);
    Task<FileEntry> GetEntryInfoAsync(string path, CancellationToken ct = default);
    Task OpenFileAsync(string path, CancellationToken ct = default);
    Task RevealInFolderAsync(string path, CancellationToken ct = default);
    Task OpenExternalUrlAsync(string url, CancellationToken ct = default);
    Task<ArchiveInfo> ListArchiveAsync(string path, CancellationToken ct = default);
    Task<ArchiveCapabilities> GetArchiveCapabilitiesAsync(CancellationToken ct = default);
    Task ExtractArchiveAsync(string archivePath, string destination, string? operationId = null, CancellationToken ct = default);
    Task CreateArchiveAsync(string[] paths, string archivePath, string format, string? operationId = null, string? compression = null, CancellationToken ct = default);
    Task<FilePreview> ReadFilePreviewAsync(string path, ulong? maxSize = null, CancellationToken ct = default);
    Task<byte[]> GenerateThumbnailAsync(string path, uint size, CancellationToken ct = default);

    /// <summary>
    /// A JPEG of one frame of the video at <paramref name="path"/>: the frame
    /// <paramref name="positionPercent"/> of the way through (1 to 99). It is <c>generate_thumbnail</c> with the
    /// position; the file service's video process decodes the frame.
    /// </summary>
    Task<byte[]> GenerateVideoThumbnailAsync(string path, uint size, int positionPercent, CancellationToken ct = default);

    /// <summary>
    /// The video thumbnails decoded since the file service started, by the graphics card and by the processor.
    /// Thumbnails that came from the disk cache were not decoded and are not counted.
    /// </summary>
    Task<MediaStatus> GetMediaStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Asks what is in the way of a transfer before it starts: too little room, files the destination's file
    /// system cannot hold, a destination that takes no file. <paramref name="operation"/> is "copy" or "move".
    /// </summary>
    Task<TransferPreflight> PreflightRetryAsync(RetryFile[] files, string destination, bool moving, CancellationToken ct = default);
    Task<TransferPreflight> PreflightTransferAsync(string[] sources, string destination, string operation, CancellationToken ct = default);

    /// <summary>
    /// Cleans up what transfers that were cut short left in their destination folders, and answers what was
    /// done. The service does the work once in its life; every later request answers that nothing was done.
    /// </summary>
    Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default);

    /// <summary>
    /// Deletes only checkpoints that still match the supplied receipts. Returns separate counts of
    /// removed, superseded, busy and failed checkpoints.
    /// </summary>
    Task<KeptFilesDiscarded> DiscardKeptFilesAsync(IReadOnlyList<TransferKept> checkpoints, CancellationToken ct = default);
    Task<ThumbnailResult[]> GenerateThumbnailsAsync(string[] paths, uint size, CancellationToken ct = default);

    /// <summary>
    /// A picture of <paramref name="path"/> for the preview pane, at most <paramref name="maxDimension"/> on its
    /// long side, in a format the file service's media process decodes. Throws for any other format.
    /// </summary>
    Task<EncodedImage> RenderImagePreviewAsync(string path, uint maxDimension, CancellationToken ct = default);
    Task OpenFileWithAsync(string path, string application, CancellationToken ct = default);
    Task<FileComparison> CompareFilesAsync(string pathA, string pathB, CancellationToken ct = default);
    /// <summary>
    /// A token that stays the same while <paramref name="path"/> names the same file or folder; null where the
    /// drive cannot tell files apart.
    /// </summary>
    Task<string?> GetFileIdentityAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// For Properties: a link's kind, its target as written and resolved, and whether the target is there; a file's
    /// number of names and its other names. Read each time.
    /// </summary>
    Task<LinkInfo> GetLinkInfoAsync(string path, CancellationToken ct = default);

    /// <summary>Makes a hard link, a symbolic link or a junction; returns its path and its own identity.</summary>
    Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default);
    Task<Checksums> ComputeChecksumAsync(string path, CancellationToken ct = default);
    Task<ImageMetadata> GetImageMetadataAsync(string path, CancellationToken ct = default);
    Task<FileMetadata> GetFileMetadataAsync(string path, CancellationToken ct = default);
    Task<TreeNode[]> ListSubdirectoriesAsync(string path, CancellationToken ct = default);
    Task<FolderMetrics> GetFolderMetricsAsync(string path, CancellationToken ct = default);
    Task<EntryFactsResult> GetEntryFactsAsync(string requestId, string[] paths, string[] kinds, CancellationToken ct = default);
    Task CancelEntryFactsAsync(string requestId, CancellationToken ct = default);
    Task PutEntryFactsAsync(EntryFact[] facts, CancellationToken ct = default);
    Task<ulong> CalculateFolderSizeAsync(string path, CancellationToken ct = default);
    Task<ulong> CountFolderItemsAsync(string path, CancellationToken ct = default);
    /// <summary>
    /// A copy that goes by the scans earlier copies saved: folders they finished are not read again.
    /// </summary>
    Task<TransferResult[]> CopyWithSavedScanAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default);
    Task<TransferResult[]> CopyItemsWithSavedScanAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default);
    Task<TransferComparison> CompareWithProgressAsync(string[] sources, string destination, string? operationId, CancellationToken ct = default);
    Task<TransferResult[]> CopyWithProgressAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default);
    Task<TransferResult[]> MoveWithProgressAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default);
    Task<TransferResult[]> CopyItemsWithProgressAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default);
    Task<TransferResult[]> MoveItemsWithProgressAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default);
    Task<bool> CancelOperationAsync(string operationId, CancellationToken ct = default);

    /// <summary>
    /// Pauses the running copy or move with this ID: it starts no further file, and its files in flight stop
    /// before their next buffer. False when the service runs no transfer with this ID.
    /// </summary>
    Task<bool> PauseOperationAsync(string operationId, CancellationToken ct = default);

    /// <summary>Lets a paused transfer go on. False when the service runs no transfer with this ID.</summary>
    Task<bool> ResumeOperationAsync(string operationId, CancellationToken ct = default);

    /// <summary>
    /// The drives a transfer of <paramref name="sources"/> into <paramref name="destination"/> touches, each
    /// once, with its kind: what the queue of the Transfers window starts tasks by.
    /// </summary>
    Task<TransferDrive[]> TransferDrivesAsync(string[] sources, string destination, CancellationToken ct = default);

    /// <summary>An empty expected generation queries the hold. Otherwise release only a reviewed generation.</summary>
    Task<string> ReviewTransferHoldAsync(string destination, string expected, CancellationToken ct = default) =>
        InvokeAsync<string>(Protocol.ReviewTransferHoldMethod, new { destination, expected }, ct);

    Task<SearchResult[]> SearchFilesAsync(SearchOptions options, Action<SearchResult[]>? onBatch = null, Action<int>? onComplete = null, CancellationToken ct = default);
    Task CancelSearchAsync(string searchId, CancellationToken ct = default);
    Task WatchDirectoryAsync(string path, CancellationToken ct = default);
    Task UnwatchDirectoryAsync(CancellationToken ct = default);
    /// <summary>
    /// Cancels the running size request for <paramref name="path"/>; without a path, every running
    /// size request. The item count and metrics cancels below work the same way.
    /// </summary>
    Task CancelFolderSizeAsync(string? path = null, CancellationToken ct = default);
    Task CancelFolderItemCountAsync(string? path = null, CancellationToken ct = default);
    Task CancelCountItemsAsync(CancellationToken ct = default);
    Task CancelFolderMetricsAsync(string? path = null, CancellationToken ct = default);
    Task<CleanupResult> DiskCleanupAsync(string directory, ulong? sizeThreshold, string? operationId, CancellationToken ct = default);
    Task<PathOutcome> RemoveCleanupFileAsync(CleanupFile file, bool permanent, CancellationToken ct = default);
    Task CancelDiskCleanupAsync(string? operationId = null, CancellationToken ct = default);
    Task<DuplicateCheckResult> DuplicateCheckAsync(string directory, DuplicateScanOptions? options, string? operationId, CancellationToken ct = default);
    Task CancelDuplicateCheckAsync(string? operationId = null, CancellationToken ct = default);
    Task<PathOutcome[]> DuplicateRemoveAsync(DuplicateGroupToCheck[] groups, bool permanent, string operationId, CancellationToken ct = default);
    /// <summary>Before an action on a scan's groups: whether each is still as the scan found it.</summary>
    Task<DuplicateGroupCheck[]> DuplicateVerifyAsync(DuplicateGroupToCheck[] groups, CancellationToken ct = default, string? operationId = null);
    /// <summary>
    /// Replaces each file the group's action is for with a hard link to a copy the group keeps. The file service
    /// checks the group's files itself as it links.
    /// </summary>
    Task<HardLinkOutcome[]> DuplicateHardLinkAsync(DuplicateGroupToCheck group, CancellationToken ct = default, string? operationId = null);
    Task<Tag[]> GetAllTagsAsync(CancellationToken ct = default);
    Task<Tag> CreateTagAsync(string name, string color, CancellationToken ct = default);
    Task<Tag> UpdateTagAsync(long id, string name, string color, CancellationToken ct = default);
    Task DeleteTagAsync(long id, CancellationToken ct = default);
    Task<Tag[]> GetTagsForPathAsync(string path, CancellationToken ct = default);
    Task SetTagsForPathAsync(string path, long[] tagIds, CancellationToken ct = default);
    Task SetTagsForPathsAsync(string[] paths, long[] tagIds, string mode, CancellationToken ct = default);
    Task ValidateSearchAsync(SearchOptions options, CancellationToken ct = default);
    Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken ct = default);
    Task<LabelPage> GetLabelPageAsync(long after, long known, bool definitions, CancellationToken ct = default);
    Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default);
    Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default);
    Task<Dictionary<string, Tag[]>> GetAllFileTagsAsync(CancellationToken ct = default);
    Task<string[]> GetFilesWithTagAsync(long tagId, CancellationToken ct = default);
    Task<SmartFolder[]> LoadSmartFoldersAsync(CancellationToken ct = default);
    Task<SmartFolder[]> SaveSmartFolderAsync(SmartFolder folder, CancellationToken ct = default);
    Task<SmartFolder[]> DeleteSmartFolderAsync(string id, CancellationToken ct = default);
    Task<AppAboutInfo> GetAppAboutInfoAsync(CancellationToken ct = default);
    Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default);
    Task InstallUpdateAsync(UpdateOffer offer, CancellationToken ct = default);
    Task OpenTerminalAsync(string path, CancellationToken ct = default);
    Task OpenPowershellAdminAsync(string path, CancellationToken ct = default);
}
