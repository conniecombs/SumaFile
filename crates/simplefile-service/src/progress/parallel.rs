//! File workers never publish UI events directly: one coordinator owns ordering,
//! aggregate progress, adaptive decisions, and the active-file snapshot.
//!
//! One coordinator serves a whole selection: top-level files are queued up front
//! and every selected directory is walked by the shared checker pool, so workers
//! stay busy across trees. A failed or conflicting file is recorded and the rest
//! of the selection continues; only user cancellation stops scheduling.

use super::adaptive::Session;
use super::execute::{copy_file_with_progress_versioned, copy_symlink_with_progress, FileOutcome};
use super::reporting::{CopyContext, ProgressContext, RetryCounts};
use super::resources::Permit;
use super::scan::Again;
#[cfg(test)]
use super::scan::Side;
use super::scans::Scans;
use super::tuning::{CheckMode, OrderBy};
use crate::transfer_reliability::{Failure, FailureKind};
use crate::transfer_staging::{SourceVersion, TreeCopyManifest};
use serde::Serialize;
use simplefile_core::models::ProgressUpdate;
use simplefile_core::path_conflict::path_exists_no_follow;
use std::collections::{BTreeMap, HashSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{mpsc, Arc, Condvar, Mutex};
use std::time::{Duration, Instant, SystemTime};
use sumafile_transfer::compare::{self, Answer, Check, Decision, Kind, Listed, Table, There};
use sumafile_transfer::journal::KeptFile;
use sumafile_transfer::saved_scan::State;
use sumafile_transfer::tuning::{lane_index, LaneReport};

/// Up to this many tasks are gathered before the first dispatch so the adaptive
/// controller can classify the workload, but never for longer than
/// `PRIME_WINDOW`: copying starts as soon as work is available.
const PRIME_COUNT: usize = 64;
/// The most worker threads one pass starts; the service-wide limit on files
/// copied at once.
const MAX_WORKERS: usize = 32;
const PRIME_WINDOW: Duration = Duration::from_millis(150);

/// How an existing destination is handled for one file or directory.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ConflictAction {
    Error,
    /// Exact Undo/Redo replay. Even a matching file or folder is a conflict.
    CreateOnly,
    Skip,
    Replace,
    KeepBoth,
    /// A rule: replace the file that is there when the incoming one is
    /// newer, and leave it otherwise. Settled file by file; see
    /// [`Self::for_file`].
    ReplaceOlder,
    /// A rule: leave the file that is there when the two count as the same,
    /// and replace it otherwise.
    ReplaceDifferent,
}

/// Two modification times this close are the same time: FAT keeps a file's
/// time in steps of two seconds, so the copy of a file on a stick can be up
/// to two seconds older or newer than the file itself.
const SAME_TIME_WITHIN: Duration = sumafile_transfer::compare::SAME_TIME_WITHIN;

/// The check mode as the comparison of two listings knows it.
fn check_of(mode: CheckMode) -> Check {
    match mode {
        CheckMode::SizeAndModTime => Check::SizeAndTime,
        CheckMode::SizeOnly => Check::SizeOnly,
        CheckMode::Checksum | CheckMode::IgnoreTimes => Check::Contents,
    }
}

/// What a listing says of one entry, for the comparison of two folders.
pub(super) fn listed(file_type: fs::FileType, metadata: &fs::Metadata) -> Listed {
    Listed {
        kind: if file_type.is_symlink() {
            Kind::Link
        } else if file_type.is_dir() {
            Kind::Folder
        } else {
            Kind::File
        },
        size: metadata.len(),
        modified: metadata.modified().ok(),
    }
}

/// For how long a destination folder's list is taken for the folder as it
/// is while the folder waits for its turn at the source. The wait is short
/// while folders are being read. It is long while the copy does not keep up:
/// then no listing of the source ends, and none begins. A list that waited
/// longer is read again, which costs one request where the files are what
/// takes the time.
const LIST_GOOD_FOR: Duration = Duration::from_secs(30);

/// One listing of a destination folder.
pub(super) struct Listing {
    pub table: Table,
    /// Whether the folder holds an ownership record: what an interrupted
    /// transfer leaves, and what the search for its leftovers looks for.
    pub records: bool,
}

/// The entries of a destination folder that was there before the pass, from
/// one listing of it. `None` when it cannot be listed: its files are then
/// asked about one by one, as they always were. A listing that fails for a
/// moment is tried again first; `source` is the folder's other end.
fn destination_table(folder: &Path, source: &Path, again: &mut Again<'_>) -> Option<Listing> {
    #[cfg(test)]
    if scan_seams::is(scan_seams::Seam::ListingFails, folder) {
        return None;
    }
    match list_destination(folder, source, again) {
        Ok(listing) => Some(listing),
        Err(failure) => {
            log::warn!(
                "Could not list {} to compare it; its files are asked about one by one: {failure}",
                folder.display()
            );
            None
        }
    }
}

/// The entries of the destination folder `folder`, from one listing of it,
/// tried again as a file's read is while it fails for a moment. `source` is
/// the folder's other end.
pub(super) fn list_destination(
    folder: &Path,
    source: &Path,
    again: &mut Again<'_>,
) -> Result<Listing, Failure> {
    // A listing ends early in one of two ways: the folder could not be read
    // (tried again below), or the task was cancelled between two stretches
    // of entries, which ends the listing for good.
    enum Stopped {
        Unread(std::io::Error),
        Ended(Failure),
    }
    impl From<std::io::Error> for Stopped {
        fn from(error: std::io::Error) -> Self {
            Stopped::Unread(error)
        }
    }
    let list = |again: &Again<'_>| -> Result<Listing, Stopped> {
        let mut listing = Listing {
            table: Table::new(),
            records: false,
        };
        #[cfg(test)]
        if let Some(error) = scan_seams::breaks(Side::Destination, folder, 0) {
            return Err(error.into());
        }
        for (read, entry) in fs::read_dir(folder)?.enumerate() {
            // Not before the first entry: a small folder is listed in one go.
            if read > 0 && read % super::scan::PAUSE_POINT_EVERY == 0 {
                again.pause_point().map_err(Stopped::Ended)?;
            }
            let entry = entry?;
            let name = entry.file_name();
            listing.records |= crate::transfer_journal::names_a_record(&name);
            listing
                .table
                .insert(name, listed(entry.file_type()?, &entry.metadata()?));
        }
        Ok(listing)
    };
    loop {
        sumafile_transfer::ops::record(sumafile_transfer::ops::Op::List, folder);
        let listing = list(again);
        #[cfg(test)]
        scan_seams::listed(folder);
        let error = match listing {
            Ok(listing) => return Ok(listing),
            Err(Stopped::Ended(failure)) => return Err(failure),
            Err(Stopped::Unread(error)) => Failure::io("Read directory", folder, error),
        };
        again.wait(error, source, folder)?;
    }
}

/// Switches for the tests of the scan, each for the folders below one path:
/// tests run side by side, each in a folder of its own.
#[cfg(test)]
pub(crate) mod scan_seams {
    use super::super::scan::Side;
    use std::path::{Path, PathBuf};
    use std::sync::{Arc, Mutex};

    #[derive(Clone, Copy, PartialEq, Eq)]
    pub(crate) enum Seam {
        /// The two listings are not compared: every file is asked about by
        /// its path, as before there was a comparison.
        CompareOff,
        /// The destination folder cannot be listed.
        ListingFails,
        /// The destination folder cannot be created.
        CreatingFails,
        /// A folder waits for its turn at the source for longer than its
        /// destination's list is taken for the folder as it is.
        Waited,
    }

    static SEAMS: Mutex<Vec<(Seam, PathBuf)>> = Mutex::new(Vec::new());
    /// What to do when a folder below a path is about to be read at a side.
    #[allow(clippy::type_complexity)]
    static VISITS: Mutex<Vec<(PathBuf, Arc<dyn Fn(Side, &Path) + Send + Sync>)>> =
        Mutex::new(Vec::new());

    /// Takes its hook away again when dropped.
    pub(crate) struct Visits(PathBuf);

    impl Drop for Visits {
        fn drop(&mut self) {
            VISITS
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .retain(|(root, _)| *root != self.0);
        }
    }

    /// Runs `then` each time a folder below `root` is about to be read at a
    /// side, by the thread that reads it and for as long as `then` takes.
    pub(crate) fn on_visit(
        root: &Path,
        then: impl Fn(Side, &Path) + Send + Sync + 'static,
    ) -> Visits {
        VISITS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push((root.to_path_buf(), Arc::new(then)));
        Visits(root.to_path_buf())
    }

    pub(crate) fn visit(side: Side, folder: &Path) {
        let hooks: Vec<_> = VISITS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .iter()
            .filter(|(root, _)| folder.starts_with(root))
            .map(|(_, hook)| hook.clone())
            .collect();
        for hook in hooks {
            hook(side, folder);
        }
    }
    /// What to do when a destination folder has just been listed.
    #[allow(clippy::type_complexity)]
    static LISTED: Mutex<Vec<(PathBuf, Arc<dyn Fn() + Send + Sync>)>> = Mutex::new(Vec::new());

    /// Takes its hook away again when dropped.
    pub(crate) struct Hook(PathBuf);

    impl Drop for Hook {
        fn drop(&mut self) {
            LISTED
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .retain(|(folder, _)| *folder != self.0);
        }
    }

    /// Runs `then` each time `folder` has been listed at the destination:
    /// what somebody else does there between the listing and the copy.
    pub(crate) fn after_listing(folder: &Path, then: impl Fn() + Send + Sync + 'static) -> Hook {
        LISTED
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push((folder.to_path_buf(), Arc::new(then)));
        Hook(folder.to_path_buf())
    }

    pub(crate) fn listed(folder: &Path) {
        let hooks: Vec<_> = LISTED
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .iter()
            .filter(|(of, _)| of == folder)
            .map(|(_, hook)| hook.clone())
            .collect();
        for hook in hooks {
            hook();
        }
    }

    /// A listing that fails.
    struct Break {
        side: Side,
        folder: PathBuf,
        /// When this many of its entries have been read.
        after: usize,
        /// This many times more.
        times: u32,
        kind: std::io::ErrorKind,
    }

    static BREAKS: Mutex<Vec<Break>> = Mutex::new(Vec::new());

    /// Takes its failures away again when dropped.
    pub(crate) struct Breaks(Side, PathBuf);

    impl Drop for Breaks {
        fn drop(&mut self) {
            BREAKS
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .retain(|set| !(set.side == self.0 && set.folder == self.1));
        }
    }

    impl Breaks {
        /// How many of the failures have not happened.
        pub(crate) fn left(&self) -> u32 {
            BREAKS
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .iter()
                .find(|set| set.side == self.0 && set.folder == self.1)
                .map_or(0, |set| set.times)
        }
    }

    /// The next `times` listings of `folder` at `side` fail with `kind`,
    /// each when `after` of its entries have been read: 0 is a listing that
    /// cannot be begun.
    pub(crate) fn listing_breaks(
        side: Side,
        folder: &Path,
        after: usize,
        times: u32,
        kind: std::io::ErrorKind,
    ) -> Breaks {
        BREAKS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push(Break {
                side,
                folder: folder.to_path_buf(),
                after,
                times,
                kind,
            });
        Breaks(side, folder.to_path_buf())
    }

    /// The failure of the listing of `folder` at `side` that has read `read`
    /// entries, when one is due.
    pub(crate) fn breaks(side: Side, folder: &Path, read: usize) -> Option<std::io::Error> {
        BREAKS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .iter_mut()
            .find(|set| {
                set.side == side && set.folder == folder && set.after == read && set.times > 0
            })
            .map(|set| {
                set.times -= 1;
                std::io::Error::from(set.kind)
            })
    }

    /// Takes its switch away again when dropped.
    pub(crate) struct Guard(Seam, PathBuf);

    impl Drop for Guard {
        fn drop(&mut self) {
            SEAMS
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .retain(|(seam, root)| !(*seam == self.0 && *root == self.1));
        }
    }

    fn set(seam: Seam, root: &Path) -> Guard {
        SEAMS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push((seam, root.to_path_buf()));
        Guard(seam, root.to_path_buf())
    }

    pub(crate) fn waited(root: &Path) -> Guard {
        set(Seam::Waited, root)
    }

    pub(crate) fn compare_off(root: &Path) -> Guard {
        set(Seam::CompareOff, root)
    }

    pub(crate) fn listing_fails(folder: &Path) -> Guard {
        set(Seam::ListingFails, folder)
    }

    pub(crate) fn creating_fails(folder: &Path) -> Guard {
        set(Seam::CreatingFails, folder)
    }

    pub(crate) fn is(seam: Seam, path: &Path) -> bool {
        SEAMS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .iter()
            .any(|(set, root)| *set == seam && path.starts_with(root))
    }
}

impl ConflictAction {
    pub(crate) fn parse(action: &str) -> Self {
        match action.trim().to_ascii_lowercase().as_str() {
            "skip" => Self::Skip,
            "create-only" => Self::CreateOnly,
            "replace" => Self::Replace,
            "rename" | "keep-both" | "keep_both" => Self::KeepBoth,
            "replace-older" | "replace_older" => Self::ReplaceOlder,
            "replace-different" | "replace_different" => Self::ReplaceDifferent,
            _ => Self::Error,
        }
    }

    /// The action as a saved scan's file names it.
    pub(crate) fn name(self) -> &'static str {
        match self {
            Self::Error => "error",
            Self::Skip => "skip",
            Self::Replace => "replace",
            Self::KeepBoth => "keep_both",
            Self::CreateOnly => "create_only",
            Self::ReplaceOlder => "replace_older",
            Self::ReplaceDifferent => "replace_different",
        }
    }

    /// The action as the comparison of two listings knows it.
    fn answer(self) -> Answer {
        match self {
            Self::Error => Answer::Ask,
            Self::Skip => Answer::Skip,
            Self::ReplaceDifferent => Answer::ReplaceDifferent,
            Self::ReplaceOlder => Answer::ReplaceOlder,
            Self::Replace | Self::KeepBoth | Self::CreateOnly => Answer::Other,
        }
    }

    /// Whether a file that is there can be replaced under this action: such
    /// a file is not brought back by Undo.
    pub(crate) fn may_replace(self) -> bool {
        matches!(
            self,
            Self::Replace | Self::ReplaceOlder | Self::ReplaceDifferent
        )
    }

    /// What the action is for a folder, and where a transfer is planned: a
    /// rule merges folders and passes itself on to their files, as Replace
    /// does.
    pub(crate) fn for_folders(self) -> Self {
        if self.may_replace() {
            Self::Replace
        } else {
            self
        }
    }

    /// What the action comes to for one file: a rule is Replace or Skip,
    /// by what is at `destination` now, and any other action is itself.
    ///
    /// With nothing at the destination a rule is Replace, which then copies
    /// as it would anyway; so it is when the destination is a folder, which
    /// Replace reports itself and never replaces. A file that is there and
    /// cannot be looked at is an error: a rule protects files that are newer
    /// or the same, and cannot say of an unseen file that it is neither.
    pub(crate) fn for_file(
        self,
        source: &Path,
        destination: &Path,
        check: CheckMode,
    ) -> Result<Self, Failure> {
        if !matches!(self, Self::ReplaceOlder | Self::ReplaceDifferent) {
            return Ok(self);
        }
        sumafile_transfer::ops::record(sumafile_transfer::ops::Op::Stat, destination);
        let existing = match fs::symlink_metadata(destination) {
            Ok(existing) if existing.is_dir() => return Ok(Self::Replace),
            Ok(existing) => existing,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(Self::Replace),
            Err(error) => return Err(Failure::io("Compare with destination", destination, error)),
        };
        sumafile_transfer::ops::record(sumafile_transfer::ops::Op::Stat, source);
        let Ok(incoming) = fs::symlink_metadata(source) else {
            // The copy says what is wrong with its source.
            return Ok(Self::Replace);
        };
        let times = || -> Result<(SystemTime, SystemTime), Failure> {
            let existing = existing
                .modified()
                .map_err(|error| Failure::io("Compare with destination", destination, error))?;
            let incoming = incoming
                .modified()
                .map_err(|error| Failure::io("Compare with source", source, error))?;
            Ok((incoming, existing))
        };
        let same = match (self, check) {
            (Self::ReplaceOlder, _) => {
                let (incoming, existing) = times()?;
                !incoming
                    .duration_since(existing)
                    .is_ok_and(|by| by > SAME_TIME_WITHIN)
            }
            // By size and time, a copy made earlier is the same although
            // its drive keeps times more coarsely than the source's: FAT in
            // steps of two seconds, exFAT of ten milliseconds. Compared to
            // the nanosecond, every file on a stick would be "different".
            (_, CheckMode::SizeAndModTime) => {
                incoming.is_file() && existing.is_file() && incoming.len() == existing.len() && {
                    let (incoming, existing) = times()?;
                    let apart = incoming
                        .duration_since(existing)
                        .unwrap_or_else(|earlier| earlier.duration());
                    apart <= SAME_TIME_WITHIN
                }
            }
            (_, _) => crate::transfer_staging::existing_file_matches_source_with_mode(
                source,
                destination,
                check,
            )
            .map_err(Failure::from)?,
        };
        Ok(if same { Self::Skip } else { Self::Replace })
    }
}

/// Where two queued files stand in the chosen transfer order.
fn queue_order(
    tasks: &BTreeMap<usize, FileTask>,
    order_by: OrderBy,
    a: usize,
    b: usize,
) -> std::cmp::Ordering {
    match order_by {
        OrderBy::Default => a.cmp(&b),
        OrderBy::SizeAsc => tasks[&a].size.cmp(&tasks[&b].size).then_with(|| a.cmp(&b)),
        OrderBy::SizeDesc => tasks[&b].size.cmp(&tasks[&a].size).then_with(|| a.cmp(&b)),
        OrderBy::Name => tasks[&a]
            .source
            .file_name()
            .cmp(&tasks[&b].source.file_name())
            .then_with(|| tasks[&a].source.cmp(&tasks[&b].source))
            .then_with(|| a.cmp(&b)),
    }
}

/// The coordinator bounds a lane by its backlog. Size ordering stores the scalar key once,
/// so dispatch never shifts the backlog or looks up every comparison in the task map.
#[derive(Default)]
struct ReadyQueue {
    sequence: VecDeque<usize>,
    sizes: std::collections::BinaryHeap<std::cmp::Reverse<(u64, usize)>>,
}

impl ReadyQueue {
    fn len(&self) -> usize {
        self.sequence.len() + self.sizes.len()
    }
    fn is_empty(&self) -> bool {
        self.sequence.is_empty() && self.sizes.is_empty()
    }
    fn front(&self) -> Option<&usize> {
        self.sizes
            .peek()
            .map(|std::cmp::Reverse((_, index))| index)
            .or_else(|| self.sequence.front())
    }
    fn pop_front(&mut self) -> Option<usize> {
        self.sizes
            .pop()
            .map(|std::cmp::Reverse((_, index))| index)
            .or_else(|| self.sequence.pop_front())
    }
    fn iter(&self) -> impl Iterator<Item = &usize> {
        self.sequence
            .iter()
            .chain(self.sizes.iter().map(|std::cmp::Reverse((_, index))| index))
    }
    fn drain(&mut self) -> impl Iterator<Item = usize> + '_ {
        self.sequence.drain(..).chain(
            self.sizes
                .drain()
                .map(|std::cmp::Reverse((_, index))| index),
        )
    }
}

fn enqueue_ready(
    queue: &mut ReadyQueue,
    tasks: &BTreeMap<usize, FileTask>,
    order_by: OrderBy,
    index: usize,
) {
    match order_by {
        OrderBy::SizeAsc | OrderBy::SizeDesc => {
            let size = tasks[&index].size;
            let key = if order_by == OrderBy::SizeAsc {
                size
            } else {
                u64::MAX - size
            };
            queue.sizes.push(std::cmp::Reverse((key, index)));
        }
        OrderBy::Default => queue.sequence.push_back(index),
        OrderBy::Name => {
            let at = queue
                .sequence
                .partition_point(|&queued| !queue_order(tasks, order_by, queued, index).is_gt());
            queue.sequence.insert(at, index);
        }
    }
}

#[derive(Clone, Debug)]
pub(crate) struct FileTask {
    pub source: PathBuf,
    pub destination: PathBuf,
    pub size: u64,
    pub network: bool,
    pub conflict: ConflictAction,
    pub symlink: bool,
    /// Selected directly by the user (reported in `committed`), not found by a walk.
    pub top_level: bool,
    /// Existing destination root whose Undo receipt records this file.
    pub merge_root: Option<usize>,
    /// Move: delete the verified source right after the file is published.
    pub delete_source: bool,
    /// A targeted retry: a destination that already holds the same file is this
    /// operation's own earlier copy, not a conflict.
    pub retry: bool,
    /// The destination's folder was created by this transfer, so no other
    /// item can have the destination's name.
    pub in_new_folder: bool,
    /// Nothing has the destination's name: the pass created its folder, or
    /// the folder's listing showed no entry of the name. The file is copied
    /// without a look; should the name be taken after all, it is handled
    /// once more as a file that is not marked.
    pub absent: bool,
    /// The folder the file is directly in, as the pass's saved scan knows
    /// it: the selected folder's index and the folder's own. The scan is
    /// told the file's outcome.
    pub scan: Option<(usize, usize)>,
}

/// One lookup per visited child instead of a scan of all planned sources
/// per retry root. Distinct spellings can coexist on a case-sensitive disk.
#[derive(Debug, Default)]
pub(super) struct RetrySources {
    entries: std::collections::HashMap<String, HashSet<PathBuf>>,
}

impl RetrySources {
    pub(super) fn new<'a>(sources: impl Iterator<Item = &'a Path>) -> Self {
        let mut index = Self::default();
        for source in sources {
            index
                .entries
                .entry(simplefile_core::path_conflict::path_collision_key(source))
                .or_default()
                .insert(source.to_owned());
        }
        index
    }

    fn contains(&self, child: &Path) -> bool {
        if self.entries.is_empty() {
            return false;
        }
        let key = simplefile_core::path_conflict::path_collision_key(child);
        let Some(names) = self.entries.get(&key) else {
            return false;
        };
        if names.contains(child) {
            return true;
        }
        // For a different spelling, do not assume a case-insensitive
        // filesystem. Only accept a unique match that opens the same entry.
        if names.len() != 1 {
            return false;
        }
        let planned = names.iter().next().expect("one planned source");
        matches!((crate::transfer_staging::file_identity(child), crate::transfer_staging::file_identity(planned)),
            (Ok(actual), Ok(expected)) if actual == expected)
    }
}

/// A selected directory: walked by the checkers, published as a whole when its
/// destination did not exist yet.
#[derive(Clone, Debug)]
pub(crate) struct RootTask {
    pub source: PathBuf,
    pub destination: PathBuf,
    pub network: bool,
    pub conflict: ConflictAction,
    pub delete_source: bool,
    /// A targeted retry: a destination that already holds the same file is this
    /// operation's own earlier copy, not a conflict.
    pub retry: bool,
    /// Entries in this folder that the request names as items of their own
    /// (`path_collision_key` of each source): the walk leaves them to those
    /// items, which carry the user's answer for them.
    pub(super) left_to_items: Arc<RetrySources>,
}

/// One failed file or directory, with the destination it was headed for.
#[derive(Clone, Debug)]
pub(crate) struct TaskFailure {
    pub source: PathBuf,
    pub destination: PathBuf,
    pub failure: Failure,
}

#[derive(Clone, Serialize)]
pub(crate) struct ActiveFile {
    pub path: String,
    pub current: u64,
    pub total: u64,
    /// Whether the file's worker waits for a flush of the file now: its
    /// bytes do not move meanwhile, and the readout says so in place of a
    /// speed. As the worker's flag said when the update was put together.
    pub saving: bool,
    /// Set by the file's worker for as long as it is inside a flush. The
    /// worker reports nothing for it: the coordinator reads the flag each
    /// time it sends the files in flight.
    #[serde(skip)]
    flag: Arc<AtomicBool>,
}

impl ActiveFile {
    /// A file that begins, with `current` of its `total` bytes there.
    fn begun(path: String, current: u64, total: u64) -> Self {
        Self {
            path,
            current,
            total,
            saving: false,
            flag: Arc::new(AtomicBool::new(false)),
        }
    }
}

/// The files in flight as an update lists them, each with what its worker
/// says of a flush at this moment.
fn in_flight(active: &mut BTreeMap<usize, ActiveFile>) -> Vec<ActiveFile> {
    active
        .values_mut()
        .map(|file| {
            file.saving = file.flag.load(Ordering::Relaxed);
            file.clone()
        })
        .collect()
}

#[derive(Serialize)]
pub(crate) struct TuningUpdate {
    pub operation_id: String,
    pub mode: super::tuning::Mode,
    pub concurrency: usize,
    pub explanation: String,
    pub active_files: Vec<ActiveFile>,
    /// The folders being read at once at the source and at the destination
    /// while the pass scans; 0 when no folders are read.
    pub scan_source: usize,
    pub scan_destination: usize,
    /// Folders the pass has not read because an earlier pass finished them
    /// (its saved scan said so).
    pub scan_skipped: u64,
}

enum Message {
    ScanAvailable,
    Progress(usize, ProgressUpdate),
    Finished(usize, u64, Result<FileOutcome, Failure>, Option<String>),
}

pub(crate) struct CopyResult {
    pub bytes: u64,
    /// Bytes of files skipped because the destination already existed and the
    /// action was skip. Counted in progress so skipped files appear completed,
    /// without feeding throughput measurements (`lane_done`).
    pub skipped_bytes: u64,
    /// Bytes written by files that failed for good. They stay in the progress
    /// readout: a file that fails after its last byte must not make the bar
    /// run backwards, and the final error report counts what was processed.
    pub failed_bytes: u64,
    /// Indices of completed top-level tasks, in completion order.
    pub completed: Vec<usize>,
    pub reused: std::collections::HashSet<usize>,
    /// Final destinations that differ from the task's planned one (keep-both).
    pub destinations: BTreeMap<usize, PathBuf>,
    /// The completed top-level tasks themselves (source and planned destination).
    pub completed_tasks: BTreeMap<usize, FileTask>,
    pub revisions: BTreeMap<usize, String>,
    /// Tasks skipped because the destination existed and the action was skip.
    pub skipped: Vec<(usize, FileTask)>,
    /// Files that could not be transferred, in failure order.
    pub failed: Vec<(usize, TaskFailure)>,
    /// A directory walk failed; nothing after it was scheduled.
    pub scan_error: Option<String>,
    /// The destination is full: the pass handed out no file after the one
    /// that met it, and this is that file's error. What was not started is
    /// neither copied nor failed; the caller reports it as pending.
    pub stopped: Option<String>,
    pub cancelled: bool,
    /// The large files the pass did not finish and left on the drive to be
    /// continued, as the drive has them when the pass ends.
    pub kept_files: Vec<KeptFile>,
    /// What the failures of the files not yet done said was kept, by file.
    told_kept: BTreeMap<usize, KeptFile>,
    #[cfg(test)]
    pub retained_tasks_peak: usize,
}

impl CopyResult {
    fn new() -> Self {
        Self {
            bytes: 0,
            skipped_bytes: 0,
            failed_bytes: 0,
            completed: Vec::new(),
            reused: Default::default(),
            destinations: BTreeMap::new(),
            completed_tasks: BTreeMap::new(),
            revisions: BTreeMap::new(),
            skipped: Vec::new(),
            failed: Vec::new(),
            scan_error: None,
            stopped: None,
            cancelled: false,
            kept_files: Vec::new(),
            told_kept: BTreeMap::new(),
            #[cfg(test)]
            retained_tasks_peak: 0,
        }
    }

    /// Takes note of how a try at file `index` ended. A file that was kept
    /// stays noted until a later try finishes it: a try that fails before it
    /// comes to the file (a source that cannot be opened) leaves it where it
    /// is, which is why the drive is asked when the pass ends
    /// ([`kept_on_the_drive`]).
    fn note_kept(&mut self, index: usize, status: &Result<FileOutcome, Failure>) {
        match status {
            Ok(_) => {
                self.told_kept.remove(&index);
            }
            Err(failure) => {
                if let Some(file) = failure.kept.as_deref() {
                    self.told_kept.insert(index, file.clone());
                }
            }
        }
    }
}

/// What is left of the files a pass was told were kept.
///
/// `discard`: the user cancelled. The files that were being copied deleted
/// what they had; a file that waited for its next round is deleted here, so
/// that nothing of a cancelled transfer stays on the drive.
fn kept_on_the_drive(told: BTreeMap<usize, KeptFile>, discard: bool) -> Vec<KeptFile> {
    if discard {
        for file in told.values() {
            if let Err(error) = file.discard() {
                log::warn!(
                    "A file kept to be continued could not be deleted [{}]: {error}",
                    file.staged.display()
                );
            }
        }
        return Vec::new();
    }
    // One listing per folder, whatever number of its files were kept.
    let mut folders: BTreeMap<PathBuf, Vec<KeptFile>> = BTreeMap::new();
    let now = SystemTime::now();
    told.into_values()
        .filter_map(|file| {
            let folder = file.destination.parent()?.to_path_buf();
            folders
                .entry(folder)
                .or_insert_with_key(|folder| sumafile_transfer::journal::kept_files(folder, now))
                .iter()
                .find(|there| {
                    there.staged == file.staged
                        && there.destination == file.destination
                        && there.generation == file.generation
                })
                .cloned()
        })
        .collect()
}

impl CopyResult {
    /// The error a caller that handles one failure at a time should see.
    #[cfg(test)]
    pub(crate) fn first_error(&self) -> Option<String> {
        if self.cancelled {
            return Some(crate::transfer_reliability::CANCELLED_MESSAGE.to_string());
        }
        if let Some(error) = &self.scan_error {
            return Some(error.clone());
        }
        self.failed
            .first()
            .map(|(_, failure)| failure.failure.message.clone())
    }

    #[cfg(test)]
    pub(crate) fn first_failure(&self) -> Option<(usize, String)> {
        if self.cancelled {
            return Some((
                usize::MAX,
                crate::transfer_reliability::CANCELLED_MESSAGE.to_string(),
            ));
        }
        self.failed
            .first()
            .map(|(index, failure)| (*index, failure.failure.message.clone()))
    }
}

/// What is known of a destination folder before it is asked for.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Known {
    /// Nothing: the drive is asked.
    Unknown,
    /// The listing of the folder above shows it, as a folder.
    There,
    /// The listing of the folder above holds nothing of its name, or the
    /// pass has just created the folder above.
    Absent,
}

/// A folder that waits to be read: its depth, its selected folder, source
/// and destination, the answer in force, and what the pass's saved scan
/// knows the folder by, with whether an earlier pass left it finished and
/// what the folder above says of it at the destination.
type QueuedFolder = (
    usize,
    usize,
    PathBuf,
    PathBuf,
    ConflictAction,
    (Option<usize>, bool, Known),
);

struct DirQueue {
    dirs: VecDeque<QueuedFolder>,
    active_checkers: usize,
    done: bool,
}

struct CreatedDirectory {
    depth: usize,
    root_index: usize,
    src: PathBuf,
    dst: PathBuf,
    #[cfg(windows)]
    created: Option<(sumafile_transfer::staging::FileIdentity, String)>,
    #[cfg(windows)]
    after_metadata: std::sync::OnceLock<String>,
}

#[cfg(windows)]
impl CreatedDirectory {
    fn restore(&self) -> Result<(), String> {
        use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
            FILE_READ_ATTRIBUTES, FILE_WRITE_ATTRIBUTES,
        };
        let (expected, _) = self.created.as_ref().ok_or("missing folder identity")?;
        let source = fs::symlink_metadata(&self.src).map_err(|e| e.to_string())?;
        let handle = fs::OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&self.dst)
            .map_err(|e| e.to_string())?;
        let target = handle.metadata().map_err(|e| e.to_string())?;
        if !target.is_dir()
            || !source.is_dir()
            || (source.file_attributes() | target.file_attributes()) & FILE_ATTRIBUTE_REPARSE_POINT
                != 0
            || sumafile_transfer::staging::file_id_from_handle(&handle) != Some(*expected)
        {
            return Err("folder changed during transfer".to_owned());
        }
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, &self.dst);
        let result = simplefile_core::file_ops::apply_basic_metadata_to_handle(&handle, &source);
        let _ = self
            .after_metadata
            .set(sumafile_transfer::staging::published_revision(&handle).unwrap_or_default());
        result
    }

    fn revision(self) -> String {
        // A cancelled pass does not set metadata. Its original creation time is still current.
        self.after_metadata
            .into_inner()
            .or_else(|| self.created.map(|pair| pair.1))
            .unwrap_or_default()
    }
}

#[derive(Default)]
struct MarchState {
    created_dirs: Vec<CreatedDirectory>,
    source_dirs: Vec<(usize, usize, PathBuf, SourceVersion)>,
    dir_failures: Vec<TaskFailure>,
    /// What became of the own metadata of the folders a move made, or found
    /// there and gave its metadata, counted as carried, or left with its own
    /// (`existing_folder`), by root and source folder: what retiring each
    /// source folder needs.
    #[cfg_attr(not(windows), allow(dead_code))]
    folder_metadata: Vec<(usize, PathBuf, simplefile_core::file_ops::FolderMetadata)>,
}

/// Outcome of one selected directory after the walk, metadata and promotion.
pub(crate) struct RootOutcome {
    pub manifest: TreeCopyManifest,
    pub changes: Option<super::TransferChanges>,
    /// The root itself could not be created, promoted or recovered.
    pub error: Option<Failure>,
    /// For a move: what became of the own metadata of each source folder, by
    /// source folder, whether this pass made its folder or found it there
    /// (`existing_folder`). A folder not named here had nothing of its own to
    /// carry, or this pass did not reach it.
    pub folder_metadata:
        std::collections::HashMap<PathBuf, simplefile_core::file_ops::FolderMetadata>,
}

pub(crate) struct SelectionResult {
    pub copy: CopyResult,
    pub roots: Vec<RootOutcome>,
    /// Directories that could not be read, created or published (not files).
    pub dir_failures: Vec<TaskFailure>,
}

/// Open a real directory for merging or create it exclusively. Only the creator
/// owns it for Undo, including when two transfers reach the same path together.
///
/// `known` is what the folder above says of it. A folder that is known to be
/// there is not asked for, and one known to be absent is created without a
/// look; a folder that came since is found by the refusal to create it.
/// Returns whether the pass created the folder. One that was there is still
/// to be searched for what an interrupted transfer left ([`recover`]).
fn prepare_directory(path: &Path, allow_merge: bool, known: Known) -> Result<bool, Failure> {
    let there = match known {
        Known::There => true,
        Known::Absent => false,
        Known::Unknown => super::execute::is_real_directory(path),
    };
    if !there {
        sumafile_transfer::ops::record(sumafile_transfer::ops::Op::CreateDir, path);
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::CreateDir, path);
        #[cfg(test)]
        if scan_seams::is(scan_seams::Seam::CreatingFails, path) {
            return Err(Failure::io(
                "Create destination directory",
                path,
                std::io::Error::from(std::io::ErrorKind::PermissionDenied),
            ));
        }
        match fs::create_dir(path) {
            Ok(()) => return Ok(true),
            Err(error) if simplefile_core::path_conflict::is_already_exists_error(&error) => {
                if !super::execute::is_real_directory(path) {
                    return Err(Failure::conflict(format!(
                        "destination exists with a different type: {}",
                        path.display()
                    )));
                }
            }
            Err(error) => return Err(Failure::io("Create destination directory", path, error)),
        }
    }
    if !allow_merge {
        return Err(Failure::conflict(
            crate::transfer_staging::conflict_for_existing_destination(path),
        ));
    }
    Ok(false)
}

/// The search of a destination folder that was there for what an
/// interrupted transfer left in it, which is put right before the pass
/// writes there.
fn recover(folder: &Path) -> Result<(), Failure> {
    crate::transfer_journal::recover_directory(folder)?;
    Ok(())
}

/// Walk every selected directory with `rclone fs/march`-style multi-checker
/// traversal and feed the shared worker pool together with the top-level files.
/// Directory traversal reuses `DirEntry::file_type()` and `DirEntry::metadata()`
/// (cached from `FindFirstFileW`/`FindNextFileW` on Windows). All checkers and
/// file workers are joined before cleanup or directory metadata preservation.
pub(crate) fn copy_selection(
    roots: &[RootTask],
    files: Vec<FileTask>,
    ctx: &CopyContext<'_>,
    completed_bytes: &mut u64,
    session: &mut Session<'_>,
    scans: &Scans,
) -> SelectionResult {
    let cancel = ctx.progress.cancel;
    // What the task's threads share: whether it is paused.
    let shared = ctx.progress.task;
    let total_bytes = ctx.progress.total_bytes;
    let total_files = ctx.progress.total_files;
    let completed_files = ctx.progress.completed_files;
    // The bytes of the files the scan settles itself: they are at the
    // destination already, and no worker sees them.
    let settled = AtomicU64::new(0);
    let settled = &settled;
    // How two files are told apart from their listings.
    let check = check_of(ctx.policy.check_mode);
    // The folders read at once at the source and at the destination. A
    // thread reads one folder at one side at a time, so there are as many
    // threads as both sides may read together.
    // The session sets and tunes how many: in Custom the number of each
    // side, in the automatic modes what lists the most entries.
    let sides = session.scan();
    // A listing that fails for a moment is tried again as a file's read is.
    let tries = (ctx.policy.low_level_retry_limit(), ctx.policy.retry_sleep());
    let limiter = session.limiter.clone();
    let checker_count = session.scanners_at_most();
    let channel_cap = ctx.policy.backlog_limit().clamp(64, 8192);

    let march_state = Mutex::new(MarchState::default());
    // What making each selected folder ready told. The scanners make them
    // ready like every other folder, several at a time: one after another
    // before the scan began, 300 selected folders on a share were 300
    // visits in a row.
    let merged_roots: Vec<AtomicBool> = roots.iter().map(|_| AtomicBool::new(false)).collect();
    let root_errors: Mutex<Vec<Option<Failure>>> = Mutex::new(vec![None; roots.len()]);
    let initial_dirs: VecDeque<_> = roots
        .iter()
        .enumerate()
        .map(|(root_index, root)| {
            (
                0usize,
                root_index,
                root.source.clone(),
                root.destination.clone(),
                if root.conflict == ConflictAction::KeepBoth {
                    ConflictAction::Error
                } else {
                    root.conflict
                },
                // Known when a scanner takes the selected folder.
                (None, false, Known::Unknown),
            )
        })
        .collect();

    let actual_checkers = if initial_dirs.is_empty() {
        0
    } else {
        checker_count
    };
    let dir_queue = (
        Mutex::new(DirQueue {
            done: initial_dirs.is_empty(),
            dirs: initial_dirs,
            active_checkers: 0,
        }),
        Condvar::new(),
    );
    let march_stop = AtomicBool::new(false);
    let (task_tx, task_rx) = mpsc::sync_channel::<Result<FileTask, String>>(channel_cap);
    let task_rx = Mutex::new(Some(task_rx));
    let roots_ref = roots;
    let mut pending_files: VecDeque<FileTask> = files.into_iter().collect();

    let merged_roots = &merged_roots;
    let root_errors = &root_errors;
    let (sides, limiter) = (&*sides, &*limiter);
    // A receipt for each selected folder; only one that is merged into
    // gets entries, and only its receipt is handed on.
    let mut changes: Vec<_> = roots
        .iter()
        .map(|_| super::TransferChanges::default())
        .collect();
    let copy_res = std::thread::scope(|march_scope| {
        for _ in 0..actual_checkers {
            let dir_queue = &dir_queue;
            let march_state = &march_state;
            let march_stop = &march_stop;
            let task_tx = task_tx.clone();
            march_scope.spawn(move || {
                let _scanning = sides.scanning();
                loop {
                    let (depth, root_index, src_dir, dst_dir, conflict, queued_scan) = {
                        let mut q = dir_queue.0.lock().expect("dir queue lock poisoned");
                        loop {
                            if q.done || march_stop.load(Ordering::Acquire) {
                                q.done = true;
                                dir_queue.1.notify_all();
                                return;
                            }
                            if let Some(item) = q.dirs.pop_front() {
                                q.active_checkers += 1;
                                break item;
                            }
                            if q.active_checkers == 0 {
                                q.done = true;
                                dir_queue.1.notify_all();
                                return;
                            }
                            q = dir_queue.1.wait(q).expect("dir queue condvar poisoned");
                        }
                    };
                    let root = &roots_ref[root_index];
                    let network = root.network;
                    let delete_source = root.delete_source;
                    // What the pass's saved scan knows this folder by.
                    let scan_folder = std::cell::Cell::new(queued_scan.0);

                    let step_res = (|| -> Result<(), Failure> {
                        // A paused task reads no further folder. A pass that
                        // ended meanwhile is not kept waiting for Resume.
                        let ended =
                            || cancel.load(Ordering::Relaxed) || march_stop.load(Ordering::Acquire);
                        shared.wait_while_paused_until(&ended);
                        if cancel.load(Ordering::Relaxed) {
                            return Err(Failure::cancelled());
                        }
                        if depth >= 1024 {
                            return Err(Failure::from(
                                "Directory nesting exceeds the safe transfer limit",
                            ));
                        }
                        // A pass that ended while this folder waited for its
                        // turn at a side: cancelled, or stopped by the workers.
                        let stopped = || {
                            if cancel.load(Ordering::Relaxed) {
                                Err(Failure::cancelled())
                            } else {
                                Ok(())
                            }
                        };
                        // What an earlier pass saved of a selected folder is
                        // asked when a scanner takes it. One it left whole
                        // is not touched: it is merged into, and nothing is
                        // added to it.
                        // What is known of the folder at the destination
                        // before it is asked for.
                        let mut known = queued_scan.2;
                        let finished_before = if depth == 0 {
                            let mut before = scans.state(root_index, "");
                            if before != State::Unknown {
                                if super::execute::is_real_directory(&dst_dir) {
                                    known = Known::There;
                                } else {
                                    // What was saved is of a folder that is
                                    // gone: nothing of it holds, and the
                                    // folder is read and copied as any other.
                                    scans.distrust(root_index);
                                    before = State::Unknown;
                                }
                            }
                            match before {
                                State::Whole => {
                                    scans.whole(root_index, None, "");
                                    sides.not_read.fetch_add(1, Ordering::Relaxed);
                                    merged_roots[root_index].store(true, Ordering::Release);
                                    return Ok(());
                                }
                                state => {
                                    scan_folder.set(scans.folder(root_index, None, ""));
                                    state == State::Finished
                                }
                            }
                        } else {
                            queued_scan.1
                        };
                        let scan_folder = scan_folder.get();
                        // One visit of the destination: the folder is made
                        // ready, and listed when it was there before the pass.
                        // A folder an earlier pass left finished is not
                        // visited: every file directly in it was there.
                        let list = |folder: &Path| {
                            let mut again =
                                Again::new(tries, &sides.destination, shared, cancel, limiter);
                            let listing = destination_table(folder, &src_dir, &mut again);
                            if let Some(listing) = &listing {
                                sides
                                    .destination
                                    .entries
                                    .fetch_add(listing.table.len() as u64, Ordering::Relaxed);
                            }
                            listing
                        };
                        let (created_here, mut there, comparing) = if finished_before {
                            sides.not_read.fetch_add(1, Ordering::Relaxed);
                            if depth == 0 {
                                merged_roots[root_index].store(true, Ordering::Release);
                            }
                            (false, None, false)
                        } else {
                            let Some(_visit) = sides.destination.permits.take(&ended) else {
                                return stopped();
                            };
                            #[cfg(test)]
                            scan_seams::visit(Side::Destination, &dst_dir);
                            #[cfg(test)]
                            let comparing = !scan_seams::is(scan_seams::Seam::CompareOff, &dst_dir);
                            #[cfg(not(test))]
                            let comparing = true;
                            // A folder that was there before the pass is listed
                            // once, and its files are settled from the two
                            // lists. Not for a move within one volume with
                            // nothing decided: it renames each file, the rename
                            // refuses a name that is taken, and nothing is asked
                            // about a file before it, so that a list would save
                            // nothing.
                            let lists = comparing
                                && !(delete_source
                                    && conflict == ConflictAction::Error
                                    && super::plan::same_volume(&src_dir, &dst_dir));
                            // What the folder above says of this one is
                            // gone by only when the folder is then listed,
                            // which tells when it was wrong.
                            if !lists && known == Known::There {
                                known = Known::Unknown;
                            }
                            let allow_merge = if depth > 0 {
                                conflict != ConflictAction::CreateOnly
                            } else {
                                !matches!(
                                    root.conflict,
                                    ConflictAction::KeepBoth | ConflictAction::CreateOnly
                                )
                            };
                            // The folder is made ready. One the pass created
                            // holds nothing: every file is absent. One that was
                            // there is searched for what an interrupted
                            // transfer left, which is put right before
                            // anything is compared or written. Its listing
                            // says whether there is anything to search for:
                            // the search is made when the listing shows a
                            // record, and when there is no listing.
                            #[cfg(windows)]
                            let mut own = None;
                            let ready = (|| -> Result<(bool, Option<Table>), Failure> {
                                super::drives::check_media(shared, &src_dir, &dst_dir)?;
                                #[cfg(windows)]
                                {
                                    use simplefile_core::file_ops::{
                                        DirectoryMetadata, StreamsNotCopied,
                                    };
                                    let metadata = DirectoryMetadata::read(&src_dir)
                                        .map_err(|message| Failure::new(message, false))?;
                                    let unsupported = metadata.unsupported_at(&dst_dir);
                                    #[cfg(test)]
                                    let unsupported = unsupported
                                        || super::execute::test_faults::streams_unsupported(
                                            &dst_dir,
                                        );
                                    if unsupported {
                                        let warning = super::execute::metadata_not_copied(
                                            &src_dir,
                                            &dst_dir,
                                            StreamsNotCopied::Unsupported,
                                            shared,
                                        )?;
                                        log::warn!("{warning}");
                                    }
                                    own = Some(metadata);
                                }
                                if prepare_directory(&dst_dir, allow_merge, known)? {
                                    return Ok((true, None));
                                }
                                if !lists {
                                    recover(&dst_dir)?;
                                    return Ok((false, None));
                                }
                                match list(&dst_dir) {
                                    Some(listing) if !listing.records => {
                                        Ok((false, Some(listing.table)))
                                    }
                                    Some(_) => {
                                        recover(&dst_dir)?;
                                        Ok((false, list(&dst_dir).map(|listing| listing.table)))
                                    }
                                    None => {
                                        // It cannot be listed. When only the
                                        // folder above said that it is there,
                                        // it may have gone since: it is asked
                                        // for itself, and made if it is gone.
                                        if known == Known::There
                                            && prepare_directory(
                                                &dst_dir,
                                                allow_merge,
                                                Known::Unknown,
                                            )?
                                        {
                                            return Ok((true, None));
                                        }
                                        recover(&dst_dir)?;
                                        Ok((false, None))
                                    }
                                }
                            })();
                            let (created, there) = match ready {
                                Ok(ready) => ready,
                                // A selected folder that cannot be made ready is
                                // reported as that selection, not as a folder
                                // met on the way.
                                Err(error) if depth == 0 => {
                                    root_errors.lock().expect("root errors lock poisoned")
                                        [root_index] = Some(error);
                                    return Ok(());
                                }
                                Err(error) => return Err(error),
                            };
                            #[cfg(windows)]
                            let initial = created
                                .then(|| sumafile_transfer::staging::directory_revision(&dst_dir))
                                .flatten();
                            // A server can refuse metadata despite advertising support.
                            // Require the same explicit decision before walking its children.
                            #[cfg(windows)]
                            {
                                use simplefile_core::file_ops::{FolderMetadata, StreamsNotCopied};
                                super::drives::check_media(shared, &src_dir, &dst_dir)?;
                                let metadata = own
                                    .expect("folder metadata checked before creation")
                                    .apply(&src_dir, &dst_dir, created, delete_source)
                                    .map_err(|error| Failure::new(error, false))?;
                                match &metadata {
                                    FolderMetadata::Dropped => {
                                        let warning = super::execute::metadata_not_copied(
                                            &src_dir,
                                            &dst_dir,
                                            StreamsNotCopied::Unsupported,
                                            shared,
                                        )?;
                                        log::warn!("{warning}");
                                    }
                                    FolderMetadata::Failed(reason) if !delete_source || created => {
                                        return Err(Failure::new(
                                            format!(
                                                "Preserve folder metadata [{}]: {reason}",
                                                src_dir.display()
                                            ),
                                            false,
                                        ));
                                    }
                                    FolderMetadata::Carried => {
                                        shared.streams_preserved(&src_dir, &dst_dir)
                                    }
                                    _ => {}
                                }
                                if delete_source
                                    && metadata
                                        != simplefile_core::file_ops::FolderMetadata::Untouched
                                {
                                    march_state
                                        .lock()
                                        .expect("march state lock poisoned")
                                        .folder_metadata
                                        .push((root_index, src_dir.clone(), metadata));
                                }
                            }
                            if depth == 0 {
                                merged_roots[root_index].store(
                                    // Even a brand new copy may contain later additions by the
                                    // time Undo runs. Record its exact children, never trash the tree.
                                    !delete_source
                                        || !created
                                        || (root.retry
                                            && root.conflict != ConflictAction::CreateOnly),
                                    Ordering::Release,
                                );
                            }
                            if created {
                                march_state
                                    .lock()
                                    .expect("march state lock poisoned")
                                    .created_dirs
                                    .push(CreatedDirectory {
                                        depth,
                                        root_index,
                                        src: src_dir.clone(),
                                        dst: dst_dir.clone(),
                                        #[cfg(windows)]
                                        created: initial,
                                        #[cfg(windows)]
                                        after_metadata: std::sync::OnceLock::new(),
                                    });
                            }
                            (created, there, comparing)
                        };
                        let listed_at = Instant::now();

                        // The source's turn: the folder is listed, and its
                        // entries are handed on as they come.
                        let Some(_listing) = sides.source.permits.take(&ended) else {
                            return stopped();
                        };
                        // The destination's list was taken before the wait
                        // for this turn. After a long one it is taken again:
                        // what it says is there may have gone meanwhile.
                        let waited = listed_at.elapsed() > LIST_GOOD_FOR;
                        #[cfg(test)]
                        let waited = waited || scan_seams::is(scan_seams::Seam::Waited, &dst_dir);
                        if waited && there.is_some() {
                            let Some(_visit) = sides.destination.permits.take(&ended) else {
                                return stopped();
                            };
                            there = list(&dst_dir).map(|listing| listing.table);
                        }
                        #[cfg(test)]
                        scan_seams::visit(Side::Source, &src_dir);
                        // Only a move looks at these again, to delete each source
                        // directory it emptied. A copy would pay several requests
                        // per directory, and keep one record per directory for the
                        // whole transfer, for nothing.
                        if delete_source {
                            let version =
                                crate::transfer_staging::capture_source_version_for_path(&src_dir)?;
                            march_state
                                .lock()
                                .expect("march state lock poisoned")
                                .source_dirs
                                .push((depth, root_index, src_dir.clone(), version));
                        }
                        let merged = merged_roots[root_index].load(Ordering::Acquire);

                        let mut again = Again::new(tries, &sides.source, shared, cancel, limiter);
                        // The entries this listing has handed on, by name. A
                        // listing that breaks off is tried again from its start,
                        // and leaves out what its earlier tries handed on.
                        let mut handed: Vec<std::ffi::OsString> = Vec::new();
                        let mut earlier: HashSet<std::ffi::OsString> = HashSet::new();
                        loop {
                            // `true` when the folder was read to its end.
                            let listing = (|| -> Result<bool, Failure> {
                                sumafile_transfer::ops::record(
                                    sumafile_transfer::ops::Op::List,
                                    &src_dir,
                                );
                                #[cfg(test)]
                                if let Some(error) = scan_seams::breaks(Side::Source, &src_dir, 0) {
                                    return Err(Failure::io("Read directory", &src_dir, error));
                                }
                                let entries = fs::read_dir(&src_dir)
                                    .map_err(|e| Failure::io("Read directory", &src_dir, e))?;
                                #[cfg(test)]
                                let mut read = 0usize;

                                for entry_res in entries {
                                    #[cfg(test)]
                                    {
                                        read += 1;
                                        if let Some(error) =
                                            scan_seams::breaks(Side::Source, &src_dir, read)
                                        {
                                            return Err(Failure::io(
                                                "Read directory",
                                                &src_dir,
                                                error,
                                            ));
                                        }
                                    }
                                    if march_stop.load(Ordering::Acquire) {
                                        return Ok(false);
                                    }
                                    shared.wait_while_paused_until(&ended);
                                    if march_stop.load(Ordering::Acquire) {
                                        return Ok(false);
                                    }
                                    if cancel.load(Ordering::Relaxed) {
                                        return Err(Failure::cancelled());
                                    }
                                    let entry = entry_res
                                        .map_err(|e| Failure::io("Read directory", &src_dir, e))?;
                                    let name = entry.file_name();
                                    if earlier.contains(&name) {
                                        continue;
                                    }
                                    // An entry is noted once it is handed on, counted
                                    // or left out: an error before that leaves it to
                                    // the next try at this listing.
                                    let goes_on = 'entry: {
                                        let child_src = entry.path();
                                        if root.left_to_items.contains(&child_src) {
                                            // Its outcome comes with an item
                                            // of its own, which the scan of
                                            // this folder does not hear of.
                                            scans.spoil(root_index, scan_folder);
                                            break 'entry true;
                                        }
                                        let child_dst = dst_dir.join(entry.file_name());
                                        let file_type = match entry.file_type() {
                                            Ok(ft) => ft,
                                            Err(_) => fs::symlink_metadata(&child_src)
                                                .map_err(|e| {
                                                    Failure::io("Inspect source", &child_src, e)
                                                })?
                                                .file_type(),
                                        };
                                        if file_type.is_dir() {
                                            // A folder an earlier pass left
                                            // whole is not read, nor is
                                            // anything below it.
                                            let relative = child_dst
                                                .strip_prefix(&root.destination)
                                                .unwrap_or(&child_dst)
                                                .to_string_lossy()
                                                .into_owned();
                                            // What was saved of it holds only
                                            // while it is there: as its
                                            // parent's listing shows it, or,
                                            // below a folder that is not
                                            // listed, as the scan had it.
                                            let shown = finished_before
                                                || there.as_ref().is_some_and(|table| {
                                                    table
                                                        .any_spelling(&entry.file_name())
                                                        .is_some_and(|there| {
                                                            there.kind == Kind::Folder
                                                        })
                                                });
                                            let before = if shown {
                                                scans.state(root_index, &relative)
                                            } else {
                                                State::Unknown
                                            };
                                            if before == State::Whole {
                                                scans.whole(root_index, scan_folder, &relative);
                                                sides.not_read.fetch_add(1, Ordering::Relaxed);
                                                break 'entry true;
                                            }
                                            let child =
                                                scans.folder(root_index, scan_folder, &relative);
                                            // What this folder's list says
                                            // of the one below it; nothing
                                            // can have a name in a folder
                                            // the pass has just created.
                                            let known = match &there {
                                                Some(table) => {
                                                    match table.find(&entry.file_name()) {
                                                        There::Named(there)
                                                            if there.kind == Kind::Folder =>
                                                        {
                                                            Known::There
                                                        }
                                                        There::Nothing => Known::Absent,
                                                        _ => Known::Unknown,
                                                    }
                                                }
                                                None if comparing && created_here => Known::Absent,
                                                None => Known::Unknown,
                                            };
                                            let mut q = dir_queue
                                                .0
                                                .lock()
                                                .expect("dir queue lock poisoned");
                                            q.dirs.push_back((
                                                depth + 1,
                                                root_index,
                                                child_src,
                                                child_dst,
                                                conflict,
                                                (child, before == State::Finished, known),
                                            ));
                                            dir_queue.1.notify_one();
                                        } else {
                                            if finished_before {
                                                // Every file directly in this
                                                // folder was there when an
                                                // earlier pass ended: none is
                                                // looked at, or counted.
                                                break 'entry true;
                                            }
                                            let symlink = file_type.is_symlink();
                                            let facts = if symlink {
                                                None
                                            } else {
                                                Some(match entry.metadata() {
                                                    Ok(m) => m,
                                                    Err(_) => fs::symlink_metadata(&child_src)
                                                        .map_err(|e| {
                                                            Failure::io(
                                                                "Inspect source",
                                                                &child_src,
                                                                e,
                                                            )
                                                        })?,
                                                })
                                            };
                                            let size = facts.as_ref().map_or(0, fs::Metadata::len);
                                            total_bytes.fetch_add(size, Ordering::Relaxed);
                                            total_files.fetch_add(1, Ordering::Relaxed);
                                            let decision = match (&there, &facts) {
                                                (Some(table), Some(facts)) => compare::decide(
                                                    &listed(file_type, facts),
                                                    table.find(&entry.file_name()),
                                                    conflict.answer(),
                                                    check,
                                                    delete_source,
                                                ),
                                                // Nothing can have a name in a folder the
                                                // pass has just created.
                                                (None, Some(_)) if comparing && created_here => {
                                                    Decision::Absent
                                                }
                                                _ => Decision::Worker,
                                            };
                                            if decision == Decision::Settled {
                                                // It is there already: done, as the worker
                                                // reports a file it skips, and no worker
                                                // sees it.
                                                settled.fetch_add(size, Ordering::Relaxed);
                                                completed_files.fetch_add(1, Ordering::Relaxed);
                                                break 'entry true;
                                            }
                                            let task = FileTask {
                                                source: child_src,
                                                destination: child_dst,
                                                size,
                                                network,
                                                conflict,
                                                symlink,
                                                top_level: false,
                                                merge_root: merged.then_some(root_index),
                                                delete_source,
                                                // Only an item is this task's own earlier
                                                // copy when the destination holds the same
                                                // bytes. A file in a folder the walk meets
                                                // again was not reached, or it would have been
                                                // reported and come back as an item: what the
                                                // destination holds was there before.
                                                retry: false,
                                                in_new_folder: created_here,
                                                absent: decision == Decision::Absent,
                                                scan: scan_folder
                                                    .map(|folder| (root_index, folder)),
                                            };
                                            scans.file_sent(root_index, scan_folder);
                                            // A listing that waits for the copy
                                            // to take its files is not what the
                                            // source is measured by.
                                            let sent = match task_tx.try_send(Ok(task)) {
                                                Err(mpsc::TrySendError::Full(task)) => {
                                                    sides
                                                        .source
                                                        .held_up
                                                        .fetch_add(1, Ordering::Relaxed);
                                                    let sent = task_tx.send(task).is_ok();
                                                    sides
                                                        .source
                                                        .held_up
                                                        .fetch_sub(1, Ordering::Relaxed);
                                                    sent
                                                }
                                                sent => sent.is_ok(),
                                            };
                                            if !sent {
                                                break 'entry false;
                                            }
                                        }
                                        true
                                    };
                                    sides.source.entries.fetch_add(1, Ordering::Relaxed);
                                    handed.push(name);
                                    if !goes_on {
                                        return Ok(false);
                                    }
                                }
                                Ok(true)
                            })();
                            match listing {
                                Ok(read_to_its_end) => {
                                    if read_to_its_end {
                                        scans.listed(root_index, scan_folder);
                                    }
                                    return Ok(());
                                }
                                Err(error) => {
                                    again.wait(error, &src_dir, &dst_dir)?;
                                    earlier.extend(handed.drain(..));
                                }
                            }
                        }
                    })();

                    if let Err(err) = step_res {
                        if err.is_cancelled() {
                            if !march_stop.swap(true, Ordering::AcqRel) {
                                let _ = task_tx.send(Err(err.message));
                            }
                            let mut q = dir_queue.0.lock().expect("dir queue lock poisoned");
                            q.active_checkers = q.active_checkers.saturating_sub(1);
                            q.done = true;
                            dir_queue.1.notify_all();
                            return;
                        }
                        // One unreadable or conflicting directory does not stop the
                        // rest of the selection; it is reported with its subtree.
                        scans.spoil(root_index, scan_folder.get());
                        march_state
                            .lock()
                            .expect("march state lock poisoned")
                            .dir_failures
                            .push(TaskFailure {
                                source: src_dir.clone(),
                                destination: dst_dir.clone(),
                                failure: err,
                            });
                    }

                    let mut q = dir_queue.0.lock().expect("dir queue lock poisoned");
                    q.active_checkers = q.active_checkers.saturating_sub(1);
                    if q.active_checkers == 0 && q.dirs.is_empty() {
                        q.done = true;
                        dir_queue.1.notify_all();
                        return;
                    }
                }
            });
        }
        drop(task_tx);

        let mut next_task = || -> Result<Option<FileTask>, String> {
            if let Some(task) = pending_files.pop_front() {
                return Ok(Some(task));
            }
            let guard = task_rx.lock().expect("task rx lock poisoned");
            let Some(rx) = guard.as_ref() else {
                return Ok(None);
            };
            match rx.recv() {
                Ok(Ok(task)) => Ok(Some(task)),
                Ok(Err(error)) => Err(error),
                Err(_) => Ok(None),
            }
        };

        let mut completed = |task: &FileTask,
                             destination: &Path,
                             revision: Option<&str>,
                             reused: bool|
         -> Result<(), String> {
            if let Some(index) = task.merge_root {
                let relative = destination
                    .strip_prefix(&roots_ref[index].destination)
                    .expect("file in merge root")
                    .to_string_lossy()
                    .into_owned();
                let receipt = &mut changes[index];
                if !reused && !task.conflict.may_replace() {
                    receipt.files.push(relative);
                    if let Some(revision) = revision {
                        receipt.revisions.push(revision.to_owned());
                    }
                } else {
                    // Not undoable, and still moved: its labels follow.
                    receipt.replaced.push(relative);
                }
            }
            Ok(())
        };
        let res = copy_files_streaming_with_sink(
            &mut next_task,
            ctx.progress,
            session,
            *completed_bytes,
            &copy_task,
            Some(&mut completed),
            Scanned {
                settled,
                scans: Some(scans),
            },
        );

        march_stop.store(true, Ordering::Release);
        let _ = task_rx.lock().expect("task rx lock poisoned").take();
        {
            let mut q = dir_queue.0.lock().expect("dir queue lock poisoned");
            q.done = true;
            dir_queue.1.notify_all();
        }
        res
    });

    *completed_bytes = completed_bytes
        .saturating_add(copy_res.bytes)
        .saturating_add(copy_res.skipped_bytes);
    // The marks still held back are written only by a pass that ended as
    // it should.
    scans.end(!copy_res.cancelled && copy_res.stopped.is_none() && copy_res.scan_error.is_none());

    let mut state = march_state.into_inner().expect("march state lock poisoned");
    state.created_dirs.sort_by_key(|item| item.depth);
    state.source_dirs.sort_by_key(|item| item.0);
    let dir_failures = std::mem::take(&mut state.dir_failures);

    let root_errors = std::mem::take(&mut *root_errors.lock().expect("root errors lock poisoned"));
    let mut root_outcomes: Vec<RootOutcome> = root_errors
        .into_iter()
        .zip(changes)
        .zip(merged_roots)
        .map(|((error, changes), merged)| RootOutcome {
            changes: merged.load(Ordering::Acquire).then_some(changes),
            manifest: TreeCopyManifest::default(),
            error,
            folder_metadata: std::collections::HashMap::new(),
        })
        .collect();
    for (_, root_index, src, version) in state.source_dirs {
        root_outcomes[root_index]
            .manifest
            .source_dirs
            .push((src, version));
    }
    for (root_index, src, metadata) in state.folder_metadata {
        root_outcomes[root_index]
            .folder_metadata
            .insert(src, metadata);
    }

    if !copy_res.cancelled && copy_res.stopped.is_none() {
        // "Finishing" covers the folders' times too: they are set after the
        // last file, and on a share that takes a while.
        ctx.progress.finalizing(
            completed_bytes.saturating_add(copy_res.failed_bytes),
            roots
                .first()
                .map(|root| root.destination.to_string_lossy().to_string())
                .unwrap_or_default(),
        );
        restore_directory_metadata(
            &state.created_dirs,
            sides.destination.permits.limit(),
            shared,
        );
    }
    for directory in state.created_dirs {
        let index = directory.root_index;
        if let Some(changes) = &mut root_outcomes[index].changes {
            let relative = directory
                .dst
                .strip_prefix(&roots[index].destination)
                .expect("directory in merge root");
            changes
                .created_dirs
                .push(relative.to_string_lossy().into_owned());
            #[cfg(windows)]
            changes.directory_revisions.push(directory.revision());
        }
    }

    SelectionResult {
        copy: copy_res,
        roots: root_outcomes,
        dir_failures,
    }
}

/// Fewest created folders that are worth a second thread.
const DIRECTORIES_PER_METADATA_THREAD: usize = 64;

/// Give each folder the transfer created its source folder's times and its
/// read-only, hidden and system attributes, now that nothing is written into
/// it any more.
///
/// The folders do not depend on one another (setting a folder's times does
/// not touch its parent's), so they are shared out between up to `threads`
/// threads. One after another, each folder costs a few requests, and
/// on a share a tree of many folders spent that time after its last file.
fn restore_directory_metadata(
    created: &[CreatedDirectory],
    threads: usize,
    task: &sumafile_transfer::task::Task,
) {
    let restore = |directory: &CreatedDirectory| {
        let src = &directory.src;
        let dst = &directory.dst;
        if let Err(error) = super::drives::check_media(task, src, dst) {
            log::warn!(
                "Left folder metadata unchanged for {}: {error}",
                dst.display()
            );
            return;
        }
        // The source folder's facts by path, then its times and attributes
        // in one call through a handle opened on the copy.
        use sumafile_transfer::ops::{record, Op};
        record(Op::Stat, src);
        record(Op::Open, dst);
        record(Op::Query, dst);
        record(Op::Set, dst);
        #[cfg(windows)]
        let result = directory.restore();
        #[cfg(not(windows))]
        let result = simplefile_core::file_ops::preserve_basic_metadata(src, dst);
        if let Err(error) = result {
            log::warn!(
                "Could not preserve directory metadata for {}: {error}",
                dst.display()
            );
        }
    };
    let threads = threads
        .min(created.len() / DIRECTORIES_PER_METADATA_THREAD)
        .max(1);
    if threads == 1 {
        // Deepest first, as before.
        created.iter().rev().for_each(restore);
        return;
    }
    let next = std::sync::atomic::AtomicUsize::new(0);
    std::thread::scope(|scope| {
        for _ in 0..threads {
            scope.spawn(|| loop {
                let index = next.fetch_add(1, Ordering::Relaxed);
                let Some(directory) = created.len().checked_sub(index + 1) else {
                    break;
                };
                restore(&created[directory]);
            });
        }
    });
}

/// Walk one directory into `destination` (test and compatibility entry point).
#[cfg(test)]
pub(crate) fn copy_tree(
    source: &Path,
    destination: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: &mut u64,
    replace_existing: bool,
    session: &mut Session<'_>,
) -> Result<TreeCopyManifest, String> {
    let root = RootTask {
        source: source.to_path_buf(),
        destination: destination.to_path_buf(),
        network: ctx.network,
        conflict: if replace_existing {
            ConflictAction::Replace
        } else {
            ConflictAction::Error
        },
        delete_source: ctx.progress.operation_type == "move",
        retry: false,
        left_to_items: Arc::default(),
    };
    let mut result = copy_selection(
        &[root],
        Vec::new(),
        ctx,
        completed_bytes,
        session,
        &Scans::none(1),
    );
    if let Some(error) = result.copy.first_error() {
        return Err(error);
    }
    if let Some(failure) = result.dir_failures.first() {
        return Err(failure.failure.message.clone());
    }
    let outcome = result.roots.remove(0);
    match outcome.error {
        Some(error) => Err(error.message),
        None => Ok(outcome.manifest),
    }
}

fn copy_task(
    task: &FileTask,
    context: &CopyContext<'_>,
    copied: &mut u64,
) -> Result<FileOutcome, Failure> {
    // Nothing has this file's name: the pass created its folder, or the
    // folder's listing held no entry of the name. It is copied as a file is
    // in a new folder with nothing decided, without a look: no rule is
    // settled for it, and its name is not asked for. The rename that gives
    // it its name refuses one that was taken since. Then the mark was wrong,
    // and the file is handled once more below as it always was, by the
    // answer in force. Written directly a file has no such rename: it is
    // asked about first.
    // What the refused copy kept of a large file, to be finished by a rename.
    let mut kept = None;
    let mounted = super::cloud::matches(&context.policy, &task.source, &task.destination);
    if task.absent && !task.symlink && !context.policy.inplace && !mounted {
        let before = *copied;
        match copy_task_as(task, context, copied, ConflictAction::Error, true) {
            Err(failure) if failure.kind == FailureKind::Conflict => {
                *copied = before;
                kept = failure.kept;
            }
            outcome => return outcome,
        }
    }
    // A mounted file needs a fresh comparison and a revision guard in
    // copy_file_once, even if the earlier listing said the name was free.
    let decision = if mounted && !task.symlink {
        Ok(task.conflict)
    } else {
        task.conflict
            .for_file(&task.source, &task.destination, context.policy.check_mode)
    };
    let outcome = decision
        .and_then(|conflict| copy_task_as(task, context, copied, conflict, task.in_new_folder));
    let Some(kept) = kept else {
        return outcome;
    };
    match outcome {
        // The answer leaves the file that took the name: nothing will
        // finish the copy, and nothing of it stays.
        Ok(FileOutcome::Skipped) => {
            if let Err(error) = kept.discard() {
                log::warn!(
                    "A file that was kept could not be deleted [{}]: {error}",
                    kept.staged.display()
                );
            }
            Ok(FileOutcome::Skipped)
        }
        // The file failed before it came to what was kept, which is still
        // there for the next try: the failure says so, as the refused copy
        // would have, had it been the last word.
        Err(failure) if failure.kept.is_none() => Err(failure.keeping(*kept)),
        outcome => outcome,
    }
}

/// Copies or moves the file of `task` under `conflict`, the answer settled
/// for it.
fn copy_task_as(
    task: &FileTask,
    context: &CopyContext<'_>,
    copied: &mut u64,
    conflict: ConflictAction,
    in_new_folder: bool,
) -> Result<FileOutcome, Failure> {
    // A retried file whose destination already holds the same content (by the
    // selected check mode) was transferred by the attempt that reported the
    // failure: it is done, apart from a move's source that is still to delete.
    let retried = task.retry
        && task.conflict == ConflictAction::Error
        && !task.symlink
        && path_exists_no_follow(&task.destination);
    // Because of that delete, a move compares the bytes whatever the mode,
    // and takes the version of the source from the handle it compared: what
    // is deleted is then the file whose bytes are at the destination, and a
    // file saved under the source's name meanwhile is kept.
    if retried {
        super::drives::check_media(context.progress.task, &task.source, &task.destination)?;
    }
    let moved_already = if retried && task.delete_source {
        crate::transfer_staging::matched_move_destination(&task.source, &task.destination)?
    } else {
        None
    };
    let already_copied = moved_already.is_some()
        || (retried
            && !task.delete_source
            && !super::cloud::matches(&context.policy, &task.source, &task.destination)
            && crate::transfer_staging::retried_file_already_transferred(
                &task.source,
                &task.destination,
                context.policy.check_mode,
                false,
            )
            .unwrap_or(false));
    if task.delete_source && !already_copied {
        if let Some(renamed) =
            super::execute::move_by_rename(&task.source, &task.destination, conflict, context)
        {
            let outcome = renamed?;
            if let FileOutcome::Copied { .. } = &outcome {
                // Renamed in place: done, and no byte was transferred.
                *copied = copied.saturating_add(task.size);
                context
                    .progress
                    .complete_file(*copied, task.source.to_string_lossy().into());
            }
            return Ok(outcome);
        }
    }
    let mut matched_destination = None;
    let mut outcome = if already_copied {
        let version = match moved_already {
            Some((version, destination)) => {
                // What a first pass does between the copy and the delete,
                // and the pass that failed may not have done.
                super::execute::finish_reused_move(
                    context.progress.task,
                    &task.source,
                    &task.destination,
                    &destination,
                )?;
                matched_destination = Some(destination);
                version
            }
            None => crate::transfer_staging::capture_source_version_for_path(&task.source)?,
        };
        *copied = copied.saturating_add(task.size);
        context
            .progress
            .complete_file(*copied, task.source.to_string_lossy().into());
        FileOutcome::Copied {
            #[cfg(windows)]
            publication: None,
            reused: true,
            version,
            destination: task.destination.clone(),
        }
    } else if task.symlink {
        copy_symlink_with_progress(&task.source, &task.destination, context, *copied, conflict)?
    } else {
        copy_file_with_progress_versioned(
            &task.source,
            &task.destination,
            context,
            copied,
            conflict,
            in_new_folder,
        )?
    };
    if task.delete_source {
        if let FileOutcome::Copied {
            version,
            #[cfg(windows)]
            publication,
            #[cfg(windows)]
            destination,
            ..
        } = &mut outcome
        {
            #[cfg(test)]
            super::execute::test_faults::about_to_retire(&task.source);
            #[cfg(windows)]
            if matched_destination.is_none() {
                let published = publication.take().ok_or_else(|| {
                    Failure::from(
                        "Copied, source retained: missing destination identity".to_string(),
                    )
                })?;
                matched_destination = Some(match published {
                    super::execute::Published::Held(handle) => handle,
                    super::execute::Published::Reopen(id) => {
                        crate::transfer_staging::guard_published_destination(
                            destination,
                            id,
                            &task.source,
                            version,
                        )?
                    }
                });
            }
            super::drives::check_media(context.progress.task, &task.source, &task.destination)?;
            measured!(
                Retire,
                crate::transfer_staging::delete_verified_source(&task.source, version)
            )
            .map_err(|error| {
                Failure::with_kind(
                    format!("Copied but failed to delete source: {error}"),
                    FailureKind::Permanent,
                )
            })?;
            #[cfg(windows)]
            {
                *publication = matched_destination
                    .take()
                    .map(super::execute::Published::Held);
            }
        }
    }
    drop(matched_destination);
    Ok(outcome)
}

/// The failure reported for a file whose copy panicked.
fn worker_panic_failure(task: &FileTask, panic: &(dyn std::any::Any + Send)) -> Failure {
    let reason = panic
        .downcast_ref::<&str>()
        .map(|text| (*text).to_string())
        .or_else(|| panic.downcast_ref::<String>().cloned())
        .unwrap_or_else(|| "no reason given".into());
    log::error!(
        "Copying [{}] stopped unexpectedly: {reason}",
        task.source.display()
    );
    Failure::with_kind(
        format!(
            "Copying stopped unexpectedly [{}]: {reason}",
            task.source.display()
        ),
        FailureKind::Permanent,
    )
}

#[cfg(test)]
type CopyFunction<'a> =
    dyn Fn(&FileTask, &CopyContext<'_>, &mut u64) -> Result<(), String> + Sync + 'a;
type CopyVersionedFunction<'a> =
    dyn Fn(&FileTask, &CopyContext<'_>, &mut u64) -> Result<FileOutcome, Failure> + Sync + 'a;

#[cfg(test)]
fn copy_files_using(
    tasks: &[FileTask],
    ctx: &ProgressContext<'_>,
    session: &mut Session<'_>,
    offset: u64,
    copy: &CopyFunction<'_>,
) -> CopyResult {
    let mut iter = tasks.iter().cloned();
    let wrapped = |task: &FileTask, context: &CopyContext<'_>, copied: &mut u64| {
        copy(task, context, copied).map_err(Failure::from)?;
        Ok(FileOutcome::Copied {
            #[cfg(windows)]
            publication: None,
            reused: false,
            version: SourceVersion {
                is_symlink: task.symlink,
                is_dir: false,
                len: task.size,
                modified: None,
                #[cfg(windows)]
                creation_time: 0,
                #[cfg(windows)]
                last_write_time: 0,
                #[cfg(windows)]
                change_time: None,
                #[cfg(windows)]
                file_id: None,
                content_hash: None,
            },
            destination: task.destination.clone(),
        })
    };
    copy_files_streaming_using(&mut || Ok(iter.next()), ctx, session, offset, &wrapped)
}

#[cfg(test)]
pub(crate) fn copy_files_streaming_using(
    next_task: &mut (dyn FnMut() -> Result<Option<FileTask>, String> + Send),
    ctx: &ProgressContext<'_>,
    session: &mut Session<'_>,
    offset: u64,
    copy: &CopyVersionedFunction<'_>,
) -> CopyResult {
    copy_files_streaming_with_sink(
        next_task,
        ctx,
        session,
        offset,
        copy,
        None,
        Scanned::nothing(),
    )
}

type CompletionSink<'a> =
    dyn FnMut(&FileTask, &Path, Option<&str>, bool) -> Result<(), String> + 'a;

/// Files in flight and their copied bytes, per lane.
fn lane_load(active: &BTreeMap<usize, ActiveFile>, two_lanes: bool) -> ([usize; 2], [u64; 2]) {
    let mut files = [0usize; 2];
    let mut bytes = [0u64; 2];
    for file in active.values() {
        let lane = lane_index(two_lanes, file.total);
        files[lane] += 1;
        bytes[lane] = bytes[lane].saturating_add(file.current);
    }
    (files, bytes)
}

/// Tell the session what is waiting in each lane that has not been classified
/// yet, so the lane gets its starting point before its first file is sent.
fn open_lanes(
    session: &mut Session<'_>,
    open: &mut [bool; 2],
    ready: &[ReadyQueue; 2],
    tasks: &BTreeMap<usize, FileTask>,
    buffer_size: usize,
    moved: &[u64; 2],
    finished: &[u64; 2],
) {
    for lane in 0..2 {
        if open[lane] || ready[lane].is_empty() {
            continue;
        }
        let (bytes, count) = ready[lane]
            .iter()
            .take(PRIME_COUNT)
            .map(|index| &tasks[index])
            .filter(|file| session.current_source(&file.source))
            .fold((0u64, 0usize), |(bytes, count), file| {
                (bytes.saturating_add(file.size), count + 1)
            });
        if count == 0 {
            continue;
        }
        session.workload(lane, bytes, count, buffer_size, moved[lane], finished[lane]);
        open[lane] = true;
    }
}

/// What the scan of a pass shares with the loop that hands out its files.
#[derive(Clone, Copy)]
struct Scanned<'a> {
    /// The bytes of the files the scan settled without a worker, as it
    /// goes: they are done as a skipped file is done.
    settled: &'a AtomicU64,
    /// The pass's saved scans, which are told each file's outcome.
    scans: Option<&'a Scans>,
}

impl Scanned<'_> {
    /// For a run without a scan: nothing is settled, and nothing saved.
    #[cfg(test)]
    fn nothing() -> Scanned<'static> {
        static NONE: AtomicU64 = AtomicU64::new(0);
        Scanned {
            settled: &NONE,
            scans: None,
        }
    }
}

fn copy_files_streaming_with_sink(
    next_task: &mut (dyn FnMut() -> Result<Option<FileTask>, String> + Send),
    ctx: &ProgressContext<'_>,
    session: &mut Session<'_>,
    offset: u64,
    copy: &CopyVersionedFunction<'_>,
    mut completed_sink: Option<&mut CompletionSink<'_>>,
    scanned: Scanned<'_>,
) -> CopyResult {
    let Scanned { settled, scans } = scanned;
    session.begin();
    // Small and large files are queued and limited separately ("lanes") when
    // the policy leaves the order to the scheduler; otherwise everything is
    // lane 0 and the single queue below behaves as it always has.
    let two_lanes = session.two_lanes();
    let backlog_limit = session.policy().backlog_limit();
    let order_by = session.policy().order_by;
    let channel_cap = backlog_limit.clamp(64, 4096);
    let max_hl_attempts = session.policy().high_level_retry_limit().max(1) as usize;
    let worker_cancel = Arc::new(AtomicBool::new(false));
    let retry_counts = [RetryCounts::default(), RetryCounts::default()];
    let mut result = CopyResult::new();
    let mut tasks = BTreeMap::<usize, FileTask>::new();
    let mut next_index = 0usize;
    let mut ready = [ReadyQueue::default(), ReadyQueue::default()];
    // Bytes of finished files per lane; `result.bytes` stays the job's total.
    let mut lane_done = [0u64; 2];
    // Files copied per lane: the small-file lane is tuned on files per second.
    let mut lane_files = [0u64; 2];
    let mut producer_done = false;
    let (scan_tx, scan_rx) = mpsc::sync_channel::<Result<FileTask, String>>(channel_cap);
    let (event_tx, event_rx) = mpsc::sync_channel::<Message>(channel_cap);
    let need_scan_wake = Arc::new(AtomicBool::new(false));
    let operation_id = ctx.operation_id;
    let operation_type = ctx.operation_type;
    // What the task's threads share ("task" is a file's task below).
    let shared = ctx.task;
    // Created before the scope: worker threads borrow the receiver for the
    // whole scope, so it must outlive it.
    let (work_tx, work_rx) = mpsc::sync_channel::<(
        usize,
        usize,
        FileTask,
        super::tuning::Policy,
        Arc<AtomicBool>,
    )>(32);
    let work_rx = Mutex::new(work_rx);
    // One ownership record per destination folder, shared by the workers and
    // closed when the pass ends.
    let records = crate::transfer_journal::FolderRecords::new(operation_id);
    let records = &records;

    std::thread::scope(|scope| {
        {
            let cancel = &worker_cancel;
            let wake_tx = event_tx.clone();
            let need_wake = &need_scan_wake;
            scope.spawn(move || {
                while !cancel.load(Ordering::Relaxed) {
                    match next_task() {
                        Ok(Some(task)) => {
                            if scan_tx.send(Ok(task)).is_err() {
                                break;
                            }
                            if need_wake.swap(false, Ordering::AcqRel) {
                                let _ = wake_tx.try_send(Message::ScanAvailable);
                            }
                        }
                        Ok(None) => {
                            let _ = wake_tx.try_send(Message::ScanAvailable);
                            break;
                        }
                        Err(error) => {
                            let _ = scan_tx.send(Err(error));
                            let _ = wake_tx.try_send(Message::ScanAvailable);
                            break;
                        }
                    }
                }
            });
        }

        // Gather a short window of work so the controller can classify the
        // workload, then start dispatching: never wait for a whole tree.
        let prime_deadline = Instant::now() + PRIME_WINDOW;
        while tasks.len() < PRIME_COUNT && !producer_done {
            let timeout = if tasks.is_empty() {
                // Nothing to classify yet: wait for the first task, but keep
                // checking for cancellation.
                Duration::from_millis(100)
            } else {
                prime_deadline.saturating_duration_since(Instant::now())
            };
            if !tasks.is_empty() && timeout.is_zero() {
                break;
            }
            match scan_rx.recv_timeout(timeout) {
                Ok(Ok(task)) => {
                    let idx = next_index;
                    next_index += 1;
                    let lane = lane_index(two_lanes, task.size);
                    tasks.insert(idx, task);
                    enqueue_ready(&mut ready[lane], &tasks, order_by, idx);
                }
                Ok(Err(error)) => {
                    result.scan_error = Some(error);
                    producer_done = true;
                }
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    if ctx.check_cancelled().is_err() {
                        break;
                    }
                    if tasks.is_empty() {
                        // No file has reached this loop yet, and in a
                        // folder copied again none may: the scan settles
                        // what is there. The row is still told how far the
                        // pass is, and the sides of the scan are tuned.
                        if !shared.is_paused() {
                            let done = offset.saturating_add(settled.load(Ordering::Relaxed));
                            ctx.emit(done, String::new(), "running", None);
                            if let Err(error) =
                                session.observe_route(shared, [LaneReport::default(); 2])
                            {
                                result.stopped = Some(error.message);
                                shared.stop();
                                worker_cancel.store(true, Ordering::Release);
                                break;
                            }
                            session.observe([LaneReport::default(); 2]);
                        }
                        session.display_scan();
                        if let Some(scans) = scans {
                            scans.tick(shared.waiting_for().is_some());
                        }
                        continue;
                    }
                    break;
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => producer_done = true,
            }
            if ctx.check_cancelled().is_err() {
                break;
            }
        }
        if result.scan_error.is_some() || ctx.check_cancelled().is_err() {
            worker_cancel.store(true, Ordering::Relaxed);
            result.cancelled = ctx.check_cancelled().is_err();
            drop(scan_rx);
            return;
        }
        if tasks.is_empty() {
            drop(scan_rx);
            return;
        }
        #[cfg(test)]
        {
            result.retained_tasks_peak = tasks.len();
        }

        let all_network = tasks.values().all(|t| t.network);
        let buffer_size = session.policy().buffer_bytes(all_network);
        let mut lane_open = [false; 2];
        open_lanes(
            session,
            &mut lane_open,
            &ready,
            &tasks,
            buffer_size,
            &lane_done,
            &lane_files,
        );
        let mut active = BTreeMap::<usize, ActiveFile>::new();
        let mut deferred_retries = VecDeque::<(usize, Failure)>::new();
        // Bytes a deferred file had written when it failed. A large file is
        // kept and its retry goes on from its last checkpoint; any other
        // file's partial is removed and its retry copies it again from the
        // start. The bytes are out of the readout while the file waits and
        // return when its retry starts, so the file's own line does not
        // restart from zero.
        let mut carried = BTreeMap::<usize, u64>::new();
        let mut file_hl_attempts = BTreeMap::<usize, usize>::new();
        let mut first_snapshot = true;
        let mut workers_lost = false;
        // The file named in a running update when no file is in flight.
        let mut last_item = String::new();
        let mut last_display = Instant::now();
        // What held the task at the last look ("paused", or "waiting" for a
        // drive), and the bytes the row was told then.
        let mut was_held: Option<&'static str> = None;
        let mut said_while_held = u64::MAX;
        // The task's last file is in its last steps, and nothing else is to
        // start: updates say "finalizing" until another file starts.
        let mut finishing = false;
        // Since when no file has been in flight, in the middle of the pass,
        // and whether Details was emptied for it.
        let mut idle_since: Option<Instant> = None;
        let mut details_emptied = false;
        let mut last_retries = [(0u64, 0u64); 2];
        if let Some(&first_idx) = ready.iter().filter_map(ReadyQueue::front).min() {
            if let Some(first) = tasks.get(&first_idx) {
                ctx.emit_now(
                    offset,
                    ctx.total_bytes.load(Ordering::Relaxed),
                    first.source.to_string_lossy().into(),
                    "running",
                    None,
                );
            }
        }

        // A worker thread is started when a file is sent and every thread
        // started so far has a file, up to MAX_WORKERS. A pass used to start
        // all thirty-two before its first file, whatever it went on to use:
        // one file at a time on a hard disk kept thirty-one threads waiting.
        let limiter = session.limiter.clone();
        let memory = session.memory.clone();
        let latency = [session.latency(0), session.latency(1)];
        let mut workers = Vec::new();
        // The task's count of bytes not transferred, shared with every file.
        let transferred = ctx.transferred;
        let spawn_worker = || {
            let work_rx = &work_rx;
            let tx = event_tx.clone();
            let cancel = &worker_cancel;
            let retries = &retry_counts;
            let limiter = limiter.clone();
            let memory = memory.clone();
            let latency = latency.clone();
            scope.spawn(move || {
                let last_worker_emit = std::cell::Cell::new(
                    Instant::now()
                        .checked_sub(Duration::from_secs(1))
                        .unwrap_or_else(Instant::now),
                );
                loop {
                    // Drop the receiver guard before doing I/O; keeping it in a
                    // while-let scrutinee would serialize every worker.
                    let next_item = { work_rx.lock().expect("work queue lock poisoned").recv() };
                    let Ok((index, lane, task, policy, saving)) = next_item else {
                        break;
                    };
                    // A file handed out a moment before the task was paused
                    // is not begun until it goes on.
                    shared.wait_while_paused(cancel);
                    // A panic while copying one file fails that file. Left to
                    // unwind, it ended this thread with the file in its hands:
                    // the coordinator stopped listening, the other threads
                    // blocked on reporting to it, and the pass never ended.
                    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                        let total_bytes = Arc::new(AtomicU64::new(task.size));
                        let total_files = Arc::new(AtomicU64::new(1));
                        let completed_files = Arc::new(AtomicU64::new(0));
                        let emit = |update: ProgressUpdate| {
                            if completed_files.load(Ordering::Relaxed) > 0
                                && update.status == "running"
                            {
                                return;
                            }
                            // Byte counts are thinned to one in 50 ms. A change of
                            // state (finalizing, an error) is reported whenever it
                            // happens: a small file finishes within the 50 ms of
                            // its own first report, and this thread may have
                            // reported another file a moment ago.
                            let now = Instant::now();
                            if update.status == "running"
                                && update.error.is_none()
                                && now.duration_since(last_worker_emit.get())
                                    < Duration::from_millis(50)
                            {
                                return;
                            }
                            last_worker_emit.set(now);
                            let _ = tx.send(Message::Progress(index, update));
                        };
                        let progress = ProgressContext {
                            emit: &emit,
                            operation_id,
                            operation_type,
                            cancel,
                            total_bytes: &total_bytes,
                            total_files: &total_files,
                            completed_files: &completed_files,
                            last_running_emit: Mutex::new(Instant::now()),
                            retry_count: Some(&retries[lane]),
                            rate_limit: Some(&limiter),
                            // A custom limit is never tuned, so nothing is timed.
                            write_latency: (policy.mode != super::tuning::Mode::Manual)
                                .then_some(&*latency[lane]),
                            transferred,
                            saving: Some(&saving),
                            task: shared,
                        };
                        let context = CopyContext {
                            progress: &progress,
                            operation_id,
                            records,
                            network: task.network,
                            policy: policy.clone(),
                        };
                        let mut copied = 0;
                        let permit_buffer = context
                            .buffer_size()
                            .min(usize::try_from(task.size.max(4096)).unwrap_or(usize::MAX));
                        // The drives are asked only for a file the settings
                        // would copy in several streams.
                        let several_streams = context
                            .policy
                            .multistream_candidate(task.network, task.size)
                            && simplefile_core::utils::is_local_fixed_volume(&task.source)
                            && simplefile_core::utils::is_local_fixed_volume(&task.destination);
                        let chunks =
                            context
                                .policy
                                .buffer_count(task.network, task.size, several_streams);
                        let status = Permit::acquire_for_job(
                            permit_buffer
                                .saturating_mul(chunks)
                                .saturating_add(128 * 1024),
                            memory.clone(),
                            cancel,
                        )
                        .map_err(Failure::from)
                        .and_then(|_permit| {
                            // Whatever reads a whole file for this one, deep
                            // in the transfer crate, pauses with the task.
                            sumafile_transfer::task::working_for(shared, cancel, || {
                                copy(&task, &context, &mut copied)
                            })
                        });
                        (copied, status)
                    }));
                    let (copied, status) = attempt
                        .unwrap_or_else(|panic| (0, Err(worker_panic_failure(&task, &*panic))));
                    if let Err(failure) = &status {
                        if failure.is_uncertain_destination() {
                            // Do not wait for a progress message to reach the
                            // coordinator before stopping dispatch.
                            cancel.store(true, Ordering::Release);
                            shared.freeze(failure);
                        }
                    }
                    #[cfg(windows)]
                    let mut status = status;
                    // Read while still on the worker. The final reply can be hours later,
                    // and rereading by name then would adopt an unrelated replacement.
                    #[cfg(windows)]
                    let revision = match &mut status {
                        Ok(FileOutcome::Copied {
                            destination,
                            publication,
                            reused,
                            ..
                        }) => {
                            // Close any retained handle here, before reporting completion.
                            let handle = publication.take();
                            if *reused
                                || task.conflict.may_replace()
                                || (task.merge_root.is_none() && !task.top_level)
                            {
                                None
                            } else {
                                use super::execute::Published;
                                use sumafile_transfer::staging::{
                                    published_revision, undo_revision,
                                };
                                let stamp = match handle {
                                    Some(Published::Held(file)) => published_revision(&file),
                                    Some(Published::Reopen(id)) => {
                                        undo_revision(destination, Some(id))
                                    }
                                    None => undo_revision(destination, None),
                                };
                                Some(stamp.unwrap_or_default())
                            }
                        }
                        _ => None,
                    };
                    #[cfg(not(windows))]
                    let revision = None;
                    if tx
                        .send(Message::Finished(index, copied, status, revision))
                        .is_err()
                    {
                        break;
                    }
                }
            })
        };

        let mut handle_event = |message: Message,
                                active: &mut BTreeMap<usize, ActiveFile>,
                                result: &mut CopyResult,
                                deferred_retries: &mut VecDeque<(usize, Failure)>,
                                file_hl_attempts: &mut BTreeMap<usize, usize>,
                                ready_empty: bool,
                                producer_done: bool,
                                tasks: &mut BTreeMap<usize, FileTask>,
                                lane_done: &mut [u64; 2],
                                lane_files: &mut [u64; 2],
                                carried: &mut BTreeMap<usize, u64>,
                                finishing: &mut bool,
                                last_item: &mut String| {
            match message {
                Message::ScanAvailable => {}
                Message::Progress(index, update) => {
                    if let Some(file) = active.get_mut(&index) {
                        file.current = file.current.max(update.current);
                    }
                    // Only the last file's last steps are the task's: one
                    // file finishing while others are copied is not, and
                    // forwarded it showed the task as finishing.
                    if update.status == "finalizing"
                        && active.len() == 1
                        && producer_done
                        && ready_empty
                        && deferred_retries.is_empty()
                    {
                        let current = offset
                            .saturating_add(result.bytes)
                            .saturating_add(result.skipped_bytes)
                            .saturating_add(settled.load(Ordering::Relaxed))
                            .saturating_add(result.failed_bytes)
                            .saturating_add(carried.values().sum::<u64>())
                            .saturating_add(active.values().map(|f| f.current).sum::<u64>());
                        last_item.clone_from(&update.current_item);
                        ctx.finalizing(current, update.current_item);
                        // Until another file starts, the task is finishing.
                        *finishing = true;
                    }
                }
                Message::Finished(index, bytes, status, revision) => {
                    let finished = active.remove(&index);
                    let lane = finished
                        .as_ref()
                        .map(|file| lane_index(two_lanes, file.total));
                    // The row names the file just done, also one skipped,
                    // renamed or found already copied, which report nothing
                    // before they finish.
                    if let Some(file) = &finished {
                        last_item.clone_from(&file.path);
                    }
                    let written = finished.map(|file| file.current).unwrap_or(0);
                    result.note_kept(index, &status);
                    match status {
                        Ok(FileOutcome::Copied {
                            reused,
                            destination,
                            ..
                        }) => {
                            result.bytes = result.bytes.saturating_add(bytes);
                            if let Some(lane) = lane {
                                // The scheduler measures what was written: a
                                // file renamed or found already copied
                                // reports no bytes before it is done.
                                lane_done[lane] =
                                    lane_done[lane].saturating_add(written.min(bytes));
                                lane_files[lane] += 1;
                            }
                            let Some(task) = tasks.remove(&index) else {
                                return;
                            };
                            if let (Some(scans), Some((root, folder))) = (scans, task.scan) {
                                scans.file_ended(root, folder, true);
                            }
                            if let Some(sink) = completed_sink.as_deref_mut() {
                                if let Err(error) =
                                    sink(&task, &destination, revision.as_deref(), reused)
                                {
                                    result.failed.push((
                                        index,
                                        TaskFailure {
                                            source: task.source.clone(),
                                            destination: destination.clone(),
                                            failure: Failure::from(error),
                                        },
                                    ));
                                }
                            }
                            if task.top_level {
                                if reused {
                                    result.reused.insert(index);
                                }
                                if let Some(revision) = revision {
                                    result.revisions.insert(index, revision);
                                }
                                result.completed.push(index);
                                if destination != task.destination {
                                    result.destinations.insert(index, destination);
                                }
                                result.completed_tasks.insert(index, task);
                            }
                            file_hl_attempts.remove(&index);
                            ctx.completed_files.fetch_add(1, Ordering::Relaxed);
                        }
                        Ok(FileOutcome::Skipped) => {
                            if let Some(task) = tasks.remove(&index) {
                                // Left where it is: it is there.
                                if let (Some(scans), Some((root, folder))) = (scans, task.scan) {
                                    scans.file_ended(root, folder, true);
                                }
                                result.skipped_bytes =
                                    result.skipped_bytes.saturating_add(task.size);
                                result.skipped.push((index, task));
                            }
                            file_hl_attempts.remove(&index);
                            ctx.completed_files.fetch_add(1, Ordering::Relaxed);
                        }
                        Err(error) => {
                            if error.is_cancelled() {
                                worker_cancel.store(true, Ordering::Relaxed);
                                return;
                            }
                            // The next file would be told the same. This one
                            // is reported; the pass hands out no other.
                            if error.is_uncertain_destination() {
                                result.stopped = Some(super::boundary_message(&error));
                                shared.stop();
                                worker_cancel.store(true, Ordering::Release);
                            } else if (error.storage_full() || error.is_another_drive())
                                && result.stopped.is_none()
                            {
                                result.stopped = Some(error.message.clone());
                                worker_cancel.store(true, Ordering::Relaxed);
                            }
                            let attempts = file_hl_attempts.entry(index).or_insert(0);
                            *attempts += 1;
                            if *attempts < max_hl_attempts
                                && !worker_cancel.load(Ordering::Relaxed)
                                && error.kind.is_retryable()
                            {
                                carried.insert(index, written);
                                deferred_retries.push_back((index, error));
                                *finishing = false;
                            } else if let Some(task) = tasks.remove(&index) {
                                file_hl_attempts.remove(&index);
                                if let (Some(scans), Some((root, folder))) = (scans, task.scan) {
                                    scans.file_ended(root, folder, false);
                                }
                                result.failed_bytes = result.failed_bytes.saturating_add(written);
                                result.failed.push((
                                    index,
                                    TaskFailure {
                                        source: task.source.clone(),
                                        destination: task.destination.clone(),
                                        failure: error,
                                    },
                                ));
                            }
                        }
                    }
                }
            }
        };

        let mut last_review = Instant::now();
        while !producer_done
            || ready.iter().any(|queue| !queue.is_empty())
            || !active.is_empty()
            || (!worker_cancel.load(Ordering::Relaxed) && !deferred_retries.is_empty())
        {
            if last_review.elapsed() >= Duration::from_millis(200) && result.stopped.is_none() {
                last_review = Instant::now();
                if let Some(failure) = shared.review_failure() {
                    shared.stop();
                    result.stopped = Some(super::boundary_message(&failure));
                    worker_cancel.store(true, Ordering::Release);
                }
            }
            if ctx.check_cancelled().is_err() {
                // The user's cancel, or SumaFile closing: only the first
                // deletes what a large file would keep to be continued.
                shared.cancel_by_user();
                worker_cancel.store(true, Ordering::Relaxed);
                producer_done = true;
            }
            while !producer_done
                && !worker_cancel.load(Ordering::Relaxed)
                && (ready[0].len() + ready[1].len())
                    .saturating_add(active.len())
                    .saturating_add(deferred_retries.len())
                    < backlog_limit
            {
                match scan_rx.try_recv() {
                    Ok(Ok(task)) => {
                        let idx = next_index;
                        next_index += 1;
                        let lane = lane_index(two_lanes, task.size);
                        tasks.insert(idx, task);
                        enqueue_ready(&mut ready[lane], &tasks, order_by, idx);
                    }
                    Ok(Err(error)) => {
                        result.scan_error = Some(error);
                        worker_cancel.store(true, Ordering::Relaxed);
                        producer_done = true;
                        break;
                    }
                    Err(mpsc::TryRecvError::Empty) => break,
                    Err(mpsc::TryRecvError::Disconnected) => {
                        producer_done = true;
                        break;
                    }
                }
            }
            #[cfg(test)]
            {
                result.retained_tasks_peak = result.retained_tasks_peak.max(tasks.len());
            }

            if (producer_done || deferred_retries.len() >= backlog_limit)
                && ready.iter().all(ReadyQueue::is_empty)
                && active.is_empty()
                && !worker_cancel.load(Ordering::Relaxed)
                && !deferred_retries.is_empty()
            {
                for (retry_index, _prev_err) in deferred_retries.drain(..) {
                    let lane = lane_index(two_lanes, tasks[&retry_index].size);
                    enqueue_ready(&mut ready[lane], &tasks, order_by, retry_index);
                }
                finishing = false;
            }
            open_lanes(
                session,
                &mut lane_open,
                &ready,
                &tasks,
                buffer_size,
                &lane_done,
                &lane_files,
            );

            // Each lane fills up to its own limit and the job as a whole to the
            // policy limit. Among lanes with room, the file that has waited
            // longest goes first, so neither lane can starve the other.
            let (mut lane_active, _) = lane_load(&active, two_lanes);
            // A paused task is handed no further file, and neither is one
            // that waits for a drive that dropped out: the files in flight
            // wait where they are, each in its own loop.
            let held = if shared.is_paused() {
                Some(("paused", None))
            } else {
                shared
                    .waiting_for()
                    .map(|drive| ("waiting", Some(drive.to_string_lossy().into_owned())))
            };
            let paused = held.is_some();
            if paused != was_held.is_some() {
                if paused {
                    session.paused();
                } else {
                    session.resumed();
                }
            }
            while !paused
                && !worker_cancel.load(Ordering::Relaxed)
                && active.len() < session.total_limit()
            {
                let Some((index, lane)) = (0..2)
                    .filter(|&lane| lane_active[lane] < session.concurrency(lane))
                    .filter_map(|lane| ready[lane].front().map(|&index| (index, lane)))
                    .min()
                else {
                    break;
                };
                let candidate = &tasks[&index];
                if !session.current_source(&candidate.source) {
                    // Never teach the fast route about the slow route's work.
                    // Preserve queue order and finish issued writes first.
                    if !active.is_empty() {
                        break;
                    }
                    session.switch_source(&candidate.source, shared);
                    lane_open = [false; 2];
                    open_lanes(
                        session,
                        &mut lane_open,
                        &ready,
                        &tasks,
                        session.policy().buffer_bytes(candidate.network),
                        &lane_done,
                        &lane_files,
                    );
                }
                let Some(next_idx) = ready[lane].pop_front() else {
                    break;
                };
                lane_active[lane] += 1;
                let task = tasks[&next_idx].clone();
                finishing = false;
                last_item = task.source.to_string_lossy().into();
                let file = ActiveFile::begun(
                    task.source.to_string_lossy().into(),
                    carried.remove(&next_idx).unwrap_or(0),
                    task.size,
                );
                let saving = Arc::clone(&file.flag);
                active.insert(next_idx, file);
                while workers.len() < active.len().min(MAX_WORKERS) {
                    workers.push(spawn_worker());
                }
                #[cfg(test)]
                super::bench::dispatching(&task.destination);
                if work_tx
                    .send((next_idx, lane, task, session.policy().clone(), saving))
                    .is_err()
                {
                    break;
                }
            }

            let room_for_more = if two_lanes {
                session.total_limit()
            } else {
                session.concurrency(0)
            };
            if !producer_done
                && !worker_cancel.load(Ordering::Relaxed)
                && ready.iter().all(ReadyQueue::is_empty)
                && active.len() < room_for_more
            {
                need_scan_wake.store(true, Ordering::Release);
                if let Ok(scanned) = scan_rx.try_recv() {
                    need_scan_wake.store(false, Ordering::Release);
                    match scanned {
                        Ok(task) => {
                            let idx = next_index;
                            next_index += 1;
                            let lane = lane_index(two_lanes, task.size);
                            tasks.insert(idx, task);
                            enqueue_ready(&mut ready[lane], &tasks, order_by, idx);
                            continue;
                        }
                        Err(error) => {
                            result.scan_error = Some(error);
                            worker_cancel.store(true, Ordering::Relaxed);
                            producer_done = true;
                        }
                    }
                }
            }
            if active.is_empty()
                && ((producer_done
                    && ready.iter().all(ReadyQueue::is_empty)
                    && deferred_retries.is_empty())
                    || worker_cancel.load(Ordering::Relaxed))
            {
                break;
            }
            if first_snapshot && !active.is_empty() {
                session.display(in_flight(&mut active), true);
                first_snapshot = false;
            }
            // A file in flight ends the time with none. Counted only where
            // an update is sent, a copy of one file at a time that ran for
            // half a second emptied Details in the middle: between two files
            // nothing is in flight, and the time ran from the first gap.
            if !active.is_empty() {
                idle_since = None;
            }
            // A drained queue is not evidence that a lower setting is faster.
            let (lane_active, _) = lane_load(&active, two_lanes);
            let saturated = [0, 1].map(|lane| lane_active[lane] >= session.concurrency(lane));
            let demand = [0, 1].map(|lane| lane_active[lane] > 0 || !ready[lane].is_empty());
            let ready_empty = ready.iter().all(ReadyQueue::is_empty);
            match event_rx.recv_timeout(Duration::from_millis(50)) {
                Ok(first_msg) => {
                    handle_event(
                        first_msg,
                        &mut active,
                        &mut result,
                        &mut deferred_retries,
                        &mut file_hl_attempts,
                        ready_empty,
                        producer_done,
                        &mut tasks,
                        &mut lane_done,
                        &mut lane_files,
                        &mut carried,
                        &mut finishing,
                        &mut last_item,
                    );
                    while let Ok(msg) = event_rx.try_recv() {
                        handle_event(
                            msg,
                            &mut active,
                            &mut result,
                            &mut deferred_retries,
                            &mut file_hl_attempts,
                            ready_empty,
                            producer_done,
                            &mut tasks,
                            &mut lane_done,
                            &mut lane_files,
                            &mut carried,
                            &mut finishing,
                            &mut last_item,
                        );
                    }
                }
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    // A worker leaves its loop only when the work queue is
                    // closed, which happens after this loop: one that is gone
                    // now has died with a file in its hands.
                    if workers.iter().any(|worker| worker.is_finished()) {
                        result.scan_error = Some("Copy workers stopped unexpectedly".into());
                        workers_lost = true;
                        break;
                    }
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => {
                    if !producer_done || !active.is_empty() {
                        result.scan_error = Some("Copy workers stopped unexpectedly".into());
                    }
                    break;
                }
            }
            // A file waiting for a later retry round keeps the bytes it had
            // written in the readout; they used to leave it until the retry
            // started, and the readout fell meanwhile.
            let current = offset
                .saturating_add(result.bytes)
                .saturating_add(result.skipped_bytes)
                .saturating_add(settled.load(Ordering::Relaxed))
                .saturating_add(result.failed_bytes)
                .saturating_add(carried.values().sum::<u64>())
                .saturating_add(active.values().map(|f| f.current).sum::<u64>());
            let (_, lane_in_flight) = lane_load(&active, two_lanes);
            let reports = [0, 1].map(|lane| {
                let retries = (
                    retry_counts[lane].all.load(Ordering::Relaxed),
                    retry_counts[lane].files.load(Ordering::Relaxed),
                );
                let report = LaneReport {
                    bytes: lane_done[lane].saturating_add(lane_in_flight[lane]),
                    files: lane_files[lane],
                    saturated: saturated[lane],
                    demand: demand[lane],
                    retries: retries.0 - last_retries[lane].0,
                    retrying_files: retries.1 - last_retries[lane].1,
                };
                last_retries[lane] = retries;
                report
            });
            // Nothing moves while the task is paused, and that is no reading
            // of the drives.
            if !paused {
                if result.stopped.is_none() {
                    if let Err(error) = session.observe_route(shared, reports) {
                        result.stopped = Some(error.message);
                        shared.stop();
                        worker_cancel.store(true, Ordering::Release);
                    }
                }
                session.observe(reports);
            }
            if let Some(file) = active.values().next() {
                last_item.clone_from(&file.path);
            }
            if held.is_some() || was_held.is_some() {
                // Said when the task is paused or begins to wait for a
                // drive, again when a file that was in flight got further
                // before it stopped, and "running" at once when the task
                // goes on: the row follows these. A task that waits names
                // the drive in place of a file.
                let status = held.as_ref().map(|(status, _)| *status);
                if status != was_held || current != said_while_held {
                    let item = held
                        .as_ref()
                        .and_then(|(_, drive)| drive.clone())
                        .unwrap_or_else(|| last_item.clone());
                    let total = ctx.total_bytes.load(Ordering::Relaxed).max(current);
                    ctx.emit_now(current, total, item, status.unwrap_or("running"), None);
                    said_while_held = current;
                }
                was_held = status;
                // A drive that dropped out: the names given a moment ago
                // may not have reached it, and what the saved scan still
                // holds back of them is forgotten.
                if let Some(scans) = scans {
                    scans.tick(shared.waiting_for().is_some());
                }
                if !active.is_empty() {
                    session.display(in_flight(&mut active), false);
                }
                last_display = Instant::now();
            } else if last_display.elapsed() >= Duration::from_millis(200) || active.is_empty() {
                // With one file at a time nothing is in flight between two
                // files; the update names the file just done instead of none,
                // which the Transfers window showed as "Preparing transfer".
                // While the last file finishes, the update says so: a
                // "running" one sent after it took "Finishing" off the row.
                if finishing {
                    ctx.finalizing(current, last_item.clone());
                } else {
                    ctx.emit(current, last_item.clone(), "running", None);
                }
                // Not forced. With one file at a time nothing is in flight
                // between any two files, and a forced update for each of
                // them sent the Transfers window one event per copied file.
                // Nor sent with no file at once: an empty list took every row
                // out of Details between two files. Once no file has been in
                // flight for a while (a slow scan), the list is emptied, so
                // that Details does not keep files that are done.
                if !active.is_empty() {
                    idle_since = None;
                    details_emptied = false;
                    session.display(in_flight(&mut active), false);
                } else if !details_emptied
                    && idle_since.get_or_insert_with(Instant::now).elapsed()
                        >= Duration::from_millis(500)
                {
                    session.display(Vec::new(), false);
                    details_emptied = true;
                } else if details_emptied {
                    // Details lists no file, so an update without files
                    // takes none away: what is said of the scan is kept up
                    // to date while folders are read.
                    session.display_scan();
                }
                last_display = Instant::now();
                // The saved scan's marks that were held long enough are
                // written. What is still held when a drive drops out is
                // forgotten.
                if let Some(scans) = scans {
                    scans.tick(shared.waiting_for().is_some());
                }
            }
        }
        // A scan that failed, or workers that stopped, end the pass. The files
        // already found and not yet copied, or set aside for a later round,
        // fail with that error: they were neither copied nor reported, so
        // Retry did not offer them.
        if let Some(error) = result.scan_error.clone() {
            if ctx.check_cancelled().is_ok() {
                let mut left: Vec<usize> = ready.iter_mut().flat_map(ReadyQueue::drain).collect();
                left.extend(deferred_retries.drain(..).map(|(index, _)| index));
                left.sort_unstable();
                for index in left {
                    if let Some(task) = tasks.remove(&index) {
                        result.failed.push((
                            index,
                            TaskFailure {
                                source: task.source,
                                destination: task.destination,
                                failure: Failure::new(error.clone(), true),
                            },
                        ));
                    }
                }
            }
        }
        drop(scan_rx);
        drop(work_tx);
        if workers_lost {
            // The loop above no longer reads what the remaining threads
            // report, and a full channel would hold them, and with them the
            // end of this scope, for good. They are told to stop, and their
            // reports are read and dropped until the last one has ended.
            worker_cancel.store(true, Ordering::Relaxed);
            while workers.iter().any(|worker| !worker.is_finished()) {
                let _ = event_rx.recv_timeout(Duration::from_millis(50));
            }
        }
        if ctx.check_cancelled().is_err() {
            result.cancelled = true;
        }
    });
    result.kept_files = kept_on_the_drive(
        std::mem::take(&mut result.told_kept),
        result.cancelled && shared.discards(),
    );
    session.observe([0, 1].map(|lane| LaneReport {
        bytes: lane_done[lane],
        files: lane_files[lane],
        ..LaneReport::default()
    }));
    session.display(Vec::new(), true);
    // What the scan settled is done as a skipped file is done.
    result.skipped_bytes = result
        .skipped_bytes
        .saturating_add(settled.load(Ordering::Relaxed));
    result
}

#[cfg(test)]
mod tests {
    use super::super::tuning::{CheckMode, Mode, OrderBy, Policy};
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn retry_sources_are_indexed_in_one_pass_with_exact_descendant_matches() {
        use std::cell::Cell;
        for count in [1_000, 2_000, 4_000, 8_000] {
            let roots: Vec<_> = (0..count)
                .map(|n| PathBuf::from(format!("folder-{n}")))
                .collect();
            let visits = Cell::new(0);
            let index = RetrySources::new(roots.iter().map(|path| {
                visits.set(visits.get() + 1);
                path.as_path()
            }));
            for root in &roots {
                assert!(index.contains(root));
                assert!(!index.contains(&root.join("sibling")));
            }
            assert_eq!(visits.get(), count);
        }
        let index = RetrySources::new([Path::new("A/file"), Path::new("A/FILE")].into_iter());
        assert!(index.contains(Path::new("A/file")));
        assert!(index.contains(Path::new("A/FILE")));
        assert!(!index.contains(Path::new("A/File")));
        assert!(!index.contains(Path::new("AB/file")));
    }

    /// A pass notes which of its files were kept from what their tries
    /// report: a file is noted until a try finishes it, and a try that says
    /// nothing of it (it failed before it came to the file) changes nothing.
    #[test]
    fn a_kept_file_is_noted_until_a_try_finishes_it() {
        let kept = KeptFile {
            source: "C:/in/film.mkv".into(),
            destination: "E:/out/film.mkv".into(),
            staged: "E:/out/.film.mkv.0123456789abcdef.sumafile-partial".into(),
            bytes: 7,
            generation: 1,
            pass: "op_1".into(),
        };
        let mut result = CopyResult::new();

        result.note_kept(
            3,
            &Err(Failure::new("Read source", true).keeping(kept.clone())),
        );
        result.note_kept(4, &Err(Failure::new("Read source", true)));
        assert_eq!(result.told_kept, BTreeMap::from([(3, kept.clone())]));

        result.note_kept(3, &Err(Failure::new("Open source", true)));
        assert_eq!(result.told_kept, BTreeMap::from([(3, kept)]));

        result.note_kept(3, &Ok(FileOutcome::Skipped));
        assert_eq!(result.told_kept, BTreeMap::new());
    }

    fn queued_task(name: &str, size: u64) -> FileTask {
        FileTask {
            source: PathBuf::from("src").join(name),
            destination: PathBuf::from("dst").join(name),
            size,
            network: false,
            conflict: ConflictAction::Error,
            symlink: false,
            top_level: false,
            merge_root: None,
            delete_source: false,
            retry: false,
            in_new_folder: false,
            absent: false,
            scan: None,
        }
    }

    /// A file put in its place one at a time leaves the queue exactly as a
    /// sort of the whole queue would.
    #[test]
    fn a_file_is_queued_at_its_place_in_the_chosen_order() {
        let files = [
            ("m.bin", 5u64),
            ("a.bin", 9),
            ("z.bin", 1),
            ("b.bin", 5),
            ("k.bin", 7),
            ("a2.bin", 5),
            ("c.bin", 0),
        ];
        let tasks: BTreeMap<usize, FileTask> = files
            .iter()
            .enumerate()
            .map(|(index, (name, size))| (index, queued_task(name, *size)))
            .collect();
        for order_by in [
            OrderBy::Default,
            OrderBy::SizeAsc,
            OrderBy::SizeDesc,
            OrderBy::Name,
        ] {
            for arrival in [
                vec![0, 1, 2, 3, 4, 5, 6],
                vec![6, 5, 4, 3, 2, 1, 0],
                vec![3, 0, 6, 1, 5, 2, 4],
            ] {
                let mut queue = ReadyQueue::default();
                for &index in &arrival {
                    enqueue_ready(&mut queue, &tasks, order_by, index);
                }
                let mut sorted = arrival.clone();
                if !matches!(order_by, OrderBy::Default) {
                    sorted.sort_by(|&a, &b| queue_order(&tasks, order_by, a, b));
                }
                assert_eq!(
                    std::iter::from_fn(|| queue.pop_front()).collect::<Vec<_>>(),
                    sorted,
                    "{order_by:?}, arrival {arrival:?}"
                );
            }
        }
        // Spot checks of what the orders mean.
        let ordered = |order_by| {
            let mut queue = ReadyQueue::default();
            for index in 0..files.len() {
                enqueue_ready(&mut queue, &tasks, order_by, index);
            }
            std::iter::from_fn(|| queue.pop_front())
                .map(|index| files[index].0)
                .collect::<Vec<_>>()
        };
        assert_eq!(ordered(OrderBy::SizeAsc)[0], "c.bin");
        assert_eq!(ordered(OrderBy::SizeDesc)[0], "a.bin");
        assert_eq!(
            ordered(OrderBy::Name),
            ["a.bin", "a2.bin", "b.bin", "c.bin", "k.bin", "m.bin", "z.bin"]
        );
    }

    #[test]
    #[ignore = "hardware kit queue comparison"]
    fn benchmark_size_order_queue() {
        use std::time::Instant;
        for count in [128, 1_000, 10_000, 100_000] {
            let tasks: BTreeMap<_, _> = (0..count)
                .map(|i| (i, queued_task("entry", (i as u64 * 2_654_435_761) % 31_991)))
                .collect();
            let start = Instant::now();
            let mut old = VecDeque::new();
            for &index in tasks.keys() {
                let at = old.partition_point(|&item| {
                    !queue_order(&tasks, OrderBy::SizeAsc, item, index).is_gt()
                });
                old.insert(at, index);
            }
            let reference: Vec<_> = old.into_iter().collect();
            let baseline = start.elapsed();
            let start = Instant::now();
            let mut queue = ReadyQueue::default();
            for &index in tasks.keys() {
                enqueue_ready(&mut queue, &tasks, OrderBy::SizeAsc, index);
            }
            let result: Vec<_> = std::iter::from_fn(|| queue.pop_front()).collect();
            let elapsed = start.elapsed();
            assert_eq!(result, reference);
            println!(
                "queue entries={count} sorted_deque_us={} size_heap_us={}",
                baseline.as_micros(),
                elapsed.as_micros()
            );
        }
    }

    /// Every created folder gets its source's times, on one thread or several.
    #[test]
    fn created_folders_get_their_source_times_on_one_thread_or_several() {
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        for (folders, threads) in [(5usize, 8usize), (300, 8)] {
            let mut created = Vec::new();
            for index in 0..folders {
                let src = root.join(format!("src-{folders}-{index}"));
                fs::create_dir_all(&src).unwrap();
                created.push((index, 0usize, src, PathBuf::new()));
            }
            // The destinations are made later, so their own times differ.
            std::thread::sleep(Duration::from_millis(40));
            for (index, _, _, dst) in &mut created {
                *dst = root.join(format!("dst-{folders}-{index}"));
                fs::create_dir_all(&dst).unwrap();
            }
            let modified = |path: &Path| fs::metadata(path).unwrap().modified().unwrap();
            assert_ne!(modified(&created[0].2), modified(&created[0].3));

            let created: Vec<_> = created
                .into_iter()
                .map(|(depth, root_index, src, dst)| super::CreatedDirectory {
                    depth,
                    root_index,
                    src,
                    #[cfg(windows)]
                    created: sumafile_transfer::staging::directory_revision(&dst),
                    #[cfg(windows)]
                    after_metadata: std::sync::OnceLock::new(),
                    dst,
                })
                .collect();
            restore_directory_metadata(&created, threads, &Default::default());

            for item in &created {
                assert_eq!(
                    modified(&item.dst),
                    modified(&item.src),
                    "{}",
                    item.dst.display()
                );
            }
        }
        fs::remove_dir_all(root).unwrap();
    }

    /// The threads a pass starts follow the files it runs at once.
    #[test]
    fn a_pass_starts_only_the_worker_threads_it_uses() {
        for (limit, files) in [(1usize, 120usize), (3, 120)] {
            let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
            fs::create_dir(&root).unwrap();
            let template = root.join("source");
            fs::write(&template, b"source").unwrap();
            let version =
                crate::transfer_staging::capture_source_version_for_path(&template).unwrap();
            let policy = || Policy {
                mode: Mode::Manual,
                manual_concurrency: limit,
                ..Policy::default()
            };
            let cancel = Arc::new(AtomicBool::new(false));
            let total = Arc::new(AtomicU64::new(files as u64));
            let file_count = Arc::new(AtomicU64::new(files as u64));
            let completed = Arc::new(AtomicU64::new(0));
            let ctx = ProgressContext {
                emit: &|_| {},
                operation_id: "lazy-workers-test",
                operation_type: "copy",
                cancel: &cancel,
                total_bytes: &total,
                total_files: &file_count,
                completed_files: &completed,
                last_running_emit: Mutex::new(Instant::now()),
                retry_count: None,
                rate_limit: None,
                write_latency: None,
                transferred: None,
                saving: None,
                task: sumafile_transfer::task::detached(),
            };
            let mut session = Session::new(
                "lazy-workers-test",
                "copy",
                &[],
                &root.to_string_lossy(),
                &policy,
                &|_| {},
            );
            let mut index = 0;
            let mut next = || {
                if index == files {
                    return Ok(None);
                }
                index += 1;
                Ok(Some(FileTask {
                    source: root.join(index.to_string()),
                    destination: root.join(format!("dest-{index}")),
                    size: 1,
                    network: false,
                    conflict: ConflictAction::Error,
                    symlink: false,
                    top_level: false,
                    merge_root: None,
                    delete_source: false,
                    retry: false,
                    in_new_folder: false,
                    absent: false,
                    scan: None,
                }))
            };
            let threads = Mutex::new(std::collections::HashSet::new());
            let copy = |task: &FileTask, _: &CopyContext<'_>, _: &mut u64| {
                threads.lock().unwrap().insert(std::thread::current().id());
                // Long enough that an idle thread, had one been started,
                // would have taken the next file.
                std::thread::sleep(Duration::from_millis(1));
                Ok(FileOutcome::Copied {
                    #[cfg(windows)]
                    publication: None,
                    reused: false,
                    version: version.clone(),
                    destination: task.destination.clone(),
                })
            };

            let result = copy_files_streaming_with_sink(
                &mut next,
                &ctx,
                &mut session,
                0,
                &copy,
                None,
                Scanned::nothing(),
            );

            assert!(result.failed.is_empty(), "{:?}", result.failed);
            assert_eq!(completed.load(Ordering::Relaxed), files as u64);
            let used = threads.lock().unwrap().len();
            assert!(
                (1..=limit).contains(&used),
                "{used} worker threads ran files with a limit of {limit}"
            );
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// A worker thins its byte counts to one in 50 ms, but a file's state
    /// changes are reported as they happen. With one worker thread, a small
    /// file finishes within 50 ms of the thread's last report, and its
    /// finalizing used to be dropped with the byte counts; a move whose
    /// source is deleted right after publication then showed no finalizing
    /// for the file at all.
    #[test]
    fn a_files_finalizing_is_reported_whatever_the_thread_reported_just_before() {
        let files = 3usize;
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        let template = root.join("source");
        fs::write(&template, b"source").unwrap();
        let version = crate::transfer_staging::capture_source_version_for_path(&template).unwrap();
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            ..Policy::default()
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(files as u64));
        let file_count = Arc::new(AtomicU64::new(files as u64));
        let completed = Arc::new(AtomicU64::new(0));
        let seen = Mutex::new(Vec::<(String, String)>::new());
        let ctx = ProgressContext {
            emit: &|update| {
                seen.lock()
                    .unwrap()
                    .push((update.status.clone(), update.current_item.clone()));
            },
            operation_id: "finalizing-report-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &file_count,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let mut session = Session::new(
            "finalizing-report-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let mut index = 0;
        let mut next = || {
            if index == files {
                return Ok(None);
            }
            index += 1;
            Ok(Some(FileTask {
                source: root.join(index.to_string()),
                destination: root.join(format!("dest-{index}")),
                size: 1,
                network: false,
                conflict: ConflictAction::Error,
                symlink: false,
                top_level: false,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            }))
        };
        let copy = |task: &FileTask, context: &CopyContext<'_>, _: &mut u64| {
            let item = task.source.to_string_lossy().to_string();
            context.progress.emit(0, item.clone(), "running", None);
            context.progress.finalizing(1, item);
            Ok(FileOutcome::Copied {
                #[cfg(windows)]
                publication: None,
                reused: false,
                version: version.clone(),
                destination: task.destination.clone(),
            })
        };

        let result = copy_files_streaming_with_sink(
            &mut next,
            &ctx,
            &mut session,
            0,
            &copy,
            None,
            Scanned::nothing(),
        );

        assert!(result.failed.is_empty(), "{:?}", result.failed);
        assert_eq!(completed.load(Ordering::Relaxed), files as u64);
        let last = root.join(files.to_string()).to_string_lossy().to_string();
        let seen = seen.lock().unwrap();
        assert!(
            seen.iter()
                .any(|(status, item)| status == "finalizing" && *item == last),
            "no finalizing for the last file in {seen:?}"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// While a file's worker is inside a flush, the list of the files in
    /// flight says that the file is saving, and no longer once the flush is
    /// over. The worker reports nothing for it and waits for nobody: the
    /// coordinator sends the list at its own pace, with what the worker's
    /// flag says then, also while the file's bytes stand still.
    #[test]
    fn a_file_that_is_being_flushed_is_said_to_be_saving() {
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        let template = root.join("source");
        fs::write(&template, b"source").unwrap();
        let version = crate::transfer_staging::capture_source_version_for_path(&template).unwrap();
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            ..Policy::default()
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(1));
        let file_count = Arc::new(AtomicU64::new(1));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "saving-report-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &file_count,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        // What each update said of the files in flight.
        let said = Mutex::new(Vec::<Vec<bool>>::new());
        let tell = |update: TuningUpdate| {
            said.lock()
                .unwrap()
                .push(update.active_files.iter().map(|file| file.saving).collect());
        };
        let mut session = Session::new(
            "saving-report-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &tell,
        );
        let mut sent = false;
        let mut next = || {
            if sent {
                return Ok(None);
            }
            sent = true;
            Ok(Some(FileTask {
                source: root.join("1"),
                destination: root.join("dest-1"),
                size: 1,
                network: false,
                conflict: ConflictAction::Error,
                symlink: false,
                top_level: false,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            }))
        };
        // Whether an update from the `from`th on lists the file as `saving`
        // says, looked for until one does or ten seconds have passed.
        let told = |from: usize, saving: bool| -> bool {
            let until = Instant::now() + Duration::from_secs(10);
            loop {
                let found = {
                    let said = said.lock().unwrap();
                    said[from.min(said.len())..]
                        .iter()
                        .any(|files| files == &[saving])
                };
                if found || Instant::now() > until {
                    return found;
                }
                std::thread::sleep(Duration::from_millis(5));
            }
        };
        let before = AtomicBool::new(false);
        let during = AtomicBool::new(false);
        let after = AtomicBool::new(false);
        let copy = |task: &FileTask, context: &CopyContext<'_>, _: &mut u64| {
            before.store(told(0, false), Ordering::Relaxed);
            let flush = context.progress.saving();
            during.store(told(0, true), Ordering::Relaxed);
            drop(flush);
            let so_far = said.lock().unwrap().len();
            after.store(told(so_far, false), Ordering::Relaxed);
            Ok(FileOutcome::Copied {
                #[cfg(windows)]
                publication: None,
                reused: false,
                version: version.clone(),
                destination: task.destination.clone(),
            })
        };

        let result = copy_files_streaming_with_sink(
            &mut next,
            &ctx,
            &mut session,
            0,
            &copy,
            None,
            Scanned::nothing(),
        );

        assert!(result.failed.is_empty(), "{:?}", result.failed);
        let said = said.lock().unwrap();
        assert!(
            before.load(Ordering::Relaxed),
            "not saving at first: {said:?}"
        );
        assert!(
            during.load(Ordering::Relaxed),
            "saving in a flush: {said:?}"
        );
        assert!(
            after.load(Ordering::Relaxed),
            "not saving after the flush: {said:?}"
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn streaming_completion_is_bounded_and_new_files_receive_current_policy() {
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        let template = root.join("source");
        fs::write(&template, b"source").unwrap();
        let version = crate::transfer_staging::capture_source_version_for_path(&template).unwrap();
        let changed = AtomicBool::new(false);
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            max_backlog: 128,
            check_mode: if changed.load(Ordering::Relaxed) {
                CheckMode::Checksum
            } else {
                CheckMode::SizeOnly
            },
            flush_on_close: changed.load(Ordering::Relaxed),
            ..Policy::default()
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(1000));
        let files = Arc::new(AtomicU64::new(1000));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "bounded-policy-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let mut session = Session::new(
            "bounded-policy-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let mut index = 0;
        let mut next = || {
            if index == 1000 {
                return Ok(None);
            }
            index += 1;
            Ok(Some(FileTask {
                source: root.join(index.to_string()),
                destination: root.join(format!("dest-{index}")),
                size: 1,
                network: false,
                conflict: ConflictAction::Error,
                symlink: false,
                top_level: false,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            }))
        };
        let mut count = 0;
        let mut sink = |_: &FileTask, _: &Path, _: Option<&str>, _: bool| {
            count += 1;
            Ok(())
        };
        let copy = |task: &FileTask, context: &CopyContext<'_>, _: &mut u64| {
            if changed.swap(true, Ordering::Relaxed) {
                assert_eq!(context.policy.check_mode, CheckMode::Checksum);
                assert!(context.policy.flush_on_close);
            } else {
                assert_eq!(context.policy.check_mode, CheckMode::SizeOnly);
                // A retry notification exercises the same live-refresh path as
                // a five-second observation without a wall-clock test delay.
                let counts = context.progress.retry_count.unwrap();
                counts.all.fetch_add(1, Ordering::Relaxed);
                counts.files.fetch_add(1, Ordering::Relaxed);
            }
            Ok(FileOutcome::Copied {
                #[cfg(windows)]
                publication: None,
                reused: false,
                version: version.clone(),
                destination: task.destination.clone(),
            })
        };
        let result = copy_files_streaming_with_sink(
            &mut next,
            &ctx,
            &mut session,
            0,
            &copy,
            Some(&mut sink),
            Scanned::nothing(),
        );
        assert!(result.failed.is_empty(), "{:?}", result.failed);
        assert_eq!(count, 1000);
        assert!(result.completed.is_empty());
        assert!(
            result.retained_tasks_peak <= 160,
            "{} retained tasks",
            result.retained_tasks_peak
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// Files that fail after their last byte (a refused rename into place)
    /// keep their bytes in the readout: the bar never runs backwards, and the
    /// result says how much was written.
    #[test]
    fn late_failures_never_move_the_readout_backwards() {
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        const SIZE: u64 = 65536;
        let tasks: Vec<_> = (0..4)
            .map(|index| FileTask {
                source: root.join(format!("{index}.bin")),
                destination: root.join(format!("dest-{index}.bin")),
                size: SIZE,
                network: false,
                conflict: ConflictAction::Error,
                symlink: false,
                top_level: true,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            })
            .collect();
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(4 * SIZE));
        let files = Arc::new(AtomicU64::new(4));
        let completed = Arc::new(AtomicU64::new(0));
        let updates = Mutex::new(Vec::<u64>::new());
        let ctx = ProgressContext {
            emit: &|update: ProgressUpdate| updates.lock().unwrap().push(update.current),
            operation_id: "late-failure-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now() - Duration::from_secs(1)),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 2,
            ..Policy::default()
        };
        let mut session = Session::new(
            "late-failure-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let copy = |task: &FileTask, context: &CopyContext<'_>, _: &mut u64| {
            // Past the worker's 50 ms emit throttle, so every file's full
            // progress reaches the scheduler before the file fails.
            std::thread::sleep(Duration::from_millis(60));
            context.progress.emit_now(
                task.size,
                task.size,
                task.source.to_string_lossy().into(),
                "running",
                None,
            );
            std::thread::sleep(Duration::from_millis(60));
            Err(format!(
                "Finalize destination [{}]: refused",
                task.destination.display()
            ))
        };
        let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);

        assert_eq!(result.failed.len(), 4);
        assert_eq!(result.failed_bytes, 4 * SIZE);
        let updates = updates.lock().unwrap();
        assert!(
            updates.windows(2).all(|pair| pair[0] <= pair[1]),
            "readout ran backwards: {updates:?}"
        );
        assert!(updates.iter().any(|&current| current > 0), "{updates:?}");
        fs::remove_dir_all(root).unwrap();
    }

    fn exercise(cancel_during_copy: bool) {
        let root = std::env::temp_dir().join(format!(
            "sumafile_parallel_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst")).unwrap();
        let tasks: Vec<_> = (0..6)
            .map(|index| {
                let source = root.join("src").join(format!("{index}.bin"));
                fs::write(&source, vec![index as u8; 65536]).unwrap();
                FileTask {
                    source,
                    destination: root.join("dst").join(format!("{index}.bin")),
                    size: 65536,
                    network: false,
                    conflict: ConflictAction::Error,
                    symlink: false,
                    top_level: true,
                    merge_root: None,
                    delete_source: false,
                    retry: false,
                    in_new_folder: false,
                    absent: false,
                    scan: None,
                }
            })
            .collect();
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(6 * 65536));
        let files = Arc::new(AtomicU64::new(6));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "parallel-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let snapshots = Mutex::new(Vec::new());
        let emit = |update| snapshots.lock().unwrap().push(update);
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 3,
            ..Policy::default()
        };
        let mut session = Session::new(
            "parallel-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &emit,
        );
        let started = Arc::new(AtomicU64::new(0));
        let observed_started = started.clone();
        let requested_cancel = cancel.clone();
        let copy = move |task: &FileTask, context: &CopyContext<'_>, bytes: &mut u64| {
            observed_started.fetch_add(1, Ordering::SeqCst);
            let deadline = Instant::now() + Duration::from_secs(3);
            // A bounded rendezvous catches accidental serialization without
            // making a regressed test hang forever on a Barrier.
            while observed_started.load(Ordering::SeqCst) < 3 {
                if Instant::now() >= deadline {
                    return Err("Workers did not overlap".into());
                }
                std::thread::sleep(Duration::from_millis(1));
            }
            if cancel_during_copy {
                requested_cancel.store(true, Ordering::Relaxed);
                while context.progress.check_cancelled().is_ok() {
                    if Instant::now() >= deadline {
                        return Err("Worker did not receive cancellation".into());
                    }
                    std::thread::sleep(Duration::from_millis(1));
                }
                return context.progress.check_cancelled();
            }
            copy_task(task, context, bytes)
                .map(|_| ())
                .map_err(String::from)
        };
        let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);
        if cancel_during_copy {
            assert_eq!(result.first_failure().unwrap().1, "Operation cancelled");
            assert_eq!(started.load(Ordering::SeqCst), 3);
            assert!(result.completed.is_empty());
            assert_eq!(fs::read_dir(root.join("dst")).unwrap().count(), 0);
        } else {
            assert!(result.failed.is_empty(), "{:?}", result.failed);
            assert_eq!(result.bytes, 6 * 65536);
            assert_eq!(completed.load(Ordering::Relaxed), 6);
            for task in &tasks {
                assert_eq!(
                    fs::read(&task.source).unwrap(),
                    fs::read(&task.destination).unwrap()
                );
            }
        }
        let snapshots = snapshots.lock().unwrap();
        assert!(snapshots.iter().any(|s| s.active_files.len() == 3));
        assert!(snapshots.last().unwrap().active_files.is_empty());
        fs::remove_dir_all(&root).unwrap();
    }

    fn delayed_filesystem_transfer(operation: &'static str, network: bool) {
        use crate::transfer_test_io::DelayedIo;
        for mode in [
            Mode::Automatic,
            Mode::Conservative,
            Mode::Maximum,
            Mode::Manual,
        ] {
            let root = std::env::temp_dir().join(format!(
                "sumafile_latency_{}",
                crate::progress::generate_transfer_operation_id()
            ));
            fs::create_dir_all(root.join("src")).unwrap();
            fs::create_dir_all(root.join("dst")).unwrap();
            let bytes: Vec<u8> = (0..256 * 1024).map(|n| (n % 251) as u8).collect();
            let tasks: Vec<_> = (0..8)
                .map(|index| {
                    let source = root.join("src").join(format!("{index}.bin"));
                    fs::write(&source, &bytes).unwrap();
                    FileTask {
                        source,
                        destination: root.join("dst").join(format!("{index}.bin")),
                        size: bytes.len() as u64,
                        network,
                        conflict: ConflictAction::Error,
                        symlink: false,
                        top_level: true,
                        merge_root: None,
                        delete_source: false,
                        retry: false,
                        in_new_folder: false,
                        absent: false,
                        scan: None,
                    }
                })
                .collect();
            let cancel = Arc::new(AtomicBool::new(false));
            let total = Arc::new(AtomicU64::new((bytes.len() * tasks.len()) as u64));
            let files = Arc::new(AtomicU64::new(tasks.len() as u64));
            let completed = Arc::new(AtomicU64::new(0));
            let ctx = ProgressContext {
                emit: &|_| {},
                operation_id: "latency-job",
                operation_type: operation,
                cancel: &cancel,
                total_bytes: &total,
                total_files: &files,
                completed_files: &completed,
                last_running_emit: Mutex::new(Instant::now()),
                retry_count: None,
                rate_limit: None,
                write_latency: None,
                transferred: None,
                saving: None,
                task: sumafile_transfer::task::detached(),
            };
            let snapshots = Mutex::new(Vec::new());
            let emit = |update| snapshots.lock().unwrap().push(update);
            let policy = || Policy {
                mode,
                max_concurrency: 4,
                manual_concurrency: 4,
                ..Policy::default()
            };
            let mut session = Session::new(
                "latency-job",
                operation,
                &[],
                &root.to_string_lossy(),
                &policy,
                &emit,
            );
            let started = Instant::now();
            let copy = |task: &FileTask, context: &CopyContext<'_>, copied: &mut u64| {
                let mut input = DelayedIo::new(fs::File::open(&task.source).unwrap(), true);
                let mut output = DelayedIo::new(fs::File::create(&task.destination).unwrap(), true);
                *copied = super::super::execute::copy_file_stream(
                    &mut input,
                    &mut output,
                    &task.source,
                    &task.destination,
                    context,
                    0,
                    0,
                    task.size,
                    context.buffer_size(),
                )
                .map_err(String::from)?;
                Ok(())
            };
            let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);
            assert!(result.failed.is_empty(), "{:?}", result.failed);
            assert_eq!(result.completed.len(), tasks.len());
            assert_eq!(result.bytes, (bytes.len() * tasks.len()) as u64);
            for task in &tasks {
                assert_eq!(fs::read(&task.destination).unwrap(), bytes);
            }
            let snapshots = snapshots.lock().unwrap();
            assert!(snapshots
                .iter()
                .all(|s| !s.explanation.contains("safety limit")
                    && !s.explanation.contains("Retrying")));
            if mode == Mode::Manual {
                assert!(snapshots.iter().all(|s| s.concurrency == 4));
            }
            // After repeated >750 ms successful I/O, unlimited still means unlimited.
            let wait = Instant::now();
            session.limiter.wait(64 * 1024 * 1024, &cancel).unwrap();
            assert!(wait.elapsed() < Duration::from_millis(100));
            eprintln!("latency filesystem operation={operation} network={network} mode={mode:?}: 8 files, exact contents, no hidden cap, {:.2}s", started.elapsed().as_secs_f64());
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn local_copy_with_cloud_read_and_nas_write_latency() {
        delayed_filesystem_transfer("copy", false);
    }
    #[test]
    fn mounted_copy_with_cloud_read_and_nas_write_latency() {
        delayed_filesystem_transfer("copy", true);
    }
    #[test]
    fn local_move_stream_with_cloud_read_and_nas_write_latency() {
        delayed_filesystem_transfer("move", false);
    }
    #[test]
    fn mounted_move_stream_with_cloud_read_and_nas_write_latency() {
        delayed_filesystem_transfer("move", true);
    }

    #[test]
    fn workers_overlap_commit_exact_bytes_and_clear_active_snapshot() {
        exercise(false);
    }

    #[test]
    fn cancellation_joins_active_workers_and_stops_scheduling() {
        exercise(true);
    }

    #[test]
    fn slow_file_in_first_128_batch_does_not_block_later_files() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_rolling_queue_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst")).unwrap();
        let total_task_count = 160usize;
        let tasks: Vec<_> = (0..total_task_count)
            .map(|index| {
                let source = root.join("src").join(format!("{index:03}.bin"));
                fs::write(&source, [index as u8; 16]).unwrap();
                FileTask {
                    source,
                    destination: root.join("dst").join(format!("{index:03}.bin")),
                    size: 16,
                    network: false,
                    conflict: ConflictAction::Error,
                    symlink: false,
                    top_level: true,
                    merge_root: None,
                    delete_source: false,
                    retry: false,
                    in_new_folder: false,
                    absent: false,
                    scan: None,
                }
            })
            .collect();

        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new((total_task_count * 16) as u64));
        let files = Arc::new(AtomicU64::new(total_task_count as u64));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "rolling-queue-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 4,
            ..Policy::default()
        };
        let mut session = Session::new(
            "rolling-queue-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );

        let later_files_completed = Arc::new(AtomicU64::new(0));
        let later_files_for_worker = later_files_completed.clone();
        let slow_file_path = tasks[0].source.clone();

        let snapshot =
            crate::transfer_staging::capture_source_version_for_path(&tasks[1].source).unwrap();
        let copy = move |task: &FileTask, _context: &CopyContext<'_>, bytes: &mut u64| {
            if task.source == slow_file_path {
                // Wait until at least 20 files beyond the first 128-file window (indices 128..160)
                // have been scheduled and completed while this slow file in batch 0 is still active!
                let deadline = Instant::now() + Duration::from_secs(5);
                while later_files_for_worker.load(Ordering::SeqCst) < 20 {
                    if Instant::now() >= deadline {
                        return Err(
                            "Files beyond the first 128-file batch were blocked by slow file"
                                .into(),
                        );
                    }
                    std::thread::sleep(Duration::from_millis(2));
                }
            }
            // This regression tests scheduling independence from a straggler.
            // Disk flush throughput is covered by the actual-copy tests.
            *bytes += task.size;
            if let Some(stem) = task.source.file_stem().and_then(|s| s.to_str()) {
                if let Ok(idx) = stem.parse::<usize>() {
                    if idx >= 128 {
                        later_files_for_worker.fetch_add(1, Ordering::SeqCst);
                    }
                }
            }
            Ok(FileOutcome::Copied {
                #[cfg(windows)]
                publication: None,
                reused: false,
                version: snapshot.clone(),
                destination: task.destination.clone(),
            })
        };

        let mut iter = tasks.iter().cloned();
        let result =
            copy_files_streaming_using(&mut || Ok(iter.next()), &ctx, &mut session, 0, &copy);
        assert!(result.failed.is_empty(), "{:?}", result.failed);
        assert_eq!(result.completed.len(), total_task_count);
        assert_eq!(later_files_completed.load(Ordering::SeqCst), 32);

        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn readahead_scanner_streams_large_small_file_tree_with_scaled_concurrency() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_small_tree_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let src_root = root.join("src");
        let dst_root = root.join("dst");
        fs::create_dir_all(&src_root).unwrap();

        let total_files_expected = 300usize;
        for i in 0..total_files_expected {
            let folder = src_root.join(format!("bucket_{:02}", i / 25));
            fs::create_dir_all(&folder).unwrap();
            fs::write(
                folder.join(format!("small_{i:04}.txt")),
                format!("payload-{i}").as_bytes(),
            )
            .unwrap();
        }

        let cancel = Arc::new(AtomicBool::new(false));
        let total_bytes = Arc::new(AtomicU64::new(0));
        let total_files = Arc::new(AtomicU64::new(0));
        let completed_files = Arc::new(AtomicU64::new(0));
        let progress = ProgressContext {
            emit: &|_| {},
            operation_id: "small-tree-test",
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
        let active_policy = Policy {
            mode: Mode::Automatic,
            max_concurrency: 16,
            checkers: 8,
            memory_budget_mb: 24,
            ..Policy::default()
        };
        let copy_ctx = CopyContext {
            progress: &progress,
            operation_id: "small-tree-test",
            records: &crate::transfer_journal::FolderRecords::new("small-tree-test"),
            network: false,
            policy: active_policy.clone(),
        };
        let snapshots = Mutex::new(Vec::new());
        let emit_tuning = |update| snapshots.lock().unwrap().push(update);
        let policy = || active_policy.clone();
        let mut session = Session::new(
            "small-tree-test",
            "copy",
            &[src_root.to_string_lossy().into_owned()],
            &dst_root.to_string_lossy(),
            &policy,
            &emit_tuning,
        );
        let mut completed_bytes = 0u64;
        let manifest = copy_tree(
            &src_root,
            &dst_root,
            &copy_ctx,
            &mut completed_bytes,
            false,
            &mut session,
        )
        .expect("small-file tree copy should succeed");

        // A copy records nothing to delete afterwards.
        assert!(manifest.files.is_empty());
        assert!(manifest.source_dirs.is_empty());
        assert_eq!(
            completed_files.load(Ordering::Relaxed),
            total_files_expected as u64
        );
        let snapshots = snapshots.lock().unwrap();
        assert!(
            snapshots.iter().any(|s| s.concurrency >= 12),
            "Expected small-file tree burst to scale concurrency to at least 12"
        );
        for i in 0..total_files_expected {
            let copied = dst_root
                .join(format!("bucket_{:02}", i / 25))
                .join(format!("small_{i:04}.txt"));
            assert_eq!(fs::read(copied).unwrap(), format!("payload-{i}").as_bytes());
        }

        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn high_level_retry_pass_recovers_transient_straggler_after_healthy_batch_completes() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_high_level_retry_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst")).unwrap();
        let tasks: Vec<_> = (0..10)
            .map(|index| {
                let source = root.join("src").join(format!("{index}.bin"));
                fs::write(&source, vec![index as u8; 1024]).unwrap();
                FileTask {
                    source,
                    destination: root.join("dst").join(format!("{index}.bin")),
                    size: 1024,
                    network: false,
                    conflict: ConflictAction::Error,
                    symlink: false,
                    top_level: true,
                    merge_root: None,
                    delete_source: false,
                    retry: false,
                    in_new_folder: false,
                    absent: false,
                    scan: None,
                }
            })
            .collect();
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(10 * 1024));
        let files = Arc::new(AtomicU64::new(10));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "hl-retry-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let policy = || Policy::default();
        let mut session = Session::new(
            "hl-retry-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let flaky_source = tasks[2].source.clone();
        let flaky_attempts = Arc::new(AtomicU64::new(0));
        let healthy_finished_before_retry = Arc::new(AtomicU64::new(0));
        let healthy_counter = Arc::new(AtomicU64::new(0));

        let copy = {
            let flaky_attempts = flaky_attempts.clone();
            let healthy_finished_before_retry = healthy_finished_before_retry.clone();
            let healthy_counter = healthy_counter.clone();
            move |task: &FileTask, context: &CopyContext<'_>, bytes: &mut u64| {
                if task.source == flaky_source {
                    let attempt = flaky_attempts.fetch_add(1, Ordering::SeqCst);
                    if attempt == 0 {
                        return Err("RETRYABLE: Read source [2.bin]: timed out".into());
                    }
                    healthy_finished_before_retry
                        .store(healthy_counter.load(Ordering::SeqCst), Ordering::SeqCst);
                }
                copy_task(task, context, bytes)?;
                if task.source != flaky_source {
                    healthy_counter.fetch_add(1, Ordering::SeqCst);
                }
                Ok(())
            }
        };

        let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);
        assert!(result.failed.is_empty(), "{:?}", result.failed);
        assert_eq!(result.completed.len(), 10);
        assert_eq!(flaky_attempts.load(Ordering::SeqCst), 2);
        assert_eq!(
            healthy_finished_before_retry.load(Ordering::SeqCst),
            9,
            "All 9 healthy files should complete before the deferred high-level retry pass runs"
        );
        for task in &tasks {
            assert_eq!(
                fs::read(&task.source).unwrap(),
                fs::read(&task.destination).unwrap()
            );
        }
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn order_by_size_and_name_controls_dispatch_order_and_checksum_inplace_policy_works() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_order_by_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst_asc")).unwrap();
        fs::create_dir_all(root.join("dst_desc")).unwrap();

        let sizes = [
            ("c.bin", 4096usize),
            ("a.bin", 512usize),
            ("b.bin", 2048usize),
        ];
        let make_tasks = |dst_sub: &str| -> Vec<FileTask> {
            sizes
                .iter()
                .map(|(name, sz)| {
                    let source = root.join("src").join(name);
                    fs::write(&source, vec![0x5Au8; *sz]).unwrap();
                    FileTask {
                        source,
                        destination: root.join(dst_sub).join(name),
                        size: *sz as u64,
                        network: false,
                        conflict: ConflictAction::Error,
                        symlink: false,
                        top_level: true,
                        merge_root: None,
                        delete_source: false,
                        retry: false,
                        in_new_folder: false,
                        absent: false,
                        scan: None,
                    }
                })
                .collect()
        };

        for (order_by, dst_sub, expected_sizes) in [
            (OrderBy::SizeAsc, "dst_asc", vec![512u64, 2048, 4096]),
            (OrderBy::SizeDesc, "dst_desc", vec![4096u64, 2048, 512]),
        ] {
            let tasks = make_tasks(dst_sub);
            let cancel = Arc::new(AtomicBool::new(false));
            let total = Arc::new(AtomicU64::new(tasks.iter().map(|t| t.size).sum()));
            let files = Arc::new(AtomicU64::new(tasks.len() as u64));
            let completed = Arc::new(AtomicU64::new(0));
            let ctx = ProgressContext {
                emit: &|_| {},
                operation_id: "order-by-test",
                operation_type: "copy",
                cancel: &cancel,
                total_bytes: &total,
                total_files: &files,
                completed_files: &completed,
                last_running_emit: Mutex::new(Instant::now()),
                retry_count: None,
                rate_limit: None,
                write_latency: None,
                transferred: None,
                saving: None,
                task: sumafile_transfer::task::detached(),
            };
            let policy = || Policy {
                mode: Mode::Manual,
                manual_concurrency: 1,
                order_by,
                inplace: true,
                check_mode: CheckMode::Checksum,
                ..Policy::default()
            };
            let mut session = Session::new(
                "order-by-test",
                "copy",
                &[],
                &root.to_string_lossy(),
                &policy,
                &|_| {},
            );
            let dispatched_sizes = Arc::new(Mutex::new(Vec::new()));
            let dispatched_clone = dispatched_sizes.clone();
            let copy = move |task: &FileTask, context: &CopyContext<'_>, bytes: &mut u64| {
                dispatched_clone.lock().unwrap().push(task.size);
                copy_task(task, context, bytes)
                    .map(|_| ())
                    .map_err(String::from)
            };
            let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);
            assert!(result.failed.is_empty(), "{:?}", result.failed);
            assert_eq!(*dispatched_sizes.lock().unwrap(), expected_sizes);
        }

        fs::remove_dir_all(&root).unwrap();
    }

    /// A panic while one file is copied used to end its worker thread with
    /// the file in its hands. The pass then stopped listening to the other
    /// threads, which blocked for good, or it ended by a panic of its own.
    #[test]
    fn a_panic_while_copying_one_file_fails_that_file_and_the_rest_is_copied() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_worker_panic_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst")).unwrap();
        let tasks: Vec<_> = (0..12)
            .map(|index| {
                let source = root.join("src").join(format!("{index}.bin"));
                fs::write(&source, vec![index as u8; 4096]).unwrap();
                FileTask {
                    source,
                    destination: root.join("dst").join(format!("{index}.bin")),
                    size: 4096,
                    network: false,
                    conflict: ConflictAction::Error,
                    symlink: false,
                    top_level: true,
                    merge_root: None,
                    delete_source: false,
                    retry: false,
                    in_new_folder: false,
                    absent: false,
                    scan: None,
                }
            })
            .collect();
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(12 * 4096));
        let files = Arc::new(AtomicU64::new(12));
        let completed = Arc::new(AtomicU64::new(0));
        let ctx = ProgressContext {
            emit: &|_| {},
            operation_id: "worker-panic-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(Instant::now()),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 4,
            ..Policy::default()
        };
        let mut session = Session::new(
            "worker-panic-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let copy = |task: &FileTask, context: &CopyContext<'_>, bytes: &mut u64| {
            if task.source.ends_with("5.bin") {
                panic!("planted for the test");
            }
            copy_task(task, context, bytes)
                .map(|_| ())
                .map_err(String::from)
        };

        let result = copy_files_using(&tasks, &ctx, &mut session, 0, &copy);

        assert_eq!(result.failed.len(), 1, "{:?}", result.failed);
        let (_, failure) = &result.failed[0];
        assert!(failure.source.ends_with("5.bin"), "{failure:?}");
        assert!(
            failure.failure.message.contains("stopped unexpectedly")
                && failure.failure.message.contains("planted for the test"),
            "{failure:?}"
        );
        assert!(result.scan_error.is_none(), "{:?}", result.scan_error);
        assert_eq!(result.completed.len(), 11);
        for task in tasks.iter().filter(|task| !task.source.ends_with("5.bin")) {
            assert_eq!(
                fs::read(&task.source).unwrap(),
                fs::read(&task.destination).unwrap()
            );
        }
        fs::remove_dir_all(&root).unwrap();
    }

    /// A retried move that finds a file at its destination deletes the
    /// source when that file counts as the copy. With "Size only", or with
    /// size and time, a different file counted, and the move deleted the
    /// source of a file it had never copied.
    #[test]
    fn a_retried_move_keeps_its_source_when_a_different_file_is_at_the_destination() {
        retried_move("sumafile_retried_move", |root, ctx, task| {
            // Same size, different bytes: not the copy.
            let different = task("different.txt");
            fs::write(&different.source, b"NEW").unwrap();
            fs::write(&different.destination, b"OLD").unwrap();
            let mut bytes = 0u64;
            let error = copy_task(&different, ctx, &mut bytes)
                .expect_err("a different file at the destination is a conflict");
            assert!(error.is_conflict(), "{error}");
            assert_eq!(fs::read(&different.source).unwrap(), b"NEW");
            assert_eq!(fs::read(&different.destination).unwrap(), b"OLD");

            // The same bytes: the earlier pass copied it, and only the source is left to delete.
            let same = task("same.txt");
            fs::write(&same.source, b"NEW").unwrap();
            fs::write(&same.destination, b"NEW").unwrap();
            // The copy may then be the only one: it is forced to disk under its
            // name before the source goes, as a first pass forces it. The retry
            // used to delete the source of a copy the first pass had refused to
            // delete it for, because that copy could not be forced to disk.
            let counter = sumafile_transfer::ops::Counter::under(&root.join("dst"));
            let outcome = copy_task(&same, ctx, &mut bytes).expect("the copy is already there");
            assert!(matches!(outcome, FileOutcome::Copied { reused: true, .. }));
            assert_eq!(
                counter.counts().get(sumafile_transfer::ops::Op::Flush),
                1,
                "the copy is forced to disk before its source is deleted"
            );
            assert!(!same.source.exists());
            assert_eq!(fs::read(&same.destination).unwrap(), b"NEW");
        });
    }

    /// A move retried with a destination that the earlier pass completed and
    /// that is read-only, like its source: the retry opens it past its
    /// attribute, which is put back at once, writes its streams with the
    /// attribute off for that time only, flushes it and deletes the source.
    /// It used to fail on every retry, and keep the source.
    #[test]
    fn a_retried_move_finishes_a_read_only_destination_with_its_streams() {
        retried_move("sumafile_retried_read_only", |root, ctx, task| {
            sumafile_transfer::staging::read_only_rule::applies_under(root);
            let readonly = task("readonly.txt");
            fs::write(&readonly.source, b"NEW").unwrap();
            #[cfg(windows)]
            fs::write(
                readonly.source.with_file_name("readonly.txt:notes"),
                b"only copy",
            )
            .unwrap();
            fs::write(&readonly.destination, b"NEW").unwrap();
            let set_read_only = |read_only: bool| {
                let mut permissions = fs::metadata(&readonly.destination).unwrap().permissions();
                #[allow(clippy::permissions_set_readonly_false)]
                permissions.set_readonly(read_only);
                fs::set_permissions(&readonly.destination, permissions).unwrap();
            };
            set_read_only(true);
            let counter = sumafile_transfer::ops::Counter::under(&root.join("dst"));
            let mut bytes = 0u64;

            let outcome = copy_task(&readonly, ctx, &mut bytes);

            sumafile_transfer::staging::read_only_rule::lifted(root);
            let read_only = fs::metadata(&readonly.destination)
                .unwrap()
                .permissions()
                .readonly();
            set_read_only(false);
            let outcome = outcome.expect("the retry finishes the move");
            assert!(matches!(outcome, FileOutcome::Copied { reused: true, .. }));
            assert!(!readonly.source.exists());
            assert_eq!(fs::read(&readonly.destination).unwrap(), b"NEW");
            assert!(read_only, "the destination is read-only again");
            // The file is forced to disk, and on Windows its one stream too.
            let flushes = if cfg!(windows) { 2 } else { 1 };
            assert_eq!(
                counter.counts().get(sumafile_transfer::ops::Op::Flush),
                flushes
            );
            #[cfg(windows)]
            assert_eq!(
                fs::read(readonly.destination.with_file_name("readonly.txt:notes")).unwrap(),
                b"only copy"
            );
        });
    }

    /// A move retried onto `root/dst`, with what [`copy_task`] needs: its
    /// context, and a task for a file of three bytes named in `root/src`.
    fn retried_move(name: &str, body: impl FnOnce(&Path, &CopyContext, &dyn Fn(&str) -> FileTask)) {
        let root = std::env::temp_dir().join(format!(
            "{name}_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("dst")).unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(3));
        let files = Arc::new(AtomicU64::new(1));
        let completed = Arc::new(AtomicU64::new(0));
        let progress = ProgressContext {
            emit: &|_| {},
            operation_id: "retried-move-test",
            operation_type: "move",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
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
            operation_id: "retried-move-test",
            records: &crate::transfer_journal::FolderRecords::new("retried-move-test"),
            network: false,
            policy: Policy {
                check_mode: CheckMode::SizeOnly,
                ..Policy::default()
            },
        };
        let task = |name: &str| FileTask {
            source: root.join("src").join(name),
            destination: root.join("dst").join(name),
            size: 3,
            network: false,
            conflict: ConflictAction::Error,
            symlink: false,
            top_level: true,
            merge_root: None,
            delete_source: true,
            retry: true,
            in_new_folder: false,
            absent: false,
            scan: None,
        };

        body(&root, &ctx, &task);
        let _ = fs::remove_dir_all(&root);
    }

    /// F05 of the audit of 2026-12-09. Each stream of a large file opens the
    /// source by its path. A file saved over the source after the copy had
    /// opened it, and before a stream did, gave a destination made of two
    /// versions; the check at the end looked at the copy's own handle only.
    #[test]
    fn a_stream_that_opens_another_file_than_the_copy_did_fails_the_copy() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_stream_identity_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&root).unwrap();
        let src = root.join("large.bin");
        let dst = root.join("copy.bin");
        let first: Vec<u8> = (0..1024 * 1024u32).map(|i| (i % 251) as u8).collect();
        let second: Vec<u8> = first.iter().map(|byte| byte ^ 0xff).collect();
        fs::write(&src, &first).unwrap();
        // The copy opens the source, and then an editor saves over it by
        // replacement: the path now names another file of the same length.
        let opened = fs::File::open(&src).unwrap();
        let saved = root.join("large.bin.tmp");
        fs::write(&saved, &second).unwrap();
        fs::rename(&saved, &src).unwrap();

        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(first.len() as u64));
        let files = Arc::new(AtomicU64::new(1));
        let completed = Arc::new(AtomicU64::new(0));
        let progress = ProgressContext {
            emit: &|_| {},
            operation_id: "stream-identity-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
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
            operation_id: "stream-identity-test",
            records: &crate::transfer_journal::FolderRecords::new("stream-identity-test"),
            network: false,
            policy: Policy::default(),
        };
        let mut dst_file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&dst)
            .unwrap();
        let error = super::super::execute::copy_file_multistream(
            &opened,
            &src,
            &dst,
            &mut dst_file,
            &ctx,
            0,
            first.len() as u64,
            64 * 1024,
            4,
            None,
            None,
        )
        .expect_err("the streams read another file than the copy opened");
        assert!(
            error.to_string().contains("Source changed during transfer"),
            "{error}"
        );

        // The same file all along copies as before.
        drop(dst_file);
        fs::remove_file(&dst).unwrap();
        let opened = fs::File::open(&src).unwrap();
        let mut dst_file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&dst)
            .unwrap();
        let copied = super::super::execute::copy_file_multistream(
            &opened,
            &src,
            &dst,
            &mut dst_file,
            &ctx,
            0,
            second.len() as u64,
            64 * 1024,
            4,
            None,
            None,
        )
        .expect("an unchanged source copies");
        assert_eq!(copied, second.len() as u64);
        drop(dst_file);
        assert_eq!(fs::read(&dst).unwrap(), second);
        fs::remove_dir_all(&root).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn overlapped_and_multistream_copy_commit_exact_bytes() {
        let root = std::env::temp_dir().join(format!(
            "sumafile_overlapped_multistream_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&root).unwrap();
        let src = root.join("large_source.bin");
        let dst_overlapped = root.join("large_overlapped.bin");
        let dst_multistream = root.join("large_multistream.bin");

        let payload: Vec<u8> = (0..(2 * 1024 * 1024 + 371))
            .map(|i| ((i * 31 + 17) % 251) as u8)
            .collect();
        fs::write(&src, &payload).unwrap();

        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(payload.len() as u64));
        let files = Arc::new(AtomicU64::new(1));
        let completed = Arc::new(AtomicU64::new(0));
        let progress = ProgressContext {
            emit: &|_| {},
            operation_id: "overlapped-multistream-test",
            operation_type: "move",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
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
            operation_id: "overlapped-multistream-test",
            records: &crate::transfer_journal::FolderRecords::new("overlapped-multistream-test"),
            network: true, // 512 KiB buffer -> triggers 3-slot overlapped ring buffer on 2 MiB file
            policy: Policy::default(),
        };
        let mut completed_bytes = 0u64;
        let outcome = super::super::execute::copy_file_with_progress_versioned(
            &src,
            &dst_overlapped,
            &ctx,
            &mut completed_bytes,
            ConflictAction::Error,
            false,
        )
        .expect("overlapped ring-buffer copy should succeed");
        let FileOutcome::Copied { version, .. } = outcome else {
            panic!("overlapped copy must publish the file");
        };
        // Default integrity mode relies on size, timestamps and file identity.
        assert!(version.content_hash.is_none());
        assert_eq!(fs::read(&dst_overlapped).unwrap(), payload);

        let mut dst_file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&dst_multistream)
            .unwrap();
        let opened_source = fs::File::open(&src).unwrap();
        let copied = super::super::execute::copy_file_multistream(
            &opened_source,
            &src,
            &dst_multistream,
            &mut dst_file,
            &ctx,
            0,
            payload.len() as u64,
            256 * 1024,
            4,
            None,
            None,
        )
        .expect("4-stream parallel byte-range copy should succeed");
        assert_eq!(copied, payload.len() as u64);
        drop(dst_file);
        assert_eq!(fs::read(&dst_multistream).unwrap(), payload);
        for _ in 0..16 {
            let mut broken_destination = fs::OpenOptions::new()
                .write(true)
                .open(&dst_multistream)
                .unwrap();
            let error = super::super::execute::copy_file_multistream(
                &opened_source,
                &src,
                &dst_multistream,
                &mut broken_destination,
                &ctx,
                0,
                payload.len() as u64 * 2,
                64 * 1024,
                16,
                None,
                None,
            )
            .unwrap_err();
            assert!(
                error.message.contains("Source became shorter"),
                "{}",
                error.message
            );
            assert!(!cancel.load(Ordering::Relaxed));
        }

        // Every stream has ended and closed its files by now: the copy joins
        // them before it answers. What can still hold a file here is another
        // program (a virus scanner reading the 16 files just written), and
        // that says nothing about the copy, so it does not fail this test.
        drop(opened_source);
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn skipped_files_count_toward_progress_bytes_without_changing_copied_bytes() {
        let root = std::env::temp_dir().join(crate::progress::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        const SIZE: u64 = 65536;
        let template = root.join("template");
        fs::write(&template, vec![1u8; SIZE as usize]).unwrap();
        let version = crate::transfer_staging::capture_source_version_for_path(&template).unwrap();

        let tasks = vec![
            FileTask {
                source: root.join("skipped.bin"),
                destination: root.join("dst_skipped.bin"),
                size: SIZE,
                network: false,
                conflict: ConflictAction::Skip,
                symlink: false,
                top_level: true,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            },
            FileTask {
                source: root.join("copied.bin"),
                destination: root.join("dst_copied.bin"),
                size: SIZE,
                network: false,
                conflict: ConflictAction::Skip,
                symlink: false,
                top_level: true,
                merge_root: None,
                delete_source: false,
                retry: false,
                in_new_folder: false,
                absent: false,
                scan: None,
            },
        ];

        let cancel = Arc::new(AtomicBool::new(false));
        let total = Arc::new(AtomicU64::new(SIZE * 2));
        let files = Arc::new(AtomicU64::new(2));
        let completed = Arc::new(AtomicU64::new(0));
        let updates = Mutex::new(Vec::<u64>::new());
        let ctx = ProgressContext {
            emit: &|update: ProgressUpdate| updates.lock().unwrap().push(update.current),
            operation_id: "skipped-progress-test",
            operation_type: "copy",
            cancel: &cancel,
            total_bytes: &total,
            total_files: &files,
            completed_files: &completed,
            last_running_emit: Mutex::new(
                Instant::now()
                    .checked_sub(Duration::from_secs(1))
                    .unwrap_or_else(Instant::now),
            ),
            retry_count: None,
            rate_limit: None,
            write_latency: None,
            transferred: None,
            saving: None,
            task: sumafile_transfer::task::detached(),
        };
        let policy = || Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            ..Policy::default()
        };
        let mut session = Session::new(
            "skipped-progress-test",
            "copy",
            &[],
            &root.to_string_lossy(),
            &policy,
            &|_| {},
        );
        let mut iter = tasks.into_iter();
        let copy = |task: &FileTask, _context: &CopyContext<'_>, copied: &mut u64| {
            if task.source.ends_with("skipped.bin") {
                Ok(FileOutcome::Skipped)
            } else {
                std::thread::sleep(Duration::from_millis(100));
                *copied = SIZE;
                Ok(FileOutcome::Copied {
                    #[cfg(windows)]
                    publication: None,
                    reused: false,
                    version: version.clone(),
                    destination: task.destination.clone(),
                })
            }
        };
        let result =
            copy_files_streaming_using(&mut || Ok(iter.next()), &ctx, &mut session, 0, &copy);

        assert_eq!(result.bytes, SIZE);
        assert_eq!(result.skipped_bytes, SIZE);
        assert_eq!(result.skipped.len(), 1);
        assert_eq!(completed.load(Ordering::Relaxed), 2);
        let updates = updates.into_inner().unwrap();
        assert!(
            updates.contains(&SIZE) && updates.contains(&(SIZE * 2)),
            "emitted progress must include skipped bytes and final total: {updates:?}"
        );

        fs::remove_dir_all(&root).unwrap();
    }
}
