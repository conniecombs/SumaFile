//! Shared move admission. A version 10 request explicitly selects a verified
//! copy. Version 7 performs one non-replacing rename on the source volume.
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
    if job.verified_move() {
        let _membership = super::verified_move::authorize(&fixture.profile, &request.destination)?;
        let transfer = super::Submit {
            operation_id: request.operation_id,
            source: request.source,
            destination: request.destination,
        };
        return super::run_copy(fixture, &transfer, job);
    }
    let from = Path::new(&request.source);
    let to = Path::new(&request.destination);
    super::scope::require_rename_drive(from, to)?;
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
    let _membership = job.accept_move(stamp)?;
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
    hold_for_test(fixture, id, "hold-before-move-rename", "move.ready")?;
    if job.require_publication().is_err()
        || job.revalidate_selection().is_err()
        || history::verify_owned(&file, stamp).is_err()
    {
        return job.finish("needsReview", "ownershipUncertain", None);
    }
    boundary(fixture, id, "before-move-rename");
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
