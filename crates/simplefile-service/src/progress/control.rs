//! Whole transfers, for what happens to a task while it runs: the user
//! pauses it and lets it go on, and a drive drops out and comes back.

use super::tuning::{Mode, Policy};
use super::{transfer_with_policy_blocking, Request, TransferBatchError, TransferResult};
use simplefile_core::models::ProgressUpdate;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use sumafile_transfer::task;

fn unique_root(name: &str) -> PathBuf {
    let root = std::env::temp_dir().join(format!(
        "sumafile_control_{name}_{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir_all(&root).unwrap();
    root
}

fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        ..Policy::default()
    }
}

/// A copy that runs on a thread of its own, as a task of the service does,
/// while the test does to it what the user would.
struct Run {
    id: String,
    cancel: Arc<AtomicBool>,
    events: Arc<Mutex<Vec<ProgressUpdate>>>,
    thread: JoinHandle<Result<Vec<TransferResult>, TransferBatchError>>,
}

impl Run {
    /// Copies `source` into `destination`. The task pauses itself, as if the
    /// user had pressed Pause, at the first progress event `pause_at` says
    /// yes to.
    fn start(
        source: &Path,
        destination: &Path,
        policy: Policy,
        pause_at: impl Fn(&ProgressUpdate) -> bool + Send + 'static,
    ) -> Self {
        Self::start_and(source, destination, policy, pause_at, |id| {
            assert!(task::pause(id), "the running task was not found");
        })
    }

    /// Copies `source` into `destination`, and does `then`, once, at the
    /// first progress event `at` says yes to; `then` is handed the task's ID.
    fn start_and(
        source: &Path,
        destination: &Path,
        policy: Policy,
        at: impl Fn(&ProgressUpdate) -> bool + Send + 'static,
        then: impl Fn(&str) + Send + 'static,
    ) -> Self {
        let id = super::generate_transfer_operation_id();
        let cancel = Arc::new(AtomicBool::new(false));
        let events = Arc::new(Mutex::new(Vec::new()));
        let thread = {
            let (id, cancel, events) = (id.clone(), cancel.clone(), events.clone());
            let source = source.to_string_lossy().into_owned();
            let destination = destination.to_string_lossy().into_owned();
            std::thread::spawn(move || {
                let asked = AtomicBool::new(false);
                let task_id = id.clone();
                transfer_with_policy_blocking(
                    "copy",
                    Request::Selection {
                        sources: vec![source],
                        conflict_action: "error".into(),
                    },
                    destination,
                    id,
                    cancel,
                    &|update: ProgressUpdate| {
                        if at(&update) && !asked.swap(true, Ordering::SeqCst) {
                            then(&task_id);
                        }
                        events.lock().unwrap().push(update);
                    },
                    &|_| {},
                    &move || policy.clone(),
                )
            })
        };
        Self {
            id,
            cancel,
            events,
            thread,
        }
    }

    fn statuses(&self) -> Vec<String> {
        self.events
            .lock()
            .unwrap()
            .iter()
            .map(|event| event.status.clone())
            .collect()
    }

    /// Waits until the task says that it is paused.
    fn wait_until_paused(&self) {
        self.wait_until_it_says("paused");
    }

    /// Waits until the task reports `status`.
    fn wait_until_it_says(&self, status: &str) {
        self.wait_for_status_since(status, 0);
    }

    fn wait_for_status_since(&self, status: &str, since: usize) {
        let started = Instant::now();
        while !self.statuses()[since..].iter().any(|said| said == status) {
            assert!(
                !self.thread.is_finished(),
                "the task ended without having said \"{status}\": {:?}",
                self.statuses()
            );
            assert!(
                started.elapsed() < Duration::from_secs(20),
                "the task did not say \"{status}\": {:?}",
                self.statuses()
            );
            std::thread::sleep(Duration::from_millis(10));
        }
    }

    fn finish(self) -> Result<Vec<TransferResult>, TransferBatchError> {
        self.thread.join().expect("the transfer panicked")
    }
}

fn files_in(folder: &Path) -> Vec<PathBuf> {
    fs::read_dir(folder)
        .map(|entries| entries.flatten().map(|entry| entry.path()).collect())
        .unwrap_or_default()
}

fn copies_in(folder: &Path) -> usize {
    files_in(folder)
        .iter()
        .filter(|path| path.extension().is_some_and(|end| end == "bin"))
        .count()
}

/// A paused task starts no further file. It says that it is paused, stays
/// as it is for as long as nobody resumes it, and then copies the rest.
#[test]
fn a_paused_task_starts_no_further_file_and_goes_on_when_resumed() {
    const FILES: usize = 2_000;
    let root = unique_root("between_files");
    let source = root.join("album");
    let destination = root.join("out");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    for index in 0..FILES {
        fs::write(
            source.join(format!("{index:04}.bin")),
            vec![index as u8; 600],
        )
        .unwrap();
    }

    let run = Run::start(&source, &destination, one_at_a_time(), |update| {
        update.current_files >= 1
    });
    run.wait_until_paused();
    // A file that was being copied when the task was paused may finish, and
    // on a busy machine that can take longer than any fixed wait: a CI run
    // saw it arrive after 300 ms. So wait until the count has stood still
    // for half a second. A task that went on copying would not stand still
    // before its 2,000 files were done, which the checks below refuse.
    let mut copied = copies_in(&destination.join("album"));
    for _ in 0..20 {
        std::thread::sleep(Duration::from_millis(500));
        let now = copies_in(&destination.join("album"));
        if now == copied {
            break;
        }
        copied = now;
    }
    let said = run.statuses().len();
    std::thread::sleep(Duration::from_millis(500));

    assert_eq!(
        copies_in(&destination.join("album")),
        copied,
        "a paused task went on copying"
    );
    assert!((1..FILES).contains(&copied), "{copied} of {FILES} files");
    assert!(!run.thread.is_finished(), "a paused task ended");
    let statuses = run.statuses();
    assert!(
        statuses[said..].iter().all(|status| status == "paused"),
        "a paused task reported {:?}",
        &statuses[said..]
    );

    assert!(task::resume(&run.id));
    let events = run.events.clone();
    run.finish().unwrap();

    assert_eq!(copies_in(&destination.join("album")), FILES);
    for index in [0, 1, FILES / 2, FILES - 1] {
        assert_eq!(
            fs::read(destination.join("album").join(format!("{index:04}.bin"))).unwrap(),
            vec![index as u8; 600]
        );
    }
    let statuses: Vec<String> = events
        .lock()
        .unwrap()
        .iter()
        .map(|event| event.status.clone())
        .collect();
    let paused = statuses
        .iter()
        .rposition(|status| status == "paused")
        .unwrap();
    assert!(
        statuses[paused..].iter().any(|status| status == "running"),
        "a resumed task did not say that it runs again: {:?}",
        &statuses[paused..]
    );
    assert_eq!(statuses.last().map(String::as_str), Some("completed"));
    fs::remove_dir_all(root).unwrap();
}

fn partial_file_in(folder: &Path) -> Option<PathBuf> {
    files_in(folder).into_iter().find(|path| {
        path.file_name()
            .is_some_and(|name| name.to_string_lossy().ends_with(".sumafile-partial"))
    })
}

/// A large file is paused where it is: its partial file stops growing,
/// stays, and is finished after the task is resumed.
#[test]
fn a_paused_task_stops_in_the_middle_of_a_large_file() {
    const LENGTH: usize = 12 * 1024 * 1024;
    let root = unique_root("within_a_file");
    let source = root.join("film.bin");
    let destination = root.join("out");
    fs::create_dir_all(&destination).unwrap();
    let contents: Vec<u8> = (0..LENGTH).map(|index| (index % 251) as u8).collect();
    fs::write(&source, &contents).unwrap();

    // Slow enough to be paused part-way, in buffers small enough to stop
    // between, and with a partial file that is as long as what was written.
    let slow = Policy {
        bandwidth_mib: 8,
        buffer_size_kib: 64,
        preallocate: false,
        ..one_at_a_time()
    };
    let run = Run::start(&source, &destination, slow, |update| update.current > 0);
    run.wait_until_paused();
    std::thread::sleep(Duration::from_millis(300));
    let partial = partial_file_in(&destination).expect("the partial file of a paused copy stays");
    let written = fs::metadata(&partial).unwrap().len();
    std::thread::sleep(Duration::from_millis(500));

    assert_eq!(
        fs::metadata(&partial).unwrap().len(),
        written,
        "a paused task went on writing"
    );
    assert!(
        (1..LENGTH as u64).contains(&written),
        "{written} of {LENGTH} bytes were written when the task was paused"
    );
    assert!(!destination.join("film.bin").exists());

    assert!(task::resume(&run.id));
    run.finish().unwrap();

    assert_eq!(fs::read(destination.join("film.bin")).unwrap(), contents);
    assert!(partial_file_in(&destination).is_none());
    fs::remove_dir_all(root).unwrap();
}

/// Cancel reaches a paused task: it ends as cancelled, without being
/// resumed first, and takes its partial file with it.
#[test]
fn a_paused_task_can_be_cancelled() {
    const LENGTH: usize = 12 * 1024 * 1024;
    let root = unique_root("cancelled");
    let source = root.join("film.bin");
    let destination = root.join("out");
    fs::create_dir_all(&destination).unwrap();
    fs::write(&source, vec![3u8; LENGTH]).unwrap();

    let slow = Policy {
        bandwidth_mib: 8,
        buffer_size_kib: 64,
        preallocate: false,
        ..one_at_a_time()
    };
    let run = Run::start(&source, &destination, slow, |update| update.current > 0);
    run.wait_until_paused();
    assert!(partial_file_in(&destination).is_some());

    run.cancel.store(true, Ordering::Relaxed);
    let cancelled_at = Instant::now();
    let error = run.finish().unwrap_err();

    assert_eq!(error.outcome.status, "cancelled");
    assert!(
        cancelled_at.elapsed() < Duration::from_secs(5),
        "a paused task took {:?} to end after Cancel",
        cancelled_at.elapsed()
    );
    assert!(!destination.join("film.bin").exists());
    assert!(partial_file_in(&destination).is_none());
    assert_eq!(fs::read(&source).unwrap(), vec![3u8; LENGTH]);
    fs::remove_dir_all(root).unwrap();
}

use super::execute::test_faults;

#[test]
fn retry_cannot_run_unlisted_when_the_original_media_cannot_be_verified() {
    use super::kept::Copying;
    let transfer = Copying::new("unverified_media");
    let lists = transfer.root.join("lists");
    fs::create_dir(&lists).unwrap();
    test_faults::lists_under(&transfer.out(), &lists);
    let id = super::generate_transfer_operation_id();
    let path = lists.join(format!("{id}.open"));
    let source = transfer.source("sample.bin", 64);
    let bytes = fs::read(&source).unwrap();
    let pending = serde_json::json!({
        "version": 3, "task": id, "kind": "move", "destination": transfer.out(),
        "sources": [source], "volumes": {}
    })
    .to_string();
    fs::write(&path, &pending).unwrap();
    let request = Request::Selection {
        sources: vec![source.to_string_lossy().into_owned()],
        conflict_action: "error".into(),
    };
    let (outcome, _) = transfer.pass_called(&id, "move", request, Copying::policy());
    assert!(outcome.unwrap_err().outcome.committed.is_empty());
    assert_eq!(fs::read(&source).unwrap(), bytes);
    assert_eq!(fs::read_to_string(path).unwrap(), pending);
    assert!(fs::read_dir(transfer.out()).unwrap().next().is_none());
}

/// A destination on a drive that a test can pull out and put back.
struct Stick {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
}

impl Stick {
    /// `files` files of 600 bytes to copy onto a stick that is plugged in.
    fn with_files(name: &str, files: usize) -> Self {
        let root = unique_root(name);
        let source = root.join("album");
        let destination = root.join("stick");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        for index in 0..files {
            fs::write(
                source.join(format!("{index:04}.bin")),
                vec![index as u8; 600],
            )
            .unwrap();
        }
        test_faults::plug_drive(&destination, "stick-1");
        Self {
            root,
            source,
            destination,
        }
    }

    /// Starts the copy, and pulls the stick out when `files` files are done.
    fn copy_and_unplug_after(&self, files: u64) -> Run {
        let stick = self.destination.clone();
        Run::start_and(
            &self.source,
            &self.destination,
            one_at_a_time(),
            move |update| update.current_files >= files,
            move |_| test_faults::unplug_drive(&stick),
        )
    }

    fn copies(&self) -> usize {
        copies_in(&self.destination.join("album"))
    }
}

impl Drop for Stick {
    fn drop(&mut self) {
        test_faults::forget_drive(&self.destination);
        let _ = fs::remove_dir_all(&self.root);
    }
}

#[test]
fn a_retry_never_creates_a_folder_on_replacement_media() {
    let stick = Stick::with_files("retry_replaced", 2);
    let task = task::Task::default();
    super::drives::remember(&task, [stick.destination.as_path()]);
    test_faults::plug_drive(&stick.destination, "replacement");
    let item = |name: &str, parent: &Path| super::TransferItem {
        allow_stream_loss: false,
        source: stick.source.join(name).to_string_lossy().into_owned(),
        destination: parent.join(name).to_string_lossy().into_owned(),
        action: "error".into(),
    };
    let missing = stick.destination.join("missing");
    let local = stick.root.join("local");
    let items = [item("0000.bin", &missing), item("0001.bin", &local)];
    let plans = super::plans_for_items(
        &items,
        "retry_replaced",
        &stick.root.to_string_lossy(),
        &mut super::VolumeKindCache::default(),
        &Arc::default(),
        &task,
    )
    .unwrap();
    assert_eq!(plans.failed.len(), 1);
    assert!(plans.failed[0].2.is_another_drive());
    assert!(!missing.exists());
    assert_eq!(plans.plans.len(), 1);
    assert_eq!(plans.plans[0].final_dest, local.join("0001.bin"));
}

/// A drive that drops out in the middle of a task is waited for. The task
/// says which drive it waits for, fails no file meanwhile, and copies the
/// rest when the drive is back.
#[test]
fn a_task_waits_for_a_drive_that_dropped_out_and_goes_on_when_it_is_back() {
    const FILES: usize = 400;
    let stick = Stick::with_files("drive_back", FILES);
    let run = stick.copy_and_unplug_after(3);

    run.wait_until_it_says("waiting");
    std::thread::sleep(Duration::from_millis(300));
    let copied = stick.copies();
    std::thread::sleep(Duration::from_millis(400));
    assert_eq!(
        stick.copies(),
        copied,
        "files arrived on a drive that is away"
    );
    assert!((1..FILES).contains(&copied), "{copied} of {FILES} files");
    assert!(
        !run.thread.is_finished(),
        "the task ended instead of waiting"
    );
    let waiting = run
        .events
        .lock()
        .unwrap()
        .iter()
        .rfind(|event| event.status == "waiting")
        .cloned()
        .unwrap();
    assert_eq!(
        Path::new(&waiting.current_item),
        stick.destination,
        "the task names the drive it waits for"
    );

    test_faults::plug_drive(&stick.destination, "stick-1");
    let events = run.events.clone();
    let done = run.finish().expect("no file fails because of the wait");

    assert_eq!(done.len(), 1);
    assert_eq!(stick.copies(), FILES);
    for index in [0, 3, 4, FILES - 1] {
        assert_eq!(
            fs::read(
                stick
                    .destination
                    .join("album")
                    .join(format!("{index:04}.bin"))
            )
            .unwrap(),
            vec![index as u8; 600]
        );
    }
    let statuses: Vec<String> = events
        .lock()
        .unwrap()
        .iter()
        .map(|event| event.status.clone())
        .collect();
    let waited = statuses
        .iter()
        .rposition(|status| status == "waiting")
        .unwrap();
    assert!(
        statuses[waited..].iter().any(|status| status == "running"),
        "{:?}",
        &statuses[waited..]
    );
    assert_eq!(statuses.last().map(String::as_str), Some("completed"));
    assert!(
        files_in(&stick.destination.join("album"))
            .iter()
            .all(|path| path.extension().is_some_and(|end| end == "bin")),
        "nothing but the copies is left on the stick"
    );
}

/// Another stick in the same socket is not the drive the task was writing
/// to. The task stops: the file it was at fails with that reason, nothing is
/// written to the other stick, and the rest is left for a retry.
#[test]
fn a_drive_that_comes_back_as_another_stops_the_task_and_gets_nothing() {
    const FILES: usize = 400;
    let stick = Stick::with_files("another_drive", FILES);
    let run = stick.copy_and_unplug_after(3);
    run.wait_until_it_says("waiting");
    std::thread::sleep(Duration::from_millis(200));
    // A count alone would miss a replacement or a write to an existing file.
    let snapshot = || {
        let mut files: Vec<_> = files_in(&stick.destination.join("album"))
            .into_iter()
            .filter(|path| path.extension().is_some_and(|end| end == "bin"))
            .map(|path| (path.clone(), fs::read(path).unwrap()))
            .collect();
        files.sort_unstable();
        files
    };
    let before = snapshot();
    assert!((1..FILES).contains(&before.len()));

    test_faults::plug_drive(&stick.destination, "stick-2");
    let error = run.finish().unwrap_err();

    assert_eq!(error.outcome.status, "failed");
    assert!(
        error.message.contains("another drive") && error.message.contains("stick"),
        "{}",
        error.message
    );
    assert_eq!(snapshot(), before, "files changed on the other stick");
    assert_eq!(
        error.outcome.failed.len(),
        1,
        "one file says why; the others are not failed one by one: {:?}",
        error.outcome.failed
    );
    assert_eq!(
        error.outcome.pending,
        vec![stick.source.to_string_lossy().into_owned()],
        "the folder is left for a retry"
    );
}

/// A stick is pulled out and another put in while a file is being written.
/// The write fails on the stick that left, and by the time the file is
/// looked at, the other stick answers under the name. No thread waited for
/// the drive, so none compared the two: the file must not be tried again on
/// the other stick, and nothing more may go there.
#[test]
fn a_file_that_failed_on_a_swapped_drive_is_not_tried_on_the_other() {
    const FILES: usize = 40;
    // With one file at a time, and with several under way when it happens.
    let several = Policy {
        mode: Mode::Manual,
        manual_concurrency: 4,
        ..Policy::default()
    };
    for (name, policy) in [("swapped_one", one_at_a_time()), ("swapped_four", several)] {
        let stick = Stick::with_files(name, FILES);
        test_faults::swap_drive_while_writing(&stick.destination, "0007.bin", "stick-2");

        let error = super::bench::transfer(
            "copy",
            vec![stick.source.clone()],
            &stick.destination,
            "error",
            policy,
        )
        .unwrap_err();

        assert_eq!(error.outcome.status, "failed", "{name}");
        assert!(
            error.message.contains("another drive") && error.message.contains("stick"),
            "{name}: {}",
            error.message
        );
        assert!(
            !stick.destination.join("album").join("0007.bin").exists(),
            "{name}: the file was copied to the other stick"
        );
        // The files that were under way say why, and no other fails.
        let failed = &error.outcome.failed;
        assert!(
            (1..=4).contains(&failed.len())
                && failed
                    .iter()
                    .all(|failure| failure.error.contains("another drive")),
            "{name}: {failed:?}"
        );
        assert_eq!(
            error.outcome.pending,
            vec![stick.source.to_string_lossy().into_owned()],
            "{name}: the folder is left for a retry"
        );
    }
}

/// A drive that dropped out and came back while no file was being written
/// (the task was paused, or was reading its source) was waited for by
/// nobody, so nobody let go of the records of its folders, whose handles
/// died with it. The next file of such a folder gets a fresh record: no file
/// fails for it.
#[test]
fn a_folder_record_that_died_unnoticed_fails_no_file() {
    const FILES: usize = 60;
    let stick = Stick::with_files("record_died", FILES);
    let drive = stick.destination.clone();
    // One try, one round: a file that failed would stay failed.
    let once = Policy {
        low_level_retries: 1,
        high_level_retries: 1,
        ..one_at_a_time()
    };
    let run = Run::start_and(
        &stick.source,
        &stick.destination,
        once,
        |update| update.current_files >= 3,
        move |_| sumafile_transfer::journal::kill_open_records_under(&drive),
    );

    run.finish().expect("no file fails for a record that died");

    assert_eq!(stick.copies(), FILES);
}

/// The same swap between two files, where no write fails: the task looks at
/// its drives as it goes, and stops when one of them is another.
#[test]
fn a_drive_swapped_between_two_files_gets_no_more_files() {
    const FILES: usize = 400;
    let stick = Stick::with_files("swapped_between_files", FILES);
    let swapped = stick.destination.clone();
    let observed = Arc::new(Mutex::new(None));
    let snapshot = observed.clone();
    let run = Run::start_and(
        &stick.source,
        &stick.destination,
        one_at_a_time(),
        |update| update.current_files >= 3,
        move |_| {
            *snapshot.lock().unwrap() = Some(copies_in(&swapped.join("album")));
            test_faults::plug_drive(&swapped, "stick-2")
        },
    );

    let error = run.finish().unwrap_err();

    assert_eq!(error.outcome.status, "failed");
    assert!(error.message.contains("another drive"), "{}", error.message);
    let copied = stick.copies();
    assert_eq!(
        *observed.lock().unwrap(),
        Some(copied),
        "a file reached the new stick"
    );
    assert!(
        (3..FILES).contains(&copied),
        "{copied} of {FILES} files: the rest went to the other stick"
    );
    assert_eq!(
        error.outcome.pending,
        vec![stick.source.to_string_lossy().into_owned()]
    );
}

#[test]
fn destination_swapped_before_retiring_a_move_preserves_the_source() {
    let stick = Stick::with_files("swapped_before_retiring", 1);
    let destination = stick.destination.clone();
    super::crash::declare_other_volume(&destination);
    test_faults::before_retiring_under(&stick.source, move |_| {
        test_faults::plug_drive(&destination, "stick-2");
    });
    let source = stick.source.join("0000.bin");
    let error = transfer_with_policy_blocking(
        "move",
        Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        stick.destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &one_at_a_time,
    )
    .unwrap_err();
    assert!(error.message.contains("another drive"), "{}", error.message);
    assert_eq!(fs::read(&source).unwrap(), vec![0; 600]);
    assert_eq!(
        fs::read(stick.destination.join("0000.bin")).unwrap(),
        vec![0; 600]
    );
}

#[test]
fn swapping_the_source_media_is_detected_before_another_file_starts() {
    // A small transfer can finish before the next throttled progress notification.
    // Place the swap exactly between the first write and its publication.
    for replace_source in [true, false] {
        let stick = Stick::with_files("swapped_before_publish", 4);
        test_faults::plug_drive(&stick.source, "source-1");
        let swapped = if replace_source {
            &stick.source
        } else {
            &stick.destination
        }
        .clone();
        test_faults::before_naming_under(&stick.destination, move |_| {
            test_faults::plug_drive(&swapped, "new-volume");
        });
        let outcome = Run::start(&stick.source, &stick.destination, one_at_a_time(), |_| {
            false
        })
        .finish();
        test_faults::forget_drive(&stick.source);
        let error = outcome.expect_err("a swap must stop publication");
        assert!(error.message.contains("another drive"), "{}", error.message);
        assert_eq!(stick.copies(), 0);
    }
}

#[test]
fn skipped_paths_are_partitioned_by_whole_directory_components() {
    let root = Path::new("source");
    let mut paths: Vec<_> = ["a", "a-b/f", "a/b/c", "a/notes", "ab/notes", "c/x", "zero"]
        .iter()
        .map(|p| root.join(p))
        .collect();
    paths.sort_unstable();
    for name in ["a", "a/b", "a-b", "ab", "c", "c/x", "empty", "zero", "zz"] {
        let folder = root.join(name);
        let expected: Vec<_> = paths
            .iter()
            .filter(|p| p.starts_with(&folder))
            .cloned()
            .collect();
        assert_eq!(super::failures_under(&paths, &folder), expected);
    }
}

/// Resume releases the user's pause, but cannot clear the drive wait.
#[test]
fn resuming_while_the_drive_is_missing_reports_the_wait_again() {
    let stick = Stick::with_files("paused_drive_wait", 400);
    let run = stick.copy_and_unplug_after(3);
    run.wait_until_it_says("waiting");
    assert!(task::pause(&run.id));
    run.wait_until_paused();
    let copied = stick.copies();
    let since = run.statuses().len();
    assert!(task::resume(&run.id));
    run.wait_for_status_since("waiting", since);
    assert_eq!(stick.copies(), copied);
    {
        let events = run.events.lock().unwrap();
        let after_resume = &events[since..];
        let waiting = after_resume
            .iter()
            .find(|event| event.status == "waiting")
            .unwrap();
        assert_eq!(Path::new(&waiting.current_item), stick.destination);
        assert!(after_resume.iter().all(|event| event.status != "running"));
    }

    run.cancel.store(true, Ordering::Relaxed);
    assert_eq!(run.finish().unwrap_err().outcome.status, "cancelled");
    assert_eq!(stick.copies(), copied);
}

/// Cancel reaches a task that waits for a drive.
#[test]
fn a_task_that_waits_for_a_drive_can_be_cancelled() {
    let stick = Stick::with_files("drive_cancelled", 400);
    let run = stick.copy_and_unplug_after(3);
    run.wait_until_it_says("waiting");

    run.cancel.store(true, Ordering::Relaxed);
    let cancelled_at = Instant::now();
    let error = run.finish().unwrap_err();

    assert_eq!(error.outcome.status, "cancelled");
    assert!(cancelled_at.elapsed() < Duration::from_secs(5));
}

/// A transfer that was cut short is continued as a pass of the items that
/// are left, each with its own destination. What had arrived is recognized
/// and neither copied again nor asked about; the rest is copied.
#[test]
fn a_continued_transfer_copies_what_was_left_and_asks_nothing_about_the_rest() {
    let root = unique_root("continued");
    let (album, destination) = (root.join("album"), root.join("out"));
    fs::create_dir_all(album.join("disc 1")).unwrap();
    fs::create_dir_all(&destination).unwrap();
    let write = |name: &str| fs::write(album.join("disc 1").join(name), name.as_bytes()).unwrap();
    // What the transfer had copied before it stopped.
    write("01.bin");
    write("02.bin");
    super::bench::transfer(
        "copy",
        vec![album.clone()],
        &destination,
        "error",
        one_at_a_time(),
    )
    .unwrap();
    // What it had not reached.
    write("03.bin");
    write("04.bin");
    fs::write(album.join("cover.bin"), "cover").unwrap();
    let ops = sumafile_transfer::ops::Counter::under(&destination);

    let continued = transfer_with_policy_blocking(
        "copy",
        Request::Items(vec![super::TransferItem {
            allow_stream_loss: false,
            source: album.to_string_lossy().into_owned(),
            destination: destination.join("album").to_string_lossy().into_owned(),
            action: "error".into(),
        }]),
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &one_at_a_time,
    )
    .expect("nothing conflicts: what is there is what was copied");

    assert_eq!(continued.len(), 1);
    for name in ["01.bin", "02.bin", "03.bin", "04.bin"] {
        assert_eq!(
            fs::read(destination.join("album").join("disc 1").join(name)).unwrap(),
            name.as_bytes()
        );
    }
    assert_eq!(
        fs::read(destination.join("album").join("cover.bin")).unwrap(),
        b"cover"
    );
    // Three files were written and given their names; the two that had
    // arrived were not written again.
    assert_eq!(ops.counts().get(sumafile_transfer::ops::Op::Rename), 3);
    fs::remove_dir_all(root).unwrap();
}
