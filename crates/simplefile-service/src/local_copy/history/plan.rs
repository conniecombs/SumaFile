//! Acquire every participant before committing a history command. A move
//! returns its source, a copy parks one file, and a replacement exchanges two.
use super::{catalog, hold_owned, verify_owned, LocalCopyHistory, LocalCopyReceipt};
use crate::local_copy::{
    admission::Reservation,
    boundary, membership, open_input, replacement, scope, shared_session,
    store::{Job, PendingCopies, Swap, WriteIntent},
    verified_move, Fixture,
};
use rusqlite::{Connection, Transaction};
use std::fs::{self, File};
use std::path::{Path, PathBuf};
use sumafile_transfer::staging;

pub(super) struct Plan {
    _membership: Option<File>,
    _reservation: Reservation,
    _source: Option<File>,
    file: File,
    expected: String,
    action: Action,
}

enum Action {
    Rename {
        from: PathBuf,
        to: PathBuf,
        moving: bool,
    },
    Exchange {
        original: File,
        pair: Swap,
        output: PathBuf,
        park: PathBuf,
    },
}

// Metadata can survive a lost write. Compare the source and its copy
// through held handles before recording intent, while a refusal leaves
// both names and history untouched.
fn verify_copy_contents(source: &mut File, copy: &mut File) -> Result<(), String> {
    if staging::hash_file_contents(source)? != staging::hash_file_contents(copy)? {
        return Err("The source and copy no longer have matching contents".into());
    }
    Ok(())
}

impl Plan {
    pub(super) fn prepare(
        fixture: &Fixture,
        job: &Job,
        receipt: &LocalCopyReceipt,
        current: &LocalCopyHistory,
        undo: bool,
    ) -> Result<Self, String> {
        let shared = shared_session()?.0;
        if job.verified_move() {
            return Self::verified_move(fixture, job, receipt, current, undo);
        }
        let id = job.operation_id();
        let moving = receipt.reason == "moved";
        let membership = if job.replacing() {
            membership::pin(&fixture.profile, membership::Reader::Replacement)?
        } else if moving || job.keep_both() {
            membership::pin(&fixture.profile, membership::Reader::Reviewed)?
        } else {
            None
        };
        let input = Path::new(&receipt.source);
        let output = Path::new(&receipt.destination);
        let kept = scope::retained(&fixture.profile, id, output, scope::Retained::Copy);
        let retained = scope::retained(&fixture.profile, id, output, scope::Retained::Replaced);
        let other = if moving { input } else { &kept };
        let (from, to) = if undo {
            (output, other)
        } else {
            (other, output)
        };
        let reservation = if moving {
            shared.admission.try_reserve(id, &[], &[from, to])?
        } else if job.replacing() {
            shared
                .admission
                .try_reserve(id, &[input], &[output, &kept, &retained])?
        } else {
            shared
                .admission
                .try_reserve(id, &[input], &[output, &kept])?
        };
        let mut source = if moving {
            job.revalidate_at(from)?;
            None
        } else {
            job.check_parents(&reservation)?;
            let source = open_input(&receipt.source)?;
            if staging::published_revision(&source).as_ref() != Some(&receipt.source_revision) {
                return Err("The original copy source changed".into());
            }
            Some(source)
        };
        let vacant = if job.replacing() && !undo {
            &retained
        } else {
            to
        };
        if !matches!(fs::symlink_metadata(vacant),Err(e) if e.kind()==std::io::ErrorKind::NotFound)
        {
            return Err("The history destination is occupied or unavailable".into());
        }
        let expected = current.revision.clone().ok_or("Missing owned revision")?;
        let mut file = hold_owned(from, &expected)?;
        if moving && !reservation.move_vacant(&file)? {
            return Err("The history destination changed".into());
        }
        let action = if job.replacing() {
            let pair = job.completed_swap(current.version, &expected)?;
            let path = if undo { &retained } else { output };
            let original = hold_owned(path, &pair.original)?;
            scope::verify_spelling(path)?;
            scope::verify_spelling(from)?;
            Action::Exchange {
                original,
                pair,
                output: output.to_owned(),
                park: vacant.to_owned(),
            }
        } else {
            Action::Rename {
                from: from.to_owned(),
                to: to.to_owned(),
                moving,
            }
        };
        // A replacement's old occupant is unrelated to the copied bytes.
        // A same-volume move renames a single object and has no copy.
        if let Some(source) = &mut source {
            verify_copy_contents(source, &mut file)?;
        }
        Ok(Self {
            _membership: membership,
            _reservation: reservation,
            _source: source,
            file,
            expected,
            action,
        })
    }

    // The pair spans two volumes. Both renames stay local to their
    // respective volume, and both vacant names must be checked up front.
    fn verified_move(
        fixture: &Fixture,
        job: &Job,
        receipt: &LocalCopyReceipt,
        current: &LocalCopyHistory,
        undo: bool,
    ) -> Result<Self, String> {
        let membership = verified_move::authorize(&fixture.profile, &receipt.destination)?;
        let input = Path::new(&receipt.source);
        let output = Path::new(&receipt.destination);
        let paths = verified_move::Paths::new(&fixture.profile, job.operation_id(), input, output);
        let reservation = shared_session()?.0.admission.try_reserve(
            job.operation_id(),
            &[],
            &[input, output, &paths.retained, &paths.undo],
        )?;
        job.revalidate_parents()?;
        let (original_path, copy_path, park, restore) = if undo {
            (
                paths.retained.as_path(),
                output,
                paths.undo.as_path(),
                input,
            )
        } else {
            (
                input,
                paths.undo.as_path(),
                paths.retained.as_path(),
                output,
            )
        };
        for vacant in [park, restore] {
            if !matches!(fs::symlink_metadata(vacant), Err(e) if e.kind()==std::io::ErrorKind::NotFound)
            {
                return Err("A verified move history path is occupied or unavailable".into());
            }
        }
        let expected = current
            .revision
            .clone()
            .ok_or("Missing owned move revision")?;
        let pair = job.completed_swap(current.version, &expected)?;
        let mut original = hold_owned(original_path, &pair.original)?;
        let mut file = hold_owned(copy_path, &pair.replacement)?;
        scope::verify_exact_leaf(original_path)?;
        scope::verify_exact_leaf(copy_path)?;
        verify_copy_contents(&mut original, &mut file)?;
        Ok(Self {
            _membership: membership,
            _reservation: reservation,
            _source: None,
            file,
            expected,
            action: Action::Exchange {
                original,
                pair,
                output: restore.to_owned(),
                park: park.to_owned(),
            },
        })
    }

    pub(super) fn partner_id(&self) -> Result<Option<&str>, String> {
        match &self.action {
            Action::Rename { .. } => Ok(None),
            Action::Exchange { pair, .. } => catalog::identity(&pair.original)
                .map(Some)
                .ok_or_else(|| "Missing original identity".into()),
        }
    }

    pub(super) fn capture_claims(
        &self,
        db: &Connection,
        profile: &Path,
    ) -> Result<Vec<PendingCopies>, String> {
        let mut claims = vec![PendingCopies::capture(db, "main", profile, &self.expected)?];
        if let Action::Exchange { pair, .. } = &self.action {
            claims.push(PendingCopies::capture(db, "main", profile, &pair.original)?);
        }
        Ok(claims)
    }

    pub(super) fn check_claims(
        &self,
        tx: &Transaction<'_>,
        receipt: &LocalCopyReceipt,
        claims: Vec<PendingCopies>,
    ) -> Result<(), String> {
        for claim in claims {
            claim.verify(tx, "main")?;
        }
        let other = match &self.action {
            Action::Rename { moving: true, .. } => Some((&receipt.source[..], &self.expected[..])),
            Action::Exchange { pair, .. } => {
                let original = if receipt.reason == "verifiedMove" {
                    &receipt.source
                } else {
                    &receipt.destination
                };
                Some((&original[..], &pair.original[..]))
            }
            _ => None,
        };
        catalog::check_move_sources(tx, "main", (&receipt.destination, &self.expected), other)
    }

    pub(super) fn apply(
        &self,
        fixture: &Fixture,
        job: &Job,
        intent: WriteIntent<'_>,
    ) -> Result<String, String> {
        match &self.action {
            Action::Exchange {
                original,
                pair,
                output,
                park,
            } => replacement::Exchange {
                original,
                replacement: &self.file,
                destination: output,
                park,
            }
            .run(fixture, job, intent, pair.clone()),
            Action::Rename { from, to, moving } => {
                if *moving {
                    job.revalidate_at(from)?;
                }
                verify_owned(&self.file, &self.expected)?;
                job.require_write(intent)?;
                boundary(fixture, job.operation_id(), "before-history-rename");
                staging::rename_handle_exclusive(&self.file, to)
                    .map_err(|e| format!("History rename needs review: {e}"))?;
                boundary(fixture, job.operation_id(), "after-history-rename");
                let revision = staging::published_revision(&self.file)
                    .ok_or("History revision needs review")?;
                verify_owned(&self.file, &revision)?;
                Ok(revision)
            }
        }
    }
}
