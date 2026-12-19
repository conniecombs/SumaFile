//! What a transfer costs: the file-system operations of one file, pinned by a
//! test, and a benchmark that times whole transfers.
//!
//! The benchmark is not run with the other tests. On the drive to measure:
//!
//! ```text
//! $env:SUMAFILE_BENCH_ROOT = "D:\bench"
//! cargo test -p simplefile-service --release -- --ignored --nocapture transfer_benchmark
//! ```
//!
//! See `docs/development/TRANSFER_BENCHMARKS.md` for the cases, the
//! settings and how to compare a run with another version or with robocopy.

use super::tuning::{self, Mode, Policy};
use super::{transfer_with_policy_blocking, Request};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::{Duration, Instant};
use sumafile_transfer::ops::{Counter, Counts, Op};

#[derive(Clone, Copy)]
pub(super) enum Phase {
    Read,
    Write,
    Flush,
    Verify,
    Publish,
    Retire,
}

static MEASURING: AtomicBool = AtomicBool::new(false);
static PHASE_NS: [std::sync::atomic::AtomicU64; 6] =
    [const { std::sync::atomic::AtomicU64::new(0) }; 6];

// Aggregate across workers without a line of log output for each small file.
static OFFLOADED_BYTES: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
static REUSED_BYTES: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

/// A paired process runs one fixture. Match its destination so the regression
/// test can also exercise the hooks while unrelated tests run in parallel.
#[derive(Default)]
struct FirstFiles {
    destination: PathBuf,
    dispatched: Option<Instant>,
    published: Option<Instant>,
}

static WATCHING: AtomicBool = AtomicBool::new(false);
static FIRST_FILES: std::sync::Mutex<Option<FirstFiles>> = std::sync::Mutex::new(None);

fn watch_files(destination: &Path) {
    *FIRST_FILES.lock().unwrap() = Some(FirstFiles {
        destination: destination.to_owned(),
        ..FirstFiles::default()
    });
    WATCHING.store(true, std::sync::atomic::Ordering::Release);
}

fn first_files() -> FirstFiles {
    WATCHING.store(false, std::sync::atomic::Ordering::Release);
    FIRST_FILES.lock().unwrap().take().unwrap()
}

fn note_file(destination: &Path, published: bool) {
    use std::sync::atomic::Ordering;
    if !WATCHING.load(Ordering::Acquire) {
        return;
    }
    let now = Instant::now();
    let mut active = FIRST_FILES.lock().unwrap();
    if let Some(first) = active
        .as_mut()
        .filter(|f| destination.starts_with(&f.destination))
    {
        if published {
            first.published.get_or_insert(now);
            WATCHING.store(false, Ordering::Release);
        } else {
            first.dispatched.get_or_insert(now);
        }
    }
}

pub(super) fn published(destination: &Path) {
    note_file(destination, true);
}

pub(super) fn dispatching(destination: &Path) {
    note_file(destination, false);
}

pub(super) fn count_reuse(resumed: u64, offloaded: u64) {
    if MEASURING.load(std::sync::atomic::Ordering::Relaxed) {
        REUSED_BYTES.fetch_add(resumed, std::sync::atomic::Ordering::Relaxed);
        OFFLOADED_BYTES.fetch_add(offloaded, std::sync::atomic::Ordering::Relaxed);
    }
}

pub(super) struct Clock(Phase, Instant);
impl Drop for Clock {
    fn drop(&mut self) {
        PHASE_NS[self.0 as usize].fetch_add(
            self.1.elapsed().as_nanos().min(u64::MAX as u128) as u64,
            std::sync::atomic::Ordering::Relaxed,
        );
    }
}
pub(super) fn phase(which: Phase) -> Option<Clock> {
    MEASURING
        .load(std::sync::atomic::Ordering::Relaxed)
        .then(|| Clock(which, Instant::now()))
}

pub(super) fn unique_root(name: &str) -> PathBuf {
    std::env::temp_dir().join(format!(
        "sumafile_bench_{name}_{}",
        super::generate_transfer_operation_id()
    ))
}

/// Copies `sources` into `destination` and returns what it took.
pub(super) fn transfer(
    operation: &'static str,
    sources: Vec<PathBuf>,
    destination: &Path,
    conflict: &str,
    policy: Policy,
) -> Result<Vec<super::TransferResult>, super::TransferBatchError> {
    transfer_with_policy_blocking(
        operation,
        Request::Selection {
            sources: sources
                .iter()
                .map(|source| source.to_string_lossy().into_owned())
                .collect(),
            conflict_action: conflict.to_string(),
        },
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
}

/// The operations one small file costs when it is copied into a folder the
/// transfer creates, with the default settings: none of them asks a path for
/// what the transfer already knows.
///
/// | Operation | Count | What it is |
/// | --- | --- | --- |
/// | Open | 2 | the source, and the partial file created |
/// | Query | 6 | the partial file's ID for its record; the source's size and times when it is opened and again after the last read; the source's extended attributes and alternate streams (Windows only); the copy's attributes before they are set |
/// | Read | 1 | the source, in one read |
/// | Write | 2 | the line in the folder's record, and the data |
/// | Flush | 0 | with "Flush to disk before finishing each file" on, 1: the data, before the file gets its name |
/// | Set | 1 | the copy's times and attributes |
/// | Rename | 1 | the partial file to its final name, through its own handle |
///
/// Elsewhere than on Windows there are no alternate data streams to look for,
/// and the rename goes by path, after the partial file is checked to be the
/// one recorded: two fewer Queries and one more Stat.
///
/// The cost of the folder (creating it, its record, listing its source,
/// setting its times) is the same however many files it holds, so it is left
/// out by comparing a folder of one file with a folder of eleven.
#[test]
fn a_small_file_copied_into_a_new_folder_costs_these_operations() {
    for flush in [false, true] {
        small_file_costs(flush);
    }
}

/// The operations of [`a_small_file_copied_into_a_new_folder_costs_these_operations`],
/// with "Flush to disk before finishing each file" as `flush` says; the
/// default settings leave it off.
fn small_file_costs(flush: bool) {
    assert!(!Policy::default().flush_on_close);
    let expected = |op: Op| -> u64 {
        match op {
            Op::Stat => u64::from(!cfg!(windows)),
            Op::Open => 2,
            Op::Query => 4 + 2 * u64::from(cfg!(windows)),
            Op::Read => 1,
            Op::Write => 2,
            Op::Flush => u64::from(flush),
            Op::Set => 1,
            Op::Rename => 1,
            Op::Delete | Op::Lock | Op::CreateDir | Op::List => 0,
        }
    };
    let run = |files: usize| -> Counts {
        let root = unique_root(&format!("per_file_{files}_{flush}"));
        let source = root.join("source").join("tree");
        let destination = root.join("destination");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        for index in 0..files {
            fs::write(source.join(format!("{index}.txt")), vec![b'x'; 20 * 1024]).unwrap();
        }
        let counter = Counter::under(&root);
        transfer(
            "copy",
            vec![source],
            &destination,
            "error",
            Policy {
                mode: Mode::Manual,
                manual_concurrency: 4,
                flush_on_close: flush,
                ..Policy::default()
            },
        )
        .expect("the copy succeeds");
        let counts = counter.counts();
        drop(counter);
        let _ = fs::remove_dir_all(&root);
        counts
    };

    let one = run(1);
    let eleven = run(11);
    let ten_files = eleven.since(&one);

    let mismatched: Vec<String> = Op::ALL
        .iter()
        .filter(|op| ten_files.get(**op) != 10 * expected(**op))
        .map(|op| {
            format!(
                "{op:?}: {} for ten files, expected {}",
                ten_files.get(*op),
                10 * expected(*op)
            )
        })
        .collect();
    assert!(
        mismatched.is_empty(),
        "with the flush {}:\n{}\none file: {}\neleven files: {}",
        if flush { "on" } else { "off" },
        mismatched.join("\n"),
        one.describe(),
        eleven.describe()
    );
}

/// What one transfer cost: its operations, and the most its buffers held
/// at once.
struct Cost {
    counts: Counts,
    memory: usize,
}

/// Transfers as [`transfer`] does, and answers what it cost: the operations
/// under `roots`, and the memory its buffers held at most.
fn transfer_costing(
    operation: &'static str,
    sources: Vec<PathBuf>,
    destination: &Path,
    conflict: &str,
    policy: Policy,
    roots: &[&Path],
) -> Cost {
    let id = super::generate_transfer_operation_id();
    let counters: Vec<Counter> = roots.iter().map(|root| Counter::under(root)).collect();
    transfer_with_policy_blocking(
        operation,
        Request::Selection {
            sources: sources
                .iter()
                .map(|source| source.to_string_lossy().into_owned())
                .collect(),
            conflict_action: conflict.to_string(),
        },
        destination.to_string_lossy().into_owned(),
        id.clone(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
    .unwrap_or_else(|error| panic!("{}", error.message));
    Cost {
        counts: counters
            .iter()
            .map(Counter::counts)
            .fold(Counts::default(), |all, one| all.add(&one)),
        memory: super::execute::test_faults::memory_held_by(&id)
            .expect("the pass said what it held"),
    }
}

/// One benchmark case: what is transferred and how.
struct Case {
    name: &'static str,
    /// Builds the source under `data`, of the scale given; returns the
    /// selected items.
    build: fn(&Path, Scale) -> Vec<PathBuf>,
    operation: &'static str,
    conflict: &'static str,
    /// Prepares a fresh destination from the selected items before a run
    /// (not timed).
    prepare: fn(&[PathBuf], &Path),
    /// Whether every run needs a new source (a move takes it away).
    rebuild: bool,
    /// "Bypass the Windows cache for large files" is on.
    past_the_cache: bool,
    /// The large file keeps checkpoints, one for every 64 MiB however
    /// little time has passed. The app takes one when 15 seconds have
    /// passed as well, so this is the most they can cost. Such a file is
    /// also flushed between two checkpoints, as often as the app flushes
    /// it on these drives. The other cases take no checkpoint and make
    /// none of those flushes, whatever time they need: beside this one
    /// they say what both cost between these two drives.
    checkpoints: bool,
    /// The copy is made in Checksum mode: every byte is hashed as it is
    /// read, and the copy is read back from the drive and hashed again.
    checksum: bool,
}

const KIB: usize = 1024;
const MIB: usize = 1024 * KIB;

fn env_usize(name: &str, default: usize) -> usize {
    std::env::var(name)
        .ok()
        .and_then(|value| value.trim().parse().ok())
        .unwrap_or(default)
}

/// How large the cases are.
#[derive(Clone, Copy)]
struct Scale {
    small_files: usize,
    medium_files: usize,
    large_mib: usize,
}

impl Scale {
    /// The benchmark's: `SUMAFILE_BENCH_SMALL_FILES` (3000),
    /// `SUMAFILE_BENCH_MEDIUM_FILES` (300) and `SUMAFILE_BENCH_LARGE_MIB`
    /// (1024).
    fn from_env() -> Self {
        Self {
            small_files: env_usize("SUMAFILE_BENCH_SMALL_FILES", 3_000),
            medium_files: env_usize("SUMAFILE_BENCH_MEDIUM_FILES", 300),
            large_mib: env_usize("SUMAFILE_BENCH_LARGE_MIB", 1024),
        }
    }
}

/// Contents that do not compress or deduplicate into nothing.
fn contents(seed: usize, length: usize) -> Vec<u8> {
    let mut state = (seed as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1;
    (0..length)
        .map(|_| {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            state as u8
        })
        .collect()
}

fn write_files(folder: &Path, count: usize, length: usize, seed: usize) {
    fs::create_dir_all(folder).unwrap();
    for index in 0..count {
        fs::write(
            folder.join(format!("file-{index:05}.bin")),
            contents(seed + index, length),
        )
        .unwrap();
    }
}

fn tree_in_folders(data: &Path, folders: usize, per_folder: usize, length: usize) -> Vec<PathBuf> {
    let tree = data.join("tree");
    for folder in 0..folders {
        write_files(
            &tree.join(format!("folder-{folder:04}")),
            per_folder,
            length,
            folder * per_folder,
        );
    }
    vec![tree]
}

fn nothing(_: &[PathBuf], destination: &Path) {
    fs::create_dir_all(destination).unwrap();
}

/// The destination already holds a copy of every file: a second run of the
/// same copy, with Skip.
fn holds_a_copy(sources: &[PathBuf], destination: &Path) {
    fs::create_dir_all(destination).unwrap();
    transfer(
        "copy",
        sources.to_vec(),
        destination,
        "error",
        Policy::default(),
    )
    .expect("the first copy succeeds");
}

/// The destination holds the selected folder and all its subfolders, empty:
/// a move into it merges, file by file.
fn holds_the_folders(sources: &[PathBuf], destination: &Path) {
    for source in sources {
        let target = destination.join(source.file_name().unwrap());
        for entry in fs::read_dir(source).unwrap() {
            let entry = entry.unwrap();
            if entry.file_type().unwrap().is_dir() {
                fs::create_dir_all(target.join(entry.file_name())).unwrap();
            }
        }
    }
}

fn one_large_file(data: &Path, scale: Scale) -> Vec<PathBuf> {
    let file = data.join("large.bin");
    fs::create_dir_all(data).unwrap();
    let mut written = fs::File::create(&file).unwrap();
    let block = contents(7, 4 * MIB);
    for start in (0..scale.large_mib).step_by(4) {
        let remaining = (scale.large_mib - start).min(4) * MIB;
        std::io::Write::write_all(&mut written, &block[..remaining]).unwrap();
    }
    vec![file]
}

fn cases() -> Vec<Case> {
    vec![
        Case {
            name: "small-one-folder",
            build: |data, scale| {
                let folder = data.join("tree");
                write_files(&folder, scale.small_files, 4 * KIB, 0);
                vec![folder]
            },
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "small-300-folders",
            build: |data, scale| {
                tree_in_folders(data, 300, (scale.small_files / 300).max(1), 4 * KIB)
            },
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "one-file-folders",
            build: |data, scale| tree_in_folders(data, scale.small_files, 1, 4 * KIB),
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "medium-files",
            build: |data, scale| {
                let folder = data.join("tree");
                write_files(&folder, scale.medium_files, 3 * MIB, 0);
                vec![folder]
            },
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "one-large-file",
            build: one_large_file,
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        // The same file with "Bypass the Windows cache for large files" on:
        // beside the case above, it says whether the setting helps between
        // these two drives.
        Case {
            name: "one-large-file-no-cache",
            build: one_large_file,
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: true,
            checkpoints: false,
            checksum: false,
        },
        // The same file once more with a checkpoint for every 64 MiB: a
        // flush of the file and a line in its record each
        // (`sumafile_transfer::resume`).
        Case {
            name: "one-large-file-checkpoints",
            build: one_large_file,
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: true,
            checksum: false,
        },
        // The same file in Checksum mode: beside `one-large-file` it says
        // what hashing every byte twice and reading the copy back cost
        // between these two drives. On drives slower than the hash that is
        // the second read; on faster ones the hash shows too.
        Case {
            name: "one-large-file-checksum",
            build: one_large_file,
            operation: "copy",
            conflict: "error",
            prepare: nothing,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: true,
        },
        Case {
            name: "skip-all-300-folders",
            build: |data, scale| {
                tree_in_folders(data, 300, (scale.small_files / 300).max(1), 4 * KIB)
            },
            operation: "copy",
            conflict: "skip",
            prepare: holds_a_copy,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "copied-again-300-folders",
            build: |data, scale| {
                tree_in_folders(data, 300, (scale.small_files / 300).max(1), 4 * KIB)
            },
            operation: "copy",
            conflict: "error",
            prepare: holds_a_copy,
            rebuild: false,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
        Case {
            name: "merge-move-300-folders",
            build: |data, scale| {
                tree_in_folders(data, 300, (scale.small_files / 300).max(1), 4 * KIB)
            },
            operation: "move",
            conflict: "error",
            prepare: holds_the_folders,
            rebuild: true,
            past_the_cache: false,
            checkpoints: false,
            checksum: false,
        },
    ]
}

/// Files and bytes under `paths`.
fn size_of(paths: &[PathBuf]) -> (u64, u64) {
    let mut files = 0;
    let mut bytes = 0;
    let mut pending: Vec<PathBuf> = paths.to_vec();
    while let Some(path) = pending.pop() {
        let meta = fs::symlink_metadata(&path).unwrap();
        if meta.is_dir() {
            pending.extend(fs::read_dir(&path).unwrap().map(|e| e.unwrap().path()));
        } else {
            files += 1;
            bytes += meta.len();
        }
    }
    (files, bytes)
}

fn median(mut times: Vec<Duration>) -> Duration {
    times.sort();
    times[times.len() / 2]
}

/// Reproduce the expensive tail of a Skip move separately from setup.
/// All files must survive. A second measurement exercises the path index
/// when each directory is itself a selected root.
fn skipped_move_cleanup(root: &Path, folders: usize, per_folder: usize, runs: usize) {
    use sumafile_transfer::staging::{
        capture_source_version_for_path, delete_verified_source_tree, TreeCopyManifest,
    };

    let tree = tree_in_folders(root, folders, per_folder, 1).remove(0);
    let mut manifest = TreeCopyManifest::default();
    let mut skipped = Vec::with_capacity(folders * per_folder);
    for path in std::iter::once(tree.clone())
        .chain((0..folders).map(|i| tree.join(format!("folder-{i:04}"))))
    {
        let version =
            capture_source_version_for_path(&path).expect("can identify the source folder");
        if path != tree {
            skipped.extend((0..per_folder).map(|i| path.join(format!("file-{i:05}.bin"))));
        }
        manifest.source_dirs.push((path, version));
    }
    let mut cleanup = Vec::new();
    let mut lookup = Vec::new();
    for _ in 0..runs {
        let start = Instant::now();
        delete_verified_source_tree(&tree, &manifest, &skipped)
            .expect("every retained folder has a skipped file");
        cleanup.push(start.elapsed());

        let mut unsorted = skipped.clone();
        unsorted.reverse();
        let start = Instant::now();
        unsorted.sort_unstable();
        let total: usize = manifest
            .source_dirs
            .iter()
            .skip(1)
            .map(|(path, _)| {
                let found = super::failures_under(&unsorted, path);
                assert_eq!(found.len(), per_folder);
                found.len()
            })
            .sum();
        lookup.push(start.elapsed());
        assert_eq!(total, skipped.len());
    }
    assert!(skipped
        .iter()
        .all(|path| path.metadata().is_ok_and(|m| m.len() == 1)));
    println!("Move cleanup | {folders} folders | {} skipped files | median {:.4} s | independent root lookup including sort {:.4} s | all files retained",
        skipped.len(), median(cleanup).as_secs_f64(), median(lookup).as_secs_f64());
}

#[test]
fn skipped_move_benchmark_retains_all_sample_files() {
    let root = std::env::temp_dir().join(format!(
        "sf-skip-{}",
        super::generate_transfer_operation_id()
    ));
    skipped_move_cleanup(&root, 8, 10, 2);
    fs::remove_dir_all(root).unwrap();
}

// Validate the whole selection before creating any benchmark files. An empty
// variable or a typo used to let the benchmark pass with missing measurements.
fn selected_cases(selection: Option<&str>) -> Result<Vec<Case>, String> {
    let mut available = cases();
    let Some(selection) = selection else {
        return Ok(available);
    };
    let names: Vec<_> = selection.split(',').map(str::trim).collect();
    for &name in &names {
        if name.is_empty() {
            return Err("empty case name. Unset SUMAFILE_BENCH_CASES to run all cases".into());
        }
        if !available.iter().any(|case| case.name == name) {
            return Err(format!("unknown case {name:?}"));
        }
    }
    available.retain(|case| names.contains(&case.name));
    Ok(available)
}

#[test]
fn benchmark_rejects_empty_or_unknown_cases_before_copying() {
    for list in [
        "",
        " ",
        "small-one-folder,",
        "typo",
        "small-one-folder, typo",
    ] {
        assert!(selected_cases(Some(list)).is_err(), "{list:?}");
    }
}

#[test]
fn benchmark_selects_each_requested_case_once() {
    let names = |selection| {
        selected_cases(selection)
            .unwrap()
            .into_iter()
            .map(|case| case.name)
            .collect::<Vec<_>>()
    };
    assert_eq!(names(None).len(), cases().len());
    assert_eq!(
        names(Some(" medium-files, small-one-folder, medium-files ")),
        ["small-one-folder", "medium-files"]
    );
}

/// Times whole transfers. Not run with the other tests; see the top of this
/// file and `docs/development/TRANSFER_BENCHMARKS.md`.
///
/// - `SUMAFILE_BENCH_ROOT`: where the source is built and copied to, on the
///   drive to measure. The system temporary folder when not set.
/// - `SUMAFILE_BENCH_DST_ROOT`: where to copy to instead, to measure between
///   two drives or to a share.
/// - `SUMAFILE_BENCH_CASES`: the cases to run, separated by commas. All when
///   not set.
/// - `SUMAFILE_BENCH_RUNS`: runs per case and setting; the median is shown.
///   3 when not set.
/// - `SUMAFILE_BENCH_SMALL_FILES` (3000) and `SUMAFILE_BENCH_LARGE_MIB` (1024):
///   the sizes of the cases.
/// - `SUMAFILE_BENCH_MODE`: `automatic` (the default setting) or a number, a
///   custom limit of that many files at once.
#[test]
#[ignore = "a benchmark: run it on purpose, with --ignored"]
fn transfer_benchmark() {
    let selection =
        std::env::var_os("SUMAFILE_BENCH_CASES").map(|s| s.to_string_lossy().into_owned());
    let chosen = selected_cases(selection.as_deref())
        .unwrap_or_else(|error| panic!("SUMAFILE_BENCH_CASES: {error}"));
    let root = std::env::var_os("SUMAFILE_BENCH_ROOT")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join(format!(
            "sumafile-bench-{}",
            super::generate_transfer_operation_id()
        ));
    let destination_root = std::env::var_os("SUMAFILE_BENCH_DST_ROOT")
        .map(|path| {
            PathBuf::from(path).join(format!(
                "sumafile-bench-{}",
                super::generate_transfer_operation_id()
            ))
        })
        .unwrap_or_else(|| root.join("destination"));
    fs::create_dir_all(&root).unwrap();
    fs::create_dir_all(&destination_root).unwrap();
    // Learned settings go to a database of the benchmark's own, never the
    // app's: the folder alone is not enough, as the settings store takes the
    // first folder that already holds a database, which on a PC with SumaFile
    // installed is the app's own (and the runs forget what it learned).
    let app_data = std::env::var_os("SIMPLEFILE_APP_DATA_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| root.join("app-data"));
    if std::env::var_os("SIMPLEFILE_APP_DATA_DIR").is_none() {
        std::env::set_var("SIMPLEFILE_APP_DATA_DIR", &app_data);
    }
    if std::env::var_os("SIMPLEFILE_METADATA_DB").is_none() {
        std::env::set_var("SIMPLEFILE_METADATA_DB", app_data.join("metadata.db"));
    }
    // What the app does on these drives: one task at a time on a hard disk,
    // not what a test's "unknown" drive gets.
    super::adaptive::schedule_by_the_drives_of_this_machine();
    let runs = env_usize("SUMAFILE_BENCH_RUNS", 3).max(1);
    let scale = Scale::from_env();
    let mode = std::env::var("SUMAFILE_BENCH_MODE").unwrap_or_default();
    let policy = |flush: bool, past_the_cache: bool, checksum: bool| {
        let mut policy = Policy {
            flush_on_close: flush,
            direct_io: past_the_cache,
            ..Policy::default()
        };
        if checksum {
            policy.check_mode = tuning::CheckMode::Checksum;
        }
        if let Ok(limit) = mode.trim().parse::<usize>() {
            policy.mode = Mode::Manual;
            policy.manual_concurrency = limit;
        }
        policy
    };

    println!(
        "SumaFile transfer benchmark: {} to {}, {runs} runs per case, mode {}",
        root.display(),
        destination_root.display(),
        if mode.is_empty() { "automatic" } else { &mode }
    );
    for case in chosen {
        let data = root.join("data").join(case.name);
        let mut sources = (case.build)(&data, scale);
        let (files, bytes) = size_of(&sources);
        // A move takes its source away: every run after the first, of either
        // flush setting, gets a new one.
        let mut consumed = false;
        for flush in [true, false] {
            let mut times = Vec::new();
            let mut counts = Counts::default();
            let mut memory = 0;
            for run in 0..runs {
                if case.rebuild && consumed {
                    let _ = fs::remove_dir_all(&data);
                    sources = (case.build)(&data, scale);
                }
                consumed = true;
                let destination = destination_root.join(format!("{}-{run}", case.name));
                // A checkpoint for every 64 MiB, or none at all.
                let step = sumafile_transfer::resume::CHECKPOINT_BYTES;
                let (from, every) = if case.checkpoints {
                    (sumafile_transfer::resume::RESUMABLE_FROM, step)
                } else {
                    (u64::MAX, u64::MAX)
                };
                super::execute::test_faults::resumable_under(&destination, from, every);
                (case.prepare)(&sources, &destination);
                if std::env::var("SUMAFILE_BENCH_LEARNING").as_deref() != Ok("retained") {
                    tuning::forget_learning().unwrap();
                }
                // One counter for a destination inside the root, which would
                // otherwise be counted twice.
                let roots: Vec<&Path> = if destination_root.starts_with(&root) {
                    vec![&root]
                } else {
                    vec![&root, &destination_root]
                };
                let started = Instant::now();
                let cost = transfer_costing(
                    case.operation,
                    sources.clone(),
                    &destination,
                    case.conflict,
                    policy(flush, case.past_the_cache, case.checksum),
                    &roots,
                );
                times.push(started.elapsed());
                counts = cost.counts;
                memory = memory.max(cost.memory);
                let _ = fs::remove_dir_all(&destination);
            }
            let time = median(times.clone());
            let seconds = time.as_secs_f64().max(1e-9);
            let per_file = |op: Op| counts.get(op) as f64 / files.max(1) as f64;
            println!(
                "{:<24} flush {:<3} {:>6} files {:>9.1} MiB  median {:>8.3} s (of {})  {:>8.0} files/s {:>8.1} MiB/s  per file: {} = {:.1} Windows calls  buffers held at most {:.1} MiB",
                case.name,
                if flush { "on" } else { "off" },
                files,
                bytes as f64 / MIB as f64,
                seconds,
                times
                    .iter()
                    .map(|time| format!("{:.3}", time.as_secs_f64()))
                    .collect::<Vec<_>>()
                    .join(", "),
                files as f64 / seconds,
                bytes as f64 / MIB as f64 / seconds,
                Op::ALL
                    .iter()
                    .filter(|op| counts.get(**op) > 0)
                    .map(|op| format!("{op:?} {:.2}", per_file(*op)))
                    .collect::<Vec<_>>()
                    .join(", "),
                counts.windows_calls() as f64 / files.max(1) as f64,
                memory as f64 / MIB as f64,
            );
        }
        let _ = fs::remove_dir_all(&data);
    }
    if std::env::var("SUMAFILE_BENCH_CLEANUP").as_deref() == Ok("1") {
        skipped_move_cleanup(&root.join("move-cleanup"), 8_000, 10, runs);
    }
    let _ = fs::remove_dir_all(&destination_root);
    let _ = fs::remove_dir_all(&root);
}

/// What every benchmark case may cost, at [`BUDGET_SCALE`], with the default
/// settings but one stream per file and four files at a time: the calls it
/// makes and the most its buffers hold at once. "Flush to disk before
/// finishing each file" is off by default, so a copied file is not flushed
/// before it gets its name; with it on, each copied file costs one flush
/// more, which the test of one small file's operations checks. A change
/// that makes a transfer do more (another flush for every file, the source
/// read twice, a listing per file, a bigger buffer) fails here, on every
/// run, where a timing would only be
/// noise on a shared machine. Speed and the processor's time are what the
/// benchmark itself measures, on real drives.
struct Budget {
    case: &'static str,
    /// Read, Write, Flush, Rename, Delete, CreateDir and List: the same on
    /// every platform, and exact.
    structural: [u64; 7],
    /// Stat, Query, Open, Set and Lock together: exact where they were
    /// measured. Windows also queries the source for extended attributes and named streams.
    metadata: u64,
    /// What Windows does instead, where that was measured on Windows (CI run
    /// 47202436574): the structural calls and the others, exactly.
    windows: Option<([u64; 7], u64)>,
    /// The most the buffers may hold at once: four files, each charged its
    /// buffers (one of its own size for a file smaller than the 4 MiB
    /// buffer, three for a larger one) and 128 KiB besides.
    memory: usize,
}

/// The size the cases are run at for [`BUDGETS`]: a few seconds in all.
const BUDGET_SCALE: Scale = Scale {
    // Few enough that the lines of one folder's record stay under the size
    // at which a fresh record takes over (256 KiB), however long the
    // machine's temporary folder makes the paths in them: a second record
    // would cost calls of its own, by the length of a path.
    small_files: 200,
    medium_files: 6,
    large_mib: 160,
};

const STRUCTURAL: [Op; 7] = [
    Op::Read,
    Op::Write,
    Op::Flush,
    Op::Rename,
    Op::Delete,
    Op::CreateDir,
    Op::List,
];
const METADATA: [Op; 5] = [Op::Stat, Op::Query, Op::Open, Op::Set, Op::Lock];

/// A small file is charged 4 KiB and 128 KiB, four at a time.
const SMALL: usize = 4 * (4 * KIB + 128 * KIB);
/// A medium file (3 MiB, under the buffer) is charged its own size and 128 KiB.
const MEDIUM: usize = 4 * (3 * MIB + 128 * KIB);
/// The large file is charged three 4 MiB buffers and 128 KiB.
const LARGE: usize = 3 * 4 * MIB + 128 * KIB;

const BUDGETS: [Budget; 11] = [
    // Each file: one read, the record's line and the data, no flush, one
    // rename. The folder: its record deleted, created, listed.
    Budget {
        case: "small-one-folder",
        structural: [200, 400, 0, 200, 1, 1, 2],
        metadata: 1607,
        windows: None,
        memory: SMALL,
    },
    // A folder below one the pass created is created without a look:
    // nothing can have its name.
    Budget {
        case: "small-300-folders",
        structural: [300, 600, 0, 300, 300, 301, 302],
        metadata: 4205,
        windows: None,
        memory: SMALL,
    },
    Budget {
        case: "one-file-folders",
        structural: [200, 400, 0, 200, 200, 201, 202],
        metadata: 2805,
        windows: None,
        memory: SMALL,
    },
    Budget {
        case: "medium-files",
        structural: [6, 12, 0, 6, 1, 1, 2],
        metadata: 55,
        windows: None,
        memory: MEDIUM,
    },
    // 160 MiB in forty reads of 4 MiB.
    Budget {
        case: "one-large-file",
        structural: [40, 41, 0, 1, 1, 0, 1],
        metadata: 12,
        windows: None,
        memory: LARGE,
    },
    Budget {
        case: "one-large-file-no-cache",
        structural: [40, 41, 0, 1, 1, 0, 1],
        metadata: 12,
        windows: None,
        memory: LARGE,
    },
    // The file is flushed for every 16 MiB written, nine times before its
    // end. Checkpoints at 64 and 128 MiB, where it is flushed either way: a
    // line of the record each, written after a read of the record's last
    // byte and flushed, as the record's first line is. The end of the file
    // is not flushed, and so is no checkpoint. That is the 40 reads and 2
    // more, the 40 writes and 3 more, and 9 and 3 flushes.
    Budget {
        case: "one-large-file-checkpoints",
        structural: [42, 43, 12, 1, 1, 0, 3],
        metadata: 12,
        windows: None,
        memory: LARGE,
    },
    // Checksum mode hashes what the copy reads, so the copy itself is the
    // same forty reads, and it is flushed whatever the flush setting says;
    // the copy is then opened once more and read back.
    // Those reads are counted where they go past the Windows cache, which is
    // on Windows alone: there the case is held to what it renames, deletes,
    // creates and lists, like the case that copies past the cache.
    Budget {
        case: "one-large-file-checksum",
        structural: [40, 41, 1, 1, 1, 0, 1],
        metadata: 13,
        windows: None,
        memory: LARGE,
    },
    // Nothing is read or written, and no file is looked at: each of the 301
    // folders is listed at the source and at the destination, and the two
    // listings answer for every file. The destination's listing also says
    // that no interrupted transfer left a record there, and which of the
    // folder's own folders are there: only the selected folder, which
    // nothing has listed, is looked at itself.
    Budget {
        case: "skip-all-300-folders",
        structural: [0, 0, 0, 0, 0, 0, 603],
        metadata: 1,
        windows: None,
        memory: 0,
    },
    // The same with nothing decided: a file that is there with the same
    // size and time is done.
    Budget {
        case: "copied-again-300-folders",
        structural: [0, 0, 0, 0, 0, 0, 603],
        metadata: 1,
        windows: None,
        memory: 0,
    },
    // Each file is renamed into its folder, and the rename refuses a name
    // that is taken: with nothing decided no destination folder is listed.
    // Each is looked at and searched for what an interrupted transfer left,
    // as before there was a comparison. On Windows each source folder,
    // emptied, is removed through a handle: two opens, two queries and a
    // delete for each of the 301 folders.
    Budget {
        case: "merge-move-300-folders",
        structural: [0, 0, 0, 300, 0, 0, 603],
        metadata: 904,
        windows: Some(([0, 0, 0, 300, 301, 0, 603], 2108)),
        memory: SMALL,
    },
];

/// What [`BUDGETS`] holds the cases to; see [`Budget`].
#[test]
fn every_benchmark_case_stays_within_its_budget() {
    let mut over = Vec::new();
    for case in cases() {
        let budget = BUDGETS
            .iter()
            .find(|budget| budget.case == case.name)
            .unwrap_or_else(|| panic!("{} has no budget", case.name));
        let root = unique_root(&format!("budget_{}", case.name));
        let data = root.join("data");
        let destination = root.join("destination");
        let sources = (case.build)(&data, BUDGET_SCALE);
        let (files, _) = size_of(&sources);
        let (from, every) = if case.checkpoints {
            (
                sumafile_transfer::resume::RESUMABLE_FROM,
                sumafile_transfer::resume::CHECKPOINT_BYTES,
            )
        } else {
            (u64::MAX, u64::MAX)
        };
        super::execute::test_faults::resumable_under(&destination, from, every);
        // The step between two flushes of a file that keeps checkpoints is
        // held at the one the app begins with: left to itself it follows
        // how long the flushes take on the machine the test runs on.
        super::execute::test_faults::flush_step_under(
            &destination,
            sumafile_transfer::resume::FLUSH_STEP_FIRST,
        );
        (case.prepare)(&sources, &destination);
        let cost = transfer_costing(
            case.operation,
            sources,
            &destination,
            case.conflict,
            Policy {
                mode: Mode::Manual,
                manual_concurrency: 4,
                multi_thread_streams: 0,
                direct_io: case.past_the_cache,
                check_mode: if case.checksum {
                    tuning::CheckMode::Checksum
                } else {
                    Policy::default().check_mode
                },
                ..Policy::default()
            },
            &[&root],
        );
        let _ = fs::remove_dir_all(&root);

        let structural = STRUCTURAL.map(|op| cost.counts.get(op));
        let metadata: u64 = METADATA.iter().map(|op| cost.counts.get(*op)).sum();
        // Past the cache, Windows reads and writes through a routine of its
        // own; elsewhere the case is the ordinary copy. Checksum mode reads
        // its copy back through that routine.
        let own_routine = cfg!(windows) && (case.past_the_cache || case.checksum);
        let (structural_fits, metadata_fits) = match budget.windows.filter(|_| cfg!(windows)) {
            Some((windows_structural, windows_metadata)) => (
                structural == windows_structural,
                metadata == windows_metadata,
            ),
            None if own_routine => (structural[3..] == budget.structural[3..], true),
            // Windows asks one more question of each copied file than the
            // budget's system does (its extended attributes and its named
            // streams are two queries), and its folder-level counts were
            // never measured case by case: at most one call more per file,
            // the allowance Windows CI passed before the rebuild doubled it.
            None if cfg!(windows) => (
                structural == budget.structural,
                metadata <= budget.metadata + files,
            ),
            None => (structural == budget.structural, metadata == budget.metadata),
        };
        if !structural_fits || !metadata_fits || cost.memory > budget.memory {
            over.push(format!(
                "{}: structural {structural:?} (budget {:?}), metadata {metadata} (budget {}), memory {} (budget {}); {}",
                case.name,
                budget.structural,
                budget.metadata,
                cost.memory,
                budget.memory,
                cost.counts.describe()
            ));
        }
    }
    assert!(over.is_empty(), "over budget:\n{}", over.join("\n"));
}

#[test]
fn first_publication_requires_a_file_and_excludes_settled_and_skipped_entries() {
    let root = unique_root("first_publication");
    let input = root.join("input");
    let out = root.join("out");
    fs::create_dir_all(&input).unwrap();
    fs::create_dir_all(&out).unwrap();
    let existing = input.join("old.txt");
    fs::write(&existing, b"old").unwrap();

    let run = |operation, sources, conflict, direct| {
        watch_files(&out);
        transfer(
            operation,
            sources,
            &out,
            conflict,
            Policy {
                inplace: direct,
                recycle_replaced: false,
                ..Policy::default()
            },
        )
        .unwrap();
        first_files()
    };
    let first = run("copy", vec![input.clone()], "error", false);
    assert!(first.dispatched.unwrap() <= first.published.unwrap());
    assert!(run("copy", vec![input.clone()], "replace-different", false)
        .published
        .is_none());
    fs::write(out.join("old.txt"), b"previous").unwrap();
    assert!(run("copy", vec![existing.clone()], "skip", false)
        .published
        .is_none());

    let direct = input.join("direct.txt");
    fs::write(&direct, b"direct").unwrap();
    let first = run("copy", vec![existing.clone(), direct], "skip", true);
    assert!(first.dispatched.unwrap() <= first.published.unwrap());
    assert_eq!(fs::read(out.join("direct.txt")).unwrap(), b"direct");
    assert_eq!(fs::read(out.join("old.txt")).unwrap(), b"previous");

    assert!(run("copy", vec![existing], "replace", false)
        .published
        .is_some());
    assert_eq!(fs::read(out.join("old.txt")).unwrap(), b"old");
    let renamed = input.join("renamed.txt");
    fs::write(&renamed, b"renamed").unwrap();
    assert!(run("move", vec![renamed.clone()], "error", false)
        .published
        .is_some());
    assert!(!renamed.exists());
    assert_eq!(fs::read(out.join("renamed.txt")).unwrap(), b"renamed");
    fs::remove_dir_all(root).unwrap();
}

/// One timed copy of a caller-prepared corpus. The caller owns generation, ordering,
/// verification, and cleanup. Accept only a new destination child for every writer.
#[cfg(windows)]
#[test]
#[ignore = "run by the paired hardware benchmark kit"]
fn paired_hardware_copy() {
    let get = |name: &str| PathBuf::from(std::env::var_os(name).expect(name));
    let src = get("SUMAFILE_PAIR_SOURCE");
    let dst = get("SUMAFILE_PAIR_DESTINATION");
    // Without it, an installed SumaFile's database in %APPDATA% is found
    // first, and the runs would read and change the app's learned settings.
    assert!(
        std::env::var_os("SIMPLEFILE_METADATA_DB").is_some(),
        "SIMPLEFILE_METADATA_DB must name the benchmark's own settings database"
    );
    fs::create_dir(&dst).expect("a fresh output directory is required");
    let seed = std::env::var_os("SUMAFILE_PAIR_SEED").map(PathBuf::from);
    if let Some(seed) = &seed {
        fs::rename(seed, dst.join(src.file_name().unwrap())).expect("install merge fixture");
    }
    let strategy = std::env::var("SUMAFILE_PAIR_WRITER").unwrap();
    let moving = std::env::var("SUMAFILE_PAIR_OPERATION").as_deref() == Ok("move");
    let operation = if moving { "move" } else { "copy" };
    // Opening the selection belongs to the caller, outside the engine timer.
    let selected = src.ends_with("small-selected-files").then(|| {
        let mut files: Vec<_> = fs::read_dir(&src)
            .unwrap()
            .map(|entry| entry.unwrap().path().to_string_lossy().into_owned())
            .collect();
        files.sort();
        let target = dst.join(src.file_name().unwrap());
        fs::create_dir(&target).unwrap();
        (files, target)
    });
    MEASURING.store(true, std::sync::atomic::Ordering::Relaxed);
    let start = Instant::now();
    match strategy.as_str() {
        "SumaFile" | "SumaFile sparse" | "SumaFile clone" | "SumaFile concurrent" => {
            if let Some(route @ ("sparse" | "clone")) = strategy.strip_prefix("SumaFile ") {
                std::env::set_var("SUMAFILE_NATIVE_TRIAL", route);
            }
            super::adaptive::schedule_by_the_drives_of_this_machine();
            let mut policy = Policy::default();
            if let Some(n) = std::env::var("SUMAFILE_PAIR_CONCURRENCY")
                .ok()
                .and_then(|n| n.parse().ok())
            {
                policy.mode = Mode::Manual;
                policy.max_concurrency = n;
                policy.manual_concurrency = n;
            }
            if let Some(n) = std::env::var("SUMAFILE_PAIR_BUFFER_KIB")
                .ok()
                .and_then(|n| n.parse().ok())
            {
                policy.buffer_size_kib = n;
            }
            // The row "SumaFile" is measured with every file flushed before
            // it gets its name, which the default settings leave out.
            // robocopy and Explorer leave every file to Windows to write
            // later, as the row "SumaFile flush off" does; a move flushes
            // each file whatever this says (must_sync).
            policy.flush_on_close = true;
            if std::env::var("SUMAFILE_PAIR_FLUSH").as_deref() == Ok("off") {
                policy.flush_on_close = false;
            }
            let first = std::sync::OnceLock::new();
            let source_probes = std::sync::atomic::AtomicUsize::new(0);
            watch_files(&dst);
            // Replacement fixtures are disposable. Keep generated files out of the user's Recycle Bin.
            if seed.is_some() {
                policy.recycle_replaced = false;
            }
            let conflicts = match (seed.is_some(), moving) {
                (false, _) => "error",
                (true, false) => "replace-different",
                (true, true) => "replace",
            };
            let run = |sources: Vec<String>, target: &Path| {
                super::plan::SOURCE_PROBES.set((0, 0));
                let target = target.to_string_lossy().into_owned();
                std::hint::black_box(crate::preflight::check(&sources, &target, operation));
                transfer_with_policy_blocking(
                    operation,
                    Request::Selection {
                        sources,
                        conflict_action: conflicts.into(),
                    },
                    target,
                    super::generate_transfer_operation_id(),
                    Arc::new(AtomicBool::new(false)),
                    &|update| {
                        if update.current_files > 0 {
                            first.get_or_init(|| start.elapsed());
                        }
                    },
                    &|_| {},
                    &|| policy.clone(),
                )
                .expect("SumaFile transfer");
                source_probes.fetch_add(
                    super::plan::SOURCE_PROBES.get().0,
                    std::sync::atomic::Ordering::Relaxed,
                );
            };
            let folder = |source: &Path, target: &Path| {
                run(vec![source.to_string_lossy().into_owned()], target)
            };
            if let Some((files, target)) = selected {
                run(files, &target);
                if moving {
                    fs::remove_dir(&src).expect("only an empty selection parent may remain");
                }
            } else if strategy == "SumaFile concurrent" {
                let target = dst.join(src.file_name().unwrap());
                fs::create_dir(&target).expect("new competing-job destination");
                std::thread::scope(|scope| {
                    let a = scope.spawn(|| folder(&src.join("job-a"), &target));
                    folder(&src.join("job-b"), &target);
                    a.join().expect("first competing job");
                });
                if moving {
                    fs::remove_dir(&src).expect("only an empty fixture parent may remain");
                }
            } else {
                folder(&src, &dst);
            }
            let files = first_files();
            println!("SUMAFILE_PLANNING_PROBES {}", source_probes.into_inner());
            if let Some(elapsed) = first.get() {
                println!(
                    "SUMAFILE_FIRST_PROGRESS_SECONDS {:.9}",
                    elapsed.as_secs_f64()
                );
            }
            if let Some(dispatched) = files.dispatched {
                println!(
                    "SUMAFILE_FIRST_DISPATCH_SECONDS {:.9}",
                    dispatched.duration_since(start).as_secs_f64()
                );
            }
            if let Some(published) = files.published {
                println!(
                    "SUMAFILE_FIRST_PUBLICATION_SECONDS {:.9}",
                    published.duration_since(start).as_secs_f64()
                );
            }
        }
        "CopyFile2" if !moving => native_path_trial(&src, &dst).expect("native staged copy trial"),
        "Explorer" => shell_copy(&src, &dst, moving).expect("Shell operation"),
        _ => panic!("unknown writer {strategy}"),
    }
    println!(
        "SUMAFILE_SERVER_BYTES {}",
        OFFLOADED_BYTES.load(std::sync::atomic::Ordering::Relaxed)
    );
    println!(
        "SUMAFILE_RESUMED_BYTES {}",
        REUSED_BYTES.load(std::sync::atomic::Ordering::Relaxed)
    );
    println!("SUMAFILE_PAIR_SECONDS {:.9}", start.elapsed().as_secs_f64());
    for (name, total) in ["read", "write", "flush", "verify", "publish", "retire"]
        .iter()
        .zip(&PHASE_NS)
    {
        println!(
            "SUMAFILE_PHASE_NS {name} {}",
            total.load(std::sync::atomic::Ordering::Relaxed)
        );
    }
}

#[cfg(windows)]
#[path = "shell_progress.rs"]
mod shell_progress;

#[cfg(windows)]
fn shell_copy(src: &Path, dst: &Path, moving: bool) -> windows::core::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows::core::PCWSTR;
    use windows::Win32::{System::Com::*, UI::Shell::*};
    let wide = |path: &Path| {
        path.as_os_str()
            .encode_wide()
            .chain(Some(0))
            .collect::<Vec<_>>()
    };
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
        // Release the COM interfaces before uninitializing this apartment, including on error.
        let result = (|| {
            let op: IFileOperation = CoCreateInstance(&FileOperation, None, CLSCTX_INPROC_SERVER)?;
            let src: IShellItem = SHCreateItemFromParsingName(PCWSTR(wide(src).as_ptr()), None)?;
            let dst: IShellItem = SHCreateItemFromParsingName(PCWSTR(wide(dst).as_ptr()), None)?;
            op.SetOperationFlags(
                FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOFX_EARLYFAILURE,
            )?;
            let outcomes = shell_progress::Outcomes::default();
            let sink: IFileOperationProgressSink = shell_progress::Sink(outcomes.clone()).into();
            let cookie = op.Advise(&sink)?;
            if moving {
                op.MoveItem(&src, &dst, PCWSTR::null(), None)?;
            } else {
                op.CopyItem(&src, &dst, PCWSTR::null(), None)?;
            }
            let performed = op.PerformOperations();
            op.Unadvise(cookie)?;
            performed?;
            outcomes.check()?;
            if op.GetAnyOperationsAborted()?.as_bool() {
                return Err(windows::core::Error::from_hresult(
                    windows::Win32::Foundation::E_ABORT,
                ));
            }
            Ok(())
        })();
        CoUninitialize();
        result
    }
}

#[cfg(windows)]
fn native_path_trial(src: &Path, dst: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{
        CopyFile2, COPYFILE2_EXTENDED_PARAMETERS, COPY_FILE_FAIL_IF_EXISTS,
    };
    let wide = |p: &Path| {
        p.as_os_str()
            .encode_wide()
            .chain(Some(0))
            .collect::<Vec<_>>()
    };
    // CopyFile2 creates its own destination. The experiment runs in a newly-created
    // private work directory, then publishes by exclusive rename. Never feed it a live lease.
    let stage = dst.join(format!(
        "native-trial-{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir(&stage)?;
    let child = dst.join(src.file_name().ok_or(std::io::ErrorKind::InvalidInput)?);
    let entries = fs::read_dir(src)?.collect::<Result<Vec<_>, _>>()?;
    if entries.len() != 1 || !entries[0].file_type()?.is_file() {
        return Err(std::io::ErrorKind::InvalidInput.into());
    }
    let source = entries[0].path();
    let staged = stage.join(entries[0].file_name());
    let params = COPYFILE2_EXTENDED_PARAMETERS {
        dwSize: std::mem::size_of::<COPYFILE2_EXTENDED_PARAMETERS>() as u32,
        dwCopyFlags: COPY_FILE_FAIL_IF_EXISTS,
        ..Default::default()
    };
    let status = unsafe { CopyFile2(wide(&source).as_ptr(), wide(&staged).as_ptr(), &params) };
    if status < 0 {
        return Err(std::io::Error::other(format!(
            "CopyFile2 HRESULT {status:#010x}"
        )));
    }
    fs::OpenOptions::new()
        .write(true)
        .open(&staged)?
        .sync_all()?;
    simplefile_core::path_conflict::rename_exclusive(&stage, &child)
}
