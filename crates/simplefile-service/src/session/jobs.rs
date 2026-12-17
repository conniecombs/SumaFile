use super::io::{
    binary_response_id, encode_json_payload, queue_payload, write_binary_response, write_json,
    OutboundSink,
};
use crate::dispatch::ProgressCopyMoveParams;
use crate::progress::OperationRegistry;
use crate::scheduler::{BlockingScheduler, MediaLane};
use crate::session_cache::SessionCache;
use serde::Serialize;
use serde_json::{json, Value};
use simplefile_core::cleanup::scan_disk_cleanup;
use simplefile_core::dir_list::ListDirectoryOptions;
use simplefile_core::duplicates::{scan_duplicates, DuplicateScanOptions};
use simplefile_core::models::{
    FileChangeEvent, ListingViewDelta, ProgressUpdate, SearchOptions, SearchResult, ThumbnailResult,
};
use simplefile_ipc::rpc::{JsonRpcNotification, JsonRpcResponse};
use simplefile_ipc::{
    FILE_CHANGE, LISTING_VIEW_CHANGED, LIST_DIRECTORY_CHUNK, OPERATION_PROGRESS, SEARCH_COMPLETE,
    SEARCH_RESULTS_BATCH, UPDATE_CHUNK,
};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

#[derive(Clone)]
pub(super) struct EventSink {
    outbound: OutboundSink,
    binary_hot_frames: Arc<AtomicBool>,
}

pub(super) struct DuplicateCheckJob {
    pub(super) id: Option<Value>,
    pub(super) options: DuplicateScanOptions,
    /// Keep hashes in the app's data folder, so that a scan of the same
    /// files again reads only what changed.
    pub(super) use_cache: bool,
    /// Registered by the session loop before the job is spawned, so a cancel
    /// that arrives right after the start request finds the token.
    pub(super) operation_id: String,
    pub(super) cancel: Arc<AtomicBool>,
}

pub(super) struct DuplicateActionJob {
    pub(super) id: Option<Value>,
    pub(super) action: crate::dispatch::DuplicateAction,
    /// Registered by the session loop before the job is spawned, as a
    /// duplicate check's is.
    pub(super) operation_id: String,
    pub(super) cancel: Arc<AtomicBool>,
}

pub(super) struct DiskCleanupJob {
    pub(super) id: Option<Value>,
    pub(super) directory: String,
    pub(super) size_threshold: Option<u64>,
    pub(super) operation_id: String,
    pub(super) cancel: Arc<AtomicBool>,
}

pub(super) struct SearchJob {
    pub(super) stream_order: bool,
    pub(super) id: Option<Value>,
    pub(super) options: SearchOptions,
    /// Registry key: the client's search id, or a generated one so the search
    /// is still cancellable on disconnect.
    pub(super) registry_id: String,
    pub(super) cancel: Arc<AtomicBool>,
}

pub(super) struct CopyMoveJob {
    pub(super) id: Option<Value>,
    pub(super) params: ProgressCopyMoveParams,
    pub(super) op_id: String,
    pub(super) cancel: Arc<AtomicBool>,
    pub(super) is_copy: bool,
}

pub(super) struct CompareJob {
    pub(super) id: Option<Value>,
    pub(super) params: crate::dispatch::CompareSelectionParams,
    pub(super) op_id: String,
    pub(super) cancel: Arc<AtomicBool>,
}

pub(super) struct ArchiveOperationJob {
    pub(super) id: Option<Value>,
    pub(super) operation_id: String,
    pub(super) operation: crate::dispatch::ArchiveOperation,
    pub(super) cancel: Arc<AtomicBool>,
}

/// Run a tracked `extract_archive` or `create_archive` on the Transfer lane.
/// It emits `operation-progress`: `running` (0/0) first, then one event per
/// engine progress (engine bytes, no file counts), then `completed`,
/// `cancelled` or `error`. The reply is `null`, or the cancelled message
/// after a cancel.
pub(super) fn spawn_archive_operation(
    writer: OutboundSink,
    registry: Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    cache: SessionCache,
    job: ArchiveOperationJob,
) {
    use crate::dispatch::ArchiveOperation;
    use simplefile_core::archive::{EngineContext, EngineProgress, CANCELLED_MESSAGE};

    let ArchiveOperationJob {
        id,
        operation_id,
        operation,
        cancel,
    } = job;
    tokio::spawn(async move {
        let (operation_type, item, invalidate) = match &operation {
            ArchiveOperation::Extract {
                archive_path,
                destination,
            } => ("extract-archive", archive_path.clone(), destination.clone()),
            ArchiveOperation::Create { archive_path, .. } => {
                ("create-archive", archive_path.clone(), archive_path.clone())
            }
        };
        let update = |status: &str, current, total, current_item: String, error| ProgressUpdate {
            operation_id: operation_id.clone(),
            operation_type: operation_type.to_string(),
            current,
            total,
            current_files: 0,
            total_files: 0,
            current_item,
            status: status.to_string(),
            error,
            transferred: 0,
        };
        events
            .emit_progress_async(&update("running", 0, 0, item.clone(), None))
            .await;

        let last = Arc::new(std::sync::Mutex::new((0u64, 0u64)));
        let task_last = Arc::clone(&last);
        let task_events = events.clone();
        let task_cancel = Arc::clone(&cancel);
        let task_update = {
            let operation_id = operation_id.clone();
            let item = item.clone();
            move |progress: EngineProgress| ProgressUpdate {
                operation_id: operation_id.clone(),
                operation_type: operation_type.to_string(),
                current: progress.current,
                total: progress.total,
                current_files: 0,
                total_files: 0,
                current_item: progress.current_item.unwrap_or_else(|| item.clone()),
                status: "running".to_string(),
                error: None,
                transferred: 0,
            }
        };
        let task_operation_id = operation_id.clone();
        let result = scheduler
            .run_transfer(move || {
                let progress = |progress: EngineProgress| {
                    if let Ok(mut last) = task_last.lock() {
                        *last = (progress.current, progress.total);
                    }
                    task_events.emit_progress(&task_update(progress));
                };
                let ctx = EngineContext {
                    operation_id: Some(&task_operation_id),
                    cancel: &task_cancel,
                    progress: &progress,
                };
                match operation {
                    ArchiveOperation::Extract {
                        archive_path,
                        destination,
                    } => simplefile_core::archive::extract_archive_with(
                        archive_path,
                        destination,
                        &ctx,
                    ),
                    ArchiveOperation::Create {
                        paths,
                        archive_path,
                        format,
                        compression,
                    } => simplefile_core::archive::create_archive_with_options(
                        paths,
                        archive_path,
                        format,
                        compression.as_deref(),
                        &ctx,
                    ),
                }
            })
            .await;
        cache.invalidate_path(&invalidate);

        let (current, total) = last.lock().map(|last| *last).unwrap_or((0, 0));
        let cancelled = cancel.load(Ordering::SeqCst);
        let (final_update, response) = match result {
            Ok(Ok(())) => (
                update("completed", total.max(current), total, item, None),
                JsonRpcResponse::result(id, Value::Null),
            ),
            Ok(Err(message)) if cancelled || message == CANCELLED_MESSAGE => (
                update("cancelled", current, total, item, None),
                JsonRpcResponse::application_error(id, CANCELLED_MESSAGE.to_string()),
            ),
            Ok(Err(message)) => (
                update("error", current, total, item, Some(message.clone())),
                JsonRpcResponse::application_error(id, message),
            ),
            Err(error) => {
                let message = format!("archive task failed: {error}");
                (
                    update("error", current, total, item, Some(message.clone())),
                    JsonRpcResponse::application_error(id, message),
                )
            }
        };
        events.emit_progress_async(&final_update).await;
        let _ = write_json(&writer, &response).await;
        registry.remove_token(&operation_id, &cancel).await;
    });
}

/// Run a handler body on the blocking scheduler and write its reply. Used for
/// every request that touches the disk, the network or a child process, so
/// the session loop keeps reading frames (including cancels) meanwhile.
pub(super) fn spawn_blocking_reply(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    id: Option<Value>,
    job: crate::dispatch::BlockingJob,
) {
    let lane = job.lane();
    let task = move || job.run();
    if lane == crate::dispatch::BlockingLane::InOrder {
        // The place in the lane is taken here, on the session loop and so in
        // the order the requests arrived; inside a task two requests read
        // back to back could swap.
        let queued = scheduler.queue_in_order(task);
        tokio::spawn(async move {
            let response = match queued.await {
                Ok(Ok(value)) => JsonRpcResponse::result(id, value),
                Ok(Err(message)) => JsonRpcResponse::application_error(id, message),
                Err(_) => JsonRpcResponse::application_error(
                    id,
                    "the request was dropped before it ran".to_string(),
                ),
            };
            let _ = write_json(&writer, &response).await;
        });
        return;
    }
    tokio::spawn(async move {
        let result = match lane {
            crate::dispatch::BlockingLane::Transfer => scheduler.run_transfer(task).await,
            _ => scheduler.run_general(task).await,
        };
        let response = match result {
            Ok(Ok(value)) => JsonRpcResponse::result(id, value),
            Ok(Err(message)) => JsonRpcResponse::application_error(id, message),
            Err(error) => {
                JsonRpcResponse::application_error(id, format!("blocking task failed: {error}"))
            }
        };
        let _ = write_json(&writer, &response).await;
    });
}

impl EventSink {
    pub(super) fn new(outbound: OutboundSink, binary_hot_frames: Arc<AtomicBool>) -> Self {
        Self {
            outbound,
            binary_hot_frames,
        }
    }

    fn emit<T: Serialize + ?Sized>(&self, method: &str, params: &T) {
        if let Ok(params) = serde_json::to_value(params) {
            let notification = JsonRpcNotification::new(method, params);
            if let Ok(payload) = encode_json_payload(&notification) {
                let _ = self.outbound.send_payload_blocking(payload);
            }
        }
    }

    fn emit_progress(&self, update: &ProgressUpdate) {
        if let Some(payload) = self.progress_payload(update) {
            let _ = self.outbound.send_payload_blocking(payload);
        }
    }

    /// Progress emit for async (tokio task) context. `emit_progress` uses a
    /// blocking channel send that panics when called on a runtime worker.
    async fn emit_progress_async(&self, update: &ProgressUpdate) {
        if let Some(payload) = self.progress_payload(update) {
            let _ = self.outbound.enqueue_payload(payload).await;
        }
    }

    fn progress_payload(&self, update: &ProgressUpdate) -> Option<Vec<u8>> {
        if self.binary_hot_frames.load(Ordering::Relaxed) {
            if let Ok(payload) = crate::binary::encode_progress_update(update) {
                return Some(payload);
            }
        }
        let params = serde_json::to_value(update).ok()?;
        encode_json_payload(&JsonRpcNotification::new(OPERATION_PROGRESS, params)).ok()
    }

    pub(super) fn emit_file_change(&self, change: &FileChangeEvent) {
        if self.binary_hot_frames.load(Ordering::Relaxed) {
            if let Ok(payload) = crate::binary::encode_file_change(change) {
                let _ = self.outbound.send_payload_blocking(payload);
                return;
            }
        }
        self.emit(FILE_CHANGE, change);
    }

    /// A listing view delta, from a plain thread (the watcher's).
    pub(super) fn emit_listing_view_delta(&self, delta: &ListingViewDelta) {
        self.emit(LISTING_VIEW_CHANGED, delta);
    }

    /// A listing view delta, from a runtime task: [`Self::emit`] sends with
    /// a blocking call that panics on a runtime worker.
    pub(super) async fn emit_listing_view_delta_async(&self, delta: &ListingViewDelta) {
        if let Ok(params) = serde_json::to_value(delta) {
            let notification = JsonRpcNotification::new(LISTING_VIEW_CHANGED, params);
            if let Ok(payload) = encode_json_payload(&notification) {
                let _ = self.outbound.enqueue_payload(payload).await;
            }
        }
    }

    fn emit_search_results_batch(&self, search_id: Option<&str>, batch: &[SearchResult]) {
        // Version 1 binary rows have no match context. Send only batches
        // with text excerpts as JSON, which both generations can read.
        if self.binary_hot_frames.load(Ordering::Relaxed)
            && batch.iter().all(|row| row.hit.is_none())
        {
            if let Ok(payload) = crate::binary::encode_search_results_batch(search_id, batch) {
                let _ = self.outbound.send_payload_blocking(payload);
                return;
            }
        }
        self.emit(
            SEARCH_RESULTS_BATCH,
            &json!({
                "search_id": search_id,
                "results": batch,
            }),
        );
    }
}

fn json_result_response<T: Serialize>(
    id: Option<Value>,
    result: T,
    serialize_error: &str,
) -> JsonRpcResponse {
    match serde_json::to_value(result) {
        Ok(value) => JsonRpcResponse::result(id, value),
        Err(error) => JsonRpcResponse::application_error(id, format!("{serialize_error}: {error}")),
    }
}

fn scheduled_result_response<T: Serialize>(
    id: Option<Value>,
    result: Result<Result<T, String>, String>,
    task_label: &str,
    serialize_error: &str,
) -> JsonRpcResponse {
    match result {
        Ok(Ok(value)) => json_result_response(id, value, serialize_error),
        Ok(Err(message)) => JsonRpcResponse::application_error(id, message),
        Err(error) => {
            JsonRpcResponse::application_error(id, format!("{task_label} failed: {error}"))
        }
    }
}

/// Keep large merge receipts below the pipe frame limit. The terminal response
/// retains an explicit changes object even when every path travelled in chunks.
async fn stream_transfer_changes(
    writer: &OutboundSink,
    operation_id: &str,
    results: &mut [crate::progress::TransferResult],
) -> Result<(), String> {
    let path_bytes: usize = results
        .iter()
        .filter_map(|item| item.changes.as_ref())
        .flat_map(|changes| {
            changes
                .files
                .iter()
                .chain(&changes.revisions)
                .chain(&changes.created_dirs)
                .chain(&changes.directory_revisions)
                .chain(&changes.removed_source_dirs)
        })
        .map(|path| path.len() + 4)
        .sum();
    if path_bytes < 4 * 1024 * 1024 {
        return Ok(());
    }
    for (index, item) in results.iter_mut().enumerate() {
        let Some(changes) = &mut item.changes else {
            continue;
        };
        for (field, paths) in [
            ("files", &mut changes.files),
            ("revisions", &mut changes.revisions),
            ("created_dirs", &mut changes.created_dirs),
            ("directory_revisions", &mut changes.directory_revisions),
            ("removed_source_dirs", &mut changes.removed_source_dirs),
        ] {
            for (piece, chunk) in paths.chunks(128).enumerate() {
                let params = json!({"operation_id": operation_id, "result_index": index, "field": field, "offset": piece * 128, "paths": chunk});
                write_json(
                    writer,
                    &JsonRpcNotification::new(simplefile_ipc::TRANSFER_CHANGES, params),
                )
                .await?;
            }
            changes.streamed_paths += paths.len();
            paths.clear();
        }
    }
    Ok(())
}

/// Receipts whose JSON may be larger than this leave the reply and go ahead
/// of it in pieces of about this size. A frame may be ten times as large.
pub(super) const RECEIPT_CHUNK_BYTES: usize = 8 * 1024 * 1024;

/// No less than the receipt takes as JSON: every byte of a Windows path may
/// be a backslash, which is written as two.
fn receipt_bytes(result: &crate::progress::TransferResult) -> usize {
    let changes = result.changes.as_ref().map_or(0, |changes| {
        changes
            .files
            .iter()
            .chain(&changes.revisions)
            .chain(&changes.created_dirs)
            .chain(&changes.directory_revisions)
            .chain(&changes.removed_source_dirs)
            .map(|path| 2 * path.len() + 4)
            .sum::<usize>()
            + 96
    });
    2 * (result.source.len() + result.destination.len())
        + 48
        + result.revision.as_ref().map_or(0, |stamp| stamp.len() + 16)
        + changes
        + usize::from(result.streams_omitted) * 24
}

/// The receipts in pieces of at most about `limit` bytes each, in order;
/// `None` when all of them fit in one piece, and so in the reply.
pub(super) fn receipt_chunks(
    results: &[crate::progress::TransferResult],
    limit: usize,
) -> Option<Vec<&[crate::progress::TransferResult]>> {
    let sizes: Vec<usize> = results.iter().map(receipt_bytes).collect();
    if sizes.iter().sum::<usize>() <= limit {
        return None;
    }
    let mut chunks = Vec::new();
    let (mut start, mut bytes) = (0, 0);
    for (index, size) in sizes.iter().enumerate() {
        if index > start && bytes + size > limit {
            chunks.push(&results[start..index]);
            start = index;
            bytes = 0;
        }
        bytes += size;
    }
    chunks.push(&results[start..]);
    Some(chunks)
}

/// Keep the receipts of a very large selection below the pipe frame limit:
/// they go ahead of the reply in pieces, and the reply then holds none. A
/// reply too large for a frame is replaced by an error, after the files
/// were transferred, and the host would have nothing to undo them with.
async fn stream_transfer_results(
    writer: &OutboundSink,
    operation_id: &str,
    results: &mut Vec<crate::progress::TransferResult>,
) -> Result<(), String> {
    {
        let Some(chunks) = receipt_chunks(results, RECEIPT_CHUNK_BYTES) else {
            return Ok(());
        };
        for chunk in chunks {
            let params = json!({"operation_id": operation_id, "results": chunk});
            write_json(
                writer,
                &JsonRpcNotification::new(simplefile_ipc::TRANSFER_RESULTS, params),
            )
            .await?;
        }
    }
    results.clear();
    Ok(())
}

/// Compute actual UTF-8 wire sizes, including JSON escaping, without building
/// a second copy of a large partial outcome.
fn json_size(value: &impl Serialize) -> Result<usize, String> {
    #[derive(Default)]
    struct Counter(usize);
    impl std::io::Write for Counter {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.0 += bytes.len();
            Ok(bytes.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }
    let mut counter = Counter::default();
    serde_json::to_writer(&mut counter, value).map_err(|e| e.to_string())?;
    Ok(counter.0)
}

async fn stream_outcome_rows<T: Serialize + Sync>(
    writer: &OutboundSink,
    operation_id: &str,
    field: &str,
    rows: &[T],
    limit: usize,
) -> Result<(), String> {
    // Keep the existing "results" property for committed receipts.
    let key = if field == "committed" {
        "results"
    } else {
        field
    };
    let notification = |offset, chunk: &[T]| {
        JsonRpcNotification::new(
            simplefile_ipc::TRANSFER_RESULTS,
            json!({"operation_id": operation_id, "field": field, "offset": offset, (key): chunk}),
        )
    };
    let mut offset = 0;
    while offset < rows.len() {
        let mut bytes = json_size(&notification(offset, &[]))?;
        let mut end = offset;
        for row in &rows[offset..] {
            let next = bytes + json_size(row)? + usize::from(end > offset);
            if next > limit {
                break;
            }
            bytes = next;
            end += 1;
        }
        if end == offset {
            return Err(format!("One transfer {field} entry exceeds the chunk size"));
        }
        write_json(writer, &notification(offset, &rows[offset..end])).await?;
        offset = end;
    }
    Ok(())
}

/// A partial transfer can have a tiny request (a folder merge) and a very
/// large error.data. Stream all five collections together or none of them.
/// A terminal manifest lets the app reject an incomplete Undo or Retry.
async fn partial_outcome_data(
    writer: &OutboundSink,
    outcome: &crate::progress::TransferBatchOutcome,
    limit: usize,
) -> Result<Value, String> {
    if json_size(outcome)? <= limit {
        return Ok(json!(outcome));
    }
    let id = &outcome.operation_id;
    stream_outcome_rows(writer, id, "committed", &outcome.committed, limit).await?;
    stream_outcome_rows(writer, id, "skipped", &outcome.skipped, limit).await?;
    stream_outcome_rows(writer, id, "failed", &outcome.failed, limit).await?;
    stream_outcome_rows(writer, id, "pending", &outcome.pending, limit).await?;
    stream_outcome_rows(writer, id, "kept_files", &outcome.kept_files, limit).await?;
    Ok(json!({
        "operation_id": id, "status": outcome.status,
        "committed": [], "skipped": [], "failed": [], "pending": [],
        "stream_counts": {
            "committed": outcome.committed.len(), "skipped": outcome.skipped.len(),
            "failed": outcome.failed.len(), "pending": outcome.pending.len(),
            "kept_files": outcome.kept_files.len()
        }
    }))
}

async fn transfer_result_response(
    writer: &OutboundSink,
    operation_id: &str,
    id: Option<Value>,
    result: Result<
        Result<Vec<crate::progress::TransferResult>, crate::progress::TransferBatchError>,
        String,
    >,
) -> JsonRpcResponse {
    match result {
        Ok(Ok(mut results)) => {
            match stream_transfer_results(writer, operation_id, &mut results).await {
                Ok(()) => json_result_response(id, results, "failed to serialize transfer result"),
                Err(message) => JsonRpcResponse::application_error(id, message),
            }
        }
        Ok(Err(error)) => {
            match partial_outcome_data(writer, &error.outcome, RECEIPT_CHUNK_BYTES).await {
                Ok(data) => JsonRpcResponse::application_error_with_data(id, error.message, data),
                Err(_)
                    if error
                        .message
                        .contains(sumafile_transfer::reliability::UNCERTAIN_DESTINATION_PREFIX) =>
                {
                    JsonRpcResponse::application_error(id, error.message)
                }
                Err(message) => JsonRpcResponse::application_error(id, message),
            }
        }
        Err(error) => {
            JsonRpcResponse::application_error(id, format!("transfer task failed: {error}"))
        }
    }
}

pub(super) fn spawn_install_update(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    events: EventSink,
    id: Option<Value>,
) {
    tokio::spawn(async move {
        let result = scheduler
            .run_general(move || {
                simplefile_core::updater::install_update_with_progress(|downloaded, total| {
                    events.emit(UPDATE_CHUNK, &[downloaded, total]);
                })
            })
            .await;

        let response = scheduled_result_response(
            id,
            result,
            "update task",
            "failed to serialize update result",
        );
        let _ = write_json(&writer, &response).await;
    });
}

pub(super) fn spawn_folder_size(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    cache: SessionCache,
    id: Option<Value>,
    path: String,
    cancel: Arc<AtomicBool>,
) {
    tokio::spawn(async move {
        if cancel.load(Ordering::Relaxed) {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(id, "cancelled".to_string()),
            )
            .await;
            return;
        }
        let result = scheduler
            .run_background(move || cache.read_folder_metrics(&path, &cancel).map(|m| m.size))
            .await;

        let response = match result {
            Ok(Some(size)) => JsonRpcResponse::result(id, json!(size)),
            Ok(None) => JsonRpcResponse::application_error(id, "cancelled".to_string()),
            Err(error) => {
                JsonRpcResponse::application_error(id, format!("folder size task failed: {error}"))
            }
        };
        let _ = write_json(&writer, &response).await;
    });
}

pub(super) fn spawn_folder_item_count(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    cache: SessionCache,
    id: Option<Value>,
    path: String,
    cancel: Arc<AtomicBool>,
) {
    tokio::spawn(async move {
        if cancel.load(Ordering::Relaxed) {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(id, "cancelled".to_string()),
            )
            .await;
            return;
        }
        let result = scheduler
            .run_background(move || {
                if cancel.load(Ordering::Relaxed) {
                    return None;
                }
                if let Some(metrics) = cache.get_folder_metrics(&path) {
                    return Some(metrics.item_count);
                }
                if let Some(listing) = cache.get_directory_listing(&path) {
                    return Some(listing.entries.len() as u64);
                }
                simplefile_core::file_ops::count_folder_items(&path, &cancel)
            })
            .await;

        let response = match result {
            Ok(Some(count)) => JsonRpcResponse::result(id, json!(count)),
            Ok(None) => JsonRpcResponse::application_error(id, "cancelled".to_string()),
            Err(error) => JsonRpcResponse::application_error(
                id,
                format!("folder item count task failed: {error}"),
            ),
        };
        let _ = write_json(&writer, &response).await;
    });
}

pub(super) fn spawn_folder_metrics(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    cache: SessionCache,
    id: Option<Value>,
    path: String,
    cancel: Arc<AtomicBool>,
) {
    tokio::spawn(async move {
        if cancel.load(Ordering::Relaxed) {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(id, "cancelled".to_string()),
            )
            .await;
            return;
        }
        let result = scheduler
            .run_background(move || cache.read_folder_metrics(&path, &cancel))
            .await;
        let response = match result {
            Ok(Some(metrics)) => {
                json_result_response(id, metrics, "failed to serialize folder metrics result")
            }
            Ok(None) => JsonRpcResponse::application_error(id, "cancelled".to_string()),
            Err(error) => JsonRpcResponse::application_error(
                id,
                format!("folder metrics task failed: {error}"),
            ),
        };
        let _ = write_json(&writer, &response).await;
    });
}

pub(super) async fn list_directory_and_reply(
    writer: &OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    path: String,
    options: Option<ListDirectoryOptions>,
) -> Result<(), String> {
    let start = std::time::Instant::now();
    let binary_request_id = binary_response_id(&binary_hot_frames, &id);
    // Backpressure keeps a fast enumeration from queuing the entire directory
    // while a slow client is still rendering the first pages.
    let (tx, mut rx) = tokio::sync::mpsc::channel(4);
    let path_for_cache = path.clone();

    // The unpaged fallback needs the same provider isolation and deadlines
    // as the regular view. Never strand a shared foreground worker here.
    let join = scheduler.directories.read(path, move |path, pulse| {
        if let Some(raw_listing) = cache.get_directory_listing(&path) {
            simplefile_core::dir_list::emit_cached_directory_listing(
                &raw_listing,
                options,
                |chunk| {
                    pulse.progress()?;
                    tx.blocking_send(chunk).map_err(|error| error.to_string())
                },
            )
        } else {
            let result =
                simplefile_core::dir_list::list_directory_capturing_raw(path, options, |chunk| {
                    pulse.progress()?;
                    tx.blocking_send(chunk).map_err(|error| error.to_string())
                })?;
            pulse.progress()?;
            let (listing, maybe_raw) = result;
            if let Some(raw_listing) = maybe_raw {
                cache.put_directory_listing(&raw_listing.path, raw_listing.clone());
                if !raw_listing.path.eq_ignore_ascii_case(&path_for_cache) {
                    cache.put_directory_listing(&path_for_cache, raw_listing);
                }
            }
            Ok(listing)
        }
    });
    tokio::pin!(join);

    // Finish queued frames after a successful read. A timed-out provider
    // can still own the sender, so do not wait for channel closure on error.
    let mut complete = None;
    let outcome = loop {
        let next = if complete.is_some() {
            rx.recv().await
        } else {
            tokio::select! {
                biased;
                next = rx.recv() => next,
                reply = &mut join => {
                    if reply.is_err() { break reply; }
                    complete = Some(reply);
                    continue;
                }
            }
        };
        let Some(chunk) = next else {
            break match complete {
                Some(reply) => reply,
                None => join.await,
            };
        };
        if let Some(request_id) = binary_request_id {
            let payload = crate::binary::encode_directory_listing_chunk(request_id, &chunk)?;
            // Flush each small batch before allowing enumeration to run ahead.
            if chunk.chunk_index % 4 == 0 || chunk.done {
                writer.write_payload(payload).await?;
            } else {
                queue_payload(writer, payload).await?;
            }
        } else {
            let mut params = serde_json::to_value(&chunk)
                .map_err(|error| format!("failed to serialize listing chunk: {error}"))?;
            if let Some(object) = params.as_object_mut() {
                if let Some(request_id) = &id {
                    object.insert("requestId".to_string(), request_id.clone());
                }
            }
            write_json(
                writer,
                &JsonRpcNotification::new(LIST_DIRECTORY_CHUNK, params),
            )
            .await?;
        }
    };

    match outcome {
        Ok(Ok(listing)) => {
            let run_ms = start.elapsed().as_secs_f64() * 1000.0;
            if let Some(request_id) = binary_request_id {
                let encode_start = std::time::Instant::now();
                let payload = crate::binary::encode_directory_listing_result(request_id, &listing)?;
                let encode_ms = encode_start.elapsed().as_secs_f64() * 1000.0;
                log::debug!(
                    "job.timing method=ListDirectory run_ms={:.2} encode_ms={:.2}",
                    run_ms,
                    encode_ms
                );
                write_binary_response(writer, id, payload).await
            } else {
                let result = serde_json::to_value(&listing)
                    .map_err(|error| format!("failed to serialize listing: {error}"))?;
                write_json(writer, &JsonRpcResponse::result(id, result)).await
            }
        }
        Ok(Err(message)) => {
            write_json(writer, &JsonRpcResponse::application_error(id, message)).await
        }
        Err(message) => {
            write_json(
                writer,
                &JsonRpcResponse::application_error(id, format!("listing task failed: {message}")),
            )
            .await
        }
    }
}

pub(super) fn spawn_list_directory(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    path: String,
    options: Option<ListDirectoryOptions>,
) {
    tokio::spawn(async move {
        let response_id = id.clone();
        let result = list_directory_and_reply(
            &writer,
            scheduler,
            binary_hot_frames,
            cache,
            id,
            path,
            options,
        )
        .await;

        if let Err(message) = result {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(
                    response_id,
                    format!("listing task failed: {message}"),
                ),
            )
            .await;
        }
    });
}

/// Where a thumbnail job waits.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ThumbnailLane {
    /// Made here, on a core: the background lane.
    Background,
    /// Made by the media process: its own lane, so a slow file there never
    /// holds a permit the built-in formats need.
    Media,
    /// A video's, made by the video process: a lane of its own again.
    Video,
}

/// The media lane when every path is of a format the media process decodes,
/// the video lane when every path is a video. A batch that mixes kinds stays
/// on the background lane.
fn thumbnail_lane(paths: &[String]) -> ThumbnailLane {
    let all =
        |is_kind: fn(&str) -> bool| !paths.is_empty() && paths.iter().all(|path| is_kind(path));
    if all(simplefile_core::media::thumbnail_is_video) {
        ThumbnailLane::Video
    } else if all(simplefile_core::media::thumbnail_uses_media_process) {
        ThumbnailLane::Media
    } else {
        ThumbnailLane::Background
    }
}

/// What one `generate_thumbnail` request asks for.
pub(super) struct ThumbnailRequest {
    pub(super) path: String,
    pub(super) size: Option<u32>,
    /// For a video: how far into it the frame is, in percent.
    pub(super) position_percent: Option<u8>,
}

pub(super) async fn generate_thumbnail_and_reply(
    writer: &OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    request: ThumbnailRequest,
) -> Result<(), String> {
    let ThumbnailRequest {
        path,
        size,
        position_percent,
    } = request;
    let start = std::time::Instant::now();
    let lane = thumbnail_lane(std::slice::from_ref(&path));
    // Only a video has a frame to choose: a picture is one thumbnail
    // whatever position the request names.
    let position = position_percent.filter(|_| lane == ThumbnailLane::Video);
    let render = move || {
        if let Some(cached) = cache.get_thumbnail_at(&path, size, position) {
            return Ok(cached);
        }
        let bytes = simplefile_core::preview::generate_thumbnail_at(path.clone(), size, position)?;
        cache.put_thumbnail_at(&path, size, position, bytes.clone());
        Ok(bytes)
    };
    let result: Result<Result<Vec<u8>, String>, String> = match lane {
        ThumbnailLane::Video => scheduler.run_media(MediaLane::Video, render).await,
        ThumbnailLane::Media => scheduler.run_media(MediaLane::Thumbnail, render).await,
        ThumbnailLane::Background => scheduler.run_background(render).await,
    };
    let run_ms = start.elapsed().as_secs_f64() * 1000.0;

    match result {
        Ok(Ok(result)) => {
            if let Some(request_id) = binary_response_id(&binary_hot_frames, &id) {
                let encode_start = std::time::Instant::now();
                let payload = crate::binary::encode_thumbnail_result(request_id, &result)?;
                let encode_ms = encode_start.elapsed().as_secs_f64() * 1000.0;
                log::debug!(
                    "job.timing method=GenerateThumbnail run_ms={:.2} encode_ms={:.2}",
                    run_ms,
                    encode_ms
                );
                write_binary_response(writer, id, payload).await
            } else {
                use base64::{engine::general_purpose, Engine as _};
                let b64 = general_purpose::STANDARD.encode(&result);
                write_json(writer, &JsonRpcResponse::result(id, json!(b64))).await
            }
        }
        Ok(Err(message)) => {
            write_json(writer, &JsonRpcResponse::application_error(id, message)).await
        }
        Err(message) => {
            write_json(
                writer,
                &JsonRpcResponse::application_error(
                    id,
                    format!("thumbnail task failed: {message}"),
                ),
            )
            .await
        }
    }
}

pub(super) fn spawn_generate_thumbnail(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    request: ThumbnailRequest,
) {
    tokio::spawn(async move {
        let response_id = id.clone();
        let result =
            generate_thumbnail_and_reply(&writer, scheduler, binary_hot_frames, cache, id, request)
                .await;

        if let Err(message) = result {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(
                    response_id,
                    format!("thumbnail task failed: {message}"),
                ),
            )
            .await;
        }
    });
}

/// A picture for the preview pane, from the media process. It waits in the
/// media lane's preview permits: not behind a folder's thumbnails, and not
/// as foreground work, which would make every background job pause while
/// the media process decodes.
pub(super) fn spawn_render_image_preview(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    id: Option<Value>,
    path: String,
    max_dimension: Option<u32>,
) {
    tokio::spawn(async move {
        let rendered = scheduler
            .run_media(MediaLane::Preview, move || {
                simplefile_core::media::render_image_preview(path, max_dimension)
            })
            .await;
        let written = match rendered {
            Ok(Ok(preview)) => {
                if let Some(request_id) = binary_response_id(&binary_hot_frames, &id) {
                    match crate::binary::encode_image_preview_result(request_id, &preview) {
                        Ok(payload) => write_binary_response(&writer, id, payload).await,
                        Err(message) => {
                            write_json(&writer, &JsonRpcResponse::application_error(id, message))
                                .await
                        }
                    }
                } else {
                    use base64::{engine::general_purpose, Engine as _};
                    let result = json!({
                        "format": preview.format,
                        "width": preview.width,
                        "height": preview.height,
                        "data": general_purpose::STANDARD.encode(&preview.data),
                    });
                    write_json(&writer, &JsonRpcResponse::result(id, result)).await
                }
            }
            Ok(Err(message)) => {
                write_json(&writer, &JsonRpcResponse::application_error(id, message)).await
            }
            Err(message) => {
                write_json(
                    &writer,
                    &JsonRpcResponse::application_error(
                        id,
                        format!("image preview task failed: {message}"),
                    ),
                )
                .await
            }
        };
        // The connection is gone when a reply cannot be written.
        let _ = written;
    });
}

pub(super) async fn generate_thumbnails_and_reply(
    writer: &OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    paths: Vec<String>,
    size: Option<u32>,
) -> Result<(), String> {
    let start = std::time::Instant::now();
    let scheduler_for_task = scheduler.clone();
    let lane = thumbnail_lane(&paths);
    let render = move || {
        let mut results = Vec::with_capacity(paths.len());
        for path in paths {
            if let Some(cached) = cache.get_thumbnail(&path, size) {
                results.push(ThumbnailResult {
                    path,
                    data: Some(cached),
                    error: None,
                });
                continue;
            }
            scheduler_for_task.yield_if_foreground_active_blocking();
            match simplefile_core::preview::generate_thumbnail(path.clone(), size) {
                Ok(data) => {
                    cache.put_thumbnail(&path, size, data.clone());
                    results.push(ThumbnailResult {
                        path,
                        data: Some(data),
                        error: None,
                    });
                }
                Err(error) => {
                    results.push(ThumbnailResult {
                        path,
                        data: None,
                        error: Some(error),
                    });
                }
            }
        }
        results
    };
    let result = match lane {
        ThumbnailLane::Video => scheduler.run_media(MediaLane::Video, render).await,
        ThumbnailLane::Media => scheduler.run_media(MediaLane::Thumbnail, render).await,
        ThumbnailLane::Background => scheduler.run_background(render).await,
    };
    let run_ms = start.elapsed().as_secs_f64() * 1000.0;

    match result {
        Ok(results) => {
            if let Some(request_id) = binary_response_id(&binary_hot_frames, &id) {
                let encode_start = std::time::Instant::now();
                let payload = crate::binary::encode_thumbnail_results_result(request_id, &results)?;
                let encode_ms = encode_start.elapsed().as_secs_f64() * 1000.0;
                log::debug!(
                    "job.timing method=GenerateThumbnails run_ms={:.2} encode_ms={:.2}",
                    run_ms,
                    encode_ms
                );
                write_binary_response(writer, id, payload).await
            } else {
                use base64::{engine::general_purpose, Engine as _};
                let mut json_results = Vec::new();
                for r in results {
                    json_results.push(json!({
                        "path": r.path,
                        "data": r.data.as_ref().map(|d| general_purpose::STANDARD.encode(d)),
                        "error": r.error
                    }));
                }
                let result = serde_json::to_value(json_results).unwrap_or(Value::Null);
                write_json(writer, &JsonRpcResponse::result(id, result)).await
            }
        }
        Err(message) => {
            write_json(
                writer,
                &JsonRpcResponse::application_error(
                    id,
                    format!("thumbnail batch task failed: {message}"),
                ),
            )
            .await
        }
    }
}

pub(super) fn spawn_generate_thumbnails(
    writer: OutboundSink,
    scheduler: BlockingScheduler,
    binary_hot_frames: Arc<AtomicBool>,
    cache: SessionCache,
    id: Option<Value>,
    paths: Vec<String>,
    size: Option<u32>,
) {
    tokio::spawn(async move {
        let response_id = id.clone();
        let result = generate_thumbnails_and_reply(
            &writer,
            scheduler,
            binary_hot_frames,
            cache,
            id,
            paths,
            size,
        )
        .await;

        if let Err(message) = result {
            let _ = write_json(
                &writer,
                &JsonRpcResponse::application_error(
                    response_id,
                    format!("thumbnail batch task failed: {message}"),
                ),
            )
            .await;
        }
    });
}

/// Start the deadline *only* after an ambiguous publication. The worker
/// scope owns OS handles and reservations until it actually drains. A slow
/// Windows call can delay that drain, but cannot indefinitely delay review.
async fn unresolved_writes(
    id: &str,
    poll: std::time::Duration,
    grace: std::time::Duration,
) -> String {
    loop {
        if let Some(reason) = sumafile_transfer::task::find(id)
            .and_then(|task| task.incident().map(|f| f.message.clone()))
        {
            tokio::time::sleep(grace).await;
            return format!("{} Some writes may still be finishing. Check every outstanding item before continuing. {reason}",
                sumafile_transfer::reliability::UNCERTAIN_DESTINATION_PREFIX);
        }
        tokio::time::sleep(poll).await;
    }
}

pub(super) fn spawn_copy_move_with_progress(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    cache: SessionCache,
    job: CopyMoveJob,
) {
    tokio::spawn(async move {
        let CopyMoveJob {
            id,
            params,
            op_id,
            cancel,
            is_copy,
        } = job;
        let sources = params.sources;
        let destination = params.destination;
        let conflict_action = params.conflict_action;
        let operation_type = if is_copy { "copy" } else { "move" };
        let events_for_task = events.clone();
        let op_id_for_task = op_id.clone();
        let items = params.items;
        if is_copy && params.saved_scan.as_deref() == Some("use") {
            // The engine learns it by the pass's ID, as it learns a
            // task's own settings.
            crate::progress::go_by_saved_scans(&op_id);
        }
        let sources_for_cache =
            moved_from(&sources, items.iter().flatten().map(|item| &item.source));
        let destination_for_cache = destination.clone();
        let cancel_for_task = cancel.clone();

        let reported = Arc::new(AtomicBool::new(false));
        let suppress = reported.clone();
        let transfer = scheduler.run_transfer(move || {
            let emit = |update| {
                if !suppress.load(Ordering::Acquire) {
                    events_for_task.emit_progress(&update)
                }
            };
            let tuning = |update| {
                if !suppress.load(Ordering::Acquire) {
                    events_for_task.emit("transfer-tuning", &update)
                }
            };
            match items {
                Some(items) => crate::progress::transfer_items_with_tuning_blocking(
                    operation_type,
                    items
                        .into_iter()
                        .map(|item| crate::progress::TransferItem {
                            allow_stream_loss: item.allow_stream_loss,
                            source: item.source,
                            destination: item.destination,
                            action: item.action,
                        })
                        .collect(),
                    destination,
                    op_id_for_task,
                    cancel_for_task.clone(),
                    &emit,
                    &tuning,
                ),
                None => crate::progress::transfer_with_tuning_blocking(
                    operation_type,
                    sources,
                    destination,
                    op_id_for_task,
                    conflict_action,
                    cancel_for_task.clone(),
                    &emit,
                    &tuning,
                ),
            }
        });
        tokio::pin!(transfer);
        let mut result = tokio::select! {
            biased;
            result=&mut transfer => result,
            warning=unresolved_writes(&op_id,std::time::Duration::from_millis(200),std::time::Duration::from_secs(5))=>{
                reported.store(true,Ordering::Release);
                let response=JsonRpcResponse::application_error(id.clone(),warning);
                let _=write_json(&writer,&response).await;
                // No second reply, including a late success. Still invalidate
                // caches, carry confirmed move labels and unregister normally.
                transfer.await
            }
        };

        // A pass that ended before it began its scans was still asked.
        crate::progress::forget_saved_scan_request(&op_id);

        // Invalidating the destination and (for moves) the source roots
        // already drops every cached subtree and ancestor metric. Walking
        // each transferred item again was O(items x cache) on the runtime.
        cache.invalidate_path(&destination_for_cache);
        if !is_copy {
            cache.invalidate_paths(&sources_for_cache);
        }

        let committed = match &mut result {
            Ok(Ok(results)) => Some(results),
            Ok(Err(error)) => Some(&mut error.outcome.committed),
            Err(_) => None,
        };
        if let Some(committed) = committed {
            if !is_copy {
                // Labels follow what was moved, also when the move stopped part-way.
                let moved: Vec<(String, String)> = committed
                    .iter()
                    .flat_map(crate::progress::TransferResult::moved_paths)
                    .collect();
                if !moved.is_empty() {
                    let _ = tokio::task::spawn_blocking(move || {
                        crate::dispatch::carry_labels(&moved);
                    })
                    .await;
                }
            }
            // The merge receipts first: they name their item by its place
            // among the receipts, which the pieces below keep.
            if !reported.load(Ordering::Acquire) {
                if let Err(error) = stream_transfer_changes(&writer, &op_id, committed).await {
                    // An interrupted receipt stream cannot downgrade a known
                    // uncertain result to an ordinary retryable error.
                    if !matches!(&result,Ok(Err(e)) if e.message.contains(sumafile_transfer::reliability::UNCERTAIN_DESTINATION_PREFIX))
                    {
                        result = Err(error);
                    }
                }
            }
        }
        if !reported.load(Ordering::Acquire) {
            let response = transfer_result_response(&writer, &op_id, id, result).await;
            let _ = write_json(&writer, &response).await;
        }
        registry.remove_token(&op_id, &cancel).await;
    });
}

/// A comparison runs where a transfer runs: it reads the same drives, and
/// is found by Cancel and Pause under its ID in the same way.
pub(super) fn spawn_compare_with_progress(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    job: CompareJob,
) {
    tokio::spawn(async move {
        let CompareJob {
            id,
            params,
            op_id,
            cancel,
        } = job;
        let op_id_for_task = op_id.clone();
        let cancel_for_task = cancel.clone();
        let result = scheduler
            .run_transfer(move || {
                let emit = |update| events.emit_progress(&update);
                let tuning = |update| events.emit("transfer-tuning", &update);
                crate::progress::compare_with_tuning_blocking(
                    params.sources,
                    params.destination,
                    op_id_for_task,
                    cancel_for_task,
                    &emit,
                    &tuning,
                )
            })
            .await;
        let response = scheduled_result_response(
            id,
            result,
            "comparison task",
            "failed to serialize comparison result",
        );
        let _ = write_json(&writer, &response).await;
        registry.remove_token(&op_id, &cancel).await;
    });
}

pub(super) fn spawn_search_files(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    job: SearchJob,
) {
    let SearchJob {
        stream_order,
        id,
        options,
        registry_id,
        cancel,
    } = job;
    tokio::spawn(async move {
        enum Reply {
            Rows(Vec<SearchResult>),
            Order(Vec<usize>),
        }
        let start = std::time::Instant::now();
        let binary_request_id = binary_response_id(&events.binary_hot_frames, &id);
        let search_id = options.search_id.clone();
        let cancel_for_task = cancel.clone();

        let events_for_task = events.clone();
        let search_id_for_task = search_id.clone();
        let result = scheduler
            .run_foreground(move || {
                let emit_batch = |batch: Vec<SearchResult>| {
                    events_for_task.emit_search_results_batch(search_id_for_task.as_deref(), &batch)
                };
                let result = if stream_order {
                    crate::search::search_files_order(options, cancel_for_task, &emit_batch)
                        .map(|(order, coverage)| (Reply::Order(order), coverage))
                } else {
                    crate::search::search_files_blocking(options, cancel_for_task, &emit_batch)
                        .map(|(rows, coverage)| (Reply::Rows(rows), coverage))
                };
                if let Ok((results, coverage)) = &result {
                    let count = match results {
                        Reply::Order(indices) => indices.len(),
                        Reply::Rows(rows) => rows.len(),
                    };
                    events_for_task.emit(
                        SEARCH_COMPLETE,
                        &json!({
                            "search_id": search_id_for_task,
                            "count": count,
                            "unreadable": coverage.unreadable,
                            "depth_excluded": coverage.depth_excluded,
                            "content_skipped": coverage.content_skipped,
                            "limited": coverage.limited,
                        }),
                    );
                }
                result.map(|(results, _)| results)
            })
            .await;

        let run_ms = start.elapsed().as_secs_f64() * 1000.0;
        log::debug!("job.timing method=SearchFiles run_ms={:.2}", run_ms);

        let response = match result {
            Ok(Ok(Reply::Order(order))) => JsonRpcResponse::result(id, json!({ "order": order })),
            Ok(Ok(Reply::Rows(results))) => {
                if let Some(request_id) =
                    binary_request_id.filter(|_| results.iter().all(|row| row.hit.is_none()))
                {
                    match crate::binary::encode_search_results_result(request_id, &results) {
                        Ok(payload) => {
                            let _ = write_binary_response(&writer, id.clone(), payload).await;
                            registry.remove_token(&registry_id, &cancel).await;
                            return;
                        }
                        Err(error) => JsonRpcResponse::application_error(
                            id,
                            format!("failed to encode binary search result: {error}"),
                        ),
                    }
                } else {
                    json_result_response(id, results, "failed to serialize search result")
                }
            }
            Ok(Err(message)) => JsonRpcResponse::application_error(id, message),
            Err(error) => {
                JsonRpcResponse::application_error(id, format!("search task failed: {error}"))
            }
        };

        let _ = write_json(&writer, &response).await;
        registry.remove_token(&registry_id, &cancel).await;
    });
}

pub(super) fn spawn_duplicate_check(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    job: DuplicateCheckJob,
) {
    let DuplicateCheckJob {
        id,
        mut options,
        use_cache,
        operation_id,
        cancel,
    } = job;
    let directory = options.roots.join("; ");
    tokio::spawn(async move {
        let cancel_for_task = cancel.clone();
        let events_for_task = events.clone();
        let operation_id_for_task = operation_id.clone();
        let queued_directory = directory.clone();
        events
            .emit_progress_async(&ProgressUpdate {
                operation_id: operation_id.clone(),
                operation_type: "duplicate-check".to_string(),
                current: 0,
                total: 0,
                current_files: 0,
                total_files: 0,
                current_item: queued_directory,
                status: "queued".to_string(),
                error: None,
                transferred: 0,
            })
            .await;
        let start = std::time::Instant::now();
        let scheduler_for_task = scheduler.clone();
        let result = scheduler
            .run_background(move || {
                let emit = |current, total, item: &str| {
                    scheduler_for_task.yield_if_foreground_active_blocking();
                    events_for_task.emit_progress(&ProgressUpdate {
                        operation_id: operation_id_for_task.clone(),
                        operation_type: "duplicate-check".to_string(),
                        current,
                        total,
                        current_files: 0,
                        total_files: 0,
                        current_item: item.to_string(),
                        status: "running".to_string(),
                        error: None,
                        transferred: 0,
                    });
                };
                // As many reads at once as the slowest of the drives takes.
                if options.reads_at_once.is_none() {
                    options.reads_at_once = options
                        .roots
                        .iter()
                        .map(|root| crate::progress::duplicate_reads_at_once(root))
                        .min();
                }
                if use_cache {
                    options.cache_file = simplefile_core::settings_store::app_data_dir()
                        .ok()
                        .map(|folder| folder.join(simplefile_core::duplicates::CACHE_FILE_NAME));
                }
                scan_duplicates(options, &cancel_for_task, emit)
            })
            .await;
        let run_ms = start.elapsed().as_secs_f64() * 1000.0;
        log::debug!("job.timing method=DuplicateCheck total_ms={run_ms:.2}");

        let response = scheduled_result_response(
            id,
            result,
            "duplicate check task",
            "failed to serialize duplicate check result",
        );
        let _ = write_json(&writer, &response).await;
        registry.remove_token(&operation_id, &cancel).await;
    });
}

/// Run duplicate checks and mutations off the request loop. Full content
/// verification may read gigabytes. On cancellation, mutations still report
/// the outcome of each item so completed work remains visible and undoable.
pub(super) fn spawn_duplicate_action(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    cache: SessionCache,
    job: DuplicateActionJob,
) {
    let DuplicateActionJob {
        id,
        action,
        operation_id,
        cancel,
    } = job;
    tokio::spawn(async move {
        let cancel_for_task = cancel.clone();
        let result = scheduler
            .run_background(move || {
                #[cfg(test)]
                crate::dispatch::duplicate_action_hold::wait_if_held();
                match action {
                    crate::dispatch::DuplicateAction::Verify(groups) => {
                        simplefile_core::duplicates::act::verify_groups(&groups, &cancel_for_task)
                            .map(|checks| serde_json::to_value(checks).unwrap_or(Value::Null))
                    }
                    crate::dispatch::DuplicateAction::Remove { groups, permanent } => {
                        let outcomes = simplefile_core::duplicates::act::remove_copies(
                            &groups,
                            permanent,
                            &cancel_for_task,
                        );
                        let removed: Vec<_> = outcomes
                            .iter()
                            .filter(|item| item.error.is_none())
                            .map(|item| item.path.clone())
                            .collect();
                        cache.invalidate_paths(&removed);
                        if permanent && !removed.is_empty() {
                            crate::dispatch::forget_labels(&removed);
                        }
                        Ok(serde_json::to_value(outcomes).unwrap_or(Value::Null))
                    }
                    crate::dispatch::DuplicateAction::HardLink(group) => {
                        let outcomes = simplefile_core::duplicates::act::replace_with_hard_links(
                            &group,
                            &cancel_for_task,
                        );
                        Ok(serde_json::to_value(outcomes).unwrap_or(Value::Null))
                    }
                }
            })
            .await;
        let response = scheduled_result_response(
            id,
            result,
            "duplicate action task",
            "failed to serialize duplicate action result",
        );
        let _ = write_json(&writer, &response).await;
        registry.remove_token(&operation_id, &cancel).await;
    });
}

pub(super) fn spawn_disk_cleanup(
    writer: OutboundSink,
    registry: std::sync::Arc<OperationRegistry>,
    scheduler: BlockingScheduler,
    events: EventSink,
    job: DiskCleanupJob,
) {
    let DiskCleanupJob {
        id,
        directory,
        size_threshold,
        operation_id,
        cancel,
    } = job;
    tokio::spawn(async move {
        let cancel_for_task = cancel.clone();
        let events_for_task = events.clone();
        let operation_id_for_task = operation_id.clone();
        let queued_directory = directory.clone();
        events
            .emit_progress_async(&ProgressUpdate {
                operation_id: operation_id.clone(),
                operation_type: "cleanup".to_string(),
                current: 0,
                total: 0,
                current_files: 0,
                total_files: 0,
                current_item: queued_directory,
                status: "queued".to_string(),
                error: None,
                transferred: 0,
            })
            .await;
        let scheduler_for_task = scheduler.clone();
        let result = scheduler
            .run_background(move || {
                let emit = |current, total, item: &str| {
                    scheduler_for_task.yield_if_foreground_active_blocking();
                    events_for_task.emit_progress(&ProgressUpdate {
                        operation_id: operation_id_for_task.clone(),
                        operation_type: "cleanup".to_string(),
                        current,
                        total,
                        current_files: 0,
                        total_files: 0,
                        current_item: item.to_string(),
                        status: "running".to_string(),
                        error: None,
                        transferred: 0,
                    });
                };
                scan_disk_cleanup(&directory, size_threshold, &cancel_for_task, emit)
            })
            .await;

        let response = scheduled_result_response(
            id,
            result,
            "disk cleanup task",
            "failed to serialize cleanup result",
        );
        let _ = write_json(&writer, &response).await;
        registry.remove_token(&operation_id, &cancel).await;
    });
}

#[cfg(test)]
mod tests {
    use super::{thumbnail_lane, ThumbnailLane};

    #[tokio::test]
    async fn only_an_unresolved_publication_starts_the_drain_deadline() {
        use std::time::Duration;
        use sumafile_transfer::reliability::{Failure, UNCERTAIN_DESTINATION_PREFIX};
        let id = sumafile_transfer::ids::generate_transfer_operation_id();
        let running = sumafile_transfer::task::begin(&id);
        let watch =
            || super::unresolved_writes(&id, Duration::from_millis(1), Duration::from_millis(5));
        assert!(tokio::time::timeout(Duration::from_millis(25), watch())
            .await
            .is_err());
        running.freeze(&Failure::from(format!(
            "{UNCERTAIN_DESTINATION_PREFIX} lost rename reply"
        )));
        let message = tokio::time::timeout(Duration::from_secs(2), watch())
            .await
            .unwrap();
        assert!(message.starts_with(UNCERTAIN_DESTINATION_PREFIX));
        assert!(message.contains("lost rename reply"));
        assert!(running.stopped());
    }

    fn lane(paths: &[&str]) -> ThumbnailLane {
        thumbnail_lane(
            &paths
                .iter()
                .map(|path| (*path).to_string())
                .collect::<Vec<_>>(),
        )
    }

    #[test]
    fn a_thumbnail_the_media_process_makes_waits_in_the_media_lane() {
        assert_eq!(lane(&[r"C:\Art\cover.psd"]), ThumbnailLane::Media);
        assert_eq!(
            lane(&[r"C:\Raw\a.CR2", r"C:\Raw\b.nef"]),
            ThumbnailLane::Media
        );
    }

    #[test]
    fn a_video_waits_in_the_video_lane() {
        assert_eq!(lane(&[r"C:\Films\a.mp4"]), ThumbnailLane::Video);
        assert_eq!(
            lane(&[r"C:\Films\a.MKV", r"C:\Films\b.webm"]),
            ThumbnailLane::Video
        );
    }

    #[test]
    fn a_batch_of_videos_and_pictures_stays_in_the_background_lane() {
        assert_eq!(
            lane(&[r"C:\Films\a.mp4", r"C:\Photos\a.jpg"]),
            ThumbnailLane::Background
        );
        assert_eq!(
            lane(&[r"C:\Films\a.mp4", r"C:\Art\cover.psd"]),
            ThumbnailLane::Background
        );
    }

    #[test]
    fn built_in_formats_and_mixed_batches_stay_in_the_background_lane() {
        assert_eq!(lane(&[r"C:\Photos\a.jpg"]), ThumbnailLane::Background);
        assert_eq!(
            lane(&[r"C:\Art\cover.psd", r"C:\Photos\a.jpg"]),
            ThumbnailLane::Background
        );
        assert_eq!(lane(&[]), ThumbnailLane::Background);
    }
}

/// The paths a move takes its entries from: the selection, and the sources
/// of a pass of exact items (a retry, an Undo of a merge), which names no
/// selection. Their cached listings and folder sizes are dropped after it.
fn moved_from<'a>(
    sources: &'a [String],
    item_sources: impl Iterator<Item = &'a String>,
) -> Vec<String> {
    sources.iter().chain(item_sources).cloned().collect()
}

#[cfg(test)]
mod moved_from_tests {
    /// A pass of exact items names no selection. With the selection alone,
    /// nothing cached for the folders it moved out of was dropped: they kept
    /// their old listings and sizes.
    #[test]
    fn a_pass_of_exact_items_names_what_it_moved_from() {
        let item_sources = ["/from/a.txt".to_string()];

        assert_eq!(super::moved_from(&[], item_sources.iter()), ["/from/a.txt"]);
        assert_eq!(
            super::moved_from(&["/from/b".to_string()], [].iter()),
            ["/from/b"]
        );
    }
}

#[cfg(test)]
mod receipt_chunk_tests {
    use super::{receipt_chunks, RECEIPT_CHUNK_BYTES};
    use crate::progress::TransferResult;

    fn receipts(count: usize, path_bytes: usize) -> Vec<TransferResult> {
        (0..count)
            .map(|index| TransferResult {
                revision: None,
                streams_omitted: false,
                source: format!("{index:0path_bytes$}"),
                destination: format!("{index:0path_bytes$}"),
                changes: None,
            })
            .collect()
    }

    #[tokio::test]
    async fn partial_outcome_streams_every_field_with_exact_offsets_and_sizes() {
        use crate::progress::{TransferBatchOutcome, TransferFailure, TransferKept};
        use crate::session::io::{read_frame, spawn_writer};
        use serde_json::{json, Value};

        let (mut reader, sink) = tokio::io::duplex(65536);
        let writer = spawn_writer(sink);
        let outcome = TransferBatchOutcome {
            operation_id: "op".to_owned(),
            status: "failed".to_owned(),
            committed: receipts(15, 48),
            skipped: receipts(5, 8),
            failed: (0..15)
                .map(|i| TransferFailure {
                    source: format!(r"C:\src\{i}"),
                    destination: format!(r"C:\dst\{i}"),
                    kind: "conflict".to_owned(),
                    error: "name \"in use\" 😃\n".repeat(4),
                })
                .collect(),
            pending: vec!["pending".into(); 150],
            kept_files: vec![TransferKept {
                record_id: "record-a".into(),
                generation: 1,
                source: "source".into(),
                destination: "kept".into(),
                bytes: 745,
            }],
        };
        let expected = json!(outcome);
        assert_eq!(
            super::partial_outcome_data(&writer, &outcome, RECEIPT_CHUNK_BYTES)
                .await
                .unwrap(),
            expected
        );
        const LIMIT: usize = 512;
        let terminal = super::partial_outcome_data(&writer, &outcome, LIMIT)
            .await
            .unwrap();
        drop(writer);
        assert!(super::json_size(&terminal).unwrap() <= LIMIT);
        assert_eq!(terminal["operation_id"], "op");
        assert_eq!(terminal["status"], "failed");
        let mut seen = std::collections::HashMap::<String, Vec<Value>>::new();
        while let Ok(bytes) = read_frame(&mut reader).await {
            assert!(bytes.len() <= LIMIT);
            let frame: Value = serde_json::from_slice(&bytes).unwrap();
            assert_eq!(frame["method"], simplefile_ipc::TRANSFER_RESULTS);
            let params = &frame["params"];
            assert_eq!(params["operation_id"], "op");
            let field = params["field"].as_str().unwrap();
            let key = if field == "committed" {
                "results"
            } else {
                field
            };
            let collected = seen.entry(field.to_owned()).or_default();
            assert_eq!(params["offset"], collected.len());
            collected.extend(params[key].as_array().unwrap().iter().cloned());
        }
        for field in ["committed", "skipped", "failed", "pending", "kept_files"] {
            assert_eq!(terminal["stream_counts"][field], seen[field].len());
            assert_eq!(expected[field], json!(seen[field]));
        }
    }

    /// One selection of several hundred thousand items makes a reply larger
    /// than a frame may be. The reply was then replaced by an error after
    /// every file had been copied, and the host had nothing to undo with.
    /// Such receipts go ahead of the reply in pieces, all of them, in order.
    #[test]
    fn receipts_too_large_for_one_reply_are_cut_into_pieces_that_fit() {
        let results = receipts(2_000, 200);
        let limit = 64 * 1024;

        let chunks = receipt_chunks(&results, limit).expect("too large for one reply");

        assert!(chunks.len() > 1);
        assert!(chunks.iter().all(|chunk| !chunk.is_empty()));
        for chunk in &chunks {
            let bytes = serde_json::to_vec(chunk).unwrap().len();
            assert!(bytes <= limit + 1024, "a piece of {bytes} bytes");
        }
        let rejoined: Vec<&str> = chunks
            .iter()
            .flat_map(|chunk| chunk.iter().map(|result| result.source.as_str()))
            .collect();
        let sent: Vec<&str> = results
            .iter()
            .map(|result| result.source.as_str())
            .collect();
        assert_eq!(rejoined, sent);
    }

    /// An ordinary copy is answered as before, in its reply.
    #[test]
    fn receipts_that_fit_stay_in_the_reply() {
        assert!(receipt_chunks(&receipts(100, 100), RECEIPT_CHUNK_BYTES).is_none());
        assert!(receipt_chunks(&[], RECEIPT_CHUNK_BYTES).is_none());
    }

    /// The piece size leaves a frame far below the 80 MiB a frame may be.
    #[test]
    fn a_piece_is_far_below_the_frame_limit() {
        assert!(RECEIPT_CHUNK_BYTES * 8 <= simplefile_ipc::MAX_FRAME_BYTES as usize);
    }
}
