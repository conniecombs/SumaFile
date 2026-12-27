//! The profile index is attached to the existing per-job SQLite ticket. Both
//! databases use rollback journals and FULL synchronization on the same volume.
//! Acceptance, publication outcome and ACK each commit with their replay entry.
//! No transaction spans file I/O or a client round trip.
use super::admission::{self, Admission, Freeze};
use super::retention;
use super::{
    LocalCopyAdmission, LocalCopyChange, LocalCopyPage, LocalCopyReceipt, PageRequest, SetAdmission,
};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, TransactionBehavior};
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use tokio::sync::{watch, OwnedSemaphorePermit, Semaphore};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

// Reserve space for both later transitions at admission. Never remove evidence
// or forget an accepted GUID in order to make room for new work.
pub(super) const MAX_JOBS: i64 = 4096;
pub(super) const MAX_PENDING: i64 = 64;
const MAX_COMMANDS: i64 = 4096;
// An even limit always leaves room to resume the last allowed pause.
const MAX_PAUSE_TRANSITIONS: i64 = 64;

pub(super) fn error(e: rusqlite::Error) -> String {
    format!("Copy index: {e}")
}

fn ordinary(path: &Path) -> Result<(), String> {
    let m = fs::symlink_metadata(path).map_err(|e| e.to_string())?;
    if !m.is_file() || m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err("Expected an ordinary copy index file".into());
    }
    Ok(())
}

pub(super) struct Shared {
    path: PathBuf,
    _index: File,
    pub(super) changes: Watermark,
    waiters: Arc<Semaphore>,
    pub(super) admission: Admission,
    pub(super) live: super::live::Registry,
    // Only serializes control calls. Workers never acquire this lock.
    freeze: Mutex<Option<Freeze>>,
    #[cfg(feature = "engine")]
    closing: std::sync::atomic::AtomicBool,
}

#[derive(Clone)]
pub(super) struct Watermark(watch::Sender<i64>);

impl Watermark {
    // Commits on different threads can return out of order. A slow consumer
    // needs just the newest hint: every intervening event stays in SQLite.
    fn publish(&self, sequence: i64) {
        self.0.send_if_modified(|current| {
            let changed = sequence > *current;
            *current = (*current).max(sequence);
            changed
        });
    }
}

pub(super) fn commit(
    tx: rusqlite::Transaction<'_>,
    changes: Option<&Watermark>,
) -> Result<(), String> {
    let current = match changes {
        Some(_) => tx
            .query_one(
                "SELECT high_water FROM catalog.profile WHERE id=1",
                [],
                |r| r.get(0),
            )
            .map_err(error)?,
        None => 0,
    };
    tx.commit().map_err(error)?;
    if let Some(changes) = changes {
        changes.publish(current);
    }
    Ok(())
}

#[derive(Debug)]
pub(crate) struct Waiter {
    receiver: watch::Receiver<i64>,
    after: i64,
    _permit: OwnedSemaphorePermit,
}

impl Waiter {
    pub(crate) async fn next(&mut self) -> i64 {
        let changed = self.receiver.wait_for(|value| *value > self.after);
        let _ = tokio::time::timeout(std::time::Duration::from_secs(3), changed).await;
        *self.receiver.borrow()
    }
}

fn connection(path: &Path) -> Result<Connection, String> {
    ordinary(path)?;
    let db = Connection::open_with_flags(
        path,
        OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_NOFOLLOW,
    )
    .map_err(error)?;
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;")
        .map_err(error)?;
    Ok(db)
}

// Only called within a transaction, either for a new shared profile or
// while importing the single ticket into its attached, empty index.
pub(super) fn initialize_schema(db: &Connection, schema: &str) -> Result<(), String> {
    db.execute_batch(&format!("
        CREATE TABLE {schema}.profile(id INTEGER PRIMARY KEY CHECK(id=1),
            high_water INTEGER NOT NULL, jobs INTEGER NOT NULL,
            version INTEGER NOT NULL, frozen INTEGER NOT NULL CHECK(frozen IN (0,1)));
        INSERT INTO {schema}.profile VALUES(1,0,0,0,0);
        CREATE TABLE {schema}.changes(seq INTEGER PRIMARY KEY, operation TEXT NOT NULL, phase INTEGER NOT NULL,
            digest TEXT NOT NULL, body TEXT NOT NULL, checksum TEXT NOT NULL,
            UNIQUE(operation,phase));
        CREATE TABLE {schema}.pending(operation TEXT PRIMARY KEY, destination TEXT NOT NULL, checksum TEXT NOT NULL);
        CREATE TABLE {schema}.commands(id TEXT PRIMARY KEY, expected INTEGER NOT NULL, frozen INTEGER NOT NULL);
        CREATE TABLE {schema}.cancellations(id TEXT PRIMARY KEY, operation TEXT UNIQUE NOT NULL, expected INTEGER NOT NULL);
        CREATE TABLE {schema}.skips(id TEXT PRIMARY KEY, operation TEXT UNIQUE NOT NULL, version TEXT NOT NULL);
        CREATE VIEW {schema}.used_commands AS
            SELECT id FROM commands UNION ALL SELECT id FROM cancellations UNION ALL SELECT id FROM skips;
        PRAGMA {schema}.user_version=1;")).map_err(error)
}

// Add this ledger to a validated v1 index without changing the queue, replay
// stream or freeze version. Never recreate a missing ledger on a newer profile.
fn enable_pause_commands(db: &mut Connection) -> Result<(), String> {
    let upgraded: bool = db
        .query_one(
            "SELECT instr(lower(sql),'pauses') > 0 FROM sqlite_schema
             WHERE type='view' AND name='used_commands'",
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !upgraded {
        let tx = db.transaction().map_err(error)?;
        tx.execute_batch(&format!(
            "CREATE TABLE pauses(id TEXT PRIMARY KEY, operation TEXT NOT NULL,
               expected INTEGER NOT NULL CHECK(expected >= 0 AND expected < {MAX_PAUSE_TRANSITIONS}),
               paused INTEGER NOT NULL CHECK(paused = 1 - expected % 2),
               UNIQUE(operation,expected));
             DROP VIEW used_commands;
             CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
               SELECT id FROM cancellations UNION ALL SELECT id FROM skips UNION ALL SELECT id FROM pauses;"
        ))
        .map_err(error)?;
        tx.commit().map_err(error)?;
    }
    let valid: bool = db
        .query_one(
            "SELECT NOT EXISTS(SELECT operation FROM pauses GROUP BY operation
               HAVING count(*) != max(expected)+1 OR min(expected) != 0)
             AND NOT EXISTS(SELECT id FROM used_commands GROUP BY id HAVING count(*) != 1)",
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !valid {
        return Err("Damaged copy control history".into());
    }
    Ok(())
}

pub(super) fn attach(db: &Connection, path: &Path) -> Result<(), String> {
    ordinary(path)?;
    db.execute(
        "ATTACH DATABASE ?1 AS catalog",
        [path.to_str().ok_or("Invalid copy index path")?],
    )
    .map_err(error)?;
    db.execute_batch("PRAGMA catalog.synchronous=FULL;")
        .map_err(error)?;
    for query in ["PRAGMA main.journal_mode", "PRAGMA catalog.journal_mode"] {
        let mode: String = db.query_one(query, [], |r| r.get(0)).map_err(error)?;
        if mode != "delete" {
            return Err("Copy tickets require SQLite rollback journals".into());
        }
    }
    Ok(())
}

pub(super) fn validate_index(db: &Connection, schema: &str) -> Result<(bool, i64), String> {
    let (valid, frozen, high_water): (bool, bool, i64) = db
        .query_one(
            &format!(
                "SELECT high_water=(SELECT count(*) FROM {schema}.changes)
                AND high_water=coalesce((SELECT max(seq) FROM {schema}.changes),0)
                AND jobs=(SELECT count(*) FROM {schema}.changes WHERE phase=1)
                AND version=(SELECT count(*) FROM {schema}.commands)
                AND frozen=coalesce((SELECT frozen FROM {schema}.commands WHERE expected=version-1),0),
                frozen,high_water FROM {schema}.profile WHERE id=1"
            ),
            [],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )
        .map_err(error)?;
    if !valid || !(0..=retention::MAX_IDENTITIES * 3).contains(&high_water) {
        return Err("Damaged copy index".into());
    }
    check_pending(db, schema, None)?;
    retention::validate(db, schema)?;
    Ok((frozen, high_water))
}

impl Shared {
    pub(super) fn open(profile: &Path) -> Result<Self, String> {
        Self::open_for_owner(profile, true)
    }

    // A would-be engine must not upgrade a profile before the adapter
    // has actually handed it off, even if the request will be refused.
    pub(super) fn open_for_owner(profile: &Path, established: bool) -> Result<Self, String> {
        let path = profile.join("transfer-queue").join("copy-index.db");
        let fresh = profile.join("local-copy.new");
        let initialize = fresh.try_exists().map_err(|e| e.to_string())?;
        let journals = Self::check_leases(profile)?;
        if initialize && !journals.is_empty() {
            return Err("Unexpected copy journal in a new profile".into());
        }
        if initialize {
            ordinary(&fresh)?;
            if !path.try_exists().map_err(|e| e.to_string())? {
                File::create_new(&path).map_err(|e| e.to_string())?;
            }
        }
        // A missing or truncated index after first use must never clear a
        // freeze or let a different ticket take over an unresolved destination.
        let index = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&path)
            .map_err(|e| e.to_string())?;
        super::migration::ordinary(&index)?;
        for operation in journals {
            super::store::Job::recover_journal(profile, &operation)?;
        }
        let mut db = connection(&path)?;
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(error)?;
        if initialize && version == 0 {
            let tx = db.transaction().map_err(error)?;
            initialize_schema(&tx, "main")?;
            tx.commit().map_err(error)?;
        } else if !matches!(version, 1..=8) {
            return Err("Unsupported copy index version".into());
        }
        let (frozen, high_water) = validate_index(&db, "main")?;
        let admission = Admission::default();
        let freeze = frozen.then(|| admission.freeze()).transpose()?;
        let shared = Self {
            path,
            _index: index,
            changes: Watermark(watch::channel(high_water).0),
            waiters: Arc::new(Semaphore::new(8)),
            admission,
            live: super::live::Registry::default(),
            freeze: Mutex::new(freeze),
            #[cfg(feature = "engine")]
            closing: std::sync::atomic::AtomicBool::new(false),
        };
        // Before admitting any writes, account for the entire isolated queue.
        // A missing accepted ticket, a foreign schema or a live lease blocks
        // startup. Never upgrade, claim or discard an unknown job here.
        let jobs: i64 = db
            .query_one("SELECT jobs FROM profile WHERE id=1", [], |r| r.get(0))
            .map_err(error)?;
        shared.validate_queue(profile, jobs)?;
        super::history::validate_schema(&db)?;
        enable_pause_commands(&mut db)?;
        if established && !initialize && !frozen {
            retention::on_open(&mut db, profile, jobs)?;
        }
        if initialize {
            fs::remove_file(fresh).map_err(|e| e.to_string())?;
        }
        Ok(shared)
    }

    // Check every lease before opening either side of an interrupted SQLite
    // transaction for recovery. A live writer must retain its own rollback.
    fn check_leases(profile: &Path) -> Result<Vec<String>, String> {
        let mut journals = Vec::new();
        for entry in fs::read_dir(profile.join("transfer-queue")).map_err(|e| e.to_string())? {
            let path = entry.map_err(|e| e.to_string())?.path();
            let Some(ext) = path.extension().and_then(|s| s.to_str()) else {
                continue;
            };
            if ext.eq_ignore_ascii_case("busy") {
                super::store::Job::existing_lease(&path)?;
            } else if ext.eq_ignore_ascii_case("queue-journal") {
                let id = path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .ok_or("Invalid copy journal")?;
                journals.push(id.to_owned());
            } else if path
                .file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.eq_ignore_ascii_case("copy-index.db-journal"))
            {
                super::migration::pin(&path)?;
            }
        }
        Ok(journals)
    }

    fn validate_queue(&self, profile: &Path, expected: i64) -> Result<(), String> {
        let mut accepted = 0;
        for entry in fs::read_dir(profile.join("transfer-queue")).map_err(|e| e.to_string())? {
            let path = entry.map_err(|e| e.to_string())?.path();
            let Some(ext) = path.extension().and_then(|s| s.to_str()) else {
                continue;
            };
            if ext.eq_ignore_ascii_case("queue") {
                let id = path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .ok_or("Invalid copy queue entry")?;
                let snapshot = super::store::Job::snapshot_shared(profile, id, "startup", self)?;
                if snapshot.high_water != 0 {
                    accepted += 1;
                }
            }
        }
        if accepted != expected {
            return Err("Missing accepted copy queue ticket".into());
        }
        Ok(())
    }

    pub(super) fn history_connection(&self) -> Result<Connection, String> {
        connection(&self.path)
    }

    pub(super) fn pause_version(&self, operation: &str) -> Result<i64, String> {
        Self::read_pause_version(&connection(&self.path)?, operation)
    }

    fn read_pause_version(db: &Connection, operation: &str) -> Result<i64, String> {
        db.query_one(
            "SELECT count(*) FROM pauses WHERE operation=?1",
            [operation],
            |r| r.get(0),
        )
        .map_err(error)
    }

    // The worker gate serializes this commit with publication and cancellation.
    // An exact retry returns the latest version even if the worker has since exited.
    pub(super) fn pause(
        &self,
        request: &super::SetPause,
        active_version: Option<i64>,
    ) -> Result<i64, String> {
        let mut db = connection(&self.path)?;
        let tx = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(error)?;
        let version = Self::read_pause_version(&tx, &request.operation_id)?;
        // Replaying a lost reply must never wake a paused worker by applying
        // an older version from a damaged or rolled-back index.
        if active_version.is_some_and(|live| live != version) {
            return Err("Copy pause history no longer matches the worker".into());
        }
        let prior: Option<bool> = tx
            .query_row(
                "SELECT operation=?2 AND expected=?3 AND paused=?4 FROM pauses WHERE id=?1",
                params![
                    request.command_id,
                    request.operation_id,
                    request.expected_version,
                    request.paused
                ],
                |r| r.get(0),
            )
            .optional()
            .map_err(error)?;
        if let Some(matches) = prior {
            return matches
                .then_some(version)
                .ok_or_else(|| "Conflicting pause command".into());
        }
        if active_version != Some(version)
            || request.expected_version != version
            || request.paused != (version % 2 == 0)
            || version >= MAX_PAUSE_TRANSITIONS
        {
            return Err("Inactive copy or stale, redundant or over-limit pause transition".into());
        }
        let inserted = tx
            .execute(
                "INSERT INTO pauses SELECT ?1,?2,?3,?4
             WHERE (SELECT max(phase) FROM changes WHERE operation=?2)=1
             AND NOT EXISTS(SELECT 1 FROM used_commands WHERE id=?1)
             AND NOT EXISTS(SELECT 1 FROM cancellations WHERE operation=?2)",
                params![
                    request.command_id,
                    request.operation_id,
                    version,
                    request.paused
                ],
            )
            .map_err(error)?;
        if inserted != 1 {
            return Err("Copy is no longer pausable or command is already in use".into());
        }
        tx.commit().map_err(error)?;
        Ok(version + 1)
    }

    pub(super) fn cancel(&self, request: &super::CancelRequest, open: bool) -> Result<(), String> {
        let mut db = connection(&self.path)?;
        let tx = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(error)?;
        let prior: Option<(String, i64)> = tx
            .query_row(
                "SELECT operation,expected FROM cancellations WHERE id=?1",
                [&request.command_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .map_err(error)?;
        if let Some((operation, expected)) = prior {
            if operation == request.operation_id && expected == request.expected_version {
                return Ok(());
            }
            return Err("Conflicting cancellation command".into());
        }
        if !open {
            return Err("Copy is not active or publication has begun".into());
        }
        let inserted = tx
            .execute(
                "INSERT INTO cancellations SELECT ?1,?2,?3
             WHERE (SELECT max(phase) FROM changes WHERE operation=?2)=?3
             AND NOT EXISTS(SELECT 1 FROM used_commands WHERE id=?1)",
                params![
                    request.command_id,
                    request.operation_id,
                    request.expected_version
                ],
            )
            .map_err(error)?;
        if inserted != 1 {
            return Err("Stale cancellation or conflicting command".into());
        }
        tx.commit().map_err(error)
    }

    pub(super) fn subscribe(&self, after: i64) -> Result<Waiter, String> {
        let receiver = self.changes.0.subscribe();
        if after < 0 || after > *receiver.borrow() {
            return Err("Invalid change cursor".into());
        }
        let permit = self
            .waiters
            .clone()
            .try_acquire_owned()
            .map_err(|_| "Too many copy listeners")?;
        Ok(Waiter {
            receiver,
            after,
            _permit: permit,
        })
    }

    pub(super) fn attach(&self, db: &Connection) -> Result<(), String> {
        attach(db, &self.path)
    }

    #[cfg(feature = "engine")]
    pub(super) fn seal_exit(&self) -> Result<(), String> {
        // Serialize the final observation with thaw. An ordinary client
        // disconnect never calls this and cannot end other sessions.
        let frozen = self.freeze.lock().map_err(|_| "Copy control unavailable")?;
        let mut connection = connection(&self.path)?;
        let db = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(error)?;
        validate_index(&db, "main")?;
        let pending = super::review::outstanding(&db, "main", "p")?;
        let clear: bool = db
            .query_one(
                &format!(
                    "SELECT frozen AND NOT EXISTS(SELECT 1 FROM pending p WHERE {pending})
                    FROM profile WHERE id=1"
                ),
                [],
                |r| r.get(0),
            )
            .map_err(error)?;
        if !clear
            || super::history::unsettled(&db)?
            || !frozen
                .as_ref()
                .ok_or("Freeze admission before shutdown")?
                .is_drained()?
        {
            return Err("Engine must be frozen and drained before shutdown".into());
        }
        self.closing
            .store(true, std::sync::atomic::Ordering::Release);
        Ok(())
    }

    #[cfg(feature = "engine")]
    pub(super) fn unresolved(&self) -> Result<Vec<String>, String> {
        let db = connection(&self.path)?;
        let filter = super::review::outstanding(&db, "main", "p")?;
        let mut query = db
            .prepare(&format!("SELECT operation FROM pending p WHERE {filter}"))
            .map_err(error)?;
        let ids = query.query_map([], |r| r.get(0)).map_err(error)?;
        ids.collect::<Result<Vec<_>, _>>().map_err(error)
    }

    pub(super) fn control(
        &self,
        epoch: &str,
        request: Option<SetAdmission>,
    ) -> Result<LocalCopyAdmission, String> {
        let mut freeze = self
            .freeze
            .lock()
            .map_err(|_| "Copy admission unavailable")?;
        #[cfg(feature = "engine")]
        if self.closing.load(std::sync::atomic::Ordering::Acquire) && request.is_some() {
            return Err("Engine shutdown has begun".into());
        }
        let mut db = connection(&self.path)?;
        let tx = db
            .transaction_with_behavior(if request.is_some() {
                TransactionBehavior::Immediate
            } else {
                TransactionBehavior::Deferred
            })
            .map_err(error)?;
        let (mut version, mut frozen): (i64, bool) = tx
            .query_one("SELECT version,frozen FROM profile WHERE id=1", [], |r| {
                Ok((r.get(0)?, r.get(1)?))
            })
            .map_err(error)?;
        if frozen != freeze.is_some() {
            return Err("Copy admission needs recovery".into());
        }
        let mut pending_freeze = None;
        if let Some(cmd) = request {
            super::review::validate(&tx, "main")?;
            if cmd.epoch != epoch || !valid_id(&cmd.command_id) {
                return Err("Stale service epoch or invalid command ID".into());
            }
            let prior: Option<(i64, bool)> = tx
                .query_row(
                    "SELECT expected,frozen FROM commands WHERE id=?1",
                    [&cmd.command_id],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .optional()
                .map_err(error)?;
            if let Some(prior) = prior {
                if prior != (cmd.expected_version, cmd.frozen) {
                    return Err("Conflicting admission command".into());
                }
            } else {
                if cmd.expected_version != version
                    || cmd.frozen == frozen
                    || version >= MAX_COMMANDS
                {
                    return Err("Stale, redundant or over-limit admission transition".into());
                }
                let inserted = tx.execute(
                    "INSERT INTO commands SELECT ?1,?2,?3 WHERE NOT EXISTS(SELECT 1 FROM used_commands WHERE id=?1)",
                    params![cmd.command_id, version, cmd.frozen],
                ).map_err(error)?;
                if inserted != 1 {
                    return Err("Conflicting admission command".into());
                }
                // Close the live gate before persisting freeze. On thaw, keep
                // it closed through commit. Acceptance checks the DB as well.
                if cmd.frozen {
                    pending_freeze = Some(self.admission.freeze()?);
                }
                tx.execute(
                    "UPDATE profile SET version=version+1, frozen=?1 WHERE id=1",
                    [cmd.frozen],
                )
                .map_err(error)?;
                frozen = cmd.frozen;
                version += 1;
            }
        }
        // Capacity can change without a freeze transition. Observe it in the
        // same snapshot and let submit recheck it inside the acceptance write.
        let (jobs, detailed) = retention::counts(&tx, "main")?;
        let filter = super::review::outstanding(&tx, "main", "p")?;
        let pending: i64 = tx
            .query_one(
                &format!("SELECT count(*) FROM pending p WHERE {filter}"),
                [],
                |r| r.get(0),
            )
            .map_err(error)?;
        let unresolved = pending != 0 || super::history::unsettled(&tx)?;
        // The desktop stops its idle engine frozen. A normal restart therefore
        // reaches maintenance on the first confirmed thaw, not at process open.
        let maintain = !frozen
            && !unresolved
            && jobs >= retention::START_AT
            && match freeze.as_ref() {
                Some(guard) => guard.is_drained()?,
                None => false,
            };
        tx.commit().map_err(error)?;
        // Keep the in-memory gate closed while compacting. Always release it
        // after the committed thaw, even on an I/O error or a lost reply.
        let capacity = if maintain {
            retention::on_open(
                &mut db,
                self.path
                    .parent()
                    .and_then(Path::parent)
                    .expect("catalog profile"),
                jobs,
            )
            .and_then(|()| retention::counts(&db, "main"))
        } else {
            Ok((jobs, detailed))
        };
        if pending_freeze.is_some() || !frozen {
            *freeze = pending_freeze;
        }
        let (jobs, detailed) = capacity?;
        let drained = match freeze.as_ref() {
            Some(guard) => !unresolved && guard.is_drained()?,
            None => false,
        };
        Ok(LocalCopyAdmission {
            epoch: epoch.into(),
            version,
            frozen,
            drained,
            capacity_block: capacity_block(jobs, detailed, pending).map(str::to_owned),
        })
    }

    pub(super) fn page(&self, epoch: &str, request: PageRequest) -> Result<LocalCopyPage, String> {
        let PageRequest {
            epoch: caller,
            after_sequence: after,
            through_sequence: through,
            limit,
        } = request;
        if !(1..=64).contains(&limit)
            || after < 0
            || through < 0
            || !(caller == epoch || caller.is_empty() && after == 0 && through == 0)
        {
            return Err("Invalid copy page or stale service epoch".into());
        }
        let mut db = connection(&self.path)?;
        let tx = db.transaction().map_err(error)?;
        let current: i64 = tx
            .query_one("SELECT high_water FROM profile WHERE id=1", [], |r| {
                r.get(0)
            })
            .map_err(error)?;
        let high_water = if through == 0 { current } else { through };
        if high_water > current || after > high_water || current > retention::MAX_IDENTITIES * 3 {
            return Err("Invalid copy page watermark".into());
        }
        let mut query = tx.prepare("SELECT seq,body,checksum,operation,digest FROM changes WHERE seq>?1 AND seq<=?2 ORDER BY seq LIMIT ?3").map_err(error)?;
        let mut rows = query
            .query(params![after, high_water, limit])
            .map_err(error)?;
        let mut entries = Vec::new();
        let mut next = after;
        while let Some(row) = rows.next().map_err(error)? {
            let seq: i64 = row.get(0).map_err(error)?;
            let body: String = row.get(1).map_err(error)?;
            let checksum: String = row.get(2).map_err(error)?;
            if seq != next + 1 {
                return Err("Damaged copy change or sequence gap".into());
            }
            let id: String = row.get(3).map_err(error)?;
            let digest: String = row.get(4).map_err(error)?;
            let change = retention::decode(seq, &id, &digest, &body, &checksum)?;
            next = seq;
            entries.push(change);
        }
        if next != (after + limit).min(high_water) {
            return Err("Incomplete copy page".into());
        }
        // Capture controls at the very same watermark, even when a paused
        // job is much older than the visible history. A continuation page
        // may describe an earlier state and must never carry today's list.
        let active_operations = if after == 0 && through == 0 {
            Some(active_operations_at_head(&tx)?)
        } else {
            None
        };
        // A page can observe a committed transaction just before its writer
        // publishes the hint. Allow immediate subscription at that cursor.
        self.changes.publish(current);
        Ok(LocalCopyPage {
            epoch: epoch.into(),
            high_water,
            next_sequence: next,
            has_more: next < high_water,
            entries,
            active_operations,
        })
    }
}

fn active_operations_at_head(db: &Connection) -> Result<Vec<String>, String> {
    // Pending also retains unresolved terminal reviews. Only a phase-one
    // operation without a terminal event still has live transfer controls.
    let mut query = db
        .prepare(
            "SELECT p.operation FROM pending p
         JOIN changes c ON c.operation=p.operation AND c.phase=1
         WHERE NOT EXISTS(SELECT 1 FROM changes t WHERE t.operation=p.operation AND t.phase=2)
         ORDER BY c.seq DESC LIMIT ?1",
        )
        .map_err(error)?;
    let rows = query
        .query_map([MAX_PENDING + 1], |row| row.get::<_, String>(0))
        .map_err(error)?;
    let ids = rows.collect::<Result<Vec<_>, _>>().map_err(error)?;
    if ids.len() > MAX_PENDING as usize || ids.iter().any(|id| !valid_id(id)) {
        return Err("Inconsistent active copy list".into());
    }
    Ok(ids)
}

pub(super) fn valid_id(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
}

fn capacity_block(jobs: i64, detailed: i64, pending: i64) -> Option<&'static str> {
    if jobs >= retention::MAX_IDENTITIES || detailed >= MAX_JOBS {
        Some("catalogFull")
    } else if pending >= MAX_PENDING {
        Some("pendingFull")
    } else {
        None
    }
}

// Called exclusively inside the ticket's SQLite transaction.
pub(super) fn accept(
    db: &Connection,
    id: &str,
    digest: &str,
    destination: &str,
) -> Result<(), String> {
    accept_transfer(db, id, digest, destination, None)
}

pub(super) fn accept_transfer(
    db: &Connection,
    id: &str,
    digest: &str,
    destination: &str,
    moving: Option<(&str, &str)>,
) -> Result<(), String> {
    let (jobs, detailed) = retention::counts(db, "catalog")?;
    let frozen: bool = db
        .query_one("SELECT frozen FROM catalog.profile WHERE id=1", [], |r| {
            r.get(0)
        })
        .map_err(error)?;
    if frozen {
        return Err("Copy admission frozen".into());
    }
    let pending = check_pending(db, "catalog", Some(destination))?;
    if let Some(reason) = capacity_block(jobs, detailed, pending) {
        return Err(format!("Copy admission capacity reached: {reason}"));
    }
    super::history::check_destination(db, "catalog", destination, None)?;
    let guard = if let Some((source, revision)) = moving {
        check_move_source(db, "catalog", source, revision)?;
        move_guard(
            id,
            destination,
            identity(revision).ok_or("Missing move identity")?,
        )
    } else {
        pending_checksum(id, destination)
    };
    db.execute(
        "INSERT INTO catalog.pending VALUES(?1,?2,?3)",
        params![id, destination, guard],
    )
    .map_err(error)?;
    db.execute("UPDATE catalog.profile SET jobs=jobs+1 WHERE id=1", [])
        .map_err(error)?;
    append(db, id, digest, "accepted", None)
}

fn pending_checksum(id: &str, destination: &str) -> String {
    sha256_bytes(format!("{id}\0{destination}").as_bytes())
}

// The original file may be renamed outside the app after an interruption.
// Keep the volume/file ID in the move reservation from the acceptance commit,
// even before recovery has enough evidence for a terminal receipt. No other
// ticket needs to be opened or locked while this catalog transaction is live.
pub(super) fn identity(revision: &str) -> Option<&str> {
    let (volume, rest) = revision.split_once('.')?;
    let (file, _) = rest.split_once('.')?;
    Some(&revision[..volume.len() + 1 + file.len()])
}

fn move_guard(id: &str, destination: &str, identity: &str) -> String {
    let digest =
        sha256_bytes(format!("move-pending-v1\0{id}\0{destination}\0{identity}").as_bytes());
    format!("move-v1:{identity}:{digest}")
}

pub(super) fn verify_pending_move(
    db: &Connection,
    receipt: &LocalCopyReceipt,
) -> Result<(), String> {
    let identity = identity(&receipt.source_revision).ok_or("Missing move identity")?;
    let guard = move_guard(&receipt.operation_id, &receipt.destination, identity);
    let saved: String = db
        .query_one(
            "SELECT checksum FROM catalog.pending WHERE operation=?1 AND destination=?2",
            params![receipt.operation_id, receipt.destination],
            |r| r.get(0),
        )
        .map_err(error)?;
    if saved != guard {
        return Err("The move reservation disagrees with the accepted ticket".into());
    }
    Ok(())
}

pub(super) fn check_move_source(
    db: &Connection,
    schema: &str,
    source: &str,
    revision: &str,
) -> Result<(), String> {
    let current = identity(revision).ok_or("Missing move identity")?;
    check_reservations(db, schema, Some(source), Some(current))?;
    super::history::check_destination(db, schema, source, Some(current))
}

// A lost or misdirected pending row must not turn an abandoned acceptance
// or an acknowledged review into permission to reuse that destination.
pub(super) fn check_pending(
    db: &Connection,
    schema: &str,
    destination: Option<&str>,
) -> Result<i64, String> {
    check_reservations(db, schema, destination, None)
}

fn check_reservations(
    db: &Connection,
    schema: &str,
    destination: Option<&str>,
    moving: Option<&str>,
) -> Result<i64, String> {
    // Check preserved rows in the same transaction as admission, including
    // the attached catalog used by the per-ticket acceptance transaction.
    super::review::validate(db, schema)?;
    let consistent: bool = db
        .query_one(
            &format!(
                "SELECT NOT EXISTS(
            SELECT 1 FROM {schema}.changes a
            LEFT JOIN {schema}.changes t ON a.operation=t.operation AND t.phase=2
            LEFT JOIN {schema}.pending p ON a.operation=p.operation
            WHERE a.phase=1 AND ((t.seq IS NULL OR json_extract(t.body,'$.state')='needsReview')
                <> (p.operation IS NOT NULL))) AND NOT EXISTS(
            SELECT 1 FROM {schema}.pending p WHERE NOT EXISTS(
                SELECT 1 FROM {schema}.changes a WHERE a.operation=p.operation AND a.phase=1))"
            ),
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !consistent {
        return Err("Inconsistent destination reservations".into());
    }
    let filter = super::review::outstanding(db, schema, "p")?;
    let query = if moving.is_some() {
        // Historical copies acquire a catalog source revision on settlement.
        // Only moves need this join; read at most the pending set.
        format!(
            "SELECT p.operation,p.destination,p.checksum,c.seq,c.digest,c.body,c.checksum
            FROM {schema}.pending p LEFT JOIN {schema}.changes c
            ON c.operation=p.operation AND c.phase=2 WHERE {filter} LIMIT ?1"
        )
    } else {
        format!(
            "SELECT operation,destination,checksum FROM {schema}.pending p WHERE {filter} LIMIT ?1"
        )
    };
    let mut pending = db.prepare(&query).map_err(error)?;
    let mut rows = pending.query([MAX_PENDING + 1]).map_err(error)?;
    let mut count = 0;
    while let Some(row) = rows.next().map_err(error)? {
        count += 1;
        let id: String = row.get(0).map_err(error)?;
        let target: String = row.get(1).map_err(error)?;
        let checksum: String = row.get(2).map_err(error)?;
        let reserved = checksum
            .strip_prefix("move-v1:")
            .and_then(|s| s.split_once(':'))
            .map(|(file, _)| file);
        let expected = match reserved {
            Some(file) => move_guard(&id, &target, file),
            None => pending_checksum(&id, &target),
        };
        if checksum != expected {
            return Err("Damaged destination reservation".into());
        }
        if let Some(current) = moving {
            if reserved == Some(current) {
                return Err("A previous move still owns this file or needs review".into());
            }
            if let Some(seq) = row.get::<_, Option<i64>>(3).map_err(error)? {
                let digest: String = row.get(4).map_err(error)?;
                let body: String = row.get(5).map_err(error)?;
                let hash: String = row.get(6).map_err(error)?;
                let receipt = retention::decode(seq, &id, &digest, &body, &hash)?
                    .receipt
                    .ok_or("Missing unsettled receipt")?;
                if identity(&receipt.source_revision) == Some(current) {
                    return Err("A previous transfer needs review for this file".into());
                }
            }
        }
        if destination
            .map(|dest| admission::pending_overlap(dest, &target))
            .transpose()?
            .unwrap_or(false)
        {
            return Err("A previous copy still owns this destination or needs review".into());
        }
    }
    if count > MAX_PENDING {
        return Err("Too many unresolved copies".into());
    }
    Ok(count)
}

pub(super) fn append(
    db: &Connection,
    id: &str,
    digest: &str,
    state: &str,
    receipt: Option<&LocalCopyReceipt>,
) -> Result<(), String> {
    let phase = match state {
        "accepted" => 1,
        "acknowledged" => 3,
        _ => 2,
    };
    if phase == 2
        && state != "needsReview"
        && db
            .execute("DELETE FROM catalog.pending WHERE operation=?1", [id])
            .map_err(error)?
            != 1
    {
        return Err("Missing destination reservation".into());
    }
    let sequence: i64 = db
        .query_one(
            "UPDATE catalog.profile SET high_water=high_water+1 WHERE id=1 RETURNING high_water",
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    let change = LocalCopyChange {
        sequence,
        operation_id: id.into(),
        state: state.into(),
        receipt: receipt.cloned(),
    };
    let body = serde_json::to_string(&change).map_err(|e| e.to_string())?;
    let checksum = sha256_bytes(body.as_bytes());
    db.execute(
        "INSERT INTO catalog.changes VALUES(?1,?2,?3,?4,?5,?6)",
        params![sequence, id, phase, digest, body, checksum],
    )
    .map_err(error)?;
    Ok(())
}
