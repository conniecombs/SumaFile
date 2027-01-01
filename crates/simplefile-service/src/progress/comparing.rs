//! A comparison that copies nothing.
//!
//! The folders of a selection are read at both sides as a copy reads them
//! (the same permits, the same tuning, the same listings tried again), and
//! every entry of the source is put in a class from the two listings. No
//! worker starts, nothing is created at the destination, and nothing is
//! written at either side.

use super::adaptive::Session;
use super::parallel::{list_destination, listed, TuningUpdate};
use super::scan::{Again, Sides};
use super::scans::{Pass, Scans};
use super::tuning::Policy;
use crate::transfer_reliability::{Failure, CANCELLED_MESSAGE};
use serde::Serialize;
use simplefile_core::models::ProgressUpdate;
use simplefile_core::path_conflict::collapse_separators;
use std::collections::{HashSet, VecDeque};
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};
use sumafile_transfer::compare::{classify, Class, Kind, Report, Table, There};
use sumafile_transfer::resources::RateLimit;
use sumafile_transfer::saved_scan;
use sumafile_transfer::task::Task;
use sumafile_transfer::tuning::LaneReport;

#[cfg(test)]
use super::parallel::scan_seams;
#[cfg(test)]
use super::scan::Side;

/// What comparing one selected item with what the destination holds under
/// its name found.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct ComparedItem {
    pub source: String,
    pub destination: String,
    pub counts: Report,
}

/// What a comparison of a selection with a folder found.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
pub struct TransferComparison {
    /// One for each selected item, in the order they were given.
    pub items: Vec<ComparedItem>,
    pub free_bytes: Option<u64>,
    pub allocation_unit: Option<u64>,
    /// All of them together.
    pub total: Report,
    /// The folders and the files read at the source.
    pub folders: u64,
    pub files: u64,
}

/// Compares `sources` with what `destination` holds under their names,
/// through their subfolders, with the stored transfer settings.
pub(crate) fn compare_with_tuning_blocking(
    sources: Vec<String>,
    destination: String,
    operation_id: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
    emit_tuning: &dyn Fn(TuningUpdate),
) -> Result<TransferComparison, String> {
    let policy_id = operation_id.clone();
    compare_with_policy_blocking(
        sources,
        destination,
        operation_id,
        cancel,
        emit,
        emit_tuning,
        &|| super::policy_for_operation(&policy_id),
    )
}

/// A source folder to read, with the folder it is compared with.
struct Folder {
    /// The selected item it is below, or is.
    item: usize,
    source: PathBuf,
    destination: PathBuf,
    /// Whether the destination has this folder, as far as its parent's
    /// listing told. One that is not there is not asked for.
    there: bool,
    /// What the comparison's saved scan knows the folder by.
    scan: Option<usize>,
}

struct Queue {
    folders: VecDeque<Folder>,
    /// The scanners that have a folder in their hands.
    reading: usize,
    done: bool,
}

/// What the scanners of one comparison share.
struct Shared<'a> {
    queue: Mutex<Queue>,
    changed: Condvar,
    reports: Vec<Mutex<Report>>,
    allocation_unit: Option<u64>,
    /// Where each selected item is compared with.
    roots: Vec<PathBuf>,
    folders: AtomicU64,
    files: AtomicU64,
    bytes: AtomicU64,
    /// The folder read last, for the row.
    last: Mutex<String>,
    sides: &'a Sides,
    task: &'a Task,
    cancel: &'a AtomicBool,
    limiter: &'a RateLimit,
    /// The tries and the first wait a listing gets, as a file's read.
    tries: (u32, Duration),
    /// The scan the comparison saves: a folder in which every file was the
    /// same is finished, which holds under every answer, since a copy
    /// would do nothing there.
    scans: &'a Scans,
}

impl Shared<'_> {
    /// Whether the comparison has ended before its last folder: cancelled,
    /// or stopped with the service.
    fn ended(&self) -> bool {
        self.cancel.load(Ordering::Relaxed) || self.task.stopped()
    }

    /// The destination of the selected item `item`: what the folders below
    /// it are named from in its saved scan.
    fn root_of(&self, item: usize) -> &Path {
        &self.roots[item]
    }

    fn finish(&self) {
        self.queue.lock().expect("queue lock poisoned").done = true;
        self.changed.notify_all();
    }
}

/// The same under `policy`.
pub(super) fn compare_with_policy_blocking(
    sources: Vec<String>,
    destination: String,
    operation_id: String,
    cancel: Arc<AtomicBool>,
    emit: &dyn Fn(ProgressUpdate),
    emit_tuning: &dyn Fn(TuningUpdate),
    policy: &dyn Fn() -> Policy,
) -> Result<TransferComparison, String> {
    let sources: Vec<String> = sources
        .iter()
        .map(|source| collapse_separators(source))
        .collect();
    let destination = collapse_separators(&destination);
    if sources.is_empty() {
        return Err("Nothing is selected to compare".into());
    }
    let unreachable = |path: &str, error: std::io::Error| {
        format!("Path does not exist or is not accessible: {path} ({error})")
    };
    let into = PathBuf::from(&destination);
    match fs::metadata(&into) {
        Ok(found) if found.is_dir() => {}
        Ok(_) => return Err(format!("Not a folder: {destination}")),
        Err(error) => return Err(unreachable(&destination, error)),
    }
    // What is selected, with what a listing would say of each.
    let mut selected = Vec::with_capacity(sources.len());
    for source in &sources {
        let found = fs::symlink_metadata(source).map_err(|error| unreachable(source, error))?;
        selected.push((PathBuf::from(source), found));
    }

    // Registered under its ID for as long as it runs: Pause finds it there.
    let task = sumafile_transfer::task::begin(&operation_id);
    let topology = super::adaptive::detect_route(&sources, &destination, &[]);
    let reservation = topology
        .as_ref()
        .map(|r| r.reserve(&cancel, || {}))
        .transpose()?
        .flatten();
    let mut session = Session::on_route(
        &operation_id,
        "compare",
        &sources,
        &destination,
        policy,
        emit_tuning,
        topology,
        reservation,
    );
    let sides = session.scan();
    let limiter = session.limiter.clone();
    let tries = (
        session.policy().low_level_retry_limit(),
        session.policy().retry_sleep(),
    );
    let scans = Scans::begin(
        &Pass {
            operation_id: &operation_id,
            check: "size_and_mod_time",
            writes: true,
            // A comparison gives no file a name: nothing to wait for.
            holds: false,
            // It sees every file of a folder at both ends, and so also
            // where none is missing.
            presence: true,
        },
        &selected
            .iter()
            .map(|(source, found)| {
                let name = source.file_name()?;
                (found.is_dir() && !found.file_type().is_symlink())
                    .then(|| (source.clone(), into.join(name), saved_scan::COMPARED))
            })
            .collect::<Vec<_>>(),
    );
    let volume = simplefile_core::utils::volume_facts(&into);
    let shared = Shared {
        allocation_unit: volume.allocation_unit,
        scans: &scans,
        queue: Mutex::new(Queue {
            folders: VecDeque::new(),
            reading: 0,
            done: false,
        }),
        changed: Condvar::new(),
        reports: selected.iter().map(|_| Mutex::default()).collect(),
        roots: selected
            .iter()
            .map(|(source, _)| into.join(source.file_name().unwrap_or(source.as_os_str())))
            .collect(),
        folders: AtomicU64::new(0),
        files: AtomicU64::new(0),
        bytes: AtomicU64::new(0),
        last: Mutex::new(destination.clone()),
        sides: &sides,
        task: &task,
        cancel: &cancel,
        limiter: &limiter,
        tries,
    };
    let say = |status: &str| {
        let bytes = shared.bytes.load(Ordering::Relaxed);
        let files = shared.files.load(Ordering::Relaxed);
        emit(ProgressUpdate {
            operation_id: operation_id.clone(),
            operation_type: "compare".into(),
            // How much there is in all is not known before it is read.
            current: bytes,
            total: bytes,
            current_files: files,
            total_files: files,
            current_item: shared.last.lock().expect("last lock poisoned").clone(),
            status: status.into(),
            error: None,
            transferred: 0,
        });
    };
    say("running");

    // The folder the selection is compared with says which of the selected
    // items are there at all: a few are asked for by name, and more are
    // answered from one listing of the folder.
    let first = selected.first().map_or(into.as_path(), |(path, _)| path);
    let names: Vec<&std::ffi::OsStr> = selected
        .iter()
        .filter_map(|(path, _)| path.file_name())
        .collect();
    let asked = (names.len() == selected.len())
        .then(|| asked_by_name(&into, &names))
        .flatten();
    let top = match asked {
        Some(top) => top,
        None => {
            let mut again = Again::new(tries, &sides.destination, &task, &cancel, &limiter);
            list_destination(&into, first, &mut again)
                .map_err(|failure| failure.message)?
                .table
        }
    };
    for (item, (source, found)) in selected.iter().enumerate() {
        let name = source.file_name().unwrap_or(source.as_os_str());
        let there = top.any_spelling(name);
        let entry = listed(found.file_type(), found);
        if entry.kind == Kind::Folder {
            match there.map(|there| there.kind) {
                Some(Kind::File | Kind::Link) => shared.reports[item]
                    .lock()
                    .expect("report lock poisoned")
                    .add(Class::InTheWay, &source.to_string_lossy(), 0),
                there => {
                    if there.is_none() {
                        shared.reports[item]
                            .lock()
                            .expect("report lock poisoned")
                            .missing_folders += 1;
                    }
                    shared
                        .queue
                        .lock()
                        .expect("queue lock poisoned")
                        .folders
                        .push_back(Folder {
                            item,
                            source: source.clone(),
                            destination: into.join(name),
                            there: there.is_some(),
                            scan: scans.folder(item, None, ""),
                        });
                }
            }
        } else {
            shared.reports[item]
                .lock()
                .expect("report lock poisoned")
                .add_for_volume(
                    classify(&entry, there),
                    &source.to_string_lossy(),
                    entry.size,
                    shared.allocation_unit,
                );
            shared.files.fetch_add(1, Ordering::Relaxed);
            shared.bytes.fetch_add(entry.size, Ordering::Relaxed);
        }
    }
    {
        let mut queue = shared.queue.lock().expect("queue lock poisoned");
        queue.done = queue.folders.is_empty();
    }

    let mut changed = None;
    std::thread::scope(|scope| {
        for _ in 0..session.scanners_at_most() {
            scope.spawn(|| read_folders(&shared));
        }
        // This thread keeps the tuning and the row up to date while the
        // scanners read.
        let mut paused = false;
        let mut said = Instant::now();
        let mut looked = Instant::now();
        loop {
            {
                let queue = shared.queue.lock().expect("queue lock poisoned");
                if queue.done {
                    break;
                }
                let _ = shared
                    .changed
                    .wait_timeout(queue, Duration::from_millis(50))
                    .expect("queue lock poisoned");
            }
            if shared.ended() {
                shared.finish();
                break;
            }
            // The scanners wake this thread with every folder they finish;
            // it looks every fifty milliseconds, as a copy's does.
            if looked.elapsed() < Duration::from_millis(50) {
                continue;
            }
            looked = Instant::now();
            let now_paused = task.is_paused();
            if now_paused != paused {
                paused = now_paused;
                if paused {
                    session.paused();
                } else {
                    session.resumed();
                }
                say(if paused { "paused" } else { "running" });
                said = Instant::now();
            }
            if !paused {
                // Nothing is read while the task is paused, and that is no
                // reading of the drives.
                if let Err(error) = session.observe_route(&task, [LaneReport::default(); 2]) {
                    changed = Some(error.message);
                    task.stop();
                    shared.finish();
                    break;
                }
                session.observe([LaneReport::default(); 2]);
            }
            session.display_scan();
            if said.elapsed() >= Duration::from_millis(200) {
                say(if paused { "paused" } else { "running" });
                said = Instant::now();
            }
        }
    });

    if let Some(error) = changed {
        return Err(error);
    }
    if shared.ended() {
        session.display(Vec::new(), true);
        say("cancelled");
        return Err(CANCELLED_MESSAGE.into());
    }
    // What each side measured is where the copy that follows starts.
    session.save();
    scans.end(true);
    session.display(Vec::new(), true);
    let mut found = TransferComparison {
        free_bytes: volume.free_bytes,
        allocation_unit: volume.allocation_unit,
        folders: shared.folders.load(Ordering::Relaxed),
        files: shared.files.load(Ordering::Relaxed),
        ..TransferComparison::default()
    };
    for ((source, _), report) in selected.iter().zip(&shared.reports) {
        let counts = report.lock().expect("report lock poisoned").clone();
        found.total.merge(&counts);
        let name = source.file_name().unwrap_or(source.as_os_str());
        found.items.push(ComparedItem {
            source: source.to_string_lossy().into_owned(),
            destination: into.join(name).to_string_lossy().into_owned(),
            counts,
        });
    }
    say("completed");
    Ok(found)
}

/// One scanner: takes folders from the queue and reads them until none is
/// left and no other scanner can add one.
fn read_folders(shared: &Shared<'_>) {
    let _scanning = shared.sides.scanning();
    loop {
        let folder = {
            let mut queue = shared.queue.lock().expect("queue lock poisoned");
            loop {
                if queue.done {
                    return;
                }
                if let Some(folder) = queue.folders.pop_front() {
                    queue.reading += 1;
                    break folder;
                }
                if queue.reading == 0 {
                    queue.done = true;
                    shared.changed.notify_all();
                    return;
                }
                queue = shared.changed.wait(queue).expect("queue lock poisoned");
            }
        };
        let below = read_folder(&folder, shared);
        let mut queue = shared.queue.lock().expect("queue lock poisoned");
        queue.reading -= 1;
        match below {
            Some(below) => queue.folders.extend(below),
            // Cancelled, or stopped: no folder is read after this one.
            None => queue.done = true,
        }
        if queue.reading == 0 && queue.folders.is_empty() {
            queue.done = true;
        }
        shared.changed.notify_all();
    }
}

/// Reads one folder at both sides, puts its entries in their classes, and
/// returns the folders below it. `None` when the comparison ended first.
fn read_folder(folder: &Folder, shared: &Shared<'_>) -> Option<Vec<Folder>> {
    let ended = || shared.ended();
    // A paused comparison reads no further folder.
    shared.task.wait_while_paused_until(&ended);
    if ended() {
        return None;
    }
    let mut report = Report::default();
    let at_source = folder.source.to_string_lossy();
    let at_destination = folder.destination.to_string_lossy();

    // The destination's turn: one listing, when its parent's said that the
    // folder is there. A folder that is not there is not asked for.
    let mut unknown = false;
    let table = if folder.there {
        let _visit = shared.sides.destination.permits.take(&ended)?;
        #[cfg(test)]
        scan_seams::visit(Side::Destination, &folder.destination);
        let mut again = Again::new(
            shared.tries,
            &shared.sides.destination,
            shared.task,
            shared.cancel,
            shared.limiter,
        );
        match list_destination(&folder.destination, &folder.source, &mut again) {
            Ok(listing) => {
                let table = listing.table;
                shared
                    .sides
                    .destination
                    .entries
                    .fetch_add(table.len() as u64, Ordering::Relaxed);
                Some(table)
            }
            Err(failure) if failure.is_cancelled() => return None,
            // Gone since its parent was listed: everything below is missing.
            Err(_) if !folder.destination.exists() => None,
            Err(failure) => {
                // Nothing is known of what it holds: its files are put in
                // no class, and its folders are asked for themselves.
                report.unreadable(&at_destination, &failure.message);
                unknown = true;
                None
            }
        }
    } else {
        None
    };

    // The source's turn. A listing that breaks off is tried again from its
    // start and leaves out what its earlier tries counted.
    let _listing = shared.sides.source.permits.take(&ended)?;
    #[cfg(test)]
    scan_seams::visit(Side::Source, &folder.source);
    shared
        .last
        .lock()
        .expect("last lock poisoned")
        .clone_from(&at_source.clone().into_owned());
    let mut again = Again::new(
        shared.tries,
        &shared.sides.source,
        shared.task,
        shared.cancel,
        shared.limiter,
    );
    let mut below = Vec::new();
    // An entry the destination has under another spelling counts as there
    // in the comparison. On a drive that tells the two spellings apart a
    // copy would add it, so the folder is not called finished.
    let mut spelled_otherwise = false;
    // The names, as the destination spells them, that entries of the source
    // were held against.
    let mut seen: HashSet<std::ffi::OsString> = HashSet::new();
    let mut counted: HashSet<OsString> = HashSet::new();
    let listed_all = loop {
        let listing = (|| -> Result<(), Failure> {
            sumafile_transfer::ops::record(sumafile_transfer::ops::Op::List, &folder.source);
            #[cfg(test)]
            if let Some(error) = scan_seams::breaks(Side::Source, &folder.source, 0) {
                return Err(Failure::io("Read directory", &folder.source, error));
            }
            let entries = fs::read_dir(&folder.source)
                .map_err(|error| Failure::io("Read directory", &folder.source, error))?;
            for (read, entry) in entries.enumerate() {
                if ended() {
                    return Err(Failure::cancelled());
                }
                // A pause is waited out between two stretches of a large
                // folder's entries, and not only between two folders.
                if read > 0 && read % crate::progress::scan::PAUSE_POINT_EVERY == 0 {
                    again.pause_point()?;
                }
                let entry =
                    entry.map_err(|error| Failure::io("Read directory", &folder.source, error))?;
                let name = entry.file_name();
                if sumafile_transfer::paths::is_recovery_name(&name) || counted.contains(&name) {
                    continue;
                }
                let path = entry.path();
                let file_type = match entry.file_type() {
                    Ok(file_type) => file_type,
                    Err(_) => fs::symlink_metadata(&path)
                        .map_err(|error| Failure::io("Inspect source", &path, error))?
                        .file_type(),
                };
                let matched = table.as_ref().and_then(|table| table.matched(&name));
                let there = matched.map(|(_, listed)| listed);
                let matched = matched.map(|(spelled, _)| spelled.to_os_string());
                if table
                    .as_ref()
                    .is_some_and(|table| table.find(&name) == There::OtherSpelling)
                {
                    spelled_otherwise = true;
                }
                if file_type.is_dir() {
                    match there.map(|there| there.kind) {
                        Some(Kind::File | Kind::Link) => {
                            report.add(Class::InTheWay, &path.to_string_lossy(), 0);
                        }
                        there => {
                            if there.is_none() {
                                report.missing_folders += 1;
                            }
                            let destination = folder.destination.join(&name);
                            let relative = destination
                                .strip_prefix(shared.root_of(folder.item))
                                .unwrap_or(&destination)
                                .to_string_lossy()
                                .into_owned();
                            below.push(Folder {
                                item: folder.item,
                                scan: shared.scans.folder(folder.item, folder.scan, &relative),
                                destination,
                                source: path,
                                there: there.is_some() || unknown,
                            });
                        }
                    }
                } else {
                    let found = match entry.metadata() {
                        Ok(found) => found,
                        Err(_) => fs::symlink_metadata(&path)
                            .map_err(|error| Failure::io("Inspect source", &path, error))?,
                    };
                    let entry = listed(file_type, &found);
                    if !unknown {
                        report.add_for_volume(
                            classify(&entry, there),
                            &path.to_string_lossy(),
                            entry.size,
                            shared.allocation_unit,
                        );
                    }
                    shared.files.fetch_add(1, Ordering::Relaxed);
                    shared.bytes.fetch_add(entry.size, Ordering::Relaxed);
                }
                shared.sides.source.entries.fetch_add(1, Ordering::Relaxed);
                if let Some(spelled) = matched {
                    seen.insert(spelled);
                }
                counted.insert(name);
            }
            Ok(())
        })();
        match listing {
            Ok(()) => break true,
            Err(failure) => match again.wait(failure, &folder.source, &folder.destination) {
                Ok(()) => {}
                Err(failure) if failure.is_cancelled() => return None,
                Err(failure) => {
                    report.unreadable(&at_source, &failure.message);
                    break false;
                }
            },
        }
    };

    // What the destination holds besides, when both lists are whole.
    if let Some(table) = table.as_ref().filter(|_| listed_all) {
        for (name, there) in table.besides(&seen) {
            let path = folder.destination.join(name);
            report.only_there(name, &path.to_string_lossy(), there);
        }
    }
    // For a copy that comes after, when both lists were whole. Finished:
    // every file directly in the folder was the same, and no copy has
    // anything to do there. Or nothing is missing, though a file is of
    // another size or time: a copy that leaves what is there ("Copy missing
    // files") has nothing to do there either, and every other has.
    let read_whole = listed_all && table.is_some() && !spelled_otherwise;
    if read_whole && report.nothing_differs() {
        shared.scans.listed(folder.item, folder.scan);
    } else if read_whole && report.nothing_missing() {
        shared.scans.nothing_missing(folder.item, folder.scan);
    } else {
        shared.scans.spoil(folder.item, folder.scan);
    }
    shared.reports[folder.item]
        .lock()
        .expect("report lock poisoned")
        .merge(&report);
    shared.folders.fetch_add(1, Ordering::Relaxed);
    Some(below)
}

/// Up to this many selected items are asked for by name in the folder they
/// are compared with; more are answered from one listing of it.
const ASKED_BY_NAME: usize = 4;

/// What `into` holds under `names`, each asked for by its name, for a
/// selection of a few items: the folder may hold a hundred thousand entries
/// on a slow share, and a listing of it answers for names nobody asked about.
/// `None` when the listing has to answer after all:
///
/// - more names than a few;
/// - a name could not be asked about, which the listing reports as it does;
/// - a name is not there, where names are told apart by case: it may be
///   there under another spelling, which only the listing shows. On Windows
///   a name asked for is found under any spelling;
/// - a name is not there and the folder itself is not: the listing says so.
fn asked_by_name(into: &Path, names: &[&std::ffi::OsStr]) -> Option<Table> {
    if names.is_empty() || names.len() > ASKED_BY_NAME {
        return None;
    }
    let mut table = Table::new();
    let mut absent = false;
    for name in names {
        let path = into.join(name);
        sumafile_transfer::ops::record(sumafile_transfer::ops::Op::Stat, &path);
        match fs::symlink_metadata(&path) {
            Ok(metadata) => {
                table.insert(name.to_os_string(), listed(metadata.file_type(), &metadata));
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => absent = true,
            Err(_) => return None,
        }
    }
    if absent && (!cfg!(windows) || !fs::metadata(into).is_ok_and(|folder| folder.is_dir())) {
        return None;
    }
    Some(table)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::progress::listed::at;
    use crate::progress::parallel::scan_seams;
    use crate::progress::scan::Side;
    use std::collections::BTreeSet;
    use std::fs;
    use std::io::ErrorKind;
    use std::path::{Path, PathBuf};
    use std::sync::atomic::Ordering;
    use std::sync::Mutex;
    use std::time::{Duration, SystemTime};
    use sumafile_transfer::ops::{Counter, Op};

    /// `src` beside `out`: what is selected, and the folder it is compared
    /// with.
    struct Pair {
        root: PathBuf,
    }

    impl Pair {
        fn new(name: &str) -> Self {
            let root = std::env::temp_dir().join(format!(
                "sumafile_comparing_{name}_{}",
                crate::progress::generate_transfer_operation_id()
            ));
            fs::create_dir_all(root.join("src")).unwrap();
            fs::create_dir_all(root.join("out")).unwrap();
            Self { root }
        }

        /// A file of `length` bytes, changed at `modified`.
        fn file(&self, relative: &str, length: usize, modified: SystemTime) {
            let path = self.root.join(relative);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(&path, vec![7u8; length]).unwrap();
            fs::File::options()
                .write(true)
                .open(&path)
                .unwrap()
                .set_modified(modified)
                .unwrap();
        }

        fn folder(&self, relative: &str) {
            fs::create_dir_all(self.root.join(relative)).unwrap();
        }

        /// A path below the root as the comparison names it: with the
        /// platform's separator throughout, whatever `relative` is written
        /// with.
        fn path(&self, relative: &str) -> String {
            collapse_separators(&self.root.join(relative).to_string_lossy())
        }

        fn compare(&self, selected: &[&str]) -> Result<TransferComparison, String> {
            self.compare_telling(selected, Arc::new(AtomicBool::new(false)), &|_| {}, quick())
        }

        fn compare_telling(
            &self,
            selected: &[&str],
            cancel: Arc<AtomicBool>,
            emit: &(dyn Fn(ProgressUpdate) + Sync),
            policy: Policy,
        ) -> Result<TransferComparison, String> {
            compare_with_policy_blocking(
                selected
                    .iter()
                    .map(|name| self.path(&format!("src/{name}")))
                    .collect(),
                self.path("out"),
                crate::progress::generate_transfer_operation_id(),
                cancel,
                emit,
                &|_| {},
                &move || policy.clone(),
            )
        }

        /// Every path below the root, with the length of each file.
        fn everything(&self) -> BTreeSet<(PathBuf, u64)> {
            let mut found = BTreeSet::new();
            let mut pending = vec![self.root.clone()];
            while let Some(folder) = pending.pop() {
                for entry in fs::read_dir(&folder).unwrap() {
                    let entry = entry.unwrap();
                    let meta = entry.metadata().unwrap();
                    if meta.is_dir() {
                        pending.push(entry.path());
                    }
                    found.insert((entry.path(), if meta.is_dir() { 0 } else { meta.len() }));
                }
            }
            found
        }
    }

    impl Drop for Pair {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
        }
    }

    /// Tries a listing again after ten milliseconds.
    fn quick() -> Policy {
        Policy {
            retry_sleep_ms: 10,
            ..Policy::default()
        }
    }

    /// An album with one entry of every class.
    fn one_of_each(name: &str) -> Pair {
        let pair = Pair::new(name);
        for side in ["src", "out"] {
            pair.file(&format!("{side}/album/same.jpg"), 100, at(0));
        }
        pair.file("src/album/bigger.jpg", 200, at(0));
        pair.file("out/album/bigger.jpg", 100, at(0));
        pair.file("src/album/later.jpg", 100, at(60));
        pair.file("out/album/later.jpg", 100, at(0));
        pair.file("src/album/new.jpg", 30, at(0));
        // A folder the destination does not have.
        pair.file("src/album/sub/inner.jpg", 40, at(0));
        // A file where the destination has a folder, and the other way.
        pair.file("src/album/clash", 5, at(0));
        pair.folder("out/album/clash");
        pair.file("src/album/held/x.jpg", 6, at(0));
        pair.file("out/album/held", 1, at(0));
        // What only the destination has.
        pair.file("out/album/only.jpg", 70, at(0));
        pair.file("out/album/old/a.jpg", 8, at(0));
        pair.file("out/album/old/b.jpg", 8, at(0));
        // What SumaFile left there itself.
        pair.file(
            "out/album/.new.jpg.0123456789abcdef.sumafile-partial",
            9,
            at(0),
        );
        pair
    }

    #[test]
    fn recovery_names_are_omitted_from_both_sides_of_automatic_comparisons() {
        let pair = Pair::new("recovery_names");
        let prefix = ".sumafile-0123456789abcdef0123456789abcdef";
        pair.file(&format!("src/album/{prefix}.undo"), 123, at(0));
        pair.file(&format!("out/album/{prefix}.original"), 456, at(0));
        pair.file(&format!("src/album/{prefix}.undo.txt"), 78, at(0));
        pair.file("out/album/film.ready", 9, at(0));
        let found = pair.compare(&["album"]).unwrap();
        let counts = &found.items[0].counts;
        assert_eq!((counts.missing.files, counts.missing.bytes), (1, 78));
        assert_eq!((counts.only_there.files, counts.only_there.bytes), (1, 9));
    }

    #[test]
    fn every_entry_is_put_in_its_class() {
        let pair = one_of_each("classes");

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!(found.items.len(), 1);
        let item = &found.items[0];
        assert_eq!(item.source, pair.path("src/album"));
        assert_eq!(item.destination, pair.path("out/album"));
        let counts = &item.counts;
        assert_eq!((counts.same.files, counts.same.bytes), (1, 100));
        assert_eq!(
            (counts.different_size.files, counts.different_size.bytes),
            (1, 200)
        );
        assert_eq!(
            counts.different_size.examples,
            [pair.path("src/album/bigger.jpg")]
        );
        assert_eq!((counts.other_time.files, counts.other_time.bytes), (1, 100));
        // The new file, and the file in the folder that is not there.
        assert_eq!((counts.missing.files, counts.missing.bytes), (2, 70));
        let missing: BTreeSet<_> = counts.missing.examples.iter().cloned().collect();
        assert_eq!(
            missing,
            BTreeSet::from([
                pair.path("src/album/new.jpg"),
                pair.path("src/album/sub/inner.jpg")
            ])
        );
        // The file a folder has the name of, and the folder a file has
        // the name of: one each, and the folder is not looked into.
        assert_eq!(counts.in_the_way.files, 2);
        assert_eq!((counts.only_there.files, counts.only_there.bytes), (1, 70));
        assert_eq!(
            counts.only_there.examples,
            [pair.path("out/album/only.jpg")]
        );
        assert_eq!(counts.folders_only_there, 1, "counted, and not looked into");
        assert_eq!(counts.unreadable.folders, 0);
        assert_eq!(found.total, item.counts);
        // The album and its folder `sub`: `held` is in the way.
        assert_eq!(found.folders, 2);
        assert_eq!(found.files, 6);
    }

    /// A comparison only reads: no folder is made, nothing is written,
    /// renamed or deleted, and both sides are as they were.
    #[test]
    fn nothing_is_created_or_written_at_either_side() {
        let pair = one_of_each("reads_only");
        let before = pair.everything();
        let counter = Counter::under(&pair.root);

        pair.compare(&["album"]).unwrap();

        let counts = counter.counts();
        for op in [
            Op::CreateDir,
            Op::Write,
            Op::Rename,
            Op::Delete,
            Op::Set,
            Op::Flush,
        ] {
            assert_eq!(counts.get(op), 0, "{op:?}: {}", counts.describe());
        }
        assert_eq!(pair.everything(), before);
    }

    /// One listing of each folder at each side, and no look at any file.
    /// The folder the selection is compared with is not listed for one
    /// selected item: the item is asked for by its name.
    #[test]
    fn a_folder_costs_one_listing_at_each_side_and_its_files_nothing() {
        let pair = Pair::new("requests");
        for folder in ["album", "album/a", "album/b"] {
            for index in 0..20 {
                for side in ["src", "out"] {
                    pair.file(&format!("{side}/{folder}/{index}.jpg"), 10, at(0));
                }
            }
        }
        let source = Counter::under(&pair.root.join("src"));
        let there = Counter::under(&pair.root.join("out"));

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!(found.total.same.files, 60);
        let (source, there) = (source.counts(), there.counts());
        assert_eq!((source.get(Op::List), source.get(Op::Stat)), (3, 0));
        assert_eq!((there.get(Op::List), there.get(Op::Stat)), (3, 1));
    }

    /// A folder the destination does not have is not asked for: what the
    /// source holds below it is missing, and the source is still read to
    /// count it.
    #[test]
    fn a_folder_that_is_not_there_is_not_asked_for() {
        let pair = Pair::new("not_there");
        for folder in ["album", "album/a", "album/a/deep"] {
            pair.file(&format!("src/{folder}/x.jpg"), 10, at(0));
        }
        let source = Counter::under(&pair.root.join("src"));
        let there = Counter::under(&pair.root.join("out"));

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!(
            (found.total.missing.files, found.total.missing.bytes),
            (3, 30)
        );
        assert_eq!(found.folders, 3);
        assert_eq!(source.counts().get(Op::List), 3);
        let there = there.counts();
        // The one selected item is asked for by name, and is not there. On
        // Windows that is the answer; where names are told apart by case the
        // folder is listed after all, for another spelling of the name.
        let listed = if cfg!(windows) { 0 } else { 1 };
        assert_eq!((there.get(Op::List), there.get(Op::Stat)), (listed, 1));
        assert!(!pair.root.join("out").join("album").exists());
    }

    /// Selected files are compared like the files of a folder, each an item
    /// of its own.
    #[test]
    fn selected_files_are_items_of_their_own() {
        let pair = Pair::new("files");
        pair.file("src/a.jpg", 10, at(0));
        pair.file("out/a.jpg", 10, at(1));
        pair.file("src/b.jpg", 20, at(0));
        pair.file("src/album/c.jpg", 30, at(0));

        let found = pair.compare(&["a.jpg", "b.jpg", "album"]).unwrap();

        assert_eq!(found.items.len(), 3);
        assert_eq!(found.items[0].counts.same.files, 1);
        assert_eq!(found.items[1].counts.missing.bytes, 20);
        assert_eq!(found.items[2].counts.missing.bytes, 30);
        assert_eq!((found.total.missing.files, found.total.same.files), (2, 1));
        assert_eq!(found.files, 3);
    }

    /// A folder whose listing fails for good is counted, with the reason of
    /// the first. The folders beside it are compared.
    #[test]
    fn a_folder_that_cannot_be_read_is_counted_with_its_reason() {
        let pair = Pair::new("unreadable");
        for folder in ["album/a", "album/b", "album/c"] {
            for side in ["src", "out"] {
                pair.file(&format!("{side}/{folder}/x.jpg"), 10, at(0));
            }
        }
        let _source = scan_seams::listing_breaks(
            Side::Source,
            &pair.root.join("src/album/a"),
            0,
            100,
            ErrorKind::PermissionDenied,
        );
        let _there = scan_seams::listing_breaks(
            Side::Destination,
            &pair.root.join("out/album/b"),
            0,
            100,
            ErrorKind::PermissionDenied,
        );

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!(found.total.unreadable.folders, 2);
        let first = found.total.unreadable.first.as_deref().unwrap();
        assert!(first.contains("permission denied"), "{first}");
        assert_eq!(found.total.same.files, 1, "the folder c");
        // The file whose destination folder could not be read is in no
        // class: nothing is known of it.
        assert_eq!(found.total.missing.files, 0);
    }

    /// A listing that fails for a moment is tried again, at both sides, as
    /// in a copy.
    #[test]
    fn a_listing_that_fails_for_a_moment_is_tried_again() {
        let pair = Pair::new("again");
        for side in ["src", "out"] {
            pair.file(&format!("{side}/album/x.jpg"), 10, at(0));
        }
        let source = scan_seams::listing_breaks(
            Side::Source,
            &pair.root.join("src/album"),
            0,
            2,
            ErrorKind::TimedOut,
        );
        let there = scan_seams::listing_breaks(
            Side::Destination,
            &pair.root.join("out/album"),
            0,
            2,
            ErrorKind::TimedOut,
        );

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!((source.left(), there.left()), (0, 0));
        assert_eq!(found.total.unreadable.folders, 0);
        assert_eq!(found.total.same.files, 1);
    }

    #[test]
    fn cancel_ends_a_comparison() {
        let pair = Pair::new("cancelled");
        for index in 0..40 {
            pair.file(&format!("src/album/f{index}/x.jpg"), 10, at(0));
        }
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        // Cancelled when the first folder below the album is read.
        let _hook = scan_seams::on_visit(&pair.root.join("src/album"), move |_, folder| {
            if folder.file_name().is_some_and(|name| name != "album") {
                flag.store(true, Ordering::SeqCst);
            }
        });

        let result = pair.compare_telling(&["album"], cancel, &|_| {}, quick());

        assert_eq!(result.unwrap_err(), "Operation cancelled");
    }

    /// While it runs a comparison says how far it is: the files and bytes
    /// read so far, as both the done and the total (the total is not known
    /// in advance), and at the end that it is completed.
    #[test]
    fn a_comparison_reports_what_it_has_read() {
        let pair = Pair::new("reports");
        for index in 0..5 {
            pair.file(&format!("src/album/{index}.jpg"), 10, at(0));
        }
        let seen = Mutex::new(Vec::<ProgressUpdate>::new());

        pair.compare_telling(
            &["album"],
            Arc::new(AtomicBool::new(false)),
            &|update| seen.lock().unwrap().push(update),
            quick(),
        )
        .unwrap();

        let seen = seen.into_inner().unwrap();
        assert!(seen.iter().all(|update| update.operation_type == "compare"));
        assert_eq!(seen.first().unwrap().status, "running");
        let last = seen.last().unwrap();
        assert_eq!(last.status, "completed");
        assert_eq!((last.current_files, last.total_files), (5, 5));
        assert_eq!((last.current, last.total), (50, 50));
    }

    /// A paused comparison reads no further folder, says that it is paused,
    /// and goes on when it is resumed.
    #[test]
    fn a_paused_comparison_waits_and_goes_on() {
        let pair = Pair::new("paused");
        for index in 0..6 {
            pair.file(&format!("src/album/f{index}/x.jpg"), 10, at(0));
        }
        let operation = crate::progress::generate_transfer_operation_id();
        let seen = Mutex::new(Vec::<String>::new());
        let id = operation.clone();
        // Paused when the album has been listed, before its folders are.
        let _hook = scan_seams::on_visit(&pair.root.join("src/album"), move |side, folder| {
            if side == Side::Source && folder.ends_with("album") {
                assert!(sumafile_transfer::task::pause(&id));
            }
        });
        let resume = operation.clone();

        let found = std::thread::scope(|scope| {
            scope.spawn(|| {
                // Resumed once the comparison has said that it is paused.
                let started = std::time::Instant::now();
                while !seen.lock().unwrap().iter().any(|status| status == "paused") {
                    assert!(started.elapsed() < Duration::from_secs(20), "never paused");
                    std::thread::sleep(Duration::from_millis(10));
                }
                assert!(sumafile_transfer::task::resume(&resume));
            });
            compare_with_policy_blocking(
                vec![pair.path("src/album")],
                pair.path("out"),
                operation.clone(),
                Arc::new(AtomicBool::new(false)),
                &|update| seen.lock().unwrap().push(update.status),
                &|_| {},
                &quick,
            )
        })
        .unwrap();

        // Every folder was read after all, and the row was told both.
        assert_eq!(found.total.missing.files, 6);
        let seen = seen.into_inner().unwrap();
        assert!(seen.iter().any(|status| status == "paused"));
        assert_eq!(seen.last().unwrap(), "completed");
    }

    /// A comparison saves a scan for the copy that comes after it: a folder
    /// in which every file was the same is finished, and such a mark holds
    /// under every answer, since a copy would do nothing there.
    #[test]
    fn a_comparison_saves_a_scan_for_the_copy_that_follows() {
        use sumafile_transfer::saved_scan::{SavedScan, State};
        let pair = Pair::new("saves_scan");
        crate::progress::scans::keep_under(&pair.root.join("out"), &pair.root.join("scans"));
        for side in ["src", "out"] {
            pair.file(&format!("{side}/album/top.jpg"), 10, at(0));
            pair.file(&format!("{side}/album/same/a.jpg"), 10, at(0));
            pair.file(&format!("{side}/album/same/deep/b.jpg"), 10, at(0));
            pair.file(&format!("{side}/album/part/c.jpg"), 10, at(0));
        }
        pair.file("src/album/part/new.jpg", 10, at(0));
        pair.file("src/album/gone/d.jpg", 10, at(0));

        pair.compare(&["album"]).unwrap();

        let path = saved_scan::path_in(
            &pair.root.join("scans"),
            &pair.path("src/album"),
            &pair.path("out/album"),
        );
        let scan = SavedScan::read(
            &path,
            &pair.path("src/album"),
            &pair.path("out/album"),
            SystemTime::now(),
        )
        .expect("a saved scan");
        assert_eq!(scan.header.answer, saved_scan::COMPARED);
        assert_eq!(scan.state(""), State::Finished, "its own file is the same");
        assert_eq!(scan.state("same"), State::Whole);
        assert_eq!(
            scan.state("part"),
            State::Unknown,
            "a file is missing there"
        );
        assert_eq!(
            scan.state("gone"),
            State::Unknown,
            "the folder is not there"
        );
        for answer in ["skip", "replace_different", "error"] {
            assert!(scan.usable_by(answer, "size_and_mod_time"), "{answer}");
        }
    }

    /// A comparison also saves where nothing is missing. A folder whose
    /// files are all at the destination, though of another size or time,
    /// needs no visit from a copy that leaves what is there: "Copy missing
    /// files" would copy nothing into it. Every other copy has to look, and
    /// to it the folder is as unknown as before.
    #[test]
    fn a_comparison_saves_where_nothing_is_missing() {
        use sumafile_transfer::saved_scan::{SavedScan, State};
        let pair = Pair::new("saves_present");
        crate::progress::scans::keep_under(&pair.root.join("out"), &pair.root.join("scans"));
        for side in ["src", "out"] {
            pair.file(&format!("{side}/album/top.jpg"), 10, at(0));
            pair.file(&format!("{side}/album/same/d.jpg"), 10, at(0));
            pair.file(&format!("{side}/album/part/c.jpg"), 10, at(0));
        }
        // Another time here, and another size in the folder below.
        pair.file("src/album/times/a.jpg", 10, at(0));
        pair.file("out/album/times/a.jpg", 10, at(600));
        pair.file("src/album/times/deep/b.jpg", 10, at(0));
        pair.file("out/album/times/deep/b.jpg", 20, at(0));
        // A file is missing.
        pair.file("src/album/part/new.jpg", 10, at(0));
        // A folder is in the way of a file.
        pair.file("src/album/clash/e.jpg", 10, at(0));
        pair.folder("out/album/clash/e.jpg");

        let found = pair.compare(&["album"]).unwrap();

        let total = &found.total;
        assert_eq!(
            (
                total.other_time.files,
                total.different_size.files,
                total.missing.files,
                total.in_the_way.files
            ),
            (1, 1, 1, 1)
        );
        let read = || {
            let path = saved_scan::path_in(
                &pair.root.join("scans"),
                &pair.path("src/album"),
                &pair.path("out/album"),
            );
            SavedScan::read(
                &path,
                &pair.path("src/album"),
                &pair.path("out/album"),
                SystemTime::now(),
            )
            .expect("a saved scan")
        };
        let deep = Path::new("times").join("deep");
        let deep = deep.to_string_lossy();

        // What holds under every answer is as it was.
        let scan = read();
        assert_eq!(scan.state(""), State::Finished, "its own file is the same");
        assert_eq!(scan.state("same"), State::Whole);
        for folder in ["times", &deep, "part", "clash"] {
            assert_eq!(scan.state(folder), State::Unknown, "{folder}");
        }

        // A copy that leaves what is there has nothing to do where nothing
        // is missing.
        let skip = read().under("skip");
        assert_eq!(skip.state("times"), State::Whole);
        assert_eq!(skip.state(&deep), State::Whole);
        assert_eq!(skip.state("same"), State::Whole);
        assert_eq!(
            skip.state(""),
            State::Finished,
            "a file is missing below it"
        );
        assert_eq!(skip.state("part"), State::Unknown, "a file is missing");
        assert_eq!(
            skip.state("clash"),
            State::Unknown,
            "a folder is in the way"
        );

        for answer in ["error", "replace_different"] {
            let other = read().under(answer);
            assert_eq!(other.state("times"), State::Unknown, "{answer}");
            assert_eq!(other.state(&deep), State::Unknown, "{answer}");
        }
    }

    /// A few selected items are asked for by name in the folder they are
    /// compared with. That folder used to be listed whole to answer for one
    /// name, and it may hold a hundred thousand entries on a slow share.
    #[test]
    fn a_few_selected_items_are_asked_for_by_name_and_the_folder_is_not_listed() {
        let pair = Pair::new("probed");
        pair.file("src/a.jpg", 10, at(0));
        pair.file("out/a.jpg", 10, at(0));
        pair.file("src/b.jpg", 10, at(0));
        pair.file("out/b.jpg", 20, at(0));
        for index in 0..50 {
            pair.file(&format!("out/other-{index}.jpg"), 10, at(0));
        }
        let there = Counter::under(&pair.root.join("out"));

        let found = pair.compare(&["a.jpg", "b.jpg"]).unwrap();

        assert_eq!(found.total.same.files, 1);
        assert_eq!(found.total.different_size.files, 1);
        let there = there.counts();
        assert_eq!((there.get(Op::List), there.get(Op::Stat)), (0, 2));
    }

    /// More items than a few are answered from one listing, as before.
    #[test]
    fn many_selected_items_are_answered_from_one_listing() {
        let pair = Pair::new("listed_top");
        let names: Vec<String> = (0..12).map(|index| format!("{index}.jpg")).collect();
        for name in &names {
            pair.file(&format!("src/{name}"), 10, at(0));
            pair.file(&format!("out/{name}"), 10, at(0));
        }
        let there = Counter::under(&pair.root.join("out"));
        let selected: Vec<&str> = names.iter().map(String::as_str).collect();

        let found = pair.compare(&selected).unwrap();

        assert_eq!(found.total.same.files, 12);
        let there = there.counts();
        assert_eq!((there.get(Op::List), there.get(Op::Stat)), (1, 0));
    }

    /// A folder the destination does not have is something a copy would
    /// make, also when it holds no file. Only files were counted, so a
    /// source whose one difference was an empty folder compared as "a copy
    /// would have nothing to do".
    #[test]
    fn a_folder_the_destination_does_not_have_is_counted_as_missing() {
        let pair = Pair::new("missing_folders");
        for side in ["src", "out"] {
            pair.file(&format!("{side}/album/top.jpg"), 10, at(0));
            pair.folder(&format!("{side}/album/both"));
        }
        pair.folder("src/album/empty");
        pair.folder("src/album/empty/deeper");
        pair.file("src/album/new/a.jpg", 10, at(0));
        // A selected folder that is not there at all.
        pair.folder("src/whole");

        let found = pair.compare(&["album", "whole"]).unwrap();

        assert_eq!(found.total.missing.files, 1);
        assert_eq!(
            found.total.missing_folders, 4,
            "empty, deeper, new and whole"
        );
        assert_eq!(found.total.folders_only_there, 0);
    }

    /// A file the destination has under another spelling counts as there
    /// in the comparison: that is what a copy to a drive that folds names
    /// would meet. Its folder is not saved as finished, though: on a drive
    /// that tells the spellings apart a copy would add the file.
    #[test]
    fn a_folder_with_a_name_in_another_spelling_is_not_saved_as_finished() {
        use sumafile_transfer::saved_scan::{SavedScan, State};
        let pair = Pair::new("spelling");
        crate::progress::scans::keep_under(&pair.root.join("out"), &pair.root.join("scans"));
        pair.file("src/album/photo.jpg", 10, at(0));
        pair.file("out/album/PHOTO.JPG", 10, at(0));

        let found = pair.compare(&["album"]).unwrap();

        assert_eq!(found.total.same.files, 1);
        let path = saved_scan::path_in(
            &pair.root.join("scans"),
            &pair.path("src/album"),
            &pair.path("out/album"),
        );
        let scan = SavedScan::read(
            &path,
            &pair.path("src/album"),
            &pair.path("out/album"),
            SystemTime::now(),
        )
        .expect("a saved scan");
        assert_eq!(scan.state(""), State::Unknown);
        // Nor as a folder with nothing missing: there the file would be added too.
        assert_eq!(scan.under("skip").state(""), State::Unknown);
    }

    /// What is selected has to be there, and so has the folder it is
    /// compared with.
    #[test]
    fn what_is_compared_has_to_be_there() {
        let pair = Pair::new("has_to_be");
        pair.file("src/a.jpg", 1, at(0));
        assert!(pair.compare(&[]).is_err(), "nothing selected");
        assert!(pair.compare(&["gone.jpg"]).is_err());
        let nowhere = compare_with_policy_blocking(
            vec![pair.path("src/a.jpg")],
            pair.path("no-such-folder"),
            crate::progress::generate_transfer_operation_id(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|_| {},
            &quick,
        );
        assert!(nowhere.is_err());
        let _ = Path::new("");
    }
}
