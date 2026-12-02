//! Whole transfers, for what the user does to a task while it runs: pause it
//! and let it go on.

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
                        if pause_at(&update) && !asked.swap(true, Ordering::SeqCst) {
                            assert!(task::pause(&task_id), "the running task was not found");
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
        let started = Instant::now();
        while !self.statuses().iter().any(|status| status == "paused") {
            assert!(
                !self.thread.is_finished(),
                "the task ended without having been paused: {:?}",
                self.statuses()
            );
            assert!(
                started.elapsed() < Duration::from_secs(20),
                "the task did not say that it is paused: {:?}",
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
    // A file that was being copied when the task was paused may finish.
    std::thread::sleep(Duration::from_millis(300));
    let copied = copies_in(&destination.join("album"));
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
