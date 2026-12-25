//! One proposal per queue GUID. The service holds the same .busy lease as
//! TransferQueueStore from before opening the ticket through receipt commit.
//! No transaction spans the copy. An accepted attempt without a terminal
//! record after the owner dies is ambiguous, even when the target is absent.

use super::{Acknowledge, LocalCopyReceipt, LocalCopySnapshot};
use rusqlite::{params, Connection, OpenFlags};
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
};

fn storage_error(error: rusqlite::Error) -> String {
    format!("Local copy queue: {error}")
}

fn checksum(fields: &[&str]) -> String {
    sha256_bytes(fields.join("\0").as_bytes())
}

fn reparse(metadata: &fs::Metadata) -> bool {
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

fn lease(path: &Path) -> Result<File, String> {
    // Leave the empty file in place. Ownership comes from the open handle,
    // never from whether the previous holder had time to remove the file.
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .share_mode(0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot claim local copy: {e}"))?;
    let meta = file.metadata().map_err(|e| e.to_string())?;
    if !meta.is_file() || reparse(&meta) || meta.len() != 0 {
        return Err("Invalid local copy lease".into());
    }
    Ok(file)
}

struct Proposal {
    id: String,
    source: String,
    destination: String,
    checksum: String,
    accepted: i64,
}

impl Proposal {
    fn read(db: &Connection, operation_id: &str) -> Result<Self, String> {
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(storage_error)?;
        if version != 4 {
            return Err("Expected a version 4 local copy proposal".into());
        }
        // Version four has exactly one proposal. The presence of the attempt
        // and the acceptance flag must agree, even after interrupted writes.
        let has_attempt: i64 = db
            .query_one(
                "SELECT count(*) FROM sqlite_schema
                 WHERE type='table' AND name='copy_attempt'",
                [],
                |row| row.get(0),
            )
            .map_err(storage_error)?;
        let proposal = db
            .query_one(
                "SELECT id, source, destination, checksum, accepted FROM proposal",
                [],
                |row| {
                    Ok(Self {
                        id: row.get(0)?,
                        source: row.get(1)?,
                        destination: row.get(2)?,
                        checksum: row.get(3)?,
                        accepted: row.get(4)?,
                    })
                },
            )
            .map_err(storage_error)?;
        if proposal.id != operation_id
            || proposal.source.contains('\0')
            || proposal.destination.contains('\0')
            || proposal.accepted != has_attempt
            || proposal.checksum
                != checksum(&[operation_id, &proposal.source, &proposal.destination])
        {
            return Err("Damaged or mismatched local copy proposal".into());
        }
        Ok(proposal)
    }
}

pub(super) struct Job {
    db: Connection,
    proposal: Proposal,
    profile: String,
    // Drop last, after the database connection and its file handles.
    _lease: File,
}

impl Job {
    fn ticket_path(profile: &Path, operation_id: &str) -> Result<PathBuf, String> {
        if operation_id.len() != 32
            || !operation_id
                .bytes()
                .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
            || !profile.is_absolute()
        {
            return Err("Invalid local copy identity".into());
        }
        let folder = profile.join("transfer-queue");
        let meta = fs::symlink_metadata(&folder).map_err(|e| e.to_string())?;
        if !meta.is_dir() || reparse(&meta) {
            return Err("Invalid local copy queue directory".into());
        }
        let prefix = folder.join(operation_id);
        let path = prefix.with_extension("queue");
        let meta = fs::symlink_metadata(&path).map_err(|e| e.to_string())?;
        if !meta.is_file() || reparse(&meta) {
            return Err("Invalid local copy queue file".into());
        }
        Ok(path)
    }

    // A single SQLite read transaction captures the complete one-ticket page
    // and its watermark. No claim, recovery, or ACK on this path. The epoch
    // identifies a service lifetime, never an ordering across restarts.
    pub(super) fn snapshot(
        profile: &Path,
        operation_id: &str,
        epoch: &str,
    ) -> Result<LocalCopySnapshot, String> {
        let mut db = Connection::open_with_flags(
            Self::ticket_path(profile, operation_id)?,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF;")
            .map_err(storage_error)?;
        let tx = db.transaction().map_err(storage_error)?;
        let proposal = Proposal::read(&tx, operation_id)?;
        let mut snapshot = LocalCopySnapshot {
            operation_id: operation_id.into(),
            epoch: epoch.into(),
            high_water: 0,
            state: "proposed".into(),
            receipt_count: 0,
            receipt: None,
            acknowledged: false,
        };
        if proposal.accepted == 1 {
            let (attempt, acknowledged) = Self::read_attempt(
                &tx,
                profile.to_str().ok_or("Invalid profile path")?,
                &proposal,
            )?;
            snapshot.high_water = attempt.sequence + i64::from(acknowledged);
            snapshot.acknowledged = acknowledged;
            snapshot.state = attempt.status.clone();
            if attempt.sequence == 2 {
                snapshot.receipt_count = 1;
                snapshot.receipt = Some(attempt);
            }
        }
        tx.commit().map_err(storage_error)?;
        Ok(snapshot)
    }

    pub(super) fn claim(profile: &Path, operation_id: &str) -> Result<Self, String> {
        let path = Self::ticket_path(profile, operation_id)?;
        let lease = lease(&path.with_extension("busy"))?;
        let db = Connection::open_with_flags(
            path,
            OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;")
            .map_err(storage_error)?;
        let proposal = Proposal::read(&db, operation_id)?;
        Ok(Self {
            db,
            proposal,
            profile: profile.to_str().ok_or("Invalid profile path")?.into(),
            _lease: lease,
        })
    }

    pub(super) fn matches(&self, source: &str, destination: &str) -> Result<(), String> {
        if self.proposal.source != source || self.proposal.destination != destination {
            return Err("This operation ID belongs to a different local copy".into());
        }
        Ok(())
    }

    fn intent(profile: &str, proposal: &Proposal, source_revision: &str) -> String {
        checksum(&[
            "local-copy-v1:create-only:staged:flush",
            profile,
            &proposal.checksum,
            source_revision,
        ])
    }

    pub(super) fn accept(&mut self, source_revision: &str) -> Result<(), String> {
        if self.proposal.accepted != 0 || source_revision.is_empty() {
            return Err("Cannot accept this local copy".into());
        }
        let digest = Self::intent(&self.profile, &self.proposal, source_revision);
        let tx = self.db.transaction().map_err(storage_error)?;
        // Deliberately no IF NOT EXISTS. A leftover attempt cannot be
        // silently re-admitted, even if the proposal flag was damaged.
        tx.execute_batch(
            "CREATE TABLE copy_attempt (
                source_revision TEXT NOT NULL, intent_digest TEXT PRIMARY KEY,
                status TEXT NOT NULL, reason TEXT NOT NULL, revision TEXT, checksum TEXT NOT NULL,
                sequence INTEGER NOT NULL, acknowledged INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE copy_stage (
                intent_digest TEXT PRIMARY KEY, path TEXT NOT NULL, file_id TEXT NOT NULL
            );",
        )
        .map_err(storage_error)?;
        let changed = tx
            .execute(
                "UPDATE proposal SET accepted=1
                 WHERE accepted=0 AND id=?1 AND source=?2 AND destination=?3 AND checksum=?4",
                params![
                    self.proposal.id,
                    self.proposal.source,
                    self.proposal.destination,
                    self.proposal.checksum
                ],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Local copy proposal changed before acceptance".into());
        }
        let inserted = tx
            .execute(
                "INSERT INTO copy_attempt VALUES (?1, ?2, 'accepted', '', NULL, ?3, 1, 0)",
                params![
                    source_revision,
                    digest,
                    checksum(&[&digest, "accepted", "", ""])
                ],
            )
            .map_err(storage_error)?;
        if inserted != 1 {
            return Err("Could not persist local copy acceptance".into());
        }
        tx.commit().map_err(storage_error)?;
        self.proposal.accepted = 1;
        Ok(())
    }

    // Retain the staging identity even if the worker later retires its own
    // journal. This is evidence for review, never permission to remove a file.
    pub(super) fn record_stage(&self, path: &Path, identity: &str) -> Result<(), String> {
        let changed = self
            .db
            .execute(
                "INSERT INTO copy_stage
             SELECT intent_digest, ?1, ?2 FROM copy_attempt WHERE status='accepted' AND sequence=1",
                params![path.to_str().ok_or("Invalid staging path")?, identity],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Cannot bind the stage to a live copy".into());
        }
        Ok(())
    }

    fn attempt(&self) -> Result<LocalCopyReceipt, String> {
        Self::read_attempt(&self.db, &self.profile, &self.proposal).map(|(attempt, _)| attempt)
    }

    fn read_attempt(
        db: &Connection,
        profile: &str,
        proposal: &Proposal,
    ) -> Result<(LocalCopyReceipt, bool), String> {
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
                    && valid_terminal(&status, &reason, revision.as_deref()))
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
                undo_eligible: status == "completed",
                reason,
                status,
                source: proposal.source.clone(),
                destination: proposal.destination.clone(),
                revision,
            },
            ack == 1,
        ))
    }

    pub(super) fn recover(&mut self) -> Result<Option<LocalCopyReceipt>, String> {
        if self.proposal.accepted == 0 {
            return Ok(None);
        }
        let receipt = self.attempt()?;
        if receipt.status == "accepted" {
            return self.finish("needsReview", "interrupted", None).map(Some);
        }
        Ok(Some(receipt))
    }

    // One terminal item is a complete page for this pilot. Retain its key and
    // contents even after ACK. A second submission must still replay verbatim.
    pub(super) fn acknowledge(&self, request: &Acknowledge) -> Result<(), String> {
        let saved = self.attempt()?;
        if saved.sequence != 2
            || saved.operation_id != request.operation_id
            || saved.receipt_id != request.receipt_id
            || saved.intent_digest != request.intent_digest
            || saved.sequence != request.sequence
        {
            return Err("Acknowledgement does not identify a terminal receipt".into());
        }
        self.db.execute(
            "UPDATE copy_attempt SET acknowledged=1 WHERE sequence=2 AND intent_digest=?1 AND acknowledged=0",
            [&saved.intent_digest],
        ).map_err(storage_error)?;
        Ok(())
    }

    pub(super) fn finish(
        &mut self,
        status: &str,
        reason: &str,
        revision: Option<String>,
    ) -> Result<LocalCopyReceipt, String> {
        if self.proposal.accepted != 1 || !valid_terminal(status, reason, revision.as_deref()) {
            return Err("Invalid local copy outcome".into());
        }
        let mut receipt = self.attempt()?;
        let digest = &receipt.intent_digest;
        let terminal_checksum = checksum(&[
            digest,
            status,
            reason,
            revision.as_deref().unwrap_or_default(),
        ]);
        // The single autocommitted UPDATE is the terminal durability boundary.
        let changed = self
            .db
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
        receipt.undo_eligible = status == "completed";
        receipt.revision = revision;
        Ok(receipt)
    }
}

fn valid_terminal(status: &str, reason: &str, revision: Option<&str>) -> bool {
    match (status, reason) {
        ("completed", "published") => revision.is_some_and(|stamp| !stamp.trim().is_empty()),
        ("failed", "destinationExists")
        | ("needsReview", "interrupted" | "ownershipUncertain" | "inspectionFailed") => {
            revision.is_none()
        }
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "1234567890abcdef1234567890abcdef";

    fn with_proposal(test: impl FnOnce(&Path)) {
        let root = std::env::temp_dir().join(format!(
            "sumafile-receipt-{}-{:?}-{}",
            std::process::id(),
            std::thread::current().id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir(&root).unwrap();
        let folder = root.join("transfer-queue");
        fs::create_dir(&folder).unwrap();
        let db = Connection::open(folder.join(format!("{ID}.queue"))).unwrap();
        db.execute_batch(
            "PRAGMA user_version=4;
             CREATE TABLE proposal(id TEXT PRIMARY KEY, source TEXT, destination TEXT,
                 checksum TEXT, accepted INTEGER DEFAULT 0);",
        )
        .unwrap();
        db.execute(
            "INSERT INTO proposal VALUES (?1, 'src', 'dst', ?2, 0)",
            params![ID, checksum(&[ID, "src", "dst"])],
        )
        .unwrap();
        drop(db);
        test(&root);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn one_claim_and_one_immutable_outcome() {
        with_proposal(|root| {
            let mut job = Job::claim(root, ID).unwrap();
            let snapshot = || Job::snapshot(root, ID, "same-session").unwrap();
            assert_eq!(snapshot().high_water, 0);
            assert!(Job::claim(root, ID).is_err());
            assert!(job.recover().unwrap().is_none());
            assert!(job.matches("src", "another").is_err());
            job.accept("before").unwrap();
            assert_eq!(snapshot().high_water, 1);
            assert_eq!(snapshot().receipt, None);
            assert!(job.finish("completed", "published", None).is_err());
            let receipt = job
                .finish("completed", "published", Some("after".into()))
                .unwrap();
            assert!(job.finish("failed", "destinationExists", None).is_err());
            let mut ack = Acknowledge {
                operation_id: ID.into(),
                receipt_id: receipt.receipt_id.clone(),
                intent_digest: receipt.intent_digest.clone(),
                sequence: 1,
            };
            assert!(job.acknowledge(&ack).is_err());
            assert_eq!(snapshot().high_water, 2);
            assert_eq!(snapshot().receipt.as_ref(), Some(&receipt));
            ack.sequence = 2;
            job.acknowledge(&ack).unwrap();
            job.acknowledge(&ack).unwrap();
            assert_eq!(snapshot().high_water, 3);
            assert!(snapshot().acknowledged);
            drop(job);
            let mut job = Job::claim(root, ID).unwrap();
            assert_eq!(job.recover().unwrap().as_ref(), Some(&receipt));
            assert!(job.accept("before").is_err());
            job.db
                .execute("UPDATE copy_attempt SET revision='other'", [])
                .unwrap();
            assert!(job.recover().is_err());
        });
    }

    #[test]
    fn abandoned_attempt_keeps_its_identity_without_an_undo_revision() {
        with_proposal(|root| {
            Job::claim(root, ID).unwrap().accept("before").unwrap();
            let receipt = Job::claim(root, ID).unwrap().recover().unwrap().unwrap();
            assert_eq!(receipt.status, "needsReview");
            assert_eq!(receipt.revision, None);
            let mut job = Job::claim(root, ID).unwrap();
            assert_eq!(job.recover().unwrap(), Some(receipt));
            job.db.execute("DELETE FROM copy_attempt", []).unwrap();
            drop(job);
            let mut job = Job::claim(root, ID).unwrap();
            assert!(job.recover().is_err());
            assert!(job.accept("before").is_err());
        });
    }

    #[test]
    fn a_failed_acceptance_cannot_leave_a_runnable_attempt() {
        with_proposal(|root| {
            let mut job = Job::claim(root, ID).unwrap();
            job.db
                .execute("UPDATE proposal SET destination='other'", [])
                .unwrap();
            assert!(job.accept("before").is_err());
            assert_eq!(
                job.db
                    .query_one("SELECT accepted FROM proposal", [], |row| row
                        .get::<_, i64>(0))
                    .unwrap(),
                0
            );
            drop(job);
            assert!(Job::claim(root, ID).is_err());
        });
    }
}
