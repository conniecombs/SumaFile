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
pub(super) fn settled(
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
        let result = rename_exclusive(staged, dst);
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
            if settled(src, staged, dst, version, ctx.progress.cancel)
                && super::drives::check_media(ctx.progress.task, src, dst).is_ok()
            {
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
mod tests {
    use super::*;
    use crate::progress::{bench, execute::test_faults, kept::Copying};

    fn mounted(job: &Copying) -> Policy {
        Policy {
            mounted_cloud_folders: job.out().to_string_lossy().into_owned(),
            inplace: true,
            check_mode: super::super::tuning::CheckMode::SizeOnly,
            verify_contents: Some(false),
            ..Copying::policy()
        }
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
        test_faults::lists_under(&job.out(), &job.root.join("lists"));
        let source = job.source("incoming.bin", 4096);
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
            fs::read(source).unwrap(),
            fs::read(job.there("incoming.bin")).unwrap()
        );
        assert!(fs::read_dir(job.out()).unwrap().flatten().any(|e| e
            .file_name()
            .to_string_lossy()
            .ends_with(".sumafile-partial.state")));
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
