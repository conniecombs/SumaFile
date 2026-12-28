//! A replacement is a verified copy followed by two non-replacing renames.
//! The copy is complete before we touch the original. An interrupted exchange
//! keeps both files for review and never infers consent to finish or roll back.
use super::store::{Job, Swap};
use super::{
    boundary, claim, history, hold_for_test, run_copy, scope, shared_session, Execution, Fixture,
    LocalCopyReceipt, Submit,
};
use serde::Deserialize;
use std::fs::File;
use std::path::{Path, PathBuf};
use sumafile_transfer::staging;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SubmitReplace {
    epoch: String,
    operation_id: String,
    source: String,
    destination: String,
    source_revision: String,
    existing_revision: String,
}

pub(crate) fn submit_replace(request: SubmitReplace) -> Result<LocalCopyReceipt, String> {
    if request.epoch != shared_session()?.1 {
        return Err("Stale replacement session".into());
    }
    let (fixture, job) = claim(&request.operation_id)?;
    let copy = Submit {
        operation_id: request.operation_id,
        source: request.source,
        destination: request.destination,
    };
    job.match_replace(&copy, &request.source_revision, &request.existing_revision)?;
    let _membership =
        super::membership::pin(&fixture.profile, super::membership::Reader::Replacement)?;
    run_copy(fixture, &copy, job)
}

pub(super) struct Paths {
    pub ready: PathBuf,
    pub original: PathBuf,
    destination: PathBuf,
}

impl Paths {
    pub(super) fn new(fixture: &Fixture, request: &Submit) -> Self {
        let destination = PathBuf::from(&request.destination);
        let id = &request.operation_id;
        Self {
            ready: destination.with_file_name(format!(".sumafile-{id}.ready")),
            original: scope::retained(
                &fixture.profile,
                id,
                &destination,
                scope::Retained::Replaced,
            ),
            destination,
        }
    }

    fn install(&self, fixture: &Fixture, copy: &Execution) -> Result<(File, String), String> {
        let conflict = copy.conflict.as_ref().ok_or("Missing original handle")?;
        copy.job
            .recheck_conflict(&copy.source, &copy.source_revision, conflict)?;
        let replacement = copy.published.as_ref().ok_or("Missing verified copy")?;
        let new_file = history::hold_owned(&self.ready, replacement)?;
        scope::verify_spelling(&self.ready)?;
        if staging::file_id_from_handle(&new_file) != copy.staged {
            return Err("The replacement copy changed identity".into());
        }
        let revisions = Swap {
            original: copy
                .job
                .replacement_revision()
                .ok_or("Missing original")?
                .to_owned(),
            replacement: replacement.clone(),
        };
        let revision = Exchange {
            original: &conflict.existing,
            replacement: &new_file,
            destination: &self.destination,
            park: &self.original,
        }
        .run(fixture, &copy.job, 0, revisions)?;
        Ok((new_file, revision))
    }
}

pub(super) fn publish(
    fixture: &Fixture,
    copy: &mut Execution,
    paths: Paths,
) -> Result<LocalCopyReceipt, String> {
    match paths.install(fixture, copy) {
        // Hold the published object and the original in copy.conflict through settlement.
        Ok((_published, revision)) => copy.job.finish("completed", "published", Some(revision)),
        Err(_) => copy.job.finish("needsReview", "ownershipUncertain", None),
    }
}

pub(super) struct Exchange<'a> {
    pub original: &'a File,
    pub replacement: &'a File,
    pub destination: &'a Path,
    pub park: &'a Path,
}

impl Exchange<'_> {
    fn verify_pair(&self, pair: &Swap) -> Result<(), String> {
        if pair.original.ends_with(".0") || pair.replacement.ends_with(".0") {
            return Err("Missing replacement change time".into());
        }
        history::verify_owned(self.original, &pair.original)?;
        history::verify_owned(self.replacement, &pair.replacement)
    }

    // Version 0 publishes the verified copy. Odd versions restore the
    // original, even versions restore the copy. Both handles stay pinned.
    pub(super) fn run(
        &self,
        fixture: &Fixture,
        job: &Job,
        version: i64,
        mut pair: Swap,
    ) -> Result<String, String> {
        let id = job.operation_id();
        let undo = version % 2 == 1;
        if job.verified_move() {
            job.revalidate_parents()?;
        } else {
            job.revalidate_selection()?;
            scope::verify_exact_leaf(self.destination)?;
        }
        self.verify_pair(&pair)?;
        job.record_swap(version, "prepared", &pair)?;
        if version == 0 {
            boundary(fixture, id, "before-replace-park");
        } else {
            boundary(fixture, id, "before-history-park");
        }
        if undo {
            pair.replacement = rename(self.replacement, &pair.replacement, self.park)?;
        } else {
            pair.original = rename(self.original, &pair.original, self.park)?;
        }
        boundary(fixture, id, "after-exchange-park-rename");
        job.record_swap(version, "parked", &pair)?;
        if version == 0 {
            boundary(fixture, id, "after-replace-park");
            hold_for_test(fixture, id, "hold-after-replace-park", "replace.ready")?;
        } else {
            boundary(fixture, id, "after-history-park");
        }
        if job.verified_move() {
            job.revalidate_parents()?;
        } else {
            job.revalidate_selection()?;
        }
        self.verify_pair(&pair)?;
        boundary(fixture, id, "before-exchange-publish");
        if undo {
            pair.original = rename(self.original, &pair.original, self.destination)?;
        } else {
            pair.replacement = rename(self.replacement, &pair.replacement, self.destination)?;
        }
        boundary(
            fixture,
            id,
            if version == 0 {
                "after-replace-rename"
            } else {
                "after-history-rename"
            },
        );
        self.verify_pair(&pair)?;
        job.record_swap(version, "published", &pair)?;
        Ok(pair.replacement)
    }
}

pub(super) fn rename(file: &File, before: &str, target: &Path) -> Result<String, String> {
    // crash-point: Exchange and verified retirement callers set a boundary for each rename.
    staging::rename_handle_exclusive(file, target)
        .map_err(|e| format!("Replacement rename needs review: {e}"))?;
    let after = staging::published_revision(file).ok_or("Missing post-rename revision")?;
    if !history::same_move(before, &after) {
        return Err("Replacement changed during rename".into());
    }
    history::verify_owned(file, &after)?;
    Ok(after)
}
