//! Crash tests: a transfer is stopped just before each change it makes to the
//! file system, and recovery is checked.
//!
//! A sweep runs one scenario again and again in a child process. The first
//! child is ended at its first crash point, the second at its second, and so
//! on, until a child runs to its end. The child is this test binary, started
//! for the one test [`crash_child`]; it ends with no unwinding and no
//! clean-up, as a kill does (`sumafile_transfer::ops::crash`). After each
//! stop the parent does what the user's next action would do, which is
//! recovery of the destination folders, and checks that nothing was lost:
//!
//! 1. A copy's sources are intact.
//! 2. A moved file is complete in at least one place.
//! 3. A file under a final destination name is complete.
//! 4. A name that held a file before a Replace holds the old file or the new.
//! 5. Nothing of SumaFile's is left behind.
//!
//! A second recovery must change nothing.
//!
//! Where the engine uses a second thread (a file larger than one buffer, a
//! folder scanned beside the copy) the Nth crash point is not the same point
//! in every run: each stop is a real state, and the sweep is a sample of the
//! orders. `SUMAFILE_CRASH_SWEEPS` repeats it; CI sets 3.

use super::bench::{transfer, unique_root};
use super::tuning::{Mode, Policy};
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::RwLock;
use std::time::{Duration, Instant};
use sumafile_transfer::ops::crash::{self, Entry};

/// Names the scenario a child runs. Unset, [`crash_child`] does nothing.
const SCENARIO: &str = "SUMAFILE_CRASH_SCENARIO";
/// A folder that counts as another volume than everything outside it.
const OTHER_VOLUME: &str = "SUMAFILE_CRASH_OTHER_VOLUME";
/// How often a sweep is repeated.
const SWEEPS: &str = "SUMAFILE_CRASH_SWEEPS";
/// A child that has not ended by now is given up.
const CHILD_LIMIT: Duration = Duration::from_secs(60);
/// No scenario has this many crash points; a sweep that gets here never ends.
const MOST_CRASH_POINTS: u64 = 5000;

const PARTIAL: &str = ".sumafile-partial";
const RECORD: &str = ".sumafile-partial.state";
const BACKUP: &str = ".sumafile-replace-backup";

static OTHER_VOLUMES: RwLock<Vec<PathBuf>> = RwLock::new(Vec::new());

/// From now on `folder` counts as a volume of its own in this process.
fn declare_other_volume(folder: &Path) {
    let mut volumes = OTHER_VOLUMES.write().unwrap_or_else(|e| e.into_inner());
    if !volumes.iter().any(|known| known == folder) {
        volumes.push(folder.to_path_buf());
    }
}

/// Whether exactly one of the two paths lies in a folder declared to be
/// another volume. `plan::same_volume` asks this first.
pub(super) fn on_separate_volumes(left: &Path, right: &Path) -> bool {
    OTHER_VOLUMES
        .read()
        .unwrap_or_else(|e| e.into_inner())
        .iter()
        .any(|volume| left.starts_with(volume) != right.starts_with(volume))
}

/// One file of a scenario: where it comes from, where it goes, what it holds.
struct Expected {
    source: PathBuf,
    destination: PathBuf,
    content: Vec<u8>,
}

/// What a scenario transfers, and from what state.
struct Fixture {
    operation: &'static str,
    sources: Vec<PathBuf>,
    destination: PathBuf,
    conflict: &'static str,
    policy: Policy,
    files: Vec<Expected>,
    /// Files at the destination before the transfer, which a Replace
    /// replaces: their paths and what they hold.
    replaced: Vec<(PathBuf, Vec<u8>)>,
    other_volume: Option<PathBuf>,
}

struct Scenario {
    name: &'static str,
    /// The fixture under a root. It touches nothing on disk, so the child
    /// gets the same description the parent built from.
    describe: fn(&Path) -> Fixture,
}

/// Bytes that differ from place to place, so half a file is never taken for
/// a whole one and one file never for another.
fn bytes(seed: u8, length: usize) -> Vec<u8> {
    (0..length)
        .map(|index| (index as u8).wrapping_mul(31).wrapping_add(seed) ^ (index >> 8) as u8)
        .collect()
}

/// One file at a time, and a small buffer, so a file of 200 KiB is "larger
/// than one buffer" without the fixture writing megabytes for every stop.
fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        buffer_size_kib: 64,
        ..Policy::default()
    }
}

const SMALL: usize = 20 * 1024;
const LARGE: usize = 200 * 1024;

fn three_files(source: &Path, destination: &Path) -> Vec<Expected> {
    [
        ("small.bin", 1u8, SMALL),
        ("tiny.bin", 2, 1),
        ("large.bin", 3, LARGE),
    ]
    .into_iter()
    .map(|(name, seed, length)| Expected {
        source: source.join(name),
        destination: destination.join(name),
        content: bytes(seed, length),
    })
    .collect()
}

fn one_small_file_copied_fixture(root: &Path) -> Fixture {
    let source = root.join("src").join("a.txt");
    let destination = root.join("dst");
    Fixture {
        operation: "copy",
        sources: vec![source.clone()],
        destination: destination.clone(),
        conflict: "error",
        policy: one_at_a_time(),
        files: vec![Expected {
            source,
            destination: destination.join("a.txt"),
            content: bytes(7, SMALL),
        }],
        replaced: Vec::new(),
        other_volume: None,
    }
}

fn three_files_copied_with_replace_fixture(root: &Path) -> Fixture {
    let destination = root.join("dst");
    let files = three_files(&root.join("src"), &destination);
    Fixture {
        operation: "copy",
        sources: files.iter().map(|file| file.source.clone()).collect(),
        destination: destination.clone(),
        conflict: "replace",
        policy: one_at_a_time(),
        files,
        replaced: vec![
            (destination.join("small.bin"), bytes(101, 5 * 1024)),
            (destination.join("large.bin"), bytes(102, 100)),
        ],
        other_volume: None,
    }
}

fn files_moved_to_another_volume_fixture(root: &Path) -> Fixture {
    let destination = root.join("other");
    let files = three_files(&root.join("src"), &destination);
    Fixture {
        operation: "move",
        sources: files.iter().map(|file| file.source.clone()).collect(),
        destination: destination.clone(),
        conflict: "error",
        policy: one_at_a_time(),
        files,
        replaced: Vec::new(),
        other_volume: Some(destination),
    }
}

fn a_folder_moved_on_the_same_volume_fixture(root: &Path) -> Fixture {
    let folder = root.join("src").join("folder");
    let destination = root.join("dst");
    Fixture {
        operation: "move",
        sources: vec![folder.clone()],
        destination: destination.clone(),
        conflict: "error",
        policy: one_at_a_time(),
        files: [("a.txt", 11u8), ("b.txt", 12)]
            .into_iter()
            .map(|(name, seed)| Expected {
                source: folder.join(name),
                destination: destination.join("folder").join(name),
                content: bytes(seed, SMALL),
            })
            .collect(),
        replaced: Vec::new(),
        other_volume: None,
    }
}

const SCENARIOS: [Scenario; 4] = [
    Scenario {
        name: "one_small_file_copied_into_an_empty_folder",
        describe: one_small_file_copied_fixture,
    },
    Scenario {
        name: "three_files_copied_with_replace",
        describe: three_files_copied_with_replace_fixture,
    },
    Scenario {
        name: "files_moved_to_another_volume",
        describe: files_moved_to_another_volume_fixture,
    },
    Scenario {
        name: "a_folder_moved_on_the_same_volume",
        describe: a_folder_moved_on_the_same_volume_fixture,
    },
];

fn scenario(name: &str) -> &'static Scenario {
    SCENARIOS
        .iter()
        .find(|scenario| scenario.name == name)
        .unwrap_or_else(|| panic!("no crash scenario is called {name}"))
}

/// Puts the fixture's files on disk.
fn build(fixture: &Fixture) {
    fs::create_dir_all(&fixture.destination).unwrap();
    for file in &fixture.files {
        fs::create_dir_all(file.source.parent().unwrap()).unwrap();
        fs::write(&file.source, &file.content).unwrap();
    }
    for (path, content) in &fixture.replaced {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, content).unwrap();
    }
}

/// Makes the fixture's transfer in this process.
fn run(fixture: &Fixture) -> Result<(), String> {
    if let Some(volume) = &fixture.other_volume {
        declare_other_volume(volume);
    }
    transfer(
        fixture.operation,
        fixture.sources.clone(),
        &fixture.destination,
        fixture.conflict,
        fixture.policy.clone(),
    )
    .map(|_| ())
    .map_err(|error| error.message)
}

/// The scenario named by the environment, run in the process a sweep
/// started for it. Run with the other tests it does nothing.
#[test]
fn crash_child() {
    let Some(name) = std::env::var_os(SCENARIO) else {
        return;
    };
    let root = PathBuf::from(std::env::var_os(crash::ROOT).expect("the child is given its root"));
    if let Some(volume) = std::env::var_os(OTHER_VOLUME) {
        declare_other_volume(Path::new(&volume));
    }
    let fixture = (scenario(&name.to_string_lossy()).describe)(&root);
    run(&fixture).expect("a transfer that is not stopped ends without an error");
}

enum Ended {
    /// At the crash point asked for; the log of the crash points it reached.
    Stopped(Vec<Entry>),
    /// By itself, before reaching that crash point.
    Finished,
}

/// Runs the scenario in a child that ends at crash point `at`.
fn run_child(scenario: &Scenario, root: &Path, fixture: &Fixture, at: u64) -> Ended {
    let log = root.join("crash.log");
    let errors = root.join("child.err");
    let mut command = Command::new(std::env::current_exe().unwrap());
    command
        .args([
            "--exact",
            "progress::crash::crash_child",
            "--nocapture",
            "--test-threads=1",
        ])
        .env(SCENARIO, scenario.name)
        .env(crash::ROOT, root)
        .env(crash::AT, at.to_string())
        .env(crash::LOG, &log)
        .stdout(Stdio::null())
        .stderr(fs::File::create(&errors).unwrap());
    if let Some(volume) = &fixture.other_volume {
        command.env(OTHER_VOLUME, volume);
    }
    let mut child = command.spawn().expect("start the crash child");
    let started = Instant::now();
    let status = loop {
        if let Some(status) = child.try_wait().unwrap() {
            break status;
        }
        if started.elapsed() > CHILD_LIMIT {
            let _ = child.kill();
            panic!(
                "{} crash point {at}: the child did not end in {CHILD_LIMIT:?}; see {}",
                scenario.name,
                root.display()
            );
        }
        std::thread::sleep(Duration::from_millis(5));
    };
    if status.success() {
        return Ended::Finished;
    }
    let entries = crash::read_log(&log).unwrap();
    if entries.last().is_some_and(|last| last.number == at) {
        return Ended::Stopped(entries);
    }
    panic!(
        "{} crash point {at}: the child failed without reaching it ({status}):\n{}",
        scenario.name,
        fs::read_to_string(&errors).unwrap_or_default()
    );
}

/// Every folder at and below `folder`.
fn folders(folder: &Path) -> Vec<PathBuf> {
    let mut found = vec![folder.to_path_buf()];
    let mut next = 0;
    while next < found.len() {
        if let Ok(entries) = fs::read_dir(&found[next]) {
            for entry in entries.flatten() {
                if entry.file_type().is_ok_and(|kind| kind.is_dir()) {
                    found.push(entry.path());
                }
            }
        }
        next += 1;
    }
    found
}

/// What the user's next action runs: recovery of the destination folders.
fn recover(fixture: &Fixture, context: &str) {
    for folder in folders(&fixture.destination) {
        if let Err(error) = sumafile_transfer::journal::recover_directory(&folder) {
            panic!(
                "{context}: recovery of {} failed: {error}",
                folder.display()
            );
        }
    }
}

/// The files under `root`, by their path below it, with what they hold. The
/// test's own two files are left out.
fn snapshot(root: &Path) -> BTreeMap<PathBuf, Vec<u8>> {
    let mut files = BTreeMap::new();
    for folder in folders(root) {
        for entry in fs::read_dir(&folder).into_iter().flatten().flatten() {
            let path = entry.path();
            if path.is_dir() || path.parent() == Some(root) {
                continue;
            }
            let content = fs::read(&path).unwrap_or_default();
            files.insert(path.strip_prefix(root).unwrap().to_path_buf(), content);
        }
    }
    files
}

/// What SumaFile left under `root` that is not a user's file: partial files,
/// records and files a Replace moved aside.
fn leftovers(root: &Path) -> Vec<PathBuf> {
    snapshot(root)
        .into_keys()
        .filter(|path| {
            let name = path.file_name().unwrap().to_string_lossy();
            name.ends_with(PARTIAL) || name.ends_with(RECORD) || name.contains(BACKUP)
        })
        .collect()
}

/// Whether a leftover is one of the two known kinds that recovery does not
/// deal with yet: a partial file that no record names, left by a stop
/// between creating the file and writing its line, and a record without one
/// complete line, which recovery removes only once it is a day old. Recovery
/// at start removes both (plan Tasks 9 and 10); this allowance goes then.
fn known_gap(root: &Path, leftover: &Path) -> bool {
    let name = leftover.file_name().unwrap().to_string_lossy();
    let path = root.join(leftover);
    if name.ends_with(RECORD) {
        return !fs::read(&path).unwrap_or_default().contains(&b'\n');
    }
    if !name.ends_with(PARTIAL) {
        return false;
    }
    let folder = path.parent().unwrap();
    !fs::read_dir(folder)
        .into_iter()
        .flatten()
        .flatten()
        .any(|entry| {
            entry.file_name().to_string_lossy().ends_with(RECORD)
                && String::from_utf8_lossy(&fs::read(entry.path()).unwrap_or_default())
                    .contains(name.as_ref())
        })
}

fn last_crash_points(log: &[Entry]) -> String {
    log.iter()
        .rev()
        .take(5)
        .rev()
        .map(|entry| format!("  {} {:?} {}", entry.number, entry.op, entry.path.display()))
        .collect::<Vec<_>>()
        .join("\n")
}

/// The invariants after a stop and recovery. `root` is the scenario's root.
fn check(fixture: &Fixture, root: &Path, context: &str, log: &[Entry]) {
    let fail = |what: String| -> ! {
        panic!(
            "{context}: {what}\nthe last crash points:\n{}\nthe tree is kept at {}",
            last_crash_points(log),
            root.display()
        )
    };
    for file in &fixture.files {
        let at_source = fs::read(&file.source).ok();
        let at_destination = fs::read(&file.destination).ok();
        let old = fixture
            .replaced
            .iter()
            .find(|(path, _)| path == &file.destination)
            .map(|(_, content)| content);
        // 3 and 4: what has the final name is whole.
        match &at_destination {
            Some(found) if found == &file.content => {}
            Some(found) if old.is_some_and(|old| found == old) => {}
            Some(found) => fail(format!(
                "{} holds {} bytes that are neither the file ({} bytes) nor what was there before",
                file.destination.display(),
                found.len(),
                file.content.len()
            )),
            None if old.is_some() => fail(format!(
                "{} held a file before the Replace and holds nothing now",
                file.destination.display()
            )),
            None => {}
        }
        // 1 and 2: nothing is lost.
        let whole_at_source = at_source.as_ref() == Some(&file.content);
        let whole_at_destination = at_destination.as_ref() == Some(&file.content);
        if fixture.operation == "copy" && !whole_at_source {
            fail(format!(
                "the source {} of a copy is gone or changed",
                file.source.display()
            ));
        }
        if !whole_at_source && !whole_at_destination {
            fail(format!(
                "{} is complete neither at the source nor at the destination",
                file.source.display()
            ));
        }
    }
    // 5: nothing of SumaFile's is left.
    let left: Vec<PathBuf> = leftovers(root)
        .into_iter()
        .filter(|leftover| !known_gap(root, leftover))
        .collect();
    if !left.is_empty() {
        fail(format!("recovery left {left:?}"));
    }
}

/// The state after a transfer that was not stopped.
fn check_finished(fixture: &Fixture, root: &Path, context: &str) {
    for file in &fixture.files {
        assert_eq!(
            fs::read(&file.destination).ok().as_ref(),
            Some(&file.content),
            "{context}: {} after the whole transfer",
            file.destination.display()
        );
        let at_source = fs::read(&file.source).ok();
        if fixture.operation == "copy" {
            assert_eq!(
                at_source.as_ref(),
                Some(&file.content),
                "{context}: the source {}",
                file.source.display()
            );
        } else {
            assert_eq!(
                at_source,
                None,
                "{context}: the moved source {}",
                file.source.display()
            );
        }
    }
    assert_eq!(
        leftovers(root),
        Vec::<PathBuf>::new(),
        "{context}: left after the whole transfer"
    );
}

/// Stops the scenario at each of its crash points in turn; see the module.
/// Returns how many crash points the last round had.
fn sweep(name: &str) -> u64 {
    let scenario = scenario(name);
    let rounds = std::env::var(SWEEPS)
        .ok()
        .and_then(|rounds| rounds.parse::<u32>().ok())
        .unwrap_or(1)
        .max(1);
    let mut crash_points = 0;
    for round in 1..=rounds {
        let base = unique_root(&format!("crash_{name}"));
        let mut finished = false;
        for at in 1..=MOST_CRASH_POINTS {
            let root = base.join(format!("n{at}"));
            let fixture = (scenario.describe)(&root);
            if let Some(volume) = &fixture.other_volume {
                declare_other_volume(volume);
            }
            build(&fixture);
            let context = format!("{name}, stopped at crash point {at} (round {round})");
            match run_child(scenario, &root, &fixture, at) {
                Ended::Finished => {
                    check_finished(&fixture, &root, &format!("{name}, not stopped"));
                    crash_points = at - 1;
                    finished = true;
                }
                Ended::Stopped(log) => {
                    recover(&fixture, &context);
                    check(&fixture, &root, &context, &log);
                    let before = snapshot(&root);
                    recover(&fixture, &context);
                    assert!(
                        snapshot(&root) == before,
                        "{context}: a second recovery changed something; the tree is kept at {}",
                        root.display()
                    );
                }
            }
            let _ = fs::remove_dir_all(&root);
            if finished {
                break;
            }
        }
        assert!(finished, "{name}: the transfer never ran to its end");
        let _ = fs::remove_dir_all(&base);
    }
    crash_points
}

/// One file that fits in one buffer, in a flat folder: the engine does its
/// steps in one order here, so this sweep stops at every one of them.
#[test]
fn one_small_file_copied_into_an_empty_folder() {
    let crash_points = sweep("one_small_file_copied_into_an_empty_folder");

    assert!(
        crash_points >= 8,
        "a copied file has more than {crash_points} changes to the disk: crash points are missing"
    );
}

#[test]
fn three_files_copied_with_replace() {
    sweep("three_files_copied_with_replace");
}

#[test]
fn files_moved_to_another_volume() {
    sweep("files_moved_to_another_volume");
}

#[test]
fn a_folder_moved_on_the_same_volume() {
    sweep("a_folder_moved_on_the_same_volume");
}
