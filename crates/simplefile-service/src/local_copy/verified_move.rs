//! An explicitly staged move uses two independent volumes. The verified
//! destination is published first. The only source mutation is a rename
//! within its own volume, so an interruption never removes the last copy.
use super::{
    boundary, history, hold_for_test, membership, replacement, scope,
    store::{Swap, SwapPhase, WriteIntent},
    Execution, Fixture, LocalCopyReceipt, Submit,
};
use std::fs::File;
use std::path::{Path, PathBuf};
use sumafile_transfer::staging;

// Only the volume, file ID and change time may differ from the verified
// source. Match length and both preserved timestamps during replay too.
pub(super) fn matches_publication(source: &str, target: &str) -> bool {
    history::same_move(source, source)
        && history::same_move(target, target)
        && source.split('.').nth(1) != Some("0")
        && target.split('.').nth(1) != Some("0")
        && super::catalog::identity(source) != super::catalog::identity(target)
        && source
            .split('.')
            .skip(2)
            .take(3)
            .eq(target.split('.').skip(2).take(3))
}

#[cfg(test)]
#[test]
fn a_verified_publication_changes_identity_but_preserves_metadata() {
    let selected = "a.b.1.2.3.4";
    assert!(matches_publication(selected, "b.b.1.2.3.5"));
    assert!(matches_publication(selected, "a.c.1.2.3.5"));
    for target in [
        "a.b.1.2.3.5",
        "b.b.2.2.3.5",
        "b.b.1.3.3.5",
        "b.b.1.2.4.5",
        "b.b.1.2.3.0",
    ] {
        assert!(!matches_publication(selected, target));
    }
}

pub(super) struct Paths {
    pub retained: PathBuf,
    pub undo: PathBuf,
}

impl Paths {
    pub(super) fn new(profile: &Path, id: &str, source: &Path, target: &Path) -> Self {
        Self {
            retained: scope::retained(profile, id, source, scope::Retained::Moved),
            undo: target.with_file_name(format!(".sumafile-{id}.undo")),
        }
    }
}

// The proposal parser checks the complete drive-relative path. Require
// separate launch-time consent before the admission walk probes that drive.
pub(super) fn authorize(profile: &Path, destination: &str) -> Result<Option<File>, String> {
    let membership = membership::pin(profile, membership::Reader::VerifiedMove)?;
    let drive = destination.get(..1).ok_or("Missing output drive")?;
    let local = profile
        .to_str()
        .and_then(|s| s.get(..1))
        .ok_or("Missing profile drive")?;
    if !super::BACKGROUND
        && !drive.eq_ignore_ascii_case(local)
        && std::env::var("SUMAFILE_PILOT_MOVE_DRIVE").as_deref() != Ok(drive)
    {
        return Err("The output drive was not selected for this session".into());
    }
    Ok(membership)
}

pub(super) fn finish(
    fixture: &Fixture,
    request: &Submit,
    copy: Execution,
    paths: Paths,
) -> Result<LocalCopyReceipt, String> {
    let Execution {
        mut job,
        source,
        source_revision,
        staged,
        published,
        ..
    } = copy;
    // The copier requires a read-only sharing contract. It is now finished.
    // Acquire DELETE access only against the exact revision we just copied.
    drop(source);
    let retire = || -> Result<(File, File, String), String> {
        let revision = published.ok_or("Missing published move revision")?;
        let output = Path::new(&request.destination);
        let target = history::hold_owned(output, &revision)?;
        if staged.is_none()
            || staging::file_id_from_handle(&target) != staged
            || !matches_publication(&source_revision, &revision)
        {
            return Err("Missing owned move publication".into());
        }
        scope::verify_exact_leaf(output)?;
        let id = job.operation_id();
        boundary(fixture, id, "before-source-retirement");
        hold_for_test(
            fixture,
            id,
            "hold-before-source-retirement",
            "retirement.ready",
        )?;
        let input = Path::new(&request.source);
        let original = history::hold_owned(input, &source_revision)?;
        job.revalidate_selection()?;
        scope::verify_exact_leaf(input)?;
        scope::check_fidelity(&original, &target)?;
        let mut pair = Swap {
            original: source_revision,
            replacement: revision,
        };
        job.record_swap(0, SwapPhase::Prepared, &pair)?;
        boundary(fixture, id, "after-retirement-prepared");
        job.require_swap(WriteIntent::Transfer, SwapPhase::Prepared, &pair)?;
        history::verify_owned(&target, &pair.replacement)?;
        history::verify_owned(&original, &pair.original)?;
        pair.original = replacement::rename(&original, &pair.original, &paths.retained)?;
        boundary(fixture, id, "after-source-retirement");
        job.record_swap(0, SwapPhase::Parked, &pair)?;
        boundary(fixture, id, "after-retirement-parked");
        history::verify_owned(&original, &pair.original)?;
        history::verify_owned(&target, &pair.replacement)?;
        job.record_swap(0, SwapPhase::Published, &pair)?;
        boundary(fixture, id, "after-retirement-published");
        Ok((original, target, pair.replacement))
    };
    match retire() {
        Ok((_original, _target, revision)) => {
            job.finish("completed", "verifiedMove", Some(revision))
        }
        Err(_) => job.finish("needsReview", "ownershipUncertain", None),
    }
}
