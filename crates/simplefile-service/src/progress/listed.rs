//! A copy into a folder that exists compares the two folders' listings.
//!
//! The scanner lists the destination folder once and settles each file from
//! the two lists: one that is already there costs no request of its own and
//! never reaches a worker, and one that is missing is copied without a look.
//! What a pass does and reports stays what it was: every test here that
//! compares an outcome runs the same tree once more with the comparison
//! switched off, which is the way it was before.

use super::parallel::scan_seams;
use super::tuning::{CheckMode, Policy};
use super::{transfer_with_policy_blocking, Request, TransferBatchError, TransferResult};
use simplefile_core::models::ProgressUpdate;
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};
use sumafile_transfer::ops::{Counter, Op};

const SIZE: usize = 4096;

/// `album` beside `out/album`: a folder and the folder it is copied into.
struct Tree {
    root: PathBuf,
}

impl Tree {
    fn new(name: &str) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_listed_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        fs::create_dir_all(root.join("album")).unwrap();
        fs::create_dir_all(root.join("out").join("album")).unwrap();
        Self { root }
    }

    /// Ten files at the source; at the destination the first eight as they
    /// are, the ninth changed since (the same length, other bytes, a later
    /// time) and not the tenth.
    fn mixed(name: &str) -> Self {
        let tree = Self::new(name);
        for index in 0..10u8 {
            tree.source(index, index, at(0));
            match index {
                0..=7 => tree.there(index, index, at(0)),
                8 => tree.there(index, 99, at(60)),
                _ => {}
            }
        }
        tree
    }

    /// `count` files, each at both sides and the same.
    fn all_there(name: &str, count: u8) -> Self {
        let tree = Self::new(name);
        for index in 0..count {
            tree.source(index, index, at(0));
            tree.there(index, index, at(0));
        }
        tree
    }

    fn source_folder(&self) -> PathBuf {
        self.root.join("album")
    }

    fn there_folder(&self) -> PathBuf {
        self.root.join("out").join("album")
    }

    fn source(&self, index: u8, byte: u8, modified: SystemTime) {
        write(
            &self.source_folder().join(format!("{index}.bin")),
            byte,
            modified,
        );
    }

    fn there(&self, index: u8, byte: u8, modified: SystemTime) {
        write(
            &self.there_folder().join(format!("{index}.bin")),
            byte,
            modified,
        );
    }

    fn transfer(&self, operation: &'static str, answer: &str, policy: Policy) -> Outcome {
        let seen = Mutex::new(Vec::<ProgressUpdate>::new());
        let result = transfer_with_policy_blocking(
            operation,
            Request::Selection {
                sources: vec![self.source_folder().to_string_lossy().into_owned()],
                conflict_action: answer.into(),
            },
            self.root.join("out").to_string_lossy().into_owned(),
            super::generate_transfer_operation_id(),
            Arc::new(AtomicBool::new(false)),
            &|update| seen.lock().unwrap().push(update),
            &|_| {},
            &move || policy.clone(),
        );
        let updates = seen.into_inner().unwrap();
        let last = updates.last().expect("a pass reports");
        Outcome {
            result: self.told(&result),
            readout: (
                last.current,
                last.total,
                last.current_files,
                last.total_files,
            ),
            status: last.status.clone(),
            source: files_of(&self.source_folder()),
            there: files_of(&self.there_folder()),
        }
    }

    /// The pass's answer as text, with this tree's own folder and the pass's
    /// own ID taken out, so that two trees can be compared.
    fn told(&self, result: &Result<Vec<TransferResult>, TransferBatchError>) -> String {
        told(&self.root, result)
    }

    /// Runs the pass, and answers the destinations of the files it says it
    /// kept to be continued.
    fn told_kept(&self, operation: &'static str, answer: &str) -> Vec<String> {
        let result = transfer_with_policy_blocking(
            operation,
            Request::Selection {
                sources: vec![self.source_folder().to_string_lossy().into_owned()],
                conflict_action: answer.into(),
            },
            self.root.join("out").to_string_lossy().into_owned(),
            super::generate_transfer_operation_id(),
            Arc::new(AtomicBool::new(false)),
            &|_| {},
            &|_| {},
            &Policy::default,
        );
        match result {
            Ok(_) => Vec::new(),
            Err(error) => error
                .outcome
                .kept_files
                .iter()
                .map(|kept| kept.destination.clone())
                .collect(),
        }
    }
}

/// A pass's answer as text, with `root` and the pass's own ID taken out, so
/// that the answers of two folders can be compared.
pub(super) fn told(
    root: &Path,
    result: &Result<Vec<TransferResult>, TransferBatchError>,
) -> String {
    // A comparison across two independent directory trees must ignore the actual file
    // IDs and timestamps. Check alignment before normalizing those machine-local values.
    fn normalize(results: &mut [TransferResult]) {
        for result in results {
            result.revision = None;
            if let Some(changes) = &mut result.changes {
                #[cfg(windows)]
                assert_eq!(changes.revisions.len(), changes.files.len());
                #[cfg(windows)]
                assert_eq!(
                    changes.directory_revisions.len(),
                    changes.created_dirs.len()
                );
                changes.directory_revisions.clear();
                changes.revisions.clear();
                changes.files.sort();
                changes.created_dirs.sort();
                changes.removed_source_dirs.sort();
            }
        }
    }
    let text = match result {
        Ok(results) => {
            let mut results = results.clone();
            normalize(&mut results);
            format!("ok {}", serde_json::to_string(&results).unwrap())
        }
        Err(error) => {
            let mut outcome = (*error.outcome).clone();
            outcome.operation_id.clear();
            normalize(&mut outcome.committed);
            outcome
                .failed
                .sort_by(|a, b| a.destination.cmp(&b.destination));
            // A pass names the failure that came in first, and which of
            // two files that is, is the workers' timing.
            let named = outcome
                .failed
                .iter()
                .find(|failure| failure.error == error.message)
                .and(outcome.failed.first())
                .map_or(&error.message, |failure| &failure.error);
            format!("err {} {}", named, serde_json::to_string(&outcome).unwrap())
        }
    };
    // The folder is named twice: as JSON writes it, with each `\` of a
    // Windows path doubled, and as an error's text names it.
    let plain = root.to_string_lossy();
    let written = serde_json::to_string(&plain).unwrap();
    text.replace(written.trim_matches('"'), "ROOT")
        .replace(&*plain, "ROOT")
}

impl Drop for Tree {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

/// What a pass told and left.
#[derive(Debug, PartialEq, Eq)]
struct Outcome {
    result: String,
    /// Bytes done and in all, files done and in all, of the last update.
    readout: (u64, u64, u64, u64),
    status: String,
    source: BTreeMap<String, Vec<u8>>,
    there: BTreeMap<String, Vec<u8>>,
}

pub(super) fn at(seconds: u64) -> SystemTime {
    SystemTime::UNIX_EPOCH + Duration::from_secs(1_750_000_000 + seconds)
}

pub(super) fn write(path: &Path, byte: u8, modified: SystemTime) {
    fs::write(path, vec![byte; SIZE]).unwrap();
    fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(modified)
        .unwrap();
}

/// The files of a folder by name, without what SumaFile keeps for itself.
pub(super) fn files_of(folder: &Path) -> BTreeMap<String, Vec<u8>> {
    let Ok(entries) = fs::read_dir(folder) else {
        return BTreeMap::new();
    };
    entries
        .map(|entry| entry.unwrap())
        .filter(|entry| entry.file_type().unwrap().is_file())
        .map(|entry| {
            (
                entry.file_name().to_string_lossy().into_owned(),
                fs::read(entry.path()).unwrap(),
            )
        })
        .filter(|(name, _)| !name.starts_with('.'))
        .collect()
}

fn checked_by(check_mode: CheckMode) -> Policy {
    Policy {
        check_mode,
        ..Policy::default()
    }
}

/// The requests a pass makes below the source folder and below the
/// destination folder.
fn requests(tree: &Tree, answer: &str, policy: Policy) -> ([u64; 2], [u64; 2]) {
    let source = Counter::under(&tree.source_folder());
    let there = Counter::under(&tree.there_folder());
    tree.transfer("copy", answer, policy);
    let (source, there) = (source.counts(), there.counts());
    (
        [source.get(Op::Stat), source.get(Op::List)],
        [there.get(Op::Stat), there.get(Op::List)],
    )
}

const ANSWERS: [&str; 6] = [
    "error",
    "skip",
    "replace",
    "keep_both",
    "replace_different",
    "replace_older",
];

/// Twenty files that are already there cost no look and no listing more than
/// a folder that holds none: the two listings answer for all of them. Before,
/// each of them was asked about by its path, at the destination and at the
/// source.
#[test]
fn files_that_are_there_cost_no_more_than_none() {
    for (answer, check) in [
        ("error", CheckMode::SizeAndModTime),
        ("error", CheckMode::SizeOnly),
        ("skip", CheckMode::SizeAndModTime),
        ("skip", CheckMode::Checksum),
        ("replace_different", CheckMode::SizeAndModTime),
        ("replace_different", CheckMode::SizeOnly),
        ("replace_older", CheckMode::SizeAndModTime),
        ("replace_older", CheckMode::Checksum),
    ] {
        let none = requests(&Tree::all_there("none", 0), answer, checked_by(check));
        let twenty = requests(&Tree::all_there("twenty", 20), answer, checked_by(check));
        assert_eq!(
            twenty, none,
            "{answer} by {check:?}: [looks, listings] at the source and at the destination"
        );
    }
}

/// Each side is listed once. The destination's listing also says whether an
/// interrupted transfer left a record in the folder: the search for those
/// names, which every folder that was there used to get, is made only when
/// the listing shows one.
#[test]
fn each_side_is_listed_once() {
    let (source, there) = requests(&Tree::all_there("once", 20), "error", Policy::default());
    assert_eq!(source[1], 1, "listings of the source folder");
    assert_eq!(there[1], 1, "the one listing");
}

/// A folder in which an interrupted transfer left a record is searched for
/// what that transfer left, as it always was, before anything is compared:
/// its listing, the search, and its listing once more, as the search left
/// the folder.
#[test]
fn a_folder_with_a_record_is_still_searched_for_what_was_left() {
    let tree = Tree::all_there("record", 3);
    // A record that names nothing, of a pass that stopped right after it
    // had created it two days ago: the search clears it away.
    let record = tree
        .there_folder()
        .join(".9.bin.0123456789abcdef.sumafile-partial.state");
    fs::write(&record, b"").unwrap();
    fs::File::options()
        .write(true)
        .open(&record)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(2 * 24 * 60 * 60))
        .unwrap();
    let there = Counter::under(&tree.there_folder());

    let outcome = tree.transfer("copy", "skip", Policy::default());

    assert_eq!(outcome.status, "completed");
    assert!(!record.exists(), "the search was not made");
    assert_eq!(there.counts().get(Op::List), 3);
}

/// A move within one volume with nothing decided renames each file, and the
/// rename refuses a name that is taken: nothing is asked about a file before
/// it. The destination's listing would save nothing, and is not made.
#[test]
fn a_move_within_a_volume_with_nothing_decided_does_not_list_the_destination() {
    let tree = Tree::mixed("renamed");
    let there = Counter::under(&tree.there_folder());
    tree.transfer("move", "error", Policy::default());
    assert_eq!(
        there.counts().get(Op::List),
        1,
        "the search for what an interrupted transfer left"
    );

    // Under an answer a file that is missing is asked about before it is
    // renamed: the listing answers for all of them at once.
    let tree = Tree::mixed("renamed_rule");
    let there = Counter::under(&tree.there_folder());
    tree.transfer("move", "skip", Policy::default());
    assert_eq!(there.counts().get(Op::List), 1, "the one listing");
}

/// A folder with a folder in it, at both ends, and a folder only the source
/// has: `album/old` beside `out/album/old`, and `album/new`.
fn nested(name: &str) -> Tree {
    let tree = Tree::all_there(name, 2);
    for (folder, there) in [("old", true), ("new", false)] {
        fs::create_dir_all(tree.source_folder().join(folder)).unwrap();
        write(&tree.source_folder().join(folder).join("x.bin"), 7, at(0));
        if there {
            fs::create_dir_all(tree.there_folder().join(folder)).unwrap();
            write(&tree.there_folder().join(folder).join("x.bin"), 7, at(0));
        }
    }
    tree
}

/// The listing of a folder says which of its folders are there. One that is
/// there is not asked for before it is listed, and one that is not is
/// created without a look: only the selected folder itself, which nothing
/// has listed, is asked for.
#[test]
fn a_folder_the_listing_above_it_answers_for_is_not_asked_for() {
    let tree = nested("answered");
    fs::create_dir_all(tree.source_folder().join("empty")).unwrap();
    let all = Counter::under(&tree.there_folder());
    let old = Counter::under(&tree.there_folder().join("old"));
    let new = Counter::under(&tree.there_folder().join("new"));
    let empty = Counter::under(&tree.there_folder().join("empty"));

    let outcome = tree.transfer("copy", "error", Policy::default());

    assert_eq!(outcome.status, "completed");
    for folder in ["old", "new"] {
        assert_eq!(
            files_of(&tree.there_folder().join(folder)),
            files_of(&tree.source_folder().join(folder)),
            "{folder}"
        );
    }
    assert!(tree.there_folder().join("empty").is_dir());
    let (all, old, new, empty) = (all.counts(), old.counts(), new.counts(), empty.counts());
    assert_eq!(
        (old.get(Op::Stat), old.get(Op::List)),
        (0, 1),
        "a folder the listing shows is listed, and not asked for first"
    );
    assert_eq!(
        (
            empty.get(Op::CreateDir),
            empty.get(Op::Stat),
            empty.get(Op::List)
        ),
        (1, 0, 0),
        "a folder the listing does not show is created without a look"
    );
    assert_eq!((new.get(Op::CreateDir), new.get(Op::List)), (1, 0));
    // What is looked at below `new` is the file that is copied into it.
    assert_eq!(
        all.get(Op::Stat) - new.get(Op::Stat),
        1,
        "the selected folder"
    );
}

/// What the listing above said of a folder may be out of date when the
/// folder's turn comes. One that went since is made again, and one that
/// came since is merged into, as if the listing had not spoken.
#[test]
fn a_folder_that_changed_after_the_listing_above_it_is_asked_for() {
    for answer in ["error", "skip", "replace_different"] {
        let tree = nested("changed");
        let (gone, came) = (
            tree.there_folder().join("old"),
            tree.there_folder().join("new"),
        );
        let _hook = scan_seams::after_listing(&tree.there_folder(), move || {
            let _ = fs::remove_dir_all(&gone);
            fs::create_dir_all(&came).unwrap();
            write(&came.join("other.bin"), 3, at(0));
        });

        let outcome = tree.transfer("copy", answer, Policy::default());

        assert_eq!(outcome.status, "completed", "{answer}: {}", outcome.result);
        assert_eq!(
            files_of(&tree.there_folder().join("old")),
            files_of(&tree.source_folder().join("old")),
            "{answer}: the folder that went is there again"
        );
        let merged = files_of(&tree.there_folder().join("new"));
        assert_eq!(merged.len(), 2, "{answer}: {:?}", merged.keys());
    }
}

#[test]
fn a_file_claiming_a_child_directory_name_during_the_scan_is_never_replaced() {
    let tree = nested("claimed_child");
    let claimed = tree.there_folder().join("new");
    let incoming = tree.source_folder().join("new").join("x.bin");
    let _hook = scan_seams::after_listing(&tree.there_folder(), move || {
        fs::write(&claimed, b"someone else's file").unwrap();
    });

    let outcome = tree.transfer("copy", "replace", Policy::default());

    assert!(outcome.result.contains("conflict"), "{}", outcome.result);
    assert_eq!(
        fs::read(tree.there_folder().join("new")).unwrap(),
        b"someone else's file"
    );
    assert_eq!(fs::read(incoming).unwrap(), vec![7; SIZE]);
}

#[test]
fn a_changed_source_child_is_compared_against_the_listed_destination() {
    let tree = nested("changed_source_child");
    let source = tree.source_folder().join("old").join("x.bin");
    let _hook = scan_seams::after_listing(&tree.there_folder().join("old"), move || {
        write(&source, 42, at(60));
    });

    let outcome = tree.transfer("copy", "replace_different", Policy::default());

    assert_eq!(outcome.status, "completed", "{}", outcome.result);
    for folder in ["old", "new"] {
        assert_eq!(
            files_of(&tree.there_folder().join(folder)),
            files_of(&tree.source_folder().join(folder)),
        );
    }
    assert_eq!(
        fs::read(tree.there_folder().join("old").join("x.bin")).unwrap(),
        vec![42; SIZE]
    );
}

/// What a pass does and tells is what it was, under every answer.
#[test]
fn the_outcome_is_what_it_was() {
    for operation in ["copy", "move"] {
        for answer in ANSWERS {
            let before = {
                let tree = Tree::mixed("before");
                let _off = scan_seams::compare_off(&tree.root);
                tree.transfer(operation, answer, Policy::default())
            };
            let now = Tree::mixed("now").transfer(operation, answer, Policy::default());
            assert_eq!(now, before, "{operation} with {answer}");
        }
    }
}

/// With Checksum, whether two files are the same is found by reading them,
/// as before: the listings do not settle it.
#[test]
fn checksum_still_reads_the_files() {
    let before = {
        let tree = Tree::mixed("checksum_before");
        let _off = scan_seams::compare_off(&tree.root);
        tree.transfer("copy", "error", checked_by(CheckMode::Checksum))
    };
    let tree = Tree::mixed("checksum_now");
    let looks = Counter::under(&tree.there_folder());
    let now = tree.transfer("copy", "error", checked_by(CheckMode::Checksum));
    assert_eq!(now, before);
    assert!(
        looks.counts().get(Op::Stat) >= 9,
        "the files that are there did not reach a worker"
    );
}

/// A destination folder that is there and cannot be listed leaves its files
/// to be asked about one by one, as before.
#[test]
fn a_destination_that_cannot_be_listed_is_asked_file_by_file() {
    let before = {
        let tree = Tree::mixed("unlisted_before");
        let _off = scan_seams::compare_off(&tree.root);
        tree.transfer("copy", "error", Policy::default())
    };
    let tree = Tree::mixed("unlisted_now");
    let _fails = scan_seams::listing_fails(&tree.there_folder());
    let looks = Counter::under(&tree.there_folder());
    let now = tree.transfer("copy", "error", Policy::default());
    assert_eq!(now, before);
    assert!(
        looks.counts().get(Op::Stat) >= 9,
        "the files were not asked about by their paths"
    );
}

/// The looks a pass makes below the destination folder.
fn looks(tree: &Tree, answer: &str, policy: Policy) -> u64 {
    let there = Counter::under(&tree.there_folder());
    tree.transfer("copy", answer, policy);
    there.counts().get(Op::Stat)
}

/// Ten files at the source and none at the destination. `made` says whether
/// the destination folder is there before the pass.
fn nothing_there(name: &str, made: bool) -> Tree {
    let tree = Tree::new(name);
    for index in 0..10u8 {
        tree.source(index, index, at(0));
    }
    if !made {
        fs::remove_dir(tree.there_folder()).unwrap();
    }
    tree
}

/// A file that is missing is copied without a look, whatever the answer for
/// files that are there: its folder's listing said that nothing has its
/// name. It costs what a file costs in a folder the pass creates with
/// nothing decided, which never asked.
#[test]
fn a_missing_file_costs_what_a_file_in_a_new_folder_costs() {
    let in_a_new_folder = looks(&nothing_there("new", false), "error", Policy::default());
    // Not Keep both: it gives the selected folder a name of its own, a
    // folder the pass creates, which the next test asks about.
    for answer in ANSWERS.into_iter().filter(|answer| *answer != "keep_both") {
        assert_eq!(
            looks(&nothing_there("missing", true), answer, Policy::default()),
            in_a_new_folder,
            "{answer}: looks below a destination folder that was there and held nothing"
        );
    }
}

/// In a folder the pass creates nothing can have a file's name. A rule, Skip,
/// Replace and Keep both looked all the same.
#[test]
fn an_answer_into_a_new_folder_looks_at_no_file() {
    let nothing_decided = looks(&nothing_there("new", false), "error", Policy::default());
    for answer in ANSWERS {
        assert_eq!(
            looks(&nothing_there("answered", false), answer, Policy::default()),
            nothing_decided,
            "{answer}: looks below a destination folder the pass created"
        );
    }
}

/// The mark is a hint. A file somebody put at the destination after its
/// folder was listed is found by the rename that gives the copy its name,
/// and the file then ends as it would have with that file there from the
/// start.
#[test]
fn a_name_taken_after_the_listing_ends_as_it_did() {
    for operation in ["copy", "move"] {
        // Not Keep both: it gives the selected folder a name of its own, and
        // nothing is merged into the folder that is there.
        for answer in ANSWERS.into_iter().filter(|answer| *answer != "keep_both") {
            // A move within one volume with nothing decided lists no
            // destination: there is no listing to come after.
            if operation == "move" && answer == "error" {
                continue;
            }
            let before = {
                let tree = Tree::mixed("taken_before");
                tree.there(9, 77, at(30));
                let _off = scan_seams::compare_off(&tree.root);
                tree.transfer(operation, answer, Policy::default())
            };
            let tree = Tree::mixed("taken_now");
            let late = tree.there_folder().join("9.bin");
            let _hook = scan_seams::after_listing(&tree.there_folder(), move || {
                write(&late, 77, at(30));
            });
            let mut now = tree.transfer(operation, answer, Policy::default());
            // The copy that was refused its name had written the file. With
            // no answer for it the file then fails, and what a failed file
            // wrote stays in the count, as it always did, so that the
            // readout never goes back.
            let refused = now.readout.0.saturating_sub(before.readout.0);
            assert!(
                refused == 0 || (answer == "error" && refused == SIZE as u64),
                "{operation} with {answer}: {refused} bytes more than before"
            );
            now.readout.0 = before.readout.0;
            assert_eq!(now, before, "{operation} with {answer}");
        }
    }
}

/// A folder's list is taken when its turn at the destination comes, and its
/// turn at the source can come much later: while the copy does not keep up,
/// no listing of the source ends, and none begins. A list that waited is
/// read again, so that a file somebody took away meanwhile is copied, and
/// not counted as one that is there.
#[test]
fn a_list_that_waited_for_the_source_is_read_again() {
    let tree = Tree::all_there("waited", 3);
    let gone = tree.there_folder().join("1.bin");
    let _hook = scan_seams::after_listing(&tree.there_folder(), move || {
        let _ = fs::remove_file(&gone);
    });
    let _waited = scan_seams::waited(&tree.root);
    let there = Counter::under(&tree.there_folder());

    let outcome = tree.transfer("copy", "skip", Policy::default());

    assert_eq!(outcome.there, outcome.source);
    assert_eq!(there.counts().get(Op::List), 2, "the folder listed twice");
}

/// A large file that is refused its name is kept, and the next try at it is
/// a rename. One whose name was taken since its folder was listed is tried
/// again at once, by the answer in force. An answer that leaves the file that
/// took the name finishes nothing: what was kept of the copy goes with it,
/// and does not wait a week for the clean-up. With no answer the file fails,
/// and the pass tells of what is kept, as it does of every kept file: the
/// answer the user then gives finishes it.
#[test]
fn a_large_file_whose_name_was_taken_is_not_left_untold() {
    for operation in ["copy", "move"] {
        for answer in ANSWERS.into_iter().filter(|answer| *answer != "keep_both") {
            let tree = Tree::mixed("taken_large");
            // Every file of this tree is large: it is kept from its first
            // kilobyte.
            super::execute::test_faults::resumable_under(&tree.root.join("out"), 1024, 1024);
            let late = tree.there_folder().join("9.bin");
            let planted = late.clone();
            let _hook = scan_seams::after_listing(&tree.there_folder(), move || {
                write(&planted, 77, at(30));
            });

            let told = tree.told_kept(operation, answer);

            let kept: Vec<_> =
                sumafile_transfer::journal::kept_files(&tree.there_folder(), SystemTime::now())
                    .into_iter()
                    .map(|kept| kept.destination)
                    .collect();
            let hidden = fs::read_dir(tree.there_folder())
                .unwrap()
                .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
                .filter(|name| !name.ends_with(".bin"))
                .count();
            if answer == "error" {
                // A move within one volume is a rename: it writes no copy
                // that could be kept.
                let copied = if operation == "copy" {
                    vec![late.clone()]
                } else {
                    Vec::new()
                };
                assert_eq!(kept, copied, "{operation} with {answer}");
                let kept: Vec<_> = kept
                    .iter()
                    .map(|kept| kept.to_string_lossy().into_owned())
                    .collect();
                assert_eq!(told, kept, "{operation} with {answer}");
            } else {
                assert!(kept.is_empty(), "{operation} with {answer}: {kept:?}");
                assert!(told.is_empty(), "{operation} with {answer}: {told:?}");
                assert_eq!(hidden, 0, "{operation} with {answer}");
            }
        }
    }
}

/// A drive that takes `PHOTO.BIN` and `photo.bin` for one name holds the file
/// under another spelling than the source's. The listing cannot say what the
/// drive will do with it, so the worker asks the drive, as it did.
#[cfg(windows)]
#[test]
fn a_name_in_another_spelling_ends_as_it_did() {
    let build = |name: &str| {
        let tree = Tree::new(name);
        write(&tree.source_folder().join("PHOTO.BIN"), 1, at(0));
        write(&tree.there_folder().join("photo.bin"), 2, at(30));
        tree
    };
    // Not Keep both: it gives the selected folder a name of its own.
    for answer in ANSWERS.into_iter().filter(|answer| *answer != "keep_both") {
        let before = {
            let tree = build("spelling_before");
            let _off = scan_seams::compare_off(&tree.root);
            tree.transfer("copy", answer, Policy::default())
        };
        let now = build("spelling_now").transfer("copy", answer, Policy::default());
        assert_eq!(now, before, "{answer}");
    }
}

/// Written directly, a file has no rename that could refuse a taken name:
/// the worker asks first, as it did.
#[test]
fn writing_directly_still_asks() {
    let directly = || Policy {
        inplace: true,
        ..Policy::default()
    };
    for answer in ANSWERS {
        let before = {
            let tree = Tree::mixed("directly_before");
            let _off = scan_seams::compare_off(&tree.root);
            tree.transfer("copy", answer, directly())
        };
        let now = Tree::mixed("directly_now").transfer("copy", answer, directly());
        assert_eq!(now, before, "{answer}");
    }
    assert!(
        looks(&nothing_there("directly", true), "error", directly()) >= 10,
        "a file written directly was not asked about first"
    );
}
