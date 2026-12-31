//! The ticket and catalog must agree before a worker starts. Read other
//! tickets outside the write lock, then verify that the set did not change.
//! Never hold a transaction across filesystem work or an IPC round trip.
use super::{checksum, storage_error, swap, Action, Job, PendingCopies, Proposal, Reviewed};
use crate::local_copy::{catalog, scope, transaction, LocalCopyReceipt};
use rusqlite::{params, Transaction, TransactionBehavior};
use std::path::Path;

impl Job {
    pub(super) fn intent(profile: &str, proposal: &Proposal, source_revision: &str) -> String {
        checksum(&[
            match proposal.action {
                Action::CreateFolder(kind) => kind.intent_tag(),
                Action::VerifiedMove => "local-move-v2:create-only:staged:retain",
                Action::Rename => "local-move-v1:create-only:rename",
                Action::Copy if matches!(proposal.reviewed, Some(Reviewed::Replace(_))) => {
                    "local-replace-v1:retain:staged:flush"
                }
                Action::Copy => "local-copy-v1:create-only:staged:flush",
            },
            profile,
            &proposal.checksum,
            source_revision,
        ])
    }

    pub(super) fn accept_intent(
        &mut self,
        source_revision: &str,
        skip: Option<(&str, &str)>,
    ) -> Result<Option<LocalCopyReceipt>, String> {
        if scope::private_leaf(&self.proposal.source)
            || scope::private_leaf(&self.proposal.destination)
        {
            return Err("Reserved pilot transfer name".into());
        }
        if self.proposal.accepted != 0
            || source_revision.is_empty()
            || self
                .proposal
                .selection
                .as_ref()
                .is_some_and(|s| s.revision != source_revision)
        {
            return Err("Cannot accept this local copy".into());
        }
        let digest = Self::intent(&self.profile, &self.proposal, source_revision);
        let mutation = self.proposal.mutation(source_revision);
        if mutation.is_some() && self.changes.is_none() {
            return Err("A move or replacement requires a shared catalog".into());
        }
        let pending = mutation
            .map(|change| {
                PendingCopies::capture(
                    &self.db,
                    "catalog",
                    Path::new(&self.profile),
                    change.revision(),
                )
            })
            .transpose()?;
        let tx = transaction::ticket(
            &self.db,
            TransactionBehavior::Immediate,
            self.changes.is_some(),
        )?;
        // Re-read the guard as well as the paths and digest under the write
        // lock. A valid ordinary and guarded ticket share the same intent.
        if Proposal::read(&tx, &self.proposal.id)? != self.proposal {
            return Err("Local copy proposal changed before acceptance".into());
        }
        if let Some(pending) = pending {
            pending.verify(&tx, "catalog")?;
        }
        if matches!(mutation, Some(catalog::Mutation::Staged(..))) {
            swap::create(&tx)?;
        }
        if self.changes.is_some() {
            catalog::accept_transfer(
                &tx,
                &self.proposal.id,
                &digest,
                &self.proposal.destination,
                mutation,
            )?;
        }
        insert_attempt(&tx, &self.proposal, source_revision, &digest)?;
        let outcome = skip
            .map(|(command, version)| {
                settle_skip(&tx, &self.profile, &self.proposal, command, version)
            })
            .transpose()?;
        catalog::commit(tx, self.changes.as_ref())?;
        self.proposal.accepted = 1;
        self.proposal.skip_only = None;
        if outcome.is_none() {
            self.publication = Some(super::publication::Publication::new(digest));
        }
        Ok(outcome)
    }
}

fn insert_attempt(
    tx: &Transaction<'_>,
    proposal: &Proposal,
    source_revision: &str,
    digest: &str,
) -> Result<(), String> {
    // Deliberately no IF NOT EXISTS. A leftover attempt cannot be
    // silently re-admitted, even if the proposal flag was damaged.
    // Each table holds at most one record. Use its digest as the storage
    // key to avoid a separate index page per table on every small copy.
    // Existing tickets are read by column and need no conversion.
    tx.execute_batch(
        "CREATE TABLE copy_attempt (
            source_revision TEXT NOT NULL, intent_digest TEXT PRIMARY KEY,
            status TEXT NOT NULL, reason TEXT NOT NULL, revision TEXT, checksum TEXT NOT NULL,
            sequence INTEGER NOT NULL, acknowledged INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;
        CREATE TABLE copy_stage (
            intent_digest TEXT PRIMARY KEY, path TEXT NOT NULL, file_id TEXT NOT NULL
        ) WITHOUT ROWID;",
    )
    .map_err(storage_error)?;
    proposal.mark_accepted(tx)?;
    let inserted = tx
        .execute(
            "INSERT INTO copy_attempt VALUES (?1, ?2, 'accepted', '', NULL, ?3, 1, 0)",
            params![
                source_revision,
                digest,
                checksum(&[digest, "accepted", "", ""])
            ],
        )
        .map_err(storage_error)?;
    if inserted != 1 {
        return Err("Could not persist local copy acceptance".into());
    }
    Ok(())
}

// Skip performs no file I/O. Its decision, acceptance and terminal outcome
// commit together so a crash cannot leave a runnable copy.
fn settle_skip(
    tx: &Transaction<'_>,
    profile: &str,
    proposal: &Proposal,
    command: &str,
    version: &str,
) -> Result<LocalCopyReceipt, String> {
    let inserted = tx
        .execute(
            "INSERT INTO catalog.skips SELECT ?1,?2,?3 WHERE NOT EXISTS(
             SELECT 1 FROM catalog.used_commands WHERE id=?1)",
            params![command, proposal.id, version],
        )
        .map_err(storage_error)?;
    if inserted != 1 {
        return Err("Conflicting command ID".into());
    }
    let (receipt, _) = Job::read_attempt(tx, profile, proposal)?;
    Job::settle(tx, receipt, "failed", "destinationExists", None, true)
}
