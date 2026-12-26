//! One proposal per queue GUID. The service holds the same .busy lease as
//! TransferQueueStore from before opening the ticket through receipt commit.
//! No transaction spans the copy. An accepted attempt without a terminal
//! record after the owner dies is ambiguous, even when the target is absent.

use super::{catalog, Acknowledge, LocalCopyReceipt, LocalCopySnapshot};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, TransactionBehavior};
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::ERROR_SHARING_VIOLATION;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
};

mod move_claims;
mod swap;
pub(super) use move_claims::PendingCopies;
pub(super) use swap::Swap;

fn storage_error(error: rusqlite::Error) -> String {
    format!("Local copy queue: {error}")
}

fn checksum(fields: &[&str]) -> String {
    sha256_bytes(fields.join("\0").as_bytes())
}

fn reparse(metadata: &fs::Metadata) -> bool {
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

fn lease(path: &Path, timeout: Duration, create: bool) -> Result<File, String> {
    // Leave the empty file in place. Ownership comes from the open handle,
    // never from whether the previous holder had time to remove the file.
    let mut options = OpenOptions::new();
    options
        .read(true)
        .write(true)
        .create(create)
        .truncate(false)
        .share_mode(0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    let deadline = Instant::now() + timeout;
    let file = loop {
        match options.open(path) {
            Ok(file) => break file,
            Err(e)
                if e.raw_os_error() == Some(ERROR_SHARING_VIOLATION as i32)
                    && Instant::now() < deadline =>
            {
                std::thread::sleep(Duration::from_millis(10));
            }
            Err(e) => return Err(format!("Cannot claim local copy: {e}")),
        }
    };
    let meta = file.metadata().map_err(|e| e.to_string())?;
    if !meta.is_file() || reparse(&meta) || meta.len() != 0 {
        return Err("Invalid local copy lease".into());
    }
    Ok(file)
}

#[derive(PartialEq)]
struct Proposal {
    id: String,
    source: String,
    destination: String,
    // Always the underlying operation checksum, including while a v6 choice
    // protects the on-disk proposal. Receipt identities never change.
    checksum: String,
    accepted: i64,
    // Unlike a temporary skip choice the operation stays distinct through
    // acceptance, recovery, projection and every history action.
    action: Action,
    reviewed: Option<Reviewed>,
    selection: Option<Selection>,
    skip_only: Option<SkipChoice>,
}

#[derive(PartialEq)]
enum Action {
    Copy,
    Rename,
    VerifiedMove,
    CreateFolder,
}

#[derive(PartialEq)]
enum Reviewed {
    KeepBoth(String),
    Replace(String),
}

impl Reviewed {
    fn revision(&self) -> &str {
        match self {
            Self::KeepBoth(r) | Self::Replace(r) => r,
        }
    }

    fn tag(&self) -> &'static str {
        match self {
            Self::KeepBoth(_) => "keep-both-v1",
            Self::Replace(_) => "replace-proposal-v1",
        }
    }
}

#[derive(PartialEq)]
struct Selection {
    from: String,
    to: String,
    revision: String,
}

#[derive(PartialEq)]
struct SkipChoice {
    command: String,
    version: String,
    layout: i64,
}

impl SkipChoice {
    fn read(db: &Connection) -> Result<Self, String> {
        // query_one rejects both a missing choice and multiple choices.
        let choice = db
            .query_one(
                "SELECT command,version,layout FROM main.skip_choice",
                [],
                |row| {
                    Ok(Self {
                        command: row.get(0)?,
                        version: row.get(1)?,
                        layout: row.get(2)?,
                    })
                },
            )
            .map_err(storage_error)?;
        if !catalog::valid_id(&choice.command)
            || choice.version.len() != 64
            || !choice
                .version
                .bytes()
                .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
            || !matches!(choice.layout, 4 | 5)
        {
            return Err("Invalid skip-only choice".into());
        }
        Ok(choice)
    }

    fn wrap(&self, digest: &str) -> String {
        checksum(&[
            "skip-only-v1",
            digest,
            &self.command,
            &self.version,
            &self.layout.to_string(),
        ])
    }
}

impl Proposal {
    fn read(db: &Connection, operation_id: &str) -> Result<Self, String> {
        let proposal = Self::identity(db, operation_id)?;
        // The acceptance flag and attempt table must agree after recovery.
        let has_attempt: i64 = db
            .query_one(
                "SELECT count(*) FROM sqlite_schema
                 WHERE type='table' AND name='copy_attempt'",
                [],
                |row| row.get(0),
            )
            .map_err(storage_error)?;
        if proposal.accepted != has_attempt {
            return Err("Damaged or mismatched local copy proposal".into());
        }
        Ok(proposal)
    }

    fn identity(db: &Connection, operation_id: &str) -> Result<Self, String> {
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(storage_error)?;
        let guarded: bool = db
            .query_one(
                "SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type='table' AND name='skip_choice')",
                [],
                |row| row.get(0),
            )
            .map_err(storage_error)?;
        if guarded != (version == 6) {
            return Err("Mismatched skip-only proposal".into());
        }
        let choice = guarded.then(|| SkipChoice::read(db)).transpose()?;
        let layout = choice.as_ref().map_or(version, |choice| choice.layout);
        Self::read_layout(db, operation_id, layout, choice)
    }

    fn read_layout(
        db: &Connection,
        operation_id: &str,
        layout: i64,
        choice: Option<SkipChoice>,
    ) -> Result<Self, String> {
        let fields = match layout {
            4 => "SELECT id,source,destination,checksum,accepted FROM proposal",
            5 | 7 | 10 | 11 => "SELECT id,source,destination,checksum,accepted,source_parent,destination_parent,selected_revision FROM proposal",
            8 | 9 => "SELECT id,source,destination,checksum,accepted,source_parent,destination_parent,selected_revision,existing_revision FROM proposal",
            _ => return Err("Unsupported local copy proposal layout".into()),
        };
        let mut proposal = db
            .query_one(fields, [], |row| {
                Ok(Self {
                    id: row.get(0)?,
                    source: row.get(1)?,
                    destination: row.get(2)?,
                    checksum: row.get(3)?,
                    accepted: row.get(4)?,
                    action: match layout {
                        7 => Action::Rename,
                        10 => Action::VerifiedMove,
                        11 => Action::CreateFolder,
                        _ => Action::Copy,
                    },
                    reviewed: match layout {
                        8 => Some(Reviewed::KeepBoth(row.get(8)?)),
                        9 => Some(Reviewed::Replace(row.get(8)?)),
                        _ => None,
                    },
                    skip_only: choice,
                    selection: if matches!(layout, 5 | 7..=11) {
                        Some(Selection {
                            from: row.get(5)?,
                            to: row.get(6)?,
                            revision: row.get(7)?,
                        })
                    } else {
                        None
                    },
                })
            })
            .map_err(storage_error)?;
        let mut fields = vec![operation_id, &proposal.source, &proposal.destination];
        match proposal.action {
            Action::Copy => (),
            Action::Rename => fields.insert(0, "move-proposal-v1"),
            Action::VerifiedMove => fields.insert(0, "verified-move-proposal-v1"),
            Action::CreateFolder => fields.insert(0, "folder-proposal-v1"),
        }
        if let Some(selected) = &proposal.selection {
            fields.extend([
                selected.from.as_str(),
                selected.to.as_str(),
                selected.revision.as_str(),
            ]);
        }
        if let Some(existing) = &proposal.reviewed {
            fields.insert(0, existing.tag());
            fields.push(existing.revision());
        }
        let digest = checksum(&fields);
        if proposal.id != operation_id
            || fields
                .iter()
                .any(|field| field.is_empty() || field.contains('\0'))
            || !matches!(proposal.accepted, 0 | 1)
            || match &proposal.skip_only {
                Some(choice) => proposal.accepted != 0 || proposal.checksum != choice.wrap(&digest),
                None => proposal.checksum != digest,
            }
        {
            return Err("Damaged or mismatched local copy proposal".into());
        }
        proposal.checksum = digest;
        Ok(proposal)
    }

    fn require_copy(&self, skip: Option<(&str, &str)>) -> Result<(), String> {
        if self.action != Action::Copy {
            return Err("This ticket cannot authorize a copy or skip".into());
        }
        if self.reviewed.is_some() && skip.is_some() {
            return Err("A reviewed transfer cannot authorize a skip".into());
        }
        if let Some(choice) = &self.skip_only {
            if skip != Some((choice.command.as_str(), choice.version.as_str())) {
                return Err("Only the reviewed skip is permitted for this proposal".into());
            }
        }
        Ok(())
    }

    // SQLite may have spilled the accepted row but not page 1 (the schema)
    // when the writer died. Only the immutable journal probe can see that
    // mixed state. It has no authority to accept, submit or return a receipt.
    fn journal_identity(db: &Connection, id: &str) -> Result<(Self, bool), String> {
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(storage_error)?;
        if version == 6 {
            let accepted: i64 = db
                .query_one("SELECT accepted FROM proposal", [], |row| row.get(0))
                .map_err(storage_error)?;
            if accepted == 1 {
                let columns: i64 = db
                    .query_one(
                        "SELECT count(*) FROM pragma_table_info('proposal')",
                        [],
                        |row| row.get(0),
                    )
                    .map_err(storage_error)?;
                let layout = match columns {
                    5 => 4,
                    8 => 5,
                    _ => return Err("Invalid skip-only journal layout".into()),
                };
                return Ok((Self::read_layout(db, id, layout, None)?, true));
            }
        }
        Ok((Self::identity(db, id)?, version == 6))
    }

    // Convert a reviewed skip to the ordinary receipt layout only inside
    // the same transaction that records its command and terminal result.
    // Failure at any later step restores the guard with the proposal.
    fn mark_accepted(&self, tx: &rusqlite::Transaction<'_>) -> Result<(), String> {
        let stored = match &self.skip_only {
            Some(choice) => choice.wrap(&self.checksum),
            None => self.checksum.clone(),
        };
        let changed = tx
            .execute(
                "UPDATE proposal SET accepted=1, checksum=?4
                 WHERE accepted=0 AND id=?1 AND source=?2 AND destination=?3 AND checksum=?5",
                params![
                    self.id,
                    self.source,
                    self.destination,
                    self.checksum,
                    stored
                ],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Local copy proposal changed before acceptance".into());
        }
        if let Some(choice) = &self.skip_only {
            tx.execute_batch("DROP TABLE main.skip_choice;")
                .map_err(storage_error)?;
            tx.pragma_update(None, "user_version", choice.layout)
                .map_err(storage_error)?;
        }
        Ok(())
    }

    fn check_scope(&self, profile: &Path) -> Result<(), String> {
        let root = profile.parent().ok_or("Missing fixture root")?;
        if self.action == Action::CreateFolder {
            // Opening a proposal for replay or recovery also requires the
            // enrolled folder reader, even before an attempt exists.
            let _membership = super::membership::pin(profile, super::membership::Reader::Folder)?;
            if self
                .selection
                .as_ref()
                .is_none_or(|s| !super::folder::valid_revision(&s.revision))
            {
                return Err("Invalid selected directory revision".into());
            }
            return super::folder::validate_scope(root, &self.source, &self.destination);
        }
        if self.action == Action::VerifiedMove {
            return super::scope::validate_verified_move(root, &self.source, &self.destination);
        }
        if matches!(self.reviewed, Some(Reviewed::KeepBoth(_))) {
            return super::scope::validate_keep_both(root, &self.source, &self.destination);
        }
        if self.reviewed.is_some() {
            return super::scope::validate_replacement(root, &self.source, &self.destination);
        }
        let nested = super::validate_scope(
            root,
            &super::Submit {
                operation_id: self.id.clone(),
                source: self.source.clone(),
                destination: self.destination.clone(),
            },
        )?;
        if (nested || self.action != Action::Copy) != self.selection.is_some() {
            return Err("Wrong ticket version for this copy scope".into());
        }
        Ok(())
    }
}

pub(super) struct PinnedConflict {
    pub(super) existing: File,
    _membership: Option<File>,
}

pub(super) struct Job {
    db: Connection,
    proposal: Proposal,
    profile: String,
    changes: Option<catalog::Watermark>,
    // Drop last, after the database connection and its file handles.
    _lease: File,
}

pub(super) struct MigrationInput {
    // Stable for the life of the proposal, including further work in G2.
    binding: String,
    attempt: Option<(LocalCopyReceipt, bool)>,
}

impl MigrationInput {
    // Until publication, the ticket must also retain the original acceptance,
    // outcome and ACK. A valid but older copy of this same ticket cannot pass.
    pub(super) fn fingerprint(&self) -> Result<String, String> {
        let state =
            serde_json::to_vec(&(&self.binding, &self.attempt)).map_err(|e| e.to_string())?;
        Ok(sha256_bytes(&state))
    }
}

impl Job {
    fn ticket_path(profile: &Path, operation_id: &str) -> Result<PathBuf, String> {
        if !catalog::valid_id(operation_id) || !profile.is_absolute() {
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

    pub(super) fn existing_lease(path: &Path) -> Result<File, String> {
        let marker = lease(path, Duration::ZERO, false)?;
        super::migration::ordinary(&marker)?;
        Ok(marker)
    }

    // Startup only. A crash can leave dirty ticket pages on disk. A normal
    // read-only snapshot cannot roll them back. First identify the original
    // proposal without letting SQLite touch a foreign ticket or journal.
    pub(super) fn recover_journal(profile: &Path, id: &str) -> Result<(), String> {
        let path = Self::ticket_path(profile, id)?;
        let _lease = Self::existing_lease(&path.with_extension("busy"))?;
        let _ticket = super::migration::pin(&path)?;
        // SQLite itself must be able to retire its own journal.
        super::migration::pin(&path.with_extension("queue-journal"))?;
        let name = path
            .to_str()
            .ok_or("Invalid copy ticket path")?
            .replace('\\', "/")
            .replace('%', "%25")
            .replace('#', "%23")
            .replace('?', "%3F");
        let probe = Connection::open_with_flags(
            format!("file:/{name}?immutable=1"),
            OpenFlags::SQLITE_OPEN_READ_ONLY
                | OpenFlags::SQLITE_OPEN_URI
                | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        probe
            .execute_batch("PRAGMA trusted_schema=OFF;")
            .map_err(storage_error)?;
        let known: bool = probe.query_one(
            "SELECT NOT EXISTS(SELECT 1 FROM sqlite_schema WHERE
             type NOT IN ('table','index') OR (tbl_name NOT IN ('proposal','copy_attempt','copy_stage','skip_choice')
             AND NOT (tbl_name='replacement_steps' AND (SELECT user_version FROM pragma_user_version) IN (9,10))))",
            [], |row| row.get(0)
        ).map_err(storage_error)?;
        if !known {
            return Err("Refusing to recover an unknown queue ticket".into());
        }
        // Never interpret the pre-rollback attempt or infer a copy outcome
        // here. Only the proposal identity is invariant across every write.
        let (proposal, guarded) = Proposal::journal_identity(&probe, id)?;
        proposal.check_scope(profile)?;
        drop(probe);
        let db = Connection::open_with_flags(
            &path,
            OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;")
            .map_err(storage_error)?;
        let recovered = Proposal::read(&db, id)?;
        if recovered.checksum != proposal.checksum
            || guarded && recovered.skip_only.is_none()
            || proposal.skip_only.is_some() && recovered.skip_only != proposal.skip_only
        {
            return Err("Copy proposal changed during journal recovery".into());
        }
        // The normal startup snapshot checks the recovered ticket and the
        // attached catalog together before allowing any admission or replay.
        Ok(())
    }

    // A single SQLite read transaction captures the complete one-ticket page
    // and its watermark. No claim, recovery, or ACK on this path. The epoch
    // identifies a service lifetime, never an ordering across restarts.
    pub(super) fn snapshot(
        profile: &Path,
        operation_id: &str,
        epoch: &str,
    ) -> Result<LocalCopySnapshot, String> {
        Self::read_snapshot(profile, operation_id, epoch, None)
    }

    pub(super) fn snapshot_shared(
        profile: &Path,
        operation_id: &str,
        epoch: &str,
        shared: &catalog::Shared,
    ) -> Result<LocalCopySnapshot, String> {
        Self::read_snapshot(profile, operation_id, epoch, Some(shared))
    }

    fn read_snapshot(
        profile: &Path,
        operation_id: &str,
        epoch: &str,
        shared: Option<&catalog::Shared>,
    ) -> Result<LocalCopySnapshot, String> {
        let mut db = Connection::open_with_flags(
            Self::ticket_path(profile, operation_id)?,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF;")
            .map_err(storage_error)?;
        if let Some(shared) = shared {
            shared.attach(&db)?;
        }
        let tx = db.transaction().map_err(storage_error)?;
        let proposal = Proposal::read(&tx, operation_id)?;
        proposal.check_scope(profile)?;
        let mut snapshot = LocalCopySnapshot {
            operation_id: operation_id.into(),
            epoch: epoch.into(),
            high_water: 0,
            state: "proposed".into(),
            receipt_count: 0,
            receipt: None,
            acknowledged: false,
        };
        let attempt = Self::current_attempt(
            &tx,
            profile.to_str().ok_or("Invalid profile path")?,
            &proposal,
            shared.is_some(),
        )?;
        if let Some((attempt, acknowledged)) = attempt {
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
        Self::claim_with_timeout(profile, operation_id, Duration::ZERO)
    }

    pub(super) fn claim_for_ack(profile: &Path, operation_id: &str) -> Result<Self, String> {
        // A listener may project the committed receipt before its writer (or
        // another listener) releases .busy. Only ACK tolerates brief contention.
        Self::claim_with_timeout(profile, operation_id, Duration::from_secs(1))
    }

    fn claim_with_timeout(
        profile: &Path,
        operation_id: &str,
        timeout: Duration,
    ) -> Result<Self, String> {
        let path = Self::ticket_path(profile, operation_id)?;
        let lease = lease(&path.with_extension("busy"), timeout, true)?;
        let db = Connection::open_with_flags(
            path,
            OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(storage_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;")
            .map_err(storage_error)?;
        let proposal = Proposal::read(&db, operation_id)?;
        proposal.check_scope(profile)?;
        Ok(Self {
            db,
            proposal,
            profile: profile.to_str().ok_or("Invalid profile path")?.into(),
            changes: None,
            _lease: lease,
        })
    }

    pub(super) fn attach(&mut self, shared: &catalog::Shared) -> Result<(), String> {
        shared.attach(&self.db)?;
        let tx = self.db.transaction().map_err(storage_error)?;
        Self::current_attempt(&tx, &self.profile, &self.proposal, true)?;
        tx.commit().map_err(storage_error)?;
        self.changes = Some(shared.changes.clone());
        Ok(())
    }

    // The client removes its proposal lease on close. Check an unclaimed
    // file read-only before creating a new lease beside a legacy ticket.
    pub(super) fn for_migration(
        profile: &Path,
        id: &str,
    ) -> Result<(Self, MigrationInput), String> {
        let path = Self::ticket_path(profile, id)?;
        if !path
            .with_extension("busy")
            .try_exists()
            .map_err(|e| e.to_string())?
        {
            Self::snapshot(profile, id, "migration")?;
        }
        let job = Self::claim(profile, id)?;
        if job.nested() || job.proposal.skip_only.is_some() {
            return Err("Only version 4 tickets can migrate from a single-copy profile".into());
        }
        let mode: String = job
            .db
            .query_one("PRAGMA journal_mode", [], |r| r.get(0))
            .map_err(storage_error)?;
        let check: String = job
            .db
            .query_one("PRAGMA quick_check", [], |r| r.get(0))
            .map_err(storage_error)?;
        if mode != "delete" || check != "ok" {
            return Err("Expected a healthy rollback-journal copy ticket".into());
        }
        let attempt = Self::current_attempt(&job.db, &job.profile, &job.proposal, false)?;
        let isolated: bool = job
            .db
            .query_one(
                "SELECT (SELECT count(*) FROM sqlite_schema WHERE type='table')=1+2*?1
                AND EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='proposal')
                AND EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='copy_stage')=?1
                AND NOT EXISTS(SELECT 1 FROM sqlite_schema WHERE type IN ('trigger','view'))",
                [job.proposal.accepted],
                |r| r.get(0),
            )
            .map_err(storage_error)?;
        if !isolated {
            return Err("Expected an isolated version 4 ticket schema".into());
        }
        job.proposal.check_scope(profile)?;
        let binding = checksum(&[
            "local-copy-migration-v1",
            &job.profile,
            &job.proposal.checksum,
        ]);
        Ok((job, MigrationInput { binding, attempt }))
    }

    pub(super) fn index_for_migration(
        &mut self,
        path: &Path,
        input: &MigrationInput,
        initialize: bool,
        checkpoint: &impl Fn(&str) -> Result<(), String>,
    ) -> Result<(), String> {
        catalog::attach(&self.db, path)?;
        // BEGIN IMMEDIATE itself allocates the first page of an empty file.
        let pages: i64 = self
            .db
            .query_one("PRAGMA catalog.page_count", [], |r| r.get(0))
            .map_err(storage_error)?;
        let tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage_error)?;
        let proposal = Proposal::read(&tx, &self.proposal.id)?;
        if proposal != self.proposal {
            return Err("Copy proposal changed during migration".into());
        }
        let attempt = Self::current_attempt(&tx, &self.profile, &proposal, false)?;
        if attempt != input.attempt {
            return Err("Copy outcome changed during migration".into());
        }
        super::migration::index(
            &tx,
            &proposal.id,
            &input.binding,
            initialize && pages == 0,
            attempt.as_ref(),
        )?;
        Self::current_attempt(&tx, &self.profile, &proposal, true)?;
        checkpoint("migration-before-commit")?;
        tx.commit().map_err(storage_error)
    }

    // Both the writer and a read-only snapshot must agree with the same
    // immutable history. An ACK is the latest event but contains no receipt,
    // so comparing just its phase and digest would miss a changed outcome.
    fn current_attempt(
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
            .prepare(
                "SELECT seq,phase,digest,body,checksum FROM catalog.changes
             WHERE operation=?1 ORDER BY seq LIMIT 4",
            )
            .map_err(storage_error)?;
        let mut rows = query.query([&proposal.id]).map_err(storage_error)?;
        let mismatch = "The copy ticket disagrees with the profile index";
        if let Some((receipt, acknowledged)) = &attempt {
            if proposal.action == Action::Rename
                && matches!(receipt.status.as_str(), "accepted" | "needsReview")
            {
                catalog::verify_pending_move(db, receipt)?;
            }
            for phase in 1..=receipt.sequence + i64::from(*acknowledged) {
                let row = rows.next().map_err(storage_error)?.ok_or(mismatch)?;
                let sequence: i64 = row.get(0).map_err(storage_error)?;
                let saved_phase: i64 = row.get(1).map_err(storage_error)?;
                let digest: String = row.get(2).map_err(storage_error)?;
                let body: String = row.get(3).map_err(storage_error)?;
                let checksum: String = row.get(4).map_err(storage_error)?;
                let change =
                    super::retention::decode(sequence, &proposal.id, &digest, &body, &checksum)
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

    pub(super) fn matches(&self, source: &str, destination: &str) -> Result<(), String> {
        // A pending review never authorizes a submit, even if the occupied
        // name has disappeared since the user chose Skip.
        self.proposal.require_copy(None)?;
        if self.replacing() || self.keep_both() && self.changes.is_none() {
            return Err("An ordinary copy cannot submit this reviewed ticket".into());
        }
        if self.proposal.source != source || self.proposal.destination != destination {
            return Err("This operation ID belongs to a different local copy".into());
        }
        Ok(())
    }

    pub(super) fn matches_move(
        &self,
        source: &str,
        destination: &str,
        revision: &str,
    ) -> Result<(), String> {
        if !matches!(self.proposal.action, Action::Rename | Action::VerifiedMove)
            || self.changes.is_none()
            || self.proposal.source != source
            || self.proposal.destination != destination
            || self
                .proposal
                .selection
                .as_ref()
                .is_none_or(|s| s.revision != revision)
        {
            return Err("The selected file does not match this move".into());
        }
        Ok(())
    }

    pub(super) fn nested(&self) -> bool {
        self.proposal.selection.is_some()
    }

    pub(super) fn matches_folder(
        &self,
        source: &str,
        destination: &str,
        stamp: &str,
    ) -> Result<(), String> {
        if self.proposal.action != Action::CreateFolder
            || self.changes.is_none()
            || self.proposal.source != source
            || self.proposal.destination != destination
            || self
                .proposal
                .selection
                .as_ref()
                .is_none_or(|s| s.revision != stamp)
        {
            return Err("The selected folder does not match this creation ticket".into());
        }
        Ok(())
    }

    pub(super) fn accept_folder(&mut self, stamp: &str) -> Result<Option<File>, String> {
        if self.proposal.action != Action::CreateFolder
            || self.changes.is_none()
            || !super::folder::valid_revision(stamp)
        {
            return Err("Expected a bound folder creation ticket".into());
        }
        let membership =
            super::membership::pin(Path::new(&self.profile), super::membership::Reader::Folder)?;
        self.accept_intent(stamp, None)?;
        Ok(membership)
    }

    pub(super) fn verified_move(&self) -> bool {
        self.proposal.action == Action::VerifiedMove
    }

    pub(super) fn keep_both(&self) -> bool {
        matches!(self.proposal.reviewed, Some(Reviewed::KeepBoth(_)))
    }

    pub(super) fn operation_id(&self) -> &str {
        &self.proposal.id
    }

    pub(super) fn replacing(&self) -> bool {
        matches!(self.proposal.reviewed, Some(Reviewed::Replace(_)))
    }

    pub(super) fn existing_path(&self) -> Result<PathBuf, String> {
        let name = Path::new(&self.proposal.source)
            .file_name()
            .ok_or("Missing original file name")?;
        Ok(Path::new(&self.proposal.destination).with_file_name(name))
    }

    pub(super) fn check_parents(
        &self,
        _reservation: &super::admission::Reservation,
    ) -> Result<(), String> {
        self.revalidate_selection()
    }

    pub(super) fn revalidate_selection(&self) -> Result<(), String> {
        self.revalidate_at(Path::new(&self.proposal.source))
    }

    pub(super) fn revalidate_at(&self, owned: &Path) -> Result<(), String> {
        self.revalidate_parents()?;
        if self.nested() {
            super::scope::verify_spelling(owned)?;
        }
        Ok(())
    }

    pub(super) fn revalidate_parents(&self) -> Result<(), String> {
        if let Some(selected) = &self.proposal.selection {
            super::scope::verify_parent(&self.proposal.source, &selected.from)?;
            super::scope::verify_parent(&self.proposal.destination, &selected.to)?;
        }
        Ok(())
    }

    fn intent(profile: &str, proposal: &Proposal, source_revision: &str) -> String {
        checksum(&[
            match proposal.action {
                Action::CreateFolder => "local-folder-v1:create-only",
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

    pub(super) fn proposed(&self) -> Result<super::Submit, String> {
        if self.proposal.accepted != 0
            || self.proposal.action != Action::Copy
            || self.proposal.reviewed.is_some()
        {
            return Err("Expected an unaccepted ordinary copy ticket".into());
        }
        Ok(super::Submit {
            operation_id: self.proposal.id.clone(),
            source: self.proposal.source.clone(),
            destination: self.proposal.destination.clone(),
        })
    }

    pub(super) fn replay_skip(
        &self,
        command: &str,
        version: &str,
    ) -> Result<Option<LocalCopyReceipt>, String> {
        self.proposal.require_copy(Some((command, version)))?;
        let saved: Option<(String, String)> = self
            .db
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
        let receipt = self.attempt()?;
        if receipt.reason != "destinationExists" {
            return Err("Missing conflict outcome".into());
        }
        Ok(Some(receipt))
    }

    pub(super) fn accept(&mut self, source_revision: &str) -> Result<(), String> {
        self.proposal.require_copy(None)?;
        if self.proposal.reviewed.is_some() {
            return Err("Reviewed transfers require a pinned conflict".into());
        }
        self.accept_intent(source_revision, None).map(|_| ())
    }

    pub(super) fn accept_keep_both(
        &mut self,
        source: &File,
        source_revision: &str,
        reservation: &super::admission::Reservation,
    ) -> Result<PinnedConflict, String> {
        if !self.keep_both() || self.changes.is_none() {
            return Err("Expected a shared Keep both ticket".into());
        }
        self.check_parents(reservation)?;
        let path = self.existing_path()?;
        let conflict = PinnedConflict {
            existing: super::open_input(path.to_str().ok_or("Invalid existing file")?)?,
            _membership: super::membership::pin(
                Path::new(&self.profile),
                super::membership::Reader::Reviewed,
            )?,
        };
        reservation.require_alternate(source, &conflict.existing)?;
        self.recheck_conflict(source, source_revision, &conflict)?;
        if !matches!(fs::symlink_metadata(&self.proposal.destination), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
        {
            return Err("The reviewed alternate destination is no longer vacant".into());
        }
        self.accept_intent(source_revision, None)?;
        Ok(conflict)
    }

    pub(super) fn recheck_conflict(
        &self,
        source: &File,
        source_revision: &str,
        conflict: &PinnedConflict,
    ) -> Result<(), String> {
        let revision = self
            .proposal
            .reviewed
            .as_ref()
            .map(Reviewed::revision)
            .ok_or("Missing existing revision")?;
        if revision.ends_with(".0") || source_revision.ends_with(".0") {
            return Err("Missing reviewed file change time".into());
        }
        if self.replacing() {
            super::scope::verify_exact_leaf(Path::new(&self.proposal.source))?;
            super::scope::verify_exact_leaf(&self.existing_path()?)?;
        } else {
            super::scope::verify_spelling(&self.existing_path()?)?;
        }
        super::history::verify_owned(source, source_revision)?;
        super::history::verify_owned(&conflict.existing, revision)
    }

    pub(super) fn accept_verified_move(
        &mut self,
        source: &File,
        stamp: &str,
        reservation: &super::admission::Reservation,
    ) -> Result<(), String> {
        if !self.verified_move()
            || self.changes.is_none()
            || !super::history::same_move(stamp, stamp)
        {
            return Err("Expected a verified move with a bound source".into());
        }
        reservation.require_verified_move(source)?;
        super::history::verify_owned(source, stamp)?;
        super::scope::verify_exact_leaf(Path::new(&self.proposal.source))?;
        self.accept_intent(stamp, None).map(|_| ())
    }

    pub(super) fn accept_move(&mut self, source_revision: &str) -> Result<Option<File>, String> {
        if self.proposal.action != Action::Rename || self.changes.is_none() {
            return Err("A move requires a shared move ticket".into());
        }
        let membership = super::membership::pin(
            Path::new(&self.profile),
            super::membership::Reader::Reviewed,
        )?;
        self.accept_intent(source_revision, None)?;
        Ok(membership)
    }

    pub(super) fn skip(
        &mut self,
        source_revision: &str,
        command: &str,
        version: &str,
    ) -> Result<LocalCopyReceipt, String> {
        self.proposal.require_copy(Some((command, version)))?;
        self.accept_intent(source_revision, Some((command, version)))?
            .ok_or_else(|| "Missing skip receipt".into())
    }

    fn accept_intent(
        &mut self,
        source_revision: &str,
        skip: Option<(&str, &str)>,
    ) -> Result<Option<LocalCopyReceipt>, String> {
        if super::scope::private_leaf(&self.proposal.source)
            || super::scope::private_leaf(&self.proposal.destination)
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
        let replaced = self.replacement_revision().map(str::to_owned);
        let mutated = if matches!(self.proposal.action, Action::Rename | Action::VerifiedMove) {
            Some(source_revision)
        } else {
            replaced.as_deref()
        };
        let pending = mutated
            .map(|revision| {
                PendingCopies::capture(&self.db, "catalog", Path::new(&self.profile), revision)
            })
            .transpose()?;
        let tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage_error)?;
        // Re-read the guard as well as the paths and digest under the write
        // lock. A valid ordinary and guarded ticket share the same intent.
        if Proposal::read(&tx, &self.proposal.id)? != self.proposal {
            return Err("Local copy proposal changed before acceptance".into());
        }
        if let Some(pending) = pending {
            pending.verify(&tx, "catalog")?;
        }
        if let Some(revision) = replaced.as_deref() {
            catalog::check_move_source(&tx, "catalog", &self.proposal.destination, revision)?;
            swap::create(&tx)?;
        } else if self.proposal.action == Action::VerifiedMove {
            // This is a staged publication. Keep the copy-style pending claim
            // so PendingCopies protects both file IDs even after a restart.
            catalog::check_move_source(&tx, "catalog", &self.proposal.source, source_revision)?;
            swap::create(&tx)?;
        }
        if self.changes.is_some() {
            catalog::accept_transfer(
                &tx,
                &self.proposal.id,
                &digest,
                &self.proposal.destination,
                (self.proposal.action == Action::Rename)
                    .then_some((&self.proposal.source, source_revision)),
            )?;
        }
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
        self.proposal.mark_accepted(&tx)?;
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
        // An explicit skip performs no file I/O. Record its decision, accepted
        // intent and terminal outcome in one transaction with both events.
        let outcome = if let Some((command, version)) = skip {
            let inserted = tx
                .execute(
                    "INSERT INTO catalog.skips SELECT ?1,?2,?3 WHERE NOT EXISTS(
                     SELECT 1 FROM catalog.used_commands WHERE id=?1)",
                    params![command, self.proposal.id, version],
                )
                .map_err(storage_error)?;
            if inserted != 1 {
                return Err("Conflicting command ID".into());
            }
            let (receipt, _) = Self::read_attempt(&tx, &self.profile, &self.proposal)?;
            Some(Self::settle(
                &tx,
                receipt,
                "failed",
                "destinationExists",
                None,
                true,
            )?)
        } else {
            None
        };
        catalog::commit(tx, self.changes.as_ref())?;
        self.proposal.accepted = 1;
        self.proposal.skip_only = None;
        Ok(outcome)
    }

    // Retain the staging identity even if the worker later retires its own
    // journal. This is evidence for review, never permission to remove a file.
    pub(super) fn record_stage(&self, path: &Path, identity: &str) -> Result<(), String> {
        if !self.verified_move() {
            self.proposal.require_copy(None)?;
        }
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
        if (self.proposal.action != Action::Copy || self.proposal.reviewed.is_some())
            && self.changes.is_none()
        {
            return Err("This transfer requires a shared profile".into());
        }
        Self::read_attempt(&self.db, &self.profile, &self.proposal).map(|(attempt, _)| attempt)
    }

    fn read_attempt(
        db: &Connection,
        profile: &str,
        proposal: &Proposal,
    ) -> Result<(LocalCopyReceipt, bool), String> {
        if proposal.action == Action::CreateFolder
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
    pub(super) fn acknowledge(&mut self, request: &Acknowledge) -> Result<(), String> {
        let saved = self.attempt()?;
        if saved.sequence != 2
            || saved.operation_id != request.operation_id
            || saved.receipt_id != request.receipt_id
            || saved.intent_digest != request.intent_digest
            || saved.sequence != request.sequence
        {
            return Err("Acknowledgement does not identify a terminal receipt".into());
        }
        let tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage_error)?;
        let changed = tx.execute(
            "UPDATE copy_attempt SET acknowledged=1 WHERE sequence=2 AND intent_digest=?1 AND acknowledged=0",
            [&saved.intent_digest],
        ).map_err(storage_error)?;
        if self.changes.is_some() && changed == 1 {
            catalog::append(
                &tx,
                &saved.operation_id,
                &saved.intent_digest,
                "acknowledged",
                None,
            )?;
        }
        catalog::commit(tx, self.changes.as_ref())
    }

    pub(super) fn finish(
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
        let receipt = self.attempt()?;
        let tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(storage_error)?;
        let receipt = Self::settle(
            &tx,
            receipt,
            status,
            reason,
            revision,
            self.changes.is_some(),
        )?;
        catalog::commit(tx, self.changes.as_ref())?;
        Ok(receipt)
    }

    fn settle(
        tx: &rusqlite::Transaction<'_>,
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

#[cfg(test)]
mod shared_tests;

pub(super) fn undo_eligible(status: &str, reason: &str) -> bool {
    status == "completed" && matches!(reason, "published" | "moved" | "verifiedMove")
}

fn valid_terminal(proposal: &Proposal, status: &str, reason: &str, revision: Option<&str>) -> bool {
    match (status, reason) {
        ("completed", "folderCreated") if proposal.action == Action::CreateFolder => {
            proposal.selection.as_ref().is_some_and(|s| {
                revision.is_some_and(|stamp| super::folder::matches_creation(&s.revision, stamp))
            })
        }
        ("completed", "published") if proposal.action == Action::Copy => {
            revision.is_some_and(|stamp| !stamp.trim().is_empty())
        }
        ("completed", "verifiedMove") if proposal.action == Action::VerifiedMove => {
            proposal.selection.as_ref().is_some_and(|s| {
                revision.is_some_and(|stamp| {
                    super::verified_move::matches_publication(&s.revision, stamp)
                })
            })
        }
        ("completed", "moved") if proposal.action == Action::Rename => {
            proposal.selection.as_ref().is_some_and(|s| {
                revision.is_some_and(|stamp| super::history::same_move(&s.revision, stamp))
            })
        }
        ("failed", "destinationExists" | "cancelledBeforeStart")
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
        let base = root.parent().unwrap();
        let source = base.join("input").join("item");
        let destination = base.join("output").join("item");
        let source = source.to_str().unwrap();
        let destination = destination.to_str().unwrap();
        db.execute(
            "INSERT INTO proposal VALUES (?1, ?2, ?3, ?4, 0)",
            params![
                ID,
                source,
                destination,
                checksum(&[ID, source, destination])
            ],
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
