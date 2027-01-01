//! A cloud mount may be an ordinary-looking folder on an SMB share. A
//! successful write into that folder proves nothing about upstream upload.
use super::{parallel::ConflictAction, reporting::CopyContext, tuning::Policy};
use crate::transfer_journal::StagingLease;
use crate::transfer_reliability::{self as reliability, Failure, FailureKind, Retry};
use crate::transfer_staging::{
    conflict_for_existing_destination, ContentHasher, DestinationGuard, SourceVersion, VERIFY_CHUNK,
};
use simplefile_core::checksum::SnapshotHash;
use simplefile_core::path_conflict::{is_already_exists_error, rename_exclusive};
use std::fs::{self, File};
use std::io::{self, Read};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;
use sumafile_transfer::task::IoPhase;

pub(super) fn matches(policy: &Policy, src: &Path, dst: &Path) -> bool {
    policy.is_mounted_cloud(src) || policy.is_mounted_cloud(dst)
}

fn regular(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return false;
        }
    }
    meta.is_file()
}

// Keep both names protected from ordinary Windows writers and deletion
// throughout the comparison. Never follow a link in place of a regular file.
fn open_regular(path: &Path) -> io::Result<File> {
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        };
        options
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    if !regular(&fs::symlink_metadata(path)?) {
        return Err(io::Error::other("Expected a regular file without a link"));
    }
    let file = options.open(path)?;
    if !regular(&file.metadata()?) {
        return Err(io::Error::other("File type changed while opening"));
    }
    Ok(file)
}

fn unchanged(file: &File, before: &fs::Metadata) -> io::Result<bool> {
    let after = file.metadata()?;
    Ok(regular(&after) && before.len() == after.len() && before.modified()? == after.modified()?)
}

fn digest(
    file: &mut File,
    len: u64,
    expected: Option<[u8; 32]>,
    cancel: &AtomicBool,
) -> Result<String, Failure> {
    let mut sha = SnapshotHash::default();
    // Only a lost rename needs the additional fingerprint from the original
    // write. Two files that both changed cannot corroborate one another.
    let mut written = expected.map(|_| ContentHasher::new());
    let mut buffer =
        super::resources::PooledBuffer::acquire(len.clamp(1, VERIFY_CHUNK as u64) as usize);
    let mut total = 0u64;
    loop {
        sumafile_transfer::task::pause_point();
        if cancel.load(Ordering::Relaxed) || sumafile_transfer::task::cancelled() {
            return Err(Failure::cancelled());
        }
        let n = file
            .read(buffer.as_mut_slice())
            .map_err(|e| Failure::from(format!("Read for SHA-256 comparison: {e}")))?;
        if n == 0 {
            break;
        }
        total += n as u64;
        if total > len {
            break;
        }
        sha.update(&buffer[..n]);
        if let Some(hash) = &mut written {
            hash.update(&buffer[..n]);
        }
    }
    if total != len || written.map(ContentHasher::finish) != expected {
        return Err(Failure::from("File changed during copy verification"));
    }
    Ok(sha.finish())
}

fn compare_open(
    source: &mut File,
    target: &mut File,
    expected: Option<[u8; 32]>,
    cancel: &AtomicBool,
) -> Result<bool, Failure> {
    let inspect = |e| Failure::from(format!("Inspect file for SHA-256 comparison: {e}"));
    let a = source.metadata().map_err(inspect)?;
    let b = target.metadata().map_err(inspect)?;
    if a.len() != b.len() {
        return Ok(false);
    }
    let left = digest(source, a.len(), expected, cancel)?;
    let right = digest(target, b.len(), None, cancel)?;
    if !unchanged(source, &a).map_err(inspect)? || !unchanged(target, &b).map_err(inspect)? {
        return Err(Failure::from("File changed during content comparison"));
    }
    Ok(left == right)
}

pub(super) enum Decision {
    Create,
    Skip,
    Replace(DestinationGuard),
}

/// Make a conditional replacement decision while the target is held against
/// writes and renames. Pin that revision before releasing the comparison
/// handle, so a different file cannot be replaced after a slow upload.
pub(super) fn decide(
    src: &Path,
    dst: &Path,
    rule: ConflictAction,
    ctx: &CopyContext<'_>,
) -> Result<Decision, Failure> {
    let mut destination = match open_regular(dst) {
        Ok(file) => file,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(Decision::Create),
        Err(e) => return Err(Failure::io("Compare destination", dst, e)),
    };
    let skip = if rule == ConflictAction::ReplaceOlder {
        rule.for_file(src, dst, ctx.policy.check_mode)? == ConflictAction::Skip
    } else {
        let mut source = open_regular(src).map_err(|e| Failure::io("Compare source", src, e))?;
        let same = compare_open(&mut source, &mut destination, None, ctx.progress.cancel)?;
        #[cfg(windows)]
        let same = same
            && simplefile_core::file_ops::copied_metadata_matches(&source, src, &destination, dst)
                .map_err(|e| {
                    Failure::from(format!("Compare Windows metadata [{}]: {e}", dst.display()))
                })?;
        same
    };
    if skip {
        Ok(Decision::Skip)
    } else if rule == ConflictAction::Error {
        Err(Failure::conflict(conflict_for_existing_destination(dst)))
    } else {
        Ok(Decision::Replace(
            DestinationGuard::replacing(dst).map_err(Failure::conflict)?,
        ))
    }
}

fn missing(path: &Path) -> bool {
    fs::symlink_metadata(path).is_err_and(|e| e.kind() == io::ErrorKind::NotFound)
}

/// Only examine names from this very attempt. No older review record is
/// consumed. A missing staging name, stable regular files, the original
/// source version, both SHA-256 digests and any available fingerprint
/// must agree. Retry visibility delays only, never the mutation itself.
fn settled(
    src: &Path,
    staged: &Path,
    dst: &Path,
    version: &SourceVersion,
    cancel: &AtomicBool,
) -> bool {
    for millis in [80, 200, 500, 1000] {
        if reliability::wait(Duration::from_millis(millis), cancel).is_err() {
            return false;
        }
        if !missing(staged) {
            continue;
        }
        let Ok(mut target) = open_regular(dst) else {
            continue;
        };
        let Ok(mut source) = open_regular(src) else {
            continue;
        };
        let Ok(meta) = source.metadata() else {
            continue;
        };
        if crate::transfer_staging::source_version_from_metadata(&meta, version.content_hash)
            != *version
        {
            return false;
        }
        #[cfg(windows)]
        if !simplefile_core::file_ops::copied_metadata_matches(&source, src, &target, dst)
            .unwrap_or(false)
        {
            return false;
        }
        return compare_open(&mut source, &mut target, version.content_hash, cancel)
            .is_ok_and(|equal| equal)
            && missing(staged)
            && !cancel.load(Ordering::Relaxed);
    }
    false
}

/// A rename refusal and the subsequent read-back can each take seconds.
/// Include the media check in the same measurement on both copy routes.
pub(super) fn confirm_new_copy(
    src: &Path,
    staged: &Path,
    dst: &Path,
    version: &SourceVersion,
    ctx: &CopyContext<'_>,
) -> bool {
    let task = ctx.progress.task;
    let _timer = task.time_io(IoPhase::Reconcile);
    settled(src, staged, dst, version, ctx.progress.cancel)
        && super::drives::check_media(task, src, dst).is_ok()
}

/// Copy to a fresh name only. The caller closed the verified writer first
/// because some mounts defer rename until the last writer closes. A true
/// result proves the contents but not ownership, so do not issue an undo
/// receipt that could remove a file belonging to somebody else.
pub(super) fn publish_new_copy(
    src: &Path,
    staged: &Path,
    dst: &Path,
    version: &SourceVersion,
    lease: &mut StagingLease,
    ctx: &CopyContext<'_>,
) -> Result<bool, Failure> {
    if version.content_hash.is_none() {
        return Err(lease.uncertain_destination("Missing verified cloud copy fingerprint"));
    }
    let mut retry = Retry::from_policy(&ctx.policy).patient_with_busy();
    loop {
        ctx.progress.check_cancelled()?;
        if let Err(reason) = lease.check_staged() {
            return Err(lease.uncertain_destination(format!("Before mounted rename: {reason}")));
        }
        let result = ctx
            .progress
            .task
            .measure_io(IoPhase::CloudRename, || rename_exclusive(staged, dst));
        #[cfg(test)]
        let result = result.and_then(|()| {
            if super::execute::test_faults::reply_lost(dst) {
                Err(io::Error::from_raw_os_error(87))
            } else {
                Ok(())
            }
        });
        let Err(error) = result else { return Ok(false) };
        // A nested rclone mount can return ERROR_INVALID_PARAMETER even
        // after a successful rename, while SMB still lists the old name.
        if (cfg!(windows) && error.raw_os_error() == Some(87))
            || reliability::transient_io(&error)
            || lease.check_staged().is_err()
        {
            if confirm_new_copy(src, staged, dst, version, ctx) {
                return Ok(true);
            }
            return Err(lease.uncertain_destination(format!(
                "Rename reported {error}. Could not confirm the mounted copy by SHA-256"
            )));
        }
        if is_already_exists_error(&error) {
            return Err(Failure::conflict(
                crate::transfer_staging::conflict_for_existing_destination(dst),
            ));
        }
        let failure = Failure::io("Finalize mounted destination", dst, error);
        if failure.kind != FailureKind::Busy {
            return Err(failure);
        }
        let reason = failure.to_string();
        let delay = retry.failed_with(failure)?;
        if let Some(limiter) = ctx.progress.rate_limit {
            limiter.retrying(delay, &reason);
        }
        reliability::wait(delay, ctx.progress.cancel).map_err(|_| Failure::cancelled())?;
    }
}

#[cfg(all(test, windows))]
mod local_tests;

#[cfg(all(test, windows))]
mod tests {
    use super::*;
    use crate::progress::{bench, execute::test_faults, kept::Copying};
    use sumafile_transfer::interrupted::recover_interrupted;

    fn mounted(job: &Copying) -> Policy {
        test_faults::lists_under(&job.out(), &job.root.join("lists"));
        Policy {
            mounted_cloud_folders: job.out().to_string_lossy().into_owned(),
            inplace: true,
            check_mode: super::super::tuning::CheckMode::SizeOnly,
            verify_contents: Some(false),
            ..Copying::policy()
        }
    }

    // A mount below the share is indistinguishable from another folder by
    // drive letter. Exercise both directions on one disposable volume. The
    // rename faults simulate a provider reply, not a real upstream upload.
    fn nested_photos(exercise: impl Fn(&Path, &Path, &Path, Policy)) {
        for configured in [false, true] {
            for upload in [false, true] {
                let job = Copying::new("nested_photos");
                let mount = job.root.join("sync").join("Sync");
                let plain = job.root.join("Pics");
                let cloud = mount.join("Pics");
                fs::create_dir_all(&cloud).unwrap();
                fs::create_dir(&plain).unwrap();
                let (from, to) = if upload {
                    (plain, cloud)
                } else {
                    (cloud, plain)
                };
                let mut policy = Copying::policy();
                if configured {
                    policy.mounted_cloud_folders = mount.to_string_lossy().into_owned();
                    // The effective mount policy must still stage and verify.
                    policy.inplace = true;
                    policy.verify_contents = Some(false);
                }
                let lists = job.root.join("lists");
                test_faults::lists_under(&to, &lists);
                exercise(&from, &to, &lists, policy);
            }
        }
    }

    #[test]
    fn nested_mount_copies_reconcile_lost_replies_but_keep_normal_conflicts_outside_the_rule() {
        nested_photos(|from, to, lists, policy| {
            let source = from.join("photo.jpg");
            let target = to.join("photo.jpg");
            fs::write(&source, b"original").unwrap();
            test_faults::lose_first_rename_reply(&target);
            let copy =
                || bench::transfer("copy", vec![source.clone()], to, "error", policy.clone());

            let receipts = copy().unwrap();
            assert_eq!(receipts.len(), 1);
            let receipt = &receipts[0];
            assert_eq!(Path::new(&receipt.destination), target);
            assert!(receipt.revision.is_none());
            let changes = receipt.changes.as_ref().unwrap();
            assert!(changes.files.is_empty() && changes.created_dirs.is_empty());
            assert_eq!(fs::read(&target).unwrap(), b"original");
            assert_eq!(fs::read_dir(to).unwrap().count(), 1);
            assert!(recover_interrupted(lists).is_empty());

            // Only an explicit mount rule changes a fresh selection with
            // the ordinary conflict policy into a content comparison.
            let stamp = std::time::UNIX_EPOCH + Duration::from_secs(1_600_000_000);
            File::options()
                .write(true)
                .open(&target)
                .unwrap()
                .set_modified(stamp)
                .unwrap();
            if policy.mounted_cloud_folders.is_empty() {
                assert!(copy().unwrap_err().outcome.failed[0].is_conflict());
            } else {
                assert!(copy().unwrap().is_empty());
            }
            assert_eq!(fs::metadata(&target).unwrap().modified().unwrap(), stamp);
            fs::write(&target, b"competes").unwrap();
            assert!(copy().unwrap_err().outcome.failed[0].is_conflict());
            assert_eq!(fs::read(&target).unwrap(), b"competes");
            assert_eq!(fs::read(&source).unwrap(), b"original");
        });
    }

    #[test]
    fn a_changed_source_on_lost_reply_neither_blocks_siblings_nor_repeats_review_at_start() {
        nested_photos(|from, to, lists, policy| {
            let sources = vec![from.join("one.jpg"), from.join("two.jpg")];
            for path in &sources {
                fs::write(path, b"before").unwrap();
            }
            // Change whichever file reaches publication first, after staging
            // has finished. The subsequent rename succeeds but loses its reply.
            let folder = from.to_owned();
            test_faults::before_naming_under(to, move |target| {
                fs::write(folder.join(target.file_name().unwrap()), b"edited").unwrap();
            });
            test_faults::lose_first_rename_reply(to);
            let error = bench::transfer("copy", sources, to, "error", policy.clone()).unwrap_err();
            let batch = error.outcome;
            assert_eq!(batch.failed.len(), 1, "{batch:?}");
            assert_eq!(batch.committed.len(), 1);
            assert!(batch.pending.is_empty());
            let failed = &batch.failed[0];
            let sibling = &batch.committed[0];
            assert_eq!(failed.kind, "uncertain");
            assert_ne!(failed.destination, sibling.destination);
            assert_eq!(fs::read(&sibling.source).unwrap(), b"before");
            assert_eq!(fs::read(&sibling.destination).unwrap(), b"before");

            // This pass ended and already reported the file. Consume its
            // actual startup list without discarding the supporting record.
            let local = policy.is_mounted_cloud(to);
            let cloud = lists.join(format!("{}.cloud", batch.operation_id));
            assert_eq!(fs::read_dir(lists).unwrap().count(), 1 + usize::from(local));
            if local {
                assert_eq!(fs::read_dir(to).unwrap().count(), 2);
            }
            let suffix = if local {
                ".jsonl"
            } else {
                ".sumafile-partial.state"
            };
            let record = fs::read_dir(if local { &cloud } else { to })
                .unwrap()
                .map(|entry| entry.unwrap().path())
                .find(|path| path.to_string_lossy().ends_with(suffix))
                .unwrap();
            let evidence = fs::read(&record).unwrap();
            for _ in 0..2 {
                let report = recover_interrupted(lists);
                assert!(report.is_empty(), "{report:?}");
                assert_eq!(fs::read_dir(lists).unwrap().count(), usize::from(local));
                assert_eq!(fs::read(&record).unwrap(), evidence);
                assert_eq!(fs::read(&failed.source).unwrap(), b"edited");
                assert_eq!(fs::read(&failed.destination).unwrap(), b"before");
            }
            let next = from.join("next.jpg");
            fs::write(&next, b"new").unwrap();
            bench::transfer("copy", vec![next], to, "error", policy).unwrap();
            assert_eq!(fs::read(to.join("next.jpg")).unwrap(), b"new");
            assert_eq!(fs::read(&record).unwrap(), evidence);
        });
    }

    #[test]
    fn a_lost_reply_for_a_new_cloud_copy_needs_proof_and_cannot_authorize_undo() {
        let job = Copying::new("cloud_reply");
        let source = job.source("incoming.bin", 132_055);
        let next = job.source("next.bin", 10);
        test_faults::lose_first_rename_reply(&job.out());
        let result = job.copy(&[&source, &next], mounted(&job)).0.unwrap();
        assert_eq!(result.len(), 2);
        let reconciled = result.iter().find(|r| r.revision.is_none()).unwrap();
        assert!(reconciled.changes.is_some());
        assert_eq!(
            fs::read(&source).unwrap(),
            fs::read(job.there("incoming.bin")).unwrap()
        );
        assert_eq!(
            fs::read(&next).unwrap(),
            fs::read(job.there("next.bin")).unwrap()
        );
        assert_eq!(fs::read_dir(job.out()).unwrap().count(), 2);
    }

    #[test]
    fn ordinary_copies_reconcile_a_lost_reply_without_a_mount_rule_or_undo_authority() {
        for verify in [false, true] {
            let job = Copying::new("ordinary_reply");
            let source = job.source("incoming.bin", 132_055);
            let next = job.source("next.bin", 10);
            test_faults::lose_first_rename_reply(&job.out());
            let policy = Policy {
                verify_contents: Some(verify),
                ..Copying::policy()
            };
            let result = job.copy(&[&source, &next], policy).0.unwrap();
            assert_eq!(result.len(), 2);
            assert!(result
                .iter()
                .any(|r| r.revision.is_none() && r.changes.is_some()));
            assert_eq!(
                fs::read(&source).unwrap(),
                fs::read(job.there("incoming.bin")).unwrap()
            );
            assert_eq!(
                fs::read(&next).unwrap(),
                fs::read(job.there("next.bin")).unwrap()
            );
            assert_eq!(fs::read_dir(job.out()).unwrap().count(), 2);
        }
    }

    #[test]
    fn a_lost_cloud_move_reply_keeps_the_source_and_review_record() {
        let job = Copying::new("cloud_move");
        let source = job.source("incoming.bin", 4096);
        let original = fs::read(&source).unwrap();
        test_faults::lose_first_rename_reply(&job.out());
        let error = bench::transfer(
            "move",
            vec![source.clone()],
            &job.out(),
            "error",
            mounted(&job),
        )
        .unwrap_err();
        assert!(
            error.message.contains("UNCERTAIN_DESTINATION:"),
            "{error:?}"
        );
        assert_eq!(
            fs::read(&source).unwrap(),
            fs::read(job.there("incoming.bin")).unwrap()
        );
        assert!(fs::read_dir(job.out()).unwrap().flatten().any(|e| e
            .file_name()
            .to_string_lossy()
            .ends_with(".sumafile-partial.state")));

        // Simulate a crash before the move could report its outcome. The
        // first startup must flag the ambiguous item without offering to
        // replay it. Later startups must leave both names alone silently.
        use sumafile_transfer::open_list::{OpenList, Origin, TaskKind};
        let lists = job.root.join("lists");
        let origin = Origin::of_selection(&[source.to_string_lossy().into_owned()]);
        let list = OpenList::begin(
            &lists,
            &error.outcome.operation_id,
            TaskKind::Move,
            &job.out(),
            &origin,
        )
        .unwrap();
        list.enter(&job.out());
        list.settle();
        drop(list);
        let report = recover_interrupted(&lists);
        assert_eq!(report.review_required, 1);
        assert!(report.resumable.is_empty());
        assert!(report.removed.is_empty() && report.restored.is_empty());
        assert!(recover_interrupted(&lists).is_empty());
        assert_eq!(fs::read(&source).unwrap(), original);
        assert_eq!(fs::read(job.there("incoming.bin")).unwrap(), original);
    }

    #[test]
    fn matching_cloud_contents_skip_even_with_timestamp_drift_but_size_alone_never_settles() {
        let job = Copying::new("cloud_conflict");
        let source = job.source("photo.bin", 10);
        let target = job.there("photo.bin");
        fs::copy(&source, &target).unwrap();
        let stamp = std::time::UNIX_EPOCH + Duration::from_secs(1_600_000_000);
        File::options()
            .write(true)
            .open(&target)
            .unwrap()
            .set_modified(stamp)
            .unwrap();
        job.copy(&[&source], mounted(&job)).0.unwrap();
        bench::transfer(
            "copy",
            vec![source.clone()],
            &job.out(),
            "replace_different",
            mounted(&job),
        )
        .unwrap();
        assert_eq!(fs::metadata(&target).unwrap().modified().unwrap(), stamp);
        fs::write(&target, [222; 10]).unwrap();
        assert!(job.copy(&[&source], mounted(&job)).0.is_err());
        assert_eq!(fs::read(&target).unwrap(), [222; 10]);
    }

    #[test]
    fn mounted_replacements_preserve_a_competing_write() {
        for rule in ["replace", "replace_different"] {
            let job = Copying::new("cloud_replaced");
            let source = job.source("photo.bin", 10);
            let target = job.there("photo.bin");
            fs::write(&target, b"old").unwrap();
            test_faults::before_naming_under(&job.out(), |destination| {
                fs::write(destination, b"someone else's change").unwrap();
            });
            let result = bench::transfer("copy", vec![source], &job.out(), rule, mounted(&job));
            assert!(result.is_err(), "{rule}");
            assert_eq!(fs::read(target).unwrap(), b"someone else's change");
        }
    }

    #[test]
    fn a_changed_source_a_mismatch_or_a_cancel_cannot_clear_an_ambiguous_rename() {
        let job = Copying::new("cloud_changed");
        let source = job.source("source.bin", 20);
        let staged = job.there("gone");
        let target = job.there("source.bin");
        let original = fs::read(&source).unwrap();
        let mut hash = ContentHasher::new();
        hash.update(&original);
        let version = crate::transfer_staging::source_version_from_metadata(
            &fs::metadata(&source).unwrap(),
            Some(hash.finish()),
        );
        let confirmed = || settled(&source, &staged, &target, &version, &job.cancel);
        fs::write(&target, [222; 20]).unwrap();
        assert!(!confirmed());
        fs::write(&source, [222; 20]).unwrap();
        assert!(!confirmed());
        fs::write(&target, &original).unwrap();
        fs::write(&source, &original).unwrap();
        job.cancel.store(true, Ordering::Relaxed);
        assert!(!confirmed());
    }
}
