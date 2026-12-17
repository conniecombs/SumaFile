//! Progress tracking and cancellation for bulk file transfers.

// Only the hardware benchmark collects phase timings. The application evaluates the expression directly.
macro_rules! measured {
    ($phase:ident, $work:expr) => {{
        #[cfg(test)]
        let _clock = crate::progress::bench::phase(crate::progress::bench::Phase::$phase);
        $work
    }};
}

mod adaptive;
#[cfg(test)]
mod bench;
mod checkpoint;
mod cloud;
mod comparing;
#[cfg(test)]
mod control;
#[cfg(test)]
mod copied_again;
#[cfg(test)]
mod crash;
mod drives;
mod execute;
#[cfg(test)]
mod fidelity;
#[cfg(test)]
mod kept;
#[cfg(test)]
mod listed;
#[cfg(all(test, windows))]
mod native_trials;
#[cfg(test)]
mod on_server;
mod parallel;
#[cfg(test)]
mod past_cache;
mod plan;
#[cfg(test)]
mod readout;
mod registry;
mod reporting;
mod route;
#[cfg(test)]
mod rules;
#[cfg(test)]
mod safety;
mod scan;
mod scans;
#[cfg(test)]
mod sides;
mod tuning;
#[cfg(test)]
mod validation;

// Moved to the leaf crate `sumafile-transfer`; re-exported under the old names.
use sumafile_transfer::resources;

pub(crate) use adaptive::duplicate_reads_at_once;
pub use adaptive::{transfer_drives, TransferDrive};
pub(crate) use comparing::compare_with_tuning_blocking;
pub(crate) use parallel::ConflictAction;
#[cfg(test)]
pub(crate) use parallel::TuningUpdate;
pub use registry::OperationRegistry;
#[cfg(test)]
pub(crate) use scans::keep_under as keep_saved_scans_under;
pub use scans::SavedScans;
pub(crate) use scans::{
    forget as forget_saved_scan_request, saved_for_a_copy as saved_scans_for,
    use_earlier_for as go_by_saved_scans,
};
#[cfg(test)]
pub(crate) use tuning::give_policy;
#[cfg(test)]
pub(crate) use tuning::Policy;
pub(crate) use tuning::{load_policy, policy_for_operation};

#[cfg(test)]
pub(crate) use plan::prepare_transfer_inputs;
pub(crate) use plan::unique_destination_path;
pub(crate) use reporting::ProgressContext;

#[cfg(test)]
pub(crate) use execute::{copy_file_attempt, copy_file_with_progress};
#[cfg(test)]
pub(crate) use reporting::CopyContext;

use crate::transfer_reliability::{Failure, FailureKind, CANCELLED_MESSAGE, CONFLICT_PREFIX};
use parallel::{FileTask, RootTask, TaskFailure};
use plan::{
    prepare_transfer_inputs_cached, prime_transfer, TransferEstimate, TransferPlan, VolumeKindCache,
};
use reporting::check_cancelled;
use serde::Serialize;
use simplefile_core::models::ProgressUpdate;
use simplefile_core::path_conflict::{
    collapse_separators, is_already_exists_error, rename_exclusive,
};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex as StdMutex};
use std::time::Instant;

#[derive(Debug, Serialize, Clone)]
pub struct TransferResult {
    /// Identity and version at completion, absent on older services and non-Windows test hosts.
    /// An empty string means that the destination could not be identified and is unsafe to undo.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub revision: Option<String>,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub streams_omitted: bool,
    pub source: String,
    pub destination: String,
    /// Absent for a whole new item. A merge owns only the paths listed here.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub changes: Option<TransferChanges>,
}

impl TransferResult {
    /// The paths this result moved, each before and after, for what is kept by
    /// path (labels). A whole item is one pair that stands for everything
    /// below it; a merge moved only the files it lists.
    pub(crate) fn moved_paths(&self) -> Vec<(String, String)> {
        match &self.changes {
            None => vec![(self.source.clone(), self.destination.clone())],
            Some(changes) => changes
                .files
                .iter()
                .chain(&changes.replaced)
                .map(|relative| {
                    let join = |root: &str| {
                        if relative.is_empty() {
                            return root.to_string();
                        }
                        std::path::Path::new(root)
                            .join(relative)
                            .to_string_lossy()
                            .into_owned()
                    };
                    (join(&self.source), join(&self.destination))
                })
                .collect(),
        }
    }
}

#[derive(Debug, Default, Serialize, Clone)]
pub struct TransferChanges {
    /// Paths relative to the selected source/destination roots.
    pub files: Vec<String>,
    /// One revision per entry of files, in order. Paged with those paths over IPC.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub revisions: Vec<String>,
    pub created_dirs: Vec<String>,
    /// Folder revisions line up with created_dirs, including the empty root name.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub directory_revisions: Vec<String>,
    /// Move only, deepest first. The empty path denotes the selected source root.
    pub removed_source_dirs: Vec<String>,
    /// Set by the IPC writer when these paths were sent before the response.
    #[serde(skip_serializing_if = "is_zero")]
    pub streamed_paths: usize,
    /// Files that were moved but cannot be undone, because they replaced
    /// what was there: relative paths, the empty one for the item itself.
    /// Not sent to the app, which reads `files` for what Undo can take
    /// back; what is kept by path (labels) follows these too.
    #[serde(skip)]
    pub replaced: Vec<String>,
}

fn is_zero(count: &usize) -> bool {
    *count == 0
}

/// One file or directory that was not transferred. `kind` is `conflict` when
/// the destination exists, streams_unsupported when a transfer needs consent, and error
/// otherwise; `destination` is the exact path the item was headed for, so the
/// UI can retry that item alone.
#[derive(Debug, Serialize, Clone)]
pub struct TransferFailure {
    pub source: String,
    pub destination: String,
    pub kind: String,
    pub error: String,
}

impl TransferFailure {
    fn from_task(failure: &TaskFailure) -> Self {
        Self::new(&failure.source, &failure.destination, &failure.failure)
    }

    fn new(source: &Path, destination: &Path, failure: &Failure) -> Self {
        Self {
            source: source.to_string_lossy().into_owned(),
            destination: destination.to_string_lossy().into_owned(),
            kind: failure_kind_label(failure.kind).into(),
            error: boundary_message(failure),
        }
    }

    pub fn is_conflict(&self) -> bool {
        self.kind == "conflict"
    }
}

fn failure_kind_label(kind: FailureKind) -> &'static str {
    match kind {
        FailureKind::UncertainDestination => "uncertain",
        FailureKind::Conflict => "conflict",
        FailureKind::StreamsUnsupported => "streams_unsupported",
        FailureKind::Cancelled => "cancelled",
        _ => "error",
    }
}

/// Messages that leave the engine keep the legacy `CONFLICT:` prefix for conflicts.
fn boundary_message(failure: &Failure) -> String {
    use sumafile_transfer::reliability::UNCERTAIN_DESTINATION_PREFIX;
    if failure.is_uncertain_destination() && !failure.message.contains(UNCERTAIN_DESTINATION_PREFIX)
    {
        return format!("{UNCERTAIN_DESTINATION_PREFIX} {failure}");
    }
    if failure.kind == FailureKind::Conflict && !failure.message.starts_with(CONFLICT_PREFIX) {
        format!("{CONFLICT_PREFIX} {}", failure.message)
    } else {
        failure.message.clone()
    }
}

#[derive(Debug, Serialize, Clone)]
pub struct TransferBatchOutcome {
    pub operation_id: String,
    pub status: String,
    pub committed: Vec<TransferResult>,
    pub skipped: Vec<TransferResult>,
    pub failed: Vec<TransferFailure>,
    pub pending: Vec<String>,
    /// The large files this pass did not finish and left on the drive to be
    /// continued (`sumafile_transfer::resume`).
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub kept_files: Vec<TransferKept>,
}

/// A file that was kept to be continued: `bytes` of it are on the drive.
#[derive(Debug, Serialize, serde::Deserialize, Clone, PartialEq, Eq)]
pub struct TransferKept {
    pub source: String,
    /// The destination locates the folder, the receipt identifies the lease.
    pub destination: String,
    pub bytes: u64,
    #[serde(rename = "recordId")]
    pub record_id: String,
    pub generation: u64,
}

#[derive(Debug, Clone)]
pub struct TransferBatchError {
    pub message: String,
    pub outcome: Box<TransferBatchOutcome>,
}

/// One exact file to transfer again after the user resolved its failure.
#[derive(Debug, Clone)]
pub struct TransferItem {
    pub allow_stream_loss: bool,
    pub source: String,
    pub destination: String,
    pub action: String,
}

pub use sumafile_transfer::ids::generate_transfer_operation_id;

/// Compatibility RPCs share the transfer engine instead of bypassing recovery.
pub(crate) fn transfer_single_compat(
    operation: &'static str,
    source: &str,
    destination: &str,
    action: &str,
) -> Result<String, String> {
    if simplefile_core::archive::should_handle_transfer(source, destination)? {
        return if operation == "move" {
            simplefile_core::archive::move_entry_resolved(
                source.to_string(),
                destination.to_string(),
                action.to_string(),
            )
        } else {
            simplefile_core::archive::copy_entry_resolved(
                source.to_string(),
                destination.to_string(),
                action.to_string(),
            )
        };
    }
    transfer_with_progress_blocking(
        operation,
        vec![source.into()],
        destination.into(),
        generate_transfer_operation_id(),
        action.into(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
    )
    .map(|results| {
        results
            .into_iter()
            .next()
            .map_or_else(|| format!("SKIPPED:{source}"), |r| r.destination)
    })
    .map_err(|error| error.message)
}

pub fn transfer_with_progress_blocking(
    operation_type: &'static str,
    sources: Vec<String>,
    destination: String,
    operation_id: String,
    conflict_action: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
) -> Result<Vec<TransferResult>, TransferBatchError> {
    transfer_with_tuning_blocking(
        operation_type,
        sources,
        destination,
        operation_id,
        conflict_action,
        cancel,
        emit,
        &|_| {},
    )
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn transfer_with_tuning_blocking(
    operation_type: &'static str,
    sources: Vec<String>,
    destination: String,
    operation_id: String,
    conflict_action: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
    emit_tuning: &dyn Fn(parallel::TuningUpdate),
) -> Result<Vec<TransferResult>, TransferBatchError> {
    let policy_id = operation_id.clone();
    transfer_with_policy_blocking(
        operation_type,
        Request::Selection {
            sources,
            conflict_action,
        },
        destination,
        operation_id,
        cancel,
        emit,
        emit_tuning,
        &|| policy_for_operation(&policy_id),
    )
}

/// Targeted retry: transfer exactly these files to exactly these destinations.
#[allow(clippy::too_many_arguments)]
pub(crate) fn transfer_items_with_tuning_blocking(
    operation_type: &'static str,
    items: Vec<TransferItem>,
    destination: String,
    operation_id: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
    emit_tuning: &dyn Fn(parallel::TuningUpdate),
) -> Result<Vec<TransferResult>, TransferBatchError> {
    let policy_id = operation_id.clone();
    transfer_with_policy_blocking(
        operation_type,
        Request::Items(items),
        destination,
        operation_id,
        cancel,
        emit,
        emit_tuning,
        &|| policy_for_operation(&policy_id),
    )
}

pub(crate) fn review_scope(destination: &str) -> Vec<String> {
    let mut endpoints = simplefile_core::transfer_route::resolve(&[destination.to_owned()]);
    destination_scope(destination, endpoints.pop().as_ref())
}

use sumafile_transfer::review::destination_scope;

pub(crate) fn review_transfer_hold(destination: &str, expected: &str) -> Result<String, String> {
    if destination.is_empty() {
        return Err("A destination is required for review".into());
    }
    let root = sumafile_transfer::open_list::directory()
        .ok_or("Transfer review storage is unavailable")?;
    sumafile_transfer::review::Gate::review(&root, &review_scope(destination), expected)
        .map_err(String::from)
}

/// The list of the folders a pass writes into, for as long as the pass runs.
///
/// A list that is still there when SumaFile next starts names the folders
/// of a transfer that did not end, which recovery at start then cleans up
/// (`sumafile_transfer::open_list`). The records of the pass find the list
/// by the task's ID. Kept only where the process named a folder for lists:
/// the file service does when it starts.
struct ListedPass {
    task: String,
}

impl ListedPass {
    fn begin(operation_type: &str, request: &Request, destination: &str, task: &str) -> Self {
        use sumafile_transfer::open_list::{self, Origin, TaskKind};
        let kind = if operation_type == "move" {
            TaskKind::Move
        } else {
            TaskKind::Copy
        };
        let mut origin = match request {
            Request::Selection { sources, .. } => Origin::of_selection(sources),
            Request::Items(items) => Origin::of_items(
                &items
                    .iter()
                    .map(|item| (item.source.clone(), item.destination.clone()))
                    .collect::<Vec<_>>(),
            ),
        };
        origin.review_required = match request {
            Request::Selection {
                conflict_action, ..
            } => conflict_action == "create-only",
            Request::Items(items) => items.iter().any(|item| item.action == "create-only"),
        };
        #[cfg(test)]
        let lists =
            execute::test_faults::lists_for(Path::new(destination)).or_else(open_list::directory);
        #[cfg(not(test))]
        let lists = open_list::directory();
        open_list::start_in(
            lists.as_deref(),
            task,
            kind,
            Path::new(destination),
            &origin,
        );
        Self {
            task: task.to_string(),
        }
    }
}

impl Drop for ListedPass {
    fn drop(&mut self) {
        sumafile_transfer::open_list::finish(&self.task);
    }
}

/// A pass ends before it is done. When that is because SumaFile is closing
/// (the task was stopped), and not because the user gave the transfer up,
/// the pass's list stays as the list of a transfer that was cut short: the
/// next start offers everything that was selected to be continued, as it
/// does after a crash, and not only a large file that was kept.
///
/// For a pass that had begun to transfer. One that was stopped before its
/// first file is in the place of a transfer still waiting in the queue,
/// which no start offers: nothing of it was done.
fn cut_short_when_stopped(task: &sumafile_transfer::task::Task, operation_id: &str) {
    if task.stopped() {
        if let Some(list) = sumafile_transfer::open_list::of(operation_id) {
            list.cut_short();
        }
    }
}

enum Request {
    Selection {
        sources: Vec<String>,
        conflict_action: String,
    },
    Items(Vec<TransferItem>),
}

impl Request {
    /// The same request with every path's separators collapsed; see
    /// [`collapse_separators`].
    fn normalized(self) -> Self {
        match self {
            Self::Selection {
                sources,
                conflict_action,
            } => Self::Selection {
                sources: sources
                    .iter()
                    .map(|source| collapse_separators(source))
                    .collect(),
                conflict_action,
            },
            Self::Items(items) => Self::Items(
                items
                    .into_iter()
                    .map(|item| TransferItem {
                        allow_stream_loss: item.allow_stream_loss,
                        source: collapse_separators(&item.source),
                        destination: collapse_separators(&item.destination),
                        action: item.action,
                    })
                    .collect(),
            ),
        }
    }

    fn requested_sources(&self) -> Vec<String> {
        match self {
            Self::Selection { sources, .. } => sources.clone(),
            Self::Items(items) => items.iter().map(|item| item.source.clone()).collect(),
        }
    }
}

/// What a targeted retry planned, and the items it could not plan.
#[derive(Default)]
struct ItemPlans {
    plans: Vec<TransferPlan>,
    /// Items that fail alone: `(source, destination, failure)`.
    failed: Vec<(PathBuf, PathBuf, Failure)>,
    skipped: Vec<plan::PlanSkip>,
}

/// One item of a targeted retry, planned.
enum ItemPlan {
    Transfer(TransferPlan),
    Skip(plan::PlanSkip),
}

/// Plans for a targeted retry: each item is an exact source → destination pair.
///
/// An item that cannot be planned fails alone, with its source and its
/// destination, and the others are transferred. Only a destination root that
/// cannot be used fails the whole retry.
fn plans_for_items(
    items: &[TransferItem],
    destination: &str,
    volumes: &mut VolumeKindCache,
    cancel: &Arc<AtomicBool>,
) -> Result<ItemPlans, String> {
    check_cancelled(cancel)?;
    let dest_root = simplefile_core::utils::validate_existing_path_no_resolve(destination)?;
    check_cancelled(cancel)?;
    if !dest_root.is_dir() {
        return Err(format!("Destination is not a directory: {destination}"));
    }
    check_cancelled(cancel)?;
    crate::transfer_journal::recover_directory(&dest_root)?;
    check_cancelled(cancel)?;
    let mut planned = ItemPlans::default();
    let mut scanned_dirs = HashSet::new();
    let mut reserved = HashSet::new();
    for item in items {
        let dest_network = Path::new(item.destination.trim())
            .parent()
            .is_some_and(|parent| volumes.is_network(parent));
        match plan_item(
            item,
            dest_network,
            volumes,
            &mut scanned_dirs,
            &reserved,
            cancel,
        ) {
            Err(failure) if failure.is_cancelled() => return Err(CANCELLED_MESSAGE.into()),
            Ok(ItemPlan::Transfer(plan)) => {
                reserved.insert(simplefile_core::path_conflict::path_collision_key(
                    &plan.final_dest,
                ));
                planned.plans.push(plan);
            }
            Ok(ItemPlan::Skip(skip)) => planned.skipped.push(skip),
            Err(failure) => planned.failed.push((
                PathBuf::from(item.source.trim()),
                PathBuf::from(item.destination.trim()),
                failure,
            )),
        }
    }
    Ok(planned)
}

/// Plans one item of a targeted retry. `reserved` holds the destinations of
/// the items planned before it in the same retry.
fn plan_item(
    item: &TransferItem,
    dest_network: bool,
    volumes: &mut VolumeKindCache,
    scanned_dirs: &mut HashSet<PathBuf>,
    reserved: &HashSet<String>,
    cancel: &Arc<AtomicBool>,
) -> Result<ItemPlan, Failure> {
    use simplefile_core::path_conflict::{
        path_collision_key, path_exists_no_follow, paths_refer_to_same_entry,
    };

    let (source_path, meta) = plan::source_details(&item.source, cancel)?;
    let mut final_dest = PathBuf::from(item.destination.trim());
    if final_dest.file_name().is_none() || !final_dest.is_absolute() {
        return Err(Failure::from(format!(
            "Retry destination must be an absolute file path: {}",
            item.destination
        )));
    }
    let file_type = meta.file_type();
    // A failed folder is walked again; what it already copied is
    // recognised file by file, so only the missing part is transferred.
    let is_dir = file_type.is_dir() && !file_type.is_symlink();
    let conflict = ConflictAction::parse(&item.action);
    // A rule is planned as Replace is; each file settles it for itself.
    let planned = conflict.for_folders();
    // Before any name in the folder is looked at: recovery removes what an
    // interrupted transfer left there and puts back what it had moved aside,
    // and both change which names are taken. A folder that is not there yet
    // holds nothing to recover; it is created once the item passed its checks.
    if let Some(parent) = final_dest.parent() {
        if !scanned_dirs.contains(parent) && parent.is_dir() {
            check_cancelled(cancel)?;
            crate::transfer_journal::recover_directory(parent)?;
            // Only once it worked: the next item for this folder tries again.
            scanned_dirs.insert(parent.to_path_buf());
        }
    }
    check_cancelled(cancel)?;
    if planned == ConflictAction::CreateOnly && path_exists_no_follow(&final_dest) {
        return Err(Failure::conflict(
            crate::transfer_staging::conflict_for_existing_destination(&final_dest),
        ));
    }
    if matches!(planned, ConflictAction::Error | ConflictAction::Replace)
        && paths_refer_to_same_entry(&source_path, &final_dest)
    {
        return Err(Failure::from("Cannot copy or move an item onto itself"));
    }
    // Another item of this retry already has this destination. Transferred
    // all the same, the later item would replace what the earlier one had
    // just put there; in a move, that file would be gone from both places.
    let taken = reserved.contains(&path_collision_key(&final_dest));
    if taken {
        match planned {
            ConflictAction::KeepBoth => {}
            ConflictAction::Skip => {
                return Ok(ItemPlan::Skip(plan::PlanSkip {
                    source: source_path,
                    destination: final_dest,
                    byte_size: if file_type.is_file() { meta.len() } else { 0 },
                    file_count: u64::from(!is_dir),
                }));
            }
            _ => {
                return Err(Failure::conflict(format!(
                    "multiple sources would replace the same destination: {}",
                    final_dest.display()
                )));
            }
        }
    }
    // "Keep both" gets its name here, where the names the earlier items
    // took are known. Left to the copy, two items could pick the same one.
    if planned == ConflictAction::KeepBoth && (taken || path_exists_no_follow(&final_dest)) {
        let (Some(parent), Some(name)) = (final_dest.parent(), final_dest.file_name()) else {
            return Err(Failure::from("Cannot get destination directory"));
        };
        final_dest = sumafile_transfer::paths::unique_destination_path_checked(
            parent,
            name,
            reserved,
            || check_cancelled(cancel),
        )?;
    }
    if is_dir {
        check_cancelled(cancel)?;
        plan::ensure_dir_not_inside_itself(&source_path, &final_dest, cancel)?;
    }
    if let Some(parent) = final_dest.parent() {
        check_cancelled(cancel)?;
        if !parent.is_dir() {
            check_cancelled(cancel)?;
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("Failed to create {}: {error}", parent.display()))?;
            scanned_dirs.insert(parent.to_path_buf());
        }
    }
    check_cancelled(cancel)?;
    let is_symlink = file_type.is_symlink();
    Ok(ItemPlan::Transfer(TransferPlan {
        network: dest_network || volumes.is_network(&source_path),
        source_path,
        final_dest,
        conflict,
        file_count: u64::from(!is_dir),
        is_dir,
        is_symlink,
        byte_size: if file_type.is_file() { meta.len() } else { 0 },
    }))
}

enum RenameOutcome {
    Done(PathBuf),
    Uncertain(Failure),
    Conflict(String),
    Fallback,
    /// The rename was refused because the folder is on another volume than
    /// its path shows (a drive mounted in a folder): it is copied.
    OtherVolume,
}

/// What a refused rename of a whole folder on one drive leads to. Only a
/// refusal that crossed volumes means the folder is copied, which needs room;
/// any other (a file in it in use, access denied) leaves each file to its own
/// rename, which needs none.
fn after_folder_rename_error(error: &std::io::Error) -> RenameOutcome {
    if execute::crosses_volumes(error) {
        RenameOutcome::OtherVolume
    } else {
        RenameOutcome::Fallback
    }
}

/// A whole selected directory moves by one rename when its destination is free.
fn rename_directory_move(plan: &TransferPlan, reserved: &mut HashSet<String>) -> RenameOutcome {
    if !plan::same_volume(&plan.source_path, &plan.final_dest)
        || simplefile_core::path_conflict::path_exists_no_follow(&plan.final_dest)
    {
        return RenameOutcome::Fallback;
    }
    let mut target = plan.final_dest.clone();
    for _ in 0..100 {
        match rename_exclusive(&plan.source_path, &target) {
            Ok(()) => return RenameOutcome::Done(target),
            Err(error) => {
                if let Some(failure) = execute::uncertain_move(&plan.source_path, &target, &error) {
                    return RenameOutcome::Uncertain(failure);
                }
                if !is_already_exists_error(&error) {
                    return after_folder_rename_error(&error);
                }
                if plan.conflict != ConflictAction::KeepBoth {
                    // Something appeared meanwhile; merge handles it per child.
                    return RenameOutcome::Fallback;
                }
                let Some(parent) = target.parent() else {
                    return RenameOutcome::Fallback;
                };
                let Some(name) = plan.source_path.file_name() else {
                    return RenameOutcome::Fallback;
                };
                match unique_destination_path(parent, name, reserved) {
                    Ok(next) => {
                        reserved.insert(simplefile_core::path_conflict::path_collision_key(&next));
                        target = next;
                    }
                    Err(error) => return RenameOutcome::Conflict(error),
                }
            }
        }
    }
    RenameOutcome::Fallback
}

/// Whether a move of `source` into `destination` stays on one volume, where
/// it is a rename and needs no room.
pub(crate) fn same_volume_for_move(
    source: &Path,
    destination: &Path,
    policy: &tuning::Policy,
) -> bool {
    !policy.touches_mounted_cloud(source)
        && !policy.is_mounted_cloud(destination)
        && !source.file_name().is_some_and(|name| {
            !policy.mounted_cloud_folders.is_empty()
                && policy.touches_mounted_cloud(&destination.join(name))
        })
        && plan::same_volume_into(source, destination)
}

/// The largest file the destination's file system holds, with its name, when
/// it has a limit a file can meet (the FAT family: 4 GiB less one byte).
fn destination_file_size_limit(destination: &Path) -> Option<(String, u64)> {
    #[cfg(test)]
    plan::VOLUME_PROBES.with(|probes| probes.set(probes.get() + 1));
    #[cfg(test)]
    if let Some(planted) = execute::test_faults::file_size_limit(destination) {
        return Some(planted);
    }
    let file_system = simplefile_core::utils::volume_facts(destination).file_system?;
    let limit = sumafile_transfer::task::max_file_size_on(&file_system)?;
    Some((file_system, limit))
}

/// Repeatedly scanning every other selected root's failures makes a large
/// Skip move quadratic. Sorted paths put a directory before its descendants,
/// which form one contiguous slice. Never match a sibling with a common prefix.
fn failures_under<'a>(sorted: &'a [PathBuf], root: &Path) -> &'a [PathBuf] {
    let start = sorted.partition_point(|path| path.as_path() < root);
    let rest = &sorted[start..];
    &rest[..rest.partition_point(|path| path.starts_with(root))]
}

#[allow(clippy::too_many_arguments)]
fn transfer_with_policy_blocking(
    operation_type: &'static str,
    request: Request,
    destination: String,
    operation_id: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
    emit_tuning: &dyn Fn(parallel::TuningUpdate),
    policy: &dyn Fn() -> tuning::Policy,
) -> Result<Vec<TransferResult>, TransferBatchError> {
    // A doubled separator (`V:\\sync`, from a path the app assembled) survives
    // every create and write but fails the final rename; nothing downstream
    // sees one.
    let request = request.normalized();
    let destination = collapse_separators(&destination);
    let requested_sources = request.requested_sources();
    let total_bytes = Arc::new(AtomicU64::new(0));
    let total_files = Arc::new(AtomicU64::new(0));
    let completed_files = Arc::new(AtomicU64::new(0));
    let transferred = AtomicU64::new(0);
    // Registered under the task's ID for as long as the pass runs.
    let task = sumafile_transfer::task::begin(&operation_id);
    if let Request::Items(items) = &request {
        task.allow_stream_loss(
            items
                .iter()
                .filter(|item| item.allow_stream_loss)
                .map(|item| {
                    (
                        PathBuf::from(&item.source),
                        PathBuf::from(&item.destination),
                    )
                }),
        );
    }
    let progress = ProgressContext {
        emit,
        operation_id: &operation_id,
        operation_type,
        cancel: &cancel,
        total_bytes: &total_bytes,
        total_files: &total_files,
        completed_files: &completed_files,
        last_running_emit: StdMutex::new(Instant::now()),
        retry_count: None,
        rate_limit: None,
        write_latency: None,
        transferred: Some(&transferred),
        saving: None,
        task: &task,
    };
    // The first event precedes every volume probe and destination scan.
    progress.emit_now(0, 0, "Preparing transfer...".to_string(), "running", None);
    let cancelled_before_start = || {
        progress.emit_with_total(
            0,
            0,
            String::new(),
            "cancelled",
            Some(CANCELLED_MESSAGE.to_string()),
        );
        TransferBatchError::cancelled(
            operation_id.clone(),
            Vec::new(),
            Vec::new(),
            requested_sources.clone(),
        )
    };
    if cancel.load(Ordering::Relaxed) {
        return Err(cancelled_before_start());
    }
    let others = match &request {
        Request::Items(items) => {
            let mut seen = std::collections::HashSet::new();
            items
                .iter()
                .filter_map(|item| Path::new(&item.destination).parent())
                .filter(|p| p.is_absolute() && *p != Path::new(&destination) && seen.insert(*p))
                .map(|p| p.to_string_lossy().into_owned())
                .collect::<Vec<_>>()
        }
        Request::Selection { .. } => Vec::new(),
    };
    let topology = adaptive::detect_route(&requested_sources, &destination, &others);
    let reservation = if let Some(route) = &topology {
        match route.reserve(&cancel, || {
            // Admission announces a wait once. The progress throttle can
            // otherwise discard it just after the initial Preparing event.
            progress.emit_now(
                0,
                0,
                "Waiting for a shared disk or server".into(),
                "running",
                None,
            );
        }) {
            Ok(reservation) => reservation,
            Err(error) if error.is_cancelled() => return Err(cancelled_before_start()),
            Err(error) => {
                let message = boundary_message(&error);
                progress.emit_with_total(0, 0, String::new(), "error", Some(message.clone()));
                return Err(TransferBatchError::failed(
                    operation_id,
                    message,
                    vec![],
                    vec![],
                    vec![],
                    requested_sources,
                ));
            }
        }
    } else {
        None
    };
    let review_root = sumafile_transfer::open_list::directory();
    #[cfg(test)]
    let review_root = execute::test_faults::lists_for(Path::new(&destination)).or(review_root);
    if let Some(root) = review_root {
        let mut scope = topology
            .as_ref()
            .map_or_else(|| review_scope(&destination), |r| r.review_scopes());
        // Route sampling can merge two independent folders on a single
        // volume. Keep all target roots outside the primary tree protected.
        scope.extend(
            others
                .iter()
                .map(Path::new)
                .filter(|p| !p.starts_with(&destination))
                .map(simplefile_core::path_conflict::path_collision_key),
        );
        match sumafile_transfer::review::Gate::enter(&root, &scope) {
            Ok(gate) => task.review_at(gate),
            Err(error) => {
                let message = boundary_message(&error);
                progress.emit_with_total(0, 0, String::new(), "error", Some(message.clone()));
                return Err(TransferBatchError::failed(
                    operation_id,
                    message,
                    Vec::new(),
                    Vec::new(),
                    vec![TransferFailure::new(
                        Path::new(""),
                        Path::new(&destination),
                        &error,
                    )],
                    requested_sources,
                ));
            }
        }
    }
    // From here to the end of the pass, whichever way it ends, the pass
    // keeps a list of the folders it writes into; see `ListedPass`.
    let _listed = ListedPass::begin(operation_type, &request, &destination, &operation_id);
    if cancel.load(Ordering::Relaxed) {
        return Err(cancelled_before_start());
    }
    if let Some((file_system, limit)) = destination_file_size_limit(Path::new(&destination)) {
        task.limit_file_size(&file_system, Some(limit));
    }
    #[cfg(test)]
    if let Some(bin) = execute::test_faults::bin_under(Path::new(&destination)) {
        task.recycle_into(bin);
    }
    // What the task's drives are, so that one that drops out and comes back
    // can be told from another.
    drives::remember(
        &task,
        std::iter::once(destination.as_str())
            .chain(others.iter().map(String::as_str))
            .chain(requested_sources.iter().map(String::as_str))
            .take_while(|_| !cancel.load(Ordering::Relaxed))
            .map(Path::new),
    );
    #[cfg(test)]
    if execute::test_faults::drive_of(Path::new(&destination)).is_some() {
        task.poll_drives_every(std::time::Duration::from_millis(20));
    }

    // Planning and the first worker must agree about mounted folders,
    // including a drive-letter selection with a UNC spelling in settings.
    let mut initial = policy();
    initial.bind_mounted_cloud_aliases(
        std::iter::once(Path::new(&destination))
            .chain(requested_sources.iter().map(Path::new))
            .chain(others.iter().map(Path::new)),
    );
    let mut volumes = VolumeKindCache::default();
    let mut failed: Vec<TransferFailure> = Vec::new();
    let mut skipped: Vec<TransferResult> = Vec::new();
    let mut planned_skipped_bytes = 0u64;
    let mut planned_skipped_files = 0u64;
    let planned = match &request {
        Request::Selection {
            sources,
            conflict_action,
        } => prepare_transfer_inputs_cached(
            sources.clone(),
            destination.clone(),
            conflict_action,
            &mut volumes,
            &cancel,
            (operation_type == "copy").then_some(&initial),
        )
        .map(|(plans, _, plan_failures, planned_skips)| {
            // Only a message that starts with CONFLICT: is a name conflict;
            // the app offers Replace, Skip or Keep both for those alone. A
            // refusal (folder into itself, a source that cannot be read) is
            // an error, as it is when the same item is retried.
            for (source, final_dest, message) in plan_failures {
                failed.push(TransferFailure::new(
                    &source,
                    &final_dest,
                    &Failure::from(message),
                ));
            }
            for skip in planned_skips {
                planned_skipped_bytes = planned_skipped_bytes.saturating_add(skip.byte_size);
                planned_skipped_files = planned_skipped_files.saturating_add(skip.file_count);
                skipped.push(TransferResult {
                    revision: None,
                    streams_omitted: false,
                    source: skip.source.to_string_lossy().into(),
                    destination: skip.destination.to_string_lossy().into(),
                    changes: None,
                });
            }
            plans
        }),
        Request::Items(items) => {
            plans_for_items(items, &destination, &mut volumes, &cancel).map(|planned| {
                for (source, final_dest, failure) in &planned.failed {
                    failed.push(TransferFailure::new(source, final_dest, failure));
                }
                for skip in planned.skipped {
                    planned_skipped_bytes = planned_skipped_bytes.saturating_add(skip.byte_size);
                    planned_skipped_files = planned_skipped_files.saturating_add(skip.file_count);
                    skipped.push(TransferResult {
                        revision: None,
                        streams_omitted: false,
                        source: skip.source.to_string_lossy().into(),
                        destination: skip.destination.to_string_lossy().into(),
                        changes: None,
                    });
                }
                planned.plans
            })
        }
    };
    if cancel.load(Ordering::Relaxed) {
        return Err(cancelled_before_start());
    }
    // The items refused while planning come first in `failed`: nothing of
    // them was started.
    let refused_while_planning = failed.len();
    let mut plans = match planned {
        Ok(plans) => plans,
        Err(error) => {
            let failure = Failure::from(error);
            progress.emit_with_total(
                0,
                0,
                String::new(),
                "error",
                Some(boundary_message(&failure)),
            );
            return Err(TransferBatchError::failed(
                operation_id,
                boundary_message(&failure),
                Vec::new(),
                Vec::new(),
                Vec::new(),
                requested_sources,
            ));
        }
    };
    let mut session = adaptive::Session::on_route_with_targets(
        &operation_id,
        operation_type,
        &requested_sources,
        &destination,
        policy,
        emit_tuning,
        topology,
        reservation,
        initial,
        &plans,
    );

    let estimated = match prime_transfer(&mut plans, &cancel) {
        Ok(value) => value,
        Err(error) if error == CANCELLED_MESSAGE => return Err(cancelled_before_start()),
        Err(error) => {
            eprintln!("simplefile-service: transfer size estimate failed: {error}");
            TransferEstimate::default()
        }
    };
    let initial_total_bytes = estimated.bytes.saturating_add(planned_skipped_bytes);
    let initial_total_files = estimated.files.saturating_add(planned_skipped_files);
    total_bytes.store(initial_total_bytes, Ordering::Relaxed);
    total_files.store(initial_total_files, Ordering::Relaxed);
    completed_files.store(planned_skipped_files, Ordering::Relaxed);
    // Skipped while planning: done, and never transferred.
    progress.emit_with_total(
        planned_skipped_bytes,
        initial_total_bytes,
        if initial_total_bytes > 0 || initial_total_files > 0 {
            "Starting transfer...".to_string()
        } else {
            String::new()
        },
        "running",
        None,
    );

    let is_move = operation_type == "move";
    let retry = matches!(request, Request::Items(_));
    // A walk sees descendants only. A single index for the pass is enough
    // to leave each explicitly named child to its own retry and action.
    let left_to_items = Arc::new(if retry && plans.iter().any(|plan| plan.is_dir) {
        parallel::RetrySources::new(plans.iter().map(|plan| plan.source_path.as_path()))
    } else {
        parallel::RetrySources::default()
    });
    let mut completed_bytes = planned_skipped_bytes;
    let mut transferred: Vec<TransferResult> = Vec::with_capacity(plans.len());
    let mut files: Vec<FileTask> = Vec::new();
    let mut roots: Vec<RootTask> = Vec::new();
    let mut reserved: HashSet<String> = plans
        .iter()
        .map(|plan| simplefile_core::path_conflict::path_collision_key(&plan.final_dest))
        .collect();

    for plan in &plans {
        if cancel.load(Ordering::Relaxed) {
            break;
        }
        if plan.is_dir {
            if is_move {
                if let Err(error) = drives::check_media(&task, &plan.source_path, &plan.final_dest)
                {
                    failed.push(TransferFailure::new(
                        &plan.source_path,
                        &plan.final_dest,
                        &error,
                    ));
                    continue;
                }
                // An SMB share can hide an entirely different filesystem.
                // Never move a whole tree across that boundary by rename.
                let rename = if session.mounted_cloud()
                    && (session.policy().touches_mounted_cloud(&plan.source_path)
                        || session.policy().touches_mounted_cloud(&plan.final_dest))
                {
                    RenameOutcome::OtherVolume
                } else {
                    rename_directory_move(plan, &mut reserved)
                };
                match rename {
                    RenameOutcome::Done(target) => {
                        // Directories contribute no bytes to the estimate, so
                        // a renamed one adds none to the progress either.
                        progress.complete_files(
                            plan.file_count,
                            completed_bytes,
                            plan.source_path.to_string_lossy().to_string(),
                        );
                        transferred.push(TransferResult {
                            #[cfg(windows)]
                            revision: Some(
                                sumafile_transfer::staging::undo_revision(&target, None)
                                    .unwrap_or_default(),
                            ),
                            #[cfg(not(windows))]
                            revision: None,
                            streams_omitted: false,
                            source: plan.source_path.to_string_lossy().into(),
                            destination: target.to_string_lossy().into(),
                            changes: None,
                        });
                        continue;
                    }
                    RenameOutcome::Conflict(message) => {
                        failed.push(TransferFailure::new(
                            &plan.source_path,
                            &plan.final_dest,
                            &Failure::conflict(message),
                        ));
                        continue;
                    }
                    RenameOutcome::Uncertain(failure) => {
                        task.freeze(&failure);
                        failed.push(TransferFailure::new(
                            &plan.source_path,
                            &plan.final_dest,
                            &failure,
                        ));
                        break;
                    }
                    RenameOutcome::OtherVolume => {
                        if let Some(message) = crate::preflight::room_for_folder_copy(
                            &plan.source_path,
                            &plan.final_dest,
                        ) {
                            failed.push(TransferFailure::new(
                                &plan.source_path,
                                &plan.final_dest,
                                &Failure::from(message),
                            ));
                            continue;
                        }
                    }
                    RenameOutcome::Fallback => {}
                }
            }
            roots.push(RootTask {
                source: plan.source_path.clone(),
                destination: plan.final_dest.clone(),
                network: plan.network,
                conflict: plan.conflict,
                delete_source: is_move,
                retry,
                left_to_items: Arc::clone(&left_to_items),
            });
        } else {
            files.push(FileTask {
                source: plan.source_path.clone(),
                destination: plan.final_dest.clone(),
                size: plan.byte_size,
                network: plan.network,
                conflict: plan.conflict,
                symlink: plan.is_symlink,
                top_level: true,
                merge_root: None,
                delete_source: is_move,
                retry,
                // The selected destination folder was there before.
                in_new_folder: false,
                absent: false,
                scan: None,
            });
        }
    }

    let mut stopped = task.review_failure().as_ref().map(boundary_message);
    let cancelled_early = stopped.is_none() && cancel.load(Ordering::Relaxed);
    let mut cancelled = cancelled_early;
    // The pass stopped itself because the destination is full; see
    // `CopyResult::stopped`. Like a cancelled pass it leaves work undone.
    let mut partial_roots = HashSet::new();
    let mut failed_bytes = 0u64;
    let mut kept_files = Vec::new();
    if !cancelled_early && stopped.is_none() && (!files.is_empty() || !roots.is_empty()) {
        let records = crate::transfer_journal::FolderRecords::new(&operation_id);
        let ctx = reporting::CopyContext {
            progress: &progress,
            operation_id: &operation_id,
            records: &records,
            network: plans.iter().any(|plan| plan.network),
            policy: session.policy().clone(),
        };
        // A copy keeps, for each selected folder, which folders below it
        // it finished, and goes by what an earlier pass kept when it was
        // asked to. A move keeps none: what it finished is gone from its
        // source. Nor does a copy whose files are not flushed: a folder
        // must not be called finished before its files are on the disk. A
        // copy whose contents are verified flushes each file whatever the
        // flush setting says, as one with the setting on does.
        // A cached listing of the NAS does not establish current contents
        // inside a mounted subtree, even if the timestamps are unchanged.
        let scans = if operation_type == "copy" && !session.mounted_cloud() {
            let check = scans::check_name(ctx.policy.check_mode);
            scans::Scans::begin(
                &scans::Pass {
                    operation_id: &operation_id,
                    check,
                    writes: ctx.policy.flush_on_close || ctx.policy.verifies_contents(),
                    holds: true,
                    // A copy sees a file only as far as its answer makes it look.
                    presence: false,
                },
                &roots
                    .iter()
                    .map(|root| {
                        Some((
                            root.source.clone(),
                            root.destination.clone(),
                            root.conflict.name(),
                        ))
                    })
                    .collect::<Vec<_>>(),
            )
        } else {
            scans::Scans::none(roots.len())
        };
        let result = parallel::copy_selection(
            &roots,
            files,
            &ctx,
            &mut completed_bytes,
            &mut session,
            &scans,
        );
        kept_files = result
            .copy
            .kept_files
            .iter()
            .map(|kept| TransferKept {
                source: kept.source.clone(),
                destination: kept.destination.to_string_lossy().into_owned(),
                bytes: kept.bytes,
                record_id: kept.record_id(),
                generation: kept.generation,
            })
            .collect();
        let uncertain = result
            .copy
            .failed
            .iter()
            .any(|(_, f)| f.failure.is_uncertain_destination());
        cancelled = !uncertain && (result.copy.cancelled || cancel.load(Ordering::Relaxed));
        stopped = result.copy.stopped.clone().filter(|_| !cancelled);
        // Either way, folders may hold files that were never started.
        let interrupted = cancelled || stopped.is_some();
        failed_bytes = result.copy.failed_bytes;

        for index in &result.copy.completed {
            let Some(task) = result.copy.completed_tasks.get(index) else {
                continue;
            };
            let destination = result
                .copy
                .destinations
                .get(index)
                .cloned()
                .unwrap_or_else(|| task.destination.clone());
            transferred.push(TransferResult {
                revision: result.copy.revisions.get(index).cloned(),
                streams_omitted: false,
                source: task.source.to_string_lossy().into(),
                destination: destination.to_string_lossy().into(),
                // Not undoable, and still moved.
                changes: (result.copy.reused.contains(index) || task.conflict.may_replace()).then(
                    || TransferChanges {
                        replaced: vec![String::new()],
                        ..TransferChanges::default()
                    },
                ),
            });
        }
        for (_, task) in &result.copy.skipped {
            if task.top_level {
                skipped.push(TransferResult {
                    revision: None,
                    streams_omitted: false,
                    source: task.source.to_string_lossy().into(),
                    destination: task.destination.to_string_lossy().into(),
                    changes: None,
                });
            }
        }
        for (_, failure) in &result.copy.failed {
            failed.push(TransferFailure::from_task(failure));
        }
        for failure in &result.dir_failures {
            failed.push(TransferFailure::from_task(failure));
        }
        if let Some(error) = &result.copy.scan_error {
            if !cancelled {
                failed.push(TransferFailure {
                    source: String::new(),
                    destination: destination.clone(),
                    kind: "error".into(),
                    error: error.clone(),
                });
            }
        }
        // Sources that stayed behind on purpose (skipped) or because they
        // failed both explain a source directory that cannot be removed.
        let mut failed_paths: Vec<PathBuf> = if is_move && !roots.is_empty() {
            failed
                .iter()
                .filter(|f| !f.source.is_empty())
                .map(|f| PathBuf::from(&f.source))
                .chain(
                    result
                        .copy
                        .skipped
                        .iter()
                        .map(|(_, task)| task.source.clone()),
                )
                .collect()
        } else {
            Vec::new()
        };
        if roots.len() > 1 {
            failed_paths.sort_unstable();
        }
        for (root, mut outcome) in roots.iter().zip(result.roots) {
            let mut record_root = false;
            match outcome.error {
                Some(error) if error.is_cancelled() && stopped.is_none() => cancelled = true,
                Some(error) if error.is_cancelled() => {}
                Some(error) => {
                    failed.push(TransferFailure::new(
                        &root.source,
                        &root.destination,
                        &error,
                    ));
                }
                None if interrupted => {}
                None => {
                    if is_move {
                        let folder_metadata = std::mem::take(&mut outcome.folder_metadata);
                        if let Err(error) =
                            crate::transfer_staging::delete_verified_tree_with_destination(
                                &root.source,
                                &outcome.manifest,
                                if roots.len() > 1 {
                                    failures_under(&failed_paths, &root.source)
                                } else {
                                    &failed_paths
                                },
                                |path, source| {
                                    // What retiring a source folder needs follows
                                    // from what became of its own metadata.
                                    #[cfg(windows)]
                                    {
                                        use simplefile_core::file_ops::{
                                            folder_retirement, FolderRetirement,
                                        };
                                        let relative = path
                                            .strip_prefix(&root.source)
                                            .map_err(|e| e.to_string())?;
                                        let destination = root.destination.join(relative);
                                        drives::check_media(&task, path, &destination)
                                            .map_err(|e| e.to_string())?;
                                        let metadata = folder_metadata.get(path);
                                        if matches!(
                                            metadata,
                                            Some(
                                                simplefile_core::file_ops::FolderMetadata::Dropped
                                            )
                                        ) && task.streams_omitted(path, &destination)
                                        {
                                            return simplefile_core::file_ops::check_retirement_metadata(
                                                source, path, &destination, true
                                            );
                                        }
                                        match folder_retirement(metadata) {
                                            FolderRetirement::OnceTheDestinationIsAFolder => {
                                                simplefile_core::file_ops::pin_destination_folder(
                                                    &destination,
                                                )
                                                .map(Some)
                                            }
                                            FolderRetirement::OnceTheCopyStillMatches => {
                                                simplefile_core::file_ops::guard_folder_metadata(
                                                    source,
                                                    path,
                                                    &destination,
                                                )
                                            }
                                            FolderRetirement::Keep(reason) => Err(reason),
                                        }
                                    }
                                    #[cfg(not(windows))]
                                    {
                                        let _ = (path, source, &folder_metadata);
                                        Ok(None)
                                    }
                                },
                                |path| {
                                    if let Some(changes) = &mut outcome.changes {
                                        changes.removed_source_dirs.push(
                                            path.strip_prefix(&root.source)
                                                .expect("source directory in root")
                                                .to_string_lossy()
                                                .into_owned(),
                                        );
                                    }
                                },
                            )
                        {
                            failed.push(TransferFailure::new(
                                &root.source,
                                &root.destination,
                                &Failure::from(format!(
                                    "Copied but failed to delete source: {error}"
                                )),
                            ));
                        } else {
                            record_root = true;
                        }
                    } else {
                        record_root = true;
                    }
                }
            }
            // A cancelled merge can have both committed additions and work left at the root.
            if (cancelled || interrupted) && !record_root {
                partial_roots.insert(root.source.to_string_lossy().into_owned());
            }
            // A partial merge has individually undoable additions even after cancellation.
            if record_root
                || outcome.changes.as_ref().is_some_and(|changes| {
                    !changes.files.is_empty()
                        || !changes.created_dirs.is_empty()
                        || !changes.removed_source_dirs.is_empty()
                })
            {
                transferred.push(TransferResult {
                    #[cfg(windows)]
                    revision: outcome.changes.is_none().then(|| {
                        sumafile_transfer::staging::undo_revision(&root.destination, None)
                            .unwrap_or_default()
                    }),
                    #[cfg(not(windows))]
                    revision: None,
                    streams_omitted: false,
                    source: root.source.to_string_lossy().into(),
                    destination: root.destination.to_string_lossy().into(),
                    changes: outcome.changes,
                });
            }
        }
    }

    if retry {
        for result in &mut transferred {
            result.streams_omitted =
                task.streams_omitted(Path::new(&result.source), Path::new(&result.destination));
        }
    }

    let final_total = total_bytes.load(Ordering::Relaxed);
    #[cfg(test)]
    execute::test_faults::memory_held(&operation_id, session.memory.peak());
    session.display(Vec::new(), true);
    // A file that failed or met a conflict says nothing about the route, and
    // a setting retries forced down is not offered to be saved; see
    // `Controller::learned_concurrency`.
    if !cancelled && stopped.is_none() && failed.is_empty() {
        session.finish_successfully(&task);
    }

    if cancelled {
        // Files interrupted by the cancellation are pending, not failed.
        failed.retain(|item| item.kind != "cancelled");
        progress.emit_with_total(
            completed_bytes,
            final_total,
            String::new(),
            "cancelled",
            Some(CANCELLED_MESSAGE.to_string()),
        );
        let settled: HashSet<&str> = transferred
            .iter()
            .chain(skipped.iter())
            .map(|item| item.source.as_str())
            .chain(failed.iter().map(|item| item.source.as_str()))
            .collect();
        let pending = requested_sources
            .iter()
            .filter(|source| {
                !settled.contains(source.as_str()) || partial_roots.contains(source.as_str())
            })
            .cloned()
            .collect();
        cut_short_when_stopped(&task, &operation_id);
        return Err(
            TransferBatchError::cancelled(operation_id, transferred, skipped, pending)
                .keeping(kept_files),
        );
    }

    if let Some(message) = stopped {
        if failed.iter().any(|item| item.kind == "uncertain") {
            if let Some(list) = sumafile_transfer::open_list::of(&operation_id) {
                list.left_behind();
            }
        }
        // An item refused while planning (a folder into itself, a source
        // that is gone) did not meet the stop, and Retry would only be
        // refused again: it is settled, and listed after the failures of
        // the pass, the first of which says why the pass stopped.
        let refused: Vec<TransferFailure> = failed.drain(..refused_while_planning).collect();
        // Files the stop interrupted are pending, not failed.
        failed.retain(|item| item.kind != "cancelled");
        progress.emit_with_total(
            completed_bytes.saturating_add(failed_bytes),
            final_total,
            String::new(),
            "error",
            Some(message.clone()),
        );
        // The file that met the stop is done again with the rest, but a
        // conflict waits for the user's answer: handed back as not started,
        // it went into the next pass without that answer.
        let settled: HashSet<&str> = transferred
            .iter()
            .chain(skipped.iter())
            .map(|item| item.source.as_str())
            .chain(
                failed
                    .iter()
                    .filter(|item| item.is_conflict())
                    .map(|item| item.source.as_str()),
            )
            .chain(refused.iter().map(|item| item.source.as_str()))
            .collect();
        let pending = requested_sources
            .iter()
            .filter(|source| {
                !settled.contains(source.as_str()) || partial_roots.contains(source.as_str())
            })
            .cloned()
            .collect();
        failed.extend(refused);
        return Err(TransferBatchError::failed(
            operation_id,
            message,
            transferred,
            skipped,
            failed,
            pending,
        )
        .keeping(kept_files));
    }

    if !failed.is_empty() {
        let message = failed[0].error.clone();
        // What was written counts, including the files that then failed: the
        // last update never shows less than the one before it.
        progress.emit_with_total(
            completed_bytes.saturating_add(failed_bytes),
            final_total,
            String::new(),
            "error",
            Some(message.clone()),
        );
        return Err(TransferBatchError::failed(
            operation_id,
            message,
            transferred,
            skipped,
            failed,
            Vec::new(),
        )
        .keeping(kept_files));
    }

    progress.emit_with_total(final_total, final_total, String::new(), "completed", None);
    Ok(transferred)
}

impl TransferBatchError {
    /// Names the files the pass left on the drive to be continued.
    fn keeping(mut self, kept_files: Vec<TransferKept>) -> Self {
        self.outcome.kept_files = kept_files;
        self
    }

    fn cancelled(
        operation_id: String,
        committed: Vec<TransferResult>,
        skipped: Vec<TransferResult>,
        pending: Vec<String>,
    ) -> Self {
        Self {
            message: CANCELLED_MESSAGE.into(),
            outcome: Box::new(TransferBatchOutcome {
                operation_id,
                status: "cancelled".into(),
                committed,
                skipped,
                failed: Vec::new(),
                pending,
                kept_files: Vec::new(),
            }),
        }
    }

    fn failed(
        operation_id: String,
        message: String,
        committed: Vec<TransferResult>,
        skipped: Vec<TransferResult>,
        failed: Vec<TransferFailure>,
        pending: Vec<String>,
    ) -> Self {
        Self {
            message: message.clone(),
            outcome: Box::new(TransferBatchOutcome {
                operation_id,
                status: "failed".to_string(),
                committed,
                skipped,
                failed,
                pending,
                kept_files: Vec::new(),
            }),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::execute::Partial;
    use super::{
        copy_file_attempt, copy_file_with_progress, prepare_transfer_inputs,
        transfer_with_progress_blocking, CopyContext, ProgressContext,
    };
    use crate::transfer_staging::staging_path_for;
    use simplefile_core::models::ProgressUpdate;
    use std::fs;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
    use std::sync::{Arc, Mutex};
    use std::time::{Instant, SystemTime, UNIX_EPOCH};

    /// A whole folder moved on one drive whose rename is refused for any
    /// reason but another volume (a file in it in use, access denied) moves
    /// file by file, renaming each, as before the rebuild: that needs no room.
    /// Only a rename refused because the folder is on another volume than its
    /// path shows (a drive mounted in a folder) copies it, and checks room.
    #[test]
    fn a_folder_rename_refused_for_anything_but_another_volume_moves_file_by_file() {
        use std::io::{Error, ErrorKind};
        for error in [
            Error::from(ErrorKind::PermissionDenied),
            Error::from_raw_os_error(32),
            Error::from(ErrorKind::Other),
        ] {
            assert!(
                matches!(
                    super::after_folder_rename_error(&error),
                    super::RenameOutcome::Fallback
                ),
                "{error}"
            );
        }
        assert!(matches!(
            super::after_folder_rename_error(&Error::from(ErrorKind::CrossesDevices)),
            super::RenameOutcome::OtherVolume
        ));
    }

    fn unique_temp_path(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile_service_progress_test_{name}_{nanos}"))
    }

    #[test]
    fn prepare_transfer_inputs_rejects_existing_destination() {
        let src_dir = unique_temp_path("conflict_src");
        let dst_dir = unique_temp_path("conflict_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("same.txt");
        let destination = dst_dir.join("same.txt");
        fs::write(&source, b"source").unwrap();
        fs::write(&destination, b"destination").unwrap();

        let result = prepare_transfer_inputs(
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "error",
        );

        assert!(result.unwrap_err().starts_with("CONFLICT:"));

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    // Refusals found while planning are errors, not name conflicts: there is
    // nothing to Replace, Skip or Keep both, and a retry is refused again.
    #[test]
    fn a_folder_copied_into_itself_is_an_error_not_a_conflict() {
        let root = unique_temp_path("into_itself");
        let folder = root.join("Photos");
        let inside = folder.join("nested");
        fs::create_dir_all(&inside).unwrap();
        fs::write(folder.join("a.txt"), b"a").unwrap();

        let error = transfer_with_progress_blocking(
            "copy",
            vec![folder.to_string_lossy().to_string()],
            inside.to_string_lossy().to_string(),
            "op_into_itself".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("a folder cannot be copied into itself");

        assert_eq!(error.outcome.failed.len(), 1);
        assert_eq!(error.outcome.failed[0].kind, "error");
        assert!(
            !error.outcome.failed[0].error.starts_with("CONFLICT:"),
            "{}",
            error.outcome.failed[0].error
        );
        assert!(
            error.outcome.failed[0].error.contains("into itself"),
            "{}",
            error.outcome.failed[0].error
        );
        assert!(!inside.join("Photos").exists());

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn a_vanished_source_is_an_error_not_a_conflict() {
        let src_dir = unique_temp_path("vanished_src");
        let dst_dir = unique_temp_path("vanished_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let present = src_dir.join("present.txt");
        fs::write(&present, b"here").unwrap();
        let gone = src_dir.join("gone.txt");

        let error = transfer_with_progress_blocking(
            "copy",
            vec![
                present.to_string_lossy().to_string(),
                gone.to_string_lossy().to_string(),
            ],
            dst_dir.to_string_lossy().to_string(),
            "op_vanished_source".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("a source that is gone cannot be copied");

        assert_eq!(error.outcome.failed.len(), 1);
        assert_eq!(error.outcome.failed[0].source, gone.to_string_lossy());
        assert_eq!(error.outcome.failed[0].kind, "error");
        assert!(!error.outcome.failed[0].error.starts_with("CONFLICT:"));
        assert_eq!(fs::read(dst_dir.join("present.txt")).unwrap(), b"here");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn keep_both_preserves_existing_destination() {
        let src_dir = unique_temp_path("keep_both_src");
        let dst_dir = unique_temp_path("keep_both_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("same.txt");
        let existing = dst_dir.join("same.txt");
        fs::write(&source, b"source").unwrap();
        fs::write(&existing, b"destination").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_keep_both_test".to_string(),
            "keep-both".to_string(),
            cancel,
            &|_| {},
        )
        .expect("keep-both copy should complete");

        assert_eq!(result.len(), 1);
        assert_eq!(fs::read(&existing).unwrap(), b"destination");
        assert_ne!(result[0].destination, existing.to_string_lossy());
        assert_eq!(fs::read(&result[0].destination).unwrap(), b"source");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn transfer_failure_reports_committed_failed_and_pending_items() {
        let src_dir = unique_temp_path("partial_failure_src");
        let dst_dir = unique_temp_path("partial_failure_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let first = src_dir.join("first.bin");
        let second = src_dir.join("second.txt");
        let third = src_dir.join("third.txt");
        fs::write(&first, vec![7u8; 5 * 1024 * 1024]).unwrap();
        fs::write(&second, b"second").unwrap();
        fs::write(&third, b"third").unwrap();

        let conflict = dst_dir.join("second.txt");
        let created_conflict = Arc::new(AtomicBool::new(false));
        let created_conflict_for_emit = created_conflict.clone();
        let first_text = first.to_string_lossy().to_string();
        let conflict_for_emit = conflict.clone();
        let cancel = Arc::new(AtomicBool::new(false));

        let error = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![
                    first.to_string_lossy().to_string(),
                    second.to_string_lossy().to_string(),
                    third.to_string_lossy().to_string(),
                ],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_partial_failure_test".to_string(),
            cancel,
            &|update| {
                if update.current_item == first_text
                    && !created_conflict_for_emit.swap(true, Ordering::Relaxed)
                {
                    fs::write(&conflict_for_emit, b"conflict").unwrap();
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                ..super::tuning::Policy::default()
            },
        )
        .expect_err("second item should be reported after the others commit");

        assert!(error.message.starts_with("CONFLICT:"));
        assert_eq!(error.outcome.operation_id, "op_partial_failure_test");
        assert_eq!(error.outcome.status, "failed");
        // One conflict never stops the rest of the selection.
        assert_eq!(error.outcome.committed.len(), 2);
        assert_eq!(
            error.outcome.committed[0].source,
            first.to_string_lossy().to_string()
        );
        assert_eq!(
            error.outcome.committed[0].destination,
            dst_dir.join("first.bin").to_string_lossy().to_string()
        );
        assert_eq!(
            error.outcome.committed[1].source,
            third.to_string_lossy().to_string()
        );
        assert_eq!(error.outcome.failed.len(), 1);
        assert_eq!(
            error.outcome.failed[0].source,
            second.to_string_lossy().to_string()
        );
        assert_eq!(
            error.outcome.failed[0].destination,
            conflict.to_string_lossy().to_string()
        );
        assert_eq!(error.outcome.failed[0].kind, "conflict");
        assert!(error.outcome.failed[0].error.starts_with("CONFLICT:"));
        assert!(error.outcome.pending.is_empty());
        assert!(dst_dir.join("first.bin").exists());
        assert_eq!(fs::read(dst_dir.join("third.txt")).unwrap(), b"third");
        assert_eq!(fs::read(&conflict).unwrap(), b"conflict");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[cfg(windows)]
    #[test]
    fn revision_on_the_publication_handle_matches_the_closed_file() {
        for operation in ["copy", "move"] {
            for merging in [false, true] {
                let base = unique_temp_path("published_revision");
                let source = base.join("source").join("Album");
                let parent = base.join("target");
                let target = parent.join("Album");
                fs::create_dir_all(&source).unwrap();
                fs::create_dir_all(if merging { &target } else { &parent }).unwrap();
                for n in 0..64 {
                    let src = source.join(format!("example-{n:03}"));
                    fs::write(&src, vec![n as u8; if n % 2 == 0 { n * 2048 } else { 0 }]).unwrap();
                }
                let results = transfer_with_progress_blocking(
                    operation,
                    vec![source.to_string_lossy().into()],
                    parent.to_string_lossy().into(),
                    super::generate_transfer_operation_id(),
                    "error".into(),
                    Arc::new(AtomicBool::new(false)),
                    &|_| {},
                )
                .unwrap();
                if let Some(changes) = &results[0].changes {
                    assert_eq!(changes.files.len(), 64);
                    assert_eq!(changes.revisions.len(), 64);
                    for (file, stamp) in changes.files.iter().zip(&changes.revisions) {
                        let path = target.join(file);
                        let actual =
                            sumafile_transfer::staging::undo_revision(&path, None).unwrap();
                        assert_eq!(stamp, &actual, "{operation} {path:?}");
                    }
                } else {
                    assert!(operation == "move" && !merging);
                }
                fs::remove_dir_all(base).unwrap();
            }
        }
    }

    #[test]
    fn a_populated_tree_merges_into_an_empty_folder_for_copy_and_move() {
        for operation in ["copy", "move"] {
            let root = unique_temp_path(operation);
            let source = root.join("source").join("Photos");
            let destination = root.join("target");
            let target = destination.join("Photos");
            fs::create_dir_all(source.join("nested")).unwrap();
            fs::create_dir_all(&target).unwrap();
            fs::write(source.join("nested").join("a"), b"photo").unwrap();

            let results = transfer_with_progress_blocking(
                operation,
                vec![source.to_string_lossy().into()],
                destination.to_string_lossy().into(),
                super::generate_transfer_operation_id(),
                "error".into(),
                Arc::new(AtomicBool::new(false)),
                &|_| {},
            )
            .unwrap();
            let changes = results[0]
                .changes
                .as_ref()
                .expect("existing root must carry a merge receipt");
            assert_eq!(
                changes.files,
                [std::path::Path::new("nested")
                    .join("a")
                    .to_string_lossy()
                    .into_owned()]
            );
            assert_eq!(changes.created_dirs, ["nested"]);
            #[cfg(windows)]
            assert_eq!(
                changes.directory_revisions,
                [
                    sumafile_transfer::staging::undo_revision(&target.join("nested"), None)
                        .unwrap()
                ]
            );
            assert_eq!(fs::read(target.join("nested").join("a")).unwrap(), b"photo");
            if operation == "move" {
                assert_eq!(changes.removed_source_dirs, ["nested", ""]);
                assert!(!source.exists());
            } else {
                assert!(changes.removed_source_dirs.is_empty());
                assert!(source.is_dir());
            }
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn merging_reports_only_added_files_and_created_directories_for_undo() {
        let root = unique_temp_path("merge_undo");
        let source = root.join("src").join("Photos");
        let destination = root.join("dst");
        let photos = destination.join("Photos");
        fs::create_dir_all(source.join("nested")).unwrap();
        fs::create_dir_all(source.join("empty")).unwrap();
        fs::create_dir_all(photos.join("nested")).unwrap();
        fs::write(source.join("added.jpg"), b"new").unwrap();
        fs::write(source.join("nested").join("same.jpg"), b"incoming").unwrap();
        // Another length: of the same length and written a moment apart, the
        // two would be the same file by size and time, which is up to date
        // and no conflict.
        fs::write(photos.join("nested").join("same.jpg"), b"the existing one").unwrap();
        fs::write(photos.join("original.jpg"), b"keep").unwrap();

        let failure = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().into()],
            destination.to_string_lossy().into(),
            super::generate_transfer_operation_id(),
            "error".into(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .unwrap_err();
        assert_eq!(failure.outcome.failed.len(), 1);
        assert_eq!(
            failure.outcome.failed[0].destination,
            photos.join("nested").join("same.jpg").to_string_lossy()
        );
        let changes = failure.outcome.committed[0].changes.as_ref().unwrap();
        assert_eq!(changes.files, ["added.jpg"]);
        assert_eq!(changes.created_dirs, ["empty"]);
        assert!(changes.removed_source_dirs.is_empty());
        assert_eq!(fs::read(photos.join("original.jpg")).unwrap(), b"keep");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn keep_both_retry_honors_the_choice_for_matching_files_and_folders_over_files() {
        let root = unique_temp_path("merge_keep_both");
        let source = root.join("src");
        let destination = root.join("dst");
        fs::create_dir_all(source.join("album")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(source.join("album").join("photo"), b"photo").unwrap();
        fs::write(destination.join("album"), b"original").unwrap();
        fs::write(source.join("same"), b"same").unwrap();
        fs::copy(source.join("same"), destination.join("same")).unwrap();
        simplefile_core::file_ops::preserve_basic_metadata(
            &source.join("same"),
            &destination.join("same"),
        )
        .unwrap();

        for name in ["same", "album"] {
            let mut item = retry_item(&source.join(name), &destination.join(name));
            item.action = "keep-both".into();
            let copied = retry_items("copy", vec![item], &destination).unwrap();
            assert_eq!(
                copied[0].destination,
                destination.join(format!("{name} (1)")).to_string_lossy()
            );
        }
        assert_eq!(fs::read(destination.join("album")).unwrap(), b"original");
        assert_eq!(
            fs::read(destination.join("album (1)").join("photo")).unwrap(),
            b"photo"
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn replace_merges_existing_destination_directory() {
        let src_root = unique_temp_path("replace_merge_src");
        let dst_root = unique_temp_path("replace_merge_dst");
        let source = src_root.join("Repos");
        let existing = dst_root.join("Repos");
        fs::create_dir_all(source.join("nested")).unwrap();
        fs::create_dir_all(&existing).unwrap();
        fs::write(source.join("same.txt"), b"source").unwrap();
        fs::write(source.join("nested").join("new.txt"), b"new").unwrap();
        fs::write(existing.join("same.txt"), b"destination").unwrap();
        fs::write(existing.join("keep.txt"), b"keep").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            "op_replace_merge_test".to_string(),
            "replace".to_string(),
            cancel,
            &|_| {},
        )
        .expect("replace copy should merge existing directories");

        assert_eq!(result.len(), 1);
        assert_eq!(result[0].destination, existing.to_string_lossy());
        assert_eq!(fs::read(existing.join("same.txt")).unwrap(), b"source");
        assert_eq!(
            fs::read(existing.join("nested").join("new.txt")).unwrap(),
            b"new"
        );
        assert_eq!(fs::read(existing.join("keep.txt")).unwrap(), b"keep");
        assert!(source.exists());

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn replace_refuses_to_put_a_file_over_an_existing_directory() {
        let src_root = unique_temp_path("replace_type_src");
        let dst_root = unique_temp_path("replace_type_dst");
        let source = src_root.join("Repos");
        let existing = dst_root.join("Repos");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(existing.join("docs")).unwrap();
        fs::write(source.join("docs"), b"a file named docs").unwrap();
        fs::write(existing.join("docs").join("keep.txt"), b"keep").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let error = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            "op_replace_type_test".to_string(),
            "replace".to_string(),
            cancel,
            &|_| {},
        )
        .expect_err("a file must not replace a directory of the same name");

        assert!(
            existing.join("docs").is_dir(),
            "destination directory was deleted"
        );
        assert_eq!(
            fs::read(existing.join("docs").join("keep.txt")).unwrap(),
            b"keep"
        );
        assert_eq!(error.outcome.failed.len(), 1, "{:?}", error.outcome);
        assert_eq!(error.outcome.failed[0].kind, "conflict");
        assert_eq!(
            error.outcome.failed[0].destination,
            existing.join("docs").to_string_lossy()
        );

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn move_merge_removes_sources_under_new_subfolders() {
        let src_root = unique_temp_path("move_merge_src");
        let dst_root = unique_temp_path("move_merge_dst");
        let source = src_root.join("Proj");
        let existing = dst_root.join("Proj");
        fs::create_dir_all(source.join("new")).unwrap();
        fs::create_dir_all(existing.join("old")).unwrap();
        fs::create_dir_all(source.join("old")).unwrap();
        fs::write(source.join("new").join("fresh.txt"), b"fresh").unwrap();
        fs::write(source.join("old").join("moved.txt"), b"moved").unwrap();
        fs::write(existing.join("old").join("keep.txt"), b"keep").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "move",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            "op_move_merge_test".to_string(),
            "replace".to_string(),
            cancel,
            &|_| {},
        )
        .unwrap_or_else(|error| panic!("merge move failed: {:?}", error.outcome));

        assert_eq!(result.len(), 1);
        assert_eq!(
            fs::read(existing.join("new").join("fresh.txt")).unwrap(),
            b"fresh"
        );
        assert_eq!(
            fs::read(existing.join("old").join("moved.txt")).unwrap(),
            b"moved"
        );
        assert_eq!(
            fs::read(existing.join("old").join("keep.txt")).unwrap(),
            b"keep"
        );
        assert!(
            !source.exists(),
            "move must remove the whole source tree, including new subfolders"
        );

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn move_merge_with_skip_keeps_skipped_sources_without_failing() {
        let src_root = unique_temp_path("move_skip_src");
        let dst_root = unique_temp_path("move_skip_dst");
        let source = src_root.join("Proj");
        let existing = dst_root.join("Proj");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&existing).unwrap();
        fs::write(source.join("same.txt"), b"source").unwrap();
        fs::write(source.join("new.txt"), b"new").unwrap();
        fs::write(existing.join("same.txt"), b"destination").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "move",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            "op_move_skip_test".to_string(),
            "skip".to_string(),
            cancel,
            &|_| {},
        )
        .unwrap_or_else(|error| panic!("skipping is a choice, not a failure: {:?}", error.outcome));

        assert_eq!(result.len(), 1);
        assert_eq!(fs::read(existing.join("new.txt")).unwrap(), b"new");
        assert_eq!(fs::read(existing.join("same.txt")).unwrap(), b"destination");
        assert_eq!(
            fs::read(source.join("same.txt")).unwrap(),
            b"source",
            "a skipped source stays where it was"
        );
        assert!(!source.join("new.txt").exists());

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn planning_cancel_keeps_all_inputs_pending_and_stops_before_the_next_probe() {
        let root = unique_temp_path("cancel_planning");
        let destination = root.join("out");
        fs::create_dir_all(&destination).unwrap();
        let sources: Vec<_> = (0..10_000)
            .map(|i| {
                let source = root.join(format!("item-{i}"));
                if i < 10 {
                    fs::write(&source, b"test").unwrap();
                }
                source.to_string_lossy().into_owned()
            })
            .collect();
        for retry in [false, true] {
            let request = if retry {
                super::Request::Items(
                    sources
                        .iter()
                        .enumerate()
                        .map(|(i, source)| {
                            retry_item(
                                std::path::Path::new(source),
                                &destination.join(i.to_string()).join("item"),
                            )
                        })
                        .collect(),
                )
            } else {
                super::Request::Selection {
                    sources: sources.clone(),
                    conflict_action: "error".into(),
                }
            };
            let history = Mutex::new(Vec::new());
            super::plan::VOLUME_PROBES.set(0);
            super::plan::SOURCE_PROBES.set((0, 10));
            let result = super::transfer_with_policy_blocking(
                "copy",
                request,
                destination.to_string_lossy().into_owned(),
                super::generate_transfer_operation_id(),
                Arc::new(AtomicBool::new(false)),
                &|update| {
                    if update.current_item == "Preparing transfer..." {
                        assert_eq!(super::plan::VOLUME_PROBES.get(), 0);
                    }
                    history.lock().unwrap().push(update);
                },
                &|_| {},
                &super::tuning::Policy::default,
            )
            .unwrap_err();
            assert_eq!(super::plan::VOLUME_PROBES.get(), 1);
            assert_eq!(super::plan::SOURCE_PROBES.replace((0, 0)).0, 10);
            let updates = history.into_inner().unwrap();
            assert_eq!(
                updates.first().unwrap().current_item,
                "Preparing transfer..."
            );
            assert_eq!(
                updates.iter().filter(|u| u.status == "cancelled").count(),
                1
            );
            assert_eq!(updates.last().unwrap().status, "cancelled");
            assert_eq!(result.outcome.pending, sources);
            assert!(result.outcome.committed.is_empty());
            assert!(!destination.join("9").exists());
            assert_eq!(
                fs::read_dir(&destination).unwrap().count(),
                if retry { 9 } else { 0 }
            );
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn transfer_emits_cancelled_when_cancelled_before_preflight() {
        let src_dir = unique_temp_path("cancel_src");
        let dst_dir = unique_temp_path("cancel_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("large.txt");
        fs::write(&source, vec![b'x'; 1024]).unwrap();
        let cancel = Arc::new(AtomicBool::new(true));
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_cancel_test".to_string(),
            "error".to_string(),
            cancel,
            &|update| updates_target.lock().unwrap().push(update),
        )
        .expect_err("cancel must return an explicit terminal outcome");

        assert_eq!(result.outcome.status, "cancelled");
        assert!(result.outcome.committed.is_empty());
        assert!(updates
            .lock()
            .unwrap()
            .iter()
            .any(|update| update.status == "cancelled"));
        assert!(!dst_dir.join("large.txt").exists());

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    fn staging_artifacts_in(dir: &std::path::Path) -> Vec<String> {
        fs::read_dir(dir)
            .map(|entries| {
                entries
                    .flatten()
                    .map(|entry| entry.file_name().to_string_lossy().into_owned())
                    .filter(|name| {
                        name.ends_with(".sumafile-partial")
                            || name.ends_with(".sumafile-replace-backup")
                    })
                    .collect()
            })
            .unwrap_or_default()
    }

    #[test]
    fn inplace_policy_creates_folders_under_their_final_names() {
        let src_dir = unique_temp_path("inplace_dir_src");
        let dst_dir = unique_temp_path("inplace_dir_dst");
        fs::create_dir_all(src_dir.join("Folder").join("nested")).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let file = src_dir.join("Folder").join("nested").join("file.bin");
        fs::write(&file, vec![0x5Au8; 64 * 1024]).unwrap();
        let file_text = file.to_string_lossy().to_string();
        let final_dir = dst_dir.join("Folder");
        let final_nested = final_dir.join("nested");
        let seen = Arc::new(Mutex::new(
            Vec::<(bool, bool, Vec<String>, Vec<String>)>::new(),
        ));
        let seen_target = seen.clone();
        let dst_for_emit = dst_dir.clone();
        let final_for_emit = final_dir.clone();

        super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![src_dir.join("Folder").to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_inplace_dir_test".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                if update.current_item == file_text {
                    seen_target.lock().unwrap().push((
                        final_for_emit.is_dir(),
                        final_for_emit.join("nested").is_dir(),
                        staging_artifacts_in(&dst_for_emit),
                        staging_artifacts_in(&final_for_emit),
                    ));
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                inplace: true,
                ..super::tuning::Policy::default()
            },
        )
        .expect("in-place folder copy should complete");

        let seen = seen.lock().unwrap();
        assert!(
            !seen.is_empty(),
            "the file inside the folder never reported progress"
        );
        for (root_final, nested_final, root_artifacts, nested_artifacts) in seen.iter() {
            assert!(
                root_final,
                "root folder was not created under its final name"
            );
            assert!(
                nested_final,
                "subfolder was not created under its final name"
            );
            assert!(
                root_artifacts.is_empty(),
                "staged folder in destination: {root_artifacts:?}"
            );
            assert!(
                nested_artifacts.is_empty(),
                "staged subfolder: {nested_artifacts:?}"
            );
        }
        assert_eq!(
            fs::read(final_nested.join("file.bin")).unwrap().len(),
            64 * 1024
        );
        assert!(staging_artifacts_in(&dst_dir).is_empty());

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// "Write directly" is for new files. A file that replaces an existing one
    /// is copied under a temporary name like any other, so the existing file
    /// is there until the new one is complete.
    #[test]
    fn inplace_policy_replaces_an_existing_file_and_leaves_nothing_else() {
        let src_dir = unique_temp_path("inplace_replace_src");
        let dst_dir = unique_temp_path("inplace_replace_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("a.txt");
        fs::write(&source, b"source").unwrap();
        let destination = dst_dir.join("a.txt");
        fs::write(&destination, b"original").unwrap();
        let finalizing_seen = Arc::new(AtomicBool::new(false));
        let finalizing_target = finalizing_seen.clone();

        super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "replace".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_inplace_replace_test".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                if update.status == "finalizing" {
                    finalizing_target.store(true, Ordering::Relaxed);
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                inplace: true,
                ..super::tuning::Policy::default()
            },
        )
        .expect("in-place replace should complete");

        assert!(
            finalizing_seen.load(Ordering::Relaxed),
            "no finalizing update was observed"
        );
        assert_eq!(fs::read(&destination).unwrap(), b"source");
        assert_eq!(fs::read_dir(&dst_dir).unwrap().count(), 1);

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// "Write directly" with Replace used to empty the existing file when the
    /// copy started and keep no backup, so a copy that was then cancelled or
    /// failed left neither the old file nor the new one.
    #[test]
    fn inplace_replace_keeps_the_existing_file_when_the_copy_is_cancelled() {
        let src_dir = unique_temp_path("inplace_cancel_src");
        let dst_dir = unique_temp_path("inplace_cancel_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("big.bin");
        // Several progress steps long, so the cancel arrives mid-copy.
        fs::write(&source, vec![7u8; 24 * 1024 * 1024]).unwrap();
        let destination = dst_dir.join("big.bin");
        fs::write(&destination, b"existing").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let cancel_from_progress = cancel.clone();

        let result = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "replace".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_inplace_cancelled_replace".to_string(),
            cancel,
            &|update| {
                if update.status == "running" && update.current > 0 {
                    cancel_from_progress.store(true, Ordering::Relaxed);
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                inplace: true,
                buffer_size_kib: 64,
                ..super::tuning::Policy::default()
            },
        );

        // Whether the cancel landed before the last byte or not, the name
        // never held anything but one complete file.
        // The cancel can also land after the file has its name: the pass then
        // ends as cancelled with the file among what it committed.
        match result {
            Ok(_) => assert_eq!(fs::metadata(&destination).unwrap().len(), 24 * 1024 * 1024),
            Err(error) if !error.outcome.committed.is_empty() => {
                assert_eq!(fs::metadata(&destination).unwrap().len(), 24 * 1024 * 1024)
            }
            Err(_) => assert_eq!(fs::read(&destination).unwrap(), b"existing"),
        }

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A source that cannot even be opened costs the existing file nothing.
    #[test]
    fn inplace_replace_keeps_the_existing_file_when_the_source_cannot_be_opened() {
        let src_dir = unique_temp_path("inplace_unopenable_src");
        let dst_dir = unique_temp_path("inplace_unopenable_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("report.txt");
        let destination = dst_dir.join("report.txt");
        fs::write(&destination, b"existing").unwrap();
        // On Windows another program holds the source and shares nothing.
        #[cfg(windows)]
        let _unopenable = {
            use std::os::windows::fs::OpenOptionsExt;
            fs::write(&source, b"incoming").unwrap();
            fs::OpenOptions::new()
                .read(true)
                .share_mode(0)
                .open(&source)
                .unwrap()
        };
        // A Unix socket exists but cannot be opened as a file. Some test
        // hosts disallow sockets. Use an unreadable regular file there and
        // check the denial before exercising the same replacement path.
        #[cfg(unix)]
        let _unopenable = match std::os::unix::net::UnixListener::bind(&source) {
            Ok(listener) => Some(listener),
            Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
                use std::os::unix::fs::PermissionsExt;
                fs::write(&source, b"incoming").unwrap();
                fs::set_permissions(&source, fs::Permissions::from_mode(0o000)).unwrap();
                assert_eq!(
                    fs::File::open(&source).unwrap_err().kind(),
                    std::io::ErrorKind::PermissionDenied
                );
                None
            }
            Err(error) => panic!("cannot set up the unreadable source: {error}"),
        };

        let error = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "replace".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_inplace_unopenable_source".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                inplace: true,
                retry_sleep_ms: 10,
                ..super::tuning::Policy::default()
            },
        )
        .expect_err("a source that cannot be opened is not copied");

        assert_eq!(error.outcome.failed.len(), 1);
        assert!(error.message.contains("Open source"), "{}", error.message);
        assert_eq!(fs::read(&destination).unwrap(), b"existing");
        assert_eq!(
            fs::read_dir(&dst_dir).unwrap().count(),
            1,
            "nothing else was left in the destination folder"
        );

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn transfer_emits_completed_progress() {
        let src_dir = unique_temp_path("complete_src");
        let dst_dir = unique_temp_path("complete_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("done.txt");
        fs::write(&source, b"done").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_complete_test".to_string(),
            "error".to_string(),
            cancel,
            &|update| updates_target.lock().unwrap().push(update),
        )
        .expect("copy should complete");

        assert_eq!(result.len(), 1);
        assert_eq!(fs::read(dst_dir.join("done.txt")).unwrap(), b"done");
        assert!(!fs::read_dir(&dst_dir).unwrap().any(|entry| {
            entry
                .unwrap()
                .file_name()
                .to_string_lossy()
                .contains("sumafile-partial")
        }));
        let updates = updates.lock().unwrap();
        assert_eq!(updates[0].current_item, "Preparing transfer...");
        assert!(!updates
            .iter()
            .any(|update| update.current_item == "Calculating size..."));
        let completed = updates
            .iter()
            .find(|update| update.status == "completed")
            .expect("completed progress update");
        assert_eq!(completed.current_files, 1);
        assert_eq!(completed.total_files, 1);
        let finalizing_index = updates
            .iter()
            .position(|update| update.status == "finalizing")
            .expect("finalizing progress update");
        let completed_index = updates
            .iter()
            .position(|update| update.status == "completed")
            .expect("completed progress update");
        assert!(finalizing_index < completed_index);
        assert_eq!(
            updates[finalizing_index].current,
            updates[finalizing_index].total
        );
        assert!(updates[finalizing_index].current_item.ends_with("done.txt"));

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn replace_file_uses_completed_staged_copy() {
        let src_dir = unique_temp_path("replace_file_src");
        let dst_dir = unique_temp_path("replace_file_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("same.txt");
        let destination = dst_dir.join("same.txt");
        fs::write(&source, b"source").unwrap();
        fs::write(&destination, b"destination").unwrap();
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_replace_file_test".to_string(),
            "replace".to_string(),
            cancel,
            &|_| {},
        )
        .expect("replace copy should complete");

        assert_eq!(result.len(), 1);
        assert_eq!(fs::read(destination).unwrap(), b"source");
        assert!(!fs::read_dir(&dst_dir).unwrap().any(|entry| {
            entry
                .unwrap()
                .file_name()
                .to_string_lossy()
                .contains("sumafile-partial")
        }));

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn copy_file_cancellation_removes_staged_partial() {
        let src_dir = unique_temp_path("stage_cancel_src");
        let dst_dir = unique_temp_path("stage_cancel_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("large.txt");
        let destination = dst_dir.join("large.txt");
        fs::write(&source, b"complete content").unwrap();

        let operation_id = "op_stage_cancel_test";
        let staged = staging_path_for(&destination, operation_id).unwrap();
        let saw_owned_staging = AtomicBool::new(false);

        let total_bytes = Arc::new(AtomicU64::new(0));
        let total_files = Arc::new(AtomicU64::new(0));
        let completed_files = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();
        let emit = |update: ProgressUpdate| {
            if update.status == "finalizing" {
                saw_owned_staging.store(staged.exists(), Ordering::Relaxed);
                cancel.store(true, Ordering::Relaxed);
            }
            updates_target.lock().unwrap().push(update);
        };
        let progress = ProgressContext {
            emit: &emit,
            operation_id,
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total_bytes,
            total_files: &total_files,
            completed_files: &completed_files,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let ctx = CopyContext {
            progress: &progress,
            operation_id,
            records: &crate::transfer_journal::FolderRecords::new(operation_id),
            network: false,
            policy: super::Policy::default(),
        };
        let mut completed_bytes = 0;

        let error =
            copy_file_with_progress(&source, &destination, &ctx, &mut completed_bytes, false)
                .expect_err("cancelled copy should fail");

        assert_eq!(error, "Operation cancelled");
        assert!(saw_owned_staging.load(Ordering::Relaxed));
        assert!(!staged.exists());
        assert!(!destination.exists());

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn copy_file_attempt_resumes_existing_partial_file() {
        let src_dir = unique_temp_path("resume_src");
        let dst_dir = unique_temp_path("resume_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("data.bin");
        let destination = dst_dir.join("data.bin.partial");
        fs::write(&source, b"abcdef").unwrap();
        fs::write(&destination, b"abc").unwrap();

        let operation_id = "op_resume_test";
        let total_bytes = Arc::new(AtomicU64::new(6));
        let total_files = Arc::new(AtomicU64::new(1));
        let completed_files = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();
        let emit = |update| updates_target.lock().unwrap().push(update);
        let progress = ProgressContext {
            emit: &emit,
            operation_id,
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total_bytes,
            total_files: &total_files,
            completed_files: &completed_files,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let ctx = CopyContext {
            progress: &progress,
            operation_id,
            records: &crate::transfer_journal::FolderRecords::new(operation_id),
            network: true,
            policy: super::Policy::default(),
        };

        for partial in [b"".as_slice(), b"abc".as_slice(), b"abcdef".as_slice()] {
            fs::write(&destination, partial).unwrap();
            let copied = copy_file_attempt(&source, &destination, Partial::Compare, &ctx, 0, 2, 6)
                .expect("empty, partial and complete operation-owned files should resume");
            assert_eq!(copied, 6);
            assert_eq!(fs::read(&destination).unwrap(), b"abcdef");
        }
        fs::write(&source, b"").unwrap();
        fs::write(&destination, b"").unwrap();
        assert_eq!(
            copy_file_attempt(&source, &destination, Partial::Compare, &ctx, 0, 2, 0).unwrap(),
            0
        );

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A partial file whose bytes are in doubt is emptied and written again.
    /// Continued at its length, as a partial left by a failed read is, the
    /// attempt would write nothing and keep the wrong bytes.
    #[test]
    fn copy_file_attempt_writes_a_distrusted_partial_again_from_the_first_byte() {
        let src_dir = unique_temp_path("distrust_src");
        let dst_dir = unique_temp_path("distrust_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("data.bin");
        let destination = dst_dir.join("data.bin.partial");
        fs::write(&source, b"abcdef").unwrap();

        let operation_id = "op_distrust_test";
        let total_bytes = Arc::new(AtomicU64::new(6));
        let total_files = Arc::new(AtomicU64::new(1));
        let completed_files = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let emit = |_| {};
        let progress = ProgressContext {
            emit: &emit,
            operation_id,
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total_bytes,
            total_files: &total_files,
            completed_files: &completed_files,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let ctx = CopyContext {
            progress: &progress,
            operation_id,
            records: &crate::transfer_journal::FolderRecords::new(operation_id),
            network: true,
            policy: super::Policy {
                check_mode: super::tuning::CheckMode::Checksum,
                ..super::Policy::default()
            },
        };

        // Full length, wrong bytes: what a failed checksum leaves behind.
        fs::write(&destination, b"abcXYZ").unwrap();
        let continued = copy_file_attempt(&source, &destination, Partial::Continue, &ctx, 0, 2, 6)
            .expect_err("a partial continued at its full length keeps its wrong bytes");
        assert!(
            continued.restart,
            "a checksum mismatch must ask for a new copy: {continued}"
        );
        assert!(continued.retryable(), "{continued}");

        let copied = copy_file_attempt(&source, &destination, Partial::Discard, &ctx, 0, 2, 6)
            .expect("a distrusted partial is written again");
        assert_eq!(copied, 6);
        assert_eq!(fs::read(&destination).unwrap(), b"abcdef");

        // Shorter than the source.
        fs::write(&destination, b"zz").unwrap();
        copy_file_attempt(&source, &destination, Partial::Discard, &ctx, 0, 2, 6).unwrap();
        assert_eq!(fs::read(&destination).unwrap(), b"abcdef");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A failed write leaves the destination's bytes in doubt; a failed read
    /// of the source says nothing about them.
    #[test]
    fn a_failed_write_asks_for_a_new_copy_and_a_failed_read_does_not() {
        use std::io::{self, Read, Write};

        struct FailingWriter;
        impl Write for FailingWriter {
            fn write(&mut self, _: &[u8]) -> io::Result<usize> {
                Err(io::Error::from(io::ErrorKind::TimedOut))
            }
            fn flush(&mut self) -> io::Result<()> {
                Ok(())
            }
        }
        struct FailingFlush(Vec<u8>);
        impl Write for FailingFlush {
            fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
                self.0.extend_from_slice(bytes);
                Ok(bytes.len())
            }
            fn flush(&mut self) -> io::Result<()> {
                Err(io::Error::from(io::ErrorKind::TimedOut))
            }
        }
        struct FailingReader;
        impl Read for FailingReader {
            fn read(&mut self, _: &mut [u8]) -> io::Result<usize> {
                Err(io::Error::from(io::ErrorKind::TimedOut))
            }
        }

        let operation_id = "op_restart_mark_test";
        let total_bytes = Arc::new(AtomicU64::new(6));
        let total_files = Arc::new(AtomicU64::new(1));
        let completed_files = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let emit = |_| {};
        let progress = ProgressContext {
            emit: &emit,
            operation_id,
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total_bytes,
            total_files: &total_files,
            completed_files: &completed_files,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let ctx = CopyContext {
            progress: &progress,
            operation_id,
            records: &crate::transfer_journal::FolderRecords::new(operation_id),
            network: true,
            policy: super::Policy::default(),
        };
        let src = std::path::Path::new("source.bin");
        let dst = std::path::Path::new("destination.bin");
        let copy = |reader: &mut dyn Read, writer: &mut dyn Write| {
            super::execute::copy_file_stream(reader, writer, src, dst, &ctx, 0, 0, 6, 2)
        };

        let write = copy(&mut &b"abcdef"[..], &mut FailingWriter).unwrap_err();
        assert!(write.restart, "{write}");
        assert!(write.retryable(), "{write}");

        let flush = copy(&mut &b"abcdef"[..], &mut FailingFlush(Vec::new())).unwrap_err();
        assert!(flush.restart, "{flush}");

        let read = copy(&mut FailingReader, &mut Vec::new()).unwrap_err();
        assert!(!read.restart, "{read}");
        assert!(read.retryable(), "{read}");
    }

    fn copy_with_one_corrupted_attempt(name: &str, read_only_source: bool) {
        let src_dir = unique_temp_path(&format!("{name}_src"));
        let dst_dir = unique_temp_path(&format!("{name}_dst"));
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("data.bin");
        let content: Vec<u8> = (0..300_000u32).map(|n| (n % 251) as u8).collect();
        fs::write(&source, &content).unwrap();
        if read_only_source {
            let mut permissions = fs::metadata(&source).unwrap().permissions();
            permissions.set_readonly(true);
            fs::set_permissions(&source, permissions).unwrap();
        }
        let destination = dst_dir.join("data.bin");
        super::execute::test_faults::corrupt_once_under(&dst_dir);

        let result = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            format!("op_{name}"),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                check_mode: super::tuning::CheckMode::Checksum,
                retry_sleep_ms: 10,
                ..super::tuning::Policy::default()
            },
        );

        assert!(
            !super::execute::test_faults::pending_under(&dst_dir),
            "the first attempt's bytes were never changed, so the test proved nothing"
        );
        result.expect("the attempt after a checksum mismatch copies the file again");
        assert_eq!(fs::read(&destination).unwrap(), content);
        let leftovers: Vec<_> = fs::read_dir(&dst_dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name())
            .filter(|name| name != "data.bin")
            .collect();
        assert!(leftovers.is_empty(), "{leftovers:?}");

        for path in [&source, &destination] {
            let mut permissions = fs::metadata(path).unwrap().permissions();
            #[allow(clippy::permissions_set_readonly_false)]
            permissions.set_readonly(false);
            let _ = fs::set_permissions(path, permissions);
        }
        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A retry after a checksum mismatch used to continue the partial file at
    /// its full length. It wrote nothing, verified the same wrong bytes, and
    /// failed again until the attempts ran out.
    #[test]
    fn a_checksum_mismatch_is_followed_by_a_complete_new_copy() {
        copy_with_one_corrupted_attempt("checksum_retry", false);
    }

    /// Checksum mode reads a copy back to verify it, which takes minutes for
    /// a large file on a hard disk or a share. Cancel used to be seen only
    /// once the whole file was read; the read back now stops at its next
    /// piece, and the file is reported as cancelled, not as one that could
    /// not be verified.
    #[test]
    fn cancel_stops_the_read_back_of_a_checksum_copy() {
        use sumafile_transfer::ops::{Counter, Op};
        const CHUNK: usize = sumafile_transfer::staging::VERIFY_CHUNK;
        let src_dir = unique_temp_path("verify_cancel_src");
        let dst_dir = unique_temp_path("verify_cancel_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        // Read back as past the Windows cache, where each piece is counted.
        sumafile_transfer::direct_io::seam::allow_under(&dst_dir);
        let source = src_dir.join("large.bin");
        let content: Vec<u8> = (0..8 * CHUNK).map(|n| (n % 251) as u8).collect();
        fs::write(&source, &content).unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let reads = Arc::new(Counter::under(&dst_dir));
        let read_back = Arc::new(Mutex::new(None::<PathBuf>));
        {
            let (cancel, reads, read_back) = (cancel.clone(), reads.clone(), read_back.clone());
            super::execute::test_faults::before_verifying_under(&dst_dir, move |written| {
                cancel.store(true, Ordering::Relaxed);
                // The pass hands the user's cancel on to the threads that
                // copy when it next looks, which a long read back outlasts.
                let deadline = Instant::now() + std::time::Duration::from_secs(10);
                while !sumafile_transfer::task::cancelled() && Instant::now() < deadline {
                    std::thread::sleep(std::time::Duration::from_millis(5));
                }
                reads.reset();
                *read_back.lock().unwrap() = Some(written.to_path_buf());
            });
        }

        let error = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_verify_cancel".to_string(),
            cancel,
            &|_| {},
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                check_mode: super::tuning::CheckMode::Checksum,
                retry_sleep_ms: 10,
                ..super::tuning::Policy::default()
            },
        )
        .expect_err("a cancelled copy does not complete");

        assert!(
            read_back.lock().unwrap().is_some(),
            "the copy was never verified, so the test proved nothing"
        );
        assert_eq!(error.outcome.status, "cancelled", "{}", error.message);
        // Waiting to be copied again. A cancelled pass lists no failures,
        // so this is what says the copy was not taken for settled. The read
        // back here fails as one to be tried again; that a cancel is not
        // reported as a failure of the source's hash, which is not tried
        // again, is pinned by `a_cancelled_read_back_is_a_cancellation`.
        assert_eq!(
            error.outcome.pending,
            vec![source.to_string_lossy().to_string()]
        );
        assert_eq!(
            reads.counts().get(Op::Read),
            0,
            "the copy was read back after the task was cancelled"
        );
        assert!(!dst_dir.join("large.bin").exists());

        drop(reads);
        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// Once the copy of a moved file has its name, the move is finished:
    /// the source is checked one last time and deleted, and Cancel does not
    /// stop that. A Checksum-mode move hashes the source again there, and a
    /// cancel during that read left both files in place, reported neither
    /// as moved nor as failed nor as waiting.
    #[test]
    fn cancel_after_a_checksum_move_names_its_copy_still_deletes_the_source() {
        const CHUNK: usize = sumafile_transfer::staging::VERIFY_CHUNK;
        let src_dir = unique_temp_path("retire_cancel_src");
        let dst_dir = unique_temp_path("retire_cancel_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("large.bin");
        let content: Vec<u8> = (0..8 * CHUNK).map(|n| (n % 251) as u8).collect();
        fs::write(&source, &content).unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let retired = Arc::new(AtomicBool::new(false));
        {
            let (cancel, retired) = (cancel.clone(), retired.clone());
            super::execute::test_faults::before_retiring_under(&src_dir, move |_| {
                cancel.store(true, Ordering::Relaxed);
                // Wait for the pass to hand the cancel on to this thread.
                let deadline = Instant::now() + std::time::Duration::from_secs(10);
                while !sumafile_transfer::task::cancelled() && Instant::now() < deadline {
                    std::thread::sleep(std::time::Duration::from_millis(5));
                }
                retired.store(true, Ordering::Relaxed);
            });
        }

        super::crash::declare_other_volume(&dst_dir);
        let outcome = super::transfer_with_policy_blocking(
            "move",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().to_string(),
            "op_retire_cancel".to_string(),
            cancel,
            &|_| {},
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                check_mode: super::tuning::CheckMode::Checksum,
                retry_sleep_ms: 10,
                ..super::tuning::Policy::default()
            },
        );

        assert!(
            retired.load(Ordering::Relaxed),
            "the source was never deleted, so the test proved nothing"
        );
        let committed = match &outcome {
            Ok(results) => results.len(),
            Err(error) => error.outcome.committed.len(),
        };
        assert_eq!(committed, 1, "{outcome:?}");
        assert!(!source.exists(), "the moved file's source was kept");
        assert_eq!(fs::read(dst_dir.join("large.bin")).unwrap(), content);

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// The copy of a read-only file became read-only before it was verified,
    /// so the attempt after a mismatch could not open it for writing.
    #[test]
    fn a_checksum_mismatch_on_a_read_only_file_is_followed_by_a_new_copy() {
        copy_with_one_corrupted_attempt("checksum_retry_read_only", true);
    }

    #[cfg(windows)]
    #[test]
    fn storage_pressure_recovers_or_cancels_files_folders_and_moves() {
        use std::os::windows::fs::OpenOptionsExt;
        for directory in [false, true] {
            for moving in [false, true] {
                for cancelling in [false, true] {
                    let root = unique_temp_path("storage_pressure");
                    let src_root = root.join("src");
                    let dst_root = root.join("dst");
                    fs::create_dir_all(&src_root).unwrap();
                    fs::create_dir_all(&dst_root).unwrap();
                    let source = src_root.join(if directory { "album" } else { "photo.bin" });
                    let source_file = if directory {
                        fs::create_dir(&source).unwrap();
                        source.join("photo.bin")
                    } else {
                        source.clone()
                    };
                    let bytes: Vec<u8> = (0..65539).map(|n| (n % 251) as u8).collect();
                    fs::write(&source_file, &bytes).unwrap();
                    let operation_id = super::generate_transfer_operation_id();
                    let target = dst_root.join(source.file_name().unwrap());
                    let final_file = if directory {
                        target.join("photo.bin")
                    } else {
                        target.clone()
                    };
                    let staged =
                        crate::transfer_staging::staging_path_for(&final_file, &operation_id)
                            .unwrap();
                    if directory {
                        fs::create_dir_all(&target).unwrap();
                    }
                    fs::write(&final_file, b"original").unwrap();
                    // Lock the final destination, not an unowned temporary file.
                    let held = Mutex::new(Some(
                        fs::OpenOptions::new()
                            .read(true)
                            .share_mode(1)
                            .open(&final_file)
                            .unwrap(),
                    ));
                    let cancel = Arc::new(AtomicBool::new(false));
                    let waiting = AtomicBool::new(false);
                    let emit = |_: super::ProgressUpdate| {};
                    let tuning = |update: super::TuningUpdate| {
                        if update.explanation.starts_with("Retrying failed I/O") {
                            waiting.store(true, Ordering::Relaxed);
                            held.lock().unwrap().take();
                            assert_eq!(update.concurrency, 4);
                            if cancelling {
                                cancel.store(true, Ordering::Relaxed);
                            }
                        }
                    };
                    let result = super::transfer_with_policy_blocking(
                        if moving { "move" } else { "copy" },
                        super::Request::Selection {
                            sources: vec![source.to_string_lossy().into_owned()],
                            conflict_action: "replace".into(),
                        },
                        dst_root.to_string_lossy().into_owned(),
                        operation_id,
                        cancel.clone(),
                        &emit,
                        &tuning,
                        &|| super::Policy {
                            mode: super::tuning::Mode::Manual,
                            manual_concurrency: 4,
                            ..super::Policy::default()
                        },
                    );
                    assert!(
                        waiting.load(Ordering::Relaxed),
                        "No storage wait was reported"
                    );
                    if cancelling {
                        assert!(cancel.load(Ordering::Relaxed));
                        assert_eq!(result.unwrap_err().outcome.status, "cancelled");
                        assert_eq!(fs::read(&source_file).unwrap(), bytes);
                        assert_eq!(fs::read(&final_file).unwrap(), b"original");
                    } else {
                        result.unwrap();
                        let final_file = if directory {
                            target.join("photo.bin")
                        } else {
                            target.clone()
                        };
                        assert_eq!(fs::read(final_file).unwrap(), bytes);
                        assert_eq!(source.exists(), !moving);
                    }
                    assert!(!staged.exists());
                    fs::remove_dir_all(&root).unwrap();
                }
            }
        }
    }

    #[test]
    fn directory_copy_recovers_recorded_interruption_without_trusting_completed_names() {
        let src_root = unique_temp_path("resume_dir_src");
        let dst_root = unique_temp_path("resume_dir_dst");
        let source = src_root.join("Album");
        let final_destination = dst_root.join("Album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        let existing_source = source.join("one.txt");
        let missing_source = source.join("two.txt");
        fs::write(&existing_source, b"one").unwrap();
        fs::write(&missing_source, b"two").unwrap();

        let operation_id = "op_resume_dir_test";
        let staging =
            crate::transfer_staging::staging_path_for(&final_destination, operation_id).unwrap();
        fs::create_dir_all(&staging).unwrap();
        let lease = crate::transfer_journal::StagingLease::record_created(
            &source.to_string_lossy(),
            &final_destination,
            &staging,
        )
        .unwrap();
        let staged_existing = staging.join("one.txt");
        fs::copy(&existing_source, &staged_existing).unwrap();
        simplefile_core::file_ops::preserve_basic_metadata(&existing_source, &staged_existing)
            .unwrap();
        let staged_existing_modified = fs::metadata(&staged_existing).unwrap().modified().unwrap();
        drop(lease); // Simulate an interrupted process.
        let cancel = Arc::new(AtomicBool::new(false));

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            operation_id.to_string(),
            "error".to_string(),
            cancel,
            &|_| {},
        )
        .expect("recorded abandoned staging should be cleaned and copied afresh");

        assert_eq!(result.len(), 1);
        assert_eq!(fs::read(final_destination.join("one.txt")).unwrap(), b"one");
        assert_eq!(fs::read(final_destination.join("two.txt")).unwrap(), b"two");
        assert!(!staging.exists());
        assert_eq!(
            fs::metadata(final_destination.join("one.txt"))
                .unwrap()
                .modified()
                .unwrap(),
            staged_existing_modified
        );

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn new_directories_are_never_built_in_a_hidden_staging_folder() {
        let root = unique_temp_path("no_staged_dirs");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(source.join("one/two/three")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let file = source.join("one/two/three/file.bin");
        fs::write(&file, vec![7u8; 64 * 1024]).unwrap();
        let final_destination = destination.join("source");
        let staged_dirs = |dir: &std::path::Path| -> Vec<String> {
            staging_artifacts_in(dir)
                .into_iter()
                .filter(|name| dir.join(name).is_dir())
                .collect()
        };

        transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            destination.to_string_lossy().to_string(),
            "op_no_staged_dirs".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                let staged = staged_dirs(&destination);
                assert!(staged.is_empty(), "staged folder: {staged:?}");
                if update.status == "finalizing" {
                    assert!(final_destination.join("one/two/three").is_dir());
                }
            },
        )
        .unwrap();

        assert_eq!(
            fs::read(final_destination.join("one/two/three/file.bin"))
                .unwrap()
                .len(),
            64 * 1024
        );
        assert!(staging_artifacts_in(&destination).is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// A failure inside a new folder names the path the file was headed for,
    /// so a targeted retry writes it where the user expects it.
    #[test]
    fn failure_inside_a_new_directory_reports_its_final_destination() {
        let root = unique_temp_path("failure_final_destination");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(source.join("nested")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(source.join("nested").join("good.txt"), b"good").unwrap();
        // This one file fails for good once it is written.
        let failing = "fails-op_failure_final_destination.txt";
        super::execute::test_faults::fail_files_named(failing);
        fs::write(source.join("nested").join(failing), b"fails").unwrap();
        let expected = destination.join("source").join("nested").join(failing);

        let error = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            destination.to_string_lossy().to_string(),
            "op_failure_final_destination".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("one file fails");

        let failed: Vec<_> = error
            .outcome
            .failed
            .iter()
            .map(|failure| failure.destination.clone())
            .collect();
        assert_eq!(failed, vec![expected.to_string_lossy().to_string()]);
        assert_eq!(
            fs::read(destination.join("source").join("nested").join("good.txt")).unwrap(),
            b"good"
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn same_volume_directory_move_is_one_rename() {
        let src_root = unique_temp_path("dir_rename_src");
        let dst_root = unique_temp_path("dir_rename_dst");
        let source = src_root.join("Movie");
        let final_destination = dst_root.join("Movie");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        fs::write(source.join("feature.mkv"), b"feature").unwrap();
        let operation_id = "op_dir_rename_test";
        let staging = staging_path_for(&final_destination, operation_id).unwrap();
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();

        let result = transfer_with_progress_blocking(
            "move",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            operation_id.to_string(),
            "keep-both".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| updates_target.lock().unwrap().push(update),
        )
        .expect("same-volume directory move renames");

        assert_eq!(result.len(), 1);
        assert_eq!(result[0].destination, final_destination.to_string_lossy());
        assert!(!source.exists());
        assert!(!staging.exists());
        assert_eq!(
            fs::read(final_destination.join("feature.mkv")).unwrap(),
            b"feature"
        );
        assert!(updates
            .lock()
            .unwrap()
            .iter()
            .any(|update| update.status == "completed"));

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    /// A program that holds a file and lets others rename or delete it, but
    /// not read it, does not stop a same-drive move: the rename is the move.
    /// Opening the renamed file afterwards reported it as failed.
    #[cfg(windows)]
    #[test]
    fn a_file_that_can_be_renamed_but_not_read_is_moved_by_rename() {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_DELETE: u32 = 0x0000_0004;

        let src_dir = unique_temp_path("rename_held_src");
        let dst_dir = unique_temp_path("rename_held_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("held.bin");
        fs::write(&source, b"held").unwrap();
        let holder = fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_DELETE)
            .open(&source)
            .unwrap();

        let results = transfer_with_progress_blocking(
            "move",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_rename_held_file".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect("the file was renamed, so it was moved");

        assert_eq!(results.len(), 1);
        assert_eq!(
            results[0].destination,
            dst_dir.join("held.bin").to_string_lossy()
        );
        assert!(!source.exists());
        drop(holder);
        assert_eq!(fs::read(dst_dir.join("held.bin")).unwrap(), b"held");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A file that another program holds open cannot be renamed, and could
    /// not be deleted after a copy either. A same-drive move of it used to
    /// copy the whole file, fail to delete the source, and leave both.
    #[cfg(windows)]
    #[test]
    fn a_same_drive_move_of_a_file_in_use_reports_it_busy_without_copying_it() {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ: u32 = 0x0000_0001;

        let src_dir = unique_temp_path("rename_busy_src");
        let dst_dir = unique_temp_path("rename_busy_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("open-elsewhere.bin");
        fs::write(&source, b"in use").unwrap();
        // Others may read the file; nobody may rename or delete it.
        let holder = fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(&source)
            .unwrap();

        let error = transfer_with_progress_blocking(
            "move",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_rename_busy_file".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("a file in use cannot be moved");

        assert_eq!(error.outcome.failed.len(), 1);
        assert_eq!(error.outcome.failed[0].source, source.to_string_lossy());
        assert_eq!(error.outcome.failed[0].kind, "error");
        assert!(
            !error.message.contains("Copied but failed to delete source"),
            "{}",
            error.message
        );
        assert!(
            !dst_dir.join("open-elsewhere.bin").exists(),
            "the file was copied although its source could not be removed"
        );
        assert!(staging_artifacts_in(&dst_dir).is_empty());
        drop(holder);
        assert_eq!(fs::read(&source).unwrap(), b"in use");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A folder moved on one drive with a file in it held open: the folder's
    /// rename is refused, and each file is then renamed on its own. The held
    /// file is reported, the rest moves, and nothing is said of free space,
    /// which renames do not need.
    #[cfg(windows)]
    #[test]
    fn a_same_drive_folder_move_with_a_file_in_use_moves_the_rest_by_renaming() {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ: u32 = 0x0000_0001;

        let src_dir = unique_temp_path("rename_folder_busy_src");
        let dst_dir = unique_temp_path("rename_folder_busy_dst");
        let video = src_dir.join("Video");
        fs::create_dir_all(&video).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        fs::write(video.join("open.bin"), b"in use").unwrap();
        fs::write(video.join("other.bin"), b"free").unwrap();
        let holder = fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(video.join("open.bin"))
            .unwrap();

        let error = transfer_with_progress_blocking(
            "move",
            vec![video.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_rename_folder_busy".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("the file in use cannot be moved");

        drop(holder);
        assert_eq!(error.outcome.failed.len(), 1, "{:?}", error.outcome.failed);
        assert!(
            error.outcome.failed[0].source.ends_with("open.bin"),
            "{:?}",
            error.outcome.failed
        );
        assert!(
            !error.message.to_lowercase().contains("space"),
            "{}",
            error.message
        );
        assert_eq!(
            fs::read(dst_dir.join("Video").join("other.bin")).unwrap(),
            b"free"
        );
        assert!(!video.join("other.bin").exists());
        assert_eq!(fs::read(video.join("open.bin")).unwrap(), b"in use");
        assert!(staging_artifacts_in(&dst_dir.join("Video")).is_empty());

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// With one file at a time nothing is in flight between two files. That
    /// used to force a tuning update after every file: one event, serialized
    /// and sent to the window, per copied file.
    #[test]
    fn one_file_at_a_time_does_not_send_a_tuning_update_for_every_file() {
        let src_root = unique_temp_path("tuning_flood_src");
        let dst_root = unique_temp_path("tuning_flood_dst");
        let source = src_root.join("batch");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        let files = 400;
        for index in 0..files {
            fs::write(source.join(format!("file-{index:03}.txt")), b"tiny").unwrap();
        }
        let tuning_updates = AtomicU64::new(0);
        let saw_empty_list = AtomicBool::new(false);
        let listed_after_empty = AtomicU64::new(0);
        let unnamed_updates = AtomicU64::new(0);

        let results = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_root.to_string_lossy().to_string(),
            "op_tuning_flood".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                // Once a file is done there is always one to name.
                if update.status == "running"
                    && update.current_files > 0
                    && update.current_item.is_empty()
                {
                    unnamed_updates.fetch_add(1, Ordering::Relaxed);
                }
            },
            &|update| {
                tuning_updates.fetch_add(1, Ordering::Relaxed);
                if update.active_files.is_empty() {
                    saw_empty_list.store(true, Ordering::Relaxed);
                } else if saw_empty_list.load(Ordering::Relaxed) {
                    listed_after_empty.fetch_add(1, Ordering::Relaxed);
                }
            },
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                flush_on_close: false,
                ..super::tuning::Policy::default()
            },
        )
        .expect("the folder copies");

        assert_eq!(results.len(), 1);
        assert_eq!(fs::read_dir(dst_root.join("batch")).unwrap().count(), files);
        let sent = tuning_updates.load(Ordering::Relaxed);
        assert!(sent >= 1, "the final state is always shown");
        // Updates are spaced 200 ms apart; this copy would have to take
        // forty seconds to send this many.
        assert!(
            sent <= (files / 2) as u64,
            "{sent} tuning updates for {files} files"
        );
        // Between two files nothing is in flight. An update then named no
        // file (the window showed "Preparing transfer") and listed no file
        // (Details lost every row); only the final updates list none.
        assert_eq!(unnamed_updates.load(Ordering::Relaxed), 0);
        assert!(saw_empty_list.load(Ordering::Relaxed), "the end is shown");
        assert_eq!(listed_after_empty.load(Ordering::Relaxed), 0);

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    /// Details is emptied only once no file has been in flight for half a
    /// second (a slow scan). A copy of one file at a time that ran longer
    /// than that in all emptied it in the middle: the time was counted from
    /// the first moment between two files, not from the last file.
    #[test]
    fn a_long_copy_of_one_file_at_a_time_keeps_its_file_in_details() {
        let src_root = unique_temp_path("details_kept_src");
        let dst_root = unique_temp_path("details_kept_dst");
        let source = src_root.join("batch");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        let files = 40;
        for index in 0..files {
            fs::write(source.join(format!("file-{index:02}.txt")), b"tiny").unwrap();
            // Each file takes a while to get its name: the copy runs well
            // past half a second whatever the machine.
            super::execute::test_faults::before_naming_under(&dst_root, |_| {
                std::thread::sleep(std::time::Duration::from_millis(25));
            });
        }
        let copied = dst_root.join("batch");
        let saw_empty_list = AtomicBool::new(false);
        // Files that had their names when Details was told no file is in
        // flight, each time it was told before the last one had its name.
        let emptied_at = Mutex::new(Vec::new());

        super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_root.to_string_lossy().to_string(),
            "op_details_kept".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|update| {
                if update.active_files.is_empty() {
                    saw_empty_list.store(true, Ordering::Relaxed);
                    let named = fs::read_dir(&copied).map_or(0, |entries| {
                        entries
                            .filter_map(Result::ok)
                            .filter(|entry| {
                                entry.file_name().to_string_lossy().starts_with("file-")
                            })
                            .count()
                    });
                    if named < files {
                        emptied_at.lock().unwrap().push(named);
                    }
                }
            },
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                flush_on_close: false,
                ..super::tuning::Policy::default()
            },
        )
        .expect("the folder copies");

        assert_eq!(fs::read_dir(dst_root.join("batch")).unwrap().count(), files);
        assert!(saw_empty_list.load(Ordering::Relaxed), "the end is shown");
        assert_eq!(
            *emptied_at.lock().unwrap(),
            Vec::<usize>::new(),
            "Details was emptied with this many of {files} files copied"
        );

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn cancelled_directory_copy_keeps_the_files_already_copied() {
        let src_root = unique_temp_path("cancel_keeps_src");
        let dst_root = unique_temp_path("cancel_keeps_dst");
        let source = src_root.join("Album");
        let final_destination = dst_root.join("Album");
        fs::create_dir_all(source.join("disc")).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        for index in 0..24u8 {
            fs::write(
                source.join("disc").join(format!("{index:02}.bin")),
                vec![index; 64 * 1024],
            )
            .unwrap();
        }
        let cancel = Arc::new(AtomicBool::new(false));
        let cancel_for_emit = cancel.clone();
        let saw_cancelled = AtomicBool::new(false);

        let result = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![source.to_string_lossy().to_string()],
                conflict_action: "error".to_string(),
            },
            dst_root.to_string_lossy().to_string(),
            "op_cancel_keeps_test".to_string(),
            cancel,
            &|update| {
                if update.current_files >= 1 {
                    cancel_for_emit.store(true, Ordering::Relaxed);
                }
                if update.status == "cancelled" {
                    saw_cancelled.store(true, Ordering::Relaxed);
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                ..super::tuning::Policy::default()
            },
        )
        .expect_err("cancelled directory copy must return its terminal outcome");

        assert_eq!(result.outcome.status, "cancelled");
        assert!(saw_cancelled.load(Ordering::Relaxed));
        // Pending for Retry, with a receipt for only the individual files Undo owns.
        assert!(result
            .outcome
            .pending
            .contains(&source.to_string_lossy().into_owned()));
        let changes = result.outcome.committed[0].changes.as_ref().unwrap();
        let kept: Vec<_> = fs::read_dir(final_destination.join("disc"))
            .expect("the partly copied folder stays under its final name")
            .flatten()
            .map(|entry| entry.file_name().to_string_lossy().into_owned())
            .collect();
        assert!(!kept.is_empty(), "no copied file survived the cancellation");
        assert_eq!(changes.files.len(), kept.len());
        for name in &kept {
            assert!(changes.files.contains(
                &std::path::Path::new("disc")
                    .join(name)
                    .to_string_lossy()
                    .into_owned()
            ));
        }
        for name in &kept {
            // Whole files only: an interrupted partial is not left behind.
            assert!(!name.contains("sumafile-partial"), "left over: {name}");
            let index: u8 = name.trim_end_matches(".bin").parse().unwrap();
            assert_eq!(
                fs::read(final_destination.join("disc").join(name)).unwrap(),
                vec![index; 64 * 1024]
            );
        }
        assert!(staging_artifacts_in(&dst_root).is_empty());
        assert_eq!(fs::read_dir(source.join("disc")).unwrap().count(), 24);

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    fn retry_items(
        operation: &'static str,
        items: Vec<super::TransferItem>,
        destination: &std::path::Path,
    ) -> Result<Vec<super::TransferResult>, super::TransferBatchError> {
        super::transfer_with_policy_blocking(
            operation,
            super::Request::Items(items),
            destination.to_string_lossy().into(),
            super::generate_transfer_operation_id(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|_| {},
            &super::tuning::Policy::default,
        )
    }

    /// A retried folder headed into itself is refused before anything is
    /// created: the folder its destination was to go into, inside the source,
    /// used to be created first.
    #[test]
    fn a_retried_folder_into_itself_is_refused_without_creating_anything() {
        let root = unique_temp_path("retry_into_itself");
        let source = root.join("A");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join("file.txt"), b"file").unwrap();
        let inside = source.join("sub").join("A");

        let error = retry_items("move", vec![retry_item(&source, &inside)], &root)
            .expect_err("a folder cannot go into itself");

        assert!(!source.join("sub").exists(), "{}", error.message);
        assert_eq!(fs::read(source.join("file.txt")).unwrap(), b"file");
        let _ = fs::remove_dir_all(&root);
    }

    fn retry_item(source: &std::path::Path, destination: &std::path::Path) -> super::TransferItem {
        super::TransferItem {
            allow_stream_loss: false,
            source: source.to_string_lossy().into(),
            destination: destination.to_string_lossy().into(),
            action: "error".into(),
        }
    }

    fn retry_item_with(
        source: &std::path::Path,
        destination: &std::path::Path,
        action: &str,
    ) -> super::TransferItem {
        super::TransferItem {
            action: action.into(),
            ..retry_item(source, destination)
        }
    }

    /// A moved file that replaced what was there cannot be undone, and says so
    /// with an empty list of files. It was still moved: the labels kept by
    /// its path follow it. Said by that list alone, a replaced file's labels
    /// stayed behind on a path that no longer exists.
    #[test]
    fn a_move_that_replaced_still_names_the_paths_it_moved() {
        let root = unique_temp_path("moved_replaced");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(source.join("Album")).unwrap();
        fs::create_dir_all(destination.join("Album")).unwrap();
        let loose = source.join("loose.txt");
        fs::write(&loose, b"new").unwrap();
        fs::write(destination.join("loose.txt"), b"old").unwrap();
        fs::write(source.join("Album").join("a.jpg"), b"new a").unwrap();
        fs::write(destination.join("Album").join("a.jpg"), b"old a").unwrap();
        fs::write(source.join("Album").join("b.jpg"), b"new b").unwrap();

        let results = retry_items(
            "move",
            vec![
                retry_item_with(&loose, &destination.join("loose.txt"), "replace"),
                retry_item_with(&source.join("Album"), &destination.join("Album"), "replace"),
            ],
            &destination,
        )
        .expect("both are moved");

        let mut moved: Vec<(PathBuf, PathBuf)> = results
            .iter()
            .flat_map(super::TransferResult::moved_paths)
            .map(|(from, to)| (PathBuf::from(from), PathBuf::from(to)))
            .collect();
        moved.sort();
        assert_eq!(
            moved,
            [
                (
                    source.join("Album").join("a.jpg"),
                    destination.join("Album").join("a.jpg")
                ),
                (
                    source.join("Album").join("b.jpg"),
                    destination.join("Album").join("b.jpg")
                ),
                (loose.clone(), destination.join("loose.txt")),
            ]
        );
        // Still not undoable: the app reads `files` for that.
        for result in &results {
            assert!(result
                .changes
                .as_ref()
                .is_some_and(|changes| changes.files.is_empty()));
        }
        fs::remove_dir_all(root).unwrap();
    }

    /// One retried item whose source is gone used to fail the whole retry
    /// before anything was transferred, with no failure reported per item.
    #[test]
    fn retry_fails_an_item_whose_source_is_gone_and_transfers_the_others() {
        let root = unique_temp_path("retry_vanished_source");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(source.join("present.txt"), b"present").unwrap();

        let error = retry_items(
            "copy",
            vec![
                retry_item(&source.join("gone.txt"), &destination.join("gone.txt")),
                retry_item(
                    &source.join("present.txt"),
                    &destination.join("present.txt"),
                ),
            ],
            &destination,
        )
        .expect_err("the item whose source is gone is a failure");

        assert_eq!(
            fs::read(destination.join("present.txt")).unwrap(),
            b"present"
        );
        assert_eq!(error.outcome.committed.len(), 1, "{:?}", error.outcome);
        assert_eq!(error.outcome.failed.len(), 1, "{:?}", error.outcome);
        let failure = &error.outcome.failed[0];
        assert!(failure.source.ends_with("gone.txt"), "{failure:?}");
        assert!(failure.destination.ends_with("gone.txt"), "{failure:?}");
        assert_eq!(failure.kind, "error", "{failure:?}");
        fs::remove_dir_all(root).unwrap();
    }

    /// Two items answered with Replace for one destination: the second
    /// replaced what the first had just put there. In a move the first file
    /// was then gone from both places.
    #[test]
    fn retry_refuses_a_second_item_for_a_destination_another_item_has() {
        let root = unique_temp_path("retry_same_destination");
        let destination = root.join("destination");
        fs::create_dir_all(root.join("a")).unwrap();
        fs::create_dir_all(root.join("b")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(root.join("a").join("x.txt"), b"from a").unwrap();
        fs::write(root.join("b").join("x.txt"), b"from b").unwrap();
        fs::write(destination.join("x.txt"), b"old").unwrap();

        let error = retry_items(
            "move",
            vec![
                retry_item_with(
                    &root.join("a").join("x.txt"),
                    &destination.join("x.txt"),
                    "replace",
                ),
                retry_item_with(
                    &root.join("b").join("x.txt"),
                    &destination.join("x.txt"),
                    "replace",
                ),
            ],
            &destination,
        )
        .expect_err("the second item for the same destination is refused");

        assert_eq!(fs::read(destination.join("x.txt")).unwrap(), b"from a");
        assert!(!root.join("a").join("x.txt").exists());
        assert_eq!(
            fs::read(root.join("b").join("x.txt")).unwrap(),
            b"from b",
            "the refused item's source must stay"
        );
        assert_eq!(error.outcome.failed.len(), 1, "{:?}", error.outcome);
        let failure = &error.outcome.failed[0];
        assert!(failure.is_conflict(), "{failure:?}");
        assert!(
            failure
                .error
                .contains("multiple sources would replace the same destination"),
            "{failure:?}"
        );
        assert!(
            failure.source.ends_with("x.txt") && failure.source.contains("b"),
            "{failure:?}"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// "Keep both" for two items with one destination gives each its own name.
    #[test]
    fn retry_gives_a_second_keep_both_item_a_name_of_its_own() {
        let root = unique_temp_path("retry_keep_both_twice");
        let destination = root.join("destination");
        fs::create_dir_all(root.join("a")).unwrap();
        fs::create_dir_all(root.join("b")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(root.join("a").join("x.txt"), b"from a").unwrap();
        fs::write(root.join("b").join("x.txt"), b"from b").unwrap();

        let results = retry_items(
            "copy",
            vec![
                retry_item_with(
                    &root.join("a").join("x.txt"),
                    &destination.join("x.txt"),
                    "keep-both",
                ),
                retry_item_with(
                    &root.join("b").join("x.txt"),
                    &destination.join("x.txt"),
                    "keep-both",
                ),
            ],
            &destination,
        )
        .expect("both items are copied");

        assert_eq!(results.len(), 2, "{results:?}");
        assert_ne!(results[0].destination, results[1].destination);
        let mut contents: Vec<Vec<u8>> = results
            .iter()
            .map(|result| fs::read(&result.destination).unwrap())
            .collect();
        contents.sort();
        assert_eq!(contents, vec![b"from a".to_vec(), b"from b".to_vec()]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A second item with Skip for a destination another item has is left
    /// where it is and reported as skipped.
    #[test]
    fn retry_skips_a_second_skip_item_for_a_destination_another_item_has() {
        let root = unique_temp_path("retry_skip_twice");
        let destination = root.join("destination");
        fs::create_dir_all(root.join("a")).unwrap();
        fs::create_dir_all(root.join("b")).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(root.join("a").join("x.txt"), b"from a").unwrap();
        fs::write(root.join("b").join("x.txt"), b"from b").unwrap();

        let results = retry_items(
            "move",
            vec![
                retry_item(&root.join("a").join("x.txt"), &destination.join("x.txt")),
                retry_item_with(
                    &root.join("b").join("x.txt"),
                    &destination.join("x.txt"),
                    "skip",
                ),
            ],
            &destination,
        )
        .expect("a skipped item is not a failure");

        assert_eq!(results.len(), 1, "{results:?}");
        assert_eq!(fs::read(destination.join("x.txt")).unwrap(), b"from a");
        assert_eq!(fs::read(root.join("b").join("x.txt")).unwrap(), b"from b");
        fs::remove_dir_all(root).unwrap();
    }

    /// A move within one drive replaces a file by two renames, recorded so
    /// that a stop between them can be recovered. A swap that ran to its end
    /// leaves the file and nothing else: no backup and no record.
    #[test]
    fn a_replacing_move_within_one_drive_leaves_only_the_file() {
        let root = unique_temp_path("swap_leaves_nothing");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(source.join("x.txt"), b"new").unwrap();
        fs::write(destination.join("x.txt"), b"old").unwrap();

        transfer_with_progress_blocking(
            "move",
            vec![source.join("x.txt").to_string_lossy().to_string()],
            destination.to_string_lossy().to_string(),
            "op_swap_leaves_nothing".to_string(),
            "replace".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect("the move replaces the file");

        assert_eq!(fs::read(destination.join("x.txt")).unwrap(), b"new");
        assert!(!source.join("x.txt").exists());
        let names: Vec<_> = fs::read_dir(&destination)
            .unwrap()
            .map(|entry| entry.unwrap().file_name())
            .collect();
        assert_eq!(names, vec![std::ffi::OsString::from("x.txt")]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A failed folder is retried together with failed files: the folder is
    /// walked again and only what is missing at the destination is copied.
    #[test]
    fn retry_accepts_a_directory_and_copies_only_what_is_missing() {
        let root = unique_temp_path("retry_directory");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(source.join("Folder").join("sub")).unwrap();
        fs::create_dir_all(destination.join("Folder")).unwrap();
        fs::write(source.join("Folder").join("a.txt"), b"already there").unwrap();
        fs::write(source.join("Folder").join("b.txt"), b"missing").unwrap();
        fs::write(source.join("Folder").join("sub").join("c.txt"), b"nested").unwrap();
        fs::write(source.join("loose.txt"), b"loose").unwrap();
        let copied = destination.join("Folder").join("a.txt");
        fs::copy(source.join("Folder").join("a.txt"), &copied).unwrap();
        simplefile_core::file_ops::preserve_basic_metadata(
            &source.join("Folder").join("a.txt"),
            &copied,
        )
        .unwrap();

        retry_items(
            "copy",
            vec![
                retry_item(&source.join("Folder"), &destination.join("Folder")),
                retry_item(&source.join("loose.txt"), &destination.join("loose.txt")),
            ],
            &destination,
        )
        .expect("a directory among the retry items must not fail the retry");

        assert_eq!(fs::read(&copied).unwrap(), b"already there");
        assert_eq!(
            fs::read(destination.join("Folder").join("b.txt")).unwrap(),
            b"missing"
        );
        assert_eq!(
            fs::read(destination.join("Folder").join("sub").join("c.txt")).unwrap(),
            b"nested"
        );
        assert_eq!(fs::read(destination.join("loose.txt")).unwrap(), b"loose");
        fs::remove_dir_all(root).unwrap();
    }

    /// A move that copied a file but could not delete its source is finished
    /// by the retry instead of colliding with its own copy.
    #[test]
    fn retry_finishes_a_move_whose_destination_already_holds_the_file() {
        let root = unique_temp_path("retry_identical");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let file = source.join("file.bin");
        fs::write(&file, vec![3u8; 4096]).unwrap();
        let copied = destination.join("file.bin");
        fs::copy(&file, &copied).unwrap();
        simplefile_core::file_ops::preserve_basic_metadata(&file, &copied).unwrap();

        let results = retry_items("move", vec![retry_item(&file, &copied)], &destination)
            .expect("an identical destination is the retried file itself");

        assert_eq!(results.len(), 1);
        assert_eq!(results[0].destination, copied.to_string_lossy());
        assert!(!file.exists(), "the retried move left its source behind");
        assert_eq!(fs::read(&copied).unwrap(), vec![3u8; 4096]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A folder retried after a stopped pass carries the answers the user gave
    /// for its files as items of their own. The folder's walk leaves those
    /// files to their items: walked as retries, a Skipped file whose
    /// destination already held the same bytes had its source deleted.
    #[test]
    fn a_retried_folder_leaves_its_answered_files_to_their_items() {
        let root = unique_temp_path("retry_answered");
        let source = root.join("source").join("Docs");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(destination.join("Docs")).unwrap();
        let skipped = source.join("report.txt");
        fs::write(&skipped, b"same bytes").unwrap();
        let there = destination.join("Docs").join("report.txt");
        fs::write(&there, b"same bytes").unwrap();
        let replaced = source.join("notes.txt");
        fs::write(&replaced, b"new notes").unwrap();
        let old_notes = destination.join("Docs").join("notes.txt");
        fs::write(&old_notes, b"old notes").unwrap();
        let rest = source.join("rest.bin");
        fs::write(&rest, vec![5u8; 4096]).unwrap();

        let results = retry_items(
            "move",
            vec![
                retry_item(&source, &destination.join("Docs")),
                retry_item_with(&skipped, &there, "skip"),
                retry_item_with(&replaced, &old_notes, "replace"),
            ],
            &destination,
        )
        .expect("the folder and its answered files are done");

        assert!(!results.is_empty());
        assert!(skipped.exists(), "a Skipped file's source was deleted");
        assert_eq!(fs::read(&there).unwrap(), b"same bytes");
        assert!(!replaced.exists(), "the replaced file was not moved");
        assert_eq!(fs::read(&old_notes).unwrap(), b"new notes");
        assert!(!rest.exists());
        assert_eq!(
            fs::read(destination.join("Docs").join("rest.bin")).unwrap(),
            vec![5u8; 4096]
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// A file in a retried folder that the destination already holds, the
    /// same bytes, was never transferred by this task: the stopped pass did
    /// not reach it, or it would have been reported. It is a conflict, as it
    /// was in the first pass. Counted as moved, its source was deleted
    /// without a question, and with it the times and streams it had.
    #[test]
    fn a_retried_folder_asks_about_a_file_the_destination_already_had() {
        let root = unique_temp_path("retry_unreached");
        let source = root.join("source").join("Docs");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(destination.join("Docs")).unwrap();
        let unreached = source.join("unreached.txt");
        fs::write(&unreached, b"same bytes").unwrap();
        let there = destination.join("Docs").join("unreached.txt");
        fs::write(&there, b"same bytes").unwrap();

        let error = retry_items(
            "move",
            vec![retry_item(&source, &destination.join("Docs"))],
            &destination,
        )
        .expect_err("the file the destination already had is the user's to answer");

        assert_eq!(error.outcome.failed.len(), 1);
        assert!(error.outcome.failed[0].is_conflict());
        assert_eq!(error.outcome.failed[0].source, unreached.to_string_lossy());
        assert!(
            unreached.exists(),
            "its source was deleted without a question"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// "create-only" is the exact move of a step the app undoes or redoes, and
    /// of an unpack: a folder whose destination is already there is not merged
    /// into it, as a retry's would be, and nothing on either side changes.
    #[test]
    fn create_only_refuses_a_folder_whose_destination_is_there() {
        let root = unique_temp_path("create_only_folder");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(source.join("Scans")).unwrap();
        fs::create_dir_all(destination.join("Scans")).unwrap();
        fs::write(source.join("Scans").join("front.png"), b"front").unwrap();
        fs::write(destination.join("Scans").join("back.png"), b"back").unwrap();

        let error = retry_items(
            "move",
            vec![retry_item_with(
                &source.join("Scans"),
                &destination.join("Scans"),
                "create-only",
            )],
            &destination,
        )
        .expect_err("a folder that is there already is not merged into");

        assert_eq!(error.outcome.failed.len(), 1);
        assert!(error.outcome.failed[0].is_conflict());
        assert!(error.outcome.committed.is_empty());
        assert_eq!(
            fs::read(source.join("Scans").join("front.png")).unwrap(),
            b"front"
        );
        assert!(!destination.join("Scans").join("front.png").exists());
        assert_eq!(
            fs::read(destination.join("Scans").join("back.png")).unwrap(),
            b"back"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// Nor is a file "finished" by deleting its source when the same bytes are
    /// at its destination: under "create-only" that is somebody's file.
    #[test]
    fn create_only_refuses_a_file_whose_destination_holds_the_same_bytes() {
        let root = unique_temp_path("create_only_identical");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let file = source.join("file.bin");
        fs::write(&file, vec![5u8; 4096]).unwrap();
        let copied = destination.join("file.bin");
        fs::copy(&file, &copied).unwrap();
        simplefile_core::file_ops::preserve_basic_metadata(&file, &copied).unwrap();

        let error = retry_items(
            "move",
            vec![retry_item_with(&file, &copied, "create-only")],
            &destination,
        )
        .expect_err("a file that is there already is not taken for the moved one");

        assert_eq!(error.outcome.failed.len(), 1);
        assert!(error.outcome.failed[0].is_conflict());
        assert_eq!(
            fs::read(&file).unwrap(),
            vec![5u8; 4096],
            "the source is kept"
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn retry_still_reports_a_conflict_for_a_different_destination() {
        let root = unique_temp_path("retry_conflict");
        let source = root.join("source");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let file = source.join("file.txt");
        fs::write(&file, b"new content").unwrap();
        let existing = destination.join("file.txt");
        fs::write(&existing, b"someone else's file").unwrap();

        let error = retry_items("copy", vec![retry_item(&file, &existing)], &destination)
            .expect_err("a different file at the destination is a conflict");

        assert_eq!(error.outcome.failed.len(), 1);
        assert!(error.outcome.failed[0].is_conflict());
        assert_eq!(fs::read(&existing).unwrap(), b"someone else's file");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn concurrent_failure_partitions_every_selection_and_preserves_conflicting_data() {
        let source = unique_temp_path("concurrent_failure_src");
        let destination = unique_temp_path("concurrent_failure_dst");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let sources: Vec<_> = (0..8)
            .map(|index| {
                let path = source.join(format!("{index}.bin"));
                fs::write(&path, vec![index as u8; 65536]).unwrap();
                path.to_string_lossy().into_owned()
            })
            .collect();
        let conflict = destination.join("1.bin");
        let error = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: sources.clone(),
                conflict_action: "error".into(),
            },
            destination.to_string_lossy().into(),
            "concurrent-failure".into(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                if update.current_item == "Preparing transfer..." {
                    fs::write(&conflict, b"keep existing").unwrap();
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 3,
                ..super::tuning::Policy::default()
            },
        )
        .expect_err("conflict must fail safely");
        let reported: Vec<_> = error
            .outcome
            .committed
            .iter()
            .map(|item| item.source.clone())
            .chain(error.outcome.failed.iter().map(|item| item.source.clone()))
            .chain(error.outcome.pending.clone())
            .collect();
        assert_eq!(reported.len(), sources.len());
        assert_eq!(
            reported.iter().collect::<std::collections::HashSet<_>>(),
            sources.iter().collect()
        );
        assert_eq!(fs::read(&conflict).unwrap(), b"keep existing");
        for item in error.outcome.committed {
            assert_eq!(
                fs::read(item.source).unwrap(),
                fs::read(item.destination).unwrap()
            );
        }
        assert!(!fs::read_dir(&destination).unwrap().any(|entry| entry
            .unwrap()
            .file_name()
            .to_string_lossy()
            .contains("sumafile-partial")));
        fs::remove_dir_all(&source).unwrap();
        fs::remove_dir_all(&destination).unwrap();
    }

    #[test]
    fn progress_context_throttles_running_but_not_terminal_updates() {
        let total_bytes = Arc::new(AtomicU64::new(100));
        let total_files = Arc::new(AtomicU64::new(1));
        let completed_files = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();
        let emit = |update| updates_target.lock().unwrap().push(update);
        let progress = ProgressContext {
            emit: &emit,
            operation_id: "op_throttle_test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total_bytes,
            total_files: &total_files,
            completed_files: &completed_files,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };

        progress.emit_with_total(1, 100, "first".to_string(), "running", None);
        progress.emit_with_total(100, 100, String::new(), "completed", None);

        let updates = updates.lock().unwrap();
        assert_eq!(updates.len(), 1);
        assert_eq!(updates[0].status, "completed");
    }

    #[test]
    fn destination_created_immediately_before_promotion_is_preserved_unless_replace_authorized() {
        let src_dir = unique_temp_path("atomic_promo_src");
        let dst_dir = unique_temp_path("atomic_promo_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let source = src_dir.join("report.txt");
        let destination = dst_dir.join("report.txt");
        fs::write(&source, b"incoming-content").unwrap();

        // Created by another program in the moment before the copy gets its
        // name, on the copying thread itself. (Written from the progress
        // callback, as this test used to do it, the file raced that thread:
        // on a busy machine the copy had its name first, and the callback
        // then wrote over it.)
        super::execute::test_faults::before_naming_under(&dst_dir, |destination| {
            fs::write(destination, b"concurrent-destination").unwrap();
        });

        let err = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_dir.to_string_lossy().to_string(),
            "op_atomic_no_overwrite".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .expect_err("concurrent destination creation must report conflict");

        assert!(err.message.starts_with("CONFLICT:"));
        assert_eq!(fs::read(&destination).unwrap(), b"concurrent-destination");

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn folder_replacing_existing_file_is_a_type_conflict() {
        for operation in ["copy", "move"] {
            let src_root = unique_temp_path("folder_replace_file_src");
            let dst_root = unique_temp_path("folder_replace_file_dst");
            let source_folder = src_root.join("Item");
            let existing_dest_file = dst_root.join("Item");
            fs::create_dir_all(&source_folder).unwrap();
            fs::create_dir_all(&dst_root).unwrap();
            fs::write(source_folder.join("child.txt"), vec![b'a'; 256 * 1024]).unwrap();
            fs::write(&existing_dest_file, b"original-file-must-survive").unwrap();

            let result = transfer_with_progress_blocking(
                operation,
                vec![source_folder.to_string_lossy().to_string()],
                dst_root.to_string_lossy().to_string(),
                "op_folder_replaces_file".to_string(),
                "replace".to_string(),
                Arc::new(AtomicBool::new(false)),
                &|_| {},
            )
            .expect_err("a directory never replaces a file silently");

            assert_eq!(result.outcome.status, "failed");
            assert!(
                result.message.starts_with("CONFLICT:"),
                "{}",
                result.message
            );
            assert!(result.outcome.committed.is_empty());
            assert_eq!(result.outcome.failed.len(), 1);
            assert_eq!(result.outcome.failed[0].kind, "conflict");
            assert_eq!(
                result.outcome.failed[0].source,
                source_folder.to_string_lossy().to_string()
            );
            assert!(
                existing_dest_file.is_file(),
                "original destination file must remain a file"
            );
            assert_eq!(
                fs::read(&existing_dest_file).unwrap(),
                b"original-file-must-survive"
            );
            assert!(source_folder.join("child.txt").exists());

            let _ = fs::remove_dir_all(&src_root);
            let _ = fs::remove_dir_all(&dst_root);
        }
    }

    #[test]
    fn streamed_move_deletes_each_source_after_publication_and_leaves_later_writes() {
        let src_dir = unique_temp_path("move_mod_src");
        let dst_dir = unique_temp_path("move_mod_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();

        let first = src_dir.join("first.txt");
        let second = src_dir.join("second.txt");
        fs::write(&first, b"original-first").unwrap();
        fs::write(&second, vec![b's'; 512 * 1024]).unwrap();

        let first_for_emit = first.clone();
        let first_deleted_before_second_finalized = Arc::new(AtomicBool::new(false));
        let observed = first_deleted_before_second_finalized.clone();
        let modified = Arc::new(AtomicBool::new(false));
        let modified_for_emit = modified.clone();

        super::crash::declare_other_volume(&dst_dir);
        let results = super::transfer_with_policy_blocking(
            "move",
            super::Request::Selection {
                sources: vec![
                    first.to_string_lossy().to_string(),
                    second.to_string_lossy().to_string(),
                ],
                conflict_action: "error".to_string(),
            },
            dst_dir.to_string_lossy().into_owned(),
            "op_move_modified_source".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                // When the second file is finalizing, the first has already been
                // published and its source deleted; a new file written at the
                // old name belongs to someone else.
                if update.status == "finalizing"
                    && update.current_item.ends_with("second.txt")
                    && !modified_for_emit.swap(true, Ordering::SeqCst)
                {
                    observed.store(!first_for_emit.exists(), Ordering::SeqCst);
                    fs::write(&first_for_emit, b"updated--first").unwrap();
                }
            },
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                ..super::tuning::Policy::default()
            },
        )
        .expect("both files move; the later write is not this operation's source");

        assert!(
            modified.load(Ordering::SeqCst),
            "finalizing hook did not run"
        );
        assert!(
            first_deleted_before_second_finalized.load(Ordering::SeqCst),
            "first source should be deleted right after it is published"
        );
        assert_eq!(results.len(), 2);
        assert_eq!(fs::read(&first).unwrap(), b"updated--first");
        assert_eq!(
            fs::read(dst_dir.join("first.txt")).unwrap(),
            b"original-first"
        );
        assert!(!second.exists());

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A pass keeps one ownership record in a folder for all the files it
    /// copies there, however many it copies at once, and leaves none behind.
    #[test]
    fn a_pass_keeps_one_ownership_record_in_a_destination_folder() {
        let src_dir = unique_temp_path("folder_record_src");
        let dst_dir = unique_temp_path("folder_record_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let files = 300;
        let sources: Vec<String> = (0..files)
            .map(|index| {
                let path = src_dir.join(format!("file-{index:03}.bin"));
                fs::write(&path, vec![b'x'; 8 * 1024]).unwrap();
                path.to_string_lossy().to_string()
            })
            .collect();

        let records_in = |folder: &std::path::Path| -> Vec<String> {
            fs::read_dir(folder)
                .map(|entries| {
                    entries
                        .filter_map(Result::ok)
                        .map(|entry| entry.file_name().to_string_lossy().to_string())
                        .filter(|name| name.ends_with(".sumafile-partial.state"))
                        .collect()
                })
                .unwrap_or_default()
        };
        // The folder is watched for as long as the pass runs. A record per
        // file shows a new name with every file; the folder's record shows
        // one name. However the watcher is scheduled, it never sees more.
        let finished = AtomicBool::new(false);
        let (results, seen) = std::thread::scope(|scope| {
            let watcher = scope.spawn(|| {
                let mut seen = std::collections::HashSet::new();
                while !finished.load(Ordering::SeqCst) {
                    seen.extend(records_in(&dst_dir));
                    std::thread::yield_now();
                }
                seen
            });
            let results = super::transfer_with_policy_blocking(
                "copy",
                super::Request::Selection {
                    sources,
                    conflict_action: "error".to_string(),
                },
                dst_dir.to_string_lossy().to_string(),
                "op_folder_record".to_string(),
                Arc::new(AtomicBool::new(false)),
                &|_| {},
                &|_| {},
                &|| super::tuning::Policy {
                    mode: super::tuning::Mode::Manual,
                    manual_concurrency: 8,
                    ..super::tuning::Policy::default()
                },
            );
            finished.store(true, Ordering::SeqCst);
            (results, watcher.join().unwrap())
        });

        assert_eq!(results.expect("the files copy").len(), files);
        assert!(seen.len() <= 1, "records seen: {seen:?}");
        assert!(records_in(&dst_dir).is_empty());
        assert_eq!(fs::read_dir(&dst_dir).unwrap().count(), files);

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn folder_move_retains_uncopied_file_added_after_enumeration() {
        let src_root = unique_temp_path("folder_move_added_src");
        let dst_root = unique_temp_path("folder_move_added_dst");
        let source_folder = src_root.join("Project");
        let final_dest = dst_root.join("Project");
        fs::create_dir_all(&source_folder).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        let existing_file = source_folder.join("copied.txt");
        fs::write(&existing_file, b"copied-payload").unwrap();

        let new_file = source_folder.join("added_after_enum.txt");
        let new_file_for_emit = new_file.clone();
        super::crash::declare_other_volume(&dst_root);
        let verbatim_root = dst_root.to_string_lossy().into_owned();
        let final_dest_text = format!(r"{verbatim_root}\Project");
        let injected = Arc::new(AtomicBool::new(false));
        let injected_for_emit = injected.clone();

        let err = transfer_with_progress_blocking(
            "move",
            vec![source_folder.to_string_lossy().to_string()],
            verbatim_root.clone(),
            "op_folder_move_added_file".to_string(),
            "keep-both".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                if update.status == "finalizing"
                    && update.current_item == final_dest_text
                    && !injected_for_emit.swap(true, Ordering::SeqCst)
                {
                    fs::write(&new_file_for_emit, b"uncopied-new-data").unwrap();
                }
            },
        )
        .expect_err(
            "folder move must report partial move when new file is added after enumeration",
        );

        assert!(
            err.message.contains("Copied but failed to delete source"),
            "unexpected error: {}",
            err.message
        );
        assert!(!existing_file.exists(), "copied file should be deleted");
        assert!(new_file.exists(), "uncopied added file must be retained");
        assert_eq!(fs::read(&new_file).unwrap(), b"uncopied-new-data");
        assert_eq!(
            fs::read(final_dest.join("copied.txt")).unwrap(),
            b"copied-payload"
        );

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn directory_transfer_preserves_unowned_legacy_partials() {
        let src_root = unique_temp_path("megapack_src");
        let dst_root = unique_temp_path("megapack_dst");
        let source = src_root.join("Megapack");
        let final_dest = dst_root.join("Megapack");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&dst_root).unwrap();
        fs::write(source.join("a.bin"), b"alpha").unwrap();
        fs::write(source.join("b.bin"), b"bravo").unwrap();

        let legacy_one = dst_root.join(".Megapack.59c73a65be96f30b.sumafile-partial");
        let legacy_two = dst_root.join(".Megapack.b9702512292f3342.sumafile-partial");
        fs::create_dir_all(&legacy_one).unwrap();
        fs::create_dir_all(&legacy_two).unwrap();
        fs::write(legacy_one.join("a.bin"), b"alpha").unwrap();
        let ro_file = legacy_two.join("readonly.bin");
        fs::write(&ro_file, b"stale").unwrap();
        let mut perms = fs::metadata(&ro_file).unwrap().permissions();
        perms.set_readonly(true);
        fs::set_permissions(&ro_file, perms).unwrap();

        let held_reader = Mutex::new(None);
        let dest_for_emit = final_dest.clone();

        let result = transfer_with_progress_blocking(
            "copy",
            vec![source.to_string_lossy().to_string()],
            dst_root.to_string_lossy().to_string(),
            "op_new_retry_id".to_string(),
            "error".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|_| {
                if held_reader.lock().unwrap().is_none() && dest_for_emit.join("a.bin").exists() {
                    if let Ok(file) = fs::File::open(dest_for_emit.join("a.bin")) {
                        *held_reader.lock().unwrap() = Some(file);
                    }
                }
            },
        )
        .expect("unowned legacy artifacts should not affect a new operation");

        assert_eq!(result.len(), 1);
        assert!(final_dest.is_dir());
        assert_eq!(fs::read(legacy_one.join("a.bin")).unwrap(), b"alpha");
        assert_eq!(fs::read(&ro_file).unwrap(), b"stale");
        assert!(!final_dest.join("readonly.bin").exists());
        assert_eq!(fs::read(final_dest.join("a.bin")).unwrap(), b"alpha");
        assert_eq!(fs::read(final_dest.join("b.bin")).unwrap(), b"bravo");
        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            const FILE_ATTRIBUTE_HIDDEN: u32 = 0x0000_0002;
            let attrs = fs::metadata(final_dest.join("b.bin"))
                .unwrap()
                .file_attributes();
            assert_eq!(
                attrs & FILE_ATTRIBUTE_HIDDEN,
                0,
                "promoted file must not retain hidden staging attribute"
            );
        }
        drop(held_reader);

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }

    #[test]
    fn planning_time_skipped_files_count_as_completed_progress() {
        let src_dir = unique_temp_path("skip_progress_plan_src");
        let dst_dir = unique_temp_path("skip_progress_plan_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let existing_src = src_dir.join("existing.bin");
        let fresh_src = src_dir.join("fresh.bin");
        let existing_len = 128 * 1024u64;
        let fresh_len = 64 * 1024u64;
        fs::write(&existing_src, vec![1u8; existing_len as usize]).unwrap();
        fs::write(&fresh_src, vec![2u8; fresh_len as usize]).unwrap();
        fs::write(dst_dir.join("existing.bin"), b"already there").unwrap();

        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();
        let result = transfer_with_progress_blocking(
            "copy",
            vec![
                existing_src.to_string_lossy().to_string(),
                fresh_src.to_string_lossy().to_string(),
            ],
            dst_dir.to_string_lossy().to_string(),
            "op_skip_plan_progress".to_string(),
            "skip".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| updates_target.lock().unwrap().push(update),
        )
        .expect("copy with skip should succeed");

        assert_eq!(result.len(), 1);
        let updates = updates.lock().unwrap();
        let sized_running: Vec<&ProgressUpdate> = updates
            .iter()
            .filter(|u| u.status == "running" && u.total > 0)
            .collect();
        assert!(
            !sized_running.is_empty(),
            "expected at least one sized running update: {updates:?}"
        );
        for update in &sized_running {
            assert_eq!(update.total, existing_len + fresh_len);
            assert!(
                update.current >= existing_len,
                "skipped file bytes must be counted as completed: {update:?}"
            );
            assert_eq!(update.total_files, 2);
            assert!(update.current_files >= 1);
        }
        let completed = updates
            .iter()
            .find(|u| u.status == "completed")
            .expect("expected completed update");
        assert_eq!(completed.current, existing_len + fresh_len);
        assert_eq!(completed.total, existing_len + fresh_len);
        assert_eq!(completed.current_files, 2);
        assert_eq!(completed.total_files, 2);

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    #[test]
    fn merged_folder_skipped_files_count_as_completed_progress() {
        let src_root = unique_temp_path("skip_progress_merge_src");
        let dst_root = unique_temp_path("skip_progress_merge_dst");
        let src_folder = src_root.join("Proj");
        let dst_folder = dst_root.join("Proj");
        fs::create_dir_all(&src_folder).unwrap();
        fs::create_dir_all(&dst_folder).unwrap();
        let existing_len = 128 * 1024u64;
        let fresh_len = 64 * 1024u64;
        fs::write(
            src_folder.join("a_existing.bin"),
            vec![1u8; existing_len as usize],
        )
        .unwrap();
        fs::write(
            src_folder.join("b_fresh.bin"),
            vec![2u8; fresh_len as usize],
        )
        .unwrap();
        fs::write(dst_folder.join("a_existing.bin"), b"already there").unwrap();

        let updates = Arc::new(Mutex::new(Vec::<ProgressUpdate>::new()));
        let updates_target = updates.clone();
        let result = super::transfer_with_policy_blocking(
            "copy",
            super::Request::Selection {
                sources: vec![src_folder.to_string_lossy().to_string()],
                conflict_action: "skip".to_string(),
            },
            dst_root.to_string_lossy().to_string(),
            "op_skip_merge_progress".to_string(),
            Arc::new(AtomicBool::new(false)),
            &|update| updates_target.lock().unwrap().push(update),
            &|_| {},
            &|| super::tuning::Policy {
                mode: super::tuning::Mode::Manual,
                manual_concurrency: 1,
                order_by: super::tuning::OrderBy::Name,
                ..super::tuning::Policy::default()
            },
        )
        .expect("merge copy with skip should succeed");

        assert_eq!(result.len(), 1);
        let updates = updates.lock().unwrap();
        let finalizing = updates
            .iter()
            .find(|u| u.status == "finalizing")
            .expect("expected finalizing update");
        assert_eq!(
            finalizing.current,
            existing_len + fresh_len,
            "finalizing progress must include skipped bytes: {finalizing:?}"
        );
        assert_eq!(finalizing.total, existing_len + fresh_len);
        let completed = updates
            .iter()
            .find(|u| u.status == "completed")
            .expect("expected completed update");
        assert_eq!(completed.current, existing_len + fresh_len);
        assert_eq!(completed.total, existing_len + fresh_len);
        assert_eq!(completed.current_files, 2);
        assert_eq!(completed.total_files, 2);

        let _ = fs::remove_dir_all(&src_root);
        let _ = fs::remove_dir_all(&dst_root);
    }
}
