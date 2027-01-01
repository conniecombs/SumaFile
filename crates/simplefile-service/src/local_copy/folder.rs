//! Mirror one selected directory name into a vacant output entry. Contents
//! remain independent operations. Never adopt or delete an existing folder.
use super::{
    boundary, catalog, claim, directory, hold_for_test, live, scope, shared_session,
    LocalCopyReceipt,
};
use serde::Deserialize;
use std::fs::File;
use std::io::ErrorKind;
use std::path::Path;
use std::sync::Arc;
use sumafile_transfer::staging;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SubmitFolder {
    epoch: String,
    operation_id: String,
    source: String,
    destination: String,
    source_revision: String,
}

pub(super) fn validate_scope(root: &Path, source: &str, destination: &str) -> Result<(), String> {
    scope::validate_replacement(root, source, destination)?;
    // A directory consumes one of the 32 levels allowed before a file.
    for (base, path) in [("input", source), ("output", destination)] {
        let relative = Path::new(path)
            .strip_prefix(scope::base(root, base, path)?)
            .map_err(|_| "Invalid folder scope")?;
        if relative.components().count() > 32
            || relative
                .ancestors()
                .any(|p| p.to_str().is_some_and(scope::private_leaf))
        {
            return Err("Unsupported directory depth or reserved recovery name".into());
        }
    }
    Ok(())
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Creation {
    Local,
    CrossVolume,
}

impl Creation {
    pub(super) fn proposal_tag(self) -> &'static str {
        match self {
            Self::Local => "folder-proposal-v1",
            Self::CrossVolume => "cross-folder-proposal-v1",
        }
    }

    pub(super) fn intent_tag(self) -> &'static str {
        match self {
            Self::Local => "local-folder-v1:create-only",
            Self::CrossVolume => "cross-folder-v1:create-only",
        }
    }

    // Preserve the existing v11 reader. Only a product profile may accept
    // v12 and its two distinct, checksum-bound parent volumes.
    pub(super) fn valid_selection(self, root: &Path, from: &str, to: &str, source: &str) -> bool {
        valid_revision(source)
            && (self == Self::Local
                || scope::background(root)
                    && valid_fields(from, 4)
                    && valid_fields(to, 4)
                    && volume(from) == volume(source)
                    && volume(to) != volume(source))
    }

    pub(super) fn matches(self, source: &str, to: &str, created: &str) -> bool {
        match self {
            Self::Local => matches_creation(source, created),
            Self::CrossVolume => {
                valid_revision(source)
                    && valid_revision(created)
                    && volume(created) == volume(to)
                    && volume(source) != volume(created)
                    && catalog::identity(created) != catalog::identity(to)
            }
        }
    }
}

fn volume(stamp: &str) -> Option<&str> {
    stamp.split_once('.').map(|pair| pair.0)
}

pub(super) fn valid_revision(stamp: &str) -> bool {
    valid_fields(stamp, 6)
}

fn valid_fields(stamp: &str, count: usize) -> bool {
    let mut fields = stamp.split('.');
    (0..count).all(|slot| {
        fields.next().is_some_and(|field| {
            !field.is_empty()
                && field.len() <= if slot == 1 { 32 } else { 16 }
                && (field == "0" || !field.starts_with('0'))
                && field
                    .bytes()
                    .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
                && match slot {
                    1 | 3 | 5 => field != "0",
                    2 => field == "0",
                    _ => true,
                }
        })
    }) && fields.next().is_none()
}

pub(super) fn matches_creation(source: &str, created: &str) -> bool {
    valid_revision(source)
        && valid_revision(created)
        && source.split('.').next() == created.split('.').next()
        && catalog::identity(source) != catalog::identity(created)
}

fn verify_source(input: &Path, source: &File, stamp: &str) -> Result<(), String> {
    scope::verify_exact_leaf(input)?;
    if staging::published_revision(source).as_deref() != Some(stamp) {
        return Err("The selected directory changed".into());
    }
    Ok(())
}

pub(crate) fn submit_folder(request: SubmitFolder) -> Result<LocalCopyReceipt, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch {
        return Err("Stale folder session".into());
    }
    let id = &request.operation_id;
    let stamp = &request.source_revision;
    let (fixture, mut job) = claim(id)?;
    job.matches_folder(&request.source, &request.destination, stamp)?;
    // Replaying a receipt never opens the output or repeats a creation.
    if let Some(receipt) = job.recover()? {
        return Ok(receipt);
    }
    let input = Path::new(&request.source);
    let output = Path::new(&request.destination);
    let reservation = shared.admission.try_reserve(id, &[input], &[output])?;
    let source = directory(input)?;
    let parent = directory(output.parent().ok_or("Expected an output parent")?)?;
    job.check_folder(&reservation, &source)?;
    verify_source(input, &source, stamp)?;
    boundary(fixture, id, "before-acceptance");
    // Keep the enrollment marker pinned through creation and receipt commit.
    let _membership = job.accept_folder(stamp)?;
    let worker = Arc::new(live::Worker::new(0));
    let _live = shared.live.start(id, worker.clone())?;
    boundary(fixture, id, "after-acceptance");
    hold_for_test(fixture, id, "hold-after-acceptance", "acceptance.ready")?;
    if !worker.checkpoint(true)? {
        return job.finish("failed", "cancelledBeforeStart", None);
    }
    hold_for_test(fixture, id, "hold-before-folder-create", "folder.ready")?;
    if job.require_publication().is_err()
        || job.revalidate_selection().is_err()
        || verify_source(input, &source, stamp).is_err()
    {
        return job.finish("needsReview", "ownershipUncertain", None);
    }
    boundary(fixture, id, "before-folder-create");
    let result = match simplefile_core::utils::create_directory_exclusive(&parent, output) {
        Ok(folder) => {
            boundary(fixture, id, "after-folder-create");
            // Retain the exclusive directory handle through receipt commit.
            match staging::published_revision(&folder) {
                Some(revision) if job.matches_creation(&revision) => {
                    job.finish("completed", "folderCreated", Some(revision))?
                }
                _ => job.finish("needsReview", "ownershipUncertain", None)?,
            }
        }
        Err(error) if error.kind() == ErrorKind::AlreadyExists => {
            job.finish("failed", "destinationExists", None)?
        }
        Err(_) => job.finish("needsReview", "ownershipUncertain", None)?,
    };
    boundary(fixture, id, "after-receipt");
    Ok(result)
}
