import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const repoRoot = path.resolve(__dirname, '..');
const schemaDir = path.join(repoRoot, 'ipc', 'schema', 'v1');
const checkOnly = process.argv.includes('--check');

function readJson(relativePath) {
  return JSON.parse(fs.readFileSync(path.join(schemaDir, relativePath), 'utf8'));
}

function fail(message) {
  console.error(`IPC binding generation failed: ${message}`);
  process.exit(1);
}

function quote(value) {
  return JSON.stringify(value);
}

function pascalCase(name) {
  return name
    .split(/[._-]/)
    .filter(Boolean)
    .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
    .join('');
}

function screamingSnake(name) {
  return name
    .replace(/^ipc\./, '')
    .replace(/[.-]/g, '_')
    .toUpperCase();
}

function methodConstName(method) {
  if (method === 'ipc.handshake') return 'HandshakeMethod';
  if (method === 'ipc.health') return 'HealthMethod';
  if (method === 'ipc.shutdown') return 'ShutdownMethod';
  return `${pascalCase(method)}Method`;
}

function eventConstName(eventName) {
  return `${pascalCase(eventName)}Event`;
}

function rustMethodConstName(method) {
  if (method === 'ipc.handshake') return 'HANDSHAKE_METHOD';
  if (method === 'ipc.health') return 'HEALTH_METHOD';
  if (method === 'ipc.shutdown') return 'SHUTDOWN_METHOD';
  return `METHOD_${screamingSnake(method)}`;
}

function rustEventConstName(eventName) {
  return screamingSnake(eventName);
}

function writeOrCheck(relativePath, content) {
  const filePath = path.join(repoRoot, relativePath);
  const normalized = `${content.replace(/\r\n/g, '\n').replace(/\s+$/u, '')}\n`;
  if (checkOnly) {
    const existing = fs.existsSync(filePath)
      ? fs.readFileSync(filePath, 'utf8').replace(/\r\n/g, '\n')
      : '';
    if (existing !== normalized) {
      console.error(`${relativePath} is stale. Run npm run generate:ipc-bindings.`);
      process.exitCode = 1;
    }
    return;
  }

  fs.writeFileSync(filePath, normalized);
  console.log(`Generated ${relativePath}`);
}

const commands = readJson('commands.json');
const events = readJson('events.json');
const protocol = readJson('protocol.json');
const methods = commands.methods ?? {};
const methodNames = Object.keys(methods);
const controlMethods = methodNames.filter((name) => name.startsWith('ipc.'));
const domainMethods = methodNames.filter((name) => !name.startsWith('ipc.'));
const pilotMethods = Object.keys(commands.pilotMethods);
const emittedEvents = Object.keys(events.emitted ?? {});

for (const name of pilotMethods) {
  if (name.startsWith('ipc.') || Object.hasOwn(methods, name)) {
    fail(`pilot method ${name} overlaps the ordinary service contract.`);
  }
}
if (commands.domainMethodCount !== domainMethods.length) {
  fail(`commands.json domainMethodCount=${commands.domainMethodCount}, but found ${domainMethods.length} domain methods.`);
}
if (commands.protocolVersion !== protocol.protocolVersion || events.protocolVersion !== protocol.protocolVersion) {
  fail('schema protocol versions do not agree.');
}
for (const method of ['ipc.handshake', 'ipc.health', 'ipc.shutdown']) {
  if (!methods[method]) {
    fail(`commands.json is missing ${method}.`);
  }
}

const binaryTags = [
  {
    cs: 'BinaryListDirectoryChunk',
    rust: 'BINARY_LIST_DIRECTORY_CHUNK',
    tag: methods.list_directory?.binaryFrameTags?.chunk,
    name: 'list_directory.chunk',
  },
  {
    cs: 'BinaryListDirectoryResult',
    rust: 'BINARY_LIST_DIRECTORY_RESULT',
    tag: methods.list_directory?.binaryFrameTags?.result,
    name: 'list_directory.result',
  },
  {
    cs: 'BinarySearchResultsBatch',
    rust: 'BINARY_SEARCH_RESULTS_BATCH',
    tag: methods.search_files?.binaryFrameTags?.batch,
    name: 'search_files.batch',
  },
  {
    cs: 'BinarySearchResultsResult',
    rust: 'BINARY_SEARCH_RESULTS_RESULT',
    tag: methods.search_files?.binaryFrameTags?.result,
    name: 'search_files.result',
  },
  {
    cs: 'BinaryOperationProgress',
    rust: 'BINARY_OPERATION_PROGRESS',
    tag: events.emitted?.['operation-progress']?.binaryFrameTag,
    name: 'operation-progress',
  },
  {
    cs: 'BinaryFileChange',
    rust: 'BINARY_FILE_CHANGE',
    tag: events.emitted?.['file-change']?.binaryFrameTag,
    name: 'file-change',
  },
  {
    cs: 'BinaryThumbnailResult',
    rust: 'BINARY_THUMBNAIL_RESULT',
    tag: methods.generate_thumbnail?.binaryFrameTag,
    name: 'generate_thumbnail.result',
  },
  {
    cs: 'BinaryThumbnailsResult',
    rust: 'BINARY_THUMBNAILS_RESULT',
    tag: methods.generate_thumbnails?.binaryFrameTag,
    name: 'generate_thumbnails.result',
  },
  {
    cs: 'BinaryListingViewPage',
    rust: 'BINARY_LISTING_VIEW_PAGE',
    tag: methods.open_listing_view?.binaryFrameTag,
    name: 'open_listing_view.result',
  },
  {
    cs: 'BinaryImagePreviewResult',
    rust: 'BINARY_IMAGE_PREVIEW_RESULT',
    tag: methods.render_image_preview?.binaryFrameTag,
    name: 'render_image_preview.result',
  },
];
if (methods.get_listing_view_range?.binaryFrameTag !== methods.open_listing_view?.binaryFrameTag) {
  fail('open_listing_view and get_listing_view_range must share one binary frame tag.');
}
for (const tag of binaryTags) {
  if (!Number.isInteger(tag.tag)) {
    fail(`missing binary frame tag for ${tag.name}.`);
  }
}

const manualClientMethods = new Set(['ipc.handshake', 'list_directory', 'search_files', 'open_listing_view']);
// The host's plugin layer sends these itself; the typed client has no
// wrapper for them yet.
const intentionallyUnexposedClientMethods = new Set(['register_archive_engine', 'unregister_archive_engine']);
const wrappers = [
  { method: 'ipc.health', signature: 'public Task<HealthResult> HealthAsync(CancellationToken cancellationToken = default)', body: 'InvokeAsync<HealthResult>(Protocol.HealthMethod, new { }, cancellationToken)' },
  { method: 'ipc.shutdown', signature: 'public Task ShutdownAsync(CancellationToken cancellationToken = default)', body: 'InvokeAsync(Protocol.ShutdownMethod, new { }, cancellationToken)' },
  { method: 'get_app_version', signature: 'public Task<string> GetAppVersionAsync(CancellationToken cancellationToken = default)', body: 'InvokeAsync<string>(Protocol.GetAppVersionMethod, new { }, cancellationToken)' },
  { method: 'get_home_dir', signature: 'public Task<string> GetHomeDirAsync(CancellationToken cancellationToken = default)', body: 'InvokeAsync<string>(Protocol.GetHomeDirMethod, new { }, cancellationToken)' },
  {
    method: 'list_drives',
    block: [
      'public async Task<IReadOnlyList<DriveInfo>> ListDrivesAsync(CancellationToken cancellationToken = default)',
      '{',
      '    var drives = await InvokeAsync<DriveInfo[]>(Protocol.ListDrivesMethod, new { }, cancellationToken)',
      '        .ConfigureAwait(false);',
      '    return drives;',
      '}',
      '',
      'public async Task<IReadOnlyList<DriveInfo>> ListDrivesLightAsync(CancellationToken cancellationToken = default)',
      '{',
      '    var drives = await InvokeAsync<DriveInfo[]>(Protocol.ListDrivesMethod, new { mode = "light" }, cancellationToken)',
      '        .ConfigureAwait(false);',
      '    return drives;',
      '}',
    ],
  },
  { method: 'select_directory', signature: 'public Task SelectDirectoryAsync(string? defaultPath = null, CancellationToken cancellationToken = default)', body: 'InvokeAsync(Protocol.SelectDirectoryMethod, new SelectDirectoryParams { DefaultPath = defaultPath }, cancellationToken)' },
  { method: 'show_main_window', signature: 'public Task ShowMainWindowAsync(CancellationToken cancellationToken = default)', body: 'InvokeAsync(Protocol.ShowMainWindowMethod, new { }, cancellationToken)' },
  { method: 'get_db_setting', signature: 'public Task<string?> GetDbSettingAsync(string key, CancellationToken ct = default)', body: 'InvokeAsync<string?>(Protocol.GetDbSettingMethod, new { key }, ct)' },
  { method: 'get_db_settings', signature: 'public Task<Dictionary<string, string?>> GetDbSettingsAsync(string[] keys, CancellationToken ct = default)', body: 'InvokeAsync<Dictionary<string, string?>>(Protocol.GetDbSettingsMethod, new { keys }, ct)' },
  { method: 'update_db_settings', signature: 'public Task<bool> UpdateDbSettingsAsync(IReadOnlyDictionary<string, string?> expected, IReadOnlyDictionary<string, string?> changes, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.UpdateDbSettingsMethod, new { expected, changes }, ct)' },
  { method: 'set_db_setting', signature: 'public Task SetDbSettingAsync(string key, string value, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.SetDbSettingMethod, new { key, value }, ct)' },
  { method: 'create_directory', signature: 'public Task<string> CreateDirectoryAsync(string path, string name, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.CreateDirectoryMethod, new { path, name }, ct)' },
  { method: 'create_file', signature: 'public Task<string> CreateFileAsync(string path, string name, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.CreateFileMethod, new { path, name }, ct)' },
  { method: 'create_link', signature: 'public Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default)', body: 'InvokeAsync<CreatedLink>(Protocol.CreateLinkMethod, new { kind, target, linkPath }, ct)' },
  { method: 'create_shortcut', signature: 'public Task<string> CreateShortcutAsync(string path, string name, string targetPath, string? arguments = null, string? workingDirectory = null, string? iconPath = null, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.CreateShortcutMethod, new { path, name, targetPath, arguments, workingDirectory, iconPath }, ct)' },
  { method: 'delete_entry', signature: 'public Task DeleteEntryAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.DeleteEntryMethod, new { path }, ct)' },
  { method: 'delete_archive_members', signature: 'public Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.DeleteArchiveMembersMethod, new { paths }, ct)' },
  { method: 'move_to_trash', signature: 'public Task<string[]> MoveToTrashAsync(string[] paths, CancellationToken ct = default)', body: 'InvokeAsync<string[]>(Protocol.MoveToTrashMethod, new { paths }, ct)' },
  { method: 'restore_recycle_bin', signature: 'public Task<string[]> RestoreRecycleBinAsync(string[] paths, CancellationToken ct = default)', body: 'InvokeAsync<string[]>(Protocol.RestoreRecycleBinMethod, new { paths }, ct)' },
  { method: 'move_to_trash_each', signature: 'public Task<PathOutcome[]> MoveToTrashEachAsync(string[] paths, CancellationToken ct = default)', body: 'InvokeAsync<PathOutcome[]>(Protocol.MoveToTrashEachMethod, new { paths }, ct)' },
  { method: 'restore_recycle_bin_each', signature: 'public Task<PathOutcome[]> RestoreRecycleBinEachAsync(string[] paths, CancellationToken ct = default)', body: 'InvokeAsync<PathOutcome[]>(Protocol.RestoreRecycleBinEachMethod, new { paths }, ct)' },
  { method: 'empty_recycle_bin', signature: 'public Task EmptyRecycleBinAsync(CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.EmptyRecycleBinMethod, new { }, ct)' },
  { method: 'rename_entry', signature: 'public Task<string> RenameEntryAsync(string path, string newName, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.RenameEntryMethod, new { path, newName }, ct)' },
  { method: 'batch_rename', signature: 'public Task<string[]> BatchRenameAsync(RenameRequest[] entries, CancellationToken ct = default)', body: 'InvokeAsync<string[]>(Protocol.BatchRenameMethod, new { entries }, ct)' },
  { method: 'copy_entry', signature: 'public Task<string> CopyEntryAsync(string source, string destination, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.CopyEntryMethod, new { source, destination }, ct)' },
  { method: 'move_entry', signature: 'public Task<string> MoveEntryAsync(string source, string destination, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.MoveEntryMethod, new { source, destination }, ct)' },
  { method: 'copy_entry_resolved', signature: 'public Task<string> CopyEntryResolvedAsync(string source, string destination, string conflictAction, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.CopyEntryResolvedMethod, new { source, destination, conflictAction }, ct)' },
  { method: 'move_entry_resolved', signature: 'public Task<string> MoveEntryResolvedAsync(string source, string destination, string conflictAction, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.MoveEntryResolvedMethod, new { source, destination, conflictAction }, ct)' },
  { method: 'get_entry_info', signature: 'public Task<FileEntry> GetEntryInfoAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<FileEntry>(Protocol.GetEntryInfoMethod, new { path }, ct)' },
  { method: 'open_file', signature: 'public Task OpenFileAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.OpenFileMethod, new { path }, ct)' },
  { method: 'reveal_in_folder', signature: 'public Task RevealInFolderAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.RevealInFolderMethod, new { path }, ct)' },
  { method: 'open_external_url', signature: 'public Task OpenExternalUrlAsync(string url, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.OpenExternalUrlMethod, new { url }, ct)' },
  { method: 'list_archive', signature: 'public Task<ArchiveInfo> ListArchiveAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<ArchiveInfo>(Protocol.ListArchiveMethod, new { path }, ct)' },
  { method: 'get_archive_capabilities', signature: 'public Task<ArchiveCapabilities> GetArchiveCapabilitiesAsync(CancellationToken ct = default)', body: 'InvokeAsync<ArchiveCapabilities>(Protocol.GetArchiveCapabilitiesMethod, new { }, ct)' },
  { method: 'get_media_status', signature: 'public Task<MediaStatus> GetMediaStatusAsync(CancellationToken ct = default)', body: 'InvokeAsync<MediaStatus>(Protocol.GetMediaStatusMethod, new { }, ct)' },
  { method: 'preflight_retry', signature: 'public Task<TransferPreflight> PreflightRetryAsync(RetryFile[] files, string destination, bool moving, CancellationToken ct = default)', body: 'InvokeAsync<TransferPreflight>(Protocol.PreflightRetryMethod, new { files, destination, moving }, ct)' },
  { method: 'preflight_transfer', signature: 'public Task<TransferPreflight> PreflightTransferAsync(string[] sources, string destination, string operation, CancellationToken ct = default)', body: 'InvokeAsync<TransferPreflight>(Protocol.PreflightTransferMethod, new { sources, destination, operation }, ct)' },
  { method: 'recover_interrupted_transfers', signature: 'public Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default)', body: 'InvokeAsync<InterruptedTransfers>(Protocol.RecoverInterruptedTransfersMethod, new { }, ct)' },
  { method: 'discard_kept_files', signature: 'public Task<KeptFilesDiscarded> DiscardKeptFilesAsync(IReadOnlyList<TransferKept> checkpoints, CancellationToken ct = default)', body: 'InvokeAsync<KeptFilesDiscarded>(Protocol.DiscardKeptFilesMethod, new { checkpoints }, ct)' },
  { method: 'extract_archive', signature: 'public Task ExtractArchiveAsync(string archivePath, string destination, string? operationId = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.ExtractArchiveMethod, new { archivePath, destination, operationId }, ct)' },
  { method: 'create_archive', signature: 'public Task CreateArchiveAsync(string[] paths, string archivePath, string format, string? operationId = null, string? compression = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CreateArchiveMethod, new { paths, archivePath, format, operationId, compression }, ct)' },
  { method: 'read_file_preview', signature: 'public Task<FilePreview> ReadFilePreviewAsync(string path, ulong? maxSize = null, CancellationToken ct = default)', body: 'InvokeAsync<FilePreview>(Protocol.ReadFilePreviewMethod, new { path, maxSize }, ct)' },
  { method: 'generate_thumbnail', signature: 'public Task<byte[]> GenerateThumbnailAsync(string path, uint size, CancellationToken ct = default)', body: 'InvokeAsync<byte[]>(Protocol.GenerateThumbnailMethod, new { path, size }, ct)' },
  { method: 'generate_thumbnail', signature: 'public Task<byte[]> GenerateVideoThumbnailAsync(string path, uint size, int positionPercent, CancellationToken ct = default)', body: 'InvokeAsync<byte[]>(Protocol.GenerateThumbnailMethod, new { path, size, positionPercent }, ct)' },
  { method: 'generate_thumbnails', signature: 'public Task<ThumbnailResult[]> GenerateThumbnailsAsync(string[] paths, uint size, CancellationToken ct = default)', body: 'InvokeAsync<ThumbnailResult[]>(Protocol.GenerateThumbnailsMethod, new { paths, size }, ct)' },
  { method: 'render_image_preview', signature: 'public Task<EncodedImage> RenderImagePreviewAsync(string path, uint maxDimension, CancellationToken ct = default)', body: 'InvokeAsync<EncodedImage>(Protocol.RenderImagePreviewMethod, new { path, maxDimension }, ct)' },
  { method: 'open_file_with', signature: 'public Task OpenFileWithAsync(string path, string application, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.OpenFileWithMethod, new { path, application }, ct)' },
  { method: 'compare_files', signature: 'public Task<FileComparison> CompareFilesAsync(string pathA, string pathB, CancellationToken ct = default)', body: 'InvokeAsync<FileComparison>(Protocol.CompareFilesMethod, new { pathA, pathB }, ct)' },
  { method: 'get_link_info', signature: 'public Task<LinkInfo> GetLinkInfoAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<LinkInfo>(Protocol.GetLinkInfoMethod, new { path }, ct)' },
  { method: 'file_identity', signature: 'public Task<string?> GetFileIdentityAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<string?>(Protocol.FileIdentityMethod, new { path }, ct)' },
  { method: 'compute_checksum', signature: 'public Task<Checksums> ComputeChecksumAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<Checksums>(Protocol.ComputeChecksumMethod, new { path }, ct)' },
  { method: 'get_image_metadata', signature: 'public Task<ImageMetadata> GetImageMetadataAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<ImageMetadata>(Protocol.GetImageMetadataMethod, new { path }, ct)' },
  { method: 'get_file_metadata', signature: 'public Task<FileMetadata> GetFileMetadataAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<FileMetadata>(Protocol.GetFileMetadataMethod, new { path }, ct)' },
  { method: 'session_cache', signature: 'public Task<SessionCacheStats[]> SessionCacheAsync(ulong? budgetBytes = null, bool clear = false, CancellationToken ct = default)', body: 'InvokeAsync<SessionCacheStats[]>(Protocol.SessionCacheMethod, new { budgetBytes, clear }, ct)' },
  { method: 'get_listing_positions', signature: 'public Task<ListingPositions> GetListingPositionsAsync(string viewId, string[] names, CancellationToken ct = default)', body: 'InvokeAsync<ListingPositions>(Protocol.GetListingPositionsMethod, new { viewId, names }, ct)' },
  { method: 'get_listing_view_range', signature: 'public Task<ListingViewPage> GetListingViewRangeAsync(string viewId, uint offset, uint count, CancellationToken ct = default)', body: 'InvokeListingViewPageAsync(Protocol.GetListingViewRangeMethod, new { viewId, offset, count }, ct)' },
  { method: 'refresh_listing_view', signature: 'public Task<ListingViewDelta> RefreshListingViewAsync(string viewId, CancellationToken ct = default)', body: 'InvokeAsync<ListingViewDelta>(Protocol.RefreshListingViewMethod, new { viewId }, ct)' },
  { method: 'close_listing_view', signature: 'public Task CloseListingViewAsync(string viewId, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CloseListingViewMethod, new { viewId }, ct)' },
  { method: 'get_entry_facts', signature: 'public Task<EntryFactsResult> GetEntryFactsAsync(string requestId, string[] paths, string[] kinds, CancellationToken ct = default)', body: 'InvokeAsync<EntryFactsResult>(Protocol.GetEntryFactsMethod, new { requestId, paths, kinds }, ct)' },
  { method: 'cancel_entry_facts', signature: 'public Task CancelEntryFactsAsync(string requestId, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelEntryFactsMethod, new { requestId }, ct)' },
  { method: 'put_entry_facts', signature: 'public Task PutEntryFactsAsync(EntryFact[] facts, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.PutEntryFactsMethod, new { facts }, ct)' },
  { method: 'list_subdirectories', signature: 'public Task<TreeNode[]> ListSubdirectoriesAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<TreeNode[]>(Protocol.ListSubdirectoriesMethod, new { path }, ct)' },
  { method: 'get_folder_metrics', signature: 'public Task<FolderMetrics> GetFolderMetricsAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<FolderMetrics>(Protocol.GetFolderMetricsMethod, new { path }, ct)' },
  { method: 'calculate_folder_size', signature: 'public Task<ulong> CalculateFolderSizeAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<ulong>(Protocol.CalculateFolderSizeMethod, new { path }, ct)' },
  { method: 'count_folder_items', signature: 'public Task<ulong> CountFolderItemsAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<ulong>(Protocol.CountFolderItemsMethod, new { path }, ct)' },
  { method: 'compare_with_progress', signature: 'public Task<TransferComparison> CompareWithProgressAsync(string[] sources, string destination, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<TransferComparison>(Protocol.CompareWithProgressMethod, new { sources, destination, operationId }, ct)' },
  { method: 'submit_local_copy', signature: 'public Task<LocalCopyReceipt> SubmitLocalCopyAsync(string operationId, string source, string destination, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.SubmitLocalCopyMethod, new { operationId, source, destination }, ct)' },
  { method: 'submit_local_folder', signature: 'public Task<LocalCopyReceipt> SubmitLocalFolderAsync(string epoch, string operationId, string source, string destination, string sourceRevision, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.SubmitLocalFolderMethod, new { epoch, operationId, source, destination, sourceRevision }, ct)' },
  { method: 'submit_local_move', signature: 'public Task<LocalCopyReceipt> SubmitLocalMoveAsync(string epoch, string operationId, string source, string destination, string sourceRevision, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.SubmitLocalMoveMethod, new { epoch, operationId, source, destination, sourceRevision }, ct)' },
  { method: 'submit_local_replace', signature: 'public Task<LocalCopyReceipt> SubmitLocalReplaceAsync(string epoch, string operationId, string source, string destination, string sourceRevision, string existingRevision, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.SubmitLocalReplaceMethod, new { epoch, operationId, source, destination, sourceRevision, existingRevision }, ct)' },
  { method: 'get_local_copy_receipt', signature: 'public Task<LocalCopyReceipt> GetLocalCopyReceiptAsync(string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.GetLocalCopyReceiptMethod, new { operationId }, ct)' },
  { method: 'get_local_copy_snapshot', signature: 'public Task<LocalCopySnapshot> GetLocalCopySnapshotAsync(string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopySnapshot>(Protocol.GetLocalCopySnapshotMethod, new { operationId }, ct)' },
  { method: 'get_local_copy_page', signature: 'public Task<LocalCopyPage> GetLocalCopyPageAsync(string epoch, long afterSequence, long throughSequence, int limit, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyPage>(Protocol.GetLocalCopyPageMethod, new { epoch, afterSequence, throughSequence, limit }, ct)' },
  { method: 'wait_local_copy_change', signature: 'public Task<long> WaitLocalCopyChangeAsync(string epoch, long afterSequence, CancellationToken ct = default)', body: 'InvokeAsync<long>(Protocol.WaitLocalCopyChangeMethod, new { epoch, afterSequence }, ct)' },
  { method: 'get_local_copy_progress', signature: 'public Task<LocalCopyProgress> GetLocalCopyProgressAsync(string epoch, string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyProgress>(Protocol.GetLocalCopyProgressMethod, new { epoch, operationId }, ct)' },
  { method: 'get_local_copy_pause', signature: 'public Task<LocalCopyPause> GetLocalCopyPauseAsync(string epoch, string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyPause>(Protocol.GetLocalCopyPauseMethod, new { epoch, operationId }, ct)' },
  { method: 'set_local_copy_pause', signature: 'public Task<LocalCopyPause> SetLocalCopyPauseAsync(string epoch, string operationId, string commandId, long expectedVersion, bool paused, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyPause>(Protocol.SetLocalCopyPauseMethod, new { epoch, operationId, commandId, expectedVersion, paused }, ct)' },
  { method: 'get_local_copy_history', signature: 'public Task<LocalCopyHistory> GetLocalCopyHistoryAsync(string epoch, string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyHistory>(Protocol.GetLocalCopyHistoryMethod, new { epoch, operationId }, ct)' },
  { method: 'apply_local_copy_history', signature: 'public Task<LocalCopyHistory> ApplyLocalCopyHistoryAsync(string epoch, string operationId, string commandId, long expectedVersion, string action, string receiptId, string intentDigest, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyHistory>(Protocol.ApplyLocalCopyHistoryMethod, new { epoch, operationId, commandId, expectedVersion, action, receiptId, intentDigest }, ct)' },
  { method: 'cancel_local_copy', signature: 'public Task<bool> CancelLocalCopyAsync(string epoch, string operationId, string commandId, long expectedVersion, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.CancelLocalCopyMethod, new { epoch, operationId, commandId, expectedVersion }, ct)' },
  { method: 'get_local_copy_conflict', signature: 'public Task<LocalCopyConflict> GetLocalCopyConflictAsync(string epoch, string operationId, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyConflict>(Protocol.GetLocalCopyConflictMethod, new { epoch, operationId }, ct)' },
  { method: 'resolve_local_copy_conflict', signature: 'public Task<LocalCopyReceipt> ResolveLocalCopyConflictAsync(string epoch, string operationId, string commandId, string conflictId, string version, string decision, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyReceipt>(Protocol.ResolveLocalCopyConflictMethod, new { epoch, operationId, commandId, conflictId, version, decision }, ct)' },
  { method: 'get_local_copy_reviews', signature: 'public Task<string[]> GetLocalCopyReviewsAsync(string epoch, CancellationToken ct = default)', body: 'InvokeAsync<string[]>(Protocol.GetLocalCopyReviewsMethod, new { epoch }, ct)' },
  { method: 'preserve_local_copy_review', signature: 'public Task<bool> PreserveLocalCopyReviewAsync(string epoch, string operationId, string commandId, string receiptId, string intentDigest, long historyVersion, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.PreserveLocalCopyReviewMethod, new { epoch, operationId, commandId, receiptId, intentDigest, historyVersion }, ct)' },
  { method: 'get_local_copy_admission', signature: 'public Task<LocalCopyAdmission> GetLocalCopyAdmissionAsync(CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyAdmission>(Protocol.GetLocalCopyAdmissionMethod, null, ct)' },
  { method: 'set_local_copy_admission', signature: 'public Task<LocalCopyAdmission> SetLocalCopyAdmissionAsync(string epoch, string commandId, long expectedVersion, bool frozen, CancellationToken ct = default)', body: 'InvokeAsync<LocalCopyAdmission>(Protocol.SetLocalCopyAdmissionMethod, new { epoch, commandId, expectedVersion, frozen }, ct)' },
  { method: 'acknowledge_local_copy', signature: 'public Task<bool> AcknowledgeLocalCopyAsync(string operationId, string receiptId, string intentDigest, long sequence, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.AcknowledgeLocalCopyMethod, new { operationId, receiptId, intentDigest, sequence }, ct)' },
  { method: 'copy_with_progress', signature: 'public Task<TransferResult[]> CopyWithProgressAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.CopyWithProgressMethod, new { sources, destination, operationId, conflictAction }, ct)' },
  { method: 'move_with_progress', signature: 'public Task<TransferResult[]> MoveWithProgressAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.MoveWithProgressMethod, new { sources, destination, operationId, conflictAction }, ct)' },
  { method: 'copy_with_progress', signature: 'public Task<TransferResult[]> CopyWithSavedScanAsync(string[] sources, string destination, string? operationId, string conflictAction, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.CopyWithProgressMethod, new { sources, destination, operationId, conflictAction, savedScan = "use" }, ct)' },
  { method: 'copy_with_progress', signature: 'public Task<TransferResult[]> CopyItemsWithSavedScanAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.CopyWithProgressMethod, new { items, destination, operationId, savedScan = "use" }, ct)' },
  { method: 'copy_with_progress', signature: 'public Task<TransferResult[]> CopyItemsWithProgressAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.CopyWithProgressMethod, new { items, destination, operationId }, ct)' },
  { method: 'move_with_progress', signature: 'public Task<TransferResult[]> MoveItemsWithProgressAsync(TransferItemRequest[] items, string destination, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<TransferResult[]>(Protocol.MoveWithProgressMethod, new { items, destination, operationId }, ct)' },
  { method: 'cancel_operation', signature: 'public Task<bool> CancelOperationAsync(string operationId, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.CancelOperationMethod, new { operationId }, ct)' },
  { method: 'pause_operation', signature: 'public Task<bool> PauseOperationAsync(string operationId, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.PauseOperationMethod, new { operationId }, ct)' },
  { method: 'resume_operation', signature: 'public Task<bool> ResumeOperationAsync(string operationId, CancellationToken ct = default)', body: 'InvokeAsync<bool>(Protocol.ResumeOperationMethod, new { operationId }, ct)' },
  { method: 'transfer_drives', signature: 'public Task<TransferDrive[]> TransferDrivesAsync(string[] sources, string destination, CancellationToken ct = default)', body: 'InvokeAsync<TransferDrive[]>(Protocol.TransferDrivesMethod, new { sources, destination }, ct)' },
  { method: 'review_transfer_hold', signature: 'public Task<string> ReviewTransferHoldAsync(string destination, string expected, CancellationToken ct = default)', body: 'InvokeAsync<string>(Protocol.ReviewTransferHoldMethod, new { destination, expected }, ct)' },
  { method: 'cancel_search', signature: 'public Task CancelSearchAsync(string searchId, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelSearchMethod, new { searchId }, ct)' },
  { method: 'watch_directory', signature: 'public Task WatchDirectoryAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.WatchDirectoryMethod, new { path }, ct)' },
  { method: 'unwatch_directory', signature: 'public Task UnwatchDirectoryAsync(CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.UnwatchDirectoryMethod, new { }, ct)' },
  { method: 'cancel_folder_size', signature: 'public Task CancelFolderSizeAsync(string? path = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelFolderSizeMethod, new { path }, ct)' },
  { method: 'cancel_folder_item_count', signature: 'public Task CancelFolderItemCountAsync(string? path = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelFolderItemCountMethod, new { path }, ct)' },
  { method: 'cancel_count_items', signature: 'public Task CancelCountItemsAsync(CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelCountItemsMethod, new { }, ct)' },
  { method: 'cancel_folder_metrics', signature: 'public Task CancelFolderMetricsAsync(string? path = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelFolderMetricsMethod, new { path }, ct)' },
  { method: 'disk_cleanup', signature: 'public Task<CleanupResult> DiskCleanupAsync(string directory, ulong? sizeThreshold, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<CleanupResult>(Protocol.DiskCleanupMethod, new { directory, sizeThreshold, operationId }, ct)' },
  { method: 'remove_cleanup_file', signature: 'public Task<PathOutcome> RemoveCleanupFileAsync(CleanupFile file, bool permanent, CancellationToken ct = default)', body: 'InvokeAsync<PathOutcome>(Protocol.RemoveCleanupFileMethod, new { file, permanent }, ct)' },
  { method: 'cancel_disk_cleanup', signature: 'public Task CancelDiskCleanupAsync(string? operationId = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelDiskCleanupMethod, new { operationId }, ct)' },
  { method: 'duplicate_check', signature: 'public Task<DuplicateCheckResult> DuplicateCheckAsync(string directory, DuplicateScanOptions? options, string? operationId, CancellationToken ct = default)', body: 'InvokeAsync<DuplicateCheckResult>(Protocol.DuplicateCheckMethod, new { directory, directories = options?.Directories, minSize = options?.MinSize, maxSize = options?.MaxSize, partialHashBytes = options?.PartialHashBytes, maxDepth = options?.MaxDepth, excludePatterns = options?.ExcludePatterns, includeExtensions = options?.IncludeExtensions, excludeExtensions = options?.ExcludeExtensions, skipHidden = options?.SkipHidden, followLinks = options?.FollowLinks, matchBy = options?.MatchBy, acrossFoldersOnly = options?.AcrossFoldersOnly, useCache = options?.UseCache, networkMode = options?.NetworkMode, operationId }, ct)' },
  { method: 'cancel_duplicate_check', signature: 'public Task CancelDuplicateCheckAsync(string? operationId = null, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.CancelDuplicateCheckMethod, new { operationId }, ct)' },
  { method: 'duplicate_verify', signature: 'public Task<DuplicateGroupCheck[]> DuplicateVerifyAsync(DuplicateGroupToCheck[] groups, CancellationToken ct = default, string? operationId = null)', body: 'InvokeAsync<DuplicateGroupCheck[]>(Protocol.DuplicateVerifyMethod, new { groups, operationId }, ct)' },
  { method: 'duplicate_remove', signature: 'public Task<PathOutcome[]> DuplicateRemoveAsync(DuplicateGroupToCheck[] groups, bool permanent, string operationId, CancellationToken ct = default)', body: 'InvokeAsync<PathOutcome[]>(Protocol.DuplicateRemoveMethod, new { groups, permanent, operationId }, ct)' },
  { method: 'duplicate_hard_link', signature: 'public Task<HardLinkOutcome[]> DuplicateHardLinkAsync(DuplicateGroupToCheck group, CancellationToken ct = default, string? operationId = null)', body: 'InvokeAsync<HardLinkOutcome[]>(Protocol.DuplicateHardLinkMethod, new { group, operationId }, ct)' },
  { method: 'get_all_tags', signature: 'public Task<Tag[]> GetAllTagsAsync(CancellationToken ct = default)', body: 'InvokeAsync<Tag[]>(Protocol.GetAllTagsMethod, new { }, ct)' },
  { method: 'create_tag', signature: 'public Task<Tag> CreateTagAsync(string name, string color, CancellationToken ct = default)', body: 'InvokeAsync<Tag>(Protocol.CreateTagMethod, new { name, color }, ct)' },
  { method: 'update_tag', signature: 'public Task<Tag> UpdateTagAsync(long id, string name, string color, CancellationToken ct = default)', body: 'InvokeAsync<Tag>(Protocol.UpdateTagMethod, new { id, name, color }, ct)' },
  { method: 'delete_tag', signature: 'public Task DeleteTagAsync(long id, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.DeleteTagMethod, new { id }, ct)' },
  { method: 'get_tags_for_path', signature: 'public Task<Tag[]> GetTagsForPathAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<Tag[]>(Protocol.GetTagsForPathMethod, new { path }, ct)' },
  { method: 'set_tags_for_path', signature: 'public Task SetTagsForPathAsync(string path, long[] tagIds, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.SetTagsForPathMethod, new { path, tagIds }, ct)' },
  { method: 'set_tags_for_paths', signature: 'public Task SetTagsForPathsAsync(string[] paths, long[] tagIds, string mode, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.SetTagsForPathsMethod, new { paths, tagIds, mode }, ct)' },
  { method: 'validate_search', signature: 'public Task ValidateSearchAsync(SearchOptions options, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.ValidateSearchMethod, new { options }, ct)' },
  { method: 'apply_label_changes', signature: 'public Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.ApplyLabelChangesMethod, new { changes }, ct)' },
  { method: 'get_label_page', signature: 'public Task<LabelPage> GetLabelPageAsync(long after, long known, bool definitions, CancellationToken ct = default)', body: 'InvokeAsync<LabelPage>(Protocol.GetLabelPageMethod, new { after, known, definitions }, ct)' },
  { method: 'get_file_annotations', signature: 'public Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default)', body: 'InvokeAsync<AnnotationPage>(Protocol.GetFileAnnotationsMethod, new { after, known }, ct)' },
  { method: 'set_file_annotations', signature: 'public Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default)', body: 'InvokeAsync<long>(Protocol.SetFileAnnotationsMethod, new { changes }, ct)' },
  { method: 'get_all_file_tags', signature: 'public Task<Dictionary<string, Tag[]>> GetAllFileTagsAsync(CancellationToken ct = default)', body: 'InvokeAsync<Dictionary<string, Tag[]>>(Protocol.GetAllFileTagsMethod, new { }, ct)' },
  { method: 'get_files_with_tag', signature: 'public Task<string[]> GetFilesWithTagAsync(long tagId, CancellationToken ct = default)', body: 'InvokeAsync<string[]>(Protocol.GetFilesWithTagMethod, new { tagId }, ct)' },
  { method: 'load_smart_folders', signature: 'public Task<SmartFolder[]> LoadSmartFoldersAsync(CancellationToken ct = default)', body: 'InvokeAsync<SmartFolder[]>(Protocol.LoadSmartFoldersMethod, new { }, ct)' },
  { method: 'save_smart_folder', signature: 'public Task<SmartFolder[]> SaveSmartFolderAsync(SmartFolder folder, CancellationToken ct = default)', body: 'InvokeAsync<SmartFolder[]>(Protocol.SaveSmartFolderMethod, new { folder }, ct)' },
  { method: 'delete_smart_folder', signature: 'public Task<SmartFolder[]> DeleteSmartFolderAsync(string id, CancellationToken ct = default)', body: 'InvokeAsync<SmartFolder[]>(Protocol.DeleteSmartFolderMethod, new { id }, ct)' },
  { method: 'get_app_about_info', signature: 'public Task<AppAboutInfo> GetAppAboutInfoAsync(CancellationToken ct = default)', body: 'InvokeAsync<AppAboutInfo>(Protocol.GetAppAboutInfoMethod, new { }, ct)' },
  { method: 'check_for_update', signature: 'public Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)', body: 'InvokeAsync<UpdateInfo?>(Protocol.CheckForUpdateMethod, new { }, ct)' },
  { method: 'install_checked_update', signature: 'public Task InstallUpdateAsync(UpdateOffer offer, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.InstallCheckedUpdateMethod, offer, ct)' },
  { method: 'open_terminal', signature: 'public Task OpenTerminalAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.OpenTerminalMethod, new { path }, ct)' },
  { method: 'open_powershell_admin', signature: 'public Task OpenPowershellAdminAsync(string path, CancellationToken ct = default)', body: 'InvokeAsync<object?>(Protocol.OpenPowershellAdminMethod, new { path }, ct)' },
];

const generatedWrapperMethods = new Set(wrappers.map((wrapper) => wrapper.method));
for (const wrapper of wrappers) {
  if (!methods[wrapper.method] && !pilotMethods.includes(wrapper.method)) {
    fail(`wrapper references unknown schema method ${wrapper.method}.`);
  }
}
for (const method of [...methodNames, ...pilotMethods]) {
  if (
    !manualClientMethods.has(method)
    && !intentionallyUnexposedClientMethods.has(method)
    && !generatedWrapperMethods.has(method)
  ) {
    fail(`schema method ${method} is not covered by a generated, manual, or intentionally unexposed client method.`);
  }
}

function renderCsharpProtocol() {
  const lines = [
    '// <auto-generated />',
    '// Generated by scripts/generate-ipc-bindings.mjs from ipc/schema/v1.',
    '#nullable enable',
    'using System.Collections.Generic;',
    '',
    'namespace SimpleFile.Ipc;',
    '',
    'public static partial class Protocol',
    '{',
    `    public const int DomainMethodCount = ${domainMethods.length};`,
    `    public const int PilotDomainMethodCount = ${pilotMethods.length};`,
  ];

  for (const tag of binaryTags) {
    lines.push(`    public const byte ${tag.cs} = ${tag.tag};`);
  }

  lines.push('');
  for (const method of controlMethods) {
    lines.push(`    public const string ${methodConstName(method)} = ${quote(method)};`);
  }
  for (const method of [...domainMethods, ...pilotMethods]) {
    lines.push(`    public const string ${methodConstName(method)} = ${quote(method)};`);
  }

  lines.push('');
  for (const eventName of emittedEvents) {
    lines.push(`    public const string ${eventConstName(eventName)} = ${quote(eventName)};`);
  }

  lines.push(
    '',
    '    public static IReadOnlyList<string> DomainMethods { get; } =',
    '    [',
  );
  for (const method of domainMethods) {
    lines.push(`        ${quote(method)},`);
  }
  lines.push(
    '    ];',
    '',
    '    public static IReadOnlyList<string> PilotDomainMethods { get; } =',
    '    [',
  );
  for (const method of pilotMethods) {
    lines.push(`        ${methodConstName(method)},`);
  }
  lines.push(
    '    ];',
    '',
    '    public static IReadOnlyList<string> HostOwnedMethods { get; } =',
    '    [',
  );
  for (const method of domainMethods.filter((name) => methods[name]?.hostOwned)) {
    lines.push(`        ${quote(method)},`);
  }
  lines.push(
    '    ];',
    '',
    '    public static IReadOnlyList<string> CancellationMethods { get; } =',
    '    [',
  );
  for (const method of domainMethods.filter((name) => methods[name]?.cancellation)) {
    lines.push(`        ${quote(method)},`);
  }
  lines.push(
    '    ];',
    '',
    '    public static IReadOnlyList<(string Name, byte Tag)> BinaryFrameMethodTags { get; } =',
    '    [',
  );
  for (const tag of binaryTags.filter((entry) => entry.name.includes('_'))) {
    lines.push(`        (${quote(tag.name)}, ${tag.cs}),`);
  }
  lines.push(
    '    ];',
    '',
    '    public static IReadOnlyList<(string Name, byte Tag)> BinaryFrameEventTags { get; } =',
    '    [',
  );
  for (const eventName of emittedEvents) {
    const tag = events.emitted?.[eventName]?.binaryFrameTag;
    if (Number.isInteger(tag)) {
      const constant = binaryTags.find((entry) => entry.name === eventName)?.cs
        ?? binaryTags.find((entry) => entry.tag === tag)?.cs;
      lines.push(`        (${quote(eventName)}, ${constant}),`);
    }
  }
  lines.push('    ];', '}');
  return lines.join('\n');
}

function renderWrapper(wrapper) {
  if (wrapper.block) {
    return wrapper.block.map((line) => line.length === 0 ? '' : `    ${line}`).join('\n');
  }

  return `    ${wrapper.signature}\n        => ${wrapper.body};`;
}

function renderCsharpClient() {
  return [
    '// <auto-generated />',
    '// Generated by scripts/generate-ipc-bindings.mjs from ipc/schema/v1.',
    '#nullable enable',
    'using System.Collections.Generic;',
    'using System.Threading;',
    'using System.Threading.Tasks;',
    '',
    'namespace SimpleFile.Ipc;',
    '',
    'public sealed partial class NamedPipeJsonClient',
    '{',
    wrappers.map(renderWrapper).join('\n\n'),
    '}',
  ].join('\n');
}

function renderRustProtocol() {
  const lines = [
    '//! Generated IPC protocol metadata.',
    '//!',
    '//! Generated by scripts/generate-ipc-bindings.mjs from ipc/schema/v1.',
    '',
    `pub const DOMAIN_METHOD_COUNT: usize = ${domainMethods.length};`,
    `pub const PILOT_DOMAIN_METHOD_COUNT: usize = ${pilotMethods.length};`,
    '',
  ];

  for (const tag of binaryTags) {
    lines.push(`pub const ${tag.rust}: u8 = ${tag.tag};`);
  }

  lines.push('');
  for (const method of controlMethods) {
    lines.push(`pub const ${rustMethodConstName(method)}: &str = ${quote(method)};`);
  }
  for (const eventName of emittedEvents) {
    lines.push(`pub const ${rustEventConstName(eventName)}: &str = ${quote(eventName)};`);
  }
  for (const method of [...domainMethods, ...pilotMethods]) {
    lines.push(`pub const ${rustMethodConstName(method)}: &str = ${quote(method)};`);
  }

  lines.push(
    '',
    'pub const DOMAIN_METHODS: &[&str] = &[',
  );
  for (const method of domainMethods) {
    lines.push(`    ${rustMethodConstName(method)},`);
  }
  lines.push(
    '];',
    '',
    'pub const PILOT_DOMAIN_METHODS: &[&str] = &[',
  );
  for (const method of pilotMethods) {
    lines.push(`    ${rustMethodConstName(method)},`);
  }
  const hostOwnedMethods = domainMethods.filter((name) => methods[name]?.hostOwned);
  lines.push(
    '];',
    '',
    `pub const HOST_OWNED_METHODS: &[&str] = &[${hostOwnedMethods.map(rustMethodConstName).join(', ')}];`,
    '',
    'pub const CANCELLATION_METHODS: &[&str] = &[',
  );
  for (const method of domainMethods.filter((name) => methods[name]?.cancellation)) {
    lines.push(`    ${rustMethodConstName(method)},`);
  }
  lines.push(
    '];',
    '',
    'pub const BINARY_FRAME_METHOD_TAGS: &[(&str, u8)] = &[',
  );
  for (const tag of binaryTags.filter((entry) => entry.name.includes('_'))) {
    lines.push(`    (${quote(tag.name)}, ${tag.rust}),`);
  }
  lines.push(
    '];',
    '',
    'pub const BINARY_FRAME_EVENT_TAGS: &[(&str, u8)] = &[',
  );
  for (const eventName of emittedEvents) {
    const tag = events.emitted?.[eventName]?.binaryFrameTag;
    if (Number.isInteger(tag)) {
      const constant = binaryTags.find((entry) => entry.name === eventName)?.rust
        ?? binaryTags.find((entry) => entry.tag === tag)?.rust;
      lines.push(`    (${rustEventConstName(eventName)}, ${constant}),`);
    }
  }
  lines.push(
    '];',
    '',
    'pub fn is_control_method(method: &str) -> bool {',
    '    method == HANDSHAKE_METHOD || method == HEALTH_METHOD || method == SHUTDOWN_METHOD',
    '}',
    '',
    'pub fn is_domain_method(method: &str) -> bool {',
    '    DOMAIN_METHODS.contains(&method)',
    '}',
    '',
    'pub fn is_pilot_method(method: &str) -> bool {',
    '    PILOT_DOMAIN_METHODS.contains(&method)',
    '}',
  );
  return lines.join('\n');
}

writeOrCheck('src-winui/SimpleFile.Ipc/Protocol.Generated.cs', renderCsharpProtocol());
writeOrCheck('src-winui/SimpleFile.Ipc/NamedPipeJsonClient.Generated.cs', renderCsharpClient());
writeOrCheck('crates/simplefile-ipc/src/protocol_generated.rs', renderRustProtocol());

if (!process.exitCode && checkOnly) {
  console.log(`IPC bindings are current (${domainMethods.length} domain methods, ${pilotMethods.length} pilot methods, ${emittedEvents.length} emitted events).`);
}
