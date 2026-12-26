//! One shared, same-volume NTFS move. Acceptance precedes the single
//! non-replacing rename. Only the handle that performed it can earn Undo.
use super::{boundary, claim, history, hold_for_test, live, shared_session, LocalCopyReceipt};
use serde::Deserialize;
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Read};
use std::os::windows::fs::OpenOptionsExt;
use std::path::Path;
use std::sync::Arc;
use sumafile_transfer::staging;
use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SubmitMove {
    epoch: String,
    operation_id: String,
    source: String,
    destination: String,
    source_revision: String,
}

// Mirror PilotInstallation.Membership. A v1 marker allows only copies.
// Keep the v2 marker pinned through the rename and receipt transaction.
pub(super) fn pin_membership(profile: &Path) -> Result<Option<File>, String> {
    let profiles = profile.parent().and_then(Path::parent);
    let named = |path: Option<&Path>, name: &str| {
        path.and_then(Path::file_name).is_some_and(|part| {
            part.to_str()
                .is_some_and(|part| part.eq_ignore_ascii_case(name))
        })
    };
    let path = profile.join("pilot-member.bin");
    let root = profiles.and_then(Path::parent);
    if !named(profiles, "profiles") || !named(root, "pilot-install") {
        return match fs::symlink_metadata(path) {
            Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
            _ => Err("Cannot verify the move profile's installation".into()),
        };
    }
    let root = root.ok_or("Missing managed installation")?;
    let member = profile
        .parent()
        .and_then(Path::file_name)
        .and_then(|n| n.to_str());
    if !member.is_some_and(super::catalog::valid_id) {
        return Err("Invalid managed profile name".into());
    }
    let mut marker = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot pin managed membership: {e}"))?;
    super::migration::ordinary(&marker)?;
    let identity = |path| -> Result<String, String> {
        let id = staging::file_id_from_handle(&super::directory(path)?)
            .ok_or("Missing managed directory identity")?;
        Ok(format!("{:x}.{:x}", id.0, id.1))
    };
    let install = sha256_bytes(
        format!(
            "sumafile/pilot-trial/windows-x64\0{}\0{}",
            root.to_str().ok_or("Invalid installation path")?,
            identity(root)?
        )
        .as_bytes(),
    );
    let expected = format!("move-v7:{install}:{}", identity(profile)?);
    let mut bytes = Vec::new();
    (&mut marker)
        .take(expected.len() as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    if bytes != expected.as_bytes()
        || simplefile_core::file_ops::has_alternate_streams(&marker).map_err(|e| e.to_string())?
    {
        return Err("Missing or incompatible managed move membership".into());
    }
    Ok(Some(marker))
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
