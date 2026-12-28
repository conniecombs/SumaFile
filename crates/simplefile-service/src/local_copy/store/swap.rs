//! Ticket-local evidence for a reviewed replacement. Each pair of renames
//! appends three committed rows. Only a complete pair can authorize history.
//! Neither an interrupted acceptance nor a pending history command is retried.
use super::{checksum, storage_error, Job, PinnedConflict, WriteIntent};
use crate::local_copy::{admission::Reservation, history, transaction, Submit};
use rusqlite::{params, Connection, TransactionBehavior};
use std::fs::File;
use std::path::Path;

#[derive(Clone, PartialEq, Eq)]
pub(in crate::local_copy) struct Swap {
    pub(in crate::local_copy) original: String,
    pub(in crate::local_copy) replacement: String,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(in crate::local_copy) enum SwapPhase {
    Prepared,
    Parked,
    Published,
}

impl SwapPhase {
    fn label(self) -> &'static str {
        match self {
            Self::Prepared => "prepared",
            Self::Parked => "parked",
            Self::Published => "published",
        }
    }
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
    pub(in crate::local_copy) fn owns_ready(&self, source: &str, target: &Path) -> bool {
        self.publication.is_some()
            && self.replacing()
            && source == self.proposal.source
            && target
                == crate::local_copy::replacement::ready_path(
                    Path::new(&self.proposal.destination),
                    self.operation_id(),
                )
    }

    pub(in crate::local_copy) fn replacement_revision(&self) -> Option<&str> {
        self.proposal.replacement_revision()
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
        phase: SwapPhase,
        pair: &Swap,
    ) -> Result<(), String> {
        let phase = phase.label();
        let digest = self.swap_stamp(version, phase, pair);
        let tx = transaction::ticket(
            &self.db,
            TransactionBehavior::Immediate,
            self.changes.is_some(),
        )?;
        let written = tx
            .execute(
                "INSERT INTO replacement_steps(version,phase,original,replacement,checksum)
             VALUES(?1,?2,?3,?4,?5)",
                params![version, phase, pair.original, pair.replacement, digest],
            )
            .map_err(storage_error)?;
        if written != 1 {
            return Err("Replacement evidence not committed".into());
        }
        tx.commit().map_err(storage_error)
    }

    pub(in crate::local_copy) fn require_swap(
        &self,
        intent: WriteIntent<'_>,
        phase: SwapPhase,
        pair: &Swap,
    ) -> Result<(), String> {
        let tx = self.write_transaction(intent, TransactionBehavior::Deferred)?;
        if self.read_swap(intent.version(), &pair.replacement, phase)? != *pair {
            return Err("Replacement journal no longer matches the held files".into());
        }
        tx.commit().map_err(storage_error)
    }

    pub(in crate::local_copy) fn completed_swap(
        &self,
        version: i64,
        revision: &str,
    ) -> Result<Swap, String> {
        self.read_swap(version, revision, SwapPhase::Published)
    }

    // Each successful action preserves both objects. ChangeTime may advance
    // only for the one handle renamed since the preceding row. The current
    // worker checks a prefix, while history always requires a complete chain.
    fn read_swap(&self, version: i64, revision: &str, through: SwapPhase) -> Result<Swap, String> {
        use SwapPhase::{Parked, Prepared, Published};
        let original = if self.verified_move() {
            self.proposal
                .selection
                .as_ref()
                .map(|s| s.revision.as_str())
        } else {
            self.replacement_revision()
        }
        .ok_or("Missing original file revision")?;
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
            for step in [Prepared, Parked, Published] {
                let phase = step.label();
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
                    let unchanged = match step {
                        Prepared => {
                            prior.original == pair.original && prior.replacement == pair.replacement
                        }
                        Parked if undo => prior.original == pair.original,
                        Published if !undo => prior.original == pair.original,
                        _ => prior.replacement == pair.replacement,
                    };
                    if !unchanged {
                        return Err(damaged.into());
                    }
                } else if pair.original != original {
                    return Err(damaged.into());
                }
                previous = Some(pair);
                if index == version && step == through {
                    break;
                }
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
