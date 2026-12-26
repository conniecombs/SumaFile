using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed class TransferOperationException : Exception
{
    public TransferOperationException(string message, TransferBatchOutcome outcome, Exception inner)
        : base(message, inner)
    {
        Outcome = outcome;
    }

    public TransferBatchOutcome Outcome { get; }

    public string[] RemainingSources(IEnumerable<string> requested)
    {
        var seen = new PathSet(Outcome.Committed.Concat(Outcome.Skipped).Select(result => result.Source));
        return requested.Where(seen.Add).ToArray();
    }
}

public sealed class TransferCanceledException : OperationCanceledException
{
    public TransferCanceledException(
        string operationId,
        TransferResult[] committed,
        string[] pending,
        CancellationToken cancellationToken)
        : base("Transfer was cancelled.", cancellationToken)
    {
        OperationId = operationId;
        Committed = committed ?? [];
        Pending = pending ?? [];
        Outcome = new TransferBatchOutcome
        {
            OperationId = operationId,
            Status = "cancelled",
            Committed = Committed,
            Skipped = [],
            Failed = [],
            Pending = Pending,
        };
    }

    internal TransferCanceledException(string operationId, TransferBatchOutcome outcome, CancellationToken cancellationToken)
        : this(operationId, outcome.Committed, outcome.Pending, cancellationToken)
    {
        Outcome = outcome;
    }

    public string OperationId { get; }

    public TransferResult[] Committed { get; }

    public string[] Pending { get; }

    public TransferBatchOutcome Outcome { get; }
}

public sealed class FileOperationService : ISettingsBackend, IAnnotationBackend, IAtomicSettingsBackend
{
    private ISimpleFileIpc _ipc;
    private readonly OperationJournal? _journal;

    public FileOperationService(ISimpleFileIpc ipc, OperationJournal? journal = null)
    {
        _ipc = ipc;
        _journal = journal;
    }

    // A sync has one journal entry covering every batch.
    internal FileOperationService WithoutJournal() => new(_ipc);
    internal OperationJournal? Journal => _journal;

    public void ReplaceIpc(ISimpleFileIpc ipc)
    {
        ArgumentNullException.ThrowIfNull(ipc);
        _ipc = ipc;
    }

    // Create folder in the given parent directory.
    // Returns the full path of the created folder.
    public async Task<string> CreateFolderAsync(string parentPath, string name, CancellationToken ct = default)
    {
        return await _ipc.CreateDirectoryAsync(parentPath, name, ct).ConfigureAwait(false);
    }

    // Create file in the given parent directory.
    // Returns the full path of the created file.
    public async Task<string> CreateFileAsync(string parentPath, string name, CancellationToken ct = default)
    {
        return await _ipc.CreateFileAsync(parentPath, name, ct).ConfigureAwait(false);
    }

    // Create a Windows shortcut in the given parent directory.
    // Returns the full path of the created .lnk file.
    public async Task<string> CreateShortcutAsync(
        string parentPath,
        string name,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        CancellationToken ct = default)
    {
        return await _ipc.CreateShortcutAsync(
            parentPath,
            name,
            targetPath,
            arguments,
            workingDirectory,
            iconPath,
            ct).ConfigureAwait(false);
    }

    // Permanently delete a file or directory.
    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        await _ipc.DeleteEntryAsync(path, ct).ConfigureAwait(false);
    }

    internal Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _ipc.DeleteArchiveMembersAsync(paths, CancellationToken.None);
    }

    // Move files to the system trash. Throws FileOperationException with
    // IsTrashUnavailable = true if the trash service is unavailable.
    public async Task<string[]> TrashAsync(string[] paths, CancellationToken ct = default)
    {
        return await _ipc.MoveToTrashAsync(paths, ct).ConfigureAwait(false);
    }

    public Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken ct = default)
    {
        return _ipc.RestoreRecycleBinAsync(paths, ct);
    }

    /// <summary>
    /// Moves each path to the Recycle Bin, going on past one that fails, and answers one outcome for each
    /// path in order: what was done is known even when another path failed.
    /// </summary>
    public Task<PathOutcome[]> TrashEachAsync(string[] paths, CancellationToken ct = default)
    {
        return _ipc.MoveToTrashEachAsync(paths, ct);
    }

    internal async Task<PathOutcome> RemoveCleanupFileAsync(CleanupFile file, bool permanent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The reviewed operation is one file. Do not lose its receipt after the request was sent.
        var outcome = await _ipc.RemoveCleanupFileAsync(file, permanent, CancellationToken.None).ConfigureAwait(false);
        if (!string.Equals(outcome.Path, file.Path, StringComparison.Ordinal))
            throw new IOException("The file service returned a cleanup result for a different path. Refresh the folder.");
        return outcome;
    }

    /// <summary>Restores each Recycle Bin item, going on past one that fails; one outcome for each item, in order.</summary>
    public Task<PathOutcome[]> RestoreRecycleBinEachAsync(string[] paths, CancellationToken ct = default)
    {
        return _ipc.RestoreRecycleBinEachAsync(paths, ct);
    }

    public Task EmptyRecycleBinAsync(CancellationToken ct = default)
    {
        return _ipc.EmptyRecycleBinAsync(ct);
    }

    // Rename a file or directory. Returns the new full path.
    public async Task<string> RenameAsync(string path, string newName, CancellationToken ct = default)
    {
        return await _ipc.RenameEntryAsync(path, newName, ct).ConfigureAwait(false);
    }

    // Batch rename. Returns the new full paths.
    public async Task<string[]> BatchRenameAsync(RenameRequest[] entries, CancellationToken ct = default)
    {
        return await _ipc.BatchRenameAsync(entries, ct).ConfigureAwait(false);
    }

    // Copy items to a destination with conflict resolution.
    // conflictAction: "error", "skip", "replace", "rename", "keep-both"
    // Returns transfer results.
    // useSavedScan: the copy goes by the scans earlier copies saved, and does not read the folders they
    // finished. Without it everything is read.
    public Task<TransferResult[]> CopyAsync(
        string[] sources,
        string destination,
        string conflictAction,
        IProgress<ProgressUpdate>? progress = null,
        Action<string>? operationStarted = null,
        CancellationToken ct = default,
        IProgress<TuningUpdate>? tuning = null,
        TransferPolicy? policy = null,
        bool useSavedScan = false)
    {
        return RunTransferAsync(
            "copy",
            sources,
            destination,
            (ipc, operationId, token) => useSavedScan
                ? ipc.CopyWithSavedScanAsync(sources, destination, operationId, conflictAction, token)
                : ipc.CopyWithProgressAsync(sources, destination, operationId, conflictAction, token),
            progress,
            operationStarted,
            ct, tuning, policy);
    }

    // Move items to a destination with conflict resolution.
    public Task<TransferResult[]> MoveAsync(
        string[] sources,
        string destination,
        string conflictAction,
        IProgress<ProgressUpdate>? progress = null,
        Action<string>? operationStarted = null,
        CancellationToken ct = default,
        IProgress<TuningUpdate>? tuning = null,
        TransferPolicy? policy = null)
    {
        return RunTransferAsync(
            "move",
            sources,
            destination,
            (ipc, operationId, token) => ipc.MoveWithProgressAsync(
                sources, destination, operationId, conflictAction, token),
            progress,
            operationStarted,
            ct, tuning, policy);
    }

    // Targeted retry: transfer exactly these files to their exact destinations,
    // each with its own conflict action, after the user resolved a reported failure.
    public Task<TransferResult[]> CopyItemsAsync(
        TransferItemRequest[] items,
        string destination,
        IProgress<ProgressUpdate>? progress = null,
        Action<string>? operationStarted = null,
        CancellationToken ct = default,
        IProgress<TuningUpdate>? tuning = null,
        TransferPolicy? policy = null,
        bool useSavedScan = false)
    {
        return RunTransferAsync(
            "copy",
            items.Select(item => item.Source).ToArray(),
            destination,
            (ipc, operationId, token) => useSavedScan
                ? ipc.CopyItemsWithSavedScanAsync(items, destination, operationId, token)
                : ipc.CopyItemsWithProgressAsync(items, destination, operationId, token),
            progress,
            operationStarted,
            ct, tuning, policy);
    }

    public Task<TransferResult[]> MoveItemsAsync(
        TransferItemRequest[] items,
        string destination,
        IProgress<ProgressUpdate>? progress = null,
        Action<string>? operationStarted = null,
        CancellationToken ct = default,
        IProgress<TuningUpdate>? tuning = null,
        TransferPolicy? policy = null)
    {
        return RunTransferAsync(
            "move",
            items.Select(item => item.Source).ToArray(),
            destination,
            (ipc, operationId, token) => ipc.MoveItemsWithProgressAsync(
                items, destination, operationId, token),
            progress,
            operationStarted,
            ct, tuning, policy);
    }

    private async Task<TransferResult[]> RunTransferAsync(
        string operationType,
        string[] sources,
        string destination,
        Func<ISimpleFileIpc, string, CancellationToken, Task<TransferResult[]>> invoke,
        IProgress<ProgressUpdate>? progress,
        Action<string>? operationStarted,
        CancellationToken ct,
        IProgress<TuningUpdate>? tuning,
        TransferPolicy? policy)
    {
        var ipc = _ipc;
        var operationId = GenerateOperationId();
        _journal?.Started(operationType, operationId, sources, destination);
        // For the journal line that ends the pass: how long it took and how far the readout got.
        var started = System.Diagnostics.Stopwatch.StartNew();
        ProgressUpdate? lastProgress = null;
        using var journalProgress = _journal is null ? null : ipc.On<ProgressUpdate>(Protocol.OperationProgressEvent, update =>
        {
            if (update.OperationId == operationId) lastProgress = update;
        });
        OperationSummary Summary(
            IReadOnlyCollection<TransferResult>? committed,
            IReadOnlyCollection<TransferResult>? skipped = null,
            IReadOnlyList<TransferFailure>? failures = null) => new()
        {
            Duration = started.Elapsed,
            Bytes = lastProgress?.Current,
            TotalBytes = lastProgress?.Total,
            Files = lastProgress?.CurrentFiles,
            TotalFiles = lastProgress?.TotalFiles,
            Items = committed?.Count,
            Skipped = skipped is { Count: > 0 } ? skipped.Count : null,
            Failures = failures,
        };
        IDisposable? subscription = null;
        var receipts = new TransferReceiptCollector(operationId);
        using var changesSubscription = ipc.On<TransferChangeChunk>(Protocol.TransferChangesEvent, receipts.AddChanges);
        using var resultsSubscription = ipc.On<TransferResultChunk>(Protocol.TransferResultsEvent, receipts.AddResults);
        using var tuningSubscription = tuning is null ? null : ipc.On<TuningUpdate>(Protocol.TransferTuningEvent, update =>
        {
            if (update.OperationId == operationId) tuning.Report(update);
        });
        IDisposable? cancelRegistration = null;
        var cancellationLock = new object();
        Task? backendCancellation = null;
        var dispatched = false;

        Task RequestBackendCancellationAsync()
        {
            lock (cancellationLock)
            {
                return backendCancellation ??= CancelOperationBestEffortAsync(ipc, operationId);
            }
        }

        if (progress != null)
        {
            subscription = ipc.On<ProgressUpdate>(Protocol.OperationProgressEvent, update =>
            {
                if (update.OperationId == operationId)
                    progress.Report(update);
            });
        }

        try
        {
            // Running from here until the clean-up below, so the task's own settings, saved now
            // or from the Transfers window later, are kept for as long as it runs.
            TransferPolicyStore.MarkRunning(operationId);
            // Notify the row on the caller's context only when setup is complete. Losing the
            // settings connection before dispatch leaves no transfer to reconcile.
            if (policy is not null) await TransferPolicyStore.SetOverrideAsync(this, operationId, policy, ct);
            ct.ThrowIfCancellationRequested();
            operationStarted?.Invoke(operationId);
            ct.ThrowIfCancellationRequested();
            // Keep awaiting the backend result after cancellation so all workers
            // have joined and staging cleanup is finished before the UI is terminal.
            // Register after sending, preventing cancel from preceding the operation.
            dispatched = true;
            var transfer = invoke(ipc, operationId, CancellationToken.None);
            if (ct.CanBeCanceled)
                cancelRegistration = ct.Register(() => _ = RequestBackendCancellationAsync());
            var results = receipts.Complete(await transfer.ConfigureAwait(false));
            if (ct.IsCancellationRequested)
            {
                throw new TransferCanceledException(
                    operationId,
                    results,
                    RemainingSources(sources, results),
                    ct);
            }

            _journal?.Completed(operationType, operationId, Summary(results));
            return results;
        }
        catch (OperationCanceledException exception)
        {
            if (dispatched && ct.IsCancellationRequested)
            {
                await RequestBackendCancellationAsync().ConfigureAwait(false);
            }

            if (dispatched && exception is not TransferCanceledException)
            {
                // The caller's token cannot interrupt the wait for the receipt. A cancelled
                // pipe write or a shutdown during that wait leaves the destination uncertain.
                var lost = IpcException.Transport(
                    "The file service did not confirm the transfer. Check the source and destination.", exception);
                _journal?.Failed(operationType, operationId, lost, Summary(committed: null));
                throw lost;
            }
            _journal?.Cancelled(operationType, operationId, Summary(committed: null));
            if (exception is TransferCanceledException) throw;
            throw new TransferCanceledException(operationId, [], [.. sources], ct);
        }
        catch (IpcException exception) when (dispatched && TryGetTransferOutcome(exception, out var outcome))
        {
            try { receipts.Complete(outcome); }
            catch (IOException invalid)
            {
                _journal?.Failed(operationType, operationId, invalid, Summary(committed: null));
                throw;
            }
            if (string.Equals(outcome.Status, "cancelled", StringComparison.Ordinal)
                && !TransferHoldReview.Required(exception.Message, outcome))
            {
                _journal?.Cancelled(operationType, operationId, Summary(outcome.Committed, outcome.Skipped));
                throw new TransferCanceledException(operationId, outcome, ct);
            }
            _journal?.Failed(operationType, operationId, exception,
                Summary(outcome.Committed, outcome.Skipped, outcome.Failed));
            throw new TransferOperationException(exception.Message, outcome, exception);
        }
        catch (Exception exception)
        {
            _journal?.Failed(operationType, operationId, exception, Summary(committed: null));
            throw;
        }
        finally
        {
            cancelRegistration?.Dispose();
            subscription?.Dispose();
            TransferPolicyStore.MarkFinished(operationId);
            try { await TransferPolicyStore.SetOverrideAsync(this, operationId, null).ConfigureAwait(false); }
            catch (Exception exception) { System.Diagnostics.Debug.WriteLine($"Transfer override cleanup: {exception.Message}"); }
        }
    }

    private static string[] RemainingSources(string[] sources, TransferResult[] committed)
    {
        if (sources.Length == 0)
        {
            return [];
        }

        if (committed.Length == 0)
        {
            return [.. sources];
        }

        var committedSources = new HashSet<string>(
            committed.Select(result => result.Source),
            StringComparer.OrdinalIgnoreCase);
        return sources
            .Where(source => !committedSources.Contains(source))
            .ToArray();
    }

    private static bool TryGetTransferOutcome(
        IpcException exception,
        out TransferBatchOutcome outcome)
    {
        outcome = new TransferBatchOutcome();
        if (exception.ErrorData is not JsonElement data)
        {
            return false;
        }

        try
        {
            var parsed = data.Deserialize<TransferBatchOutcome>();
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.OperationId))
            {
                return false;
            }

            outcome = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private volatile bool _stopsOnClose;

    /// <summary>
    /// SumaFile is closing. From here on a cancelled token sends no <c>cancel_operation</c>: a transfer the
    /// file service is told to cancel deletes what it wrote, and one it sees its app leave is stopped, with
    /// the large files it was copying kept to be continued at the next start.
    /// </summary>
    public void StopTransfersOnClose() => _stopsOnClose = true;

    /// <summary>
    /// Deletes the large files that were kept to be continued for the supplied receipts. Nothing is asked
    /// of the file service when no receipts are supplied or once SumaFile is closing. Closing keeps
    /// what a cancel deletes.
    /// </summary>
    public Task<KeptFilesDiscarded> DiscardKeptFilesAsync(IReadOnlyList<TransferKept> checkpoints, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        return checkpoints.Count == 0 || _stopsOnClose
            ? Task.FromResult(new KeptFilesDiscarded())
            : _ipc.DiscardKeptFilesAsync(checkpoints, ct);
    }

    private async Task CancelOperationBestEffortAsync(ISimpleFileIpc ipc, string operationId)
    {
        if (_stopsOnClose)
        {
            return;
        }

        try
        {
            await ipc.CancelOperationAsync(operationId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // Cancel an in-progress operation.
    public async Task CancelOperationAsync(string operationId, CancellationToken ct = default)
    {
        await _ipc.CancelOperationAsync(operationId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pauses a running copy or move. True when the service paused it; false when it runs no transfer with this
    /// ID (its pass has not begun, or has ended).
    /// </summary>
    public Task<bool> PauseOperationAsync(string operationId, CancellationToken ct = default) =>
        _ipc.PauseOperationAsync(operationId, ct);

    /// <summary>Lets a paused copy or move go on. False when the service runs no transfer with this ID.</summary>
    public Task<bool> ResumeOperationAsync(string operationId, CancellationToken ct = default) =>
        _ipc.ResumeOperationAsync(operationId, ct);

    /// <summary>The drives a transfer touches, for the queue of the Transfers window.</summary>
    public Task<TransferDrive[]> TransferDrivesAsync(string[] sources, string destination, CancellationToken ct = default) =>
        _ipc.TransferDrivesAsync(sources, destination, ct);

    internal Task<string> ReviewTransferHoldAsync(string destination, string expected, CancellationToken ct) =>
        _ipc.ReviewTransferHoldAsync(destination, expected, ct);

    public async Task<SearchResult[]> SearchAsync(
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        Action<int>? onComplete = null,
        CancellationToken ct = default)
    {
        return await _ipc.SearchFilesAsync(options, onBatch, onComplete, ct).ConfigureAwait(false);
    }

    public async Task CancelSearchAsync(string searchId, CancellationToken ct = default)
    {
        await _ipc.CancelSearchAsync(searchId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns true if the given folder path is included in the Windows Search
    /// Indexer crawl scope. When true, <see cref="SearchIndexAsync"/> can
    /// return near-instant results without a filesystem walk.
    /// </summary>
    public static bool IsPathIndexed(string folderPath)
    {
        return WindowsSearchService.IsPathIndexed(folderPath);
    }

    /// <summary>
    /// Queries the Windows Search Indexer directly for files matching the given
    /// criteria. This bypasses the Rust IPC backend and uses the OLE DB
    /// Search.CollatorDSO provider for near-instant results on indexed locations.
    /// </summary>
    public async Task<SearchResult[]> SearchIndexAsync(
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        Action<int>? onComplete = null,
        CancellationToken ct = default)
    {
        var results = await WindowsSearchService.SearchIndexAsync(
            options.Query,
            options.SearchPath,
            options,
            onBatch,
            ct).ConfigureAwait(false);

        onComplete?.Invoke(results.Length);
        return results;
    }

    public async Task WatchDirectoryAsync(string path, CancellationToken ct = default)
    {
        await _ipc.WatchDirectoryAsync(path, ct).ConfigureAwait(false);
    }

    public async Task WatchDirectoriesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var filtered = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (filtered.Length == 0)
        {
            await _ipc.UnwatchDirectoryAsync(ct).ConfigureAwait(false);
            return;
        }

        if (_ipc is NamedPipeJsonClient pipeClient)
        {
            await pipeClient.WatchDirectoriesAsync(filtered, ct).ConfigureAwait(false);
            return;
        }

        await _ipc.WatchDirectoryAsync(filtered[0], ct).ConfigureAwait(false);
    }

    public Task<DirectoryListing> ListDirectoryAsync(string path, CancellationToken ct = default)
    {
        return _ipc.ListDirectoryAsync(path, cancellationToken: ct,
            options: new ListDirectoryOptions { FinalEntries = false });
    }

    public async Task UnwatchDirectoryAsync(CancellationToken ct = default)
    {
        await _ipc.UnwatchDirectoryAsync(ct).ConfigureAwait(false);
    }

    public Task<string> CopyEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default)
    {
        return _ipc.CopyEntryResolvedAsync(source, destination, conflictAction, ct);
    }

    public Task<string> MoveEntryResolvedAsync(
        string source,
        string destination,
        string conflictAction,
        CancellationToken ct = default)
    {
        return _ipc.MoveEntryResolvedAsync(source, destination, conflictAction, ct);
    }

    public Task<FileEntry> GetEntryInfoAsync(string path, CancellationToken ct = default)
    {
        return _ipc.GetEntryInfoAsync(path, ct);
    }

    public Task<TreeNode[]> ListSubdirectoriesAsync(string path, CancellationToken ct = default)
    {
        return _ipc.ListSubdirectoriesAsync(path, ct);
    }

    public async Task<ulong> CalculateFolderSizeAsync(string path, CancellationToken ct = default)
    {
        var ipc = _ipc;
        try
        {
            return await ipc.CalculateFolderSizeAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryCancelBestEffortAsync(cancelCt => ipc.CancelFolderSizeAsync(path, cancelCt)).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<FolderMetrics> GetFolderMetricsAsync(string path, CancellationToken ct = default)
    {
        var ipc = _ipc;
        try
        {
            return await ipc.GetFolderMetricsAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryCancelBestEffortAsync(cancelCt => ipc.CancelFolderMetricsAsync(path, cancelCt)).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ulong> CountFolderItemsAsync(string path, CancellationToken ct = default)
    {
        var ipc = _ipc;
        try
        {
            return await ipc.CountFolderItemsAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryCancelBestEffortAsync(cancelCt => ipc.CancelFolderItemCountAsync(path, cancelCt)).ConfigureAwait(false);
            throw;
        }
    }

    // Open a file in the default application.
    public async Task OpenFileAsync(string path, CancellationToken ct = default)
    {
        await _ipc.OpenFileAsync(path, ct).ConfigureAwait(false);
    }

    // Reveal a file in Windows Explorer.
    public async Task RevealInFolderAsync(string path, CancellationToken ct = default)
    {
        await _ipc.RevealInFolderAsync(path, ct).ConfigureAwait(false);
    }

    public async Task OpenExternalUrlAsync(string url, CancellationToken ct = default)
    {
        await _ipc.OpenExternalUrlAsync(url, ct).ConfigureAwait(false);
    }

    public Task<ArchiveInfo> ListArchiveAsync(string path, CancellationToken ct = default)
    {
        return _ipc.ListArchiveAsync(path, ct);
    }

    public Task<ArchiveCapabilities> GetArchiveCapabilitiesAsync(CancellationToken ct = default)
    {
        return _ipc.GetArchiveCapabilitiesAsync(ct);
    }

    public async Task ExtractArchiveAsync(string archivePath, string destination, CancellationToken ct = default)
    {
        await _ipc.ExtractArchiveAsync(archivePath, destination, operationId: null, ct).ConfigureAwait(false);
    }

    public async Task CreateArchiveAsync(
        string[] paths,
        string archivePath,
        string format,
        CancellationToken ct = default)
    {
        await _ipc.CreateArchiveAsync(paths, archivePath, format, operationId: null, ct: ct).ConfigureAwait(false);
    }

    /// <summary>The protocol's <c>cancel.cancelledMessage</c>: the exact reply text of a cancelled archive operation.</summary>
    internal const string ArchiveCancelledMessage = "Archive operation cancelled";

    /// <summary>
    /// Extracts with an <c>archive-</c> operation id, so the service reports <c>operation-progress</c> for it and
    /// <c>cancel_operation</c> can stop it. Cancelling <paramref name="ct"/> sends one cancel and keeps awaiting the
    /// reply, so the call ends only once the service has stopped; it then throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task ExtractArchiveTrackedAsync(
        string archivePath,
        string destination,
        IProgress<ProgressUpdate> progress,
        Action<string>? operationStarted,
        CancellationToken ct)
        => RunTrackedArchiveOperationAsync(
            (ipc, operationId) => ipc.ExtractArchiveAsync(archivePath, destination, operationId, CancellationToken.None),
            progress,
            operationStarted,
            ct);

    /// <summary>Creates an archive as a tracked operation; see <see cref="ExtractArchiveTrackedAsync"/>.</summary>
    public Task CreateArchiveTrackedAsync(
        string[] paths,
        string archivePath,
        string format,
        IProgress<ProgressUpdate> progress,
        Action<string>? operationStarted,
        CancellationToken ct,
        string? compression = null)
        => RunTrackedArchiveOperationAsync(
            (ipc, operationId) => ipc.CreateArchiveAsync(paths, archivePath, format, operationId, compression, CancellationToken.None),
            progress,
            operationStarted,
            ct);

    private async Task RunTrackedArchiveOperationAsync(
        Func<ISimpleFileIpc, string, Task> invoke,
        IProgress<ProgressUpdate> progress,
        Action<string>? operationStarted,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var ipc = _ipc;
        var operationId = $"archive-{Guid.NewGuid():N}";
        ct.ThrowIfCancellationRequested();
        operationStarted?.Invoke(operationId);
        using var subscription = ipc.On<ProgressUpdate>(Protocol.OperationProgressEvent, update =>
        {
            if (string.Equals(update.OperationId, operationId, StringComparison.Ordinal))
            {
                progress.Report(update);
            }
        });

        // Send first and register the cancel after, so the service always sees the operation before its cancel.
        // The request itself is never cancelled: the reply is awaited until the service has stopped the engine.
        var request = invoke(ipc, operationId);
        var cancelSent = 0;
        using var registration = ct.Register(() =>
        {
            if (Interlocked.Exchange(ref cancelSent, 1) == 0)
            {
                _ = CancelOperationBestEffortAsync(ipc, operationId);
            }
        });
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (IpcException exception) when (
            ct.IsCancellationRequested
            || string.Equals(exception.Message, ArchiveCancelledMessage, StringComparison.Ordinal))
        {
            throw new OperationCanceledException(ArchiveCancelledMessage, exception, ct);
        }

        ct.ThrowIfCancellationRequested();
    }

    public Task<FilePreview> ReadFilePreviewAsync(string path, ulong? maxSize = null, CancellationToken ct = default)
    {
        return _ipc.ReadFilePreviewAsync(path, maxSize, ct);
    }

    /// <summary>
    /// A picture of <paramref name="path"/> for the preview pane, decoded by the file service's media process.
    /// Throws when the format is not one it decodes or the file cannot be decoded.
    /// </summary>
    public Task<EncodedImage> RenderImagePreviewAsync(
        string path,
        uint maxDimension = ThumbnailRouting.PreviewMaxDimension,
        CancellationToken ct = default)
    {
        return _ipc.RenderImagePreviewAsync(path, maxDimension, ct);
    }

    /// <summary>
    /// <see cref="RenderImagePreviewAsync"/> for the file a selection has just landed on. The request is sent once
    /// <see cref="ThumbnailRouting.PreviewRequestDelay"/> has passed, and not at all when <paramref name="ct"/> is
    /// cancelled first: a file the selection only passed over never reaches the service.
    /// </summary>
    public Task<EncodedImage> RenderImagePreviewDebouncedAsync(string path, CancellationToken ct)
    {
        return RenderImagePreviewDebouncedAsync(path, ThumbnailRouting.PreviewRequestDelay, ct);
    }

    internal async Task<EncodedImage> RenderImagePreviewDebouncedAsync(string path, TimeSpan delay, CancellationToken ct)
    {
        await Task.Delay(delay, ct).ConfigureAwait(false);
        return await RenderImagePreviewAsync(path, ThumbnailRouting.PreviewMaxDimension, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The picture Quick Look shows for an image file. A format the media process decodes is asked for at screen
    /// size, as the preview pane asks for it; every other picture, and one the media process has no picture for,
    /// is its 512-pixel thumbnail.
    /// </summary>
    public Task<byte[]> RenderQuickLookImageAsync(string path, CancellationToken ct)
    {
        return RenderQuickLookImageAsync(path, ThumbnailRouting.PreviewRequestDelay, ct);
    }

    internal async Task<byte[]> RenderQuickLookImageAsync(string path, TimeSpan delay, CancellationToken ct)
    {
        if (ThumbnailRouting.PreviewsThroughService(path))
        {
            try
            {
                var picture = await RenderImagePreviewDebouncedAsync(path, delay, ct).ConfigureAwait(false);
                if (picture.Data.Length > 0)
                {
                    return picture.Data;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // The media process has no picture for this file: not installed, too large, damaged, or timed out.
            }
        }

        return await GenerateThumbnailAsync(path, 512, ct).ConfigureAwait(false);
    }

    public Task<byte[]> GenerateThumbnailAsync(string path, uint size = 256, CancellationToken ct = default)
    {
        return _ipc.GenerateThumbnailAsync(path, size, ct);
    }

    /// <summary>
    /// A JPEG of the frame <paramref name="positionPercent"/> of the way through the video at
    /// <paramref name="path"/>, from the file service's video process.
    /// </summary>
    public Task<byte[]> GenerateVideoThumbnailAsync(string path, uint size, int positionPercent, CancellationToken ct = default)
    {
        return _ipc.GenerateVideoThumbnailAsync(path, size, positionPercent, ct);
    }

    /// <summary>
    /// <see cref="GenerateVideoThumbnailAsync"/> for the picture beside the preview pane's frame choices. The
    /// request is sent once <see cref="ThumbnailRouting.PreviewRequestDelay"/> has passed, and not at all when
    /// <paramref name="ct"/> is cancelled first: a video the selection only passed over never reaches the
    /// service, which would otherwise decode it to the end.
    /// Once sent it is waited for, whatever <paramref name="ct"/> does.
    /// </summary>
    public Task<byte[]> GenerateVideoFramePictureAsync(string path, uint size, int positionPercent, CancellationToken ct)
    {
        return GenerateVideoFramePictureAsync(path, size, positionPercent, ThumbnailRouting.PreviewRequestDelay, ct);
    }

    internal async Task<byte[]> GenerateVideoFramePictureAsync(
        string path,
        uint size,
        int positionPercent,
        TimeSpan delay,
        CancellationToken ct)
    {
        await Task.Delay(delay, ct).ConfigureAwait(false);
        // Sent, the request is waited for to its end: cancelling only stops the wait here, and the service
        // decodes the frame all the same. With the wait dropped the pane's one slot was free again while the
        // service still worked, and a selection moving over several videos had the service decode them at once.
        return await GenerateVideoThumbnailAsync(path, size, positionPercent, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The video thumbnails decoded since the file service started, and by whom.</summary>
    public Task<MediaStatus> GetMediaStatusAsync(CancellationToken ct = default)
    {
        return _ipc.GetMediaStatusAsync(ct);
    }

    /// <summary>
    /// Compares <paramref name="sources"/> with what the folder <paramref name="destination"/> holds under
    /// their names, through their subfolders. Nothing is copied or changed at either side. The comparison has an
    /// ID like a transfer, told to <paramref name="operationStarted"/> before it starts: Pause and Cancel find it
    /// by that.
    /// </summary>
    public async Task<TransferComparison> CompareAsync(
        string[] sources,
        string destination,
        IProgress<ProgressUpdate>? progress = null,
        Action<string>? operationStarted = null,
        CancellationToken ct = default,
        IProgress<TuningUpdate>? tuning = null)
    {
        var ipc = _ipc;
        var operationId = GenerateOperationId();
        operationStarted?.Invoke(operationId);
        using var progressSubscription = progress is null ? null : ipc.On<ProgressUpdate>(Protocol.OperationProgressEvent, update =>
        {
            if (update.OperationId == operationId) progress.Report(update);
        });
        using var tuningSubscription = tuning is null ? null : ipc.On<TuningUpdate>(Protocol.TransferTuningEvent, update =>
        {
            if (update.OperationId == operationId) tuning.Report(update);
        });
        ct.ThrowIfCancellationRequested();
        // The answer is awaited after a cancel as well, so that the service has stopped reading before the row
        // says Cancelled. The cancel is registered after the request is sent: it cannot come before it.
        var comparison = ipc.CompareWithProgressAsync(sources, destination, operationId, CancellationToken.None);
        using var cancel = ct.CanBeCanceled
            ? ct.Register(() => _ = CancelOperationBestEffortAsync(ipc, operationId))
            : default;
        try
        {
            var result = await comparison.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (IpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// Asks the file service what is in the way of a transfer before it starts. Nothing is when the answer has
    /// no findings.
    /// </summary>
    public Task<TransferPreflight> PreflightRetryAsync(RetryFile[] files, string destination, bool move, CancellationToken ct = default)
        => _ipc.PreflightRetryAsync(files, destination, move, ct);

    public Task<TransferPreflight> PreflightTransferAsync(string[] sources, string destination, bool move, CancellationToken ct = default)
    {
        return _ipc.PreflightTransferAsync(sources, destination, move ? "move" : "copy", ct);
    }

    /// <summary>
    /// Asks the file service to clean up what transfers that were cut short left, and answers what it did.
    /// Nothing was done when every count is zero.
    /// </summary>
    public Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default)
    {
        return _ipc.RecoverInterruptedTransfersAsync(ct);
    }

    public Task<ThumbnailResult[]> GenerateThumbnailsAsync(string[] paths, uint size = 128, CancellationToken ct = default)
    {
        return _ipc.GenerateThumbnailsAsync(paths, size, ct);
    }

    public async Task OpenFileWithAsync(string path, string application, CancellationToken ct = default)
    {
        await _ipc.OpenFileWithAsync(path, application, ct).ConfigureAwait(false);
    }

    public Task<FileComparison> CompareFilesAsync(string pathA, string pathB, CancellationToken ct = default)
    {
        return _ipc.CompareFilesAsync(pathA, pathB, ct);
    }

    /// <summary>
    /// A token that stays the same while <paramref name="path"/> names the same file or folder, or null when the
    /// drive cannot tell, the path is gone, or the file service cannot be asked: a caller that goes by it then
    /// goes without.
    /// </summary>
    public async Task<string?> GetFileIdentityAsync(string path, CancellationToken ct = default)
    {
        try
        {
            return await _ipc.GetFileIdentityAsync(path, ct).ConfigureAwait(false);
        }
        catch (IpcException)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes a link of <paramref name="kind"/> (<c>hard</c>, <c>symbolic</c>, <c>junction</c>) at
    /// <paramref name="linkPath"/>. Errors reach the caller: a taken name is a conflict, a missing right for a
    /// symbolic link is <see cref="IsNeedsElevation"/>.
    /// </summary>
    public Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default)
        => _ipc.CreateLinkAsync(kind, target, linkPath, ct);

    /// <summary>
    /// What Properties shows about a link or about a file's names, or null when the file service cannot be asked:
    /// Properties then goes without those rows.
    /// </summary>
    public async Task<LinkInfo?> GetLinkInfoAsync(string path, CancellationToken ct = default)
    {
        try
        {
            return await _ipc.GetLinkInfoAsync(path, ct).ConfigureAwait(false);
        }
        catch (IpcException)
        {
            return null;
        }
    }

    public Task<Checksums> ComputeChecksumAsync(string path, CancellationToken ct = default)
    {
        return _ipc.ComputeChecksumAsync(path, ct);
    }

    public Task<ImageMetadata> GetImageMetadataAsync(string path, CancellationToken ct = default)
    {
        return _ipc.GetImageMetadataAsync(path, ct);
    }

    public Task<FileMetadata> GetFileMetadataAsync(string path, CancellationToken ct = default)
    {
        return _ipc.GetFileMetadataAsync(path, ct);
    }

    public Task<Tag[]> GetAllTagsAsync(CancellationToken ct = default) => _ipc.GetAllTagsAsync(ct);
    public Task<Tag> CreateTagAsync(string name, string color, CancellationToken ct = default) => _ipc.CreateTagAsync(name, color, ct);
    public Task UpdateTagAsync(long id, string name, string color, CancellationToken ct = default) => _ipc.UpdateTagAsync(id, name, color, ct);
    public Task DeleteTagAsync(long id, CancellationToken ct = default) => _ipc.DeleteTagAsync(id, ct);
    public Task<Tag[]> GetTagsForPathAsync(string path, CancellationToken ct = default) => _ipc.GetTagsForPathAsync(path, ct);
    public Task SetTagsForPathAsync(string path, long[] tagIds, CancellationToken ct = default) => _ipc.SetTagsForPathAsync(path, tagIds, ct);
    public Task SetTagsForPathsAsync(string[] paths, long[] tagIds, string mode, CancellationToken ct = default) => _ipc.SetTagsForPathsAsync(paths, tagIds, mode, ct);
    public Task ValidateSearchAsync(SearchOptions options, CancellationToken ct = default) => _ipc.ValidateSearchAsync(options, ct);
    public Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken ct = default) => _ipc.ApplyLabelChangesAsync(changes, ct);
    public Task<LabelPage> GetLabelPageAsync(long after, long known, bool definitions, CancellationToken ct = default)
        => _ipc.GetLabelPageAsync(after, known, definitions, ct);
    public Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default) => _ipc.GetFileAnnotationsAsync(after, known, ct);
    public Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default) => _ipc.SetFileAnnotationsAsync(changes, ct);
    public Task<Dictionary<string, Tag[]>> GetAllFileTagsAsync(CancellationToken ct = default) => _ipc.GetAllFileTagsAsync(ct);
    public Task<string[]> GetFilesWithTagAsync(long tagId, CancellationToken ct = default) => _ipc.GetFilesWithTagAsync(tagId, ct);

    public Task<SmartFolder[]> LoadSmartFoldersAsync(CancellationToken ct = default) => _ipc.LoadSmartFoldersAsync(ct);
    public Task<SmartFolder[]> SaveSmartFolderAsync(SmartFolder folder, CancellationToken ct = default) => _ipc.SaveSmartFolderAsync(folder, ct);
    public Task<SmartFolder[]> DeleteSmartFolderAsync(string id, CancellationToken ct = default) => _ipc.DeleteSmartFolderAsync(id, ct);

    public Task<SessionCacheStats[]> SessionCacheAsync(ulong? budgetBytes = null, bool clear = false,
        CancellationToken ct = default) => _ipc.SessionCacheAsync(budgetBytes, clear, ct);

    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => _ipc.GetDbSettingAsync(key, ct);
    public async Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var result = await _ipc.GetDbSettingsAsync(keys.ToArray(), ct).ConfigureAwait(false);
        return result;
    }

    Task<bool> IAtomicSettingsBackend.TryUpdateSettingsAsync(IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct) => _ipc.UpdateDbSettingsAsync(expected, changes, ct);

    public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => _ipc.SetDbSettingAsync(key, value, ct);

    public Task<string> GetAppVersionAsync(CancellationToken ct = default) => _ipc.GetAppVersionAsync(ct);

    public Task<CleanupResult> DiskCleanupAsync(
        string directory,
        ulong? sizeThreshold = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default) =>
        RunJournaledScanAsync(
            "cleanup",
            [directory],
            progress,
            (ipc, operationId, token) => ipc.DiskCleanupAsync(directory, sizeThreshold, operationId, token),
            (ipc, operationId) => ipc.CancelDiskCleanupAsync(operationId, CancellationToken.None),
            ct);

    public Task<DuplicateCheckResult> DuplicateCheckAsync(
        string directory,
        DuplicateScanOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default) =>
        RunJournaledScanAsync(
            "duplicate-check",
            [directory],
            progress,
            (ipc, operationId, token) => ipc.DuplicateCheckAsync(directory, options, operationId, token),
            (ipc, operationId) => ipc.CancelDuplicateCheckAsync(operationId, CancellationToken.None),
            ct);

    private async Task<TResult> RunJournaledScanAsync<TResult>(
        string operationType,
        string[] sources,
        IProgress<ProgressUpdate>? progress,
        Func<ISimpleFileIpc, string, CancellationToken, Task<TResult>> invoke,
        Func<ISimpleFileIpc, string, Task>? cancelBackend,
        CancellationToken ct)
    {
        var ipc = _ipc;
        var operationId = GenerateOperationId();
        _journal?.Started(operationType, operationId, sources);
        IDisposable? subscription = null;
        IDisposable? cancelRegistration = null;
        var cancellationLock = new object();
        Task? backendCancellation = null;

        Task RequestBackendCancellationAsync()
        {
            if (cancelBackend is null)
            {
                return Task.CompletedTask;
            }

            lock (cancellationLock)
            {
                return backendCancellation ??= TryCancelBestEffortAsync(_ => cancelBackend(ipc, operationId));
            }
        }

        progress?.Report(new ProgressUpdate
        {
            OperationId = operationId,
            OperationType = operationType,
            Current = 0,
            Total = 0,
            CurrentItem = sources.FirstOrDefault() ?? string.Empty,
            Status = "queued",
        });

        if (progress != null)
        {
            subscription = ipc.On<ProgressUpdate>(Protocol.OperationProgressEvent, update =>
            {
                if (update.OperationId == operationId && update.OperationType == operationType)
                {
                    progress.Report(update);
                }
            });
        }

        if (ct.CanBeCanceled && cancelBackend is not null)
        {
            cancelRegistration = ct.Register(() =>
            {
                _ = RequestBackendCancellationAsync();
            });
        }

        try
        {
            var result = await invoke(ipc, operationId, ct).ConfigureAwait(false);
            _journal?.Completed(operationType, operationId);
            return result;
        }
        catch (OperationCanceledException)
        {
            await RequestBackendCancellationAsync().ConfigureAwait(false);
            _journal?.Cancelled(operationType, operationId);
            throw;
        }
        catch (Exception exception)
        {
            _journal?.Failed(operationType, operationId, exception);
            throw;
        }
        finally
        {
            cancelRegistration?.Dispose();
            subscription?.Dispose();
        }
    }

    public Task CancelDiskCleanupAsync(CancellationToken ct = default) => _ipc.CancelDiskCleanupAsync(ct: ct);
    public Task CancelDuplicateCheckAsync(CancellationToken ct = default) => _ipc.CancelDuplicateCheckAsync(ct: ct);

    /// <summary>Whether each group is still as the scan found it; see <see cref="ISimpleFileIpc.DuplicateVerifyAsync"/>.</summary>
    public Task<DuplicateGroupCheck[]> DuplicateVerifyAsync(DuplicateGroupToCheck[] groups, CancellationToken ct = default) =>
        DuplicateActionAsync((ipc, id) => ipc.DuplicateVerifyAsync(groups, ct, id), ct);

    public Task<HardLinkOutcome[]> DuplicateHardLinkAsync(DuplicateGroupToCheck group, CancellationToken ct = default) =>
        DuplicateActionAsync((ipc, id) => ipc.DuplicateHardLinkAsync(group, CancellationToken.None, id), ct);

    public Task<PathOutcome[]> DuplicateRemoveAsync(DuplicateGroupToCheck[] groups, bool permanent, CancellationToken ct = default) =>
        DuplicateActionAsync((ipc, id) => ipc.DuplicateRemoveAsync(groups, permanent, id, CancellationToken.None), ct);

    // Stop only this action. Keep listening for per-file results after cancelling a mutation so recycled
    // files can still be undone and the reported count includes files processed before the cancellation.
    private async Task<TResult> DuplicateActionAsync<TResult>(Func<ISimpleFileIpc, string, Task<TResult>> start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ipc = _ipc;
        var id = GenerateOperationId();
        var pending = start(ipc, id);
        using var registration = ct.Register(() => _ = TryCancelBestEffortAsync(token => ipc.CancelDuplicateCheckAsync(id, token)));
        return await pending.ConfigureAwait(false);
    }

    public Task CancelFolderSizeAsync(CancellationToken ct = default) => _ipc.CancelFolderSizeAsync(null, ct);
    public Task CancelFolderItemCountAsync(CancellationToken ct = default) => _ipc.CancelFolderItemCountAsync(null, ct);
    public Task CancelFolderMetricsAsync(CancellationToken ct = default) => _ipc.CancelFolderMetricsAsync(null, ct);

    private static async Task TryCancelBestEffortAsync(Func<CancellationToken, Task> cancel)
    {
        try
        {
            await cancel(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Cancellation is opportunistic; preserve the original canceled operation.
        }
    }

    public Task<AppAboutInfo> GetAppAboutInfoAsync(CancellationToken ct = default) => _ipc.GetAppAboutInfoAsync(ct);
    public Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default) => _ipc.CheckForUpdateAsync(ct);

    public async Task InstallUpdateAsync(UpdateOffer offer, IProgress<long[]>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var ipc = _ipc;
        var operationId = GenerateOperationId();
        _journal?.Started("update", operationId);
        IDisposable? subscription = null;
        if (progress != null)
        {
            subscription = ipc.On<long[]>(Protocol.UpdateChunkEvent, update =>
            {
                progress.Report(update);
            });
        }
        try
        {
            await ipc.InstallUpdateAsync(offer, ct).ConfigureAwait(false);
            _journal?.Completed("update", operationId);
        }
        catch (OperationCanceledException)
        {
            _journal?.Cancelled("update", operationId);
            throw;
        }
        catch (Exception exception)
        {
            _journal?.Failed("update", operationId, exception);
            throw;
        }
        finally
        {
            subscription?.Dispose();
        }
    }

    public Task OpenTerminalAsync(string path, CancellationToken ct = default) => _ipc.OpenTerminalAsync(path, ct);
    public Task OpenPowershellAdminAsync(string path, CancellationToken ct = default) => _ipc.OpenPowershellAdminAsync(path, ct);

    // Check if an IpcException represents a conflict.
    public static bool IsConflict(Exception ex)
        => ex.Message.StartsWith(Protocol.PrefixConflict, StringComparison.Ordinal)
            || (ex is TransferOperationException transfer
                && transfer.Outcome.Failed.Length > 0
                && transfer.Outcome.Failed.All(failure => failure.IsConflict));

    /// <summary>Whether a symbolic link failed for want of the right to make one.</summary>
    public static bool IsNeedsElevation(IpcException ex)
        => ex.Message.StartsWith(Protocol.PrefixNeedsElevation, StringComparison.Ordinal);

    // Check if an IpcException represents a trash unavailable error.
    public static bool IsTrashUnavailable(IpcException ex)
        => ex.Message.StartsWith(Protocol.PrefixTrashUnavailable, StringComparison.Ordinal);

    public static string TrashUnavailableMessage(IpcException ex)
    {
        var detail = StripPrefix(ex.Message, Protocol.PrefixTrashUnavailable);
        if (Contains(detail, "cannot find the file specified") || Contains(detail, "0x80070002"))
        {
            return "Windows could not move the selection to the Recycle Bin. The item may no longer be available, or this location may not support Recycle Bin operations. Refresh the folder and try again, or use Delete Permanently instead.";
        }

        return "The Recycle Bin is not available for this location. This can happen on network, virtual, or removable drives.";
    }

    private static string StripPrefix(string message, string prefix)
    {
        return message.StartsWith(prefix, StringComparison.Ordinal)
            ? message[prefix.Length..].Trim()
            : message.Trim();
    }

    private static bool Contains(string value, string text)
        => value.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;

    // Independent windows share the on-disk recovery area. Give each process its own numeric range.
    private static long _operationCounter = (long)Environment.ProcessId << 32;

    private static string GenerateOperationId()
    {
        var counter = Interlocked.Increment(ref _operationCounter);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"op_{timestamp}_{counter}";
    }
}
