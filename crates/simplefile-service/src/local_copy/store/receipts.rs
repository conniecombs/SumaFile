//! Replay, settlement and acknowledgement of a claimed ticket. A receipt and
//! the corresponding catalog events are checked and advanced together.

use super::{checksum, storage_error, undo_eligible, Action, Job, Proposal};
use crate::local_copy::{catalog, retention, transaction, Acknowledge, LocalCopyReceipt};
use rusqlite::{params, Connection, OptionalExtension, Transaction, TransactionBehavior};
use std::path::Path;
use std::time::Duration;

struct Attempt<'a> {
    tx: Transaction<'a>,
    receipt: LocalCopyReceipt,
    acknowledged: bool,
    changes: Option<&'a catalog::Watermark>,
}

impl Job {
    // Both the writer and a read-only snapshot must agree with the same
    // immutable history. An ACK is the latest event but contains no receipt,
    // so comparing just its phase and digest would miss a changed outcome.
    pub(super) fn current_attempt(
        db: &Connection,
        profile: &str,
        proposal: &Proposal,
        indexed: bool,
    ) -> Result<Option<(LocalCopyReceipt, bool)>, String> {
        if (proposal.action != Action::Copy || proposal.reviewed.is_some()) && !indexed {
            return Err("This transfer requires a shared profile".into());
        }
        let attempt = (proposal.accepted == 1)
            .then(|| Self::read_attempt(db, profile, proposal))
            .transpose()?;
        if !indexed {
            return Ok(attempt);
        }
        let mut query = db
            .prepare_cached(
                "SELECT seq,phase,digest,body,checksum FROM catalog.changes
             WHERE operation=?1 ORDER BY seq LIMIT 4",
            )
            .map_err(storage_error)?;
        let mut rows = query.query([&proposal.id]).map_err(storage_error)?;
        let mismatch = "The copy ticket disagrees with the profile index";
        if let Some((receipt, acknowledged)) = &attempt {
            catalog::verify_reservation(db, receipt, proposal.action == Action::Rename)?;
            // A normal worker can also report destinationExists. Only an
            // explicit skip commits before any worker could record a stage.
            if receipt.reason == "destinationExists" {
                let impossible_skip: bool = db
                    .query_one(
                        "SELECT EXISTS(SELECT 1 FROM catalog.skips WHERE operation=?1)
                         AND (?2 OR EXISTS(SELECT 1 FROM copy_stage))",
                        params![
                            proposal.id,
                            proposal.action != Action::Copy || proposal.reviewed.is_some()
                        ],
                        |r| r.get(0),
                    )
                    .map_err(storage_error)?;
                if impossible_skip {
                    return Err("Skip command contradicts the copy ticket".into());
                }
            }
            for phase in 1..=receipt.sequence + i64::from(*acknowledged) {
                let row = rows.next().map_err(storage_error)?.ok_or(mismatch)?;
                let sequence: i64 = row.get(0).map_err(storage_error)?;
                let saved_phase: i64 = row.get(1).map_err(storage_error)?;
                let digest: String = row.get(2).map_err(storage_error)?;
                let body: String = row.get(3).map_err(storage_error)?;
                let checksum: String = row.get(4).map_err(storage_error)?;
                let change = retention::decode(sequence, &proposal.id, &digest, &body, &checksum)
                    .map_err(|_| mismatch)?;
                let state = match phase {
                    1 => "accepted",
                    2 => receipt.status.as_str(),
                    _ => "acknowledged",
                };
                if sequence <= 0
                    || saved_phase != phase
                    || digest != receipt.intent_digest
                    || change.sequence != sequence
                    || change.operation_id != proposal.id
                    || change.state != state
                    || change.receipt.as_ref() != (phase == 2).then_some(receipt)
                {
                    return Err(mismatch.into());
                }
            }
        }
        if rows.next().map_err(storage_error)?.is_some() {
            return Err(mismatch.into());
        }
        Ok(attempt)
    }

    pub(in crate::local_copy) fn replay_skip(
        &mut self,
        command: &str,
        version: &str,
    ) -> Result<Option<LocalCopyReceipt>, String> {
        self.proposal.require_copy(Some((command, version)))?;
        let tx = self.db.transaction().map_err(storage_error)?;
        let saved: Option<(String, String)> = tx
            .query_row(
                "SELECT operation,version FROM catalog.skips WHERE id=?1",
                [command],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .map_err(storage_error)?;
        let Some((id, prior)) = saved else {
            return Ok(None);
        };
        if id != self.proposal.id || prior != version {
            return Err("Conflicting skip command".into());
        }
        let (receipt, _) =
            Self::claimed_attempt(&tx, &self.profile, &self.proposal, self.changes.is_some())?
                .ok_or("Missing local copy attempt")?;
        tx.commit().map_err(storage_error)?;
        if receipt.reason != "destinationExists" {
            return Err("Missing conflict outcome".into());
        }
        Ok(Some(receipt))
    }

    // A claim can outlive a copy or a review. Compare the original proposal
    // with the ticket and history in the same transaction as the transition.
    pub(super) fn claimed_attempt(
        tx: &Transaction<'_>,
        profile: &str,
        proposal: &Proposal,
        indexed: bool,
    ) -> Result<Option<(LocalCopyReceipt, bool)>, String> {
        if Proposal::read(tx, &proposal.id)? != *proposal {
            return Err("Local copy proposal changed after claim".into());
        }
        Self::current_attempt(tx, profile, proposal, indexed)
    }

    fn begin_attempt(&self, mode: TransactionBehavior) -> Result<Attempt<'_>, String> {
        let tx = transaction::ticket(&self.db, mode, self.changes.is_some())?;
        let (receipt, acknowledged) =
            Self::claimed_attempt(&tx, &self.profile, &self.proposal, self.changes.is_some())?
                .ok_or("Missing local copy attempt")?;
        Ok(Attempt {
            tx,
            receipt,
            acknowledged,
            changes: self.changes.as_ref(),
        })
    }

    pub(super) fn attempt(&mut self) -> Result<LocalCopyReceipt, String> {
        let attempt = self.begin_attempt(TransactionBehavior::Deferred)?;
        attempt.tx.commit().map_err(storage_error)?;
        Ok(attempt.receipt)
    }

    pub(super) fn read_attempt(
        db: &Connection,
        profile: &str,
        proposal: &Proposal,
    ) -> Result<(LocalCopyReceipt, bool), String> {
        if proposal.folder().is_some()
            && db
                .query_one(
                    "SELECT EXISTS(SELECT 1 FROM copy_stage)
             OR EXISTS(SELECT 1 FROM sqlite_schema WHERE name='replacement_steps')",
                    [],
                    |r| r.get::<_, bool>(0),
                )
                .map_err(storage_error)?
        {
            return Err("Unexpected staging or exchange state on a folder ticket".into());
        }
        let (source_revision, digest, status, revision, saved_checksum, reason, sequence, ack) = db.query_one(
            "SELECT source_revision, intent_digest, status, revision, checksum, reason, sequence, acknowledged
             FROM copy_attempt",
            [],
            |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, String>(2)?,
                    row.get::<_, Option<String>>(3)?,
                    row.get::<_, String>(4)?,
                    row.get::<_, String>(5)?,
                    row.get::<_, i64>(6)?,
                    row.get::<_, i64>(7)?,
                ))
            },
        ).map_err(storage_error)?;
        if source_revision.is_empty()
            || proposal
                .selection
                .as_ref()
                .is_some_and(|s| s.revision != source_revision)
            || digest != Self::intent(profile, proposal, &source_revision)
            || saved_checksum
                != checksum(&[
                    &digest,
                    &status,
                    &reason,
                    revision.as_deref().unwrap_or_default(),
                ])
            || !(sequence == 1
                && status == "accepted"
                && reason.is_empty()
                && revision.is_none()
                && ack == 0
                || sequence == 2
                    && matches!(ack, 0 | 1)
                    && valid_terminal(proposal, &status, &reason, revision.as_deref()))
        {
            return Err("Damaged or mismatched local copy attempt".into());
        }
        let id = &proposal.id;
        Ok((
            LocalCopyReceipt {
                operation_id: id.clone(),
                attempt_id: format!("{id}-1"),
                receipt_id: format!("{id}-1-terminal"),
                intent_digest: digest,
                sequence,
                source_revision,
                undo_eligible: undo_eligible(&status, &reason),
                reason,
                status,
                source: proposal.source.clone(),
                destination: proposal.destination.clone(),
                revision,
            },
            ack == 1,
        ))
    }

    pub(in crate::local_copy) fn recover(&mut self) -> Result<Option<LocalCopyReceipt>, String> {
        if self.proposal.accepted == 0 {
            return Ok(None);
        }
        let receipt = self.attempt()?;
        if receipt.status == "accepted" {
            return self.finish("needsReview", "interrupted", None).map(Some);
        }
        Ok(Some(receipt))
    }

    pub(in crate::local_copy) fn acknowledge_ticket(
        profile: &Path,
        shared: Option<&catalog::Shared>,
        request: &Acknowledge,
    ) -> Result<(), String> {
        // A listener can project the receipt before its writer releases .busy.
        // Only ACK tolerates brief contention. Keep the file scope checks
        // outside the write lock and validate the history once, inside it.
        let mut job =
            Self::claim_with_timeout(profile, &request.operation_id, Duration::from_secs(1))?;
        if let Some(shared) = shared {
            shared.attach(&job.db)?;
            job.changes = Some(shared.changes.clone());
        }
        job.acknowledge(request)
    }

    // Keep the original receipt after ACK. A second submission must still
    // replay verbatim, and a duplicate ACK must not append another event.
    pub(super) fn acknowledge(&mut self, request: &Acknowledge) -> Result<(), String> {
        let Attempt {
            tx,
            receipt: saved,
            acknowledged,
            changes,
        } = self.begin_attempt(TransactionBehavior::Immediate)?;
        if saved.sequence != 2
            || saved.operation_id != request.operation_id
            || saved.receipt_id != request.receipt_id
            || saved.intent_digest != request.intent_digest
            || saved.sequence != request.sequence
        {
            return Err("Acknowledgement does not identify a terminal receipt".into());
        }
        if acknowledged {
            return tx.commit().map_err(storage_error);
        }
        let changed = tx.execute(
            "UPDATE copy_attempt SET acknowledged=1 WHERE sequence=2 AND intent_digest=?1 AND acknowledged=0",
            [&saved.intent_digest],
        ).map_err(storage_error)?;
        if changed != 1 {
            return Err("Local copy receipt changed during acknowledgement".into());
        }
        if changes.is_some() {
            catalog::append(
                &tx,
                &saved.operation_id,
                &saved.intent_digest,
                "acknowledged",
                None,
            )?;
        }
        catalog::commit(tx, changes)
    }

    pub(in crate::local_copy) fn finish(
        &mut self,
        status: &str,
        reason: &str,
        revision: Option<String>,
    ) -> Result<LocalCopyReceipt, String> {
        if self.proposal.accepted != 1
            || !valid_terminal(&self.proposal, status, reason, revision.as_deref())
        {
            return Err("Invalid local copy outcome".into());
        }
        #[cfg(feature = "local-copy-pilot")]
        if status == "completed" {
            if let Some(fixture) = crate::local_copy::FIXTURE.get() {
                crate::local_copy::hold_for_test(
                    fixture,
                    &self.proposal.id,
                    "hold-before-receipt",
                    "receipt.ready",
                )?;
            }
        }
        let Attempt {
            tx,
            receipt,
            changes,
            ..
        } = self.begin_attempt(TransactionBehavior::Immediate)?;
        // Only successful outcomes carry a revision. Keep the reservation
        // and withhold Undo if the proof changed after the last rename.
        let (status, reason, revision) = match revision {
            Some(ref stamp) if self.confirm_publication(&tx, &receipt, stamp).is_err() => {
                ("needsReview", "ownershipUncertain", None)
            }
            _ => (status, reason, revision),
        };
        let receipt = Self::settle(&tx, receipt, status, reason, revision, changes.is_some())?;
        catalog::commit(tx, changes)?;
        Ok(receipt)
    }

    pub(super) fn settle(
        tx: &Transaction<'_>,
        mut receipt: LocalCopyReceipt,
        status: &str,
        reason: &str,
        revision: Option<String>,
        indexed: bool,
    ) -> Result<LocalCopyReceipt, String> {
        let digest = &receipt.intent_digest;
        let terminal_checksum = checksum(&[
            digest,
            status,
            reason,
            revision.as_deref().unwrap_or_default(),
        ]);
        let changed = tx
            .execute(
                "UPDATE copy_attempt SET status=?1, revision=?2, checksum=?3, reason=?6, sequence=2
                 WHERE intent_digest=?4 AND status='accepted' AND sequence=1 AND checksum=?5",
                params![
                    status,
                    revision,
                    terminal_checksum,
                    digest,
                    checksum(&[digest, "accepted", "", ""]),
                    reason
                ],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Local copy attempt already settled or changed".into());
        }
        receipt.status = status.into();
        receipt.sequence = 2;
        receipt.reason = reason.into();
        receipt.undo_eligible = undo_eligible(status, reason);
        receipt.revision = revision;
        if indexed {
            catalog::append(tx, &receipt.operation_id, digest, status, Some(&receipt))?;
        }
        Ok(receipt)
    }
}

fn valid_terminal(proposal: &Proposal, status: &str, reason: &str, revision: Option<&str>) -> bool {
    match (status, reason) {
        ("completed", "folderCreated") => {
            revision.is_some_and(|stamp| proposal.matches_creation(stamp))
        }
        ("completed", "published") if proposal.action == Action::Copy => {
            revision.is_some_and(|stamp| !stamp.trim().is_empty())
        }
        ("completed", "verifiedMove") if proposal.action == Action::VerifiedMove => {
            proposal.selection.as_ref().is_some_and(|s| {
                revision.is_some_and(|stamp| {
                    crate::local_copy::verified_move::matches_publication(&s.revision, stamp)
                })
            })
        }
        ("completed", "moved") if proposal.action == Action::Rename => {
            proposal.selection.as_ref().is_some_and(|s| {
                revision
                    .is_some_and(|stamp| crate::local_copy::history::same_move(&s.revision, stamp))
            })
        }
        ("failed", "destinationExists" | "cancelledBeforeStart")
        | ("needsReview", "interrupted" | "ownershipUncertain" | "inspectionFailed") => {
            revision.is_none()
        }
        _ => false,
    }
}
