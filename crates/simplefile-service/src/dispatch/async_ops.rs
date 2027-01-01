use super::folder_jobs::Metrics;
use super::params::{
    parse_nullable_params, parse_params, CancelEntryFactsParams, CancelFolderParams,
    CompareSelectionParams, DiskCleanupParams, DuplicateCheckParams, DuplicateHardLinkParams,
    DuplicateVerifyParams, EntryFactsParams, ImagePreviewParams, ListDirectoryParams,
    ListingViewIdParams, ListingViewRangeParams, OpenListingViewParams, OperationIdParams,
    OptionalOperationIdParams, PathParams, ProgressCopyMoveParams, PutEntryFactsParams,
    SearchFilesParams, SearchIdParams, ThumbnailBatchParams, ThumbnailParams,
};
use super::{Dispatch, DuplicateAction, SessionState};
use serde_json::Value;
use simplefile_ipc::rpc::{JsonRpcRequest, JsonRpcResponse};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

pub(super) fn install_update(request: &JsonRpcRequest) -> Dispatch {
    match parse_params(request) {
        Ok(offer) => Dispatch::InstallUpdate {
            id: request.id.clone(),
            offer,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn list_directory(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ListDirectoryParams>(request) {
        Ok(params) => {
            let (path, options) = params.into_options();
            Dispatch::ListDirectory {
                id: request.id.clone(),
                path,
                options,
            }
        }
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn open_listing_view(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<OpenListingViewParams>(request) {
        Ok(params) => Dispatch::OpenListingView {
            id: request.id.clone(),
            params,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn get_listing_positions(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<super::params::ListingPositionsParams>(request) {
        Ok(params) => Dispatch::GetListingPositions {
            id: request.id.clone(),
            view_id: params.view_id,
            names: params.names,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn get_listing_view_range(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ListingViewRangeParams>(request) {
        Ok(params) => match params.seek_name {
            Some(name) => Dispatch::LocateListingEntry {
                id: request.id.clone(),
                view_id: params.view_id,
                name,
                prefix: params.prefix,
            },
            None => Dispatch::GetListingViewRange {
                id: request.id.clone(),
                view_id: params.view_id,
                offset: params.offset,
                count: params.count,
            },
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn refresh_listing_view(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ListingViewIdParams>(request) {
        Ok(params) => Dispatch::RefreshListingView {
            id: request.id.clone(),
            view_id: params.view_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn close_listing_view(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ListingViewIdParams>(request) {
        Ok(params) => Dispatch::CloseListingView {
            id: request.id.clone(),
            view_id: params.view_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn generate_thumbnail(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ThumbnailParams>(request) {
        Ok(p) => Dispatch::GenerateThumbnail {
            id: request.id.clone(),
            path: p.path,
            size: p.size,
            position_percent: p.position_percent,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn render_image_preview(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ImagePreviewParams>(request) {
        Ok(p) => Dispatch::RenderImagePreview {
            id: request.id.clone(),
            path: p.path,
            max_dimension: p.max_dimension,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn generate_thumbnails(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ThumbnailBatchParams>(request) {
        Ok(p) => Dispatch::GenerateThumbnails {
            id: request.id.clone(),
            paths: p.paths,
            size: p.size,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

// Deprecated: use get_folder_metrics for a combined single-traversal query.
pub(super) fn calculate_folder_size(
    state: &mut SessionState,
    request: &JsonRpcRequest,
) -> Dispatch {
    match parse_params::<PathParams>(request) {
        Ok(p) => {
            let cancel = state.folder_jobs.start(&p.path, Metrics::SIZE);
            Dispatch::CalculateFolderSize {
                id: request.id.clone(),
                path: p.path,
                cancel,
            }
        }
        Err(r) => Dispatch::Reply(r),
    }
}

// Deprecated: use get_folder_metrics for a combined single-traversal query.
pub(super) fn count_folder_items(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<PathParams>(request) {
        Ok(p) => {
            let cancel = state.folder_jobs.start(&p.path, Metrics::COUNT);
            Dispatch::CountFolderItems {
                id: request.id.clone(),
                path: p.path,
                cancel,
            }
        }
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn get_folder_metrics(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<PathParams>(request) {
        Ok(p) => {
            // One traversal works out both, so a cancel of either kind stops it.
            let cancel = state.folder_jobs.start(&p.path, Metrics::BOTH);
            Dispatch::GetFolderMetrics {
                id: request.id.clone(),
                path: p.path,
                cancel,
            }
        }
        Err(r) => Dispatch::Reply(r),
    }
}

/// Cancels the running requests for `metrics`: those of the folder named in
/// the parameters, or all of them when no folder is named.
fn cancel_folder_jobs(
    state: &mut SessionState,
    request: &JsonRpcRequest,
    metrics: Metrics,
) -> Dispatch {
    match parse_nullable_params::<CancelFolderParams>(request) {
        Ok(p) => {
            state.folder_jobs.cancel(metrics, p.path.as_deref());
            Dispatch::Reply(JsonRpcResponse::result(request.id.clone(), Value::Null))
        }
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn cancel_folder_size(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    cancel_folder_jobs(state, request, Metrics::SIZE)
}

pub(super) fn cancel_folder_item_count(
    state: &mut SessionState,
    request: &JsonRpcRequest,
) -> Dispatch {
    cancel_folder_jobs(state, request, Metrics::COUNT)
}

pub(super) fn cancel_count_items(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    cancel_folder_jobs(state, request, Metrics::COUNT)
}

pub(super) fn cancel_folder_metrics(
    state: &mut SessionState,
    request: &JsonRpcRequest,
) -> Dispatch {
    cancel_folder_jobs(state, request, Metrics::BOTH)
}

/// At most this many request ids keep a cancel flag. The app asks under a
/// new id each time (a view, then a sequence number).
const MAX_ENTRY_FACT_REQUESTS: usize = 64;

pub(super) fn get_entry_facts(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<EntryFactsParams>(request) {
        Ok(p) => {
            if state.entry_facts_cancel.len() >= MAX_ENTRY_FACT_REQUESTS {
                // A request whose job has ended holds the only reference to
                // its flag: it has nothing left to stop.
                state
                    .entry_facts_cancel
                    .retain(|_, flag| Arc::strong_count(flag) > 1);
            }
            if state.entry_facts_cancel.len() >= MAX_ENTRY_FACT_REQUESTS {
                // Still full of running walks: they stop, rather than run on
                // with nothing left that could stop them.
                for (_, flag) in state.entry_facts_cancel.drain() {
                    flag.store(true, Ordering::Relaxed);
                }
            }
            let cancel = Arc::new(AtomicBool::new(false));
            // The same id again means the app moved on: the earlier request stops.
            if let Some(previous) = state
                .entry_facts_cancel
                .insert(p.request_id.clone(), cancel.clone())
            {
                previous.store(true, Ordering::Relaxed);
            }
            Dispatch::GetEntryFacts {
                id: request.id.clone(),
                request_id: p.request_id,
                paths: p.paths,
                kinds: p.kinds,
                cancel,
            }
        }
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn cancel_entry_facts(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<CancelEntryFactsParams>(request) {
        Ok(p) => {
            if let Some(flag) = state.entry_facts_cancel.remove(&p.request_id) {
                flag.store(true, Ordering::Relaxed);
            }
            Dispatch::Reply(JsonRpcResponse::result(request.id.clone(), Value::Null))
        }
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn put_entry_facts(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<PutEntryFactsParams>(request) {
        Ok(p) => Dispatch::PutEntryFacts {
            id: request.id.clone(),
            facts: p.facts,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn copy_with_progress(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ProgressCopyMoveParams>(request) {
        Ok(params) => Dispatch::CopyWithProgress {
            id: request.id.clone(),
            params,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn compare_with_progress(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<CompareSelectionParams>(request) {
        Ok(params) => Dispatch::CompareWithProgress {
            id: request.id.clone(),
            params,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn move_with_progress(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<ProgressCopyMoveParams>(request) {
        Ok(params) => Dispatch::MoveWithProgress {
            id: request.id.clone(),
            params,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn cancel_operation(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<OperationIdParams>(request) {
        Ok(p) => Dispatch::CancelOperation {
            id: request.id.clone(),
            operation_id: p.operation_id,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn search_files(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<SearchFilesParams>(request) {
        Ok(p) => Dispatch::SearchFiles {
            stream_order: p.stream_order
                && p.options
                    .search_id
                    .as_ref()
                    .is_some_and(|id| !id.is_empty())
                && p.options.max_results.unwrap_or(1000) <= 250_000,
            id: request.id.clone(),
            options: p.options,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn cancel_search(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<SearchIdParams>(request) {
        Ok(p) => Dispatch::CancelSearch {
            id: request.id.clone(),
            search_id: p.search_id,
        },
        Err(r) => Dispatch::Reply(r),
    }
}

pub(super) fn watch_directory(request: &JsonRpcRequest) -> Dispatch {
    match super::params::parse_watch_directory_params(request) {
        Ok(paths) => Dispatch::WatchDirectory {
            id: request.id.clone(),
            paths,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn unwatch_directory(request: &JsonRpcRequest) -> Dispatch {
    Dispatch::UnwatchDirectory {
        id: request.id.clone(),
    }
}

pub(super) fn duplicate_check(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<DuplicateCheckParams>(request) {
        Ok(params) => Dispatch::DuplicateCheck {
            id: request.id.clone(),
            options: simplefile_core::duplicates::DuplicateScanOptions {
                roots: params
                    .directories
                    .filter(|directories| !directories.is_empty())
                    .unwrap_or_else(|| vec![params.directory]),
                min_size: params.min_size,
                max_size: params.max_size,
                quick_check_bytes: params.partial_hash_bytes,
                max_depth: params.max_depth,
                exclude_patterns: params.exclude_patterns.unwrap_or_default(),
                include_extensions: params.include_extensions.unwrap_or_default(),
                exclude_extensions: params.exclude_extensions.unwrap_or_default(),
                skip_hidden: params.skip_hidden.unwrap_or(false),
                follow_links: params.follow_links.unwrap_or(false),
                match_by: params.match_by.unwrap_or_default(),
                across_roots_only: params.across_folders_only.unwrap_or(false),
                network_mode: params.network_mode,
                reads_at_once: None,
                cache_file: None,
            },
            use_cache: params.use_cache.unwrap_or(true),
            operation_id: params.operation_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn cancel_duplicate_check(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<OptionalOperationIdParams>(request) {
        Ok(params) => Dispatch::CancelDuplicateCheck {
            id: request.id.clone(),
            operation_id: params.operation_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn duplicate_verify(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<DuplicateVerifyParams>(request) {
        Ok(params) => Dispatch::DuplicateAction {
            id: request.id.clone(),
            operation_id: params.operation_id,
            action: DuplicateAction::Verify(params.groups),
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn duplicate_remove(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<super::params::DuplicateRemoveParams>(request) {
        Ok(params) => Dispatch::DuplicateAction {
            id: request.id.clone(),
            operation_id: params.operation_id,
            action: DuplicateAction::Remove {
                groups: params.groups,
                permanent: params.permanent,
            },
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn duplicate_hard_link(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<DuplicateHardLinkParams>(request) {
        Ok(params) => Dispatch::DuplicateAction {
            id: request.id.clone(),
            operation_id: params.operation_id,
            action: DuplicateAction::HardLink(params.group),
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn disk_cleanup(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<DiskCleanupParams>(request) {
        Ok(params) => Dispatch::DiskCleanup {
            id: request.id.clone(),
            directory: params.directory,
            size_threshold: params.size_threshold,
            operation_id: params.operation_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}

pub(super) fn cancel_disk_cleanup(request: &JsonRpcRequest) -> Dispatch {
    match parse_params::<OptionalOperationIdParams>(request) {
        Ok(params) => Dispatch::CancelDiskCleanup {
            id: request.id.clone(),
            operation_id: params.operation_id,
        },
        Err(response) => Dispatch::Reply(response),
    }
}
