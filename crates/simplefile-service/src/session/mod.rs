#[cfg(all(windows, feature = "durable-transfers"))]
mod copy_replies;
mod fact_jobs;
mod io;
mod jobs;
mod listing_jobs;
mod transfer_request;

use std::time::Instant;

use crate::dispatch::{dispatch, Dispatch, SessionState};
use crate::listing_views::ListingViews;
use crate::progress::OperationRegistry;
use crate::scheduler::BlockingScheduler;
use crate::watcher::WatcherState;
use io::{read_frame_with_limit, spawn_writer, write_json};

/// Before the handshake only a handshake request is acceptable; nothing that
/// legitimately arrives then needs more than this, so an unauthenticated
/// client cannot make the service allocate the full 80 MiB frame limit.
const PRE_HANDSHAKE_FRAME_LIMIT: u32 = 64 * 1024;
use jobs::{
    spawn_compare_with_progress, spawn_copy_move_with_progress, spawn_disk_cleanup,
    spawn_duplicate_check, spawn_folder_item_count, spawn_folder_metrics, spawn_folder_size,
    spawn_generate_thumbnail, spawn_generate_thumbnails, spawn_install_update,
    spawn_list_directory, spawn_render_image_preview, spawn_search_files, CompareJob, CopyMoveJob,
    DiskCleanupJob, DuplicateActionJob, DuplicateCheckJob, EventSink, SearchJob, ThumbnailRequest,
};
use serde_json::{json, Value};
use simplefile_ipc::frame::FrameError;
use simplefile_ipc::rpc::{JsonRpcRequest, JsonRpcResponse};
use tokio::io::{AsyncRead, AsyncWrite};

// A client that stops reading login errors must release its engine slot
// just as promptly as one that stops sending the first frame.
async fn write_response(
    writer: &io::OutboundSink,
    response: &JsonRpcResponse,
    deadline: Option<tokio::time::Instant>,
) -> Result<(), String> {
    let reply = write_json(writer, response);
    match deadline {
        Some(limit) => tokio::time::timeout_at(limit, reply)
            .await
            .map_err(|_| "Engine handshake expired".to_string())?,
        None => reply.await,
    }
}

pub async fn serve_connection<R, W>(
    mut reader: R,
    writer: W,
    mut state: SessionState,
) -> Result<(), String>
where
    R: AsyncRead + Unpin,
    W: AsyncWrite + Unpin + Send + 'static,
{
    let writer = spawn_writer(writer);
    #[cfg(all(windows, feature = "engine"))]
    let engine = crate::local_copy::handoff::active();
    #[cfg(all(windows, feature = "engine"))]
    let login_deadline =
        engine.then(|| tokio::time::Instant::now() + std::time::Duration::from_secs(5));
    #[cfg(not(all(windows, feature = "engine")))]
    let login_deadline: Option<tokio::time::Instant> = None;
    #[cfg(all(windows, feature = "durable-transfers"))]
    let mut copy_replies = crate::local_copy::active().then(copy_replies::CopyReplies::new);
    let operations = std::sync::Arc::new(OperationRegistry::default());
    let searches = std::sync::Arc::new(OperationRegistry::default());
    let duplicate_scans = std::sync::Arc::new(OperationRegistry::default());
    let cleanup_scans = std::sync::Arc::new(OperationRegistry::default());
    let scheduler = BlockingScheduler::default();
    let mut watcher_state = WatcherState::default();
    let binary_hot_frames = state.binary_hot_frames.clone();
    let cache = state.cache.clone();
    let events = EventSink::new(writer.clone(), binary_hot_frames.clone());
    let views = ListingViews::default();
    let listing = listing_jobs::ListingContext {
        writer: writer.clone(),
        scheduler: scheduler.clone(),
        binary_hot_frames: binary_hot_frames.clone(),
        cache: cache.clone(),
        views: views.clone(),
        events: events.clone(),
    };

    let result = async {
        loop {
            let frame_limit = if state.handshake_done {
                simplefile_ipc::MAX_FRAME_BYTES
            } else {
                PRE_HANDSHAKE_FRAME_LIMIT
            };
            #[cfg(all(windows, feature = "engine"))]
            let frame_limit = if engine {
                frame_limit.min(512 * 1024)
            } else {
                frame_limit
            };
            let frame = read_frame_with_limit(&mut reader, frame_limit);
            let deadline = login_deadline.filter(|_| !state.handshake_done);
            let frame = async {
                if let Some(limit) = deadline {
                    tokio::time::timeout_at(limit, frame)
                        .await
                        .unwrap_or(Err(FrameError::UnexpectedEof))
                } else {
                    frame.await
                }
            };
            let payload = match frame.await {
                Ok(payload) => payload,
                Err(FrameError::UnexpectedEof) => return Ok(()),
                Err(FrameError::Oversize { length }) => {
                    return Err(format!("inbound frame too large: {length}"));
                }
                Err(error) => return Err(error.to_string()),
            };

            let dispatch_start = Instant::now();
            let (method, action) =
                if state.handshake_done && payload.starts_with(transfer_request::MAGIC) {
                    if state.explorer_browser {
                        return Err("The Explorer browser refuses framed transfers".into());
                    }
                    #[cfg(all(windows, feature = "durable-transfers"))]
                    if crate::local_copy::active() {
                        return Err("The copy fixture refuses framed legacy transfers".into());
                    }
                    transfer_request::receive(&mut reader, payload).await?
                } else {
                    // A malformed frame is the client's bug, not grounds to drop the
                    // session: answer with a JSON-RPC parse error and keep serving.
                    let request: JsonRpcRequest = match serde_json::from_slice(&payload) {
                        Ok(request) => request,
                        Err(error) => {
                            let response = JsonRpcResponse::error(
                                None,
                                simplefile_ipc::ERR_PARSE,
                                format!("invalid JSON-RPC request: {error}"),
                            );
                            write_response(&writer, &response, deadline).await?;
                            continue;
                        }
                    };

                    let action = dispatch(&mut state, &request);
                    (request.method, action)
                };
            let dispatch_ms = dispatch_start.elapsed().as_secs_f64() * 1000.0;

            match action {
                Dispatch::Reply(response) => write_response(&writer, &response, deadline).await?,
                #[cfg(all(windows, feature = "durable-transfers"))]
                Dispatch::ReadLocalSnapshot { id, lookup } => {
                    copy_replies
                        .as_mut()
                        .ok_or("No copy session")?
                        .observe(id, lookup, &writer, &scheduler)
                        .await?;
                }
                #[cfg(all(windows, feature = "durable-transfers"))]
                Dispatch::WaitLocalCopy { id, mut waiter } => {
                    let sink = writer.clone();
                    tokio::spawn(async move {
                        // Keep the bounded permit through the actual write. A
                        // disconnected listener releases its slot immediately.
                        tokio::select! {
                            _ = sink.sender.closed() => {}
                            sequence = waiter.next() => {
                                let reply = JsonRpcResponse::result(id, Value::from(sequence));
                                let _ = write_json(&sink, &reply).await;
                            }
                        }
                    });
                }
                Dispatch::Blocking { id, job } => {
                    // Bound queued requests *and* replies waiting on an unread
                    // pipe. Already admitted workers never need these permits.
                    #[cfg(all(windows, feature = "durable-transfers"))]
                    let slot = match &copy_replies {
                        Some(replies) => Some(replies.reserve().await?),
                        None => None,
                    };
                    jobs::spawn_blocking_reply(
                        writer.clone(),
                        scheduler.clone(),
                        id,
                        job,
                        #[cfg(all(windows, feature = "durable-transfers"))]
                        slot,
                    );
                }
                Dispatch::ListDirectory { id, path, options } => {
                    spawn_list_directory(
                        writer.clone(),
                        scheduler.clone(),
                        binary_hot_frames.clone(),
                        cache.clone(),
                        id,
                        path,
                        options,
                    );
                }
                Dispatch::OpenListingView { id, params } => {
                    listing_jobs::spawn_open_listing_view(listing.clone(), id, params);
                }
                Dispatch::GetListingViewRange {
                    id,
                    view_id,
                    offset,
                    count,
                } => {
                    listing_jobs::reply_listing_view_range(&listing, id, &view_id, offset, count)
                        .await?;
                }
                Dispatch::GetListingPositions { id, view_id, names } => {
                    listing_jobs::listing_positions(listing.clone(), id, view_id, names);
                }
                Dispatch::LocateListingEntry {
                    id,
                    view_id,
                    name,
                    prefix,
                } => {
                    listing_jobs::locate_listing_entry(listing.clone(), id, view_id, name, prefix);
                }
                Dispatch::RefreshListingView { id, view_id } => {
                    listing_jobs::spawn_refresh_listing_view(listing.clone(), id, view_id);
                }
                Dispatch::CloseListingView { id, view_id } => {
                    listing_jobs::close_listing_view(&listing, &view_id);
                    write_json(&writer, &JsonRpcResponse::result(id, Value::Null)).await?;
                }
                Dispatch::CopyWithProgress { id, params } => {
                    let op_id = params
                        .operation_id
                        .clone()
                        .unwrap_or_else(crate::progress::generate_transfer_operation_id);
                    let cancel = operations.register(&op_id).await;
                    spawn_copy_move_with_progress(
                        writer.clone(),
                        operations.clone(),
                        scheduler.clone(),
                        events.clone(),
                        cache.clone(),
                        CopyMoveJob {
                            id,
                            params,
                            op_id,
                            cancel,
                            is_copy: true,
                        },
                    );
                }
                Dispatch::CompareWithProgress { id, params } => {
                    let op_id = params
                        .operation_id
                        .clone()
                        .unwrap_or_else(crate::progress::generate_transfer_operation_id);
                    let cancel = operations.register(&op_id).await;
                    spawn_compare_with_progress(
                        writer.clone(),
                        operations.clone(),
                        scheduler.clone(),
                        events.clone(),
                        CompareJob {
                            id,
                            params,
                            op_id,
                            cancel,
                        },
                    );
                }
                Dispatch::MoveWithProgress { id, params } => {
                    let op_id = params
                        .operation_id
                        .clone()
                        .unwrap_or_else(crate::progress::generate_transfer_operation_id);
                    let cancel = operations.register(&op_id).await;
                    spawn_copy_move_with_progress(
                        writer.clone(),
                        operations.clone(),
                        scheduler.clone(),
                        events.clone(),
                        cache.clone(),
                        CopyMoveJob {
                            id,
                            params,
                            op_id,
                            cancel,
                            is_copy: false,
                        },
                    );
                }
                Dispatch::ArchiveOperation {
                    id,
                    operation_id,
                    operation,
                } => {
                    // Registered before spawning, so a cancel_operation that
                    // follows the start request finds the token.
                    let cancel = operations.register(&operation_id).await;
                    jobs::spawn_archive_operation(
                        writer.clone(),
                        operations.clone(),
                        scheduler.clone(),
                        events.clone(),
                        cache.clone(),
                        jobs::ArchiveOperationJob {
                            id,
                            operation_id,
                            operation,
                            cancel,
                        },
                    );
                }
                Dispatch::CancelOperation { id, operation_id } => {
                    let cancelled = operations.cancel(&operation_id).await;
                    write_json(&writer, &JsonRpcResponse::result(id, json!(cancelled))).await?;
                }
                Dispatch::SearchFiles {
                    id,
                    options,
                    stream_order,
                } => {
                    // Register before spawning: a cancel that follows the start
                    // request immediately (type-ahead) must find the token.
                    let registry_id = options
                        .search_id
                        .clone()
                        .unwrap_or_else(simplefile_core::utils::generate_operation_id);
                    let cancel = searches.register(&registry_id).await;
                    spawn_search_files(
                        writer.clone(),
                        searches.clone(),
                        scheduler.clone(),
                        events.clone(),
                        SearchJob {
                            stream_order,
                            id,
                            options,
                            registry_id,
                            cancel,
                        },
                    );
                }
                Dispatch::CancelSearch { id, search_id } => {
                    searches.cancel(&search_id).await;
                    write_json(&writer, &JsonRpcResponse::result(id, Value::Null)).await?;
                }
                Dispatch::WatchDirectory { id, paths } => {
                    let events = events.clone();
                    let cache_for_watch = cache.clone();
                    let views_for_watch = views.clone();
                    let runtime = tokio::runtime::Handle::current();
                    let scheduler_for_watch = scheduler.clone();
                    // The folders are opened on the watcher's own thread: the
                    // answer is awaited, so no runtime worker waits on a disk.
                    let watching =
                        crate::watcher::start_watch(paths, &mut watcher_state, move |change| {
                            cache_for_watch.invalidate_path(&change.event.path);
                            if change.notify {
                                events.emit_file_change(&change.event);
                            }
                            listing_jobs::apply_watch_change(
                                &views_for_watch,
                                &cache_for_watch,
                                &events,
                                &runtime,
                                &scheduler_for_watch,
                                &change,
                            );
                        });
                    // Answered when the folders are open, by a task of its
                    // own: awaited here, a share slow to answer held every
                    // other request of the session.
                    let writer = writer.clone();
                    tokio::spawn(async move {
                        let response = match watching.done().await {
                            Ok(()) => JsonRpcResponse::result(id, Value::Null),
                            Err(message) => JsonRpcResponse::application_error(id, message),
                        };
                        let _ = write_json(&writer, &response).await;
                    });
                }
                Dispatch::UnwatchDirectory { id } => {
                    crate::watcher::unwatch_directory(&mut watcher_state);
                    write_json(&writer, &JsonRpcResponse::result(id, Value::Null)).await?;
                }
                Dispatch::DuplicateCheck {
                    id,
                    options,
                    use_cache,
                    operation_id,
                } => {
                    let operation_id =
                        operation_id.unwrap_or_else(simplefile_core::utils::generate_operation_id);
                    let cancel = duplicate_scans.register(&operation_id).await;
                    spawn_duplicate_check(
                        writer.clone(),
                        duplicate_scans.clone(),
                        scheduler.clone(),
                        events.clone(),
                        DuplicateCheckJob {
                            id,
                            options,
                            use_cache,
                            operation_id,
                            cancel,
                        },
                    );
                }
                Dispatch::DuplicateAction {
                    id,
                    operation_id,
                    action,
                } => {
                    // In the scans' registry: a cancel_duplicate_check with
                    // its ID or with none, and the end of the session, stop
                    // it. A cancel of a scan by the scan's own ID does not.
                    let operation_id =
                        operation_id.unwrap_or_else(simplefile_core::utils::generate_operation_id);
                    let cancel = duplicate_scans.register(&operation_id).await;
                    jobs::spawn_duplicate_action(
                        writer.clone(),
                        duplicate_scans.clone(),
                        scheduler.clone(),
                        cache.clone(),
                        DuplicateActionJob {
                            id,
                            action,
                            operation_id,
                            cancel,
                        },
                    );
                }
                Dispatch::CancelDuplicateCheck { id, operation_id } => {
                    if let Some(operation_id) = operation_id {
                        duplicate_scans.cancel(&operation_id).await;
                    } else {
                        duplicate_scans.cancel_all().await;
                    }
                    write_json(&writer, &JsonRpcResponse::result(id, Value::Null)).await?;
                }
                Dispatch::DiskCleanup {
                    id,
                    directory,
                    size_threshold,
                    operation_id,
                } => {
                    let operation_id =
                        operation_id.unwrap_or_else(simplefile_core::utils::generate_operation_id);
                    let cancel = cleanup_scans.register(&operation_id).await;
                    spawn_disk_cleanup(
                        writer.clone(),
                        cleanup_scans.clone(),
                        scheduler.clone(),
                        events.clone(),
                        DiskCleanupJob {
                            id,
                            directory,
                            size_threshold,
                            operation_id,
                            cancel,
                        },
                    );
                }
                Dispatch::CancelDiskCleanup { id, operation_id } => {
                    if let Some(operation_id) = operation_id {
                        cleanup_scans.cancel(&operation_id).await;
                    } else {
                        cleanup_scans.cancel_all().await;
                    }
                    write_json(&writer, &JsonRpcResponse::result(id, Value::Null)).await?;
                }
                Dispatch::InstallUpdate { id, offer } => {
                    spawn_install_update(
                        writer.clone(),
                        scheduler.clone(),
                        events.clone(),
                        id,
                        offer,
                    );
                }
                Dispatch::GenerateThumbnail {
                    id,
                    path,
                    size,
                    position_percent,
                } => {
                    spawn_generate_thumbnail(
                        writer.clone(),
                        scheduler.clone(),
                        binary_hot_frames.clone(),
                        cache.clone(),
                        id,
                        ThumbnailRequest {
                            path,
                            size,
                            position_percent,
                        },
                    );
                }
                Dispatch::GenerateThumbnails { id, paths, size } => {
                    spawn_generate_thumbnails(
                        writer.clone(),
                        scheduler.clone(),
                        binary_hot_frames.clone(),
                        cache.clone(),
                        id,
                        paths,
                        size,
                    );
                }
                Dispatch::RenderImagePreview {
                    id,
                    path,
                    max_dimension,
                } => {
                    spawn_render_image_preview(
                        writer.clone(),
                        scheduler.clone(),
                        binary_hot_frames.clone(),
                        id,
                        path,
                        max_dimension,
                    );
                }
                Dispatch::CalculateFolderSize { id, path, cancel } => {
                    spawn_folder_size(
                        writer.clone(),
                        scheduler.clone(),
                        cache.clone(),
                        id,
                        path,
                        cancel,
                    );
                }
                Dispatch::CountFolderItems { id, path, cancel } => {
                    spawn_folder_item_count(
                        writer.clone(),
                        scheduler.clone(),
                        cache.clone(),
                        id,
                        path,
                        cancel,
                    );
                }
                Dispatch::GetFolderMetrics { id, path, cancel } => {
                    spawn_folder_metrics(
                        writer.clone(),
                        scheduler.clone(),
                        cache.clone(),
                        id,
                        path,
                        cancel,
                    );
                }
                Dispatch::GetEntryFacts {
                    id,
                    request_id,
                    paths,
                    kinds,
                    cancel,
                } => {
                    fact_jobs::spawn_entry_facts(
                        writer.clone(),
                        scheduler.clone(),
                        cache.clone(),
                        id,
                        request_id,
                        paths,
                        kinds,
                        cancel,
                    );
                }
                Dispatch::PutEntryFacts { id, facts } => {
                    fact_jobs::spawn_put_entry_facts(writer.clone(), scheduler.clone(), id, facts);
                }
                Dispatch::Shutdown(response) => {
                    #[cfg(all(windows, feature = "engine"))]
                    if engine && state.handshake_done {
                        match tokio::task::spawn_blocking(crate::local_copy::handoff::seal_exit)
                            .await
                            .map_err(|e| e.to_string())?
                        {
                            Ok(()) => {
                                let _ = tokio::time::timeout(
                                    std::time::Duration::from_secs(2),
                                    write_json(&writer, &response),
                                )
                                .await;
                                crate::engine::stop();
                                return Ok(());
                            }
                            Err(message) => {
                                write_json(
                                    &writer,
                                    &JsonRpcResponse::application_error(response.id, message),
                                )
                                .await?;
                                continue;
                            }
                        }
                    }
                    crate::watcher::unwatch_directory(&mut watcher_state);
                    write_response(&writer, &response, deadline).await?;
                    state.shutdown = true;
                    return Ok(());
                }
            }

            let total_ms = dispatch_start.elapsed().as_secs_f64() * 1000.0;
            if total_ms > 1.0 {
                log::debug!(
                    "ipc.timing method={} dispatch_ms={:.2} total_ms={:.2}",
                    method,
                    dispatch_ms,
                    total_ms
                );
            }
        }
    }
    .await;
    // Detached blocking jobs must not outlive the client that owns them.
    writer.close();
    state.folder_jobs.cancel_all();
    for flag in state.entry_facts_cancel.values() {
        flag.store(true, std::sync::atomic::Ordering::Relaxed);
    }
    state.entry_facts_cancel.clear();
    // The client is gone, which is not the user's cancel: a transfer keeps
    // the large files it was copying, to be continued at the next start.
    operations.stop_all().await;
    searches.cancel_all().await;
    duplicate_scans.cancel_all().await;
    cleanup_scans.cancel_all().await;
    crate::watcher::unwatch_directory(&mut watcher_state);
    views.clear();
    result
}

#[cfg(test)]
mod tests;
