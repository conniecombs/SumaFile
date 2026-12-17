//! The session's listing view requests: open, page, refresh and close, and
//! the watcher's file changes applied to the open views.

use super::io::{
    binary_response_id, queue_payload, write_binary_response, write_json, OutboundSink,
};
use super::jobs::EventSink;
use crate::dispatch::OpenListingViewParams;
use crate::listing_views::{ListingViews, OpenTicket, RefreshPoint, Refreshed};
use crate::scheduler::BlockingScheduler;
use crate::session_cache::{ListingFreshness, SessionCache};
use serde_json::Value;
use simplefile_core::listing_view::ListingView;
use simplefile_core::models::{
    DirectoryListing, DirectoryListingChunk, ListingViewDelta, ListingViewPage,
};
use simplefile_ipc::rpc::{JsonRpcNotification, JsonRpcResponse};
use simplefile_ipc::LIST_DIRECTORY_CHUNK;
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

/// While a folder is still being enumerated, this many of its first chunks
/// go to the host as a preview. The rest of the folder is never streamed:
/// the host reads it in pages, in view order.
const PREVIEW_CHUNKS: u32 = 2;

/// Everything a listing view request needs from the session.
#[derive(Clone)]
pub(super) struct ListingContext {
    pub(super) writer: OutboundSink,
    pub(super) scheduler: BlockingScheduler,
    pub(super) binary_hot_frames: Arc<AtomicBool>,
    pub(super) cache: SessionCache,
    pub(super) views: ListingViews,
    pub(super) events: EventSink,
}

/// A folder as enumerated for a view.
struct Enumerated {
    listing: DirectoryListing,
    /// False for the Recycle Bin and archive folders.
    paths_follow_names: bool,
}

impl Enumerated {
    fn is_cacheable(&self) -> bool {
        self.paths_follow_names && !self.listing.is_network
    }
}

/// Enumerates `path` with every entry's full metadata.
fn enumerate(
    path: String,
    pulse: &crate::directory_readers::Pulse,
    opening: Option<(&ListingViews, &str, OpenTicket)>,
    on_chunk: impl FnMut(DirectoryListingChunk) -> Result<(), String>,
) -> Result<Enumerated, String> {
    let check_current = || {
        pulse.progress()?;
        if let Some((views, id, ticket)) = opening {
            require_current(views, id, ticket)?;
        }
        Ok(())
    };
    if let Some((views, id, ticket)) = opening {
        require_current(views, id, ticket)?;
    }
    let paths_follow_names = !(simplefile_core::recycle_bin::is_recycle_bin_path(&path)
        || simplefile_core::archive::is_archive_path(&path)
        || simplefile_core::archive::unavailable_archive_note(&path).is_some());
    let listing = if paths_follow_names {
        let previews = if opening.is_some() { PREVIEW_CHUNKS } else { 0 };
        simplefile_core::dir_list::collect_for_view(&path, previews, check_current, on_chunk)?
    } else {
        // Virtual views carry full paths and have their own enumeration rules.
        simplefile_core::dir_list::list_directory_collect(path)?
    };
    Ok(Enumerated {
        listing,
        paths_follow_names,
    })
}

fn require_current(views: &ListingViews, id: &str, ticket: OpenTicket) -> Result<(), String> {
    if !views.is_current_open(id, ticket) {
        return Err(format!(
            "Listing view was opened again before this open finished: {id}"
        ));
    }
    Ok(())
}

pub(super) fn spawn_open_listing_view(
    context: ListingContext,
    id: Option<Value>,
    params: OpenListingViewParams,
) {
    // A navigation's place among the opens of its view is taken here, on the
    // session loop and so in the order the requests arrived. Taken inside
    // the task, two opens read back to back could swap, and the earlier
    // navigation would win. Another order or filter of the shown folder is
    // no navigation and takes none.
    let ticket =
        (!params.reuse.unwrap_or(false)).then(|| context.views.begin_open(&params.view_id));
    tokio::spawn(async move {
        let response_id = id.clone();
        if let Err(message) = open_listing_view(&context, id, params, ticket).await {
            let _ = write_json(
                &context.writer,
                &JsonRpcResponse::application_error(response_id, message),
            )
            .await;
        }
    });
}

async fn open_listing_view(
    context: &ListingContext,
    id: Option<Value>,
    params: OpenListingViewParams,
    ticket: Option<OpenTicket>,
) -> Result<(), String> {
    let options = params.options().normalized();
    let page_rows = params.page_size.unwrap_or(0);
    let reload = params.reload.unwrap_or(false);

    // The pane only wants another order or filter of the folder it shows.
    // That is not a navigation: it enumerates nothing and leaves an open
    // that is under way alone, and it fails if the view has moved on.
    let Some(ticket) = ticket else {
        let page = context
            .views
            .reconfigure(&params.view_id, &params.path, options, page_rows)
            .ok_or_else(|| {
                format!(
                    "Listing view does not show {}: {}",
                    params.path, params.view_id
                )
            })?;
        return write_page(context, id, &page).await;
    };

    require_current(&context.views, &params.view_id, ticket)?;
    // A navigation. Every earlier open of this view that is still under way
    // was superseded when the ticket was taken, whether this one enumerates
    // or the view already shows the folder (the pane went back before a
    // slower folder finished).
    if !reload {
        if let Some(page) = context.views.reuse_rows(
            &params.view_id,
            &params.path,
            options.clone(),
            page_rows,
            true,
        ) {
            context.views.finish_open(&params.view_id, ticket);
            write_page(context, id, &page).await?;
            // Switching between two tabs at the same location can briefly
            // detach its watcher. Reconcile that gap after the first paint,
            // just as for a return from the session cache.
            spawn_revalidate(context.clone(), params.view_id, page.path);
            return Ok(());
        }
    }

    // A cache miss must not touch the provider. A hit checks its stamp off the
    // session worker, using the same bounded drive lane as enumeration. Reuse
    // collation keys and row order when going back to a large folder.
    if !reload
        && (context.cache.has_ordered_view(&params.path)
            || context.cache.has_directory_listing(&params.path))
    {
        let cache = context.cache.clone();
        let wanted = options.clone();
        let cached = context
            .scheduler
            .directories
            .read(params.path.clone(), move |path, _| {
                if let Some(mut view) = cache.take_view(&path) {
                    view.set_options(wanted);
                    Some((view, ListingFreshness::Unverified))
                } else {
                    cache
                        .lookup_directory_listing(&path)
                        .map(|(listing, freshness)| {
                            (ListingView::new("", listing, true, wanted), freshness)
                        })
                }
            })
            .await?;
        require_current(&context.views, &params.view_id, ticket)?;
        if let Some((view, freshness)) = cached {
            let page = install(context, &params.view_id, ticket, view, page_rows)?;
            write_page(context, id, &page).await?;
            if freshness == ListingFreshness::Unverified {
                spawn_revalidate(context.clone(), params.view_id, page.path);
            }
            return Ok(());
        }
    }

    let binary_request_id = binary_response_id(&context.binary_hot_frames, &id);
    let (tx, mut rx) = tokio::sync::mpsc::channel::<DirectoryListingChunk>(PREVIEW_CHUNKS as usize);
    let scheduler = context.scheduler.clone();
    let path = params.path.clone();
    let preview_options = options.clone();
    let views = context.views.clone();
    let view_id = params.view_id.clone();
    let join = scheduler.directories.read(path, move |path, pulse| {
        let show = preview_options.matcher();
        enumerate(
            path,
            pulse,
            Some((&views, &view_id, ticket)),
            |mut chunk| {
                chunk.entries.retain(&show);
                // A full channel or a closed one only costs the preview.
                let _ = tx.try_send(chunk);
                Ok(())
            },
        )
    });
    tokio::pin!(join);

    // The worker can still own the preview sender when its idle budget
    // expires. Waiting for the channel to close would defeat the deadline.
    let outcome = loop {
        tokio::select! {
            biased;
            next = rx.recv() => {
                let Some(chunk) = next else { break join.await };
                require_current(&context.views, &params.view_id, ticket)?;
                write_preview_chunk(context, binary_request_id, &id, &chunk).await?;
            }
            outcome = &mut join => break outcome,
        }
    };
    let enumerated = outcome??;
    require_current(&context.views, &params.view_id, ticket)?;
    // Transfer ownership to the view. It returns its entries to the cache
    // on close or navigation, without a second copy of an active folder.
    if reload && enumerated.is_cacheable() {
        context
            .cache
            .forget_directory_listing(&enumerated.listing.path);
    }
    // Sorting and making keys for a large directory is CPU work. Do not hold up
    // the session loop, and check the ticket again after it completes.
    let view = tokio::task::spawn_blocking(move || {
        ListingView::new(
            "",
            enumerated.listing,
            enumerated.paths_follow_names,
            options,
        )
    })
    .await
    .map_err(|error| format!("listing preparation failed: {error}"))?;
    let page = install(context, &params.view_id, ticket, view, page_rows)?;
    write_page(context, id, &page).await
}

fn install(
    context: &ListingContext,
    view_id: &str,
    ticket: OpenTicket,
    view: ListingView,
    page_rows: u32,
) -> Result<ListingViewPage, String> {
    let (page, left_behind) = context
        .views
        .install_view(view_id, ticket, view, page_rows)
        .ok_or_else(|| {
            format!("Listing view was opened again before this open finished: {view_id}")
        })?;
    if let Some(left_behind) = left_behind {
        keep_for_return(context, left_behind);
    }
    Ok(page)
}

/// The new pane must not wait for any final metadata call on a drive it left.
/// A parked view has one owner, with bounded retention and no deep copy.
fn keep_for_return(context: &ListingContext, view: ListingView) {
    let cache = context.cache.clone();
    let scheduler = context.scheduler.clone();
    tokio::spawn(async move {
        let _ = scheduler
            .directories
            .read(view.path().to_owned(), move |_, pulse| {
                if pulse.progress().is_ok() {
                    cache.remember_view(view);
                }
            })
            .await;
    });
}

async fn write_preview_chunk(
    context: &ListingContext,
    binary_request_id: Option<i32>,
    id: &Option<Value>,
    chunk: &DirectoryListingChunk,
) -> Result<(), String> {
    if let Some(request_id) = binary_request_id {
        let payload = crate::binary::encode_directory_listing_chunk(request_id, chunk)?;
        return queue_payload(&context.writer, payload).await;
    }

    let mut params = serde_json::to_value(chunk)
        .map_err(|error| format!("failed to serialize listing chunk: {error}"))?;
    if let (Some(object), Some(request_id)) = (params.as_object_mut(), id) {
        object.insert("requestId".to_string(), request_id.clone());
    }
    write_json(
        &context.writer,
        &JsonRpcNotification::new(LIST_DIRECTORY_CHUNK, params),
    )
    .await
}

async fn write_page(
    context: &ListingContext,
    id: Option<Value>,
    page: &ListingViewPage,
) -> Result<(), String> {
    if let Some(request_id) = binary_response_id(&context.binary_hot_frames, &id) {
        let payload = crate::binary::encode_listing_view_page(request_id, page)?;
        return write_binary_response(&context.writer, id, payload).await;
    }
    let result = serde_json::to_value(page)
        .map_err(|error| format!("failed to serialize listing view page: {error}"))?;
    write_json(&context.writer, &JsonRpcResponse::result(id, result)).await
}

/// `get_listing_view_range`: a window of rows, read under the registry lock.
pub(super) async fn reply_listing_view_range(
    context: &ListingContext,
    id: Option<Value>,
    view_id: &str,
    offset: u32,
    count: u32,
) -> Result<(), String> {
    reply_page(context, id, context.views.range(view_id, offset, count)).await
}

pub(super) fn listing_positions(
    context: ListingContext,
    id: Option<Value>,
    view_id: String,
    names: Vec<String>,
) {
    tokio::spawn(async move {
        let views = context.views.clone();
        let found = tokio::task::spawn_blocking(move || views.positions(&view_id, &names))
            .await
            .unwrap_or_else(|error| Err(error.to_string()));
        let response = match found {
            Ok(positions) => JsonRpcResponse::result(id, serde_json::json!(positions)),
            Err(error) => JsonRpcResponse::application_error(id, error),
        };
        let _ = write_json(&context.writer, &response).await;
    });
}

// A prefix may need to scan the view. Keep receiving requests while the CPU worker runs.
pub(super) fn locate_listing_entry(
    context: ListingContext,
    id: Option<Value>,
    view_id: String,
    name: String,
    prefix: bool,
) {
    tokio::spawn(async move {
        let views = context.views.clone();
        let page = tokio::task::spawn_blocking(move || views.locate(&view_id, &name, prefix))
            .await
            .unwrap_or_else(|err| Err(format!("Could not search the listing: {err}")));
        let _ = reply_page(&context, id, page).await;
    });
}

async fn reply_page(
    context: &ListingContext,
    id: Option<Value>,
    page: Result<ListingViewPage, String>,
) -> Result<(), String> {
    match page {
        Ok(page) => write_page(context, id, &page).await,
        Err(message) => {
            write_json(
                &context.writer,
                &JsonRpcResponse::application_error(id, message),
            )
            .await
        }
    }
}

/// `close_listing_view`: forget the view, keep its entries for a return.
pub(super) fn close_listing_view(context: &ListingContext, view_id: &str) {
    if let Some(view) = context.views.detach(view_id) {
        keep_for_return(context, view);
    }
}

/// `refresh_listing_view`: enumerate the view's folder again and reply with
/// what changed.
pub(super) fn spawn_refresh_listing_view(
    context: ListingContext,
    id: Option<Value>,
    view_id: String,
) {
    tokio::spawn(async move {
        let response = match refresh_view(&context, &view_id).await {
            Ok(delta) => match serde_json::to_value(&delta) {
                Ok(value) => JsonRpcResponse::result(id, value),
                Err(error) => JsonRpcResponse::application_error(
                    id,
                    format!("failed to serialize listing view delta: {error}"),
                ),
            },
            Err(message) => JsonRpcResponse::application_error(id, message),
        };
        let _ = write_json(&context.writer, &response).await;
    });
}

/// How often a folder is read again for one refresh when the watcher keeps
/// changing its view meanwhile. The watcher's own changes keep such a view
/// current, so giving up after this leaves it no worse than before.
const REFRESH_READS: usize = 3;

async fn refresh_view(context: &ListingContext, view_id: &str) -> Result<ListingViewDelta, String> {
    for _ in 0..REFRESH_READS {
        let read = context
            .views
            .refresh_point(view_id)
            .ok_or_else(|| format!("Listing view is not open: {view_id}"))?;
        match read_refresh(
            &context.views,
            &context.cache,
            &context.scheduler,
            view_id,
            &read,
        )
        .await
        {
            Refreshed::Applied(delta) => return Ok(delta),
            Refreshed::Changed => continue,
            Refreshed::Gone => {
                return Err(format!(
                    "Listing view no longer shows {}: {view_id}",
                    read.path
                ))
            }
        }
    }
    Err(format!(
        "The folder kept changing while it was read; refresh again: {view_id}"
    ))
}

/// The active view owns the fresh rows until it is detached. Do not duplicate
/// an entire revalidation or issue metadata I/O on the session loop.
fn apply_enumeration(
    views: &ListingViews,
    cache: &SessionCache,
    view_id: &str,
    read: &RefreshPoint,
    enumerated: Enumerated,
) -> Refreshed {
    let cacheable = enumerated.is_cacheable();
    let outcome = views.refresh(view_id, read, enumerated.listing.entries);
    if cacheable && matches!(outcome, Refreshed::Applied(_)) {
        cache.forget_directory_listing(&read.path);
    }
    outcome
}

/// Keep a complete snapshot visible during provider outages, for both F5
/// and background checks. Never warm another pane's cache with failed reads.
async fn read_refresh(
    views: &ListingViews,
    cache: &SessionCache,
    scheduler: &BlockingScheduler,
    view_id: &str,
    read: &RefreshPoint,
) -> Refreshed {
    let result = scheduler
        .directories
        .read(read.path.clone(), |path, pulse| {
            enumerate(path, pulse, None, |_| Ok(()))
        })
        .await
        .and_then(|value| value);
    match result {
        Ok(rows) => apply_enumeration(views, cache, view_id, read, rows),
        Err(message) => {
            cache.forget_directory_listing(&read.path);
            views.refresh_failed(view_id, read, message)
        }
    }
}

async fn refresh_in_background(
    views: &ListingViews,
    cache: &SessionCache,
    scheduler: &BlockingScheduler,
    view_id: &str,
) -> Option<ListingViewDelta> {
    for _ in 0..REFRESH_READS {
        let read = views.refresh_point(view_id)?;
        match read_refresh(views, cache, scheduler, view_id, &read).await {
            Refreshed::Applied(delta) => return Some(delta),
            Refreshed::Changed => continue,
            Refreshed::Gone => return None,
        }
    }
    None
}

/// Enumerates a folder shown from an unverified cached listing and sends the
/// view what differs. Background work: it never delays the page already sent.
fn spawn_revalidate(context: ListingContext, view_id: String, folder: String) {
    tokio::spawn(async move {
        // The view may have navigated before this ran.
        if context.views.path_of(&view_id).as_deref() != Some(folder.as_str()) {
            return;
        }
        let delta =
            refresh_in_background(&context.views, &context.cache, &context.scheduler, &view_id)
                .await;
        if let Some(delta) = delta {
            if delta.revision != delta.base_revision {
                context.events.emit_listing_view_delta_async(&delta).await;
            }
        }
    });
}

/// A watched path changed: update the views of its folder and tell the host
/// which rows moved. Runs on the watcher's own thread; full-folder storm
/// refreshes dispatch onto `scheduler` so the watcher thread never blocks.
///
/// The entry is read from the disk only when the change does not say what
/// it is now: the watcher's extended change records carry it.
pub(super) fn apply_watch_change(
    views: &ListingViews,
    cache: &SessionCache,
    events: &EventSink,
    runtime: &tokio::runtime::Handle,
    scheduler: &crate::scheduler::BlockingScheduler,
    change: &crate::watcher::WatchChange,
) {
    use crate::watcher::EntryNow;
    let lookup = |changed: &str| match &change.now {
        EntryNow::Is(entry) => Some(entry.as_ref().clone()),
        EntryNow::Gone => None,
        EntryNow::Unknown => simplefile_core::file_ops::get_entry_info_simple(changed).ok(),
    };
    let path = change.event.path.as_str();
    let mut changes = match &change.renamed_from {
        Some(from) => views.apply_path_rename(from, path, lookup),
        None => views.apply_path_change(path, lookup),
    };
    if change.event.kind == simplefile_core::models::FileChangeEvent::GONE {
        // The folder is no longer there to be read again; its views keep
        // their rows until the host leaves it, and are not opened from
        // those rows again.
        changes.refresh.clear();
        views.mark_folder_gone(path);
    }
    for delta in &changes.deltas {
        events.emit_listing_view_delta(delta);
    }

    // A storm of changes is reported as a change of the folder itself.
    for view_id in changes.refresh {
        let views = views.clone();
        let cache = cache.clone();
        let events = events.clone();
        let scheduler = scheduler.clone();
        runtime.spawn(async move {
            let delta = refresh_in_background(&views, &cache, &scheduler, &view_id).await;
            if let Some(delta) = delta {
                if delta.revision != delta.base_revision {
                    events.emit_listing_view_delta_async(&delta).await;
                }
            }
        });
    }
}
