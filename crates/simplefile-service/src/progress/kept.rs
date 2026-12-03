//! A large file that stops is kept, and continued by whoever copies it next
//! (`sumafile_transfer::resume`). The tests make "large" a megabyte.

use super::execute::test_faults::{self, At};
use super::tuning::{CheckMode, Mode, Policy};
use super::{
    transfer_with_policy_blocking, Request, TransferBatchError, TransferItem, TransferResult,
};
use simplefile_core::models::ProgressUpdate;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::SystemTime;
use sumafile_transfer::journal::kept_files;
use sumafile_transfer::ops::{Counter, Op};

pub(super) const MIB: u64 = 1024 * 1024;
/// The buffer the tests copy with: a file of four megabytes is 64 writes.
const BUFFER: u64 = 64 * 1024;

type Outcome = Result<Vec<TransferResult>, TransferBatchError>;

/// A source folder with files, and a destination folder in which a file is
/// "large" from one megabyte and gets a checkpoint every megabyte.
pub(super) struct Copying {
    pub(super) root: PathBuf,
    pub(super) cancel: Arc<AtomicBool>,
}

impl Copying {
    pub(super) fn new(name: &str) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_kept_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("out")).unwrap();
        test_faults::resumable_under(&root.join("out"), MIB, MIB);
        Self {
            root,
            cancel: Arc::new(AtomicBool::new(false)),
        }
    }

    /// A source file of `len` bytes that no two of its megabytes share.
    pub(super) fn source(&self, name: &str, len: u64) -> PathBuf {
        let path = self.root.join("src").join(name);
        fs::write(&path, bytes_of(len)).unwrap();
        path
    }

    pub(super) fn out(&self) -> PathBuf {
        self.root.join("out")
    }

    pub(super) fn there(&self, name: &str) -> PathBuf {
        self.out().join(name)
    }

    pub(super) fn policy() -> Policy {
        Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            buffer_size_kib: (BUFFER / 1024) as usize,
            retry_sleep_ms: 10,
            ..Policy::default()
        }
    }

    /// Copies the selection as a first pass does.
    pub(super) fn copy(&self, sources: &[&Path], policy: Policy) -> (Outcome, Vec<ProgressUpdate>) {
        self.pass(
            "copy",
            Request::Selection {
                sources: sources
                    .iter()
                    .map(|source| source.to_string_lossy().into_owned())
                    .collect(),
                conflict_action: "error".into(),
            },
            policy,
        )
    }

    /// Copies exact items, as Retry and Continue do.
    pub(super) fn retry(
        &self,
        sources: &[&Path],
        policy: Policy,
    ) -> (Outcome, Vec<ProgressUpdate>) {
        self.pass(
            "copy",
            Request::Items(
                sources
                    .iter()
                    .map(|source| TransferItem {
                        source: source.to_string_lossy().into_owned(),
                        destination: self
                            .there(&source.file_name().unwrap().to_string_lossy())
                            .to_string_lossy()
                            .into_owned(),
                        action: "error".into(),
                    })
                    .collect(),
            ),
            policy,
        )
    }

    /// Copies `name` until it stops for good after `at` bytes: it is kept.
    pub(super) fn stop_at(&self, name: &str, len: u64, at: u64) -> PathBuf {
        self.stop_at_with(name, len, at, Self::policy())
    }

    pub(super) fn stop_at_with(&self, name: &str, len: u64, at: u64, policy: Policy) -> PathBuf {
        let source = self.source(name, len);
        test_faults::at_offset(name, at, 1, At::fail_for_good());
        let (outcome, _) = self.copy(&[&source], policy);
        assert_eq!(failed_sources(&outcome).len(), 1);
        assert_eq!(self.kept(name), Some(at));
        source
    }

    /// The settings of a transfer whose copies are verified with a checksum.
    pub(super) fn verified() -> Policy {
        Policy {
            check_mode: CheckMode::Checksum,
            ..Self::policy()
        }
    }

    /// The partial file kept in the destination folder, and its record.
    pub(super) fn kept_pair(&self) -> (PathBuf, PathBuf) {
        let left = self.left();
        assert_eq!(left.len(), 2, "{left:?}");
        (self.out().join(&left[0]), self.out().join(&left[1]))
    }

    pub(super) fn pass(
        &self,
        operation: &'static str,
        request: Request,
        policy: Policy,
    ) -> (Outcome, Vec<ProgressUpdate>) {
        self.pass_called(
            &super::generate_transfer_operation_id(),
            operation,
            request,
            policy,
        )
    }

    /// A pass with the ID `id`, by which its task is found while it runs.
    pub(super) fn pass_called(
        &self,
        id: &str,
        operation: &'static str,
        request: Request,
        policy: Policy,
    ) -> (Outcome, Vec<ProgressUpdate>) {
        let seen = Mutex::new(Vec::new());
        let outcome = transfer_with_policy_blocking(
            operation,
            request,
            self.out().to_string_lossy().into_owned(),
            id.to_string(),
            self.cancel.clone(),
            &|update| seen.lock().unwrap().push(update),
            &|_| {},
            &move || policy.clone(),
        );
        (outcome, seen.into_inner().unwrap())
    }

    /// The partial files and records in the destination folder.
    pub(super) fn left(&self) -> Vec<String> {
        let mut left: Vec<String> = fs::read_dir(self.out())
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .filter(|name| name.contains(".sumafile-"))
            .collect();
        left.sort();
        left
    }

    /// How many bytes are kept for `name`, by its record.
    pub(super) fn kept(&self, name: &str) -> Option<u64> {
        kept_files(&self.out(), SystemTime::now())
            .into_iter()
            .find(|kept| kept.destination == self.there(name))
            .map(|kept| kept.bytes)
    }
}

impl Drop for Copying {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

/// Compares a file with what it should hold, without printing megabytes
/// when it does not.
pub(super) fn assert_same(path: impl AsRef<Path>, expected: &[u8]) {
    let found = fs::read(path.as_ref()).unwrap();
    let first = found
        .iter()
        .zip(expected)
        .position(|(found, expected)| found != expected);
    assert!(
        found == expected,
        "[{}] holds {} bytes for {}, and differs first at {first:?}",
        path.as_ref().display(),
        found.len(),
        expected.len()
    );
}

pub(super) fn bytes_of(len: u64) -> Vec<u8> {
    (0..len)
        .map(|at| (at / 251).wrapping_mul(31).wrapping_add(at) as u8)
        .collect()
}

fn failed_sources(outcome: &Outcome) -> Vec<String> {
    outcome
        .as_ref()
        .expect_err("a file failed")
        .outcome
        .failed
        .iter()
        .map(|failure| failure.source.clone())
        .collect()
}

#[test]
fn a_file_copied_in_one_go_leaves_nothing_behind() {
    let copying = Copying::new("whole");
    let source = copying.source("whole.bin", 4 * MIB);

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("whole.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

#[test]
fn a_file_that_fails_is_kept_with_its_record() {
    let copying = Copying::new("fails");
    let source = copying.source("kept-fails.bin", 4 * MIB);
    test_faults::at_offset("kept-fails.bin", 5 * MIB / 2, u32::MAX, At::fail_for_good());

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    assert!(!copying.there("kept-fails.bin").exists());
    // What it had written is flushed and noted when it is given up: the
    // failure was the source's, and no byte of the partial file is in doubt.
    assert_eq!(copying.kept("kept-fails.bin"), Some(5 * MIB / 2));
    let left = copying.left();
    assert_eq!(left.len(), 2, "{left:?}");
    let partial = copying.out().join(&left[0]);
    assert_same(partial, &bytes_of(4 * MIB)[..(5 * MIB / 2) as usize]);
}

/// A write that fails leaves the bytes after the last checkpoint in doubt.
/// The checkpoints before it stand.
#[test]
fn a_file_whose_write_failed_is_kept_up_to_its_last_checkpoint() {
    let copying = Copying::new("write");
    let source = copying.source("kept-write.bin", 4 * MIB);
    test_faults::at_offset(
        "kept-write.bin",
        5 * MIB / 2,
        u32::MAX,
        At::write_fails_for_good(),
    );

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.kept("kept-write.bin"), Some(2 * MIB));
}

#[test]
fn a_file_under_the_size_is_deleted_as_before() {
    let copying = Copying::new("small");
    let source = copying.source("kept-small.bin", MIB / 2);
    test_faults::at_offset("kept-small.bin", MIB / 4, u32::MAX, At::fail_for_good());

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.left(), Vec::<String>::new());
}

#[test]
fn a_cancelled_file_is_deleted() {
    let copying = Copying::new("cancel");
    let source = copying.source("kept-cancel.bin", 4 * MIB);
    let cancel = copying.cancel.clone();
    test_faults::at_offset(
        "kept-cancel.bin",
        5 * MIB / 2,
        1,
        At::then(move || cancel.store(true, Ordering::Relaxed)),
    );

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(outcome.unwrap_err().outcome.status, "cancelled");
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The kept bytes would be of a file that is no longer there.
#[test]
fn a_file_whose_source_changed_is_deleted() {
    let copying = Copying::new("changed");
    let source = copying.source("kept-changed.bin", 4 * MIB);
    let rewritten = source.clone();
    test_faults::at_offset(
        "kept-changed.bin",
        5 * MIB / 2,
        1,
        At::then(move || fs::write(&rewritten, bytes_of(3 * MIB)).unwrap()),
    );

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.left(), Vec::<String>::new());
}

#[test]
fn a_file_written_directly_is_deleted_as_before() {
    let copying = Copying::new("direct");
    let source = copying.source("kept-direct.bin", 4 * MIB);
    test_faults::at_offset(
        "kept-direct.bin",
        5 * MIB / 2,
        u32::MAX,
        At::fail_for_good(),
    );
    let policy = Policy {
        inplace: true,
        ..Copying::policy()
    };

    let (outcome, _) = copying.copy(&[&source], policy);

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert!(!copying.there("kept-direct.bin").exists());
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// What checkpoints cost: a flush of the file and a line in its record for
/// each, and the record itself. A file under the size pays none of it.
#[test]
fn a_checkpoint_costs_one_flush_and_one_line() {
    let copying = Copying::new("cost");
    let large = copying.source("cost-large.bin", 4 * MIB);
    let counter = Counter::under(&copying.out());

    copying.copy(&[&large], Copying::policy()).0.unwrap();

    let with = counter.counts();
    // Checkpoints at 1, 2 and 3 MiB, and one at the end with the flush the
    // file gets anyway: four flushes of the file, and the record's first
    // line and four checkpoint lines, each flushed.
    assert_eq!(with.get(Op::Flush), 4 + 5, "{}", with.describe());

    let small = copying.source("cost-small.bin", MIB / 2);
    counter.reset();
    copying.copy(&[&small], Copying::policy()).0.unwrap();
    let without = counter.counts();
    assert_eq!(without.get(Op::Flush), 1, "{}", without.describe());
}

/// "Flush to disk before finishing each file" goes on deciding the flush at
/// the end of a file. The checkpoints in its middle are taken either way.
#[test]
fn without_the_flush_at_the_end_the_last_checkpoint_is_the_one_before() {
    let copying = Copying::new("noflush");
    let source = copying.source("kept-noflush.bin", 4 * MIB);
    let counter = Counter::under(&copying.out());
    let policy = Policy {
        flush_on_close: false,
        ..Copying::policy()
    };

    copying.copy(&[&source], policy).0.unwrap();

    let counts = counter.counts();
    // Three checkpoints in the middle: three flushes of the file, and four
    // of the record.
    assert_eq!(counts.get(Op::Flush), 3 + 4, "{}", counts.describe());
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The bytes a pass wrote: what its last update says was transferred.
pub(super) fn written(updates: &[ProgressUpdate]) -> u64 {
    updates
        .iter()
        .map(|update| update.transferred)
        .max()
        .unwrap_or(0)
}

/// A file that used up its tries is set aside and tried again when the
/// other files are done. That round used to copy it from its first byte.
#[test]
fn the_next_round_takes_the_kept_file_over() {
    let copying = Copying::new("round");
    let source = copying.source("kept-round.bin", 4 * MIB);
    // Both tries of the first round stop at the same byte.
    test_faults::at_offset("kept-round.bin", 5 * MIB / 2, 2, At::fail_for_now());
    let policy = Policy {
        low_level_retries: 2,
        high_level_retries: 2,
        ..Copying::policy()
    };

    let (outcome, updates) = copying.copy(&[&source], policy);

    outcome.unwrap();
    assert_same(copying.there("kept-round.bin"), &bytes_of(4 * MIB));
    // Every byte was written once.
    assert_eq!(written(&updates), 4 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

#[test]
fn a_later_pass_continues_where_the_file_stopped() {
    let copying = Copying::new("later");
    let source = copying.stop_at("kept-later.bin", 4 * MIB, 5 * MIB / 2);

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-later.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    assert_eq!(copying.left(), Vec::<String>::new());
    // What was there counts as done at once: the readout never shows the
    // file below its checkpoint, once it shows it at all.
    let shown: Vec<u64> = updates
        .iter()
        .map(|update| update.current)
        .filter(|current| *current > 0)
        .collect();
    assert!(!shown.is_empty());
    assert!(
        shown.iter().all(|current| *current >= 5 * MIB / 2),
        "{shown:?}"
    );
}

/// Nobody has to press Retry: whoever copies the same file to the same
/// place again goes on with what is there.
#[test]
fn the_same_copy_started_again_continues_it() {
    let copying = Copying::new("again");
    let source = copying.stop_at("kept-again.bin", 4 * MIB, 5 * MIB / 2);

    let (outcome, updates) = copying.copy(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-again.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// Another program has the complete file open, and the rename that gives
/// it its name is refused. The file is kept, and what is tried again is the
/// rename.
#[test]
fn a_complete_kept_file_is_renamed_without_reading_the_source() {
    let copying = Copying::new("named");
    let source = copying.source("kept-named.bin", 4 * MIB);
    test_faults::refuse_naming("kept-named.bin", 1);
    let policy = Policy {
        high_level_retries: 1,
        ..Copying::policy()
    };
    let (outcome, _) = copying.copy(&[&source], policy);
    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.kept("kept-named.bin"), Some(4 * MIB));
    let reads = Counter::under(&copying.root.join("src"));

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_eq!(reads.counts().get(Op::Read), 0);
    assert_eq!(written(&updates), 0);
    assert_same(copying.there("kept-named.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The rounds a failed file gets come first: with more than one, the file
/// gets its name in the same pass, once the other program lets go.
#[test]
fn a_refused_rename_is_tried_again_in_the_next_round_without_copying() {
    let copying = Copying::new("rounds");
    let source = copying.source("kept-rounds.bin", 4 * MIB);
    test_faults::refuse_naming("kept-rounds.bin", 1);

    let (outcome, updates) = copying.copy(&[&source], Copying::policy());

    outcome.unwrap();
    assert_eq!(written(&updates), 4 * MIB);
    assert_same(copying.there("kept-rounds.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A complete file has its source's attributes by the time it is renamed. A
/// read-only one must still be opened, looked at and renamed by the try
/// that takes it over.
#[test]
fn a_complete_kept_file_that_is_read_only_is_renamed() {
    let copying = Copying::new("readonly");
    let source = copying.source("kept-readonly.bin", 4 * MIB);
    let mut read_only = fs::metadata(&source).unwrap().permissions();
    read_only.set_readonly(true);
    fs::set_permissions(&source, read_only).unwrap();
    test_faults::refuse_naming("kept-readonly.bin", 1);
    let policy = Policy {
        high_level_retries: 1,
        ..Copying::policy()
    };
    let (outcome, _) = copying.copy(&[&source], policy);
    assert_eq!(failed_sources(&outcome).len(), 1);

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_eq!(written(&updates), 0);
    let copy = copying.there("kept-readonly.bin");
    assert_same(&copy, &bytes_of(4 * MIB));
    assert!(fs::metadata(&copy).unwrap().permissions().readonly());
    assert_eq!(copying.left(), Vec::<String>::new());
    // So that the test's folder can be removed.
    for path in [&source, &copy] {
        let mut writable = fs::metadata(path).unwrap().permissions();
        #[allow(clippy::permissions_set_readonly_false)]
        writable.set_readonly(false);
        fs::set_permissions(path, writable).unwrap();
    }
}

#[test]
fn a_source_that_changed_starts_the_file_again() {
    let copying = Copying::new("other");
    let source = copying.stop_at("kept-other.bin", 4 * MIB, 5 * MIB / 2);
    let other: Vec<u8> = bytes_of(3 * MIB).iter().map(|byte| !byte).collect();
    fs::write(&source, &other).unwrap();

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-other.bin"), &other);
    assert_eq!(written(&updates), 3 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A failed write leaves what was written since the last checkpoint in
/// doubt, and no more than that: the next try used to write the whole file
/// again.
#[test]
fn a_try_after_a_failed_write_goes_on_from_the_checkpoint() {
    let copying = Copying::new("rewrite");
    let source = copying.source("kept-rewrite.bin", 4 * MIB);
    test_faults::at_offset(
        "kept-rewrite.bin",
        5 * MIB / 2,
        1,
        At::write_fails_for_now(),
    );

    let (outcome, updates) = copying.copy(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-rewrite.bin"), &bytes_of(4 * MIB));
    // 2.5 MiB until the write failed, and the file again from its
    // checkpoint at 2 MiB.
    assert_eq!(written(&updates), 5 * MIB / 2 + 2 * MIB);
}

/// A drive that dropped out and came back as the same drive: what a
/// checkpoint says is on it, is on it. The file used to be copied again from
/// its first byte.
#[test]
fn a_drive_that_came_back_goes_on_from_the_checkpoint() {
    let copying = Copying::new("drive");
    let source = copying.source("kept-drive.bin", 4 * MIB);
    let stick = copying.out();
    test_faults::plug_drive(&stick, "stick-1");
    let pulled = stick.clone();
    test_faults::at_offset(
        "kept-drive.bin",
        5 * MIB / 2,
        1,
        At::then(move || {
            test_faults::unplug_drive(&pulled);
            let back = pulled.clone();
            std::thread::spawn(move || {
                std::thread::sleep(std::time::Duration::from_millis(300));
                test_faults::plug_drive(&back, "stick-1");
            });
        }),
    );

    let (outcome, updates) = copying.copy(&[&source], Copying::policy());
    test_faults::forget_drive(&stick);

    outcome.unwrap();
    assert_same(copying.there("kept-drive.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 4 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A file that is no longer the recorded one (a share gave it another
/// identity, a sync client put a copy in its place) is the pass's by its
/// name alone. It is continued when its bytes are the source's
#[test]
fn a_kept_file_that_changed_identity_is_compared_with_the_source() {
    let copying = Copying::new("copy");
    let source = copying.stop_at("kept-copy.bin", 4 * MIB, 5 * MIB / 2);
    let partial = copying.out().join(&copying.left()[0]);
    let copy = copying.out().join("a copy");
    fs::copy(&partial, &copy).unwrap();
    fs::remove_file(&partial).unwrap();
    fs::rename(&copy, &partial).unwrap();
    let reads = Counter::under(&copying.root.join("src"));

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-copy.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    // The source was read for more than the rest of the file: its kept
    // part was compared.
    let rest = (4 * MIB - 5 * MIB / 2) / BUFFER;
    assert!(
        reads.counts().get(Op::Read) > rest,
        "{} reads",
        reads.counts().get(Op::Read)
    );
}

/// and written again from its first byte when they are not.
#[test]
fn a_kept_file_with_other_bytes_under_its_name_is_written_again() {
    let copying = Copying::new("stranger");
    let source = copying.stop_at("kept-stranger.bin", 4 * MIB, 5 * MIB / 2);
    let partial = copying.out().join(&copying.left()[0]);
    // Written beside it first: a file made right after another was removed
    // can be given the number the removed one had.
    let stranger = copying.out().join("a stranger");
    fs::write(&stranger, vec![0u8; (5 * MIB / 2) as usize]).unwrap();
    fs::remove_file(&partial).unwrap();
    fs::rename(&stranger, &partial).unwrap();

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there("kept-stranger.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 4 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// With "Verify copies with a checksum" on, every checkpoint carries the
/// fingerprint of the bytes since the one before.
#[test]
fn checksum_mode_notes_a_fingerprint_for_every_block() {
    let copying = Copying::new("hashes");
    copying.stop_at_with("kept-hashes.bin", 4 * MIB, 5 * MIB / 2, Copying::verified());

    let record = fs::read_to_string(copying.kept_pair().1).unwrap();
    let checkpoints: Vec<&str> = record
        .lines()
        .filter(|line| line.contains("\"at\""))
        .collect();

    // At 1 and 2 MiB, and at 2.5 MiB where the file was given up.
    assert_eq!(checkpoints.len(), 3, "{record}");
    assert!(
        checkpoints.iter().all(|line| line.contains("\"hash\"")),
        "{record}"
    );
    // Without the switch a line has none.
    let plain = Copying::new("plain");
    plain.stop_at("kept-plain.bin", 4 * MIB, 5 * MIB / 2);
    assert!(!fs::read_to_string(plain.kept_pair().1)
        .unwrap()
        .contains("\"hash\""));
}

/// The kept part is read back from the destination and compared with its
/// fingerprints. From a cloud drive every byte of the source is a download:
/// none of it is read a second time, to compare it or to hash it.
#[test]
fn a_kept_file_is_verified_without_reading_the_source() {
    let copying = Copying::new("verified");
    let source = copying.stop_at_with(
        "kept-verified.bin",
        4 * MIB,
        5 * MIB / 2,
        Copying::verified(),
    );
    let reads = Counter::under(&copying.root.join("src"));
    let read_back = Counter::under(&copying.out());

    let (outcome, updates) = copying.retry(&[&source], Copying::verified());

    outcome.unwrap();
    assert_same(copying.there("kept-verified.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    // The source: the rest of the file, once.
    assert_eq!(reads.counts().get(Op::Read), (3 * MIB / 2) / BUFFER);
    // The destination: the kept part when it is taken over (three reads of
    // up to a megabyte), the rest at the end (two), and a byte of the record
    // before each line that is added to it. Read twice, the file would be
    // eight reads and more.
    let reads_back = read_back.counts().get(Op::Read);
    assert!((5..=7).contains(&reads_back), "{reads_back} reads");
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A block that does not hold what was read from the source, and every
/// block after it, is written again. The blocks before it stay.
#[test]
fn a_damaged_block_is_written_again_from_its_start() {
    let copying = Copying::new("damaged");
    let source = copying.stop_at_with(
        "kept-damaged.bin",
        4 * MIB,
        5 * MIB / 2,
        Copying::verified(),
    );
    let (partial, _) = copying.kept_pair();
    let mut bytes = fs::read(&partial).unwrap();
    bytes[(3 * MIB / 2) as usize] ^= 0xff;
    // Written in place: it is still the recorded file.
    use std::io::{Seek, SeekFrom, Write};
    let mut file = fs::OpenOptions::new().write(true).open(&partial).unwrap();
    file.seek(SeekFrom::Start(3 * MIB / 2)).unwrap();
    file.write_all(&bytes[(3 * MIB / 2) as usize..][..1])
        .unwrap();
    drop(file);

    let (outcome, updates) = copying.retry(&[&source], Copying::verified());

    outcome.unwrap();
    assert_same(copying.there("kept-damaged.bin"), &bytes_of(4 * MIB));
    // The first megabyte stays; the other three are written.
    assert_eq!(written(&updates), 3 * MIB);
}

/// A copy that fails its check at the end used to be written again from its
/// first byte. Its blocks say where it went wrong.
#[test]
fn a_copy_that_fails_its_check_keeps_its_good_blocks() {
    let copying = Copying::new("check");
    let source = copying.source("kept-check.bin", 4 * MIB);
    test_faults::corrupt_at("kept-check.bin", 5 * MIB / 2);
    // In one round: the next try of the file puts it right, not a later
    // round that takes the file over.
    let policy = Policy {
        high_level_retries: 1,
        ..Copying::verified()
    };

    let (outcome, updates) = copying.copy(&[&source], policy);

    outcome.unwrap();
    assert_same(copying.there("kept-check.bin"), &bytes_of(4 * MIB));
    // The whole file, and then its third and fourth megabyte again.
    assert_eq!(written(&updates), 4 * MIB + 2 * MIB);
}

/// A file that was kept with the switch off has no fingerprints. Continued
/// with the switch on, its kept part is compared with the source.
#[test]
fn a_record_without_fingerprints_is_compared_with_the_source() {
    let copying = Copying::new("unhashed");
    let source = copying.stop_at("kept-unhashed.bin", 4 * MIB, 5 * MIB / 2);
    let reads = Counter::under(&copying.root.join("src"));

    let (outcome, updates) = copying.retry(&[&source], Copying::verified());

    outcome.unwrap();
    assert_same(copying.there("kept-unhashed.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    // More than the rest of the file: the kept part was read to compare it.
    // Less than the rest and the whole file: it was not read a third time
    // to hash it.
    let rest = (3 * MIB / 2) / BUFFER;
    let reads = reads.counts().get(Op::Read);
    assert!(
        reads > rest && reads < rest + 4 * MIB / BUFFER,
        "{reads} reads"
    );
}

/// A move deletes its source, and with the switch on it knows the source by
/// its hash: a source that changed after it was read is kept. A copy that
/// is continued needs no such hash, and a move that is continued still does.
#[test]
fn a_continued_move_still_knows_its_source_by_its_hash() {
    let copying = Copying::new("moved");
    // On another volume, so that the move copies and then deletes.
    super::crash::declare_other_volume(&copying.out());
    let source = copying.source("kept-moved.bin", 4 * MIB);
    test_faults::at_offset("kept-moved.bin", 5 * MIB / 2, 1, At::fail_for_good());
    let selection = || Request::Selection {
        sources: vec![source.to_string_lossy().into_owned()],
        conflict_action: "error".into(),
    };
    let (outcome, _) = copying.pass("move", selection(), Copying::verified());
    assert_eq!(failed_sources(&outcome).len(), 1);
    assert!(source.exists());
    assert_eq!(copying.kept("kept-moved.bin"), Some(5 * MIB / 2));
    // Another program changes a byte of the source once it has been read,
    // and leaves its length and its time as they were.
    let changed = source.clone();
    test_faults::before_naming_under(&copying.out(), move |_| {
        use std::io::{Seek, SeekFrom, Write};
        let modified = fs::metadata(&changed).unwrap().modified().unwrap();
        let mut file = fs::OpenOptions::new().write(true).open(&changed).unwrap();
        file.seek(SeekFrom::Start(100)).unwrap();
        file.write_all(b"!").unwrap();
        file.set_modified(modified).unwrap();
    });

    let (outcome, updates) = copying.pass("move", selection(), Copying::verified());

    assert_eq!(failed_sources(&outcome).len(), 1, "the source was deleted");
    assert!(source.exists());
    assert_same(copying.there("kept-moved.bin"), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
}

/// A try that goes on after the source failed takes the checkpoint's word
/// for what the try before wrote. With copies verified, the check at the
/// end still reads all of it back.
#[test]
fn a_try_that_goes_on_still_verifies_what_the_try_before_wrote() {
    let copying = Copying::new("earlier");
    let source = copying.source("kept-earlier.bin", 4 * MIB);
    test_faults::at_offset("kept-earlier.bin", 5 * MIB / 2, 1, At::fail_for_now());
    // The first megabyte, written by the first try, goes bad on the drive.
    test_faults::corrupt_at("kept-earlier.bin", MIB / 2);

    let (outcome, updates) = copying.copy(&[&source], Copying::verified());

    outcome.unwrap();
    assert_same(copying.there("kept-earlier.bin"), &bytes_of(4 * MIB));
    // 2.5 MiB, the rest, and the whole file again from its first block.
    assert_eq!(written(&updates), 5 * MIB / 2 + 3 * MIB / 2 + 4 * MIB);
}

/// Holds the file that is being copied until its pass has told it to end:
/// the pass looks at its own flag between two reports, not at every byte.
fn until_told_to_end() {
    while !sumafile_transfer::task::cancelled() {
        std::thread::sleep(std::time::Duration::from_millis(1));
    }
}

/// What a pass kept, as its outcome names it: source, destination, bytes.
fn kept_by(outcome: &Outcome) -> Vec<(String, String, u64)> {
    outcome
        .as_ref()
        .expect_err("the pass did not finish")
        .outcome
        .kept_files
        .iter()
        .map(|kept| (kept.source.clone(), kept.destination.clone(), kept.bytes))
        .collect()
}

/// The app is told what a pass kept, so that it can say what can be
/// continued and delete it when the user gives the task up.
#[test]
fn a_failed_file_is_named_among_the_kept() {
    let copying = Copying::new("named-kept");
    let source = copying.source("kept-named-kept.bin", 4 * MIB);
    test_faults::at_offset("kept-named-kept.bin", 5 * MIB / 2, 1, At::fail_for_good());

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(
        kept_by(&outcome),
        [(
            source.to_string_lossy().into_owned(),
            copying
                .there("kept-named-kept.bin")
                .to_string_lossy()
                .into_owned(),
            5 * MIB / 2
        )]
    );
    // As the app reads it.
    let told = serde_json::to_value(&*outcome.unwrap_err().outcome).unwrap();
    assert_eq!(
        told["kept_files"],
        serde_json::json!([{
            "source": source.to_string_lossy(),
            "destination": copying.there("kept-named-kept.bin").to_string_lossy(),
            "bytes": 5 * MIB / 2,
        }])
    );

    // A file that was not kept is not named, and the outcome of a pass that
    // kept nothing reads as it did before files were kept.
    let small = copying.source("kept-small-one.bin", MIB / 2);
    test_faults::at_offset("kept-small-one.bin", MIB / 4, 1, At::fail_for_good());
    let (outcome, _) = copying.copy(&[&small], Copying::policy());
    assert_eq!(kept_by(&outcome), []);
    let told = serde_json::to_value(&*outcome.unwrap_err().outcome).unwrap();
    assert!(told.get("kept_files").is_none(), "{told}");
}

/// A full drive stops the pass. The file that met it is reported as failed,
/// and what it has on the drive stays for the Retry that follows when room
/// was made.
#[test]
fn a_full_drive_keeps_the_file_that_met_it() {
    let copying = Copying::new("full");
    let source = copying.source("kept-full.bin", 4 * MIB);
    let waiting = copying.source("kept-waiting.bin", 4 * MIB);
    test_faults::fill_destination_under(&copying.out(), 0);

    let (outcome, _) = copying.copy(&[&source, &waiting], Copying::policy());
    test_faults::make_room_under(&copying.out());

    let stopped = outcome.as_ref().unwrap_err();
    assert_eq!(stopped.outcome.status, "failed");
    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    // The file that met the full drive is done again with the rest.
    assert_eq!(
        stopped.outcome.pending,
        [source.to_string_lossy(), waiting.to_string_lossy()]
    );
    assert_eq!(
        kept_by(&outcome),
        [(
            source.to_string_lossy().into_owned(),
            copying
                .there("kept-full.bin")
                .to_string_lossy()
                .into_owned(),
            4 * MIB
        )]
    );

    let (outcome, updates) = copying.copy(&[&source, &waiting], Copying::policy());
    outcome.unwrap();
    // The first file was whole and got its name; the second is copied.
    assert_eq!(written(&updates), 4 * MIB);
}

/// The files that were being copied when the pass stopped are not failed:
/// they are left to be done, and what they have on the drive is kept too.
#[test]
fn a_stopped_pass_keeps_the_files_in_flight() {
    let copying = Copying::new("in-flight");
    let large = copying.source("kept-in-flight.bin", 4 * MIB);
    let small = copying.source("kept-meets-full.bin", MIB / 8);
    test_faults::fill_destination_under(&copying.out(), 0);
    // The small file waits until the large one is at 2.5 MiB, and the large
    // one goes on once the small one met the full drive and stopped the pass.
    let go = Arc::new(AtomicBool::new(false));
    let held = go.clone();
    test_faults::at_offset(
        "kept-meets-full.bin",
        0,
        1,
        At::then(move || {
            while !held.load(Ordering::Relaxed) {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
        }),
    );
    test_faults::at_offset(
        "kept-in-flight.bin",
        5 * MIB / 2,
        1,
        At::then(move || {
            go.store(true, Ordering::Relaxed);
            until_told_to_end();
        }),
    );

    let (outcome, _) = copying.copy(
        &[&large, &small],
        Policy {
            manual_concurrency: 2,
            ..Copying::policy()
        },
    );
    test_faults::make_room_under(&copying.out());

    let stopped = outcome.as_ref().unwrap_err();
    assert_eq!(stopped.outcome.status, "failed");
    assert_eq!(failed_sources(&outcome), [small.to_string_lossy()]);
    assert_eq!(
        stopped.outcome.pending,
        [large.to_string_lossy(), small.to_string_lossy()]
    );
    // Stopped between two checkpoints: the one before counts.
    assert_eq!(
        kept_by(&outcome),
        [(
            large.to_string_lossy().into_owned(),
            copying
                .there("kept-in-flight.bin")
                .to_string_lossy()
                .into_owned(),
            2 * MIB
        )]
    );
    assert_eq!(copying.kept("kept-in-flight.bin"), Some(2 * MIB));
}

/// A file that takes another name because its own is taken (Keep both) is
/// named as kept with the name it was being written for: that is the one
/// its record has, and the one it is deleted by.
#[test]
fn a_kept_file_is_named_with_the_destination_of_its_record() {
    let copying = Copying::new("keep-both");
    let source = copying.source("kept-both.bin", 4 * MIB);
    fs::write(copying.there("kept-both.bin"), b"what was there").unwrap();
    test_faults::at_offset("kept-both.bin", 5 * MIB / 2, 1, At::fail_for_good());

    let (outcome, _) = copying.pass(
        "copy",
        Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "keep-both".into(),
        },
        Copying::policy(),
    );

    let kept = kept_by(&outcome);
    assert_eq!(kept.len(), 1, "{kept:?}");
    assert_ne!(kept[0].1, copying.there("kept-both.bin").to_string_lossy());
    let recorded = kept_files(&copying.out(), SystemTime::now());
    assert_eq!(kept[0].1, recorded[0].destination.to_string_lossy());
    assert_eq!(
        sumafile_transfer::journal::discard_kept(Path::new(&kept[0].1)),
        Ok(Some(5 * MIB / 2))
    );
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The user's cancel deletes, and names nothing as kept.
#[test]
fn a_cancelled_pass_keeps_nothing() {
    let copying = Copying::new("cancelled");
    let source = copying.source("kept-cancelled.bin", 4 * MIB);
    let cancel = copying.cancel.clone();
    test_faults::at_offset(
        "kept-cancelled.bin",
        5 * MIB / 2,
        1,
        At::then(move || cancel.store(true, Ordering::Relaxed)),
    );

    let (outcome, _) = copying.copy(&[&source], Copying::policy());

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    assert_eq!(kept_by(&outcome), []);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A file that stopped waits for its next round while the other files are
/// copied. The user's cancel in that time deletes it as well: nothing of a
/// cancelled transfer is left on the drive.
#[test]
fn a_cancel_deletes_the_file_that_waited_for_its_next_round() {
    let copying = Copying::new("waited");
    let waits = copying.source("kept-waits.bin", 4 * MIB);
    let other = copying.source("kept-other.bin", 4 * MIB);
    // Both tries of the first round stop at the same byte.
    test_faults::at_offset("kept-waits.bin", 5 * MIB / 2, 2, At::fail_for_now());
    let cancel = copying.cancel.clone();
    test_faults::at_offset(
        "kept-other.bin",
        MIB / 2,
        1,
        At::then(move || cancel.store(true, Ordering::Relaxed)),
    );

    let (outcome, _) = copying.copy(
        &[&waits, &other],
        Policy {
            low_level_retries: 2,
            high_level_retries: 2,
            ..Copying::policy()
        },
    );

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    assert_eq!(kept_by(&outcome), []);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// What a pass names as kept is what the drive has when the pass ends. A
/// file that was kept in one round and started again in the next, because
/// its source had changed, is no longer there to be continued.
#[test]
fn a_kept_file_that_was_started_again_is_no_longer_named() {
    let copying = Copying::new("started-again");
    let changes = copying.source("kept-changes.bin", 4 * MIB);
    let other = copying.source("kept-meanwhile.bin", MIB / 2);
    test_faults::at_offset("kept-changes.bin", 5 * MIB / 2, 2, At::fail_for_now());
    // While the file waits for its next round, its source gets another
    // length; the round that follows starts it again, and a write fails
    // before its first checkpoint: nothing of it can be trusted.
    let source = changes.clone();
    test_faults::at_offset(
        "kept-meanwhile.bin",
        0,
        1,
        At::then(move || {
            fs::write(&source, bytes_of(3 * MIB)).unwrap();
            test_faults::at_offset("kept-changes.bin", MIB / 2, 1, At::write_fails_for_good());
        }),
    );

    let (outcome, _) = copying.copy(
        &[&changes, &other],
        Policy {
            low_level_retries: 2,
            high_level_retries: 2,
            ..Copying::policy()
        },
    );

    assert_eq!(failed_sources(&outcome), [changes.to_string_lossy()]);
    assert_eq!(kept_by(&outcome), []);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A later try that fails before it comes to the file (its source is gone)
/// leaves the kept file where it is: it is still named.
#[test]
fn a_kept_file_stays_named_when_a_later_try_does_not_reach_it() {
    let copying = Copying::new("not-reached");
    let gone = copying.source("kept-gone.bin", 4 * MIB);
    let other = copying.source("kept-while.bin", MIB / 2);
    test_faults::at_offset("kept-gone.bin", 5 * MIB / 2, 2, At::fail_for_now());
    let source = gone.clone();
    test_faults::at_offset(
        "kept-while.bin",
        0,
        1,
        At::then(move || fs::remove_file(&source).unwrap()),
    );

    let (outcome, _) = copying.copy(
        &[&gone, &other],
        Policy {
            low_level_retries: 2,
            high_level_retries: 2,
            ..Copying::policy()
        },
    );

    assert_eq!(failed_sources(&outcome), [gone.to_string_lossy()]);
    assert_eq!(
        kept_by(&outcome),
        [(
            gone.to_string_lossy().into_owned(),
            copying
                .there("kept-gone.bin")
                .to_string_lossy()
                .into_owned(),
            5 * MIB / 2
        )]
    );
    assert_eq!(copying.left().len(), 2);
}

/// The same wait, ended by SumaFile closing: the file is kept, and named.
#[test]
fn a_stop_keeps_the_file_that_waited_for_its_next_round() {
    let copying = Copying::new("waited-stop");
    let waits = copying.source("kept-waits-on.bin", 4 * MIB);
    let other = copying.source("kept-other-on.bin", 4 * MIB);
    test_faults::at_offset("kept-waits-on.bin", 5 * MIB / 2, 2, At::fail_for_now());
    let id = super::generate_transfer_operation_id();
    let (cancel, pass) = (copying.cancel.clone(), id.clone());
    test_faults::at_offset(
        "kept-other-on.bin",
        MIB / 2,
        1,
        At::then(move || {
            sumafile_transfer::task::find(&pass).unwrap().stop();
            cancel.store(true, Ordering::Relaxed);
            until_told_to_end();
        }),
    );

    let (outcome, _) = copying.pass_called(
        &id,
        "copy",
        Request::Selection {
            sources: vec![
                waits.to_string_lossy().into_owned(),
                other.to_string_lossy().into_owned(),
            ],
            conflict_action: "error".into(),
        },
        Policy {
            low_level_retries: 2,
            high_level_retries: 2,
            ..Copying::policy()
        },
    );

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    // The other file had no checkpoint yet: nothing of it is kept.
    assert_eq!(
        kept_by(&outcome),
        [(
            waits.to_string_lossy().into_owned(),
            copying
                .there("kept-waits-on.bin")
                .to_string_lossy()
                .into_owned(),
            5 * MIB / 2
        )]
    );
    assert_eq!(copying.left().len(), 2);
}

/// Closing SumaFile ends its transfers through the flag that cancels them,
/// after telling each that it is being stopped: what has a checkpoint stays,
/// and is offered at the next start.
#[test]
fn a_pass_stopped_for_closing_keeps_its_files() {
    let copying = Copying::new("closing");
    let source = copying.source("kept-closing.bin", 4 * MIB);
    let id = super::generate_transfer_operation_id();
    let (cancel, pass) = (copying.cancel.clone(), id.clone());
    test_faults::at_offset(
        "kept-closing.bin",
        5 * MIB / 2,
        1,
        At::then(move || {
            sumafile_transfer::task::find(&pass)
                .expect("the pass has a task while it runs")
                .stop();
            cancel.store(true, Ordering::Relaxed);
            until_told_to_end();
        }),
    );

    let (outcome, _) = copying.pass_called(
        &id,
        "copy",
        Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        Copying::policy(),
    );

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    // Closing does not wait for a flush: what is kept is what the last
    // checkpoint says, here the one at 2 MiB.
    assert_eq!(
        kept_by(&outcome),
        [(
            source.to_string_lossy().into_owned(),
            copying
                .there("kept-closing.bin")
                .to_string_lossy()
                .into_owned(),
            2 * MIB
        )]
    );
    assert_eq!(copying.kept("kept-closing.bin"), Some(2 * MIB));
}
