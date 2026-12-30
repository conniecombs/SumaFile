//! The list of the folders a running transfer writes into.
//!
//! What an interrupted transfer leaves (a partial file, a record, a file a
//! Replace moved aside) is cleaned up by recovery, and recovery has to know
//! where to look. A transfer therefore keeps a small file for as long as it
//! runs: the task it belongs to, and each destination folder it is about to
//! create something in. The file is deleted when the transfer ends having
//! left nothing behind. One that is still there when SumaFile next starts
//! names the folders of a transfer that did not end; see `interrupted`.
//!
//! The first line is on disk before the transfer creates anything. Folder
//! lines are written as the transfer reaches each folder and flushed at most
//! once a second: by the next folder's line, or by the next file that is
//! begun, a second after the last flush. A move flushes what waits before it
//! deletes a source ([`OpenList::settle`]), so the folder of a file that may
//! be the only copy is always in the list on disk. A copy can lose the lines
//! of its last second to a power loss, and more when it then spends long on
//! one file; what is left in such a folder is recovered by the next transfer
//! into it, as it always was.

use crate::ops::{crash_point, Op};
use serde::Serialize;
use std::collections::{HashMap, HashSet};
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, PoisonError, RwLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub(crate) mod cloud;
pub(crate) mod media;

/// What a list file is called after its task's ID.
pub const LIST_EXTENSION: &str = "open";
/// The version of the lists this SumaFile writes. Recovery leaves a list of
/// a later version alone: it is for the SumaFile that wrote it.
pub(crate) const LIST_VERSION: u32 = 3;
/// Reserve most of the 64 MiB recovery reader's budget for folder lines.
/// Larger selections still have the complete, disk-backed UI queue.
const ORIGIN_BUDGET: usize = 16 * 1024 * 1024;
/// Folder lines are flushed at most this often.
const FLUSH_EVERY: Duration = Duration::from_secs(1);

/// Whether a task deletes its sources.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TaskKind {
    Copy,
    Move,
}

impl TaskKind {
    pub fn name(self) -> &'static str {
        match self {
            TaskKind::Copy => "copy",
            TaskKind::Move => "move",
        }
    }

    pub fn from_name(name: &str) -> Option<Self> {
        match name {
            "copy" => Some(TaskKind::Copy),
            "move" => Some(TaskKind::Move),
            _ => None,
        }
    }
}

/// What a task was asked to transfer: the selected sources, or for a list
/// of exact items each source with its destination. Recovery finds with it
/// the source a leftover file came from. The inline copy is all or nothing.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Origin {
    /// A reviewed sync, workflow or undo step cannot become an ordinary
    /// overwrite prompt when the application starts again.
    pub review_required: bool,
    pub sources: Vec<String>,
    pub pairs: Vec<(String, String)>,
    compact: Option<CompactNames>,
}

/// An unusually large flat selection pays for each parent path once.
/// Names stay ordered, including exact destinations that have a different
/// name. Older readers leave the version 2 record for a newer service.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, serde::Deserialize)]
pub(crate) struct CompactNames {
    from: String,
    to: Option<String>,
    names: Vec<String>,
}

impl CompactNames {
    const EXPANDED_LIMIT: usize = 48 * 1024 * 1024;
    const NAME_LIMIT: usize = 512_000;

    fn parent(path: &str) -> Option<&str> {
        let end = path.rfind(['/', '\\'])? + 1;
        let parent = &path[..end];
        Path::new(parent).is_absolute().then_some(parent)
    }

    fn valid_name(name: &str) -> bool {
        !name.is_empty() && !matches!(name, "." | "..") && !name.contains(['/', '\\', ':', '\0'])
    }

    fn pack<'a>(paths: impl Iterator<Item = &'a String> + Clone, pairs: bool) -> Option<Self> {
        let mut first = paths.clone();
        let from = Self::parent(first.next()?)?;
        let to = if pairs {
            Some(Self::parent(first.next()?)?)
        } else {
            None
        };
        let mut budget = Self::EXPANDED_LIMIT;
        let mut packed = Self {
            from: from.to_owned(),
            to: to.map(String::from),
            names: Vec::new(),
        };
        for (i, path) in paths.enumerate() {
            if i >= Self::NAME_LIMIT {
                return None;
            }
            budget = budget.checked_sub(path.len().checked_add(32)?)?;
            let parent = if i % 2 == 0 { from } else { to.unwrap_or(from) };
            let leaf = path.strip_prefix(parent)?;
            if !Self::valid_name(leaf) {
                return None;
            }
            packed.names.push(leaf.to_owned());
        }
        Origin::fits(
            std::iter::once(&packed.from)
                .chain(packed.to.iter())
                .chain(packed.names.iter()),
        )
        .then_some(packed)
    }

    pub(crate) fn expand(
        self,
        sources: &mut Vec<String>,
        pairs: &mut Vec<(String, String)>,
    ) -> Option<()> {
        if !sources.is_empty()
            || !pairs.is_empty()
            || self.names.is_empty()
            || self.names.len() > Self::NAME_LIMIT
        {
            return None;
        }
        let stride = if self.to.is_some() { 2 } else { 1 };
        if !self.names.len().is_multiple_of(stride) {
            return None;
        }
        for parent in std::iter::once(&self.from).chain(self.to.iter()) {
            if Self::parent(parent)? != parent || parent.contains('\0') {
                return None;
            }
        }
        let mut budget = Self::EXPANDED_LIMIT;
        let mut join = |parent: &str, name: &str| {
            if !Self::valid_name(name) {
                return None;
            }
            budget = budget.checked_sub(parent.len().checked_add(name.len())?.checked_add(32)?)?;
            Some(format!("{parent}{name}"))
        };
        for chunk in self.names.chunks_exact(stride) {
            let source = join(&self.from, &chunk[0])?;
            if let Some(parent) = &self.to {
                pairs.push((source, join(parent, &chunk[1])?));
            } else {
                sources.push(source);
            }
        }
        Some(())
    }
}

impl Origin {
    /// Bound both the encoded line and the number of string allocations.
    fn fits<'a>(paths: impl Iterator<Item = &'a String>) -> bool {
        let mut budget = ORIGIN_BUDGET;
        for path in paths {
            let size = path.bytes().fold(32usize, |n, byte| {
                n.saturating_add(match byte {
                    0..=31 => 6,
                    b'"' | b'\\' => 2,
                    _ => 1,
                })
            });
            let Some(rest) = budget.checked_sub(size) else {
                return false;
            };
            budget = rest;
        }
        true
    }

    pub fn of_selection(sources: &[String]) -> Self {
        if !Self::fits(sources.iter()) {
            return Self {
                compact: CompactNames::pack(sources.iter(), false),
                ..Self::default()
            };
        }
        Self {
            review_required: false,
            compact: None,
            sources: sources.to_vec(),
            pairs: Vec::new(),
        }
    }

    pub fn of_items(pairs: &[(String, String)]) -> Self {
        let paths = pairs.iter().flat_map(|(from, to)| [from, to]);
        if !Self::fits(paths.clone()) {
            return Self {
                compact: CompactNames::pack(paths, true),
                ..Self::default()
            };
        }
        Self {
            sources: Vec::new(),
            review_required: false,
            compact: None,
            pairs: pairs.to_vec(),
        }
    }
}

#[derive(Serialize)]
struct FirstLine<'a> {
    #[serde(skip_serializing_if = "media::Bindings::is_empty")]
    volumes: media::Bindings,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    review_required: bool,
    version: u32,
    task: &'a str,
    kind: &'a str,
    destination: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    compact: Option<&'a CompactNames>,
    sources: &'a [String],
    pairs: &'a [(String, String)],
    /// Seconds since 1970.
    started: u64,
}

#[derive(Serialize)]
struct FolderLine {
    folder: String,
}

struct Open {
    /// `None` once the list has ended.
    file: Option<File>,
    cloud: Option<cloud::Directory>,
    entered: HashSet<std::ffi::OsString>,
    flushed: Instant,
    unflushed: bool,
    /// A write failed: said once, and the list is left as it is.
    broken: bool,
}

/// The list of one running transfer. See the module.
pub struct OpenList {
    path: PathBuf,
    open: Mutex<Open>,
    left_behind: AtomicBool,
    cut_short: AtomicBool,
}

impl OpenList {
    /// Begins the list of `task` in `directory`, which is created when it is
    /// not there. The first line is on disk when this returns. A list the
    /// same task left behind is taken up and added to.
    pub fn begin(
        directory: &Path,
        task: &str,
        kind: TaskKind,
        destination: &Path,
        origin: &Origin,
    ) -> Result<Arc<Self>, String> {
        // The ID names the list's file, and it comes from whoever asked
        // for the transfer.
        if !is_plain_name(task) {
            return Err(format!(
                "A transfer's ID that is no plain name gets no list of folders: {task:?}"
            ));
        }
        let path = directory.join(format!("{task}.{LIST_EXTENSION}"));
        let refused = |what: &str, error: std::io::Error| {
            format!(
                "{what} the list of a transfer's folders [{}]: {error}",
                path.display()
            )
        };
        // crash-point: not a transfer's file
        fs::create_dir_all(directory).map_err(|error| refused("Create the folder of", error))?;
        crash_point(Op::Open, &path);
        // Opened to read as well: Windows locks no file through a handle
        // that can only append, and the lock is what says the task runs.
        let mut file = OpenOptions::new()
            .read(true)
            .append(true)
            .create(true)
            .open(&path)
            .map_err(|error| refused("Open", error))?;
        file.try_lock().map_err(|error| {
            format!(
                "The list of a transfer's folders is in use [{}]: {error}",
                path.display()
            )
        })?;
        // A list left by an earlier pass of the task has its first line.
        let taken_up = file.metadata().is_ok_and(|meta| meta.len() > 0);
        if taken_up {
            if !crate::interrupted::can_continue(&mut file) {
                return Err(format!(
                    "Cannot verify the original transfer media [{}]",
                    path.display()
                ));
            }
            // That pass may have said that it ended. This one has not.
            crash_point(Op::Write, &path);
            file.write_all(&told_line(TOLD_BEGUN))
                .map_err(|error| refused("Write", error))?;
            crash_point(Op::Flush, &path);
            file.sync_all().map_err(|error| refused("Flush", error))?;
        } else {
            let volumes = media::capture(destination, origin);
            let first = FirstLine {
                review_required: origin.review_required,
                version: if !volumes.is_empty() {
                    LIST_VERSION
                } else if origin.compact.is_some() {
                    2
                } else {
                    1
                },
                volumes,
                compact: origin.compact.as_ref(),
                task,
                kind: kind.name(),
                destination: destination.to_string_lossy().into_owned(),
                sources: &origin.sources,
                pairs: &origin.pairs,
                started: SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .map_or(0, |since| since.as_secs()),
            };
            let mut line = serde_json::to_vec(&first).map_err(|error| error.to_string())?;
            line.push(b'\n');
            crash_point(Op::Write, &path);
            file.write_all(&line)
                .map_err(|error| refused("Write", error))?;
            crash_point(Op::Flush, &path);
            file.sync_all().map_err(|error| refused("Flush", error))?;
        }
        Ok(Arc::new(Self {
            path,
            open: Mutex::new(Open {
                file: Some(file),
                cloud: None,
                entered: HashSet::new(),
                flushed: Instant::now(),
                unflushed: false,
                broken: false,
            }),
            left_behind: AtomicBool::new(false),
            cut_short: AtomicBool::new(false),
        }))
    }

    /// Where the list is.
    pub fn path(&self) -> &Path {
        &self.path
    }

    /// What the list holds, read through the task's own handle: nobody else
    /// can read a file that is locked like this on Windows.
    #[cfg(test)]
    pub(crate) fn text(&self) -> String {
        use std::io::{Read, Seek, SeekFrom};
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        let mut text = String::new();
        match open.file.as_mut() {
            Some(file) => {
                file.seek(SeekFrom::Start(0)).unwrap();
                file.read_to_string(&mut text).unwrap();
            }
            None => text = fs::read_to_string(&self.path).unwrap(),
        }
        text
    }

    /// For a test: the last flush was a second ago.
    #[cfg(test)]
    pub(crate) fn a_second_has_passed(&self) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        open.flushed = Instant::now()
            .checked_sub(FLUSH_EVERY)
            .expect("the machine has been up for a second");
    }

    /// Forces the lines that wait to disk, whenever the last flush was. A
    /// move calls this before it deletes a source: the copy may then be the
    /// only one, and the folder it is in must be in the list on disk. It
    /// costs a flush only when a folder was entered since the last one.
    pub fn settle(&self) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        if !open.broken && open.unflushed {
            self.flush(&mut open);
        }
    }

    fn flush(&self, open: &mut Open) {
        let Some(file) = open.file.as_ref() else {
            return;
        };
        crash_point(Op::Flush, &self.path);
        match file.sync_all() {
            Ok(()) => {
                open.unflushed = false;
                open.flushed = Instant::now();
            }
            Err(error) => {
                open.broken = true;
                log::warn!(
                    "The list of a transfer's folders could not be written [{}]: {error}",
                    self.path.display()
                );
            }
        }
    }

    /// Says that the transfer is about to create something in `folder`. A
    /// folder is written once, spelled as it is given. A list that cannot be
    /// written is a warning, never a failed transfer.
    pub fn enter(&self, folder: &Path) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        if open.broken {
            return;
        }
        if open.entered.contains(folder.as_os_str()) {
            // Every file of a transfer comes through here. A line that
            // waits for its flush gets it from the first file that comes a
            // second after the last flush, in whichever folder.
            if open.unflushed && open.flushed.elapsed() >= FLUSH_EVERY {
                self.flush(&mut open);
            }
            return;
        }
        let Ok(mut line) = serde_json::to_vec(&FolderLine {
            folder: folder.to_string_lossy().into_owned(),
        }) else {
            return;
        };
        line.push(b'\n');
        let path = &self.path;
        let Some(file) = open.file.as_mut() else {
            return;
        };
        crash_point(Op::Write, path);
        let mut written = file.write_all(&line);
        let due = open.flushed.elapsed() >= FLUSH_EVERY;
        if written.is_ok() && due {
            crash_point(Op::Flush, path);
            written = open.file.as_ref().map_or(Ok(()), File::sync_all);
        }
        match written {
            Ok(()) => {
                open.entered.insert(folder.as_os_str().to_owned());
                open.unflushed = !due;
                if due {
                    open.flushed = Instant::now();
                }
            }
            Err(error) => {
                open.broken = true;
                log::warn!(
                    "The list of a transfer's folders could not be written [{}]: {error}",
                    path.display()
                );
            }
        }
    }

    /// The transfer could not remove something it made (a partial file
    /// another program holds, a record it could not delete, an original
    /// left under its backup name). The list then stays when the transfer
    /// ends, and the next start recovers its folders.
    pub fn left_behind(&self) {
        self.left_behind.store(true, Ordering::Relaxed);
    }

    /// The transfer is being stopped before it is done: SumaFile is
    /// closing. Its list then stays when the transfer ends, without the
    /// word that it ran to its end, as the list of a transfer that a crash
    /// cut short does: the next start cleans up its folders and offers what
    /// was selected to be continued.
    pub fn cut_short(&self) {
        self.cut_short.store(true, Ordering::Relaxed);
    }

    /// Whether [`Self::left_behind`] was called.
    pub fn leaves_something(&self) -> bool {
        self.left_behind.load(Ordering::Relaxed)
    }

    /// The transfer has ended. The list is deleted, unless something was
    /// left behind or the transfer was stopped before it was done: then it
    /// is flushed and let go.
    pub fn end(&self) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(file) = open.file.take() else {
            return;
        };
        // Retire an empty local receipt folder while we still own the list.
        drop(open.cloud.take());
        if self.cut_short.load(Ordering::Relaxed) {
            // Kept as it is, for the next start. The lines that waited for
            // their flush go out with it; one that does not reach the disk
            // is a folder recovery looks into a transfer later.
            crash_point(Op::Flush, &self.path);
            let _ = file.sync_all();
            return;
        }
        if self.leaves_something() {
            // Kept for the clean-up at the next start, with the word that
            // the task ran to its end: it told the user how it went, and is
            // not offered to be continued. A line that does not reach the
            // disk costs an offer nobody needs.
            let mut file = file;
            crash_point(Op::Write, &self.path);
            let _ = file.write_all(&told_line(TOLD_ENDED));
            crash_point(Op::Flush, &self.path);
            let _ = file.sync_all();
            return;
        }
        // Closed first: Windows deletes no file that is open like this.
        drop(file);
        crash_point(Op::Delete, &self.path);
        if let Err(error) = fs::remove_file(&self.path) {
            log::warn!(
                "The list of a transfer's folders could not be removed [{}]: {error}",
                self.path.display()
            );
        }
    }
}

/// What a list says of its task beside its folders: that the task ran to
/// its end, and that a later pass began after that.
pub(crate) const TOLD_ENDED: &str = "ended";
pub(crate) const TOLD_BEGUN: &str = "begun";

/// A line that says `what` of the list's task; recovery's own words about a
/// list (see `interrupted`) are lines of the same kind.
fn told_line(what: &str) -> Vec<u8> {
    format!("{}\n", serde_json::json!({ "told": what })).into_bytes()
}

/// Whether a task's ID can be the name of its list: letters, digits, `-`,
/// `_` and `.`, not beginning with a dot. The IDs the app and the service
/// make are of this kind (`op_<seconds>_<number>`).
fn is_plain_name(task: &str) -> bool {
    !task.is_empty()
        && task.len() <= 128
        && !task.starts_with('.')
        && task
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.'))
}

static DIRECTORY: RwLock<Option<PathBuf>> = RwLock::new(None);
static RUNNING: Mutex<Option<HashMap<String, Arc<OpenList>>>> = Mutex::new(None);

/// Where the lists of this process's transfers go. Not set, no lists are
/// kept. The file service sets it when it starts.
pub fn use_directory(directory: Option<PathBuf>) {
    *DIRECTORY.write().unwrap_or_else(PoisonError::into_inner) = directory;
}

/// Where the lists of this process's transfers go, when it was said.
pub fn directory() -> Option<PathBuf> {
    DIRECTORY
        .read()
        .unwrap_or_else(PoisonError::into_inner)
        .clone()
}

/// Begins the list of `task` in the process's folder for lists, and
/// remembers it for [`of`]. `None` when no folder was named or the list
/// cannot be made, which is logged: a transfer goes on without one.
pub fn start(
    task: &str,
    kind: TaskKind,
    destination: &Path,
    origin: &Origin,
) -> Option<Arc<OpenList>> {
    start_in(directory().as_deref(), task, kind, destination, origin)
}

/// As [`start`], with the folder for lists given: for a test, which cannot
/// set the folder of a process it shares with other tests.
pub fn start_in(
    directory: Option<&Path>,
    task: &str,
    kind: TaskKind,
    destination: &Path,
    origin: &Origin,
) -> Option<Arc<OpenList>> {
    try_start_in(directory, task, kind, destination, origin).unwrap_or_else(|error| {
        log::warn!("{error}");
        None
    })
}

/// The service must distinguish an unavailable log directory (best effort)
/// from a previous task whose media or ownership cannot be verified.
pub fn try_start_in(
    directory: Option<&Path>,
    task: &str,
    kind: TaskKind,
    destination: &Path,
    origin: &Origin,
) -> Result<Option<Arc<OpenList>>, String> {
    let Some(directory) = directory else {
        return Ok(None);
    };
    let list = match OpenList::begin(directory, task, kind, destination, origin) {
        Ok(list) => list,
        Err(error) => {
            if is_plain_name(task)
                && directory
                    .join(format!("{task}.{LIST_EXTENSION}"))
                    .try_exists()
                    .unwrap_or(true)
            {
                return Err(error);
            }
            log::warn!("{error}");
            return Ok(None);
        }
    };
    RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .get_or_insert_with(HashMap::new)
        .insert(task.to_string(), list.clone());
    Ok(Some(list))
}

/// The list of a running task, when it has one.
pub fn of(task: &str) -> Option<Arc<OpenList>> {
    RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .as_ref()?
        .get(task)
        .cloned()
}

/// The task's pass has ended: its list is ended and forgotten.
pub fn finish(task: &str) {
    let list = RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .as_mut()
        .and_then(|running| running.remove(task));
    if let Some(list) = list {
        list.end();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ops::crash;

    fn folder(name: &str) -> PathBuf {
        let folder = crate::test_folder().join(format!(
            "sumafile_open_list_{name}_{}",
            crate::ids::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    /// The lines of a list nobody holds any more.
    fn lines(path: &Path) -> Vec<serde_json::Value> {
        parsed(&fs::read_to_string(path).unwrap())
    }

    /// The lines of a list its task still holds. The task locks its list,
    /// and on Windows a locked file can be read by nobody else, so this
    /// reads through the task's own handle.
    fn live_lines(list: &OpenList) -> Vec<serde_json::Value> {
        parsed(&list.text())
    }

    fn parsed(text: &str) -> Vec<serde_json::Value> {
        text.lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect()
    }

    fn flushes(log: &Path) -> usize {
        crash::read_log(log)
            .unwrap()
            .iter()
            .filter(|entry| entry.op == Op::Flush)
            .count()
    }

    /// The list is what tells a second SumaFile, and recovery at start,
    /// that its task is running: they try to lock it. A handle that can only
    /// append cannot be locked on Windows, and a list opened that way was
    /// never kept there at all.
    #[test]
    fn a_running_tasks_list_is_locked_and_an_ended_one_is_not() {
        let root = folder("locked");
        let list = OpenList::begin(
            &root,
            "task-lock",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        let other = || {
            OpenOptions::new()
                .read(true)
                .write(true)
                .open(root.join("task-lock.open"))
                .unwrap()
        };

        assert!(other().try_lock().is_err(), "held by its task");

        list.left_behind();
        list.end();
        assert!(other().try_lock().is_ok(), "free once the task has ended");
        fs::remove_dir_all(root).unwrap();
    }

    /// A folder's line waits for its flush when one was made within the
    /// last second. It used to wait for the next new folder, which for a
    /// task that stays in one folder never came: after an hour of copying,
    /// a power loss could still take the line.
    #[test]
    fn a_line_that_waited_is_flushed_when_the_folder_is_entered_a_second_later() {
        let _turn = crash::one_test_at_a_time();
        let root = folder("waited");
        let log = root.join("crash.log");
        crash::arm(&root, None, &log);
        let list = OpenList::begin(
            &root,
            "task-wait",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        list.enter(Path::new("/dest/photos"));
        list.enter(Path::new("/dest/photos"));
        assert_eq!(
            flushes(&log),
            1,
            "the first line only: no second has passed"
        );

        list.a_second_has_passed();
        list.enter(Path::new("/dest/photos"));
        assert_eq!(
            flushes(&log),
            2,
            "the next file in the folder flushes the line"
        );

        list.a_second_has_passed();
        list.enter(Path::new("/dest/photos"));
        assert_eq!(flushes(&log), 2, "nothing waits any more");
        crash::disarm();
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// Before a move deletes a source, the folder its copy is in must be in
    /// the list on disk: that file may become the only copy.
    #[test]
    fn settling_flushes_the_lines_that_wait_and_costs_nothing_otherwise() {
        let _turn = crash::one_test_at_a_time();
        let root = folder("settle");
        let log = root.join("crash.log");
        crash::arm(&root, None, &log);
        let list = OpenList::begin(
            &root,
            "task-settle",
            TaskKind::Move,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        list.enter(Path::new("/dest/a"));
        list.enter(Path::new("/dest/b"));
        assert_eq!(flushes(&log), 1);

        list.settle();
        assert_eq!(flushes(&log), 2, "both lines, in one flush");
        list.settle();
        list.settle();
        assert_eq!(flushes(&log), 2);
        crash::disarm();
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// The task's ID names the list's file, and the ID comes from whoever
    /// asked for the transfer. One that is no plain name gets no list; it
    /// must not put a file somewhere else.
    #[test]
    fn a_task_whose_id_is_no_plain_name_gets_no_list() {
        let root = folder("names");
        let lists = root.join("lists");
        for task in [
            "../outside",
            "sub/task",
            "sub\\task",
            "..",
            ".hidden",
            "",
            "a:b",
        ] {
            let refused = OpenList::begin(
                &lists,
                task,
                TaskKind::Copy,
                Path::new("/dest"),
                &Origin::default(),
            );
            assert!(refused.is_err(), "{task:?}");
        }
        assert!(!root.join("outside.open").exists());
        let count = fs::read_dir(&lists).map_or(0, |entries| entries.count());
        assert_eq!(count, 0, "nothing was created");
        // The IDs the app and the service make.
        for task in [
            "op_1795974891_0",
            "0f8fad5bd9cb469fa16570867728950e",
            "retry-2.1",
        ] {
            let list = OpenList::begin(
                &lists,
                task,
                TaskKind::Copy,
                Path::new("/dest"),
                &Origin::default(),
            )
            .unwrap();
            list.end();
        }
        fs::remove_dir_all(root).unwrap();
    }

    fn selection(sources: &[&str]) -> Origin {
        Origin::of_selection(&sources.iter().map(|s| s.to_string()).collect::<Vec<_>>())
    }

    #[test]
    fn the_first_line_names_the_task_and_is_on_disk_at_once() {
        let _turn = crash::one_test_at_a_time();
        let root = folder("first_line");
        let log = root.join("crash.log");
        crash::arm(&root, None, &log);

        let list = OpenList::begin(
            &root.join("lists"),
            "task-1",
            TaskKind::Move,
            Path::new("/dest/root"),
            &selection(&["/src/a", "/src/b"]),
        )
        .unwrap();

        crash::disarm();
        let path = root.join("lists").join("task-1.open");
        assert_eq!(list.path(), path);
        let first = &live_lines(&list)[0];
        assert_eq!(first["version"], 1);
        assert_eq!(first["task"], "task-1");
        assert_eq!(first["kind"], "move");
        assert_eq!(first["destination"], "/dest/root");
        assert_eq!(first["sources"], serde_json::json!(["/src/a", "/src/b"]));
        assert!(first["started"].as_u64().unwrap() > 1_700_000_000);
        // Written and flushed before `begin` returns.
        let ops: Vec<Op> = crash::read_log(&log)
            .unwrap()
            .into_iter()
            .filter(|entry| entry.path == path)
            .map(|entry| entry.op)
            .collect();
        assert_eq!(ops, vec![Op::Open, Op::Write, Op::Flush]);
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_folder_is_listed_once_however_often_it_is_entered() {
        let root = folder("once");
        let list = OpenList::begin(
            &root,
            "task-2",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();

        for _ in 0..3 {
            list.enter(Path::new("/dest/photos"));
        }
        list.enter(Path::new("/dest/photos/2025"));

        let folders: Vec<String> = live_lines(&list)[1..]
            .iter()
            .map(|line| line["folder"].as_str().unwrap().to_string())
            .collect();
        assert_eq!(folders, vec!["/dest/photos", "/dest/photos/2025"]);
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// A copy into a tree of a great many folders: a line each, and no flush
    /// each. The list is flushed when it begins and then at most once a
    /// second.
    #[test]
    fn ten_thousand_folders_cost_no_flush_each() {
        let _turn = crash::one_test_at_a_time();
        let root = folder("many");
        let log = root.join("crash.log");
        crash::arm(&root, None, &log);
        let list = OpenList::begin(
            &root,
            "task-3",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();

        for index in 0..10_000 {
            list.enter(&PathBuf::from(format!("/dest/folder-{index}")));
        }

        crash::disarm();
        let entries = crash::read_log(&log).unwrap();
        let flushes = entries.iter().filter(|entry| entry.op == Op::Flush).count();
        let writes = entries.iter().filter(|entry| entry.op == Op::Write).count();
        assert_eq!(writes, 10_001, "the first line and a line for each folder");
        assert!(flushes <= 3, "{flushes} flushes for 10,000 folders");
        assert_eq!(live_lines(&list).len(), 10_001);
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_list_ends_with_its_task() {
        let root = folder("ends");
        let list = OpenList::begin(
            &root,
            "task-4",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        list.enter(Path::new("/dest"));
        let path = list.path().to_path_buf();
        assert!(path.exists());

        list.end();

        assert!(!path.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A partial file another program held open, a record that could not be
    /// deleted: the next start looks into the folders again.
    #[test]
    fn a_task_that_left_something_keeps_its_list() {
        let root = folder("left");
        let list = OpenList::begin(
            &root,
            "task-5",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        list.enter(Path::new("/dest/sub"));
        let path = list.path().to_path_buf();

        list.left_behind();
        list.end();

        let kept = lines(&path);
        assert_eq!(kept.len(), 3);
        assert_eq!(kept[1]["folder"], "/dest/sub");
        // The task ran to its end and told the user how it went: the list
        // is kept for the clean-up, not for an offer to continue.
        assert_eq!(kept[2]["told"], "ended");
        // Nobody holds it any more: recovery can take it.
        assert!(fs::File::options()
            .write(true)
            .open(&path)
            .unwrap()
            .try_lock()
            .is_ok());
        fs::remove_dir_all(root).unwrap();
    }

    /// SumaFile closed while the task ran. The task did not run to its end,
    /// and its list says so by not saying that it did: it stays, whatever
    /// the task left behind, and the next start offers the task to be
    /// continued. It used to be deleted, or to say "ended", and what the
    /// task had not got to was offered to nobody.
    #[test]
    fn a_task_that_was_stopped_keeps_its_list_as_one_that_did_not_end() {
        for left_something in [false, true] {
            let root = folder("stopped");
            let list = OpenList::begin(
                &root,
                "task-stopped",
                TaskKind::Copy,
                Path::new("/dest"),
                &Origin::of_selection(&["/src/a".to_string(), "/src/b".to_string()]),
            )
            .unwrap();
            list.enter(Path::new("/dest/sub"));
            let path = list.path().to_path_buf();
            if left_something {
                list.left_behind();
            }

            list.cut_short();
            list.end();

            assert!(path.exists(), "the list of a stopped task was deleted");
            let kept = lines(&path);
            assert_eq!(kept.len(), 2, "{kept:?}");
            assert_eq!(kept[0]["sources"][1], "/src/b");
            assert_eq!(kept[1]["folder"], "/dest/sub");
            // Nobody holds it any more: recovery can take it.
            assert!(fs::File::options()
                .write(true)
                .open(&path)
                .unwrap()
                .try_lock()
                .is_ok());
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn selection_and_exact_items_are_limited_by_space_not_two_hundred_names() {
        let few: Vec<String> = (0..200).map(|index| format!("/src/{index}")).collect();
        let many: Vec<String> = (0..201).map(|index| format!("/src/{index}")).collect();
        let pairs: Vec<(String, String)> = (0..201)
            .map(|index| (format!("/src/{index}"), format!("/dest/{index}")))
            .collect();

        assert_eq!(Origin::of_selection(&few).sources.len(), 200);
        assert_eq!(Origin::of_selection(&many).sources, many);
        assert_eq!(Origin::of_items(&pairs[..200]).pairs.len(), 200);
        assert_eq!(Origin::of_items(&pairs).pairs, pairs);
        let many = vec!["a".repeat(128); 100_000];
        assert_eq!(Origin::of_selection(&many).sources.len(), many.len());
        let oversized = vec!["\\".repeat(120); 100_000];
        assert_eq!(Origin::of_selection(&oversized), Origin::default());
    }

    /// The list is a help to recovery, never a reason for a transfer to fail.
    #[test]
    fn a_list_that_cannot_be_made_is_an_error_the_caller_can_pass_over() {
        let root = folder("refused");
        let not_a_folder = root.join("file");
        fs::write(&not_a_folder, b"x").unwrap();

        let refused = OpenList::begin(
            &not_a_folder,
            "task-6",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        );

        assert!(refused.is_err());
        fs::remove_dir_all(root).unwrap();
    }

    /// A pass of a task that left its list behind (a file it could not clean
    /// up) is followed by another pass of the same task: it goes on with the
    /// same list and loses none of its folders.
    #[test]
    fn a_later_pass_of_the_task_goes_on_with_the_list_it_left() {
        let root = folder("again");
        let first = OpenList::begin(
            &root,
            "task-7",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        first.enter(Path::new("/dest/one"));
        first.left_behind();
        first.end();

        let second = OpenList::begin(
            &root,
            "task-7",
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .unwrap();
        second.enter(Path::new("/dest/two"));

        let folders: Vec<String> = live_lines(&second)
            .iter()
            .filter_map(|line| line["folder"].as_str().map(str::to_string))
            .collect();
        assert_eq!(folders, vec!["/dest/one", "/dest/two"]);
        // The earlier pass ended; this one has not. Whichever is said last
        // counts, should this pass be cut short.
        let told: Vec<String> = live_lines(&second)
            .iter()
            .filter_map(|line| line["told"].as_str().map(str::to_string))
            .collect();
        assert_eq!(told, vec!["ended", "begun"]);
        second.end();
        assert!(!second.path().exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// The service names the folder for the lists once, and the passes of a
    /// transfer find the list of their task by its ID.
    #[test]
    fn a_started_list_is_found_by_its_task_until_it_is_finished() {
        let root = folder("registry");
        let task = crate::ids::generate_transfer_operation_id();
        assert!(of(&task).is_none());

        let started = start_in(
            Some(&root),
            &task,
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default(),
        )
        .expect("a list");
        assert!(Arc::ptr_eq(&of(&task).unwrap(), &started));

        finish(&task);

        assert!(of(&task).is_none());
        assert!(!started.path().exists());
        // With no folder for the lists there is no list, and nothing fails.
        assert!(start_in(
            None,
            &task,
            TaskKind::Copy,
            Path::new("/dest"),
            &Origin::default()
        )
        .is_none());
        fs::remove_dir_all(root).unwrap();
    }
}
