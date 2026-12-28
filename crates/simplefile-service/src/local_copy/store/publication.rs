//! Only the worker that committed acceptance can publish. Reopening the
//! ticket for recovery never reconstructs a live publication from disk.

use super::{storage_error, Action, Job};
use crate::local_copy::{history, transaction, LocalCopyReceipt};
use rusqlite::{params, OptionalExtension, Transaction, TransactionBehavior};
use std::path::Path;

// A new transfer and a later Undo/Redo have different durable instructions.
// The exchange derives its journal version from the same intent it checks.
#[derive(Clone, Copy)]
pub(in crate::local_copy) enum WriteIntent<'a> {
    Transfer,
    History {
        receipt: &'a LocalCopyReceipt,
        version: i64,
        pending: &'a str,
    },
}

impl WriteIntent<'_> {
    pub(in crate::local_copy) fn version(self) -> i64 {
        match self {
            Self::Transfer => 0,
            Self::History { version, .. } => version,
        }
    }
}

pub(super) struct Publication {
    digest: String,
    stage: Option<Stage>,
}

#[derive(PartialEq, Eq)]
struct Stage {
    path: String,
    identity: String,
}

impl Publication {
    pub(super) fn new(digest: String) -> Self {
        Self {
            digest,
            stage: None,
        }
    }
}

impl Job {
    // The stage survives journal retirement as evidence for review.
    // It never authorizes cleanup by itself.
    pub(in crate::local_copy) fn record_stage(
        &mut self,
        path: &Path,
        identity: &str,
    ) -> Result<(), String> {
        if !self.verified_move() {
            self.proposal.require_copy(None)?;
        }
        let stage = Stage {
            path: path.to_str().ok_or("Invalid staging path")?.to_owned(),
            identity: identity.to_owned(),
        };
        let live = self
            .publication
            .as_mut()
            .filter(|live| live.stage.is_none())
            .ok_or("Missing or already staged worker")?;
        let tx = transaction::ticket(
            &self.db,
            TransactionBehavior::Immediate,
            self.changes.is_some(),
        )?;
        let changed = tx
            .execute(
                "INSERT INTO copy_stage
                 SELECT intent_digest, ?1, ?2 FROM copy_attempt
                 WHERE status='accepted' AND sequence=1 AND intent_digest=?3
                 AND NOT EXISTS(SELECT 1 FROM copy_stage)",
                params![stage.path, stage.identity, live.digest],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Cannot bind the stage to a live copy".into());
        }
        tx.commit().map_err(storage_error)?;
        live.stage = Some(stage);
        Ok(())
    }

    // A pause can outlive the last successful write by hours. Compare the
    // worker's evidence with one fresh snapshot of both databases. Release
    // the read transaction before touching the filesystem.
    pub(in crate::local_copy) fn require_publication(&self) -> Result<(), String> {
        self.require_write(WriteIntent::Transfer)
    }

    pub(in crate::local_copy) fn require_write(
        &self,
        intent: WriteIntent<'_>,
    ) -> Result<(), String> {
        self.write_transaction(intent, TransactionBehavior::Deferred)?
            .commit()
            .map_err(storage_error)
    }

    pub(in crate::local_copy) fn begin_history_outcome(
        &self,
        intent: WriteIntent<'_>,
        revision: &str,
    ) -> Result<Transaction<'_>, String> {
        let WriteIntent::History { version, .. } = intent else {
            return Err("Expected a pending history command".into());
        };
        let tx = self.write_transaction(intent, TransactionBehavior::Immediate)?;
        self.check_final_pair(version, revision)?;
        Ok(tx)
    }

    fn check_final_pair(&self, version: i64, revision: &str) -> Result<(), String> {
        if self.replacing() || self.verified_move() {
            self.completed_swap(version, revision)?;
        }
        Ok(())
    }

    pub(super) fn write_transaction(
        &self,
        intent: WriteIntent<'_>,
        mode: TransactionBehavior,
    ) -> Result<Transaction<'_>, String> {
        let tx = transaction::ticket(&self.db, mode, self.changes.is_some())?;
        self.check_write(&tx, intent)?;
        Ok(tx)
    }

    fn check_write(&self, tx: &Transaction<'_>, intent: WriteIntent<'_>) -> Result<(), String> {
        let (current, acknowledged) =
            Self::claimed_attempt(tx, &self.profile, &self.proposal, self.changes.is_some())?
                .ok_or("Missing accepted transfer")?;
        if let WriteIntent::History {
            receipt,
            version,
            pending,
        } = intent
        {
            if !acknowledged || *receipt != current {
                return Err("Transfer receipt changed during history action".into());
            }
            return history::require_pending_write(tx, receipt, version, pending);
        }
        self.check_publication(tx, &current)
    }

    // The filesystem operation has already happened. Reuse the receipt's
    // immediate transaction so that no other connection can change the
    // staging or exchange evidence before the outcome commits.
    pub(super) fn confirm_publication(
        &self,
        tx: &Transaction<'_>,
        accepted: &LocalCopyReceipt,
        revision: &str,
    ) -> Result<(), String> {
        self.check_publication(tx, accepted)?;
        self.check_final_pair(0, revision)
    }

    fn check_publication(
        &self,
        tx: &Transaction<'_>,
        current: &LocalCopyReceipt,
    ) -> Result<(), String> {
        let live = self.publication.as_ref().ok_or("Missing live worker")?;
        if current.status != "accepted" || current.intent_digest != live.digest {
            return Err("Transfer acceptance changed during publication".into());
        }
        let staged = matches!(self.proposal.action, Action::Copy | Action::VerifiedMove);
        let saved = tx
            .query_one(
                "SELECT intent_digest,path,file_id FROM copy_stage",
                [],
                |row| {
                    Ok((
                        row.get::<_, String>(0)?,
                        Stage {
                            path: row.get(1)?,
                            identity: row.get(2)?,
                        },
                    ))
                },
            )
            .optional()
            .map_err(storage_error)?;
        match (&live.stage, saved) {
            (None, None) if !staged => {}
            (Some(expected), Some((digest, actual)))
                if staged && digest == live.digest && actual == *expected => {}
            _ => return Err("Staging evidence changed during publication".into()),
        }
        Ok(())
    }
}
