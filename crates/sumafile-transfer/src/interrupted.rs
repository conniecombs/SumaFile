//! Recovery at start: the folders of a transfer that did not end.
//!
//! A running transfer keeps a list of the folders it writes into
//! ([`crate::open_list`]) and deletes it when it ends. A list that is still
//! there, and that nobody holds, belongs to a transfer that was cut short: by
//! a crash, a kill, a power loss. [`recover_interrupted`] runs recovery in
//! each of its folders, as the next transfer into that folder would have, and
//! says what it did.

use crate::open_list::{TaskKind, LIST_EXTENSION};
use crate::ops::{crash_point, Op};
use serde::Deserialize;
use std::fs::{self, OpenOptions};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// A list whose folders stay out of reach is given up after this long.
const KEEP_A_LIST_FOR: Duration = Duration::from_secs(30 * 24 * 60 * 60);
/// No list is this large; a file that is, is not read.
const LIST_LIMIT: u64 = 64 * 1024 * 1024;

/// What recovery did, by the paths it acted on.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Report {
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
    /// Folders of interrupted transfers that could not be reached now.
    pub unreachable: usize,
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
    pub task: String,
    pub kind: TaskKind,
    pub destination: PathBuf,
    pub sources: Vec<String>,
    pub pairs: Vec<(String, String)>,
    /// Seconds since 1970.
    pub started: u64,
    /// In the order they were entered, each once.
    pub folders: Vec<PathBuf>,
}

#[derive(Deserialize)]
struct FirstLine {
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

#[derive(Deserialize)]
struct FolderLine {
    folder: String,
}

/// Reads a list. `None` when its first line is not a list's. A line that
/// cannot be read, as the last one after a power loss, is passed over.
pub(crate) fn parse(text: &str) -> Option<ParsedList> {
    let mut lines = text.lines();
    let first: FirstLine = serde_json::from_str(lines.next()?).ok()?;
    let mut folders: Vec<PathBuf> = Vec::new();
    for line in lines {
        let Ok(line) = serde_json::from_str::<FolderLine>(line) else {
            continue;
        };
        let folder = PathBuf::from(line.folder);
        if !folders.contains(&folder) {
            folders.push(folder);
        }
    }
    Some(ParsedList {
        task: first.task,
        kind: TaskKind::from_name(&first.kind)?,
        destination: PathBuf::from(first.destination),
        sources: first.sources,
        pairs: first.pairs,
        started: first.started,
        folders,
    })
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
    let now = now
        .duration_since(UNIX_EPOCH)
        .map_or(0, |since| since.as_secs());
    for path in entries.flatten().map(|entry| entry.path()) {
        if path.extension().and_then(|extension| extension.to_str()) != Some(LIST_EXTENSION) {
            continue;
        }
        // Held for as long as its folders are looked into, so that a later
        // pass of the same task, or another recovery, waits or passes it by.
        let Ok(mut file) = OpenOptions::new().read(true).write(true).open(&path) else {
            continue;
        };
        if file.try_lock().is_err() {
            continue;
        }
        let mut text = String::new();
        let read = (&mut file).take(LIST_LIMIT).read_to_string(&mut text);
        let list = read.ok().and_then(|_| parse(&text));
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
        let mut waiting = 0;
        for folder in &list.folders {
            match reach(folder) {
                Reach::Gone => {}
                Reach::Unreachable => waiting += 1,
                Reach::There => {
                    if let Err(error) = crate::journal::recover_directory_into(folder, &mut report)
                    {
                        log::warn!(
                            "Recovery of an interrupted transfer's folder failed [{}]: {error}",
                            folder.display()
                        );
                        waiting += 1;
                    }
                }
            }
        }
        report.unreachable += waiting;
        if waiting == 0 {
            remove(file);
        }
    }
    report
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::journal::{FolderRecords, StagingLease};
    use crate::open_list::{OpenList, Origin};
    use std::io::Write;

    fn root(name: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!(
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
        assert_eq!(report.unreachable, 0);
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
    /// be done now, and the list waits for the next start.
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
        assert_eq!(report.unreachable, 1);
        assert!(list.exists(), "the list waits for the folder");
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
        assert_eq!(soon.unreachable, 1);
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
        let text = fs::read_to_string(list.path()).unwrap();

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

    /// With no folder of lists there is nothing to do, and that is no error.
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
