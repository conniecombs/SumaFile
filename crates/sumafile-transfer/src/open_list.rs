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
//! once a second, so a power loss can lose the folders of the last second.
//! Nothing is lost by that: what is left in such a folder is recovered by
//! the next transfer into it, as it always was.

use crate::ops::{crash_point, Op};
use serde::Serialize;
use std::collections::{HashMap, HashSet};
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, PoisonError, RwLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// What a list file is called after its task's ID.
pub const LIST_EXTENSION: &str = "open";
/// A selection or a list of items longer than this is not written into the
/// list; see [`Origin`].
pub const MOST_ORIGINS: usize = 200;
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
/// the source a leftover file came from. Kept only for a short list.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Origin {
    pub sources: Vec<String>,
    pub pairs: Vec<(String, String)>,
}

impl Origin {
    /// The selected sources, when there are at most [`MOST_ORIGINS`].
    pub fn of_selection(sources: &[String]) -> Self {
        if sources.len() > MOST_ORIGINS {
            return Self::default();
        }
        Self {
            sources: sources.to_vec(),
            pairs: Vec::new(),
        }
    }

    /// Each item's source and destination, when there are at most
    /// [`MOST_ORIGINS`].
    pub fn of_items(pairs: &[(String, String)]) -> Self {
        if pairs.len() > MOST_ORIGINS {
            return Self::default();
        }
        Self {
            sources: Vec::new(),
            pairs: pairs.to_vec(),
        }
    }
}

#[derive(Serialize)]
struct FirstLine<'a> {
    version: u32,
    task: &'a str,
    kind: &'a str,
    destination: String,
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
    entered: HashSet<String>,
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
        let mut file = OpenOptions::new()
            .create(true)
            .append(true)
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
        if !taken_up {
            let first = FirstLine {
                version: 1,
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
                entered: HashSet::new(),
                flushed: Instant::now(),
                unflushed: false,
                broken: false,
            }),
            left_behind: AtomicBool::new(false),
        }))
    }

    /// Where the list is.
    pub fn path(&self) -> &Path {
        &self.path
    }

    /// Says that the transfer is about to create something in `folder`. A
    /// folder is written once, spelled as it is given. A list that cannot be
    /// written is a warning, never a failed transfer.
    pub fn enter(&self, folder: &Path) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        let name = folder.to_string_lossy().into_owned();
        if open.broken || open.entered.contains(&name) {
            return;
        }
        let Ok(mut line) = serde_json::to_vec(&FolderLine {
            folder: name.clone(),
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
                open.entered.insert(name);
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

    /// Whether [`Self::left_behind`] was called.
    pub fn leaves_something(&self) -> bool {
        self.left_behind.load(Ordering::Relaxed)
    }

    /// The transfer has ended. The list is deleted, unless something was
    /// left behind: then it is flushed and let go.
    pub fn end(&self) {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(file) = open.file.take() else {
            return;
        };
        if self.leaves_something() {
            if open.unflushed {
                crash_point(Op::Flush, &self.path);
                let _ = file.sync_all();
            }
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

fn start_in(
    directory: Option<&Path>,
    task: &str,
    kind: TaskKind,
    destination: &Path,
    origin: &Origin,
) -> Option<Arc<OpenList>> {
    let list = match OpenList::begin(directory?, task, kind, destination, origin) {
        Ok(list) => list,
        Err(error) => {
            log::warn!("{error}");
            return None;
        }
    };
    RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .get_or_insert_with(HashMap::new)
        .insert(task.to_string(), list.clone());
    Some(list)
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
        let folder = std::env::temp_dir().join(format!(
            "sumafile_open_list_{name}_{}",
            crate::ids::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    fn lines(path: &Path) -> Vec<serde_json::Value> {
        fs::read_to_string(path)
            .unwrap()
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect()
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
        // Read through a second handle while the task holds the list.
        let first = &lines(&path)[0];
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

        let folders: Vec<String> = lines(list.path())[1..]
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
        assert_eq!(lines(list.path()).len(), 10_001);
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
        assert_eq!(kept.len(), 2);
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

    /// What the task was asked to transfer lets recovery find the source of
    /// a file no record names. A selection of thousands is not worth a line
    /// of megabytes; recovery then keeps what it cannot place.
    #[test]
    fn more_than_two_hundred_sources_are_not_kept() {
        let few: Vec<String> = (0..200).map(|index| format!("/src/{index}")).collect();
        let many: Vec<String> = (0..201).map(|index| format!("/src/{index}")).collect();
        let pairs: Vec<(String, String)> = (0..201)
            .map(|index| (format!("/src/{index}"), format!("/dest/{index}")))
            .collect();

        assert_eq!(Origin::of_selection(&few).sources.len(), 200);
        assert_eq!(Origin::of_selection(&many), Origin::default());
        assert_eq!(Origin::of_items(&pairs[..200]).pairs.len(), 200);
        assert_eq!(Origin::of_items(&pairs), Origin::default());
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

        let folders: Vec<String> = lines(second.path())
            .iter()
            .filter_map(|line| line["folder"].as_str().map(str::to_string))
            .collect();
        assert_eq!(folders, vec!["/dest/one", "/dest/two"]);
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
