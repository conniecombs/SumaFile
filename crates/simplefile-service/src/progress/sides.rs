//! The folders a pass reads at once at each side, and the selected folders,
//! which the scanners make ready as they make ready every other folder.

use super::listed::{at, files_of, told, write};
use super::parallel::{scan_seams, TuningUpdate};
use super::scan::Side;
use super::tuning::{Mode, Policy};
use super::{transfer_with_policy_blocking, Request, TransferBatchError, TransferResult};
use simplefile_core::models::ProgressUpdate;
use std::fs;
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use sumafile_transfer::ops::{Counter, Op};

/// Folders `src/f00`, `src/f01`, … with one file each, selected together and
/// copied into `out`.
struct Selection {
    root: PathBuf,
    folders: usize,
}

impl Selection {
    fn new(name: &str, folders: usize) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_sides_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        fs::create_dir_all(root.join("out")).unwrap();
        for index in 0..folders {
            let folder = root.join("src").join(format!("f{index:02}"));
            fs::create_dir_all(&folder).unwrap();
            write(&folder.join("a.bin"), index as u8, at(0));
        }
        Self { root, folders }
    }

    fn there(&self, index: usize) -> PathBuf {
        self.root.join("out").join(format!("f{index:02}"))
    }

    fn transfer(&self, policy: Policy) -> Result<Vec<TransferResult>, TransferBatchError> {
        self.transfer_telling(policy, Arc::new(AtomicBool::new(false)), &|_| {})
    }

    /// The same, with the flag that cancels the pass and what it reports.
    fn transfer_telling(
        &self,
        policy: Policy,
        cancel: Arc<AtomicBool>,
        progress: &(dyn Fn(ProgressUpdate) + Sync),
    ) -> Result<Vec<TransferResult>, TransferBatchError> {
        self.transfer_saying(policy, cancel, progress, &|_| {})
    }

    /// The same, with what the pass says of its tuning.
    fn transfer_saying(
        &self,
        policy: Policy,
        cancel: Arc<AtomicBool>,
        progress: &(dyn Fn(ProgressUpdate) + Sync),
        tuning: &(dyn Fn(TuningUpdate) + Sync),
    ) -> Result<Vec<TransferResult>, TransferBatchError> {
        transfer_with_policy_blocking(
            "copy",
            Request::Selection {
                sources: (0..self.folders)
                    .map(|index| {
                        self.root
                            .join("src")
                            .join(format!("f{index:02}"))
                            .to_string_lossy()
                            .into_owned()
                    })
                    .collect(),
                conflict_action: "error".into(),
            },
            self.root.join("out").to_string_lossy().into_owned(),
            super::generate_transfer_operation_id(),
            cancel,
            progress,
            tuning,
            &move || policy.clone(),
        )
    }
}

impl Drop for Selection {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

/// A pass's answer with `/` between the parts of a path, whatever the
/// system writes there.
fn said(selection: &Selection, result: &Result<Vec<TransferResult>, TransferBatchError>) -> String {
    told(&selection.root, result)
        .replace("\\\\", "/")
        .replace('\\', "/")
}

/// A selected folder that cannot be made ready is reported by itself, and
/// the folders selected with it are copied: one whose name a file has at the
/// destination, one that cannot be created, one that is new and one that is
/// there.
#[test]
fn a_selected_folder_that_cannot_be_made_ready_is_reported_and_the_others_are_copied() {
    let selection = Selection::new("not_ready", 4);
    fs::write(selection.there(1), b"a file").unwrap();
    let _refused = scan_seams::creating_fails(&selection.there(2));
    fs::create_dir(selection.there(3)).unwrap();

    let result = selection.transfer(Policy::default());

    assert_eq!(
        said(&selection, &result),
        concat!(
            "err CONFLICT: destination exists with a different type: ROOT/out/f01 ",
            r#"{"operation_id":"","status":"failed","committed":["#,
            r#"{"source":"ROOT/src/f00","destination":"ROOT/out/f00","#,
            r#""changes":{"files":["a.bin"],"created_dirs":[""],"removed_source_dirs":[]}},"#,
            r#"{"source":"ROOT/src/f03","destination":"ROOT/out/f03","#,
            r#""changes":{"files":["a.bin"],"created_dirs":[],"removed_source_dirs":[]}}],"#,
            r#""skipped":[],"failed":["#,
            r#"{"source":"ROOT/src/f01","destination":"ROOT/out/f01","kind":"conflict","#,
            r#""error":"CONFLICT: destination exists with a different type: ROOT/out/f01"},"#,
            r#"{"source":"ROOT/src/f02","destination":"ROOT/out/f02","kind":"error","#,
            r#""error":"Create destination directory [ROOT/out/f02]: permission denied"}],"#,
            r#""pending":[]}"#
        )
    );
    assert!(files_of(&selection.there(0)).contains_key("a.bin"));
    assert!(files_of(&selection.there(3)).contains_key("a.bin"));
    assert!(selection.there(1).is_file());
    assert!(!selection.there(2).exists());
}

/// How many folders were being read at once, at each side and in all.
#[derive(Default)]
struct AtOnce {
    now: [AtomicUsize; 2],
    most: [AtomicUsize; 2],
    most_together: AtomicUsize,
}

impl AtOnce {
    /// Counts the folders below `root` as they are read, and holds each for
    /// a moment so that those read at the same time are seen together.
    fn watching(root: &Path) -> (Arc<Self>, scan_seams::Visits) {
        let seen = Arc::new(Self::default());
        let counting = seen.clone();
        let hook = scan_seams::on_visit(root, move |side, _| {
            let side = usize::from(side == Side::Destination);
            let here = counting.now[side].fetch_add(1, Ordering::SeqCst) + 1;
            counting.most[side].fetch_max(here, Ordering::SeqCst);
            let together = here + counting.now[1 - side].load(Ordering::SeqCst);
            counting.most_together.fetch_max(together, Ordering::SeqCst);
            std::thread::sleep(Duration::from_millis(15));
            counting.now[side].fetch_sub(1, Ordering::SeqCst);
        });
        (seen, hook)
    }

    fn most(&self, side: Side) -> usize {
        self.most[usize::from(side == Side::Destination)].load(Ordering::SeqCst)
    }
}

/// One selected folder `src/f00` with `folders` folders in it, each with one
/// file, and all of them at the destination already.
fn one_folder_of(name: &str, folders: usize) -> Selection {
    let selection = Selection::new(name, 1);
    for index in 0..folders {
        let folder = format!("s{index:02}");
        let source = selection.root.join("src").join("f00").join(&folder);
        fs::create_dir_all(&source).unwrap();
        write(&source.join("a.bin"), index as u8, at(0));
        fs::create_dir_all(selection.there(0).join(&folder)).unwrap();
    }
    selection
}

fn custom(checkers: usize, source: usize, destination: usize) -> Policy {
    Policy {
        mode: Mode::Manual,
        checkers,
        checkers_source: source,
        checkers_destination: destination,
        ..Policy::default()
    }
}

/// In Custom each side has its number: no more folders are listed at the
/// source at once, and no more are made ready and listed at the destination.
#[test]
fn each_side_reads_no_more_folders_at_once_than_its_number() {
    let selection = one_folder_of("numbers", 24);
    let (seen, _hook) = AtOnce::watching(&selection.root);

    selection
        .transfer(custom(8, 2, 3))
        .expect("the copy succeeds");

    assert_eq!(seen.most(Side::Source), 2, "at the source");
    assert_eq!(seen.most(Side::Destination), 3, "at the destination");
}

/// The number is a side's own: with two for each, two folders are listed at
/// the source while two others are made ready at the destination. One
/// number used to be for both together.
#[test]
fn the_two_sides_are_read_at_the_same_time() {
    let selection = one_folder_of("together", 24);
    let (seen, _hook) = AtOnce::watching(&selection.root);

    selection
        .transfer(custom(2, 0, 0))
        .expect("the copy succeeds");

    assert_eq!(seen.most(Side::Source), 2, "at the source");
    assert_eq!(seen.most(Side::Destination), 2, "at the destination");
    assert_eq!(seen.most_together.load(Ordering::SeqCst), 4);
}

/// The selected folders are made ready by the scanners, several at a time.
/// They used to be made ready one after another before the scan began: 300
/// selected folders on a share were 300 visits in a row.
#[test]
fn the_selected_folders_are_made_ready_side_by_side() {
    let selection = Selection::new("selected", 16);
    for index in 0..16 {
        fs::create_dir(selection.there(index)).unwrap();
    }
    let (seen, _hook) = AtOnce::watching(&selection.root);

    let copied = selection
        .transfer(custom(4, 0, 0))
        .expect("the copy succeeds");

    assert_eq!(copied.len(), 16);
    assert_eq!(seen.most(Side::Destination), 4, "at the destination");
    for index in 0..16 {
        assert!(files_of(&selection.there(index)).contains_key("a.bin"));
    }
}

/// Tries again after ten milliseconds, so that a test need not wait.
fn patient(tries: u32) -> Policy {
    Policy {
        low_level_retries: tries,
        retry_sleep_ms: 10,
        ..Policy::default()
    }
}

/// The folder `s01` of the one selected folder, at the source.
fn second_folder(selection: &Selection) -> PathBuf {
    selection.root.join("src").join("f00").join("s01")
}

/// A source folder that cannot be listed for a moment (the share timed out)
/// is listed again, by the tries and waits a file's read is tried again by.
/// It used to fail at the first error, with every file below it.
#[test]
fn a_source_listing_that_fails_for_a_moment_is_tried_again() {
    let selection = one_folder_of("again_source", 3);
    let folder = second_folder(&selection);
    let failing = scan_seams::listing_breaks(Side::Source, &folder, 0, 2, ErrorKind::TimedOut);

    selection.transfer(patient(10)).expect("the copy succeeds");

    assert_eq!(failing.left(), 0, "the listing was tried until it answered");
    for index in 0..3 {
        let there = selection.there(0).join(format!("s{index:02}"));
        assert!(files_of(&there).contains_key("a.bin"), "s{index:02}");
    }
}

/// A listing that breaks off part-way has handed some of its entries on.
/// The next try leaves those out: no file is copied or counted twice.
#[test]
fn a_listing_that_breaks_off_goes_on_and_hands_no_file_on_twice() {
    let selection = Selection::new("breaks_off", 1);
    let folder = selection.root.join("src").join("f00");
    for index in 1..6u8 {
        write(&folder.join(format!("{index}.bin")), index, at(0));
    }
    let failing = scan_seams::listing_breaks(Side::Source, &folder, 3, 1, ErrorKind::TimedOut);
    let seen = Mutex::new(Vec::<ProgressUpdate>::new());

    selection
        .transfer_telling(patient(10), Arc::new(AtomicBool::new(false)), &|update| {
            seen.lock().unwrap().push(update);
        })
        .expect("the copy succeeds");

    assert_eq!(failing.left(), 0);
    assert_eq!(files_of(&selection.there(0)).len(), 6);
    let last = seen.into_inner().unwrap().pop().expect("a pass reports");
    assert_eq!((last.current_files, last.total_files), (6, 6));
    assert_eq!(last.total, 6 * 4096);
}

/// The same at the destination: a folder that is there and cannot be listed
/// for a moment is listed again, and its files are settled from the list.
/// They used to be asked about one by one after the first error.
#[test]
fn a_destination_listing_that_fails_for_a_moment_is_tried_again() {
    let looks = |name: &str, failures: u32| {
        let selection = Selection::new(name, 1);
        fs::create_dir(selection.there(0)).unwrap();
        for index in 0..6u8 {
            let file = format!("{index}.bin");
            write(
                &selection.root.join("src").join("f00").join(&file),
                index,
                at(0),
            );
            write(&selection.there(0).join(&file), index, at(0));
        }
        let failing = scan_seams::listing_breaks(
            Side::Destination,
            &selection.there(0),
            0,
            failures,
            ErrorKind::TimedOut,
        );
        let there = Counter::under(&selection.there(0));
        selection.transfer(patient(10)).expect("the copy succeeds");
        assert_eq!(failing.left(), 0);
        there.counts().get(Op::Stat)
    };

    assert_eq!(looks("again_there", 2), looks("at_once_there", 0));
}

/// An error that does not pass is not waited for: the folder fails at once,
/// as it did, and the folders beside it are copied.
#[test]
fn a_listing_that_fails_for_good_fails_its_folder_at_once() {
    let selection = one_folder_of("for_good", 3);
    let folder = second_folder(&selection);
    let failing =
        scan_seams::listing_breaks(Side::Source, &folder, 0, 5, ErrorKind::PermissionDenied);

    let result = selection.transfer(patient(10));

    assert_eq!(failing.left(), 4, "one try");
    let said = said(&selection, &result);
    assert!(
        said.contains(r#""error":"Read directory [ROOT/src/f00/s01]: permission denied""#),
        "{said}"
    );
    assert!(files_of(&selection.there(0).join("s00")).contains_key("a.bin"));
    assert!(files_of(&selection.there(0).join("s02")).contains_key("a.bin"));
}

/// A listing that still fails when its tries are used up fails its folder,
/// and the error says how often it was tried.
#[test]
fn a_listing_that_outlasts_its_tries_fails_its_folder() {
    let selection = one_folder_of("outlasts", 3);
    let folder = second_folder(&selection);
    let failing = scan_seams::listing_breaks(Side::Source, &folder, 0, 100, ErrorKind::TimedOut);

    let result = selection.transfer(patient(3));

    assert_eq!(failing.left(), 97, "three tries");
    let said = said(&selection, &result);
    assert!(said.contains("after 3 attempts"), "{said}");
    assert!(files_of(&selection.there(0).join("s02")).contains_key("a.bin"));
}

/// Cancel ends the wait before the next try.
#[test]
fn cancel_ends_the_wait_for_another_try_at_a_listing() {
    let selection = one_folder_of("cancelled", 3);
    let folder = second_folder(&selection);
    let _failing = scan_seams::listing_breaks(Side::Source, &folder, 0, 100, ErrorKind::TimedOut);
    let cancel = Arc::new(AtomicBool::new(false));
    let slow = Policy {
        retry_sleep_ms: 60_000,
        ..Policy::default()
    };

    let started = Instant::now();
    let result = std::thread::scope(|scope| {
        scope.spawn(|| {
            std::thread::sleep(Duration::from_millis(150));
            cancel.store(true, Ordering::SeqCst);
        });
        selection.transfer_telling(slow, cancel.clone(), &|_| {})
    });

    assert!(
        started.elapsed() < Duration::from_secs(20),
        "the wait was not ended"
    );
    let error = result.expect_err("a cancelled pass");
    assert_eq!(error.outcome.status, "cancelled");
}

/// While a listing waits to be tried again, the row says so and names the
/// folder, as it does for a file. With no file in flight it said nothing.
#[test]
fn the_row_says_that_a_listing_waits_to_be_tried_again() {
    let selection = one_folder_of("says_so", 3);
    let folder = second_folder(&selection);
    let _failing = scan_seams::listing_breaks(Side::Source, &folder, 0, 1, ErrorKind::TimedOut);
    // The listing fails when the pass has had no file in flight for a
    // while, and has said so: nothing else would send an update then.
    let _late = scan_seams::on_visit(&folder, |side, _| {
        if side == Side::Source {
            std::thread::sleep(Duration::from_millis(900));
        }
    });
    let said = Mutex::new(Vec::<(String, usize, usize)>::new());
    let slow = Policy {
        retry_sleep_ms: 1500,
        ..Policy::default()
    };

    selection
        .transfer_saying(slow, Arc::new(AtomicBool::new(false)), &|_| {}, &|update| {
            said.lock().unwrap().push((
                update.explanation,
                update.scan_source,
                update.scan_destination,
            ));
        })
        .expect("the copy succeeds");

    let said = said.into_inner().unwrap();
    let waiting = said
        .iter()
        .find(|(explanation, ..)| explanation.starts_with("Retrying failed I/O · Read directory ["))
        .unwrap_or_else(|| panic!("no update said so: {said:?}"));
    assert!(waiting.0.contains("s01"), "{}", waiting.0);
    // Folders are still being read, and at the source half as many at
    // once as before: its listing had to be tried again.
    assert_eq!((waiting.1, waiting.2), (4, 8));
    let last = said.last().unwrap();
    assert_eq!((last.1, last.2), (0, 0), "the scan is over at the end");
}

/// A folder copied again may hand no file to a worker: the scan settles
/// every one. Such a pass still says how far it is while it reads, and how
/// many folders it reads at each side. It used to say nothing from its
/// first folder to its last, and its sides were not tuned.
#[test]
fn a_pass_in_which_no_file_is_copied_says_how_far_it_is() {
    let selection = Selection::new("all_there", 1);
    // The selected folder's own file is there too: nothing is left to copy.
    fs::create_dir_all(selection.there(0)).unwrap();
    write(&selection.there(0).join("a.bin"), 0, at(0));
    for index in 0..8 {
        let folder = format!("s{index:02}");
        for side in [selection.root.join("src").join("f00"), selection.there(0)] {
            fs::create_dir_all(side.join(&folder)).unwrap();
            write(&side.join(&folder).join("a.bin"), index as u8, at(0));
        }
    }
    // A slow share: each folder takes a moment to list.
    let _slow = scan_seams::on_visit(&selection.root, |side, _| {
        if side == Side::Source {
            std::thread::sleep(Duration::from_millis(120));
        }
    });
    let progress = Mutex::new(Vec::<(String, u64)>::new());
    let tuning = Mutex::new(Vec::<usize>::new());

    selection
        .transfer_saying(
            custom(1, 0, 0),
            Arc::new(AtomicBool::new(false)),
            &|update| {
                progress
                    .lock()
                    .unwrap()
                    .push((update.status, update.current_files));
            },
            &|update| tuning.lock().unwrap().push(update.scan_source),
        )
        .expect("the copy succeeds");

    let progress = progress.into_inner().unwrap();
    assert!(
        progress
            .iter()
            .any(|(status, files)| status == "running" && (1..9).contains(files)),
        "no update between the first folder and the last: {progress:?}"
    );
    let tuning = tuning.into_inner().unwrap();
    assert!(
        tuning.contains(&1),
        "the row was not told of the scan: {tuning:?}"
    );
}
