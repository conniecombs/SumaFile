mod async_ops;
mod folder_jobs;
mod handlers;
mod params;

use crate::session_cache::SessionCache;
use serde_json::Value;
use simplefile_core::dir_list::ListDirectoryOptions;
use simplefile_core::models::{EntryFact, SearchOptions};
use simplefile_ipc::rpc::{JsonRpcRequest, JsonRpcResponse};
use std::collections::HashMap;
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

const APP_VERSION: &str = simplefile_core::APP_DISPLAY_VERSION;

pub(crate) use handlers::{carry_labels, forget_labels};
pub(crate) use params::{CompareSelectionParams, OpenListingViewParams, ProgressCopyMoveParams};

pub struct SessionState {
    /// Fixed at process launch, never negotiated by the pipe client.
    pub explorer_browser: bool,
    pub handshake_done: bool,
    /// Failed authentication attempts; the session closes after a few.
    pub handshake_failures: u8,
    pub binary_hot_frames: Arc<AtomicBool>,
    pub expected_token: Option<String>,
    pub shutdown: bool,
    /// The folder size and item count requests in flight.
    pub folder_jobs: folder_jobs::FolderJobs,
    /// The cancel flag of each `get_entry_facts` request in flight, by request id.
    pub entry_facts_cancel: HashMap<String, Arc<AtomicBool>>,
    pub cache: SessionCache,
}

impl Default for SessionState {
    fn default() -> Self {
        Self {
            explorer_browser: false,
            handshake_done: false,
            handshake_failures: 0,
            binary_hot_frames: Arc::new(AtomicBool::new(false)),
            expected_token: None,
            shutdown: false,
            folder_jobs: folder_jobs::FolderJobs::default(),
            entry_facts_cancel: HashMap::new(),
            cache: SessionCache::new(),
        }
    }
}

impl std::fmt::Debug for SessionState {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter
            .debug_struct("SessionState")
            .field("handshake_done", &self.handshake_done)
            .field(
                "expected_token",
                &self.expected_token.as_ref().map(|_| "***"),
            )
            .field("shutdown", &self.shutdown)
            .finish_non_exhaustive()
    }
}

/// Which scheduler lane a blocking handler runs on.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum BlockingLane {
    /// Short blocking calls: metadata and previews.
    General,
    /// Whole-file work that can run for minutes: copies and archives. Uses
    /// the transfer lane so it never starves listings.
    Transfer,
    /// Calls that must take effect in the order they were sent, one at a
    /// time: settings, where a read sent after a write has to see it.
    InOrder,
}

/// A handler body that must not run on the session loop. The session spawns
/// it on the `BlockingScheduler` and replies when it finishes, so frame
/// reading (and cancellation) continues while it works.
pub(crate) struct BlockingJob {
    lane: BlockingLane,
    run: Box<dyn FnOnce() -> Result<Value, String> + Send + 'static>,
}

impl BlockingJob {
    pub(crate) fn new(
        lane: BlockingLane,
        run: impl FnOnce() -> Result<Value, String> + Send + 'static,
    ) -> Self {
        Self {
            lane,
            run: Box::new(run),
        }
    }

    pub(crate) fn lane(&self) -> BlockingLane {
        self.lane
    }

    pub(crate) fn run(self) -> Result<Value, String> {
        (self.run)()
    }
}

impl std::fmt::Debug for BlockingJob {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter
            .debug_struct("BlockingJob")
            .field("lane", &self.lane)
            .finish_non_exhaustive()
    }
}

/// A tracked archive extract or create: it reports `operation-progress` and
/// `cancel_operation` stops it.
#[derive(Debug)]
pub(crate) enum ArchiveOperation {
    Extract {
        archive_path: String,
        destination: String,
    },
    Create {
        paths: Vec<String>,
        archive_path: String,
        format: String,
        compression: Option<String>,
    },
}

/// What is done to the groups of a duplicate scan.
#[derive(Debug)]
pub(crate) enum DuplicateAction {
    /// Whether each group's files are still as the scan found them.
    Verify(Vec<simplefile_core::duplicates::act::DuplicateGroupToCheck>),
    Remove {
        groups: Vec<simplefile_core::duplicates::act::DuplicateGroupToCheck>,
        permanent: bool,
    },
    /// Replace the copies a group acts on with hard links to one it keeps.
    HardLink(simplefile_core::duplicates::act::DuplicateGroupToCheck),
}

#[derive(Debug)]
pub(crate) enum Dispatch {
    Reply(JsonRpcResponse),
    #[cfg(all(windows, feature = "durable-transfers"))]
    ReadLocalSnapshot {
        id: Option<Value>,
        lookup: crate::local_copy::Lookup,
    },
    #[cfg(all(windows, feature = "durable-transfers"))]
    WaitLocalCopy {
        id: Option<Value>,
        waiter: crate::local_copy::Waiter,
    },
    /// Reply with the job's result once it has run off the session loop.
    Blocking {
        id: Option<Value>,
        job: BlockingJob,
    },
    ListDirectory {
        id: Option<Value>,
        path: String,
        options: Option<ListDirectoryOptions>,
    },
    /// Open a pane's listing view, or re-sort the one it has.
    OpenListingView {
        id: Option<Value>,
        params: OpenListingViewParams,
    },
    GetListingViewRange {
        id: Option<Value>,
        view_id: String,
        offset: u32,
        count: u32,
    },
    GetListingPositions {
        id: Option<Value>,
        view_id: String,
        names: Vec<String>,
    },
    LocateListingEntry {
        id: Option<Value>,
        view_id: String,
        name: String,
        prefix: bool,
    },
    RefreshListingView {
        id: Option<Value>,
        view_id: String,
    },
    CloseListingView {
        id: Option<Value>,
        view_id: String,
    },
    CopyWithProgress {
        id: Option<Value>,
        params: ProgressCopyMoveParams,
    },
    MoveWithProgress {
        id: Option<Value>,
        params: ProgressCopyMoveParams,
    },
    /// A comparison that copies nothing: tracked, cancelled and paused as a
    /// transfer is.
    CompareWithProgress {
        id: Option<Value>,
        params: CompareSelectionParams,
    },
    CancelOperation {
        id: Option<Value>,
        operation_id: String,
    },
    /// `extract_archive` or `create_archive` with an `operationId`.
    ArchiveOperation {
        id: Option<Value>,
        operation_id: String,
        operation: ArchiveOperation,
    },
    SearchFiles {
        stream_order: bool,
        id: Option<Value>,
        options: SearchOptions,
    },
    CancelSearch {
        id: Option<Value>,
        search_id: String,
    },
    WatchDirectory {
        id: Option<Value>,
        paths: Vec<String>,
    },
    UnwatchDirectory {
        id: Option<Value>,
    },
    DuplicateCheck {
        id: Option<Value>,
        options: simplefile_core::duplicates::DuplicateScanOptions,
        use_cache: bool,
        operation_id: Option<String>,
    },
    CancelDuplicateCheck {
        id: Option<Value>,
        operation_id: Option<String>,
    },
    /// `duplicate_verify`, `duplicate_remove` or `duplicate_hard_link`. Each can read every file
    /// of its groups again, so it runs as the duplicate check does: in the
    /// background, stopped by `cancel_duplicate_check`.
    DuplicateAction {
        id: Option<Value>,
        operation_id: Option<String>,
        action: DuplicateAction,
    },
    DiskCleanup {
        id: Option<Value>,
        directory: String,
        size_threshold: Option<u64>,
        operation_id: Option<String>,
    },
    CancelDiskCleanup {
        id: Option<Value>,
        operation_id: Option<String>,
    },
    InstallUpdate {
        id: Option<Value>,
        offer: simplefile_core::updater::UpdateOffer,
    },
    GenerateThumbnail {
        id: Option<Value>,
        path: String,
        size: Option<u32>,
        position_percent: Option<u8>,
    },
    GenerateThumbnails {
        id: Option<Value>,
        paths: Vec<String>,
        size: Option<u32>,
    },
    RenderImagePreview {
        id: Option<Value>,
        path: String,
        max_dimension: Option<u32>,
    },
    CalculateFolderSize {
        id: Option<Value>,
        path: String,
        cancel: Arc<AtomicBool>,
    },
    CountFolderItems {
        id: Option<Value>,
        path: String,
        cancel: Arc<AtomicBool>,
    },
    GetFolderMetrics {
        id: Option<Value>,
        path: String,
        cancel: Arc<AtomicBool>,
    },
    GetEntryFacts {
        id: Option<Value>,
        request_id: String,
        paths: Vec<String>,
        kinds: Vec<String>,
        cancel: Arc<AtomicBool>,
    },
    PutEntryFacts {
        id: Option<Value>,
        facts: Vec<EntryFact>,
    },
    Shutdown(JsonRpcResponse),
}

/// A duplicate action that takes its time, as one that
/// reads large files again: the next one waits, before it starts, until the
/// test lets it go.
#[cfg(test)]
pub(crate) mod duplicate_action_hold {
    use std::sync::mpsc;
    use std::sync::Mutex;

    static NEXT: Mutex<Option<mpsc::Receiver<()>>> = Mutex::new(None);

    /// The next action waits until the returned sender sends, or is dropped.
    pub(crate) fn hold_next() -> mpsc::Sender<()> {
        let (release, held) = mpsc::channel();
        *NEXT.lock().unwrap_or_else(|poisoned| poisoned.into_inner()) = Some(held);
        release
    }

    pub(crate) fn wait_if_held() {
        let held = NEXT
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .take();
        if let Some(held) = held {
            let _ = held.recv();
        }
    }
}

pub(crate) fn dispatch(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    handlers::dispatch(state, request)
}

#[cfg(test)]
mod tests;
