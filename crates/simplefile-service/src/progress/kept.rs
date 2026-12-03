//! A large file that stops is kept, and continued by whoever copies it next
//! (`sumafile_transfer::resume`). The tests make "large" a megabyte.

use super::execute::test_faults::{self, At};
use super::tuning::{Mode, Policy};
use super::{transfer_with_policy_blocking, Request, TransferBatchError, TransferResult};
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

    pub(super) fn pass(
        &self,
        operation: &'static str,
        request: Request,
        policy: Policy,
    ) -> (Outcome, Vec<ProgressUpdate>) {
        let seen = Mutex::new(Vec::new());
        let outcome = transfer_with_policy_blocking(
            operation,
            request,
            self.out().to_string_lossy().into_owned(),
            super::generate_transfer_operation_id(),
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
    assert_eq!(
        fs::read(copying.there("whole.bin")).unwrap(),
        bytes_of(4 * MIB)
    );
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
    assert_eq!(
        fs::read(partial).unwrap(),
        &bytes_of(4 * MIB)[..(5 * MIB / 2) as usize]
    );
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
