using System.Runtime.CompilerServices;
using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

internal abstract class NullIpc : ISimpleFileIpc
{
    public virtual bool IsConnected => throw NotConfigured();

#pragma warning disable CS0067
    public virtual event EventHandler<Exception?>? Disconnected;
#pragma warning restore CS0067

    public virtual Task<HandshakeResult> HandshakeAsync(
        string authToken,
        CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<TResult> InvokeAsync<TResult>(
        string method,
        object? args,
        CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task InvokeAsync(
        string method,
        object? args,
        CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual IDisposable On<T>(string eventName, Action<T> handler) => throw NotConfigured();

    public virtual Task<string> ReviewTransferHoldAsync(string destination, string expected, CancellationToken ct = default)
        => throw NotConfigured();

    public virtual IDisposable OnRequest(string method, InboundRequestHandler handler) => throw new NotSupportedException();

    public virtual Task<DirectoryListing> ListDirectoryAsync(
        string path,
        Action<DirectoryListingChunk>? onChunk = null,
        CancellationToken cancellationToken = default,
        ListDirectoryOptions? options = null) => throw NotConfigured();

    public virtual Task<HealthResult> HealthAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<string> GetAppVersionAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<string> GetHomeDirAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<IReadOnlyList<DriveInfo>> ListDrivesAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<IReadOnlyList<DriveInfo>> ListDrivesLightAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<IReadOnlyList<DriveInfo>> ListDriveAsync(string path, CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task SelectDirectoryAsync(string? defaultPath = null, CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task ShowMainWindowAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task ShutdownAsync(CancellationToken cancellationToken = default) => throw NotConfigured();

    public virtual Task<string?> GetDbSettingAsync(string key, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Dictionary<string, string?>> GetDbSettingsAsync(string[] keys, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<bool> UpdateDbSettingsAsync(IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task SetDbSettingAsync(string key, string value, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> CreateDirectoryAsync(string path, string name, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> CreateFileAsync(string path, string name, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> CreateShortcutAsync(
        string path,
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task DeleteEntryAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string[]> MoveToTrashAsync(string[] paths, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<PathOutcome[]> MoveToTrashEachAsync(string[] paths, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<PathOutcome[]> RestoreRecycleBinEachAsync(string[] paths, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task EmptyRecycleBinAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> RenameEntryAsync(string path, string newName, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string[]> BatchRenameAsync(RenameRequest[] entries, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> CopyEntryAsync(string source, string destination, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> MoveEntryAsync(string source, string destination, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> CopyEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string> MoveEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<FileEntry> GetEntryInfoAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task OpenFileAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task RevealInFolderAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task OpenExternalUrlAsync(string url, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ArchiveInfo> ListArchiveAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ArchiveCapabilities> GetArchiveCapabilitiesAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task ExtractArchiveAsync(
        string archivePath,
        string destination,
        string? operationId = null,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CreateArchiveAsync(
        string[] paths,
        string archivePath,
        string format,
        string? operationId = null,
        string? compression = null,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<FilePreview> ReadFilePreviewAsync(string path, ulong? maxSize = null, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<byte[]> GenerateThumbnailAsync(string path, uint size, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ThumbnailResult[]> GenerateThumbnailsAsync(string[] paths, uint size, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<byte[]> GenerateVideoThumbnailAsync(string path, uint size, int positionPercent, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<MediaStatus> GetMediaStatusAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<KeptFilesDiscarded> DiscardKeptFilesAsync(IReadOnlyList<TransferKept> checkpoints, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TransferPreflight> PreflightRetryAsync(RetryFile[] files, string destination, bool moving, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<TransferPreflight> PreflightTransferAsync(string[] sources, string destination, string operation, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<TransferResult[]> CopyWithSavedScanAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<TransferResult[]> CopyItemsWithSavedScanAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<TransferComparison> CompareWithProgressAsync(string[] sources, string destination, string? operationId, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<EncodedImage> RenderImagePreviewAsync(string path, uint maxDimension, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task OpenFileWithAsync(string path, string application, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<FileComparison> CompareFilesAsync(string pathA, string pathB, CancellationToken ct = default) => throw NotConfigured();

    // A double that says nothing about identity is a drive that cannot tell files apart.
    public virtual Task<string?> GetFileIdentityAsync(string path, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public virtual Task<LinkInfo> GetLinkInfoAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Checksums> ComputeChecksumAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ImageMetadata> GetImageMetadataAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<FileMetadata> GetFileMetadataAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TreeNode[]> ListSubdirectoriesAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<FolderMetrics> GetFolderMetricsAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ulong> CalculateFolderSizeAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<ulong> CountFolderItemsAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TransferResult[]> CopyWithProgressAsync(
        string[] sources,
        string destination,
        string? operationId,
        string conflictAction,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TransferResult[]> MoveWithProgressAsync(
        string[] sources,
        string destination,
        string? operationId,
        string conflictAction,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TransferResult[]> CopyItemsWithProgressAsync(
        TransferItemRequest[] items,
        string destination,
        string? operationId,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<TransferResult[]> MoveItemsWithProgressAsync(
        TransferItemRequest[] items,
        string destination,
        string? operationId,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<bool> CancelOperationAsync(string operationId, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<bool> PauseOperationAsync(string operationId, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<bool> ResumeOperationAsync(string operationId, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<TransferDrive[]> TransferDrivesAsync(string[] sources, string destination, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<SearchResult[]> SearchFilesAsync(
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        Action<int>? onComplete = null,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelSearchAsync(string searchId, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task WatchDirectoryAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task UnwatchDirectoryAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelFolderSizeAsync(string? path = null, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelFolderItemCountAsync(string? path = null, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelCountItemsAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelFolderMetricsAsync(string? path = null, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<EntryFactsResult> GetEntryFactsAsync(string requestId, string[] paths, string[] kinds, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task CancelEntryFactsAsync(string requestId, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task PutEntryFactsAsync(EntryFact[] facts, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<CleanupResult> DiskCleanupAsync(
        string directory,
        ulong? sizeThreshold,
        string? operationId,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<PathOutcome> RemoveCleanupFileAsync(CleanupFile file, bool permanent, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelDiskCleanupAsync(string? operationId = null, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<DuplicateCheckResult> DuplicateCheckAsync(
        string directory,
        DuplicateScanOptions? options,
        string? operationId,
        CancellationToken ct = default) => throw NotConfigured();

    public virtual Task CancelDuplicateCheckAsync(string? operationId = null, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<PathOutcome[]> DuplicateRemoveAsync(DuplicateGroupToCheck[] groups, bool permanent, string operationId, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<DuplicateGroupCheck[]> DuplicateVerifyAsync(DuplicateGroupToCheck[] groups, CancellationToken ct = default, string? operationId = null) => throw NotConfigured();

    public virtual Task<HardLinkOutcome[]> DuplicateHardLinkAsync(DuplicateGroupToCheck group, CancellationToken ct = default, string? operationId = null) => throw NotConfigured();

    public virtual Task<Tag[]> GetAllTagsAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Tag> CreateTagAsync(string name, string color, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Tag> UpdateTagAsync(long id, string name, string color, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task DeleteTagAsync(long id, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Tag[]> GetTagsForPathAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task SetTagsForPathAsync(string path, long[] tagIds, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task SetTagsForPathsAsync(string[] paths, long[] tagIds, string mode, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task ValidateSearchAsync(SearchOptions options, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<LabelPage> GetLabelPageAsync(long after, long known, bool definitions, CancellationToken ct = default) => throw NotConfigured();
    public virtual Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<Dictionary<string, Tag[]>> GetAllFileTagsAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<string[]> GetFilesWithTagAsync(long tagId, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<SmartFolder[]> LoadSmartFoldersAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<SmartFolder[]> SaveSmartFolderAsync(SmartFolder folder, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<SmartFolder[]> DeleteSmartFolderAsync(string id, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<AppAboutInfo> GetAppAboutInfoAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default) => throw NotConfigured();

    public virtual Task InstallUpdateAsync(UpdateOffer offer, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task OpenTerminalAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual Task OpenPowershellAdminAsync(string path, CancellationToken ct = default) => throw NotConfigured();

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected static NotImplementedException NotConfigured([CallerMemberName] string memberName = "")
        => new($"{memberName} is not configured for this test.");
}
