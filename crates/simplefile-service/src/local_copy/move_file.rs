//! One shared, same-volume NTFS move. Acceptance precedes the single
//! non-replacing rename. Only the handle that performed it can earn Undo.
use super::{boundary, claim, history, hold_for_test, live, shared_session, LocalCopyReceipt};
use serde::Deserialize;
use std::fs;
use std::io::ErrorKind;
use std::path::Path;
use std::sync::Arc;
use sumafile_transfer::staging;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SubmitMove {
    epoch: String,
    operation_id: String,
    source: String,
    destination: String,
    source_revision: String,
}

// Managed installation snapshots currently understand only v4 and v5.
// Mirror PilotInstallation.Enter's path and marker checks, failing closed
// on a missing marker inside the managed layout or an unreadable marker.
pub(super) fn require_unmanaged(profile: &Path) -> Result<(), String> {
    let profiles = profile.parent().and_then(Path::parent);
    let named = |path: Option<&Path>, name: &str| {
        path.and_then(Path::file_name).is_some_and(|part| {
            part.to_str()
                .is_some_and(|part| part.eq_ignore_ascii_case(name))
        })
    };
    if (named(profiles, "profiles") && named(profiles.and_then(Path::parent), "pilot-install"))
        || !matches!(fs::symlink_metadata(profile.join("pilot-member.bin")), Err(e) if e.kind() == ErrorKind::NotFound)
    {
        return Err("Moves are unavailable in managed profiles".into());
    }
    Ok(())
}

pub(crate) fn submit_move(request: SubmitMove) -> Result<LocalCopyReceipt, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch {
        return Err("Stale move session".into());
    }
    let id = &request.operation_id;
    let stamp = &request.source_revision;
    let (fixture, mut job) = claim(id)?;
    job.matches_move(&request.source, &request.destination, stamp)?;
    // This must precede opening either name: a completed move normally
    // leaves the original name absent. Never retry a prior acceptance.
    if let Some(receipt) = job.recover()? {
        return Ok(receipt);
    }
    require_unmanaged(&fixture.profile)?;
    let from = Path::new(&request.source);
    let to = Path::new(&request.destination);
    let reservation = shared.admission.try_reserve(id, &[], &[from, to])?;
    job.check_parents(&reservation)?;
    let file = history::hold_owned(from, stamp)?;
    if !history::same_move(stamp, stamp) {
        return Err("Cannot establish the selected file's move revision".into());
    }
    let vacant = reservation.move_vacant(&file)?;
    let worker = Arc::new(live::Worker::new(
        file.metadata().map_err(|e| e.to_string())?.len(),
    ));
    boundary(fixture, id, "before-acceptance");
    job.accept_move(stamp)?;
    let _live = shared.live.start(id, worker.clone())?;
    boundary(fixture, id, "after-acceptance");
    hold_for_test(fixture, id, "hold-after-acceptance", "acceptance.ready")?;
    if !worker.checkpoint(false)? {
        return job.finish("failed", "cancelledBeforeStart", None);
    }
    if !vacant {
        return job.finish("failed", "destinationExists", None);
    }
    match fs::symlink_metadata(to) {
        Ok(_) => return job.finish("failed", "destinationExists", None),
        Err(e) if e.kind() == ErrorKind::NotFound => {}
        Err(_) => return job.finish("needsReview", "inspectionFailed", None),
    }
    if !worker.checkpoint(true)? {
        return job.finish("failed", "cancelledBeforeStart", None);
    }
    boundary(fixture, id, "before-move-rename");
    hold_for_test(fixture, id, "hold-before-move-rename", "move.ready")?;
    if job.revalidate_selection().is_err() || history::verify_owned(&file, stamp).is_err() {
        return job.finish("needsReview", "ownershipUncertain", None);
    }
    let receipt = match staging::rename_handle_exclusive(&file, to) {
        Ok(()) => {
            boundary(fixture, id, "after-move-rename");
            match staging::published_revision(&file) {
                Some(revision)
                    if history::same_move(stamp, &revision)
                        && history::verify_owned(&file, &revision).is_ok() =>
                {
                    job.finish("completed", "moved", Some(revision))?
                }
                _ => job.finish("needsReview", "ownershipUncertain", None)?,
            }
        }
        Err(e) if e.kind() == ErrorKind::AlreadyExists => {
            job.finish("failed", "destinationExists", None)?
        }
        Err(_) => job.finish("needsReview", "ownershipUncertain", None)?,
    };
    boundary(fixture, id, "after-receipt");
    Ok(receipt)
}
