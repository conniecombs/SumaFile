//! `recover_interrupted_transfers`: what a transfer that was cut short left
//! is cleaned up when the app next starts, and the app is told what was done.
//!
//! While a transfer runs it keeps a list of the folders it writes into
//! (`sumafile_transfer::open_list`). The app asks once, after its first
//! folder is shown; the service looks for lists of transfers that did not end
//! and recovers their folders (`sumafile_transfer::interrupted`). The work is
//! done once for the life of the service: a second window, or a reconnect,
//! is answered with nothing done.

use serde::Serialize;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::SystemTime;
use sumafile_transfer::interrupted::Report;

/// How many of the files that were kept, and of the transfers and folders
/// that could not be finished, are named in the answer. The count beside
/// them is of all of them, and `service.log` names every one.
const MOST_NAMED: usize = 20;

/// `recover_interrupted_transfers`'s answer, in the app's words.
#[derive(Debug, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct InterruptedTransfersReply {
    /// Guarded operations that must be reviewed before any further work.
    review_required: usize,
    /// Jobs to check in the durable desktop queue instead of resuming a partial list.
    queue_review: usize,
    /// Moved files whose rename was lost, now under their final names.
    finished_moves: usize,
    /// Partial files, and files a finished Replace had moved aside, deleted.
    removed: usize,
    /// Files an interrupted Replace had moved aside, put back.
    restored: usize,
    /// The first of the files left where they are because they may be the
    /// only copy.
    kept: Vec<String>,
    /// How many files were kept: `kept` names at most twenty of them.
    kept_count: usize,
    /// The destinations of the first of the interrupted transfers with
    /// folders that cannot be reached now. Each is named at one start only.
    unreachable: Vec<String>,
    /// How many transfers' folders cannot be reached: `unreachable` names at
    /// most twenty.
    unreachable_count: usize,
    /// The first of the folders that are there and could not be cleaned up;
    /// `service.log` says why. Named at one start only.
    failed: Vec<String>,
    /// How many folders could not be cleaned up.
    failed_count: usize,
    /// The first of the names a stopped Replace had freed by sending their
    /// file to the Recycle Bin: nothing is under the name, and the file
    /// that had it is in the bin.
    recycled: Vec<String>,
    /// How many such names there are.
    recycled_count: usize,
    /// The first of the transfers that can be continued: those that were
    /// cut short and were cleaned up now, each told at one start only, and
    /// those with large files that were kept to be continued, told at every
    /// start for as long as one of the files is there.
    resumable: Vec<ResumableTransfer>,
}

/// A transfer the app can continue: what it sends to start one, with the
/// items that are left.
#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ResumableTransfer {
    /// "copy" or "move".
    operation: &'static str,
    /// The folder the transfer went into.
    destination: String,
    /// Each selected item whose source is still there. Empty for a
    /// transfer that is continued for its kept files only.
    items: Vec<ResumableItem>,
    /// The large files of the transfer that were kept to be continued
    /// (`sumafile_transfer::resume`), each with the path it is written for
    /// and how much of it is on the drive.
    kept_files: Vec<crate::progress::TransferKept>,
    /// How many bytes of the kept files are on the drive.
    kept_bytes: u64,
    /// The transfer was not cut short, or was offered as cut short at an
    /// earlier start: it is continued for its kept files alone.
    ended: bool,
}

/// `discard_kept_files`'s answer: how many kept files were deleted, and how
/// many bytes they had on the drive.
#[derive(Debug, Default, PartialEq, Eq, Serialize)]
pub struct KeptFilesDiscarded {
    files: usize,
    bytes: u64,
    stale: usize,
    busy: usize,
    failed: usize,
}

/// Never discard a newer lease at the same path. Counts and byte totals
/// come from the locked record, not from what the client last saw.
pub fn discard_kept(checkpoints: &[crate::progress::TransferKept]) -> KeptFilesDiscarded {
    use sumafile_transfer::journal::Discard;
    let mut discarded = KeptFilesDiscarded::default();
    let root = sumafile_transfer::open_list::directory();
    let mut scopes = std::collections::HashMap::new();
    for checkpoint in checkpoints {
        // An old Cancel/Forget may arrive after a new transfer has lost
        // contact with this share. Its cleanup ticket cannot clear a hold.
        let path = Path::new(&checkpoint.destination);
        let _gate = if let (Some(root), Some(folder)) = (&root, path.parent()) {
            let keys = scopes
                .entry(folder)
                .or_insert_with(|| crate::progress::review_scope(&folder.to_string_lossy()));
            match sumafile_transfer::review::Gate::enter(root, keys) {
                Ok(gate) => Some(gate),
                Err(error) => {
                    log::warn!("Checkpoint cleanup held: {error}");
                    discarded.busy += 1;
                    continue;
                }
            }
        } else {
            None
        };
        match sumafile_transfer::journal::discard_checkpoint(
            Path::new(&checkpoint.destination),
            &checkpoint.record_id,
            checkpoint.generation,
        ) {
            Ok(Discard::Removed(bytes)) => {
                discarded.files += 1;
                discarded.bytes = discarded.bytes.saturating_add(bytes);
            }
            Ok(Discard::Stale) => discarded.stale += 1,
            Ok(Discard::Busy) => discarded.busy += 1,
            Err(error) => {
                log::warn!("Checkpoint removal failed: {error}");
                discarded.failed += 1;
            }
        }
    }
    log::info!("Kept file cleanup: {discarded:?}");
    discarded
}

/// One item of a [`ResumableTransfer`]: its source, and the path it goes to.
#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ResumableItem {
    source: String,
    destination: String,
}

fn named(paths: &[std::path::PathBuf]) -> Vec<String> {
    paths
        .iter()
        .take(MOST_NAMED)
        .map(|path| path.to_string_lossy().into_owned())
        .collect()
}

// Keep whole jobs in a single response. The desktop queue retains every
// request, including huge jobs too large to duplicate in a startup message.
fn reserve_paths(
    transfer: &sumafile_transfer::interrupted::Resumable,
    available: &mut usize,
) -> bool {
    fn path_size(path: &Path) -> usize {
        path.to_string_lossy().bytes().fold(32usize, |n, b| {
            n.saturating_add(match b {
                0..=31 => 6,
                b'"' | b'\\' => 2,
                _ => 1,
            })
        })
    }
    let mut bytes = path_size(&transfer.destination) + 512;
    for (source, destination) in &transfer.items {
        bytes = bytes.saturating_add(path_size(source) + path_size(destination));
        if bytes > *available {
            return false;
        }
    }
    for checkpoint in &transfer.kept {
        bytes = bytes.saturating_add(
            path_size(Path::new(&checkpoint.source)) + path_size(&checkpoint.destination) + 512,
        );
        if bytes > *available {
            return false;
        }
    }
    if bytes > *available {
        return false;
    }
    *available -= bytes;
    true
}

impl From<&Report> for InterruptedTransfersReply {
    fn from(report: &Report) -> Self {
        let mut available = 56 * 1024 * 1024;
        let included: Vec<_> = report
            .resumable
            .iter()
            .filter(|transfer| reserve_paths(transfer, &mut available))
            .take(MOST_NAMED)
            .collect();
        Self {
            queue_review: report.queue_review + report.resumable.len() - included.len(),
            finished_moves: report.finished_moves.len(),
            review_required: report.review_required,
            removed: report.removed.len(),
            restored: report.restored.len(),
            kept: named(&report.kept),
            kept_count: report.kept.len(),
            unreachable: named(&report.unreachable),
            unreachable_count: report.unreachable.len(),
            failed: named(&report.failed),
            failed_count: report.failed.len(),
            recycled: named(&report.recycled),
            recycled_count: report.recycled.len(),
            resumable: included
                .into_iter()
                .map(|transfer| ResumableTransfer {
                    operation: transfer.kind.name(),
                    destination: transfer.destination.to_string_lossy().into_owned(),
                    items: transfer
                        .items
                        .iter()
                        .map(|(source, destination)| ResumableItem {
                            source: source.to_string_lossy().into_owned(),
                            destination: destination.to_string_lossy().into_owned(),
                        })
                        .collect(),
                    kept_files: transfer
                        .kept
                        .iter()
                        .map(|kept| crate::progress::TransferKept {
                            source: kept.source.clone(),
                            destination: kept.destination.to_string_lossy().into_owned(),
                            bytes: kept.bytes,
                            record_id: kept.record_id(),
                            generation: kept.generation,
                        })
                        .collect(),
                    kept_bytes: transfer.kept.iter().map(|kept| kept.bytes).sum(),
                    ended: transfer.ended,
                })
                .collect(),
        }
    }
}

/// The recovery a service does once, however often it is asked.
pub struct StartRecovery {
    asked: AtomicBool,
}

impl StartRecovery {
    pub const fn new() -> Self {
        Self {
            asked: AtomicBool::new(false),
        }
    }

    /// Recovers what the transfers listed in `directory` left, the first
    /// time it is called. With no folder for lists, and every later time,
    /// nothing is looked into and the answer is that nothing was done.
    pub fn run(&self, directory: Option<&Path>) -> InterruptedTransfersReply {
        self.run_as_of(directory, SystemTime::now())
    }

    fn run_as_of(&self, directory: Option<&Path>, now: SystemTime) -> InterruptedTransfersReply {
        let Some(directory) = directory else {
            return InterruptedTransfersReply::default();
        };
        if self.asked.swap(true, Ordering::SeqCst) {
            return InterruptedTransfersReply::default();
        }
        let report = recover(directory, now);
        write_to_log(&report);
        InterruptedTransfersReply::from(&report)
    }
}

impl Default for StartRecovery {
    fn default() -> Self {
        Self::new()
    }
}

fn recover(directory: &Path, now: SystemTime) -> Report {
    sumafile_transfer::interrupted::recover_with_review(
        directory,
        now,
        &crate::progress::review_scope,
    )
}

/// The recovery of the running service.
pub fn at_start() -> InterruptedTransfersReply {
    static RECOVERY: StartRecovery = StartRecovery::new();
    RECOVERY.run(sumafile_transfer::open_list::directory().as_deref())
}

/// What the message bar says goes to `service.log` too, with every kept
/// file named: the message names three.
fn write_to_log(report: &Report) {
    if report.is_empty() {
        return;
    }
    log::info!(
        "interrupted transfers: {} moved file(s) finished, {} leftover(s) removed, \
         {} original(s) put back, {} file(s) kept, {} transfer(s) not reachable, \
         {} folder(s) failed, {} replaced file(s) in the Recycle Bin, \
         {} transfer(s) that can be continued",
        report.finished_moves.len(),
        report.removed.len(),
        report.restored.len(),
        report.kept.len(),
        report.unreachable.len(),
        report.failed.len(),
        report.recycled.len(),
        report.resumable.len(),
    );
    for transfer in &report.resumable {
        log::info!(
            "interrupted transfers: the {} into {} can be continued ({} item(s) left, {} large file(s) kept)",
            transfer.kind.name(),
            transfer.destination.display(),
            transfer.items.len(),
            transfer.kept.len()
        );
        for kept in &transfer.kept {
            log::info!(
                "interrupted transfers: kept to be continued: {} ({} bytes of {})",
                kept.staged.display(),
                kept.bytes,
                kept.source
            );
        }
    }
    for path in &report.recycled {
        log::warn!(
            "interrupted transfers: nothing is at {} now; the file a Replace was replacing there is in the Recycle Bin",
            path.display()
        );
    }
    for path in &report.kept {
        log::warn!(
            "interrupted transfers: kept {}: it may be the only copy",
            path.display()
        );
    }
    for path in &report.unreachable {
        log::warn!(
            "interrupted transfers: the folders of the transfer into {} cannot be reached now",
            path.display()
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::path::PathBuf;
    use sumafile_transfer::open_list::{OpenList, Origin, TaskKind};

    fn root(name: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!(
            "sumafile_start_recovery_{name}_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    /// The list and the partial file a copy that was cut short leaves.
    fn interrupted_copy(root: &Path) -> (PathBuf, PathBuf) {
        let lists = root.join("lists");
        let folder = root.join("dest");
        fs::create_dir_all(&folder).unwrap();
        let partial =
            sumafile_transfer::staging::staging_path_for(&folder.join("a.txt"), "cut-short")
                .unwrap();
        fs::write(&partial, b"half").unwrap();
        let list = OpenList::begin(
            &lists,
            "cut-short",
            TaskKind::Copy,
            &folder,
            &Origin::default(),
        )
        .unwrap();
        list.left_behind();
        list.end();
        (lists, partial)
    }

    #[test]
    fn recovery_answers_what_it_did() {
        let root = root("answers");
        let (lists, partial) = interrupted_copy(&root);

        let reply = StartRecovery::new().run_as_of(Some(&lists), later());

        assert!(!partial.exists());
        assert_eq!(
            reply,
            InterruptedTransfersReply {
                removed: 1,
                ..InterruptedTransfersReply::default()
            }
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// A second window and a reconnect ask again. The folders were looked
    /// into once; the answer is that nothing was done.
    #[test]
    fn it_runs_once_and_then_answers_nothing() {
        let root = root("once");
        let (lists, _) = interrupted_copy(&root);
        let recovery = StartRecovery::new();
        assert_eq!(recovery.run_as_of(Some(&lists), later()).removed, 1);
        let (_, second) = interrupted_copy(&root);

        let again = recovery.run_as_of(Some(&lists), later());

        assert_eq!(again, InterruptedTransfersReply::default());
        assert!(second.exists(), "nothing was looked into the second time");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn with_no_folder_for_lists_there_is_nothing_to_do() {
        assert_eq!(
            StartRecovery::new().run_as_of(None, later()),
            InterruptedTransfersReply::default()
        );
    }

    /// Every file that was kept is counted; twenty are named. The app shows
    /// three, and the log has them all.
    #[test]
    fn more_than_twenty_kept_files_are_counted_and_twenty_are_named() {
        let report = sumafile_transfer::interrupted::Report {
            review_required: 0,
            queue_review: 0,
            finished_moves: vec![PathBuf::from("/a"), PathBuf::from("/b")],
            removed: vec![PathBuf::from("/c")],
            restored: vec![
                PathBuf::from("/d"),
                PathBuf::from("/e"),
                PathBuf::from("/f"),
            ],
            kept: (0..25)
                .map(|index| PathBuf::from(format!("/kept/{index}")))
                .collect(),
            unreachable: (0..22)
                .map(|index| PathBuf::from(format!("/away/{index}")))
                .collect(),
            failed: vec![PathBuf::from("/failed")],
            recycled: vec![PathBuf::from("/out/report.txt")],
            resumable: Vec::new(),
        };

        let reply = InterruptedTransfersReply::from(&report);

        assert_eq!(reply.finished_moves, 2);
        assert_eq!(reply.removed, 1);
        assert_eq!(reply.restored, 3);
        assert_eq!(reply.kept_count, 25);
        assert_eq!(reply.kept.len(), 20);
        assert_eq!(reply.kept[0], "/kept/0");
        assert_eq!(reply.unreachable_count, 22);
        assert_eq!(reply.unreachable.len(), 20);
        assert_eq!(reply.unreachable[0], "/away/0");
        assert_eq!(reply.failed, vec!["/failed".to_string()]);
        assert_eq!(reply.failed_count, 1);
        assert_eq!(reply.recycled, vec!["/out/report.txt".to_string()]);
        assert_eq!(reply.recycled_count, 1);
    }

    #[test]
    fn the_answer_is_spelled_as_the_app_reads_it() {
        let reply = InterruptedTransfersReply {
            finished_moves: 1,
            kept: vec!["/kept".into()],
            kept_count: 1,
            ..InterruptedTransfersReply::default()
        };

        assert_eq!(
            serde_json::to_value(&reply).unwrap(),
            serde_json::json!({
                "reviewRequired": 0, "queueReview": 0, "finishedMoves": 1, "removed": 0, "restored": 0,
                "kept": ["/kept"], "keptCount": 1,
                "unreachable": [], "unreachableCount": 0, "failed": [], "failedCount": 0,
                "recycled": [], "recycledCount": 0,
                "resumable": [],
            })
        );
    }

    /// A transfer that was cut short and can be continued is handed to the
    /// app as what it would send to start it: copy or move, the folder, and
    /// each item with where it goes. Twenty at most: a start that finds more
    /// interrupted transfers than that names the first, and the log counts.
    #[test]
    fn a_transfer_that_can_be_continued_is_told_as_the_app_starts_one() {
        use sumafile_transfer::interrupted::Resumable;
        use sumafile_transfer::open_list::TaskKind;
        let transfer = |index: usize, kind| Resumable {
            kind,
            destination: PathBuf::from(format!("/out/{index}")),
            items: vec![(
                PathBuf::from("/src/album"),
                PathBuf::from(format!("/out/{index}/album")),
            )],
            kept: Vec::new(),
            ended: false,
        };
        let mut report = sumafile_transfer::interrupted::Report::default();
        report.resumable.push(transfer(0, TaskKind::Move));
        report
            .resumable
            .extend((1..25).map(|index| transfer(index, TaskKind::Copy)));
        assert!(!report.is_empty());

        let reply = InterruptedTransfersReply::from(&report);

        assert_eq!(reply.resumable.len(), 20);
        assert_eq!(reply.queue_review, 5);
        let json = serde_json::to_value(&reply).unwrap();
        assert_eq!(
            json["resumable"][0],
            serde_json::json!({
                "operation": "move",
                "destination": "/out/0",
                "items": [{ "source": "/src/album", "destination": "/out/0/album" }],
                "keptFiles": [], "keptBytes": 0, "ended": false,
            })
        );
        assert_eq!(json["resumable"][1]["operation"], "copy");
    }

    /// A transfer with large files that were kept to be continued names
    /// them, each with where it comes from and goes to, and says how much of
    /// them is on the drive. One that had ended is continued for those
    /// files alone, which is what `ended` tells the app.
    #[test]
    fn the_reply_names_kept_files_and_bytes() {
        use sumafile_transfer::interrupted::Resumable;
        use sumafile_transfer::journal::KeptFile;
        let kept = |name: &str, bytes| KeptFile {
            source: format!("/src/{name}"),
            destination: PathBuf::from(format!("/out/{name}")),
            staged: PathBuf::from(format!("/out/.{name}.0123456789abcdef.sumafile-partial")),
            bytes,
            generation: 42,
            pass: "op_1700000000_1".into(),
        };
        let mut report = sumafile_transfer::interrupted::Report::default();
        report.resumable.push(Resumable {
            kind: TaskKind::Copy,
            destination: PathBuf::from("/out"),
            items: Vec::new(),
            kept: vec![kept("a.mkv", 100), kept("b.mkv", 250)],
            ended: true,
        });

        let json = serde_json::to_value(InterruptedTransfersReply::from(&report)).unwrap();

        assert_eq!(
            json["resumable"][0],
            serde_json::json!({
                "operation": "copy",
                "destination": "/out",
                "items": [],
                "keptFiles": [
                    { "source": "/src/a.mkv", "destination": "/out/a.mkv", "bytes": 100, "recordId": kept("a.mkv", 100).record_id(), "generation": 42 },
                    { "source": "/src/b.mkv", "destination": "/out/b.mkv", "bytes": 250, "recordId": kept("b.mkv", 250).record_id(), "generation": 42 },
                ],
                "keptBytes": 350,
                "ended": true,
            })
        );
    }

    /// A minute after the stop: an empty record is left alone for its first
    /// ten seconds.
    fn later() -> std::time::SystemTime {
        std::time::SystemTime::now() + std::time::Duration::from_secs(60)
    }
}
