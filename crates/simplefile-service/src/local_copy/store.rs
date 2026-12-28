//! One proposal per queue GUID. The service holds the same .busy lease as
//! TransferQueueStore from before opening the ticket through receipt commit.
//! No transaction spans the copy. An accepted attempt without a terminal
//! record after the owner dies is ambiguous, even when the target is absent.

use super::{catalog, LocalCopyReceipt, LocalCopySnapshot};
use rusqlite::{params, Connection, OpenFlags, TransactionBehavior};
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
mod proposal;
mod receipts;
use proposal::{Action, Proposal, Reviewed};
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
    // crash-point: An empty lease file grants no rights after its handle closes.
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
        Self::claimed_attempt(&tx, &self.profile, &self.proposal, true)?;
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
        if self.proposal.folder().is_none()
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

    pub(super) fn check_folder(
        &self,
        reservation: &super::admission::Reservation,
        source: &File,
    ) -> Result<(), String> {
        self.check_parents(reservation)?;
        reservation.require_folder(
            source,
            self.proposal.folder().ok_or("Missing folder selection")?,
        )
    }

    pub(super) fn matches_creation(&self, created: &str) -> bool {
        self.proposal.matches_creation(created)
    }

    pub(super) fn accept_folder(&mut self, stamp: &str) -> Result<Option<File>, String> {
        if self.proposal.folder().is_none()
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
}

#[cfg(test)]
mod shared_tests;

pub(super) fn undo_eligible(status: &str, reason: &str) -> bool {
    status == "completed" && matches!(reason, "published" | "moved" | "verifiedMove")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::local_copy::Acknowledge;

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
