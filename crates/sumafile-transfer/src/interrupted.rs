//! Recovery at start: the folders of a transfer that did not end.
//!
//! A running transfer keeps a list of the folders it writes into
//! ([`crate::open_list`]) and deletes it when it ends. A list that is still
//! there, and that nobody holds, belongs to a transfer that was cut short: by
//! a crash, a kill, a power loss. [`recover_interrupted`] runs recovery in
//! each of its folders, as the next transfer into that folder would have, and
//! says what it did.

use crate::journal::{KeptFile, FOLDER_RECORD_PREFIX, PARTIAL_SUFFIX, RECORD_SUFFIX};
use crate::open_list::{media, TaskKind, LIST_EXTENSION, LIST_VERSION};
use crate::ops::{crash_point, Op};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::fs::{self, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// A list whose folders stay out of reach is given up after this long.
const KEEP_A_LIST_FOR: Duration = Duration::from_secs(30 * 24 * 60 * 60);
/// No list is this large; a file that is, is not read.
const LIST_LIMIT: u64 = 64 * 1024 * 1024;
/// An empty record of a file's own that is younger than this may be one a
/// running transfer is creating this moment, between making it and taking
/// hold of it.
const A_RECORD_BEING_MADE: Duration = Duration::from_secs(10);

/// What recovery did, by the paths it acted on.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Report {
    /// A reviewed operation needs its original preconditions checked again.
    pub review_required: usize,
    /// The origin could not be named safely in the bounded service record.
    pub queue_review: usize,
    /// Moved files whose rename was lost, now under their final names.
    pub finished_moves: Vec<PathBuf>,
    /// Partial files, and files a finished Replace had moved aside, that
    /// were deleted.
    pub removed: Vec<PathBuf>,
    /// Files an interrupted Replace had moved aside, put back under their
    /// names.
    pub restored: Vec<PathBuf>,
    /// Files recovery could not safely act on and left where they are: they
    /// may be the only copy.
    pub kept: Vec<PathBuf>,
    /// Names a Replace had freed by sending their file to the Recycle Bin
    /// when it was stopped, before the new file had the name: nothing is
    /// under the name now, and the file that had it is in the bin.
    pub recycled: Vec<PathBuf>,
    /// The destinations of interrupted transfers with folders that cannot be
    /// reached now. Each transfer is named once: at later starts recovery
    /// looks again and says nothing until it can do something.
    pub unreachable: Vec<PathBuf>,
    /// Folders of interrupted transfers that are there and whose clean-up
    /// failed; `service.log` says why. Named once for each transfer, as
    /// `unreachable` is.
    pub failed: Vec<PathBuf>,
    /// The transfers that were cut short, were cleaned up now, and can be
    /// continued.
    pub resumable: Vec<Resumable>,
}

/// A transfer that was cut short (a crash, a kill, a power loss) and can be
/// continued: what is left of what was selected, and where it goes.
///
/// It is offered once as cut short, at the start at which its folders were
/// cleaned up. Its list is removed then, unless large files of it were kept
/// to be continued ([`crate::resume`]): the list stays for as long as one of
/// them is there, and the transfer is offered that long, for those files.
/// So is a transfer that ran to its end and kept files.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Resumable {
    pub kind: TaskKind,
    /// The folder the transfer went into.
    pub destination: PathBuf,
    /// Each selected item whose source is still there, with the path it
    /// goes to. A move's sources that are gone have arrived. Empty for a
    /// transfer that is offered for its kept files only.
    pub items: Vec<(PathBuf, PathBuf)>,
    /// The files of the transfer that were kept to be continued.
    pub kept: Vec<KeptFile>,
    /// The transfer was not cut short, or was offered as cut short at an
    /// earlier start: what is left of it are its kept files.
    pub ended: bool,
}

impl Report {
    /// Whether recovery found nothing to do.
    pub fn is_empty(&self) -> bool {
        *self == Self::default()
    }
}

/// A list as it reads back; see [`crate::open_list`] for what writes it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct ParsedList {
    pub volumes: Option<media::Bindings>,
    pub review_required: bool,
    pub task: String,
    pub kind: TaskKind,
    /// Whether the list said "copy" or "move": `kind` is a move for any
    /// other word.
    pub kind_known: bool,
    pub destination: PathBuf,
    pub sources: Vec<String>,
    pub pairs: Vec<(String, String)>,
    /// Seconds since 1970.
    pub started: u64,
    /// In the order they were entered, each once.
    pub folders: Vec<PathBuf>,
    /// What recovery at an earlier start already said about the list.
    pub told: Told,
}

/// What recovery said about a list that it could not finish: each thing is
/// said once, and a line in the list keeps that it was.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Told {
    pub unreachable: bool,
    pub failed: bool,
    /// The task itself said that it ran to its end, and no later pass of it
    /// began after that: it was not cut short.
    pub ended: bool,
}

const TOLD_UNREACHABLE: &str = "unreachable";
const TOLD_FAILED: &str = "failed";

#[derive(Deserialize)]
struct FirstLine {
    #[serde(default)]
    version: u32,
    volumes: Option<media::Bindings>,
    #[serde(default)]
    compact: Option<crate::open_list::CompactNames>,
    #[serde(default)]
    review_required: bool,
    task: String,
    kind: String,
    destination: String,
    #[serde(default)]
    sources: Vec<String>,
    #[serde(default)]
    pairs: Vec<(String, String)>,
    #[serde(default)]
    started: u64,
}

/// The first line of a list as far as its version: what a later version
/// writes after it may read differently.
#[derive(Deserialize)]
struct Version {
    #[serde(default)]
    version: u32,
}

#[derive(Deserialize)]
struct FolderLine {
    folder: String,
}

/// A line recovery adds to a list it could not finish.
#[derive(Deserialize, Serialize)]
struct ToldLine {
    told: String,
}

/// Reads a list. `None` when its first line is not a list's. A line that
/// cannot be read, as the last one after a power loss, is passed over.
pub(crate) fn parse(text: &str) -> Option<ParsedList> {
    let mut lines = text.lines();
    let mut first: FirstLine = serde_json::from_str(lines.next()?).ok()?;
    if let Some(compact) = first.compact {
        compact.expand(&mut first.sources, &mut first.pairs)?;
    }
    // A set beside the list, for the order: a list can name tens of
    // thousands of folders, and looking each up in the list itself took
    // minutes.
    let mut folders: Vec<PathBuf> = Vec::new();
    let mut seen: HashSet<PathBuf> = HashSet::new();
    let mut told = Told::default();
    for line in lines {
        let Ok(line) = serde_json::from_str::<FolderLine>(line) else {
            match serde_json::from_str::<ToldLine>(line) {
                Ok(ToldLine { told: what }) if what == TOLD_UNREACHABLE => told.unreachable = true,
                Ok(ToldLine { told: what }) if what == TOLD_FAILED => told.failed = true,
                // The last of the two words counts.
                Ok(ToldLine { told: what }) if what == crate::open_list::TOLD_ENDED => {
                    told.ended = true;
                }
                Ok(ToldLine { told: what }) if what == crate::open_list::TOLD_BEGUN => {
                    told.ended = false;
                }
                _ => {}
            }
            continue;
        };
        let folder = PathBuf::from(line.folder);
        if seen.insert(folder.clone()) {
            folders.push(folder);
        }
    }
    Some(ParsedList {
        volumes: if first.version >= 3 {
            Some(first.volumes.unwrap_or_default())
        } else {
            first.volumes
        },
        review_required: first.review_required,
        task: first.task,
        // A kind this version does not know is recovered as a move, the
        // more careful: a file that may be the only copy is kept.
        kind: TaskKind::from_name(&first.kind).unwrap_or(TaskKind::Move),
        kind_known: TaskKind::from_name(&first.kind).is_some(),
        destination: PathBuf::from(first.destination),
        sources: first.sources,
        pairs: first.pairs,
        started: first.started,
        folders,
        told,
    })
}

/// Whether the first line of a list says it is of a later version than this
/// SumaFile writes.
fn of_a_later_version(text: &str) -> bool {
    text.lines()
        .next()
        .and_then(|first| serde_json::from_str::<Version>(first).ok())
        .is_some_and(|first| first.version > LIST_VERSION)
}

/// Reusing a task ID must not append to a different medium's list or let
/// the new pass delete that list on completion.
pub(crate) fn can_continue(file: &mut fs::File) -> bool {
    read_list(file, LIST_LIMIT).is_some_and(|text| {
        !of_a_later_version(&text) && parse(&text).is_some_and(|list| media::matches(&list))
    })
}

/// The text of a list, as far as `limit` bytes and the last whole line
/// within them. Bytes that are not text, as a line torn by a power loss can
/// hold, spoil that line only.
fn read_list(file: &mut fs::File, limit: u64) -> Option<String> {
    let mut bytes = Vec::new();
    file.take(limit.saturating_add(1))
        .read_to_end(&mut bytes)
        .ok()?;
    if bytes.len() as u64 > limit {
        bytes.truncate(limit as usize);
        let whole = bytes
            .iter()
            .rposition(|byte| *byte == b'\n')
            .map_or(0, |at| at + 1);
        bytes.truncate(whole);
    }
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

/// Whether a folder can be looked into now.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Reach {
    There,
    /// It was deleted or renamed: nothing of the transfer is left in it.
    Gone,
    /// Its drive is not plugged in, its share is offline, or it refuses to
    /// be read: it may hold what the transfer left.
    Unreachable,
}

/// One look, and no second try: recovery at start waits for nothing.
pub(crate) fn reach(folder: &Path) -> Reach {
    match fs::symlink_metadata(folder) {
        Ok(_) => Reach::There,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            // A missing drive answers "not found" as a deleted folder does.
            // The folder is gone only when its drive or share is there.
            let root = folder
                .ancestors()
                .last()
                .filter(|root| !root.as_os_str().is_empty());
            match root.map(fs::symlink_metadata) {
                Some(Ok(_)) => Reach::Gone,
                _ => Reach::Unreachable,
            }
        }
        Err(_) => Reach::Unreachable,
    }
}

/// Recovers the folders of every transfer that did not end, by the lists in
/// `directory`, and says what was done.
///
/// A list that is held belongs to a transfer that is running, here or in
/// another SumaFile: it and its folders are left alone. A list is deleted
/// once each of its folders was recovered or is gone. One with a folder that
/// cannot be reached stays for the next start, for thirty days at most.
pub fn recover_interrupted(directory: &Path) -> Report {
    recover_with(directory, SystemTime::now(), &reach)
}

pub(crate) fn recover_with(
    directory: &Path,
    now: SystemTime,
    reach: &dyn Fn(&Path) -> Reach,
) -> Report {
    let mut report = Report::default();
    let Ok(entries) = fs::read_dir(directory) else {
        return report;
    };
    let at = now;
    let now = now
        .duration_since(UNIX_EPOCH)
        .map_or(0, |since| since.as_secs());
    let mut lists: Vec<PathBuf> = entries
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| {
            path.extension().and_then(|extension| extension.to_str()) == Some(LIST_EXTENSION)
        })
        .collect();
    // The latest first, by the time in a pass's ID: a kept file that two
    // lists could offer (the pass that made it, and the retry that took it
    // over and stopped again) is offered by the last that worked on it.
    lists.sort_unstable_by(|a, b| b.cmp(a));
    // The kept files a list has offered, each by its partial file's path.
    let mut offered: HashSet<PathBuf> = HashSet::new();
    for path in lists {
        // Held for as long as its folders are looked into, so that a later
        // pass of the same task, or another recovery, waits or passes it by.
        let Ok(mut file) = OpenOptions::new().read(true).write(true).open(&path) else {
            continue;
        };
        if file.try_lock().is_err() {
            continue;
        }
        let Some(text) = read_list(&mut file, LIST_LIMIT) else {
            continue;
        };
        if of_a_later_version(&text) {
            log::warn!(
                "The list of an interrupted transfer is of a later version of SumaFile and was left for it [{}]",
                path.display()
            );
            continue;
        }
        let list = parse(&text);
        let remove = |file: fs::File| {
            // Closed first: Windows deletes no file that is open like this.
            drop(file);
            crash_point(Op::Delete, &path);
            if let Err(error) = fs::remove_file(&path) {
                log::warn!(
                    "The list of an interrupted transfer could not be removed [{}]: {error}",
                    path.display()
                );
            }
        };
        let Some(list) = list else {
            // Not a list, or one whose first line never reached the disk:
            // it names nothing.
            log::warn!(
                "A list of an interrupted transfer that cannot be read was removed [{}]",
                path.display()
            );
            remove(file);
            continue;
        };
        if now.saturating_sub(list.started) > KEEP_A_LIST_FOR.as_secs() {
            log::warn!(
                "The list of a transfer interrupted more than thirty days ago was given up [{}]",
                path.display()
            );
            remove(file);
            continue;
        }
        // A different volume can have all the same names. Check before
        // probing a folder, cleaning a journal or offering a source again.
        if !media::matches(&list) {
            if !list.told.unreachable {
                report.unreachable.push(list.destination);
                keep_told(&mut file, &path, &[TOLD_UNREACHABLE]);
            }
            continue;
        }
        let mut waiting = 0;
        // The destination first, whether or not a line names it: the first
        // line is on disk before anything is created, where the lines for
        // the folders can be lost with the last second before a power loss.
        let folders = std::iter::once(&list.destination).chain(
            list.folders
                .iter()
                .filter(|folder| **folder != list.destination),
        );
        // What lies below a folder that cannot be reached is not asked
        // about: an offline share answers each question after a time-out,
        // and a list can name thousands of folders on it.
        let mut out_of_reach: Vec<&Path> = Vec::new();
        let mut failed: Vec<PathBuf> = Vec::new();
        let mut kept: Vec<KeptFile> = Vec::new();
        let before = report.review_required;
        for folder in folders {
            if out_of_reach.iter().any(|above| folder.starts_with(above)) {
                waiting += 1;
                continue;
            }
            match reach(folder) {
                Reach::Gone => {}
                Reach::Unreachable => {
                    waiting += 1;
                    out_of_reach.push(folder);
                }
                Reach::There => {
                    if let Err(error) = crate::journal::recover_directory_noting(
                        folder,
                        &mut report,
                        at,
                        &mut kept,
                        !list.told.ended,
                    ) {
                        log::warn!(
                            "Recovery of an interrupted transfer's folder failed [{}]: {error}",
                            folder.display()
                        );
                        waiting += 1;
                        failed.push(folder.clone());
                    } else if let Err(error) = unnamed(folder, &list, now, &mut report) {
                        // An unreadable record may be protecting a partial.
                        // Keep the local list so a healthy connection can try later.
                        log::warn!(
                            "Could not check transfer records [{}]: {error}",
                            folder.display()
                        );
                        waiting += 1;
                        failed.push(folder.clone());
                    }
                }
            }
        }
        if waiting == 0 {
            if list.review_required {
                // Cleanup still runs, but offering a standalone copy would
                // bypass the identity checks and could publish a staging name.
                if !list.told.ended || !kept.is_empty() {
                    report.review_required += 1;
                }
                remove(file);
                continue;
            }
            if list.kind_known
                && !list.told.ended
                && list.sources.is_empty()
                && list.pairs.is_empty()
            {
                report.queue_review += 1;
            }
            // Cleaned up, so that what is continued starts on tidy folders.
            kept.retain(|file| is_of(&list, file) && offered.insert(file.staged.clone()));
            let stays = !kept.is_empty() && list.kind_known;
            // A local receipt cannot establish what a mount has published
            // or what volume is behind the path after a restart. Report the
            // evidence once. Never replay the selection over an uncertain
            // copy or move. Independent checkpoints remain eligible.
            let pending_cloud = if list.kind == TaskKind::Copy && !list.told.ended {
                crate::open_list::cloud::pending(&path)
            } else {
                None
            };
            if let Some(directory) = &pending_cloud {
                report.kept.push(directory.clone());
                report.review_required += 1;
            }
            if pending_cloud.is_some()
                || (list.kind == TaskKind::Move && report.review_required > before)
            {
                if stays {
                    report.resumable.push(Resumable {
                        kind: list.kind,
                        destination: list.destination.clone(),
                        items: Vec::new(),
                        kept,
                        ended: true,
                    });
                }
            } else {
                report.resumable.extend(resumable(&list, kept));
            }
            if !stays {
                remove(file);
            } else if !list.told.ended {
                // Offered as cut short this once. From the next start on the
                // list stands for its kept files alone.
                keep_told(&mut file, &path, &[crate::open_list::TOLD_ENDED]);
            }
            continue;
        }
        let mut tell = Vec::new();
        if !out_of_reach.is_empty() && !list.told.unreachable {
            report.unreachable.push(list.destination.clone());
            tell.push(TOLD_UNREACHABLE);
        }
        if !failed.is_empty() && !list.told.failed {
            report.failed.extend(failed);
            tell.push(TOLD_FAILED);
        }
        if !tell.is_empty() {
            keep_told(&mut file, &path, &tell);
        }
    }
    report
}

/// Whether a kept file in one of the list's folders is the list's task's:
/// its pass made the file, or the file is one of those it was asked to
/// transfer. Another transfer into the same folder has its own list.
fn is_of(list: &ParsedList, file: &KeptFile) -> bool {
    file.pass == list.task
        || source_of(list, &file.destination)
            .is_some_and(|source| source == Path::new(&file.source))
}

/// What is left to do of the transfer a list is of: what was selected, when
/// the transfer was cut short and the list says it, and the files that were
/// kept to be continued.
fn resumable(list: &ParsedList, kept: Vec<KeptFile>) -> Option<Resumable> {
    if !list.kind_known {
        return None;
    }
    let items = if list.told.ended {
        Vec::new()
    } else {
        selected_items(list)
    };
    (!items.is_empty() || !kept.is_empty()).then(|| Resumable {
        kind: list.kind,
        destination: list.destination.clone(),
        items,
        kept,
        ended: list.told.ended,
    })
}

/// Each item the list's task was asked to transfer whose source is still
/// there, with the path it goes to.
fn selected_items(list: &ParsedList) -> Vec<(PathBuf, PathBuf)> {
    let selected = list.sources.iter().filter_map(|source| {
        let source = PathBuf::from(source);
        let goes_to = list.destination.join(source.file_name()?);
        Some((source, goes_to))
    });
    let paired = list
        .pairs
        .iter()
        .map(|(source, destination)| (PathBuf::from(source), PathBuf::from(destination)));
    selected
        .chain(paired)
        .filter(|(source, _)| crate::path_conflict::path_exists_no_follow(source))
        .collect()
}

/// Adds to a list what recovery said about it, so that it is not said again
/// at the next start. A line that does not reach the disk is said again,
/// which does no harm.
fn keep_told(file: &mut fs::File, path: &Path, told: &[&str]) {
    let mut lines = Vec::new();
    let end = file.seek(SeekFrom::End(0)).unwrap_or(0);
    if end > 0 {
        // A line the power loss cut short would swallow the first of these.
        let mut last = [0u8; 1];
        let ended = file.seek(SeekFrom::Start(end - 1)).is_ok()
            && file.read_exact(&mut last).is_ok()
            && last[0] == b'\n';
        if !ended {
            lines.push(b'\n');
        }
    }
    for what in told {
        if serde_json::to_writer(
            &mut lines,
            &ToldLine {
                told: (*what).to_string(),
            },
        )
        .is_err()
        {
            return;
        }
        lines.push(b'\n');
    }
    crash_point(Op::Write, path);
    if let Err(error) = file
        .seek(SeekFrom::End(0))
        .and_then(|_| file.write_all(&lines))
    {
        log::warn!(
            "What recovery said about a list could not be added to it [{}]: {error}",
            path.display()
        );
    }
}

/// Run startup recovery with one consistent timestamp for list expiry.
pub fn recover_interrupted_as_of(directory: &Path, now: SystemTime) -> Report {
    recover_with(directory, now, &reach)
}

/// The final name of the file that the partial file `partial_name` in
/// `folder` is for, when `task` made it.
///
/// A partial file is `.<name>.<16 hex>.sumafile-partial`, and the digits are
/// a hash of the final path and the task. Making the name again from the
/// folder as it is spelled here, and getting the same, proves the task made
/// the file. A name that was cut to fit (it ends with `~`) cannot be made
/// again, and under another spelling of the folder the name comes out
/// otherwise: both are `None`, and the file is nobody's to delete.
pub(crate) fn final_name_of(folder: &Path, partial_name: &str, task: &str) -> Option<String> {
    let inner = partial_name
        .strip_prefix('.')?
        .strip_suffix(PARTIAL_SUFFIX)?;
    let (name, hash) = inner.rsplit_once('.')?;
    if name.is_empty()
        || name.ends_with('~')
        || hash.len() != 16
        || !hash.bytes().all(|byte| byte.is_ascii_hexdigit())
    {
        return None;
    }
    let made = crate::staging::staging_path_for(&folder.join(name), task).ok()?;
    (made.file_name()?.to_str()? == partial_name).then(|| name.to_string())
}

/// The source of the file that goes to `final_path`, by what the task was
/// asked to transfer. A list of exact items names it. A selection gives it
/// when the first folder or file below the destination is one of the
/// selected items by name: the rest of the path lies below that item.
pub(crate) fn source_of(list: &ParsedList, final_path: &Path) -> Option<PathBuf> {
    if let Some((source, _)) = list
        .pairs
        .iter()
        .find(|(_, destination)| Path::new(destination) == final_path)
    {
        return Some(PathBuf::from(source));
    }
    let below = final_path.strip_prefix(&list.destination).ok()?;
    let mut parts = below.components();
    let first = parts.next()?;
    let source = list
        .sources
        .iter()
        .map(Path::new)
        .find(|source| source.file_name() == Some(first.as_os_str()))?;
    // A selected file is its own source. Joined with nothing, its path
    // would end in a separator, and no file opens under such a path.
    let below = parts.as_path();
    Some(if below.as_os_str().is_empty() {
        source.to_path_buf()
    } else {
        source.join(below)
    })
}

/// Whether `source` is a file that begins with exactly what `partial` holds.
/// Then nothing would be lost with the partial file.
fn holds(source: &Path, partial: &Path) -> bool {
    let files = (fs::File::open(source), fs::File::open(partial));
    let (Ok(mut source), Ok(mut partial)) = files else {
        return false;
    };
    let lengths = (source.metadata(), partial.metadata());
    let (Ok(whole), Ok(part)) = lengths else {
        return false;
    };
    if !whole.is_file() || whole.len() < part.len() {
        return false;
    }
    let mut left = part.len();
    let (mut ours, mut theirs) = (vec![0u8; 64 * 1024], vec![0u8; 64 * 1024]);
    while left > 0 {
        let step = left.min(ours.len() as u64) as usize;
        if partial.read_exact(&mut ours[..step]).is_err()
            || source.read_exact(&mut theirs[..step]).is_err()
            || ours[..step] != theirs[..step]
        {
            return false;
        }
        left -= step as u64;
    }
    true
}

/// What a dead task left in `folder` that no record names, after recovery
/// has dealt with what the records name.
///
/// A file is created a step before its line is written, because the line
/// carries the file's identity. A stop between the two, or a power loss that
/// takes the line, leaves a file nothing names, and beside it often a record
/// with no line.
fn unnamed(folder: &Path, list: &ParsedList, now: u64, report: &mut Report) -> Result<(), String> {
    // Only SumaFile's own names: a folder can hold a hundred thousand other
    // files.
    let entries = crate::journal::transfer_files(folder).map_err(|e| e.to_string())?;
    let entries: Vec<(String, PathBuf)> = entries
        .into_iter()
        .filter_map(|path| Some((path.file_name()?.to_str()?.to_string(), path)))
        .collect();
    let remove = |path: &Path| -> bool {
        match crate::staging::cleanup_owned_file(path) {
            Ok(()) => true,
            Err(error) => {
                log::warn!("{error}");
                false
            }
        }
    };

    // What the records still here name stays theirs: recovery left it, for
    // a reason it logged.
    let mut named = String::new();
    for (name, path) in &entries {
        if name.ends_with(RECORD_SUFFIX) {
            const RECORD_LIMIT: u64 = 4 * 1024 * 1024;
            let file = fs::File::open(path).map_err(|e| e.to_string())?;
            let read = file
                .take(RECORD_LIMIT + 1)
                .read_to_string(&mut named)
                .map_err(|e| e.to_string())?;
            if read as u64 > RECORD_LIMIT {
                return Err("Transfer record exceeds the recovery read limit".into());
            }
        }
    }
    let is_named = |name: &str| {
        serde_json::to_string(name).is_ok_and(|quoted| named.contains(quoted.trim_matches('"')))
    };

    for (name, path) in &entries {
        if !name.ends_with(PARTIAL_SUFFIX) || is_named(name) {
            continue;
        }
        let Ok(meta) = fs::symlink_metadata(path) else {
            continue;
        };
        let Some(final_name) = final_name_of(folder, name, &list.task) else {
            continue;
        };
        if !meta.is_file() {
            continue;
        }
        let redundant = match list.kind {
            // A copy never deletes a source.
            TaskKind::Copy => true,
            // No loss only when the file it came from is still there and
            // begins with all of it. That goes for an empty one too: the
            // copy of an empty file is complete with nothing in it, and
            // with its source gone it is that file.
            TaskKind::Move => source_of(list, &folder.join(&final_name))
                .is_some_and(|source| holds(&source, path)),
        };
        if !redundant {
            log::warn!(
                "A file an interrupted move left may be the only copy and was kept [{}]",
                path.display()
            );
            report.kept.push(path.clone());
        } else if remove(path) {
            report.removed.push(path.clone());
        }
    }

    for (name, path) in &entries {
        if !name.ends_with(RECORD_SUFFIX) {
            continue;
        }
        let of_a_folder = name.starts_with(FOLDER_RECORD_PREFIX);
        // A pass has a few records in a folder at most: a full one and its
        // successor, or one an earlier pass of the task left.
        let of_this_task = of_a_folder
            && (0..16u32).any(|number| {
                crate::journal::folder_record_path(folder, &list.task, number) == *path
            });
        let Some(mut record) = crate::journal::hold_record(path) else {
            continue;
        };
        if crate::journal::names_something(&mut record) {
            continue;
        }
        if of_this_task {
            // Provably the dead task's, and it names nothing.
            drop(record);
            crash_point(Op::Delete, path);
            let _ = fs::remove_file(path);
            continue;
        }
        if of_a_folder {
            // Another task's: recovery removes it once it is a day old.
            continue;
        }
        // A file's own record. Nobody holds it and it names nothing; unless
        // it was made this moment, the transfer that made it is gone.
        let made = record
            .metadata()
            .and_then(|meta| meta.modified())
            .ok()
            .and_then(|at| at.duration_since(UNIX_EPOCH).ok())
            .map_or(now, |at| at.as_secs());
        if now.saturating_sub(made) < A_RECORD_BEING_MADE.as_secs() {
            continue;
        }
        // The file it stands for, when that was created and never written:
        // "Write directly" creates a file's record, then the file under its
        // final name, and only where no file had that name. A file created
        // before the record was there before it, as beside the record of a
        // same-drive Replace: empty or not, it is the user's. Creation times,
        // not modification times: a line written to the record and lost with
        // the power moves the record's modification time past the file's.
        // Where the file system keeps no creation times, the file stays.
        let record_created = record.metadata().and_then(|meta| meta.created()).ok();
        let stands_for = name
            .strip_suffix(".state")
            .and_then(|partial| final_name_of(folder, partial, "ownership"))
            .map(|final_name| folder.join(final_name))
            .filter(|file| crate::journal::own_record_path(file).as_deref() == Some(path));
        if let Some(file) = stands_for {
            let created_since = |meta: &fs::Metadata| {
                let file_created = meta.created().ok();
                file_created
                    .zip(record_created)
                    .is_some_and(|(file, record)| file >= record)
            };
            let empty = fs::symlink_metadata(&file)
                .is_ok_and(|meta| meta.is_file() && meta.len() == 0 && created_since(&meta));
            if empty && remove(&file) {
                report.removed.push(file);
            }
        }
        drop(record);
        crash_point(Op::Delete, path);
        let _ = fs::remove_file(path);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::journal::{FolderRecords, StagingLease};
    use crate::open_list::{OpenList, Origin};
    use std::io::Write;

    mod kept;
    mod media_changes;
    #[cfg(windows)]
    mod remount;

    fn root(name: &str) -> PathBuf {
        let root = crate::test_folder().join(format!(
            "sumafile_interrupted_{name}_{}",
            crate::ids::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    fn lists(root: &Path) -> PathBuf {
        root.join("lists")
    }

    /// The list a transfer of `task` that was cut short leaves: its first
    /// line and the folders, and nobody holding it.
    fn dead_list(root: &Path, task: &str, kind: TaskKind, folders: &[&Path]) -> PathBuf {
        let list = OpenList::begin(&lists(root), task, kind, root, &Origin::default()).unwrap();
        for folder in folders {
            list.enter(folder);
        }
        list.left_behind();
        list.end();
        list.path().to_path_buf()
    }

    /// A partial file and its record, as a copy that was cut short leaves
    /// them. Returns the partial file's path.
    fn abandoned_partial(folder: &Path, name: &str, task: &str) -> PathBuf {
        let destination = folder.join(name);
        let stage = crate::staging::staging_path_for(&destination, task).unwrap();
        let records = FolderRecords::listed(task, None);
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        lease
            .take_staged_file()
            .unwrap()
            .write_all(b"half")
            .unwrap();
        drop(lease);
        drop(records);
        assert!(stage.exists());
        stage
    }

    #[test]
    fn a_dead_tasks_folders_are_recovered_and_its_list_removed() {
        let root = root("dead");
        let first = root.join("one");
        let second = root.join("two");
        fs::create_dir_all(&first).unwrap();
        fs::create_dir_all(&second).unwrap();
        let in_first = abandoned_partial(&first, "a.txt", "dead");
        let in_second = abandoned_partial(&second, "b.txt", "dead");
        let list = dead_list(&root, "dead", TaskKind::Copy, &[&first, &second]);

        let report = recover_interrupted(&lists(&root));

        assert!(!in_first.exists() && !in_second.exists());
        assert!(!list.exists(), "every folder was dealt with: the list goes");
        let mut removed = report.removed.clone();
        removed.sort();
        let mut expected = vec![in_first, in_second];
        expected.sort();
        assert_eq!(removed, expected);
        assert!(report.unreachable.is_empty() && report.failed.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// Another SumaFile may be running a transfer right now. Its list is
    /// held, and nothing in its folders is this recovery's to touch.
    #[test]
    fn a_running_tasks_list_is_left_alone() {
        let root = root("running");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = abandoned_partial(&folder, "a.txt", "running");
        let live = OpenList::begin(
            &lists(&root),
            "running",
            TaskKind::Copy,
            &root,
            &Origin::default(),
        )
        .unwrap();
        live.enter(&folder);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report, Report::default());
        assert!(partial.exists(), "a running task's folder is not recovered");
        assert!(live.path().exists());
        live.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// A drive that is not plugged in, a share that is offline: nothing can
    /// be done now, and the list waits for the next start. The transfer is
    /// named once, by its destination; at the starts after, recovery looks
    /// again and says nothing until it can do something.
    #[test]
    fn a_folder_that_cannot_be_reached_keeps_its_list() {
        let root = root("unreachable");
        let here = root.join("here");
        let away = root.join("away");
        fs::create_dir_all(&here).unwrap();
        fs::create_dir_all(&away).unwrap();
        let partial_here = abandoned_partial(&here, "a.txt", "away");
        let partial_away = abandoned_partial(&away, "b.txt", "away");
        let list = dead_list(&root, "away", TaskKind::Copy, &[&here, &away]);

        let report = recover_with(&lists(&root), SystemTime::now(), &|folder| {
            if folder == away {
                Reach::Unreachable
            } else {
                reach(folder)
            }
        });

        assert!(!partial_here.exists(), "what can be reached is recovered");
        assert!(partial_away.exists());
        assert_eq!(report.unreachable, vec![root.clone()]);
        assert!(list.exists(), "the list waits for the folder");

        let again = recover_with(&lists(&root), SystemTime::now(), &|folder| {
            if folder == away {
                Reach::Unreachable
            } else {
                reach(folder)
            }
        });

        assert_eq!(again, Report::default(), "it was said at the start before");
        assert!(partial_away.exists() && list.exists());
        let back = recover_with(&lists(&root), SystemTime::now(), &reach);
        assert_eq!(back.removed, vec![partial_away]);
        assert!(!list.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A folder that is there and could not be cleaned up is not one that
    /// cannot be reached: the user can do something about it, and is told
    /// which. Once: recovery tries again at every start.
    #[test]
    fn a_folder_whose_recovery_failed_is_reported_apart() {
        let root = root("failed");
        // Where the list says a folder is, a file is now: it cannot be read
        // as a folder.
        let not_a_folder = root.join("dest");
        fs::write(&not_a_folder, b"a file").unwrap();
        let list = dead_list(&root, "failed", TaskKind::Copy, &[&not_a_folder]);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report.failed, vec![not_a_folder.clone()]);
        assert!(report.unreachable.is_empty());
        assert!(list.exists(), "the list waits for the next start");
        let again = recover_interrupted(&lists(&root));
        assert_eq!(again, Report::default());
        assert!(list.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A folder that was deleted since has nothing left to recover; that is
    /// not a folder that cannot be reached.
    #[test]
    fn a_folder_that_is_gone_is_dealt_with() {
        let root = root("gone");
        let gone = root.join("gone");
        let list = dead_list(&root, "gone", TaskKind::Copy, &[&gone]);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report, Report::default());
        assert!(!list.exists());
        assert_eq!(reach(&gone), Reach::Gone);
        assert_eq!(reach(&root), Reach::There);
        fs::remove_dir_all(root).unwrap();
    }

    /// A list for a drive that never comes back does not stay for ever.
    #[test]
    fn a_list_older_than_thirty_days_is_removed() {
        let root = root("old");
        let away = root.join("away");
        fs::create_dir_all(&away).unwrap();
        let list = dead_list(&root, "old", TaskKind::Copy, &[&away]);
        let unreachable = |_: &Path| Reach::Unreachable;
        let day = Duration::from_secs(24 * 60 * 60);

        let soon = recover_with(&lists(&root), SystemTime::now() + day * 29, &unreachable);
        assert_eq!(soon.unreachable, vec![root.clone()]);
        assert!(list.exists(), "29 days: kept");

        let later = recover_with(&lists(&root), SystemTime::now() + day * 31, &unreachable);
        assert_eq!(later, Report::default());
        assert!(!list.exists(), "31 days: removed");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn the_report_says_what_was_done() {
        let root = root("report");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        // A copy's partial file: removed.
        let partial = abandoned_partial(&folder, "copied.txt", "report");
        // An original a Replace moved aside, with the new file never put in
        // its place: put back.
        let original = folder.join("replaced.txt");
        fs::write(&original, b"original").unwrap();
        let stage = crate::staging::staging_path_for(&original, "report").unwrap();
        let backup = crate::staging::unique_backup_path(&original).unwrap();
        let mut replacing = StagingLease::begin("source", &original, &stage, false).unwrap();
        replacing.backup_intent(&backup, &original).unwrap();
        drop(replacing.take_staged_file());
        fs::rename(&original, &backup).unwrap();
        drop(replacing);
        // A moved file, complete, whose rename was lost and whose source is
        // gone: given its name.
        let moved = folder.join("moved.txt");
        let moved_stage = crate::staging::staging_path_for(&moved, "report").unwrap();
        let records = FolderRecords::listed("report", None);
        let source = root.join("no-such-source.txt");
        let mut moving = records
            .begin(&source.to_string_lossy(), &moved, &moved_stage, Some(5))
            .unwrap();
        let mut file = moving.take_staged_file().unwrap();
        file.write_all(b"whole").unwrap();
        crate::staging::clear_hidden(&file).unwrap();
        drop(file);
        drop(moving);
        // A moved file that is not complete, with its source gone: kept.
        let torn = folder.join("torn.txt");
        let torn_stage = crate::staging::staging_path_for(&torn, "report").unwrap();
        let mut tearing = records
            .begin(&source.to_string_lossy(), &torn, &torn_stage, Some(500))
            .unwrap();
        tearing
            .take_staged_file()
            .unwrap()
            .write_all(b"part")
            .unwrap();
        drop(tearing);
        drop(records);
        dead_list(&root, "report", TaskKind::Move, &[&folder]);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report.finished_moves, vec![moved.clone()]);
        assert_eq!(fs::read(&moved).unwrap(), b"whole");
        assert_eq!(report.restored, vec![original.clone()]);
        assert_eq!(fs::read(&original).unwrap(), b"original");
        let mut removed = report.removed.clone();
        removed.sort();
        let mut expected = vec![partial, stage];
        expected.sort();
        assert_eq!(removed, expected);
        assert_eq!(report.kept, vec![torn_stage.clone()]);
        assert_eq!(fs::read(&torn_stage).unwrap(), b"part");
        fs::remove_dir_all(root).unwrap();
    }

    /// A power loss can cut the list's last line short. The folders before
    /// it are still recovered.
    #[test]
    fn a_torn_last_line_does_not_lose_the_folders_before_it() {
        let root = root("torn");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = abandoned_partial(&folder, "a.txt", "torn");
        let list = dead_list(&root, "torn", TaskKind::Copy, &[&folder]);
        fs::OpenOptions::new()
            .append(true)
            .open(&list)
            .unwrap()
            .write_all(b"{\"folder\":\"/some/whe")
            .unwrap();

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report.removed, vec![partial]);
        assert!(!list.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A list as a file on disk, written line by line: `first` is its first
    /// line, without the folders.
    fn written_list(root: &Path, task: &str, first: &str, rest: &[&[u8]]) -> PathBuf {
        fs::create_dir_all(lists(root)).unwrap();
        let path = lists(root).join(format!("{task}.{LIST_EXTENSION}"));
        let mut bytes = first.as_bytes().to_vec();
        bytes.push(b'\n');
        for line in rest {
            bytes.extend_from_slice(line);
            bytes.push(b'\n');
        }
        fs::write(&path, bytes).unwrap();
        path
    }

    fn folder_line(folder: &Path) -> Vec<u8> {
        serde_json::to_vec(&serde_json::json!({ "folder": folder.to_string_lossy() })).unwrap()
    }

    /// A newer SumaFile wrote it, and this one was started after all: what
    /// the list means is not this version's to say. It stays for the newer
    /// one, and nothing it names is touched.
    #[test]
    fn a_list_of_a_newer_version_is_left_alone() {
        let root = root("newer");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "newer", b"half");
        let first = serde_json::json!({
            "version": LIST_VERSION + 1, "task": "newer", "kind": "copy",
            "destination": folder.to_string_lossy(), "started": 1
        });
        let list = written_list(&root, "newer", &first.to_string(), &[]);

        let report = recover_later(&root);

        assert_eq!(report, Report::default());
        assert!(partial.exists() && list.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A kind this version does not know is recovered as a move, the more
    /// careful of the two: a file that may be the only copy is kept.
    #[test]
    fn a_list_of_an_unknown_kind_is_recovered_as_a_move() {
        let root = root("unknown_kind");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "odd", b"half");
        let first = serde_json::json!({
            "version": 1, "task": "odd", "kind": "sync",
            "destination": folder.to_string_lossy(), "started": now_secs()
        });
        written_list(&root, "odd", &first.to_string(), &[]);

        let report = recover_later(&root);

        assert_eq!(report.kept, vec![partial.clone()]);
        assert!(partial.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A line torn by a power loss can hold any bytes. The lines around it
    /// are still the list's.
    #[test]
    fn a_line_that_is_not_text_does_not_lose_the_list() {
        let root = root("not_text");
        let destination = root.join("dest");
        let below = destination.join("below");
        fs::create_dir_all(&below).unwrap();
        let partial = unnamed_partial(&below, "a.txt", "torn", b"half");
        let first = serde_json::json!({
            "version": 1, "task": "torn", "kind": "copy",
            "destination": destination.to_string_lossy(), "started": now_secs()
        });
        written_list(
            &root,
            "torn",
            &first.to_string(),
            &[b"{\"folder\":\"\xff\xfe", &folder_line(&below)],
        );

        let report = recover_later(&root);

        assert_eq!(report.removed, vec![partial]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A list larger than the limit is read to its last whole line within it.
    #[test]
    fn a_list_larger_than_the_limit_is_read_to_its_last_whole_line() {
        let root = root("limit");
        let path = root.join("big.open");
        fs::write(&path, b"first\nsecond\nthird line").unwrap();

        let read = |limit| read_list(&mut fs::File::open(&path).unwrap(), limit);

        assert_eq!(read(16).as_deref(), Some("first\nsecond\n"));
        assert_eq!(read(64).as_deref(), Some("first\nsecond\nthird line"));
        // Every handle is closed by now: FAT and exFAT delete no folder that
        // holds a file still open.
        fs::remove_dir_all(root).unwrap();
    }

    fn now_secs() -> u64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_secs()
    }

    #[test]
    fn a_list_reads_back_as_it_was_written() {
        let root = root("parse");
        let list = OpenList::begin(
            &lists(&root),
            "parsed",
            TaskKind::Move,
            Path::new("/dest/root"),
            &Origin::of_selection(&["/src/a".to_string()]),
        )
        .unwrap();
        list.enter(Path::new("/dest/root/a"));
        list.enter(Path::new("/dest/root/a/b"));
        // Through the list's own handle: the task locks its list.
        let text = list.text();

        let parsed = parse(&text).unwrap();

        assert_eq!(parsed.task, "parsed");
        assert_eq!(parsed.kind, TaskKind::Move);
        assert_eq!(parsed.destination, PathBuf::from("/dest/root"));
        assert_eq!(parsed.sources, vec!["/src/a".to_string()]);
        assert!(parsed.pairs.is_empty());
        assert!(parsed.started > 1_700_000_000);
        assert_eq!(
            parsed.folders,
            vec![
                PathBuf::from("/dest/root/a"),
                PathBuf::from("/dest/root/a/b")
            ]
        );
        assert!(parse("not a list").is_none());
        assert!(parse("").is_none());
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// Recovery as it is some time after the stop: an empty record is left
    /// alone while it is younger than ten seconds.
    fn recover_later(root: &Path) -> Report {
        recover_with(
            &lists(root),
            SystemTime::now() + Duration::from_secs(60),
            &reach,
        )
    }

    /// The list of a transfer of `task` that was cut short, which was asked
    /// to transfer `sources` into `destination`.
    fn dead_list_of(
        root: &Path,
        task: &str,
        kind: TaskKind,
        destination: &Path,
        sources: &[&Path],
        folders: &[&Path],
    ) -> PathBuf {
        let origin = Origin::of_selection(
            &sources
                .iter()
                .map(|source| source.to_string_lossy().into_owned())
                .collect::<Vec<_>>(),
        );
        let list = OpenList::begin(&lists(root), task, kind, destination, &origin).unwrap();
        for folder in folders {
            list.enter(folder);
        }
        list.left_behind();
        list.end();
        list.path().to_path_buf()
    }

    /// A partial file for `name` in `folder` that `task` made, with no record
    /// that names it: what a stop between creating it and writing its line
    /// leaves, or a power loss that took the line.
    fn unnamed_partial(folder: &Path, name: &str, task: &str, content: &[u8]) -> PathBuf {
        let partial = crate::staging::staging_path_for(&folder.join(name), task).unwrap();
        fs::write(&partial, content).unwrap();
        partial
    }

    #[test]
    fn unreadable_ownership_record_prevents_orphan_deletion() {
        let root = root("record_invalid");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "orphan", b"unconfirmed");
        let record = crate::journal::folder_record_path(&folder, "orphan", 0);
        fs::write(&record, [0xff]).unwrap();
        let list = parse(
            r#"{"version":1,"task":"orphan","kind":"copy","destination":"/dest","sources":[],"pairs":[],"started":1}"#,
        );
        let mut report = Report::default();
        assert!(unnamed(&folder, &list.unwrap(), 1, &mut report).is_err());
        assert_eq!(fs::read(&partial).unwrap(), b"unconfirmed");
        assert!(record.exists() && report.removed.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_copys_partial_file_without_a_line_is_removed() {
        let root = root("copy_orphan");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "orphan", b"half of it");
        dead_list(&root, "orphan", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert!(!partial.exists());
        assert_eq!(report.removed, vec![partial]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A move's line is written before its data: an empty partial file was
    /// never more than created.
    /// A selected file goes straight into the destination: its source is
    /// the selected file itself. Joined with the nothing that is below it,
    /// the path got a separator at its end, which no file opens under, so
    /// the source of every selected file counted as gone and its partial
    /// file was kept for nothing.
    #[test]
    fn the_source_of_a_selected_file_is_the_file_itself() {
        let list = parse(
            r#"{"version":1,"task":"t","kind":"move","destination":"/dest","sources":["/src/a.txt","/src/album"],"pairs":[],"started":1}"#,
        )
        .unwrap();

        let file = source_of(&list, Path::new("/dest/a.txt")).unwrap();
        let below = source_of(&list, Path::new("/dest/album/2025/b.txt")).unwrap();

        assert_eq!(file.as_os_str(), "/src/a.txt");
        assert_eq!(below, PathBuf::from("/src/album/2025/b.txt"));
        assert!(source_of(&list, Path::new("/dest/other.txt")).is_none());
        assert!(source_of(&list, Path::new("/elsewhere/a.txt")).is_none());
    }

    #[test]
    fn a_moves_partial_file_of_a_selected_file_is_removed_while_the_file_is_there() {
        let root = root("move_selected_file");
        let source = root.join("src").join("a.txt");
        let destination = root.join("dest");
        fs::create_dir_all(source.parent().unwrap()).unwrap();
        fs::create_dir_all(&destination).unwrap();
        fs::write(&source, b"the whole file").unwrap();
        let partial = unnamed_partial(&destination, "a.txt", "selected", b"the whole");
        dead_list_of(
            &root,
            "selected",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&destination],
        );

        let report = recover_later(&root);

        assert!(!partial.exists());
        assert_eq!(report.removed, vec![partial]);
        assert_eq!(fs::read(&source).unwrap(), b"the whole file");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_moves_empty_partial_file_is_removed_while_its_source_is_there() {
        let root = root("move_empty");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        fs::write(source.join("a.txt"), b"not copied yet").unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "empty", b"");
        dead_list_of(
            &root,
            "empty",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );

        let report = recover_later(&root);

        assert!(!partial.exists());
        assert_eq!(report.removed, vec![partial]);
        assert!(source.join("a.txt").exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// An empty file is complete when its source was empty. With the source
    /// gone (the move deleted it, and a drive that reports flushes it does
    /// not make lost the rename), an empty partial file is all there is of
    /// that file. It was deleted, because "an empty partial file was never
    /// more than created".
    #[test]
    fn a_moves_empty_partial_file_whose_source_is_gone_is_kept() {
        let root = root("move_empty_only_copy");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "empty.txt", "gone", b"");
        dead_list_of(
            &root,
            "gone",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );

        let report = recover_later(&root);

        assert!(partial.exists());
        assert_eq!(report.kept, vec![partial]);
        assert!(report.removed.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// A share that is offline answers after a time-out, and a list can
    /// name thousands of folders on it. What lies below a folder that
    /// cannot be reached is not asked about.
    #[test]
    fn the_folders_below_one_that_cannot_be_reached_are_not_asked_about() {
        let root = root("offline");
        let destination = Path::new("/offline/share/dest");
        let list = OpenList::begin(
            &lists(&root),
            "offline",
            TaskKind::Copy,
            destination,
            &Origin::default(),
        )
        .unwrap();
        for below in ["a", "a/b", "a/b/c", "d"] {
            list.enter(&destination.join(below));
        }
        list.left_behind();
        list.end();
        let asked = std::cell::RefCell::new(Vec::new());

        let report = recover_with(&lists(&root), SystemTime::now(), &|folder| {
            asked.borrow_mut().push(folder.to_path_buf());
            Reach::Unreachable
        });

        assert_eq!(*asked.borrow(), vec![destination.to_path_buf()]);
        assert_eq!(
            report.unreachable,
            vec![destination.to_path_buf()],
            "one transfer, whatever the number of its folders"
        );
        assert!(list.path().exists(), "the list waits for the share");
        fs::remove_dir_all(root).unwrap();
    }

    /// Reading a list back compared every folder with every other: for a
    /// tree of ten thousand folders that was tens of seconds of a
    /// processor, at start, on the transfer lane.
    #[test]
    fn a_list_of_thousands_of_folders_is_read_in_a_moment() {
        let root = root("long_list");
        let list = OpenList::begin(
            &lists(&root),
            "long",
            TaskKind::Copy,
            Path::new("/gone/dest"),
            &Origin::default(),
        )
        .unwrap();
        for index in 0..8_000 {
            list.enter(Path::new(&format!("/gone/dest/folder-{index}/below")));
        }
        list.left_behind();
        list.end();
        let started = std::time::Instant::now();

        let report = recover_with(&lists(&root), SystemTime::now(), &|_| Reach::Gone);

        assert!(
            started.elapsed() < Duration::from_secs(2),
            "{:?} for a list of 8,000 folders",
            started.elapsed()
        );
        assert_eq!(report, Report::default());
        assert!(!list.path().exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_moves_partial_file_whose_source_still_holds_its_bytes_is_removed() {
        let root = root("move_redundant");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        fs::write(source.join("a.txt"), b"the whole file").unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "redundant", b"the whole");
        dead_list_of(
            &root,
            "redundant",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );

        let report = recover_later(&root);

        assert!(!partial.exists());
        assert_eq!(report.removed, vec![partial]);
        assert_eq!(fs::read(source.join("a.txt")).unwrap(), b"the whole file");
        fs::remove_dir_all(root).unwrap();
    }

    /// A drive that does not honour a flush can leave a complete moved file
    /// under its partial name with its source gone and no line that says so.
    /// It is the only copy: never deleted, and reported.
    #[test]
    fn a_moves_partial_file_whose_source_is_gone_is_kept_and_reported() {
        let root = root("move_only_copy");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "only", b"the whole file");
        dead_list_of(
            &root,
            "only",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );

        let report = recover_later(&root);

        assert_eq!(fs::read(&partial).unwrap(), b"the whole file");
        assert_eq!(report.kept, vec![partial]);
        assert!(report.removed.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// Another file has taken the source's name since: the partial file is
    /// not a copy of it.
    #[test]
    fn a_moves_partial_file_that_differs_from_its_source_is_kept() {
        let root = root("move_differs");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        fs::write(source.join("a.txt"), b"another file of this name, longer").unwrap();
        let partial = unnamed_partial(&folder, "a.txt", "differs", b"the whole file");
        dead_list_of(
            &root,
            "differs",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );

        let report = recover_later(&root);

        assert!(partial.exists());
        assert_eq!(report.kept, vec![partial]);
        fs::remove_dir_all(root).unwrap();
    }

    /// A source shorter than the partial file cannot be what it was copied
    /// from, and a move of more than two hundred items names no sources.
    #[test]
    fn a_moves_partial_file_that_cannot_be_placed_is_kept() {
        let root = root("move_unplaced");
        let source = root.join("src").join("album");
        let destination = root.join("dest");
        let folder = destination.join("album");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        fs::write(source.join("short.txt"), b"the").unwrap();
        let shorter = unnamed_partial(&folder, "short.txt", "unplaced", b"the whole file");
        dead_list_of(
            &root,
            "unplaced",
            TaskKind::Move,
            &destination,
            &[&source],
            &[&folder],
        );
        // And a list that names no sources at all.
        let other = root.join("other");
        fs::create_dir_all(&other).unwrap();
        let unplaced = unnamed_partial(&other, "b.txt", "nameless", b"data");
        dead_list(&root, "nameless", TaskKind::Move, &[&other]);

        let report = recover_later(&root);

        assert!(shorter.exists() && unplaced.exists());
        let mut kept = report.kept.clone();
        kept.sort();
        let mut expected = vec![shorter, unplaced];
        expected.sort();
        assert_eq!(kept, expected);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_partial_file_of_another_task_is_left_alone() {
        let root = root("other_task");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let theirs = unnamed_partial(&folder, "a.txt", "somebody-else", b"theirs");
        dead_list(&root, "mine", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert_eq!(fs::read(&theirs).unwrap(), b"theirs");
        assert_eq!(report, Report::default());
        fs::remove_dir_all(root).unwrap();
    }

    /// A partial file's name is a hash of its final path as the transfer
    /// spelled it. Under another spelling of the folder the name does not
    /// come out the same, and a file whose owner cannot be proven is not
    /// deleted.
    #[cfg(unix)]
    #[test]
    fn a_partial_file_under_another_spelling_of_its_folder_is_left_alone() {
        let root = root("spelling");
        let folder = root.join("dest");
        let alias = root.join("alias");
        fs::create_dir_all(&folder).unwrap();
        std::os::unix::fs::symlink(&folder, &alias).unwrap();
        // The transfer wrote into `dest`; the list names the same folder as
        // `alias`.
        let partial = unnamed_partial(&folder, "a.txt", "spelled", b"data");
        dead_list(&root, "spelled", TaskKind::Copy, &[&alias]);

        let report = recover_later(&root);

        assert_eq!(fs::read(&partial).unwrap(), b"data");
        assert_eq!(report, Report::default());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn the_name_of_a_partial_file_proves_its_task_only_under_the_spelling_it_was_made_with() {
        let folder = Path::new("/Dest/Photos");
        let partial = crate::staging::staging_path_for(&folder.join("a.txt"), "task").unwrap();
        let name = partial.file_name().unwrap().to_string_lossy().into_owned();

        assert_eq!(
            final_name_of(folder, &name, "task").as_deref(),
            Some("a.txt")
        );
        assert_eq!(
            final_name_of(Path::new("/dest/photos"), &name, "task"),
            None
        );
        assert_eq!(final_name_of(folder, &name, "another-task"), None);
        assert_eq!(final_name_of(folder, "a.txt", "task"), None);
        assert_eq!(
            final_name_of(folder, ".a.txt.sumafile-partial", "task"),
            None
        );
    }

    /// A name too long to carry the hash is cut and marked with `~`: the
    /// final name cannot be rebuilt from it.
    #[test]
    fn a_shortened_partial_name_is_left_alone() {
        let root = root("shortened");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let long = "n".repeat(240);
        let partial = unnamed_partial(&folder, &long, "long", b"data");
        assert!(partial.file_name().unwrap().to_string_lossy().contains('~'));
        dead_list(&root, "long", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert!(partial.exists());
        assert_eq!(report, Report::default());
        fs::remove_dir_all(root).unwrap();
    }

    /// "Write directly" creates the record of a file, and then the file under
    /// its final name. A stop before the record's first line leaves an empty
    /// file and an empty record named after it.
    #[test]
    fn an_empty_file_that_write_directly_never_wrote_is_removed_with_its_record() {
        let root = root("direct_empty");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let file = folder.join("report.txt");
        let record = crate::journal::own_record_path(&file).unwrap();
        fs::write(&record, b"").unwrap();
        fs::write(&file, b"").unwrap();
        dead_list(&root, "direct", TaskKind::Copy, &[&folder]);

        // Seconds after the stop the record could be one a running transfer
        // is creating this moment: it waits.
        let at_once = recover_with(&lists(&root), SystemTime::now(), &reach);
        assert!(file.exists() && record.exists(), "{at_once:?}");
        dead_list(&root, "direct", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert!(!file.exists() && !record.exists());
        assert_eq!(report.removed, vec![file]);
        fs::remove_dir_all(root).unwrap();
    }

    /// The record of a same-drive Replace stands beside the file it replaces,
    /// which was there before it. When that file is empty it is the user's,
    /// not one a transfer created and never wrote.
    #[test]
    fn an_empty_file_older_than_its_empty_record_is_kept() {
        let root = root("direct_older");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let file = folder.join("placeholder.txt");
        let record = crate::journal::own_record_path(&file).unwrap();
        fs::write(&file, b"").unwrap();
        // Created a moment before: FAT and exFAT keep creation times to
        // 10 ms.
        std::thread::sleep(Duration::from_millis(50));
        fs::write(&record, b"").unwrap();
        dead_list(&root, "direct", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert!(file.exists(), "the user's empty file stays");
        assert!(
            !record.exists(),
            "the record names nothing and nobody holds it"
        );
        assert_eq!(report, Report::default());
        fs::remove_dir_all(root).unwrap();
    }

    /// After a power loss the record of a file written directly can be empty
    /// although its line was written: what was not flushed is gone, and the
    /// record's modification time is that of the lost write, later than the
    /// file's. The file is still the transfer's.
    #[test]
    fn an_empty_file_whose_records_line_was_lost_is_removed_with_its_record() {
        let root = root("direct_lost_line");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let file = folder.join("report.txt");
        let record = crate::journal::own_record_path(&file).unwrap();
        fs::write(&record, b"").unwrap();
        fs::write(&file, b"").unwrap();
        std::thread::sleep(Duration::from_millis(50));
        // The line, and then the power loss: cut in place to nothing.
        fs::write(&record, b"{\"version\":2}\n").unwrap();
        fs::File::options()
            .write(true)
            .open(&record)
            .unwrap()
            .set_len(0)
            .unwrap();
        dead_list(&root, "direct", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert!(!file.exists() && !record.exists());
        assert_eq!(report.removed, vec![file]);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_file_with_content_beside_an_empty_record_is_never_removed() {
        let root = root("direct_content");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let file = folder.join("report.txt");
        let record = crate::journal::own_record_path(&file).unwrap();
        fs::write(&file, b"somebody's report").unwrap();
        fs::write(&record, b"").unwrap();
        dead_list(&root, "direct", TaskKind::Copy, &[&folder]);

        let report = recover_later(&root);

        assert_eq!(fs::read(&file).unwrap(), b"somebody's report");
        assert!(
            !record.exists(),
            "the record names nothing and nobody holds it"
        );
        assert_eq!(report, Report::default());
        fs::remove_dir_all(root).unwrap();
    }

    /// A stop right after a folder's record was created leaves it empty.
    /// Recovery removes such a record only once it is a day old; one that is
    /// provably the dead task's goes at once.
    #[test]
    fn an_empty_folder_record_of_the_dead_task_is_removed_at_once() {
        let root = root("empty_record");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let mine = crate::journal::folder_record_path(&folder, "mine", 0);
        let theirs = crate::journal::folder_record_path(&folder, "somebody-else", 0);
        fs::write(&mine, b"").unwrap();
        fs::write(&theirs, b"").unwrap();
        dead_list(&root, "mine", TaskKind::Copy, &[&folder]);

        let report = recover_with(&lists(&root), SystemTime::now(), &reach);

        assert!(!mine.exists());
        assert!(
            theirs.exists(),
            "another task's record waits for the day rule"
        );
        assert_eq!(
            report,
            Report::default(),
            "a record is not a file worth reporting"
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn source_of_maps_a_selection_and_a_list_of_pairs() {
        let selection = ParsedList {
            volumes: None,
            review_required: false,
            task: "task".into(),
            kind: TaskKind::Move,
            kind_known: true,
            destination: PathBuf::from("/dest"),
            sources: vec!["/src/album".into(), "/other/file.txt".into()],
            pairs: Vec::new(),
            started: 0,
            folders: Vec::new(),
            told: Told::default(),
        };
        assert_eq!(
            source_of(&selection, Path::new("/dest/album/2025/a.jpg")),
            Some(PathBuf::from("/src/album/2025/a.jpg"))
        );
        assert_eq!(
            source_of(&selection, Path::new("/dest/file.txt")),
            Some(PathBuf::from("/other/file.txt"))
        );
        assert_eq!(
            source_of(&selection, Path::new("/dest/unknown/a.jpg")),
            None
        );
        assert_eq!(
            source_of(&selection, Path::new("/elsewhere/album/a.jpg")),
            None
        );

        let pairs = ParsedList {
            sources: Vec::new(),
            pairs: vec![("/src/a.txt".into(), "/dest/renamed.txt".into())],
            ..selection
        };
        assert_eq!(
            source_of(&pairs, Path::new("/dest/renamed.txt")),
            Some(PathBuf::from("/src/a.txt"))
        );
        assert_eq!(source_of(&pairs, Path::new("/dest/a.txt")), None);
    }

    /// The lines for the folders are flushed at most once a second, so a
    /// power loss can take them. The first line is on disk before anything
    /// is created, and it names the destination: that folder is always
    /// looked into, which is the whole of a transfer into one folder.
    #[test]
    fn the_destination_is_recovered_even_when_no_folder_line_reached_the_disk() {
        let root = root("no_lines");
        let destination = root.join("dest");
        fs::create_dir_all(&destination).unwrap();
        let partial = unnamed_partial(&destination, "a.txt", "no-lines", b"half");
        // Only the first line: no folder was entered as far as the disk knows.
        dead_list_of(&root, "no-lines", TaskKind::Copy, &destination, &[], &[]);

        let report = recover_later(&root);

        assert!(!partial.exists());
        assert_eq!(report.removed, vec![partial]);
        fs::remove_dir_all(root).unwrap();
    }

    /// With no folder of lists there is nothing to do, and that is no error.
    /// The list a transfer leaves that was cut short: begun, with what was
    /// selected, and never ended. Nobody holds it.
    fn cut_short(root: &Path, task: &str, kind: TaskKind, origin: &Origin) -> PathBuf {
        let destination = root.join("out");
        fs::create_dir_all(&destination).unwrap();
        let list = OpenList::begin(&lists(root), task, kind, &destination, origin).unwrap();
        list.enter(&destination);
        list.settle();
        let path = list.path().to_path_buf();
        // The process is gone: the list's handle with it, and no word of an end.
        drop(list);
        path
    }

    fn selection(sources: &[&Path]) -> Origin {
        let sources: Vec<String> = sources
            .iter()
            .map(|source| source.to_string_lossy().into_owned())
            .collect();
        Origin::of_selection(&sources)
    }

    #[test]
    fn an_interrupted_reviewed_copy_is_cleaned_but_is_not_a_standalone_transfer() {
        let root = root("reviewed_step");
        let file = root.join("source.txt");
        fs::write(&file, "from").unwrap();
        let mut origin = selection(&[&file]);
        origin.review_required = true;
        let list = cut_short(&root, "review", TaskKind::Copy, &origin);
        let partial = abandoned_partial(&root.join("out"), "source.txt", "review");
        let report = recover_interrupted(&lists(&root));
        assert!(!list.exists() && !partial.exists());
        assert_eq!(report.review_required, 1);
        assert!(report.resumable.is_empty());
        assert!(recover_interrupted(&lists(&root)).is_empty());
        assert_eq!(fs::read(file).unwrap(), b"from");
        fs::remove_dir_all(root).unwrap();
    }

    // A failed two-rename swap still has a source. Offering that Move
    // again would let it replace an unexpected occupant of the final name.
    #[test]
    fn an_unresolved_replacement_blocks_replay_of_the_crashed_move() {
        let root = root("review_swap");
        let source = root.join("input.txt");
        fs::write(&source, b"new").unwrap();
        let list = cut_short(&root, "swap", TaskKind::Move, &selection(&[&source]));
        let destination = root.join("out").join("input.txt");
        fs::write(&destination, b"old").unwrap();
        let backup = crate::staging::unique_backup_path(&destination).unwrap();
        let swap = crate::journal::SwapRecord::begin(&source, &destination, &backup).unwrap();
        fs::rename(&destination, &backup).unwrap();
        fs::write(&destination, b"bad").unwrap();
        drop(swap);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(report.review_required, 1);
        assert!(report.resumable.is_empty());
        assert!(report.kept.contains(&backup));
        assert!(!list.exists());
        assert_eq!(fs::read(source).unwrap(), b"new");
        assert_eq!(fs::read(destination).unwrap(), b"bad");
        assert_eq!(fs::read(backup).unwrap(), b"old");
        fs::remove_dir_all(root).unwrap();
    }

    /// A copy that a crash cut short can be continued: recovery cleans up
    /// and says what was selected and where it goes.
    #[test]
    fn a_copy_that_was_cut_short_can_be_continued() {
        let root = root("resumable_copy");
        let (album, file) = (
            root.join("src").join("album"),
            root.join("src").join("a.txt"),
        );
        fs::create_dir_all(&album).unwrap();
        fs::write(&file, "a").unwrap();
        let list = cut_short(&root, "cut", TaskKind::Copy, &selection(&[&album, &file]));
        let partial = abandoned_partial(&root.join("out"), "a.txt", "cut");

        let report = recover_interrupted(&lists(&root));

        assert!(!list.exists() && !partial.exists(), "cleaned up first");
        assert_eq!(
            report.resumable,
            vec![Resumable {
                kind: TaskKind::Copy,
                destination: root.join("out"),
                items: vec![
                    (album.clone(), root.join("out").join("album")),
                    (file.clone(), root.join("out").join("a.txt")),
                ],
                kept: Vec::new(),
                ended: false,
            }]
        );
        assert!(!report.is_empty());
        // Said once: the list is gone, and with it the offer.
        assert!(recover_interrupted(&lists(&root)).resumable.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// A move deletes each source once its file has arrived. What is still
    /// at the source is what is left to move; with nothing there, the move
    /// had finished its work.
    #[test]
    fn a_move_is_continued_with_what_is_still_at_its_source() {
        let root = root("resumable_move");
        let (moved, left) = (
            root.join("src").join("moved.txt"),
            root.join("src").join("left.txt"),
        );
        fs::create_dir_all(root.join("src")).unwrap();
        fs::write(&left, "still here").unwrap();
        cut_short(&root, "half", TaskKind::Move, &selection(&[&moved, &left]));

        let report = recover_interrupted(&lists(&root));

        assert_eq!(
            report.resumable,
            vec![Resumable {
                kind: TaskKind::Move,
                destination: root.join("out"),
                items: vec![(left.clone(), root.join("out").join("left.txt"))],
                kept: Vec::new(),
                ended: false,
            }]
        );

        fs::remove_file(&left).unwrap();
        cut_short(&root, "done", TaskKind::Move, &selection(&[&moved, &left]));
        assert!(recover_interrupted(&lists(&root)).resumable.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    /// A pass that retried exact items is continued item by item.
    #[test]
    fn a_list_of_items_is_continued_with_the_items_whose_source_is_there() {
        let root = root("resumable_items");
        let (here, gone) = (
            root.join("src").join("here.txt"),
            root.join("src").join("gone.txt"),
        );
        fs::create_dir_all(root.join("src")).unwrap();
        fs::write(&here, "x").unwrap();
        let pair = |source: &Path, name: &str| {
            (
                source.to_string_lossy().into_owned(),
                root.join("out")
                    .join("deep")
                    .join(name)
                    .to_string_lossy()
                    .into_owned(),
            )
        };
        let origin = Origin::of_items(&[pair(&here, "renamed.txt"), pair(&gone, "gone.txt")]);
        cut_short(&root, "items", TaskKind::Copy, &origin);

        let report = recover_interrupted(&lists(&root));

        assert_eq!(
            report.resumable,
            vec![Resumable {
                kind: TaskKind::Copy,
                destination: root.join("out"),
                items: vec![(
                    here.clone(),
                    root.join("out").join("deep").join("renamed.txt")
                )],
                kept: Vec::new(),
                ended: false,
            }]
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn large_flat_selections_and_exact_pairs_keep_names_order_and_destinations() {
        let root = root("compact_lists");
        // Measured path lengths must not depend on the runner's scratch root.
        let base = if cfg!(windows) {
            Path::new(r"X:\")
        } else {
            Path::new("/")
        };
        let from = base.join("music".repeat(40));
        let to = base.join("audio".repeat(40));
        let sources: Vec<_> = (0..72_000)
            .map(|i| {
                from.join(format!("track {i} Δ"))
                    .to_string_lossy()
                    .into_owned()
            })
            .collect();
        let pairs: Vec<_> = sources
            .iter()
            .enumerate()
            .map(|(i, s)| {
                (
                    s.clone(),
                    to.join(format!("Disc {i} – mix.flac"))
                        .to_string_lossy()
                        .into_owned(),
                )
            })
            .collect();
        for (id, origin) in [
            ("flat", Origin::of_selection(&sources)),
            ("pairs", Origin::of_items(&pairs)),
        ] {
            let list = OpenList::begin(&lists(&root), id, TaskKind::Copy, &to, &origin).unwrap();
            let text = list.text();
            assert!(
                text.contains("\"compact\""),
                "large repeated parents were not packed"
            );
            assert!(text.len() < 5 * 1024 * 1024);
            let round_trip = parse(&text).unwrap();
            if id == "pairs" {
                assert_eq!(round_trip.pairs.len(), pairs.len());
                assert!(round_trip.pairs == pairs);
                assert!(round_trip.sources.is_empty());
            } else {
                assert_eq!(round_trip.sources.len(), sources.len());
                assert!(round_trip.sources == sources);
                assert!(round_trip.pairs.is_empty());
            }
            list.end();
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn compact_input_cannot_mix_forms_inject_paths_or_expand_without_bound() {
        let dir = crate::test_folder().join("photos");
        let prefix = format!("{}/", dir.display());
        let compact = |names: Vec<&str>, from: &str, to: Option<&str>| {
            serde_json::json!({
                "version": 2, "task": "names", "kind": "copy", "destination": dir, "compact": {
                    "from": from, "to": to, "names": names,
                }
            })
        };
        let valid = compact(vec!["album.jpg"], &prefix, None);
        assert_eq!(
            parse(&valid.to_string()).unwrap().sources,
            [format!("{prefix}album.jpg")]
        );
        let mut mixed = valid;
        mixed["sources"] = serde_json::json!(["alternate"]);
        assert!(parse(&mixed.to_string()).is_none());
        for name in [
            "",
            "..",
            ".",
            "d/x",
            r"c:\x",
            "alternate:stream",
            "nul\0name",
        ] {
            assert!(parse(&compact(vec![name], &prefix, None).to_string()).is_none());
        }
        assert!(parse(&compact(vec!["one"], &prefix, Some(&prefix)).to_string()).is_none());
        assert!(parse(&compact(vec!["one"], "relative/", None).to_string()).is_none());
        let huge = format!("{}{}/", prefix, "z".repeat(16_384));
        assert!(parse(&compact(vec!["n"; 4096], &huge, None).to_string()).is_none());
    }

    #[test]
    fn large_selections_survive_a_real_open_list_round_trip() {
        let root = root("many_names");
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("out")).unwrap();
        let sources: Vec<String> = (0..1025)
            .map(|i| {
                let path = root.join("src").join(format!("photo {i}.jpg"));
                fs::write(&path, b"ok").unwrap();
                path.to_string_lossy().into_owned()
            })
            .collect();
        cut_short(
            &root,
            "many",
            TaskKind::Copy,
            &Origin::of_selection(&sources),
        );
        let report = recover_interrupted(&lists(&root));
        assert_eq!(report.resumable.len(), 1);
        let items = &report.resumable[0].items;
        assert_eq!(items.len(), sources.len());
        assert_eq!(items[1024].0, PathBuf::from(&sources[1024]));
        assert_eq!(items[1024].1, root.join("out").join("photo 1024.jpg"));
        fs::remove_dir_all(root).unwrap();
    }

    /// A task that ran to its end told the user how it went, and what it
    /// left is only for the clean-up. A selection too long for the list is
    /// not known. A list of a kind this version does not know is not its to
    /// continue.
    #[test]
    fn what_ended_or_is_not_known_is_not_offered() {
        let root = root("not_resumable");
        let file = root.join("src").join("a.txt");
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("out")).unwrap();
        fs::write(&file, "a").unwrap();

        // Ended, with something left behind.
        let ended = OpenList::begin(
            &lists(&root),
            "ended",
            TaskKind::Copy,
            &root.join("out"),
            &selection(&[&file]),
        )
        .unwrap();
        ended.left_behind();
        ended.end();
        // A legacy list that did not record the selection.
        cut_short(&root, "many", TaskKind::Copy, &Origin::default());
        // A kind of a later SumaFile.
        fs::write(
            lists(&root).join("sync.open"),
            format!(
                "{}\n",
                serde_json::json!({
                    "version": 1, "task": "sync", "kind": "sync",
                    "destination": root.join("out"), "sources": [file], "pairs": [], "started": now_secs(),
                })
            ),
        )
        .unwrap();

        let report = recover_interrupted(&lists(&root));

        assert!(report.resumable.is_empty(), "{:?}", report.resumable);
        assert_eq!(report.queue_review, 1);
        assert_eq!(
            fs::read_dir(lists(&root)).unwrap().count(),
            0,
            "all three were dealt with"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// While a folder of the transfer cannot be reached, recovery has not
    /// finished cleaning up, and the transfer is not offered. It is, at the
    /// start at which the folder is back.
    #[test]
    fn a_transfer_is_offered_once_its_folders_were_cleaned_up() {
        let root = root("resumable_later");
        let file = root.join("src").join("a.txt");
        fs::create_dir_all(root.join("src")).unwrap();
        fs::write(&file, "a").unwrap();
        let list = cut_short(&root, "away", TaskKind::Copy, &selection(&[&file]));

        let away = recover_with(&lists(&root), SystemTime::now(), &|_| Reach::Unreachable);
        assert!(away.resumable.is_empty());
        assert!(list.exists());

        let back = recover_with(&lists(&root), SystemTime::now(), &reach);
        assert_eq!(back.resumable.len(), 1);
        assert_eq!(
            back.resumable[0].items,
            vec![(file.clone(), root.join("out").join("a.txt"))]
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_missing_folder_of_lists_is_nothing_to_do() {
        let root = root("none");

        assert_eq!(
            recover_interrupted(&root.join("no-lists")),
            Report::default()
        );
        fs::remove_dir_all(root).unwrap();
    }
}
