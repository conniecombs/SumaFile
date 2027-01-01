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
        Self::under(std::env::temp_dir().join(format!(
            "sumafile_kept_{name}_{}",
            super::generate_transfer_operation_id()
        )))
    }

    /// The same two folders in `root`, which is made for them and removed
    /// with them.
    pub(super) fn under(root: PathBuf) -> Self {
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

    /// One file at a time, with "Flush to disk before finishing each file"
    /// on: a file that is written whole is flushed and has its last
    /// checkpoint at its end. What a file is kept as without that flush is
    /// tested with [`Self::by_default`], and where a test turns it off.
    pub(super) fn policy() -> Policy {
        Policy {
            mode: Mode::Manual,
            manual_concurrency: 1,
            buffer_size_kib: (BUFFER / 1024) as usize,
            retry_sleep_ms: 10,
            flush_on_close: true,
            ..Policy::default()
        }
    }

    /// The same with the flush as the default settings have it, off.
    pub(super) fn by_default() -> Policy {
        Policy {
            flush_on_close: Policy::default().flush_on_close,
            ..Self::policy()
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
                        allow_stream_loss: false,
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

#[cfg(windows)]
#[test]
fn a_lost_move_reply_keeps_one_source_and_finishes_the_other_files() {
    for workers in [1, 3] {
        let job = Copying::new("lost_reply");
        test_faults::lists_under(&job.out(), &job.root.join("lists"));
        let source = job.root.join("src").join("batch");
        fs::create_dir(&source).unwrap();
        for i in 0..12 {
            fs::write(source.join(format!("{i}.txt")), b"original").unwrap();
        }
        // Force a staged move, not an atomic rename of the whole folder.
        let policy = Policy {
            mounted_cloud_folders: job.out().to_string_lossy().into_owned(),
            manual_concurrency: workers,
            ..Copying::policy()
        };
        test_faults::lose_first_rename_reply(&job.out());
        let error = super::bench::transfer(
            "move",
            vec![source.clone()],
            &job.out(),
            "error",
            policy.clone(),
        )
        .unwrap_err();
        assert_eq!(error.outcome.failed.len(), 1, "{error:?}");
        assert!(error.outcome.pending.is_empty());
        let failed = &error.outcome.failed[0];
        assert_eq!(failed.kind, "uncertain");
        assert_same(&failed.source, b"original");
        assert_same(&failed.destination, b"original");
        assert_eq!(fs::read_dir(&source).unwrap().count(), 1);

        // Undo owns only the verified children of the new folder.
        assert_eq!(error.outcome.committed.len(), 1);
        let receipt = error.outcome.committed[0].changes.as_ref().unwrap();
        assert_eq!(receipt.files.len(), 11);
        for name in &receipt.files {
            let target = job.there("batch").join(name);
            assert_ne!(target, Path::new(&failed.destination));
            assert_same(target, b"original");
        }

        // The original destination remains usable without acknowledging a hold.
        let next = job.source("next.bin", 16);
        job.copy(&[&next], policy).0.unwrap();
        assert_same(job.there("next.bin"), &bytes_of(16));
    }
}

#[test]
fn an_exact_retry_never_accepts_different_bytes_of_the_same_size() {
    let job = Copying::new("retry_size");
    let source = job.source("file.bin", 16);
    fs::write(job.there("file.bin"), [9u8; 16]).unwrap();
    let policy = Policy {
        check_mode: CheckMode::SizeOnly,
        ..Copying::policy()
    };
    let error = job.retry(&[&source], policy).0.unwrap_err();
    assert_eq!(error.outcome.failed.len(), 1);
    assert!(error.outcome.failed[0].is_conflict());
    assert_same(job.there("file.bin"), &[9u8; 16]);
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

/// The user cancels while another program has the partial file open, and
/// it cannot be deleted. It is not a kept file for that: it is not named as
/// one, not offered at the next start, and removed by whoever comes to the
/// folder next, as it was before large files were kept.
#[test]
fn a_cancelled_file_that_cannot_be_deleted_is_not_kept() {
    use sumafile_transfer::staging::in_use;
    let copying = Copying::new("cancel-held");
    let name = "kept-cancel-held.bin";
    let source = copying.source(name, 4 * MIB);
    let (cancel, out) = (copying.cancel.clone(), copying.out());
    test_faults::at_offset(
        name,
        5 * MIB / 2,
        1,
        At::then(move || {
            in_use::hold(&out);
            cancel.store(true, Ordering::Relaxed);
            // Not before the pass has told the file to end: the file could
            // otherwise be done, and have its name, before the cancel is seen.
            until_told_to_end();
        }),
    );

    let (outcome, _) = copying.copy(&[&source], Copying::policy());
    in_use::release(&copying.out());

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    assert_eq!(kept_by(&outcome), []);
    assert_eq!(copying.left().len(), 2, "the file could not be deleted");
    assert_eq!(copying.kept(name), None, "a cancelled file is kept");
    sumafile_transfer::journal::recover_directory(&copying.out()).unwrap();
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
    // file gets there when the setting is on: four flushes of the file, and
    // the record's first line and four checkpoint lines, each flushed.
    assert_eq!(with.get(Op::Flush), 4 + 5, "{}", with.describe());

    let small = copying.source("cost-small.bin", MIB / 2);
    counter.reset();
    copying.copy(&[&small], Copying::policy()).0.unwrap();
    let without = counter.counts();
    assert_eq!(without.get(Op::Flush), 1, "{}", without.describe());
}

/// "Flush to disk before finishing each file" is off by default: a copied
/// file gets its name without a flush. With the setting on it is flushed
/// once. A copy that is verified is flushed whatever the setting says: its
/// checksum is of what the drive holds. (A move is: `crash.rs`,
/// `a_moved_file_is_flushed_twice_and_a_copied_file_once`.)
#[test]
fn a_copy_is_flushed_at_its_end_when_the_setting_is_on_or_it_is_verified() {
    assert!(!Policy::default().flush_on_close);
    let flushes = |name: &str, policy: Policy| -> u64 {
        let copying = Copying::new(name);
        // Under the size from which a file keeps checkpoints.
        let source = copying.source(&format!("{name}.bin"), MIB / 2);
        let counter = Counter::under(&copying.out());
        copying.copy(&[&source], policy).0.unwrap();
        assert_same(copying.there(&format!("{name}.bin")), &bytes_of(MIB / 2));
        counter.counts().get(Op::Flush)
    };

    assert_eq!(flushes("flush-default", Copying::by_default()), 0);
    assert_eq!(flushes("flush-on", Copying::policy()), 1);
    let verified = Policy {
        check_mode: CheckMode::Checksum,
        ..Copying::by_default()
    };
    assert_eq!(flushes("flush-verified", verified), 1);
}

/// A file that keeps checkpoints is flushed for every step of bytes that
/// was written, so that Windows never holds much of it back. Only a
/// checkpoint writes a line: with one for every two megabytes and a flush
/// for every half megabyte, a file of four megabytes is flushed seven times
/// before its end (at 2 MiB by its checkpoint), and its record twice, for
/// its first line and that checkpoint's.
#[test]
fn a_file_is_flushed_between_two_checkpoints_without_a_line() {
    let copying = Copying::new("paced");
    test_faults::resumable_under(&copying.out(), MIB, 2 * MIB);
    test_faults::flush_step_under(&copying.out(), MIB / 2);
    let source = copying.source("kept-paced.bin", 4 * MIB);
    let counter = Counter::under(&copying.out());

    copying.copy(&[&source], Copying::by_default()).0.unwrap();

    let counts = counter.counts();
    assert_eq!(counts.get(Op::Flush), 7 + 2, "{}", counts.describe());
    assert_same(copying.there("kept-paced.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A flush between two checkpoints is no checkpoint. The file was flushed
/// at 2.5, 3 and 3.5 MiB when a write fails, which leaves what was written
/// since the last checkpoint in doubt: its record names the two megabytes
/// of its one checkpoint, and the next try goes on from there.
#[test]
fn a_file_flushed_after_its_last_checkpoint_is_kept_up_to_the_checkpoint() {
    let copying = Copying::new("paced-write");
    test_faults::resumable_under(&copying.out(), MIB, 2 * MIB);
    test_faults::flush_step_under(&copying.out(), MIB / 2);
    let name = "kept-paced-write.bin";
    let source = copying.source(name, 4 * MIB);
    test_faults::at_offset(name, 7 * MIB / 2, 1, At::write_fails_for_good());

    let (outcome, _) = copying.copy(&[&source], Copying::by_default());

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.kept(name), Some(2 * MIB));
    let (partial, record) = copying.kept_pair();
    let record = fs::read_to_string(record).unwrap();
    let checkpoints = record.lines().filter(|line| line.contains("\"at\""));
    assert_eq!(checkpoints.count(), 1, "{record}");
    let held = fs::read(partial).unwrap();
    assert!(held.len() as u64 >= 2 * MIB, "{} bytes", held.len());
    assert!(held[..(2 * MIB) as usize] == bytes_of(2 * MIB)[..]);

    let (outcome, updates) = copying.retry(&[&source], Copying::by_default());

    outcome.unwrap();
    assert_eq!(written(&updates), 2 * MIB, "the rest was written");
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// With "Verify copies with a checksum" a checkpoint carries the
/// fingerprint of every byte since the one before, also of the bytes that
/// were flushed in between: the file that is continued is checked against
/// its fingerprints and found whole, and only the rest of it is written.
#[test]
fn a_flush_between_two_checkpoints_leaves_the_block_its_fingerprint() {
    let copying = Copying::new("paced-verified");
    test_faults::resumable_under(&copying.out(), MIB, 2 * MIB);
    test_faults::flush_step_under(&copying.out(), MIB / 2);
    let name = "kept-paced-verified.bin";
    // Flushed at 0.5, 1 and 1.5 MiB, noted at 2 MiB, flushed at 2.5 and
    // 3 MiB, and noted at 3 MiB when the file is given up.
    let source = copying.stop_at_with(name, 4 * MIB, 3 * MIB, Copying::verified());
    let record = fs::read_to_string(copying.kept_pair().1).unwrap();
    let checkpoints: Vec<&str> = record
        .lines()
        .filter(|line| line.contains("\"at\""))
        .collect();
    assert_eq!(checkpoints.len(), 2, "{record}");
    assert!(
        checkpoints.iter().all(|line| line.contains("\"hash\"")),
        "{record}"
    );

    let (outcome, updates) = copying.retry(&[&source], Copying::verified());

    outcome.unwrap();
    assert_eq!(written(&updates), MIB, "only the rest was written");
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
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

/// "Flush to disk before finishing each file" is off, and the file had no
/// checkpoint in its middle: it was copied in less time than one takes.
/// Another program has it open when it is to get its name. The file is
/// whole, so it is flushed and kept; it used to be deleted, and the next
/// try copied it again from its first byte.
#[test]
fn without_the_flush_a_whole_file_whose_rename_is_refused_is_kept() {
    let copying = Copying::new("noflush-held");
    let name = "kept-noflush-held.bin";
    // As long as a file must be to be continued, and no longer: its only
    // checkpoint would be the one at its end.
    let source = copying.source(name, MIB);
    test_faults::refuse_naming(name, 1);
    let policy = Policy {
        flush_on_close: false,
        high_level_retries: 1,
        ..Copying::policy()
    };

    let (outcome, _) = copying.copy(&[&source], policy.clone());

    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.kept(name), Some(MIB), "the whole file is kept");
    let reads = Counter::under(&copying.root.join("src"));

    let (outcome, updates) = copying.retry(&[&source], policy);

    outcome.unwrap();
    assert_eq!(reads.counts().get(Op::Read), 0, "the source was read again");
    assert_eq!(written(&updates), 0, "the file only needed its name");
    assert_same(copying.there(name), &bytes_of(MIB));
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

/// Puts a file with `bytes` where the kept file is, under its name: the
/// kept file has another identity on the volume from here on.
fn another_file_under_the_name(copying: &Copying, bytes: &[u8]) {
    let partial = copying.kept_pair().0;
    // Written beside it first: a file made right after another was removed
    // can be given the number the removed one had.
    let other = copying.out().join("another file");
    fs::write(&other, bytes).unwrap();
    fs::remove_file(&partial).unwrap();
    fs::rename(&other, &partial).unwrap();
}

/// The try that was to compare such a file with its source failed before
/// it had: the source could not be read for a moment. The try after it
/// still compares. It used to go on with the file on its checkpoint's word,
/// which nothing stood behind any more: where a file gets its name through
/// the handle it was written through, that named a file nobody had looked
/// at, and elsewhere the whole file was copied to be refused its name.
#[test]
fn a_kept_file_that_changed_identity_is_compared_by_the_try_after_one_that_failed() {
    let copying = Copying::new("copy-again");
    let name = "kept-copy-again.bin";
    let source = copying.stop_at(name, 4 * MIB, 5 * MIB / 2);
    let kept = fs::read(copying.kept_pair().0).unwrap();
    another_file_under_the_name(&copying, &kept);
    test_faults::fail_comparing(name, 1);
    let reads = Counter::under(&copying.root.join("src"));

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 3 * MIB / 2);
    // Its kept part was read from the source to be compared.
    let rest = (4 * MIB - 5 * MIB / 2) / BUFFER;
    assert!(reads.counts().get(Op::Read) > rest);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The same with other bytes under the name: the try after the one that
/// failed finds that out, and the file is written again.
#[test]
fn a_stranger_under_the_name_is_found_out_by_the_try_after_one_that_failed() {
    let copying = Copying::new("stranger-again");
    let name = "kept-stranger-again.bin";
    let source = copying.stop_at(name, 4 * MIB, 5 * MIB / 2);
    another_file_under_the_name(&copying, &vec![0u8; (5 * MIB / 2) as usize]);
    test_faults::fail_comparing(name, 1);

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 4 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// The stranger is to be emptied, and the drive refuses that once. The try
/// after it empties the file and writes it from its first byte: from then
/// on the file under the name is the transfer's, and it gets its name. It
/// used to be written whole and then refused its name, because the record
/// still had the identity of the file that was there before.
#[test]
fn a_stranger_whose_emptying_failed_is_written_again_and_named() {
    let copying = Copying::new("stranger-emptied");
    let name = "kept-stranger-emptied.bin";
    let source = copying.stop_at(name, 4 * MIB, 5 * MIB / 2);
    another_file_under_the_name(&copying, &vec![0u8; (5 * MIB / 2) as usize]);
    test_faults::fail_emptying(name, 1);

    let (outcome, updates) = copying.retry(&[&source], Copying::policy());

    outcome.unwrap();
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(written(&updates), 4 * MIB);
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A kept file that turns out to hold other bytes is written again. Its
/// record takes the checkpoints back before the file is emptied, and says
/// that the file under the name is the transfer's (its identity as it is
/// now) only after that. In the other order a stop between the steps left
/// a record that vouched for a stranger's bytes up to the old checkpoint.
#[test]
fn a_file_that_is_written_again_takes_its_checkpoints_back_before_it_is_vouched_for() {
    let copying = Copying::new("stranger-order");
    let name = "kept-stranger-order.bin";
    let source = copying.stop_at(name, 4 * MIB, 5 * MIB / 2);
    another_file_under_the_name(&copying, &vec![0u8; (5 * MIB / 2) as usize]);
    // The try that writes the file again stops after its first checkpoint,
    // so that the record is still there to be read.
    test_faults::at_offset(name, 3 * MIB / 2, 1, At::fail_for_good());

    let (outcome, _) = copying.retry(&[&source], Copying::policy());

    assert_eq!(failed_sources(&outcome).len(), 1);
    let record = fs::read_to_string(copying.kept_pair().1).unwrap();
    let lines: Vec<&str> = record.lines().collect();
    let states: Vec<usize> = (0..lines.len())
        .filter(|line| lines[*line].contains("\"staged_id\""))
        .collect();
    assert_eq!(
        states.len(),
        3,
        "expected creation, ownership change and proof: {record}"
    );
    let state = |i: usize| serde_json::from_str::<serde_json::Value>(lines[states[i]]).unwrap();
    assert_eq!(state(0)["staged_id"], state(1)["staged_id"]);
    assert_ne!(state(0)["generation"], state(1)["generation"]);
    assert_eq!(state(1)["generation"], state(2)["generation"]);
    assert_ne!(state(1)["staged_id"], state(2)["staged_id"]);
    let taken_back = lines
        .iter()
        .position(|line| *line == sumafile_transfer::resume::cut_line(0))
        .expect("the checkpoints were taken back");
    assert!(
        states[1] < taken_back && taken_back < states[2],
        "vouched for first: {record}"
    );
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

/// A reader can be several buffers ahead when a write stops. The first
/// checkpoint must describe only the prefix actually written, including
/// when the ordinary checkpoint interval has not elapsed.
#[test]
fn a_verified_pipeline_keeps_the_written_prefix_on_early_stop() {
    let copying = Copying::new("early-prefix");
    let name = "kept-early-prefix.bin";
    let at = 3 * MIB / 4;
    let policy = Policy {
        buffer_size_kib: 256,
        ..Copying::verified()
    };
    let source = copying.stop_at_with(name, 3 * MIB, at, policy.clone());
    let record = fs::read_to_string(copying.kept_pair().1).unwrap();
    let kept = sumafile_transfer::resume::fold(record.lines().map(str::as_bytes));
    let bytes = fs::read(&source).unwrap();
    let mut expected = sumafile_transfer::staging::ContentHasher::new();
    expected.update(&bytes[..at as usize]);
    assert_eq!(kept.blocks.len(), 1);
    assert_eq!(kept.blocks[0].end, at);
    assert_eq!(kept.blocks[0].hash, Some(expected.finish()));

    let (outcome, updates) = copying.retry(&[&source], policy);
    outcome.unwrap();
    assert_eq!(written(&updates), 3 * MIB - at);
    assert_same(copying.there(name), &bytes);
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
    // nine reads and more including the generation update at takeover.
    let reads_back = read_back.counts().get(Op::Read);
    assert!((6..=8).contains(&reads_back), "{reads_back} reads");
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

fn set_read_only(path: &Path, read_only: bool) {
    let mut permissions = fs::metadata(path).unwrap().permissions();
    #[allow(clippy::permissions_set_readonly_false)]
    permissions.set_readonly(read_only);
    fs::set_permissions(path, permissions).unwrap();
}

/// A read-only file moved to another drive, whose write failed once: the
/// retry publishes it by its path, and its last flush opens it past its
/// attribute. The move used to fail once the copy was published, and kept
/// its source beside it.
#[test]
fn a_read_only_file_moved_to_another_volume_after_a_failed_write_finishes() {
    let copying = Copying::new("read-only-retried");
    super::crash::declare_other_volume(&copying.out());
    sumafile_transfer::staging::read_only_rule::applies_under(&copying.root);
    let source = copying.source("kept-read-only-retried.bin", 4 * MIB);
    set_read_only(&source, true);
    test_faults::at_offset(
        "kept-read-only-retried.bin",
        5 * MIB / 2,
        1,
        At::write_fails_for_now(),
    );
    let selection = Request::Selection {
        sources: vec![source.to_string_lossy().into_owned()],
        conflict_action: "error".into(),
    };
    let policy = Policy {
        low_level_retries: 3,
        ..Copying::policy()
    };

    let (outcome, _) = copying.pass("move", selection, policy);

    sumafile_transfer::staging::read_only_rule::lifted(&copying.root);
    let there = copying.there("kept-read-only-retried.bin");
    let finished = outcome.map(|_| ()).map_err(|e| e.message);
    let read_only = fs::metadata(&there).map(|m| m.permissions().readonly());
    if there.exists() {
        set_read_only(&there, false);
    }
    finished.expect("the move finishes");
    assert!(!source.exists());
    assert_same(&there, &bytes_of(4 * MIB));
    assert!(read_only.unwrap(), "the copy is read-only like its source");
    assert!(copying.left().is_empty(), "{:?}", copying.left());
}

/// A read-only file whose move stopped is continued from its checkpoint by
/// the next pass, which publishes it by its path: its last flush opens it
/// past its attribute, and the move finishes.
#[test]
fn a_continued_move_of_a_read_only_file_finishes_and_stays_read_only() {
    let copying = Copying::new("read-only-continued");
    super::crash::declare_other_volume(&copying.out());
    sumafile_transfer::staging::read_only_rule::applies_under(&copying.root);
    let source = copying.source("kept-read-only-continued.bin", 4 * MIB);
    set_read_only(&source, true);
    test_faults::at_offset(
        "kept-read-only-continued.bin",
        5 * MIB / 2,
        1,
        At::fail_for_good(),
    );
    let selection = || Request::Selection {
        sources: vec![source.to_string_lossy().into_owned()],
        conflict_action: "error".into(),
    };
    let (outcome, _) = copying.pass("move", selection(), Copying::verified());
    assert_eq!(failed_sources(&outcome).len(), 1);
    assert!(source.exists());
    assert_eq!(
        copying.kept("kept-read-only-continued.bin"),
        Some(5 * MIB / 2)
    );

    let (outcome, _) = copying.pass("move", selection(), Copying::verified());

    sumafile_transfer::staging::read_only_rule::lifted(&copying.root);
    let there = copying.there("kept-read-only-continued.bin");
    let finished = outcome.map(|_| ()).map_err(|e| e.message);
    let read_only = fs::metadata(&there).map(|m| m.permissions().readonly());
    if there.exists() {
        set_read_only(&there, false);
    }
    finished.expect("the continued move finishes");
    assert!(!source.exists());
    assert_same(&there, &bytes_of(4 * MIB));
    assert!(read_only.unwrap(), "the copy is read-only like its source");
    assert!(copying.left().is_empty(), "{:?}", copying.left());
}

/// F21 of the audit of 2026-12-09. A move on one drive replaces a file: the
/// file that is there is moved aside, the source takes its name, and what
/// was moved aside is deleted. When only that last delete is refused, the
/// move has happened; it was reported as failed, with a source that is no
/// longer there, so it could be neither retried nor undone nor counted.
#[test]
fn a_replacing_move_whose_old_file_cannot_be_cleared_away_is_a_move_that_was_made() {
    let copying = Copying::new("backup-stays");
    let source = copying.source("report.txt", 1000);
    let there = copying.there("report.txt");
    fs::write(&there, b"the old report").unwrap();
    // Nothing under the destination can be deleted: the old file, moved
    // aside, stays there.
    sumafile_transfer::staging::in_use::hold(&copying.out());

    let (outcome, _) = copying.pass(
        "move",
        Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "replace".into(),
        },
        Copying::policy(),
    );
    sumafile_transfer::staging::in_use::release(&copying.out());

    let moved = outcome.expect("the move was made");
    assert_eq!(moved.len(), 1);
    assert_eq!(moved[0].source, source.to_string_lossy());
    assert!(!source.exists(), "the source has its new name");
    assert_same(there, &bytes_of(1000));
}

/// F02 of the audit of 2026-12-09. A move stops and its large file is kept.
/// Before it is continued, the part of the source that was already copied
/// changes, to the same length and with the same time, so the kept file is
/// still taken for this source's. The kept part holds the old bytes, and its
/// blocks say it is good: they say what was read then, not what the source
/// holds now. The move used to end well, with the old bytes at the
/// destination and the source, which held the only copy of the new ones,
/// deleted.
#[test]
fn a_continued_move_never_deletes_a_source_the_destination_does_not_hold() {
    check_changed_prefix(Copying::verified(), "kept-changed.bin");
}

#[test]
fn an_ordinary_move_checks_retained_bytes_before_deleting_its_source() {
    check_changed_prefix(Copying::policy(), "kept-ordinary-changed.bin");
}

fn check_changed_prefix(policy: Policy, name: &str) {
    let copying = Copying::new("moved-changed");
    super::crash::declare_other_volume(&copying.out());
    let source = copying.source(name, 4 * MIB);
    test_faults::at_offset(name, 5 * MIB / 2, 1, At::fail_for_good());
    let selection = || Request::Selection {
        sources: vec![source.to_string_lossy().into_owned()],
        conflict_action: "error".into(),
    };
    let (outcome, _) = copying.pass("move", selection(), policy.clone());
    assert_eq!(failed_sources(&outcome).len(), 1);
    assert_eq!(copying.kept(name), Some(5 * MIB / 2));
    {
        use std::io::{Seek, SeekFrom, Write};
        let modified = fs::metadata(&source).unwrap().modified().unwrap();
        let mut file = fs::OpenOptions::new().write(true).open(&source).unwrap();
        file.seek(SeekFrom::Start(100)).unwrap();
        file.write_all(b"!").unwrap();
        file.set_modified(modified).unwrap();
    }
    let mut now = bytes_of(4 * MIB);
    now[100] = b'!';
    assert_eq!(fs::read(&source).unwrap(), now);

    let (outcome, _) = copying.pass("move", selection(), policy.clone());

    // Either the move was refused and the source is still there, or the
    // destination holds what the source held when it was deleted.
    if source.exists() {
        assert_eq!(fs::read(&source).unwrap(), now);
        assert_eq!(failed_sources(&outcome).len(), 1);
    } else {
        outcome.unwrap();
        assert_same(copying.there(name), &now);
    }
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

/// Even on NTFS, exercise the weaker provider path. A successful prefix
/// comparison before continuing cannot stand in for the final read-back.
#[test]
fn a_weak_retry_rechecks_the_compared_prefix_after_writing_the_suffix() {
    let copying = Copying::new("weak-prefix");
    let name = "weak-prefix.bin";
    let source = copying.source(name, 4 * MIB);
    test_faults::weaken_next_retry(&source);
    test_faults::at_offset(name, 5 * MIB / 2, 1, At::fail_for_now());
    test_faults::corrupt_at(name, MIB / 2);

    let (outcome, _) = copying.copy(&[&source], Copying::verified());

    outcome.unwrap();
    assert_same(copying.there(name), &bytes_of(4 * MIB));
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
    let checkpoint = kept_files(&copying.out(), SystemTime::now()).pop().unwrap();
    assert_eq!(
        told["kept_files"],
        serde_json::json!([{
            "source": source.to_string_lossy(),
            "destination": copying.there("kept-named-kept.bin").to_string_lossy(),
            "bytes": 5 * MIB / 2,
            "recordId": checkpoint.record_id(),
            "generation": checkpoint.generation,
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

/// A conflict met before a full drive stopped the pass is the user's to
/// answer: it is reported, and not handed back as a selection the pass never
/// started. Handed back, it went into the next pass with "error" in place of
/// the user's answer, and a Skip was lost.
#[test]
fn a_full_drive_does_not_hand_back_a_conflict_as_not_started() {
    let copying = Copying::new("full_conflict");
    let conflict = copying.source("a-conflict.txt", 1024);
    fs::write(copying.there("a-conflict.txt"), b"already there").unwrap();
    let big = copying.source("b-big.bin", 4 * MIB);
    let waiting = copying.source("c-waiting.bin", 4 * MIB);
    test_faults::fill_destination_under(&copying.out(), 0);

    let (outcome, _) = copying.copy(&[&conflict, &big, &waiting], Copying::policy());
    test_faults::make_room_under(&copying.out());

    let stopped = outcome.as_ref().unwrap_err();
    assert_eq!(stopped.outcome.status, "failed");
    let failed: Vec<(String, String)> = stopped
        .outcome
        .failed
        .iter()
        .map(|failure| (failure.source.clone(), failure.kind.clone()))
        .collect();
    assert!(
        failed.contains(&(conflict.to_string_lossy().into_owned(), "conflict".into())),
        "{failed:?}"
    );
    assert_eq!(
        stopped.outcome.pending,
        [big.to_string_lossy(), waiting.to_string_lossy()]
    );
    assert_eq!(
        fs::read(copying.there("a-conflict.txt")).unwrap(),
        b"already there"
    );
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
        recorded[0].discard(),
        Ok(sumafile_transfer::journal::Discard::Removed(5 * MIB / 2))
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

/// Copies two small files as the pass `id`, and at the second does `what`
/// and waits for the pass to tell the file to end. Answers the sources.
fn two_small_files_ended_at_the_second(
    copying: &Copying,
    id: &str,
    what: impl Fn() + Send + Sync + 'static,
) -> (Outcome, PathBuf, PathBuf) {
    // Small: nothing of them is kept to be continued.
    let first = copying.source("whole-first.bin", MIB / 2);
    let second = copying.source("whole-second.bin", MIB / 2);
    test_faults::at_offset(
        "whole-second.bin",
        0,
        1,
        At::then(move || {
            what();
            until_told_to_end();
        }),
    );
    let (outcome, _) = copying.pass_called(
        id,
        "copy",
        Request::Selection {
            sources: vec![
                first.to_string_lossy().into_owned(),
                second.to_string_lossy().into_owned(),
            ],
            conflict_action: "error".into(),
        },
        Copying::policy(),
    );
    (outcome, first, second)
}

/// SumaFile is closed in the middle of a transfer of several files. The
/// next start offers the transfer with everything that was selected, as it
/// does after a crash. It used to offer the large file that was in flight,
/// if there was one, and say nothing of the files that had not started.
#[test]
fn a_pass_stopped_for_closing_is_offered_whole_at_the_next_start() {
    let copying = Copying::new("closing-whole");
    let lists = copying.root.join("lists");
    test_faults::lists_under(&copying.out(), &lists);
    let id = super::generate_transfer_operation_id();
    let (cancel, pass) = (copying.cancel.clone(), id.clone());

    let (outcome, first, second) = two_small_files_ended_at_the_second(&copying, &id, move || {
        sumafile_transfer::task::find(&pass)
            .expect("the pass has a task while it runs")
            .stop();
        cancel.store(true, Ordering::Relaxed);
    });

    let stopped = outcome.unwrap_err();
    assert_eq!(stopped.outcome.status, "cancelled");
    assert_eq!(stopped.outcome.committed.len(), 1);
    let report = sumafile_transfer::interrupted::recover_interrupted(&lists);
    assert_eq!(report.resumable.len(), 1, "{:?}", report.resumable);
    let offered = &report.resumable[0];
    assert!(!offered.ended, "offered for its kept files only");
    assert_eq!(
        offered.items,
        [
            (first, copying.there("whole-first.bin")),
            (second, copying.there("whole-second.bin")),
        ]
    );
    assert_eq!(offered.kept, []);
    assert_eq!(offered.destination, copying.out());
}

/// The user's cancel is no reason for an offer: the transfer was given up.
#[test]
fn a_cancelled_pass_is_not_offered_at_the_next_start() {
    let copying = Copying::new("cancelled-whole");
    let lists = copying.root.join("lists");
    test_faults::lists_under(&copying.out(), &lists);
    let id = super::generate_transfer_operation_id();
    let cancel = copying.cancel.clone();

    let (outcome, _, _) = two_small_files_ended_at_the_second(&copying, &id, move || {
        cancel.store(true, Ordering::Relaxed);
    });

    assert_eq!(outcome.unwrap_err().outcome.status, "cancelled");
    let report = sumafile_transfer::interrupted::recover_interrupted(&lists);
    assert_eq!(report.resumable, []);
    assert!(
        fs::read_dir(&lists).unwrap().next().is_none(),
        "a list was left"
    );
}

/// The settings with which a file of a megabyte or more is copied in four
/// streams, each writing its own quarter of the file.
fn in_streams() -> Policy {
    Policy {
        multi_thread_streams: 4,
        multi_thread_cutoff_mib: 1,
        ..Copying::policy()
    }
}

/// What the last line of the kept file's record says is on the drive: the
/// first gap, and each stream's `[start, done, end]`.
fn noted_ranges(copying: &Copying) -> (u64, Vec<[u64; 3]>) {
    let record = fs::read_to_string(copying.kept_pair().1).unwrap();
    let last: sumafile_transfer::resume::Checkpoint =
        serde_json::from_str(record.lines().last().unwrap()).unwrap();
    (last.at, last.ranges)
}

/// What the whole record adds up to, also when its last line is not a
/// checkpoint.
fn noted(copying: &Copying) -> sumafile_transfer::resume::Kept {
    let record = fs::read(copying.kept_pair().1).unwrap();
    sumafile_transfer::resume::fold(record.split(|byte| *byte == b'\n'))
}

fn missing(ranges: &[[u64; 3]]) -> u64 {
    ranges.iter().map(|[_, done, end]| end - done).sum()
}

/// The streams of a file run side by side, and how far one has got when
/// another stops is a matter of the moment. A test says so itself: the
/// first stream tells when it has come to its last buffer, and a stream
/// that calls what this returns waits for that. The file's first gap is
/// then past its first megabyte less one buffer, whatever the moment.
fn first_stream_at_its_end(name: &str) -> impl Fn() + Send + Sync + 'static {
    let there = Arc::new(AtomicBool::new(false));
    let tells = there.clone();
    test_faults::at_byte(
        name,
        MIB - BUFFER,
        At::then(move || tells.store(true, Ordering::Relaxed)),
    );
    move || {
        while !there.load(Ordering::Relaxed) {
            std::thread::sleep(std::time::Duration::from_millis(1));
        }
    }
}

/// The second stream of `name` (1 MiB to 2 MiB) stops for good at 1.5 MiB,
/// once the first stream has come to its last buffer. The first gap of the
/// kept file is then at 1.5 MiB at most, and past zero.
fn stop_the_second_stream(name: &str) {
    let first = first_stream_at_its_end(name);
    test_faults::at_byte(name, 5 * MIB / 4, At::then(first));
    test_faults::at_byte(name, 3 * MIB / 2, At::fail_for_good());
}

/// A file of four megabytes under `copying` gets one checkpoint, when its
/// streams have written three megabytes together, and the last stream of
/// `name` (3 MiB to 4 MiB) waits at 3.5 MiB until it was taken. Whatever
/// the moment, that checkpoint has the last stream at 3.5 MiB at most, and
/// the first stream past its first half megabyte: the three megabytes are
/// not there without it.
fn hold_the_last_stream_for_the_checkpoint(copying: &Copying, name: &'static str) {
    test_faults::resumable_under(&copying.out(), MIB, 3 * MIB);
    test_faults::at_byte(
        name,
        7 * MIB / 2,
        At::then(move || {
            while test_faults::ranges_noted(name) == 0 {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
        }),
    );
}

/// A file written in several streams reaches its full length as soon as its
/// last stream has written, with holes where the others have not. When one
/// stream fails before the file has a checkpoint and the file cannot be
/// emptied, its bytes are in doubt: it is not kept. Taken for a whole file
/// whose name was refused, it was flushed and noted as complete, and the
/// next pass named it, holes and all; a move then deleted the source.
#[test]
fn a_file_in_streams_that_could_not_be_emptied_is_not_kept_as_whole() {
    let copying = Copying::new("streams_holes");
    test_faults::several_streams_under(&copying.out());
    // No checkpoint before the file is done.
    test_faults::resumable_under(&copying.out(), MIB, 64 * MIB);
    let name = "kept-holes.bin";
    let source = copying.source(name, 4 * MIB);
    let out = copying.out();
    // A write of the second stream fails for good once the last stream has
    // written the end of the file: what the streams wrote is in doubt.
    test_faults::at_byte(
        name,
        5 * MIB / 4,
        At::then(move || {
            let at_full_length = || {
                fs::read_dir(&out).unwrap().any(|entry| {
                    let entry = entry.unwrap();
                    entry
                        .file_name()
                        .to_string_lossy()
                        .contains(".sumafile-partial")
                        && entry.metadata().is_ok_and(|meta| meta.len() == 4 * MIB)
                })
            };
            while !at_full_length() {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
        }),
    );
    test_faults::at_byte(name, 3 * MIB / 2, At::write_fails_for_good());
    test_faults::fail_emptying(name, 1);

    let (outcome, _) = copying.copy(&[&source], in_streams());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    assert_ne!(copying.kept(name), Some(4 * MIB), "kept as a whole file");

    let (outcome, _) = copying.retry(&[&source], in_streams());

    outcome.unwrap();
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// A file written in several streams has bytes at four places at once, and
/// reaches as far as its furthest stream has written. What is on the drive
/// is noted for each stream, and the next pass has each stream go on where
/// it stopped.
#[test]
fn a_file_in_several_streams_is_continued_range_by_range() {
    let copying = Copying::new("streams");
    test_faults::several_streams_under(&copying.out());
    let source = copying.source("kept-streams.bin", 4 * MIB);
    stop_the_second_stream("kept-streams.bin");

    let (outcome, _) = copying.copy(&[&source], in_streams());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    let (at, ranges) = noted_ranges(&copying);
    assert_eq!(ranges.len(), 4, "{ranges:?}");
    assert_eq!(ranges[1], [MIB, 3 * MIB / 2, 2 * MIB]);
    assert_eq!(at, sumafile_transfer::resume::contiguous(&ranges));
    assert!((MIB - BUFFER..=3 * MIB / 2).contains(&at), "{ranges:?}");
    assert_eq!(copying.kept("kept-streams.bin"), Some(at));
    let left = missing(&ranges);
    assert!((MIB / 2..4 * MIB).contains(&left), "{ranges:?}");

    let (outcome, updates) = copying.copy(&[&source], in_streams());

    outcome.unwrap();
    assert_eq!(written(&updates), left, "only what was missing is written");
    assert_same(copying.there("kept-streams.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A stream whose write fails leaves what it wrote since the last
/// checkpoint in doubt. The checkpoint before stands: the next pass writes
/// again what came after it, in every stream.
#[test]
fn a_failed_write_in_a_stream_goes_back_to_the_last_checkpoint() {
    let copying = Copying::new("streams-write");
    test_faults::several_streams_under(&copying.out());
    let name = "kept-stream-write.bin";
    let source = copying.source(name, 4 * MIB);
    // The last stream waits for the checkpoint, writes on, and its write fails.
    hold_the_last_stream_for_the_checkpoint(&copying, name);
    test_faults::at_byte(name, 15 * MIB / 4, At::write_fails_for_good());

    let (outcome, _) = copying.copy(&[&source], in_streams());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    let (at, ranges) = noted_ranges(&copying);
    // As the checkpoint had it, not as it was when the write failed at
    // 3.75 MiB: what the stream wrote after the checkpoint is in doubt.
    assert!(ranges[3][1] <= 7 * MIB / 2, "{ranges:?}");
    assert!(at >= MIB / 2, "{ranges:?}");
    let left = missing(&ranges);
    assert!(left >= MIB / 2, "{ranges:?}");

    let (outcome, updates) = copying.copy(&[&source], in_streams());

    outcome.unwrap();
    assert_eq!(written(&updates), left);
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// Before its first checkpoint a file in several streams has nothing that
/// was flushed. A failed write then empties it, as it always did: how far
/// it reaches says nothing of what it holds.
#[test]
fn a_failed_write_before_the_first_checkpoint_empties_the_file() {
    let copying = Copying::new("streams-early");
    test_faults::several_streams_under(&copying.out());
    // No checkpoint is due within this file.
    test_faults::resumable_under(&copying.out(), MIB, 64 * MIB);
    let name = "kept-stream-early.bin";
    let source = copying.source(name, 4 * MIB);
    test_faults::at_byte(name, 15 * MIB / 4, At::write_fails_for_good());

    let (outcome, _) = copying.copy(&[&source], in_streams());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    assert_eq!(kept_by(&outcome), []);
    assert_eq!(copying.left(), Vec::<String>::new());

    let (outcome, updates) = copying.copy(&[&source], in_streams());
    outcome.unwrap();
    assert_eq!(written(&updates), 4 * MIB);
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// The next pass may not be one that copies in several streams: the
/// setting was turned off, or copies are verified with a checksum now. The
/// file then goes on in one stream from its first gap, and what the other
/// streams had written after it is written again.
#[test]
fn a_file_in_several_streams_that_cannot_use_them_again_goes_on_from_its_first_gap() {
    let copying = Copying::new("streams-one");
    test_faults::several_streams_under(&copying.out());
    let source = copying.source("kept-stream-one.bin", 4 * MIB);
    stop_the_second_stream("kept-stream-one.bin");
    let (outcome, _) = copying.copy(&[&source], in_streams());
    assert_eq!(failed_sources(&outcome).len(), 1);
    let (at, _) = noted_ranges(&copying);

    // Verified with a checksum: one stream, which sees every byte.
    let (outcome, updates) = copying.copy(&[&source], Copying::verified());

    outcome.unwrap();
    assert_eq!(written(&updates), 4 * MIB - at);
    assert_same(copying.there("kept-stream-one.bin"), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// Stopped by SumaFile closing: the file is not emptied, as a file in
/// several streams was whenever it stopped. Its last checkpoint is what is
/// kept, with its ranges, and the next pass goes on with them.
#[test]
fn a_stopped_file_in_several_streams_keeps_its_last_checkpoint() {
    let copying = Copying::new("streams-stop");
    test_faults::several_streams_under(&copying.out());
    let name = "kept-stream-stop.bin";
    let source = copying.source(name, 4 * MIB);
    hold_the_last_stream_for_the_checkpoint(&copying, name);
    let id = super::generate_transfer_operation_id();
    let (cancel, pass) = (copying.cancel.clone(), id.clone());
    test_faults::at_byte(
        name,
        7 * MIB / 2 + BUFFER,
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
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        in_streams(),
    );

    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");
    let (at, ranges) = noted_ranges(&copying);
    // As the one checkpoint had it: nothing was noted for the stop.
    assert!(ranges[3][1] <= 7 * MIB / 2, "{ranges:?}");
    assert_eq!(test_faults::ranges_noted(name), 1);
    assert_eq!(kept_by(&outcome).len(), 1);
    assert_eq!(kept_by(&outcome)[0].2, at);

    copying.cancel.store(false, Ordering::Relaxed);
    let (outcome, updates) = copying.copy(&[&source], in_streams());
    outcome.unwrap();
    assert_eq!(written(&updates), missing(&ranges));
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// A kept file that is no longer the recorded one is continued only after
/// its bytes were compared with the source. That comparison covers the file
/// up to its first gap, so that is where it goes on, in one stream: what
/// the other streams had written is not taken on trust.
#[test]
fn a_file_in_several_streams_that_changed_identity_goes_on_from_its_first_gap() {
    let copying = Copying::new("streams-copy");
    test_faults::several_streams_under(&copying.out());
    let source = copying.source("kept-stream-copy.bin", 4 * MIB);
    stop_the_second_stream("kept-stream-copy.bin");
    let (outcome, _) = copying.copy(&[&source], in_streams());
    assert_eq!(failed_sources(&outcome).len(), 1);
    let (at, _) = noted_ranges(&copying);
    let partial = copying.kept_pair().0;
    let copy = copying.out().join("a copy");
    fs::copy(&partial, &copy).unwrap();
    fs::remove_file(&partial).unwrap();
    fs::rename(&copy, &partial).unwrap();

    let (outcome, updates) = copying.copy(&[&source], in_streams());

    outcome.unwrap();
    assert_eq!(written(&updates), 4 * MIB - at);
    assert_same(copying.there("kept-stream-copy.bin"), &bytes_of(4 * MIB));
}

/// A file that goes on in one stream is cut at its first gap, and its
/// record stops naming ranges before that: also when the stream then stops
/// before its first checkpoint, nothing says any more that bytes lie beyond
/// the gap.
#[test]
fn a_file_that_goes_on_in_one_stream_no_longer_notes_ranges() {
    let copying = Copying::new("streams-end");
    test_faults::several_streams_under(&copying.out());
    let name = "kept-stream-end.bin";
    let source = copying.source(name, 4 * MIB);
    stop_the_second_stream(name);
    let (outcome, _) = copying.copy(&[&source], in_streams());
    assert_eq!(failed_sources(&outcome).len(), 1);
    let (at, ranges) = noted_ranges(&copying);
    assert!(!ranges.is_empty());

    // One stream now, with no checkpoint due within the file, stopped by
    // SumaFile closing: nothing is flushed or noted for it.
    test_faults::resumable_under(&copying.out(), MIB, 64 * MIB);
    let id = super::generate_transfer_operation_id();
    let (cancel, pass) = (copying.cancel.clone(), id.clone());
    test_faults::at_offset(
        name,
        at + MIB / 4,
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
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        Copying::policy(),
    );
    assert_eq!(outcome.as_ref().unwrap_err().outcome.status, "cancelled");

    let kept = noted(&copying);
    assert_eq!(kept.at, at);
    assert!(kept.ranges.is_empty(), "{:?}", kept.ranges);

    // Streams again: there are no ranges to go on with, so one stream goes
    // on from the checkpoint.
    copying.cancel.store(false, Ordering::Relaxed);
    let (outcome, updates) = copying.copy(&[&source], in_streams());
    outcome.unwrap();
    assert_eq!(written(&updates), 4 * MIB - at);
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// A file written in several streams is flushed between two checkpoints as
/// a file in one stream is, for every step of bytes its streams have
/// written together, and no line is written for that flush. Here no
/// checkpoint is due before the file is whole, and a flush is due for every
/// megabyte. The last stream (3 MiB to 4 MiB) waits at 3.5 MiB until the
/// file was flushed: whatever the moment, a megabyte is written by then and
/// the file is not yet whole.
#[test]
fn a_file_in_several_streams_is_flushed_between_two_checkpoints() {
    let copying = Copying::new("streams-paced");
    test_faults::several_streams_under(&copying.out());
    test_faults::resumable_under(&copying.out(), MIB, 64 * MIB);
    test_faults::flush_step_under(&copying.out(), MIB);
    let name = "kept-stream-paced.bin";
    let source = copying.source(name, 4 * MIB);
    test_faults::at_byte(
        name,
        7 * MIB / 2,
        At::then(move || {
            while test_faults::streams_flushed(name) == 0 {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
        }),
    );

    let (outcome, _) = copying.copy(&[&source], in_streams());

    outcome.unwrap();
    assert!(test_faults::streams_flushed(name) >= 1);
    assert_eq!(test_faults::ranges_noted(name), 0, "no checkpoint was due");
    assert_same(copying.there(name), &bytes_of(4 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// A file in several streams reaches its full length long before it is
/// whole, so its length cannot say that it is. When its last byte is
/// written it is flushed and noted as whole, whatever the flush setting
/// says: a rename that is then refused costs a rename later, not the ranges
/// written again.
#[test]
fn a_whole_file_in_several_streams_is_noted_as_whole() {
    let copying = Copying::new("streams-whole");
    test_faults::several_streams_under(&copying.out());
    let name = "kept-stream-whole.bin";
    let source = copying.source(name, 4 * MIB);
    // A checkpoint with ranges is taken before the file is done.
    hold_the_last_stream_for_the_checkpoint(&copying, name);
    test_faults::refuse_naming(name, 1);
    let policy = Policy {
        flush_on_close: false,
        high_level_retries: 1,
        ..in_streams()
    };

    let (outcome, _) = copying.copy(&[&source], policy.clone());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    let kept = noted(&copying);
    assert_eq!(kept.at, 4 * MIB);
    assert!(kept.ranges.is_empty(), "{:?}", kept.ranges);

    let (outcome, updates) = copying.copy(&[&source], policy);
    outcome.unwrap();
    assert_eq!(written(&updates), 0, "the file only needed its name");
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// The last stream is done, so the file has its full length, and then
/// another stream stops in the middle of its range. A file that long was
/// taken for whole, flushed and noted as complete: the next pass would
/// have given it its name with a hole in it.
#[test]
fn a_file_at_full_length_with_a_gap_is_not_taken_for_whole() {
    let copying = Copying::new("streams-gap");
    test_faults::several_streams_under(&copying.out());
    let name = "kept-stream-gap.bin";
    let source = copying.source(name, 4 * MIB);
    // The second stream waits in the middle of its range (1 MiB to 2 MiB)
    // until the first stream is at its end and the last stream is done,
    // writes one more buffer, and fails.
    let first = first_stream_at_its_end(name);
    let out = copying.out();
    test_faults::at_byte(
        name,
        3 * MIB / 2,
        At::then(move || {
            first();
            // Asked of the file by its path: what a folder's listing says
            // of a file that is open is not kept up to date on every file
            // system.
            let full = || {
                fs::read_dir(&out).unwrap().flatten().any(|entry| {
                    entry
                        .file_name()
                        .to_string_lossy()
                        .ends_with(".sumafile-partial")
                        && fs::metadata(entry.path()).is_ok_and(|meta| meta.len() == 4 * MIB)
                })
            };
            while !full() {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
        }),
    );
    test_faults::at_byte(name, 3 * MIB / 2 + BUFFER, At::fail_for_good());

    let (outcome, _) = copying.copy(&[&source], in_streams());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    assert_eq!(fs::metadata(copying.kept_pair().0).unwrap().len(), 4 * MIB);
    let (at, ranges) = noted_ranges(&copying);
    assert_eq!(ranges[1], [MIB, 3 * MIB / 2 + BUFFER, 2 * MIB]);
    assert!(at > 0 && at < 4 * MIB, "noted as whole: {ranges:?}");
    let left = missing(&ranges);
    assert!(left >= MIB / 2 - BUFFER, "{ranges:?}");

    let (outcome, updates) = copying.copy(&[&source], in_streams());

    outcome.unwrap();
    assert_eq!(written(&updates), left);
    assert_same(copying.there(name), &bytes_of(4 * MIB));
}

/// The ranges of a file in several streams follow one another and cover
/// it, each beginning on a multiple of the buffer.
#[test]
fn the_streams_of_a_file_share_it_out_in_ranges() {
    use super::execute::stripes_of;

    assert_eq!(
        stripes_of(4 * MIB, 4, BUFFER as usize),
        [
            [0, 0, MIB],
            [MIB, MIB, 2 * MIB],
            [2 * MIB, 2 * MIB, 3 * MIB],
            [3 * MIB, 3 * MIB, 4 * MIB]
        ]
    );
    // A length that does not divide: the last range takes what is left.
    let odd = stripes_of(4 * MIB + 5, 3, BUFFER as usize);
    assert_eq!(odd.len(), 3);
    assert_eq!(odd[0][0], 0);
    assert_eq!(odd[2][2], 4 * MIB + 5);
    for pair in odd.windows(2) {
        assert_eq!(pair[0][2], pair[1][0]);
        assert_eq!(pair[1][0] % BUFFER, 0);
    }
    assert!(super::checkpoint::ranges_go_on(&odd, 4 * MIB + 5, 0));
    // More streams than the file has buffers: the ranges past its end are empty.
    let many = stripes_of(BUFFER * 2, 16, BUFFER as usize);
    assert!(super::checkpoint::ranges_go_on(&many, BUFFER * 2, 0));
    assert_eq!(stripes_of(4 * MIB, 99, BUFFER as usize).len(), 16);
}

/// Ranges that a record notes are gone on with only when they are what this
/// version writes, one after the other over the whole file, and when the
/// partial file reaches as far as they say.
#[test]
fn ranges_that_do_not_fit_the_file_are_not_gone_on_with() {
    use super::checkpoint::ranges_go_on;

    assert!(ranges_go_on(&[[0, 40, 100], [100, 200, 200]], 200, 200));
    assert!(ranges_go_on(&[[0, 200, 200]], 200, 200));
    // A gap, an overlap, a range written past its end or before its start.
    assert!(!ranges_go_on(&[[0, 40, 100], [120, 200, 200]], 200, 200));
    assert!(!ranges_go_on(&[[0, 40, 100], [80, 200, 200]], 200, 200));
    assert!(!ranges_go_on(&[[0, 140, 100], [100, 200, 200]], 200, 200));
    assert!(!ranges_go_on(&[[10, 5, 100], [100, 200, 200]], 200, 200));
    // Not from the first byte, not to the last, for another length, none.
    assert!(!ranges_go_on(&[[10, 40, 100], [100, 200, 200]], 200, 200));
    assert!(!ranges_go_on(&[[0, 40, 100], [100, 150, 150]], 200, 200));
    assert!(!ranges_go_on(&[], 0, 0));
    assert!(!ranges_go_on(&[[0, 1, 1]; 17], 1, 1));

    // The partial file reaches as far as its furthest stream has written.
    // A stream that wrote nothing claims nothing: the file may end before
    // that stream's range begins.
    assert!(ranges_go_on(&[[0, 40, 100], [100, 100, 200]], 200, 40));
    // A stream that is said to have written past the file's end has not:
    // the file was cut, or is another.
    assert!(!ranges_go_on(&[[0, 40, 100], [100, 150, 200]], 200, 120));
    assert!(!ranges_go_on(&[[0, 40, 100], [100, 100, 200]], 200, 39));
}

/// A file is copied over one that is there, and cannot take its name: the
/// file that has the name is open in another program (a sync program that
/// uploads it, an indexer, a virus scanner), which lets nobody move or
/// delete it. The new file used to be deleted then, and copied again from
/// its first byte by every further try, which is how a transfer of large
/// files between two cloud drives lost every one of them. It is kept now,
/// whole, and when the other program has let go the next pass gives it its
/// name without reading the source.
///
/// `hold` is given the name and keeps the new file from getting it; what it
/// answers lets go.
fn a_file_that_cannot_take_its_name_is_kept_and_named_later(
    copying: &Copying,
    name: &str,
    hold: impl FnOnce(&Path) -> Box<dyn FnOnce()>,
) {
    let source = copying.source(name, 3 * MIB);
    fs::write(copying.there(name), b"original").unwrap();
    let let_go = hold(&copying.there(name));
    let policy = Policy {
        low_level_retries: 2,
        high_level_retries: 1,
        // The file that is replaced is moved aside and deleted, on every
        // drive the same.
        recycle_replaced: false,
        ..Copying::policy()
    };
    let replace = |policy: Policy| {
        copying.pass(
            "copy",
            Request::Selection {
                sources: vec![source.to_string_lossy().into_owned()],
                conflict_action: "replace".into(),
            },
            policy,
        )
    };

    let (outcome, _) = replace(policy.clone());

    assert_eq!(failed_sources(&outcome), [source.to_string_lossy()]);
    assert_same(copying.there(name), b"original");
    assert_eq!(copying.kept(name), Some(3 * MIB), "the whole file is kept");

    let_go();
    let reads = Counter::under(&copying.root.join("src"));
    let (outcome, updates) = replace(policy);

    outcome.unwrap();
    assert_eq!(written(&updates), 0, "the file only needed its name");
    assert_eq!(reads.counts().get(Op::Read), 0, "the source was read again");
    assert_same(copying.there(name), &bytes_of(3 * MIB));
    assert_eq!(copying.left(), Vec::<String>::new());
}

/// Wherever the tests run: the rename is refused once by the test.
#[test]
fn a_file_that_cannot_replace_is_kept_and_named_later() {
    let name = "kept-replaces.bin";
    a_file_that_cannot_take_its_name_is_kept_and_named_later(
        &Copying::new("replaces"),
        name,
        |_| {
            test_faults::refuse_naming(name, 1);
            Box::new(|| {})
        },
    );
}

/// On Windows the refusal is the real one: the file that has the name is
/// open with reading shared and nothing else (`FILE_SHARE_READ`), so it can
/// be neither moved aside nor replaced until the handle is closed.
///
/// The handle is on the file that has the name, not on the partial file:
/// the copy holds that one open with delete access, and Windows lets no
/// other program open it without sharing exactly that.
#[cfg(windows)]
fn a_held_file_is_kept_and_named_later(copying: &Copying) {
    use std::os::windows::fs::OpenOptionsExt;
    a_file_that_cannot_take_its_name_is_kept_and_named_later(copying, "kept-held.bin", |there| {
        let held = fs::OpenOptions::new()
            .read(true)
            .share_mode(1)
            .open(there)
            .expect("the file that has the name can be opened");
        Box::new(move || drop(held))
    });
}

#[cfg(windows)]
#[test]
fn a_file_held_by_another_program_is_kept_and_named_later() {
    a_held_file_is_kept_and_named_later(&Copying::new("held"));
}

/// The same on a real share, where the server refuses the rename. Run where
/// `SUMAFILE_SMB_SHARE` names a share (CI makes one of a folder of the
/// runner).
#[cfg(windows)]
#[test]
fn on_a_real_share_a_held_file_is_kept_and_named_later() {
    let Some(share) = sumafile_transfer::server_copy::seam::share() else {
        return;
    };
    let root = share.join(format!(
        "kept-held-{}",
        super::generate_transfer_operation_id()
    ));
    a_held_file_is_kept_and_named_later(&Copying::under(root));
}

#[test]
fn a_same_pass_retry_never_splices_two_sources_with_matching_size_and_time() {
    for (verified, name) in [
        (true, "retry-version-checked.bin"),
        (false, "retry-version.bin"),
    ] {
        let copying = Copying::new("retry-version");
        let source = copying.source(name, 4 * MIB);
        let before = fs::metadata(&source).unwrap().modified().unwrap();
        let replacement = copying.root.join("other");
        let new: Vec<u8> = bytes_of(4 * MIB).into_iter().map(|byte| !byte).collect();
        fs::write(&replacement, &new).unwrap();
        fs::File::options()
            .write(true)
            .open(&replacement)
            .unwrap()
            .set_modified(before)
            .unwrap();
        test_faults::at_offset(name, 5 * MIB / 2, 1, At::fail_for_now());
        test_faults::before_retrying_under(&copying.root, move |src| {
            fs::rename(src, src.with_extension("old")).unwrap();
            fs::rename(&replacement, src).unwrap();
        });
        let mut policy = if verified {
            Copying::verified()
        } else {
            Copying::policy()
        };
        policy.high_level_retries = 1;
        let (outcome, _) = copying.copy(&[&source], policy);
        assert_same(&source, &new);
        if outcome.is_ok() {
            // Weak file identity may instead force a prefix comparison and restart.
            assert_same(copying.there(name), &new);
        } else {
            assert_eq!(failed_sources(&outcome).len(), 1);
            assert!(!copying.there(name).exists());
        }
    }
}

#[cfg(windows)]
#[test]
fn in_place_edits_between_publication_and_retirement_never_cost_a_move_its_source() {
    for (verified, replace, truncate) in (0..8).map(|i| (i & 1 != 0, i & 2 != 0, i & 4 != 0)) {
        let copying = Copying::new("guard-the-move");
        super::crash::declare_other_volume(&copying.out());
        let name = "committed.bin";
        let source = copying.source(name, 4096);
        let destination = copying.there(name);
        if replace {
            fs::write(&destination, b"old").unwrap();
        }
        let target = destination.clone();
        let edit = Arc::new(Mutex::new(None));
        let attempt = edit.clone();
        test_faults::before_retiring_under(&copying.root, move |_| {
            use std::io::Write;
            let edited = fs::OpenOptions::new()
                .write(true)
                .open(&target)
                .and_then(|mut file| {
                    if truncate {
                        file.set_len(0)
                    } else {
                        file.write_all(&[255; 4096])
                    }
                });
            *attempt.lock().unwrap() = Some(edited.is_ok());
        });
        let mut policy = if verified {
            Copying::verified()
        } else {
            Copying::policy()
        };
        policy.high_level_retries = 1;
        let (outcome, _) = copying.pass(
            "move",
            Request::Selection {
                sources: vec![source.to_string_lossy().into_owned()],
                conflict_action: if replace { "replace" } else { "error" }.into(),
            },
            policy,
        );
        let edited = edit.lock().unwrap().expect("retirement hook ran");
        if edited {
            assert_eq!(failed_sources(&outcome).len(), 1);
            let failure = &outcome.as_ref().unwrap_err().outcome.failed[0];
            assert!(failure.error.contains("source retained"), "{failure:?}");
            assert_same(&source, &bytes_of(4096));
            assert_eq!(
                fs::read(&destination).unwrap(),
                if truncate { vec![] } else { vec![255; 4096] }
            );
        } else {
            outcome.unwrap();
            assert!(!source.exists());
            assert_same(&destination, &bytes_of(4096));
        }
    }
}
