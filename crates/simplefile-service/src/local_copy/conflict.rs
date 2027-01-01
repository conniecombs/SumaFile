//! Optional preflight for an existing destination. Inspection holds neither
//! handles nor a worker while the caller decides. This create-only policy
//! permits an explicit skip, never replacement or a fallback to a new name.
use super::{catalog, claim, open_input, scope, shared_session, LocalCopyReceipt, Submit};
use serde::{Deserialize, Serialize};
use simplefile_core::checksum::sha256_bytes;
use std::fs::File;
use std::path::Path;
use sumafile_transfer::staging;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ConflictRequest {
    epoch: String,
    operation_id: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ResolveConflict {
    epoch: String,
    operation_id: String,
    command_id: String,
    conflict_id: String,
    version: String,
    decision: String,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyConflict {
    epoch: String,
    operation_id: String,
    conflict_id: String,
    version: String,
    source_revision: String,
    destination_revision: String,
}

fn version(id: &str, source: &str, destination: &str) -> String {
    sha256_bytes(
        ["create-only-conflict-v1", id, source, destination]
            .join("\0")
            .as_bytes(),
    )
}

fn revision(handle: &File) -> Result<(staging::FileIdentity, String), String> {
    // Do not fall back to size/last-write time if NTFS change time is unavailable.
    staging::identity_and_revision(handle)
        .filter(|(_, stamp)| !stamp.ends_with(".0"))
        .ok_or_else(|| "Missing conflict identity or change time".into())
}

// The callback runs with both ordinary file handles pinned against edits.
// A later answer must reacquire the same scope and reproduce both revisions.
fn with_current<T>(
    epoch: &str,
    proposal: &Submit,
    root: &Path,
    apply: impl FnOnce(LocalCopyConflict) -> Result<T, String>,
) -> Result<T, String> {
    scope::validate_scope(root, &proposal.source, &proposal.destination)?;
    let source = open_input(&proposal.source)?;
    let destination = open_input(&proposal.destination)?;
    let (source_id, source_revision) = revision(&source)?;
    let (destination_id, destination_revision) = revision(&destination)?;
    if source_id == destination_id {
        return Err("The source and destination identify the same file".into());
    }
    let id = &proposal.operation_id;
    apply(LocalCopyConflict {
        epoch: epoch.into(),
        operation_id: id.clone(),
        conflict_id: format!("{id}-destination"),
        version: version(id, &source_revision, &destination_revision),
        source_revision,
        destination_revision,
    })
}

pub(crate) fn inspect_conflict(request: ConflictRequest) -> Result<LocalCopyConflict, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch {
        return Err("Stale conflict session".into());
    }
    let (fixture, job) = claim(&request.operation_id)?;
    let root = fixture.profile.parent().ok_or("Missing fixture root")?;
    let proposal = job.proposed()?;
    let _reservation = if job.nested() {
        let reservation = shared.admission.try_reserve(
            &request.operation_id,
            &[
                Path::new(&proposal.source),
                Path::new(&proposal.destination),
            ],
            &[],
        )?;
        job.check_parents(&reservation)?;
        Some(reservation)
    } else {
        None
    };
    with_current(epoch, &proposal, root, Ok)
}

pub(crate) fn resolve_conflict(request: ResolveConflict) -> Result<LocalCopyReceipt, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch
        || request.decision != "skip"
        || !catalog::valid_id(&request.command_id)
        || request.conflict_id != format!("{}-destination", request.operation_id)
    {
        return Err("Invalid create-only conflict answer".into());
    }
    let (fixture, mut job) = claim(&request.operation_id)?;
    // An exact retry is a lookup even after restart or a subsequent file edit.
    if let Some(receipt) = job.replay_skip(&request.command_id, &request.version)? {
        return Ok(receipt);
    }
    let root = fixture.profile.parent().ok_or("Missing fixture root")?;
    let proposal = job.proposed()?;
    let _reservation = shared.admission.try_reserve(
        &request.operation_id,
        &[
            Path::new(&proposal.source),
            Path::new(&proposal.destination),
        ],
        &[],
    )?;
    job.check_parents(&_reservation)?;
    with_current(epoch, &proposal, root, |current| {
        if request.version != current.version {
            return Err("The files changed. Review this conflict again.".into());
        }
        job.skip(
            &current.source_revision,
            &request.command_id,
            &current.version,
        )
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn conflict_version_binds_the_proposal_and_both_revisions() {
        let cases: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-conflict.json"
        ))
        .unwrap();
        let request: ConflictRequest =
            serde_json::from_value(cases["request"]["params"].clone()).unwrap();
        let conflict: LocalCopyConflict =
            serde_json::from_value(cases["conflict"]["result"].clone()).unwrap();
        let answer: ResolveConflict =
            serde_json::from_value(cases["resolve"]["params"].clone()).unwrap();
        assert_eq!(request.operation_id, conflict.operation_id);
        assert_eq!(
            answer.version,
            version(
                &request.operation_id,
                &conflict.source_revision,
                &conflict.destination_revision
            )
        );
        assert_eq!(answer.version, conflict.version);
        assert_eq!(
            serde_json::to_value(conflict).unwrap(),
            cases["conflict"]["result"]
        );
    }
}
