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
//! 6. The job can be finished: the same request, made again, ends with every
//!    file complete at its destination.
//!
//! A second recovery must change nothing.
//!
//! A kill keeps everything the engine had written. A power loss also takes
//! what was written and not yet flushed, so each stop is checked a second
//! time with every file cut back to the length of its last flush
//! ([`lose_unflushed`]). That is a model of a power loss, not one.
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
/// Where a child keeps the lists of the folders its transfers write into.
/// The file service keeps them in its app-data folder; a child is given a
/// folder in its root, so that the list's own steps have crash points too.
const LISTS: &str = "SUMAFILE_CRASH_LISTS";
const LIST: &str = ".open";

/// Where the children of a scenario under `root` keep their lists.
fn lists_of(root: &Path) -> PathBuf {
    root.join("lists")
}

/// The lists left under `root`.
fn lists_left(root: &Path) -> Vec<PathBuf> {
    fs::read_dir(lists_of(root))
        .into_iter()
        .flatten()
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| path.to_string_lossy().ends_with(LIST))
        .collect()
}
/// A child that has not ended by now is given up.
const CHILD_LIMIT: Duration = Duration::from_secs(60);
/// No scenario has this many crash points; a sweep that gets here never ends.
const MOST_CRASH_POINTS: u64 = 5000;

const PARTIAL: &str = ".sumafile-partial";
const RECORD: &str = ".sumafile-partial.state";
const BACKUP: &str = ".sumafile-replace-backup";

/// Where the tests build their trees, when it is not the temp folder: CI
/// runs them once more on a FAT and on an exFAT disk.
const TEST_ROOT: &str = "SUMAFILE_TEST_ROOT";

/// A new folder name for one test's trees.
pub(super) fn test_root(name: &str) -> PathBuf {
    match std::env::var_os(TEST_ROOT) {
        Some(base) => PathBuf::from(base).join(format!(
            "sumafile_{name}_{}",
            super::generate_transfer_operation_id()
        )),
        None => unique_root(name),
    }
}

static OTHER_VOLUMES: RwLock<Vec<PathBuf>> = RwLock::new(Vec::new());

/// From now on `folder` counts as a volume of its own in this process.
pub(super) fn declare_other_volume(folder: &Path) {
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
    /// Files the transfer must leave exactly as they are.
    untouched: Vec<(PathBuf, Vec<u8>)>,
    /// Source files that are hidden (Windows: the Hidden attribute).
    hidden: Vec<PathBuf>,
    /// Whether the request is made again after recovery (invariant 6).
    rerun: bool,
    /// Whether the destination's volume has a Recycle Bin, which the files a
    /// Replace replaces go to: a folder beside the destination stands in
    /// for it.
    bin: bool,
    /// From how many bytes a file is kept to be continued when it stops, and
    /// how many bytes lie between two of its checkpoints
    /// (`sumafile_transfer::resume`): megabytes in the app, far less here.
    /// `None` for a fixture whose files are too small to be kept.
    resumable: Option<(u64, u64)>,
    /// After how many bytes a file that keeps checkpoints is flushed again,
    /// between two of them. `None`: after the 16 MiB the app begins with,
    /// which no file here reaches.
    flush_step: Option<u64>,
    /// Source folders with a named stream of their own (Windows): the
    /// folder, the stream's name and what it holds. On a disk without named
    /// streams the folder simply has none.
    folder_streams: Vec<(PathBuf, &'static str, Vec<u8>)>,
}

impl Fixture {
    /// The bin of a fixture that has one: the same in the child that is
    /// stopped and in the parent that checks what it left.
    fn bin(&self) -> Option<std::sync::Arc<super::safety::FolderBin>> {
        self.bin.then(|| {
            let folder = self.destination.with_file_name("recycle bin");
            super::safety::FolderBin::serving(&self.destination, &folder)
        })
    }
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
/// With "Flush to disk before finishing each file" on: what a copy
/// promises after a power loss, it promises with that setting, and the
/// sweeps check it.
fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        buffer_size_kib: 64,
        flush_on_close: true,
        ..Policy::default()
    }
}

/// The settings of the fixtures that move, with the flush as the default
/// settings have it, off: a move flushes every file whatever it says.
fn moving() -> Policy {
    Policy {
        flush_on_close: Policy::default().flush_on_close,
        ..one_at_a_time()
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
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

/// The same file copied as the default settings copy it, without a flush
/// before it gets its name.
fn one_small_file_copied_without_its_flush_fixture(root: &Path) -> Fixture {
    let mut fixture = one_small_file_copied_fixture(root);
    fixture.policy.flush_on_close = Policy::default().flush_on_close;
    fixture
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
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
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
        policy: moving(),
        files,
        replaced: Vec::new(),
        other_volume: Some(destination),
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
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
        policy: moving(),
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
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

/// A folder with a named stream of its own, moved to another volume: the
/// folder it makes there takes the stream, and a stop at any point while it
/// does lets the request made again finish.
fn a_folder_with_a_named_stream_moved_to_another_volume_fixture(root: &Path) -> Fixture {
    let album = root.join("src").join("album");
    let destination = root.join("other");
    Fixture {
        operation: "move",
        sources: vec![album.clone()],
        destination: destination.clone(),
        conflict: "error",
        policy: moving(),
        files: vec![Expected {
            source: album.join("a.txt"),
            destination: destination.join("album").join("a.txt"),
            content: bytes(21, SMALL),
        }],
        replaced: Vec::new(),
        other_volume: Some(destination),
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: vec![(album, "tag", b"folder stream".to_vec())],
    }
}

fn a_copy_that_keeps_both_fixture(root: &Path) -> Fixture {
    let source = root.join("src").join("a.txt");
    let destination = root.join("dst");
    Fixture {
        operation: "copy",
        sources: vec![source.clone()],
        destination: destination.clone(),
        conflict: "keep-both",
        policy: one_at_a_time(),
        files: vec![Expected {
            source,
            destination: destination.join("a (1).txt"),
            content: bytes(21, SMALL),
        }],
        replaced: Vec::new(),
        other_volume: None,
        untouched: vec![(destination.join("a.txt"), bytes(121, 3000))],
        hidden: Vec::new(),
        // A second run would make "a (2).txt": it means something else here.
        rerun: false,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

fn a_move_to_another_volume_with_replace_fixture(root: &Path) -> Fixture {
    let destination = root.join("other");
    let mut fixture = files_moved_to_another_volume_fixture(root);
    fixture.conflict = "replace";
    fixture.replaced = vec![
        (destination.join("small.bin"), bytes(101, 5 * 1024)),
        (destination.join("large.bin"), bytes(102, 100)),
    ];
    fixture
}

fn a_move_on_the_same_volume_with_replace_fixture(root: &Path) -> Fixture {
    let source = root.join("src");
    let destination = root.join("dst");
    let files: Vec<Expected> = [("a.txt", 31u8), ("b.txt", 32)]
        .into_iter()
        .map(|(name, seed)| Expected {
            source: source.join(name),
            destination: destination.join(name),
            content: bytes(seed, SMALL),
        })
        .collect();
    Fixture {
        operation: "move",
        sources: files.iter().map(|file| file.source.clone()).collect(),
        destination: destination.clone(),
        conflict: "replace",
        policy: moving(),
        files,
        replaced: vec![(destination.join("a.txt"), bytes(131, 700))],
        other_volume: None,
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

/// The two Replace scenarios again, on a volume with a Recycle Bin.
fn three_files_copied_with_replace_through_the_bin_fixture(root: &Path) -> Fixture {
    Fixture {
        bin: true,
        ..three_files_copied_with_replace_fixture(root)
    }
}

fn a_move_on_the_same_volume_with_replace_through_the_bin_fixture(root: &Path) -> Fixture {
    Fixture {
        bin: true,
        ..a_move_on_the_same_volume_with_replace_fixture(root)
    }
}

fn a_copy_written_directly_fixture(root: &Path) -> Fixture {
    let mut fixture = three_files_copied_with_replace_fixture(root);
    fixture.conflict = "error";
    fixture.replaced = Vec::new();
    fixture.policy.inplace = true;
    fixture
}

fn a_file_copied_in_several_streams_fixture(root: &Path) -> Fixture {
    let source = root.join("src").join("big.bin");
    let destination = root.join("dst");
    Fixture {
        operation: "copy",
        sources: vec![source.clone()],
        destination: destination.clone(),
        conflict: "error",
        policy: Policy {
            multi_thread_streams: 4,
            multi_thread_cutoff_mib: 1,
            buffer_size_kib: 256,
            ..one_at_a_time()
        },
        files: vec![Expected {
            source,
            destination: destination.join("big.bin"),
            content: bytes(41, 3 * 1024 * 1024),
        }],
        replaced: Vec::new(),
        other_volume: None,
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

fn a_tree_two_levels_deep_fixture(root: &Path) -> Fixture {
    let tree = root.join("src").join("tree");
    let destination = root.join("dst");
    let files = [("a.txt", 51u8), ("sub/b.txt", 52), ("sub/deeper/c.txt", 53)]
        .into_iter()
        .map(|(name, seed)| Expected {
            source: tree.join(name),
            destination: destination.join("tree").join(name),
            content: bytes(seed, SMALL),
        })
        .collect();
    Fixture {
        operation: "copy",
        sources: vec![tree],
        destination,
        conflict: "error",
        policy: one_at_a_time(),
        files,
        replaced: Vec::new(),
        other_volume: None,
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

fn a_hidden_source_file_fixture(root: &Path) -> Fixture {
    let source = root.join("src").join(".hidden.txt");
    let destination = root.join("other");
    Fixture {
        operation: "move",
        sources: vec![source.clone()],
        destination: destination.clone(),
        conflict: "error",
        policy: moving(),
        files: vec![Expected {
            source: source.clone(),
            destination: destination.join(".hidden.txt"),
            content: bytes(61, SMALL),
        }],
        replaced: Vec::new(),
        other_volume: Some(destination),
        untouched: Vec::new(),
        hidden: vec![source],
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

fn a_copy_in_checksum_mode_fixture(root: &Path) -> Fixture {
    let mut fixture = three_files_copied_with_replace_fixture(root);
    fixture.policy.check_mode = super::tuning::CheckMode::Checksum;
    fixture
}

fn two_files_at_once_fixture(root: &Path) -> Fixture {
    let source = root.join("src");
    let destination = root.join("dst");
    let files: Vec<Expected> = (0..4u8)
        .map(|index| Expected {
            source: source.join(format!("{index}.txt")),
            destination: destination.join(format!("{index}.txt")),
            content: bytes(70 + index, SMALL),
        })
        .collect();
    Fixture {
        operation: "copy",
        sources: files.iter().map(|file| file.source.clone()).collect(),
        destination,
        conflict: "error",
        policy: Policy {
            manual_concurrency: 2,
            ..one_at_a_time()
        },
        files,
        replaced: Vec::new(),
        other_volume: None,
        untouched: Vec::new(),
        hidden: Vec::new(),
        rerun: true,
        bin: false,
        resumable: None,
        flush_step: None,
        folder_streams: Vec::new(),
    }
}

/// A file large enough to keep checkpoints: half a megabyte counts as
/// large here, and a checkpoint is taken for every quarter megabyte, so a
/// megabyte less an eighth has three of them and ends between two.
fn a_large_file_with_checkpoints_fixture(root: &Path) -> Fixture {
    let source = root.join("src").join("film.bin");
    let destination = root.join("dst");
    Fixture {
        files: vec![Expected {
            source: source.clone(),
            destination: destination.join("film.bin"),
            content: bytes(51, 896 * 1024),
        }],
        sources: vec![source],
        resumable: Some((512 * 1024, 256 * 1024)),
        ..one_small_file_copied_fixture(root)
    }
}

/// The same file, flushed for every eighth of a megabyte as well: between
/// two checkpoints it is flushed once more, and no line is written for
/// that flush.
fn a_large_file_flushed_between_checkpoints_fixture(root: &Path) -> Fixture {
    Fixture {
        flush_step: Some(128 * 1024),
        ..a_large_file_with_checkpoints_fixture(root)
    }
}

/// The same file with every copy verified by a checksum: each checkpoint
/// also keeps a fingerprint of its block, and the file that is continued is
/// checked against them.
fn a_large_file_with_checkpoints_and_checksums_fixture(root: &Path) -> Fixture {
    let mut fixture = a_large_file_with_checkpoints_fixture(root);
    fixture.policy.check_mode = super::tuning::CheckMode::Checksum;
    fixture
}

const SCENARIOS: [Scenario; 20] = [
    Scenario {
        name: "a_large_file_with_checkpoints",
        describe: a_large_file_with_checkpoints_fixture,
    },
    Scenario {
        name: "a_large_file_flushed_between_checkpoints",
        describe: a_large_file_flushed_between_checkpoints_fixture,
    },
    Scenario {
        name: "one_small_file_copied_without_its_flush",
        describe: one_small_file_copied_without_its_flush_fixture,
    },
    Scenario {
        name: "a_large_file_with_checkpoints_and_checksums",
        describe: a_large_file_with_checkpoints_and_checksums_fixture,
    },
    Scenario {
        name: "three_files_copied_with_replace_through_the_bin",
        describe: three_files_copied_with_replace_through_the_bin_fixture,
    },
    Scenario {
        name: "a_move_on_the_same_volume_with_replace_through_the_bin",
        describe: a_move_on_the_same_volume_with_replace_through_the_bin_fixture,
    },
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
    Scenario {
        name: "a_copy_that_keeps_both",
        describe: a_copy_that_keeps_both_fixture,
    },
    Scenario {
        name: "a_folder_with_a_named_stream_moved_to_another_volume",
        describe: a_folder_with_a_named_stream_moved_to_another_volume_fixture,
    },
    Scenario {
        name: "a_move_to_another_volume_with_replace",
        describe: a_move_to_another_volume_with_replace_fixture,
    },
    Scenario {
        name: "a_move_on_the_same_volume_with_replace",
        describe: a_move_on_the_same_volume_with_replace_fixture,
    },
    Scenario {
        name: "a_copy_written_directly",
        describe: a_copy_written_directly_fixture,
    },
    Scenario {
        name: "a_file_copied_in_several_streams",
        describe: a_file_copied_in_several_streams_fixture,
    },
    Scenario {
        name: "a_tree_two_levels_deep",
        describe: a_tree_two_levels_deep_fixture,
    },
    Scenario {
        name: "a_hidden_source_file",
        describe: a_hidden_source_file_fixture,
    },
    Scenario {
        name: "a_copy_in_checksum_mode",
        describe: a_copy_in_checksum_mode_fixture,
    },
    Scenario {
        name: "two_files_at_once",
        describe: two_files_at_once_fixture,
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
    for (path, content) in fixture.replaced.iter().chain(&fixture.untouched) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, content).unwrap();
    }
    for path in &fixture.hidden {
        hide(path);
    }
    for (folder, name, content) in &fixture.folder_streams {
        fs::create_dir_all(folder).unwrap();
        #[cfg(windows)]
        {
            let mut stream = folder.as_os_str().to_os_string();
            stream.push(":");
            stream.push(name);
            let _ = fs::write(PathBuf::from(stream), content);
        }
        #[cfg(not(windows))]
        let _ = (name, content);
    }
}

/// Gives a file the Hidden attribute, where there is one.
fn hide(path: &Path) {
    #[cfg(windows)]
    {
        let status = Command::new("attrib").arg("+h").arg(path).status().unwrap();
        assert!(status.success(), "attrib +h {}", path.display());
    }
    #[cfg(not(windows))]
    let _ = path;
}

/// Makes the fixture's transfer in this process.
fn run(fixture: &Fixture) -> Result<(), String> {
    if let Some(volume) = &fixture.other_volume {
        declare_other_volume(volume);
    }
    if let Some(bin) = fixture.bin() {
        super::execute::test_faults::recycle_under(&fixture.destination, bin);
    }
    keeps_large_files(fixture);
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

/// From now on this process keeps the fixture's large files as the fixture
/// says: the child that is stopped, and the parent that runs the request
/// again.
fn keeps_large_files(fixture: &Fixture) {
    if let Some((from, every)) = fixture.resumable {
        super::execute::test_faults::resumable_under(&fixture.destination, from, every);
    }
    if let Some(step) = fixture.flush_step {
        super::execute::test_faults::flush_step_under(&fixture.destination, step);
    }
}

/// The large files the transfer kept to be continued, as the next start
/// finds them: each with its partial file, its record, and how many of its
/// bytes its checkpoints say are on the drive.
fn kept(fixture: &Fixture) -> Vec<sumafile_transfer::journal::KeptFile> {
    if fixture.resumable.is_none() {
        return Vec::new();
    }
    folders(&fixture.destination)
        .iter()
        .flat_map(|folder| {
            sumafile_transfer::journal::kept_files(
                folder,
                std::time::SystemTime::now() + Duration::from_secs(60),
            )
        })
        .collect()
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
    if let Some(lists) = std::env::var_os(LISTS) {
        sumafile_transfer::open_list::use_directory(Some(PathBuf::from(lists)));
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
        .env(LISTS, lists_of(root))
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
fn recover(fixture: &Fixture, root: &Path, context: &str) {
    // What the next start does: the folders named by the list of a transfer
    // that did not end. A minute on: an empty record is left alone for its
    // first ten seconds, in case a running transfer is making it just then.
    sumafile_transfer::interrupted::recover_interrupted_as_of(
        &lists_of(root),
        std::time::SystemTime::now() + Duration::from_secs(60),
    );
    // What the next transfer into the folders does.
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

fn last_crash_points(log: &[Entry]) -> String {
    log.iter()
        .rev()
        .take(5)
        .rev()
        .map(|entry| format!("  {} {:?} {}", entry.number, entry.op, entry.path.display()))
        .collect::<Vec<_>>()
        .join("\n")
}

/// Where nothing of SumaFile's may be left after recovery (invariant 5).
#[derive(Clone, Copy, PartialEq, Eq)]
enum Clean {
    /// After a kill: anywhere, and the task's list is gone too.
    Everywhere,
    /// After a power loss: in the destination folder itself, which recovery
    /// at start always looks into. A folder below it can be missing from
    /// the list, whose last lines were not on disk; what is left there is
    /// the next transfer's to clean up.
    TheDestinationFolder,
}

/// What of SumaFile's is left where `clean` says nothing may be.
fn left_where_it_matters(fixture: &Fixture, root: &Path, clean: Clean) -> Vec<PathBuf> {
    leftovers(root)
        .into_iter()
        .filter(|path| {
            clean == Clean::Everywhere || path.parent() == Some(fixture.destination.as_path())
        })
        .collect()
}

/// The invariants after a stop and recovery. `root` is the scenario's root.
fn check(fixture: &Fixture, root: &Path, context: &str, log: &[Entry], clean: Clean) {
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
            // With a Recycle Bin the name is free for a moment: the file
            // that had it is in the bin by then, which the next check sees.
            None if old.is_some() && !fixture.bin => fail(format!(
                "{} held a file before the Replace and holds nothing now",
                file.destination.display()
            )),
            None => {}
        }
        // With a Recycle Bin, a replaced file is never lost: it is under its
        // name still, or in the bin.
        if let (Some(old), Some(bin)) = (old, fixture.bin()) {
            let kept = at_destination.as_ref() == Some(old)
                || bin.held(&file.destination).iter().any(|held| held == old);
            if !kept {
                fail(format!(
                    "the file {} held before the Replace is neither there nor in the Recycle Bin",
                    file.destination.display()
                ));
            }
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
    for (path, content) in &fixture.untouched {
        if fs::read(path).ok().as_ref() != Some(content) {
            fail(format!(
                "{} was not part of the transfer and has changed",
                path.display()
            ));
        }
    }
    // A large file that was kept to be continued is left on purpose, with
    // its record. What its checkpoints say is on the drive must be there,
    // and be the source's: a checkpoint that names bytes the drive lost
    // would have the next pass go on after them.
    let kept = kept(fixture);
    for file in &kept {
        let Some(expected) = fixture
            .files
            .iter()
            .find(|expected| expected.destination == file.destination)
        else {
            fail(format!(
                "{} was kept for no file of the transfer",
                file.staged.display()
            ));
        };
        let partial = fs::read(&file.staged).unwrap_or_default();
        let noted = file.bytes as usize;
        if partial.len() < noted || partial[..noted] != expected.content[..noted] {
            fail(format!(
                "the checkpoints of {} say {noted} bytes are on the drive, and the partial file ({} bytes) does not hold them",
                file.staged.display(),
                partial.len()
            ));
        }
    }
    // 5: nothing else of SumaFile's is left.
    let mut left = left_where_it_matters(fixture, root, clean);
    left.retain(|path| {
        !kept.iter().any(|file| {
            let record = format!("{}.state", file.staged.display());
            root.join(path) == file.staged || root.join(path) == Path::new(&record)
        })
    });
    if !left.is_empty() {
        fail(format!("recovery left {left:?}"));
    }
    if clean != Clean::Everywhere {
        return;
    }
    // Nor the list of the transfer that was stopped: every folder it names
    // was there to be recovered. It stays for as long as a file is kept,
    // so that the next start looks there again.
    let lists = lists_left(root);
    if !lists.is_empty() && kept.is_empty() {
        fail(format!("recovery at start left the list {lists:?}"));
    }
    if lists.is_empty() && !kept.is_empty() {
        fail(format!(
            "recovery at start removed the list of a transfer that kept {:?}",
            kept.iter().map(|file| &file.staged).collect::<Vec<_>>()
        ));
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
    // On a volume with a Recycle Bin, what was replaced is in it.
    if let Some(bin) = fixture.bin() {
        for (path, old) in &fixture.replaced {
            assert!(
                bin.held(path).iter().any(|held| held == old),
                "{context}: {} was replaced and is not in the Recycle Bin",
                path.display()
            );
        }
    }
    assert_eq!(
        leftovers(root),
        Vec::<PathBuf>::new(),
        "{context}: left after the whole transfer"
    );
}

/// Invariant 6: the job can be finished. What is still at the source is
/// transferred again, answering Replace for what is already there, and then
/// every file is complete at its destination.
fn rerun(fixture: &Fixture, root: &Path, context: &str, clean: Clean) {
    let still_there: Vec<PathBuf> = fixture
        .sources
        .iter()
        .filter(|source| fs::symlink_metadata(source).is_ok())
        .cloned()
        .collect();
    keeps_large_files(fixture);
    if !still_there.is_empty() {
        if let Err(error) = transfer(
            fixture.operation,
            still_there,
            &fixture.destination,
            "replace",
            fixture.policy.clone(),
        ) {
            panic!(
                "{context}: the same request, made again, failed: {}; the tree is kept at {}",
                error.message,
                root.display()
            );
        }
    }
    for file in &fixture.files {
        assert!(
            fs::read(&file.destination).ok().as_ref() == Some(&file.content),
            "{context}: after a second run {} is not complete; the tree is kept at {}",
            file.destination.display(),
            root.display()
        );
        let at_source = fs::read(&file.source).ok();
        if fixture.operation == "copy" {
            assert!(
                at_source.as_ref() == Some(&file.content),
                "{context}: after a second run the source {} is gone or changed",
                file.source.display()
            );
        } else {
            assert!(
                at_source.is_none(),
                "{context}: after a second run the moved source {} is still there",
                file.source.display()
            );
        }
    }
    let left = left_where_it_matters(fixture, root, clean);
    assert!(
        left.is_empty(),
        "{context}: a second run left {left:?}; the tree is kept at {}",
        root.display()
    );
}

/// What a power loss adds to a kill, in a model: data that was written and
/// not flushed is gone. Every file written since its last flush is cut, in
/// place, to the length that flush made durable (to nothing without one).
/// The last entry of the log is the step the process was stopped before, so
/// it did not happen.
fn lose_unflushed(log: &[Entry]) {
    use sumafile_transfer::ops::Op;
    let mut durable: BTreeMap<&Path, u64> = BTreeMap::new();
    let mut unflushed: Vec<&Path> = Vec::new();
    for entry in &log[..log.len().saturating_sub(1)] {
        match entry.op {
            Op::Write if !unflushed.contains(&entry.path.as_path()) => {
                unflushed.push(&entry.path);
            }
            Op::Flush => {
                durable.insert(&entry.path, entry.length.unwrap_or(0));
                unflushed.retain(|path| *path != entry.path.as_path());
            }
            _ => {}
        }
    }
    for path in unflushed {
        let kept = durable.get(path).copied().unwrap_or(0);
        if let Ok(file) = fs::OpenOptions::new().write(true).open(path) {
            if file
                .metadata()
                .is_ok_and(|meta| meta.is_file() && meta.len() > kept)
            {
                file.set_len(kept).unwrap();
            }
        }
    }
}

/// Another model of the same loss, for a file that is continued instead of
/// deleted. A drive can keep a file's length and lose the data: what was
/// written and not flushed then reads as zeros, in a file as long as
/// before. A file that is cut is found out by its length; this one only by
/// a checkpoint that names no byte that was not flushed.
fn zero_unflushed(log: &[Entry]) {
    use std::io::{Seek, SeekFrom, Write};
    use sumafile_transfer::ops::Op;
    let mut durable: BTreeMap<&Path, u64> = BTreeMap::new();
    let mut written: Vec<&Path> = Vec::new();
    for entry in &log[..log.len().saturating_sub(1)] {
        match entry.op {
            Op::Write if !written.contains(&entry.path.as_path()) => written.push(&entry.path),
            Op::Flush => {
                durable.insert(&entry.path, entry.length.unwrap_or(0));
            }
            _ => {}
        }
    }
    for path in written {
        let kept = durable.get(path).copied().unwrap_or(0);
        let Ok(mut file) = fs::OpenOptions::new().write(true).open(path) else {
            continue;
        };
        let length = file.metadata().map_or(0, |meta| meta.len());
        if length > kept && file.seek(SeekFrom::Start(kept)).is_ok() {
            file.write_all(&vec![0u8; (length - kept) as usize])
                .unwrap();
        }
    }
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
        let base = test_root(&format!("crash_{name}"));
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
                    recover(&fixture, &root, &context);
                    check(&fixture, &root, &context, &log, Clean::Everywhere);
                    let before = snapshot(&root);
                    recover(&fixture, &root, &context);
                    assert!(
                        snapshot(&root) == before,
                        "{context}: a second recovery changed something; the tree is kept at {}",
                        root.display()
                    );
                    if fixture.rerun {
                        rerun(&fixture, &root, &context, Clean::Everywhere);
                    }
                    after_a_power_loss(scenario, &base, at, round);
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

/// The same stop once more, and then the data that was never flushed is
/// taken away before recovery runs. Leftovers are not counted here: the
/// list's line for a folder is flushed at most once a second, so a folder
/// below the destination can be missing from the list, and what is left in
/// it waits for the next transfer into that folder. The destination itself
/// is always looked into.
fn after_a_power_loss(scenario: &Scenario, base: &Path, at: u64, round: u32) {
    let root = base.join(format!("n{at}p"));
    let fixture = (scenario.describe)(&root);
    // With the flush turned off a copy promises less; a move always flushes.
    if !fixture.policy.flush_on_close && fixture.operation != "move" {
        return;
    }
    build(&fixture);
    // Where the engine uses a second thread this run may take another order
    // and end before crash point `at`: then there is nothing to check.
    if let Ended::Stopped(log) = run_child(scenario, &root, &fixture, at) {
        let context = format!(
            "{}, stopped at crash point {at} and unflushed data lost (round {round})",
            scenario.name
        );
        lose_unflushed(&log);
        recover(&fixture, &root, &context);
        check(&fixture, &root, &context, &log, Clean::TheDestinationFolder);
        if fixture.rerun {
            rerun(&fixture, &root, &context, Clean::TheDestinationFolder);
        }
    }
    let _ = fs::remove_dir_all(&root);
    if fixture.resumable.is_none() {
        return;
    }
    // A file that is continued is also checked against a drive that kept
    // the file's length and lost its unflushed data.
    let root = base.join(format!("n{at}z"));
    let fixture = (scenario.describe)(&root);
    build(&fixture);
    if let Ended::Stopped(log) = run_child(scenario, &root, &fixture, at) {
        let context = format!(
            "{}, stopped at crash point {at} and unflushed data read as zeros (round {round})",
            scenario.name
        );
        zero_unflushed(&log);
        recover(&fixture, &root, &context);
        check(&fixture, &root, &context, &log, Clean::TheDestinationFolder);
        rerun(&fixture, &root, &context, Clean::TheDestinationFolder);
    }
    let _ = fs::remove_dir_all(&root);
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

#[test]
fn a_folder_with_a_named_stream_moved_to_another_volume() {
    sweep("a_folder_with_a_named_stream_moved_to_another_volume");
}

#[test]
fn a_copy_that_keeps_both() {
    sweep("a_copy_that_keeps_both");
}

#[test]
fn a_move_to_another_volume_with_replace() {
    sweep("a_move_to_another_volume_with_replace");
}

/// The swap: the existing file is renamed aside, the source is renamed into
/// its place, and the file moved aside is deleted.
#[test]
fn a_move_on_the_same_volume_with_replace() {
    sweep("a_move_on_the_same_volume_with_replace");
}

#[test]
fn three_files_copied_with_replace_through_the_bin() {
    sweep("three_files_copied_with_replace_through_the_bin");
}

#[test]
fn a_move_on_the_same_volume_with_replace_through_the_bin() {
    sweep("a_move_on_the_same_volume_with_replace_through_the_bin");
}

#[test]
fn a_copy_written_directly() {
    sweep("a_copy_written_directly");
}

#[test]
fn a_file_copied_in_several_streams() {
    sweep("a_file_copied_in_several_streams");
}

#[test]
fn a_tree_two_levels_deep() {
    sweep("a_tree_two_levels_deep");
}

#[test]
fn a_hidden_source_file() {
    sweep("a_hidden_source_file");
}

#[test]
fn a_copy_in_checksum_mode() {
    sweep("a_copy_in_checksum_mode");
}

/// A file that keeps checkpoints is not deleted when its transfer stops:
/// it is kept, and the same request made again goes on with it. At every
/// stop, what its checkpoints say is on the drive is there and is the
/// source's, also when the drive lost what was not flushed, and the file
/// that is finished from there is the source's, byte for byte.
#[test]
fn a_large_file_with_checkpoints() {
    let crash_points = sweep("a_large_file_with_checkpoints");
    // Fourteen buffers, and three checkpoints of a flush and a line each.
    assert!(crash_points > 25, "{crash_points} crash points");
}

#[test]
fn a_large_file_with_checkpoints_and_checksums() {
    sweep("a_large_file_with_checkpoints_and_checksums");
}

/// The same file, flushed between its checkpoints as well. Stopped at
/// each of those flushes too, and after a power loss that takes what was
/// not flushed: what the checkpoints say is on the drive is there.
#[test]
fn a_large_file_flushed_between_checkpoints() {
    sweep("a_large_file_flushed_between_checkpoints");
}

/// A flush between two checkpoints writes no line: the file is flushed
/// three times more (at 128, 384 and 640 KiB; at 256, 512 and 768 KiB a
/// checkpoint flushes it either way), and its record as often as without
/// those flushes.
#[test]
fn a_flush_between_two_checkpoints_writes_no_line() {
    use sumafile_transfer::ops::Op;
    let flushes = |name: &str| -> (usize, usize) {
        let (root, fixture, log) = uninterrupted(name);
        let under =
            |entry: &&Entry| entry.op == Op::Flush && entry.path.starts_with(&fixture.destination);
        let of_the_record = |entry: &&Entry| entry.path.to_string_lossy().ends_with(RECORD);
        let record = log.iter().filter(under).filter(of_the_record).count();
        let file = log.iter().filter(under).count() - record;
        let _ = fs::remove_dir_all(root);
        (file, record)
    };

    let (file, record) = flushes("a_large_file_with_checkpoints");
    assert_eq!(
        flushes("a_large_file_flushed_between_checkpoints"),
        (file + 3, record)
    );
}

/// The file the default settings copy, which is not flushed before it gets
/// its name: stopped anywhere, it is whole under its name or not there.
#[test]
fn one_small_file_copied_without_its_flush() {
    sweep("one_small_file_copied_without_its_flush");
}

#[test]
fn two_files_at_once() {
    sweep("two_files_at_once");
}

/// A scenario run to its end, with every crash point it passed logged.
fn uninterrupted(name: &str) -> (PathBuf, Fixture, Vec<Entry>) {
    let scenario = scenario(name);
    let root = test_root(&format!("crash_order_{name}"));
    let fixture = (scenario.describe)(&root);
    if let Some(volume) = &fixture.other_volume {
        declare_other_volume(volume);
    }
    build(&fixture);
    // Crash point 0 is none: the child logs and runs to its end.
    assert!(
        matches!(run_child(scenario, &root, &fixture, 0), Ended::Finished),
        "{name}: the transfer did not run to its end"
    );
    let log = crash::read_log(&root.join("crash.log")).unwrap();
    (root, fixture, log)
}

/// A move between volumes renames its copy on one volume and deletes the
/// source on another, and a power loss, or a pulled drive, can take the
/// rename and leave the delete. So the copy is flushed once more after it
/// has its name, and the source is deleted only then. Without that flush
/// the copy could be left under its hidden partial name with its source
/// gone, and usually without the record line that says whose it is.
#[test]
fn a_move_deletes_a_source_only_after_its_copy_is_durable_under_its_name() {
    use sumafile_transfer::ops::Op;
    // With Replace the copy is renamed by path, and is opened again for
    // this flush.
    for name in [
        "files_moved_to_another_volume",
        "a_move_to_another_volume_with_replace",
    ] {
        let (root, fixture, log) = uninterrupted(name);

        for file in &fixture.files {
            let deleted = log
                .iter()
                .position(|entry| entry.op == Op::Delete && entry.path == file.source)
                .unwrap_or_else(|| {
                    panic!(
                        "{name}: the source {} was never deleted",
                        file.source.display()
                    )
                });
            let renamed = log[..deleted]
                .iter()
                .rposition(|entry| entry.op == Op::Rename && entry.path == file.destination)
                .unwrap_or_else(|| {
                    panic!(
                        "{name}: {} was deleted before its copy had its name",
                        file.source.display()
                    )
                });
            assert!(
                log[renamed + 1..deleted]
                    .iter()
                    .any(|entry| entry.op == Op::Flush && entry.path == file.destination),
                "{name}: {} was deleted with no flush of {} after it was renamed",
                file.source.display(),
                file.destination.display()
            );
        }
        let _ = fs::remove_dir_all(root);
    }
}

/// Once a source is deleted its copy may be the only one, and recovery at
/// start looks only into the folders a task's list names on disk. A
/// folder's line waits up to a second for its flush, so a move forces the
/// list to disk before it deletes a source. Without that, a power loss an
/// hour into a move could still take the line of the one folder it works in.
#[test]
fn a_move_deletes_a_source_only_after_its_folder_is_in_the_list_on_disk() {
    use sumafile_transfer::ops::Op;
    for name in [
        "files_moved_to_another_volume",
        "a_move_to_another_volume_with_replace",
    ] {
        let (root, fixture, log) = uninterrupted(name);
        let lists = lists_of(&root);
        let of_the_list = |entry: &Entry| entry.path.starts_with(&lists);

        for file in &fixture.files {
            let deleted = log
                .iter()
                .position(|entry| entry.op == Op::Delete && entry.path == file.source)
                .unwrap_or_else(|| {
                    panic!(
                        "{name}: the source {} was never deleted",
                        file.source.display()
                    )
                });
            let written = log[..deleted]
                .iter()
                .rposition(|entry| entry.op == Op::Write && of_the_list(entry))
                .unwrap_or_else(|| panic!("{name}: the move kept no list"));
            assert!(
                log[written + 1..deleted]
                    .iter()
                    .any(|entry| entry.op == Op::Flush && of_the_list(entry)),
                "{name}: {} was deleted while a line of the list was not on disk",
                file.source.display()
            );
        }
        let _ = fs::remove_dir_all(root);
    }
}

/// A same-drive Replace leaves the original under its backup name between
/// its two renames. The folder must be in the list on disk before the
/// first, or recovery at start would not look there after a power loss.
#[test]
fn a_swap_moves_the_original_aside_only_after_its_folder_is_in_the_list_on_disk() {
    use sumafile_transfer::ops::Op;
    let name = "a_move_on_the_same_volume_with_replace";
    let (root, _fixture, log) = uninterrupted(name);
    let lists = lists_of(&root);
    let of_the_list = |entry: &Entry| entry.path.starts_with(&lists);
    let moved_aside: Vec<usize> = (0..log.len())
        .filter(|index| {
            log[*index].op == Op::Rename && log[*index].path.to_string_lossy().contains(BACKUP)
        })
        .collect();
    assert!(!moved_aside.is_empty(), "no file was moved aside");

    for index in moved_aside {
        let written = log[..index]
            .iter()
            .rposition(|entry| entry.op == Op::Write && of_the_list(entry))
            .expect("the move kept a list");
        assert!(
            log[written + 1..index]
                .iter()
                .any(|entry| entry.op == Op::Flush && of_the_list(entry)),
            "{} was moved aside while a line of the list was not on disk",
            log[index].path.display()
        );
    }
    let _ = fs::remove_dir_all(root);
}

/// The last flush of a moved file is what lets its source go. A file that
/// was renamed by path is opened again for it, and a file that cannot be
/// opened used to lose its source all the same, with a line in the log: a
/// file that is gone, or held by another program, now keeps it. A read-only
/// file, which Windows lets nobody open to write, is opened past its
/// attribute, which is put back at once, and flushed.
#[test]
fn a_moved_file_that_cannot_be_opened_for_its_last_flush_keeps_its_source() {
    let root = test_root("flush_refused");
    fs::create_dir_all(&root).unwrap();
    // A test run as root on Linux would open a read-only file to write.
    sumafile_transfer::staging::read_only_rule::applies_under(&root);
    let gone = root.join("gone.bin");
    let refused = super::execute::flush_under_final_name(None, &gone);
    assert!(refused.is_err(), "a file that is not there was not flushed");

    let folder = root.join("a-folder");
    fs::create_dir(&folder).unwrap();
    assert!(super::execute::flush_under_final_name(None, &folder).is_err());

    let whole = root.join("whole.bin");
    fs::write(&whole, b"moved").unwrap();
    assert!(super::execute::flush_under_final_name(None, &whole).is_ok());

    let read_only = root.join("read-only.bin");
    fs::write(&read_only, b"moved").unwrap();
    let mut permissions = fs::metadata(&read_only).unwrap().permissions();
    permissions.set_readonly(true);
    fs::set_permissions(&read_only, permissions.clone()).unwrap();
    let flushed = super::execute::flush_under_final_name(None, &read_only);
    sumafile_transfer::staging::read_only_rule::lifted(&root);
    assert!(
        flushed.is_ok(),
        "a read-only moved file is flushed under its name: {flushed:?}"
    );
    assert!(
        fs::metadata(&read_only).unwrap().permissions().readonly(),
        "and is read-only again"
    );
    assert_eq!(fs::read(&read_only).unwrap(), b"moved");
    #[allow(clippy::permissions_set_readonly_false)]
    permissions.set_readonly(false);
    fs::set_permissions(&read_only, permissions).unwrap();
    let _ = fs::remove_dir_all(root);
}

/// A Replace renames the existing file aside before the new one takes its
/// name. The record that says where it went is what puts it back after a
/// stop between the two, so the record is written and flushed first.
#[test]
fn an_existing_file_is_moved_aside_only_after_its_record_is_on_disk() {
    use sumafile_transfer::ops::Op;
    for name in [
        "three_files_copied_with_replace",
        "a_move_on_the_same_volume_with_replace",
    ] {
        let (root, _fixture, log) = uninterrupted(name);
        let moved_aside: Vec<usize> = (0..log.len())
            .filter(|index| {
                log[*index].op == Op::Rename && log[*index].path.to_string_lossy().contains(BACKUP)
            })
            .collect();
        assert!(!moved_aside.is_empty(), "{name}: no file was moved aside");

        for index in moved_aside {
            let folder = log[index].path.parent();
            let is_record = |entry: &Entry| {
                entry.path.parent() == folder && entry.path.to_string_lossy().ends_with(RECORD)
            };
            let flushed = log[..index]
                .iter()
                .rposition(|entry| entry.op == Op::Flush && is_record(entry))
                .unwrap_or_else(|| {
                    panic!(
                        "{name}: {} was moved aside before any record was flushed",
                        log[index].path.display()
                    )
                });
            assert!(
                log[..flushed]
                    .iter()
                    .any(|entry| entry.op == Op::Write && entry.path == log[flushed].path),
                "{name}: the record flushed before the rename aside was never written"
            );
        }
        let _ = fs::remove_dir_all(root);
    }
}

/// What the flush after the rename costs, pinned: a file moved to another
/// volume is flushed twice (its data, then its name), a copied file once
/// with "Flush to disk before finishing each file" on, and not at all with
/// the default settings. A change that adds a flush to every file shows
/// here.
#[test]
fn a_moved_file_is_flushed_twice_and_a_copied_file_once() {
    use sumafile_transfer::ops::Op;
    let data_flushes = |name: &str| -> (usize, usize) {
        let (root, fixture, log) = uninterrupted(name);
        let flushes = log
            .iter()
            .filter(|entry| {
                entry.op == Op::Flush
                    && entry.path.starts_with(&fixture.destination)
                    && !entry.path.to_string_lossy().ends_with(RECORD)
            })
            .count();
        let _ = fs::remove_dir_all(root);
        (flushes, fixture.files.len())
    };

    assert_eq!(data_flushes("files_moved_to_another_volume"), (6, 3));
    assert_eq!(
        data_flushes("one_small_file_copied_into_an_empty_folder"),
        (1, 1)
    );
    assert_eq!(
        data_flushes("one_small_file_copied_without_its_flush"),
        (0, 1)
    );
}

/// The crash points of this process are armed by one test at a time.
static ARMED_HERE: std::sync::Mutex<()> = std::sync::Mutex::new(());

/// A move within one volume that replaces a file renames the existing file
/// aside, renames the source into its place and deletes the file moved
/// aside, and a record says how to undo the first rename. When the record
/// cannot be written (a full drive) the two renames used to be made without
/// one: a stop between them left the original under a hidden backup name
/// with nothing to put it back. Now the file is replaced by one rename, and
/// there is no state in between.
#[test]
fn a_replace_without_a_record_leaves_no_backup_name_at_any_point() {
    let _turn = ARMED_HERE.lock().unwrap_or_else(|e| e.into_inner());
    let root = test_root("crash_swap_without_record");
    let source = root.join("src").join("a.txt");
    let destination = root.join("dst");
    let existing = destination.join("a.txt");
    fs::create_dir_all(source.parent().unwrap()).unwrap();
    fs::create_dir_all(&destination).unwrap();
    fs::write(&source, bytes(91, SMALL)).unwrap();
    fs::write(&existing, bytes(92, 300)).unwrap();
    // The swap's record cannot be made: a folder has its name.
    let mut record = sumafile_transfer::staging::staging_path_for(&existing, "ownership")
        .unwrap()
        .into_os_string();
    record.push(".state");
    fs::create_dir(&record).unwrap();
    let log = root.join("crash.log");

    crash::arm(&root, None, &log);
    let moved = transfer(
        "move",
        vec![source.clone()],
        &destination,
        "replace",
        moving(),
    );
    crash::disarm();

    moved.map(|_| ()).map_err(|error| error.message).unwrap();
    assert!(fs::read(&existing).unwrap() == bytes(91, SMALL));
    assert!(!source.exists());
    let entries = crash::read_log(&log).unwrap();
    assert!(!entries.is_empty(), "the move was logged");
    let backups: Vec<&Entry> = entries
        .iter()
        .filter(|entry| entry.path.to_string_lossy().contains(BACKUP))
        .collect();
    assert!(backups.is_empty(), "a backup name was used: {backups:?}");
    let _ = fs::remove_dir_all(root);
}

/// While a transfer runs it keeps a list of the folders it writes into, and
/// deletes the list when it ends. A list that is still there names the
/// folders of a transfer that did not end, which is where recovery at start
/// looks.
#[test]
fn a_finished_transfer_leaves_no_list_and_a_stopped_one_leaves_it() {
    use sumafile_transfer::ops::Op;
    let name = "one_small_file_copied_into_an_empty_folder";

    let (root, fixture, log) = uninterrupted(name);
    assert_eq!(
        lists_left(&root),
        Vec::<PathBuf>::new(),
        "after the whole copy"
    );
    // It was kept while the copy ran, from before anything was created at
    // the destination.
    let listed = log
        .iter()
        .position(|entry| entry.op == Op::Open && entry.path.to_string_lossy().ends_with(LIST))
        .expect("the copy kept a list");
    let created = log
        .iter()
        .position(|entry| entry.path.starts_with(&fixture.destination))
        .expect("the copy created something at the destination");
    assert!(listed < created, "{log:?}");
    let _ = fs::remove_dir_all(root);

    // Stopped at each of its steps after the list's first line is on disk
    // (create, write, flush): the list is there and names the destination
    // once the copy has reached that folder.
    let scenario = scenario(name);
    for at in 4..=10 {
        let root = test_root(&format!("crash_list_{at}"));
        let fixture = (scenario.describe)(&root);
        build(&fixture);
        let Ended::Stopped(log) = run_child(scenario, &root, &fixture, at) else {
            panic!("the copy has more than {at} crash points");
        };
        let lists = lists_left(&root);
        assert_eq!(lists.len(), 1, "stopped at {at}: {lists:?}");
        let reached = log[..log.len() - 1]
            .iter()
            .any(|entry| entry.path.starts_with(&fixture.destination));
        if reached {
            let text = fs::read_to_string(&lists[0]).unwrap();
            let folder = serde_json::to_string(&fixture.destination.to_string_lossy()).unwrap();
            assert!(text.contains(&folder), "stopped at {at}: {text}");
        }
        let _ = fs::remove_dir_all(root);
    }
}
