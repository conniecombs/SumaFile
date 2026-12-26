//! Ticket-local evidence for a reviewed replacement. Each pair of renames
//! appends three committed rows. Only a complete pair can authorize history.
//! Neither an interrupted acceptance nor a pending history command is retried.
use super::{checksum, storage_error, Job, PinnedConflict, Reviewed};
use crate::local_copy::{admission::Reservation, history, move_file, Submit};
use rusqlite::{params, Connection};
use std::fs::File;
use std::path::Path;

#[derive(Clone)]
pub(in crate::local_copy) struct Swap {
    pub(in crate::local_copy) original: String,
    pub(in crate::local_copy) replacement: String,
}

pub(super) fn create(db: &Connection) -> Result<(), String> {
    db.execute_batch(
        "CREATE TABLE replacement_steps(
            version INTEGER NOT NULL,
            phase TEXT NOT NULL CHECK(phase IN ('prepared','parked','published')),
            original TEXT NOT NULL, replacement TEXT NOT NULL, checksum TEXT NOT NULL,
            PRIMARY KEY(version,phase));",
    )
    .map_err(storage_error)
}

impl Job {
    pub(in crate::local_copy) fn replacement_revision(&self) -> Option<&str> {
        match &self.proposal.reviewed {
            Some(Reviewed::Replace(revision)) => Some(revision),
            _ => None,
        }
    }

    pub(in crate::local_copy) fn match_replace(
        &self,
        request: &Submit,
        source: &str,
        existing: &str,
    ) -> Result<(), String> {
        if self.changes.is_none()
            || self.proposal.source != request.source
            || self.proposal.destination != request.destination
            || self
                .proposal
                .selection
                .as_ref()
                .is_none_or(|s| s.revision != source)
            || self.replacement_revision() != Some(existing)
        {
            return Err("The file pair does not match this replacement".into());
        }
        self.require_unmanaged()
    }

    pub(in crate::local_copy) fn require_unmanaged(&self) -> Result<(), String> {
        if move_file::pin_membership(Path::new(&self.profile))?.is_some() {
            return Err("The managed reader does not support replacement".into());
        }
        Ok(())
    }

    pub(in crate::local_copy) fn accept_replace(
        &mut self,
        source: &File,
        stamp: &str,
        reservation: &Reservation,
    ) -> Result<PinnedConflict, String> {
        let revision = self
            .replacement_revision()
            .ok_or("Missing original revision")?;
        let existing = history::hold_owned(Path::new(&self.proposal.destination), revision)?;
        reservation.require_replacement(source, &existing)?;
        let held = PinnedConflict {
            existing,
            _membership: None,
        };
        self.revalidate_selection()?;
        self.recheck_conflict(source, stamp, &held)?;
        self.accept_intent(stamp, None)?;
        Ok(held)
    }

    fn swap_stamp(&self, version: i64, phase: &str, pair: &Swap) -> String {
        checksum(&[
            "replace-step-v1",
            &self.proposal.checksum,
            &version.to_string(),
            phase,
            &pair.original,
            &pair.replacement,
        ])
    }

    pub(in crate::local_copy) fn record_swap(
        &self,
        version: i64,
        phase: &str,
        pair: &Swap,
    ) -> Result<(), String> {
        let digest = self.swap_stamp(version, phase, pair);
        let written = self
            .db
            .execute(
                "INSERT INTO replacement_steps(version,phase,original,replacement,checksum)
             VALUES(?1,?2,?3,?4,?5)",
                params![version, phase, pair.original, pair.replacement, digest],
            )
            .map_err(storage_error)?;
        if written != 1 {
            return Err("Replacement evidence not committed".into());
        }
        Ok(())
    }

    // Each successful action preserves both objects. ChangeTime may advance
    // only for the one handle renamed since the preceding row.
    pub(in crate::local_copy) fn completed_swap(
        &self,
        version: i64,
        revision: &str,
    ) -> Result<Swap, String> {
        let original = self
            .replacement_revision()
            .ok_or("Missing replacement intent")?;
        let mut stmt = self
            .db
            .prepare(
                "SELECT version,phase,original,replacement,checksum FROM replacement_steps
             ORDER BY version, CASE phase WHEN 'prepared' THEN 0 WHEN 'parked' THEN 1 ELSE 2 END",
            )
            .map_err(storage_error)?;
        let mut rows = stmt.query([]).map_err(storage_error)?;
        let mut previous: Option<Swap> = None;
        let damaged = "Replacement history is incomplete or damaged";
        for index in 0..=version {
            for phase in ["prepared", "parked", "published"] {
                let row = rows.next().map_err(storage_error)?.ok_or(damaged)?;
                let pair = Swap {
                    original: row.get(2).map_err(storage_error)?,
                    replacement: row.get(3).map_err(storage_error)?,
                };
                if row.get::<_, i64>(0).map_err(storage_error)? != index
                    || row.get::<_, String>(1).map_err(storage_error)? != phase
                    || row.get::<_, String>(4).map_err(storage_error)?
                        != self.swap_stamp(index, phase, &pair)
                    || !history::same_move(original, &pair.original)
                    || !history::same_move(revision, &pair.replacement)
                {
                    return Err(damaged.into());
                }
                if let Some(prior) = &previous {
                    let undo = index % 2 != 0;
                    let unchanged = match phase {
                        "prepared" => {
                            prior.original == pair.original && prior.replacement == pair.replacement
                        }
                        "parked" if undo => prior.original == pair.original,
                        "published" if !undo => prior.original == pair.original,
                        _ => prior.replacement == pair.replacement,
                    };
                    if !unchanged {
                        return Err(damaged.into());
                    }
                } else if pair.original != original {
                    return Err(damaged.into());
                }
                previous = Some(pair);
            }
        }
        if rows.next().map_err(storage_error)?.is_some() {
            return Err(damaged.into());
        }
        previous
            .filter(|pair| pair.replacement == revision)
            .ok_or_else(|| damaged.into())
    }
}
