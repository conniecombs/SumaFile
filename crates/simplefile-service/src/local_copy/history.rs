//! Explicit, reversible history actions for the shared transfer pilot.
//! The original ticket, receipt and projection remain immutable. Every action
//! has its own command key and revision. No recovery path reissues a rename.
use super::catalog::{self, error};
use super::{boundary, session, shared_session, store, LocalCopyReceipt};
mod plan;
use rusqlite::{params, Connection};
use serde::{Deserialize, Serialize};
use simplefile_core::checksum::sha256_bytes;
use std::fs::{File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use sumafile_transfer::staging;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, DELETE, FILE_ATTRIBUTE_DEVICE,
    FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_GENERIC_READ, FILE_SHARE_READ,
};

// An even ceiling always reserves a final restore for a successful Undo.
const MAX_ACTIONS: i64 = 64;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct HistoryRequest {
    epoch: String,
    operation_id: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct HistoryCommand {
    epoch: String,
    operation_id: String,
    command_id: String,
    expected_version: i64,
    action: String,
    receipt_id: String,
    intent_digest: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq, Clone)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyHistory {
    epoch: String,
    operation_id: String,
    version: i64,
    state: String,
    command_id: Option<String>,
    revision: Option<String>,
}

fn has_history(db: &Connection, schema: &str) -> Result<bool, String> {
    Ok(super::retention::version(db, schema)? % 2 == 0)
}

// Only an explicitly admitted history action upgrades the catalog. A v1
// writer will reject this profile, even after an interrupted first rename.
pub(super) fn enable(db: &Connection) -> Result<(), String> {
    let version = super::retention::version(db, "main")?;
    if version % 2 == 1 {
        let reviews = super::review::command_union(version);
        db.execute_batch(&format!(
            "CREATE TABLE history_actions(
                id TEXT PRIMARY KEY, operation TEXT NOT NULL,
                version INTEGER NOT NULL CHECK(version BETWEEN 1 AND {MAX_ACTIONS}),
                digest TEXT NOT NULL, revision TEXT, checksum TEXT NOT NULL,
                UNIQUE(operation,version));
             CREATE TABLE history_heads(
                operation TEXT PRIMARY KEY, version INTEGER NOT NULL,
                checksum TEXT NOT NULL, pending INTEGER NOT NULL CHECK(pending IN (0,1)));
             DROP VIEW used_commands;
             CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
               SELECT id FROM cancellations UNION ALL SELECT id FROM skips UNION ALL
               SELECT id FROM pauses UNION ALL SELECT id FROM history_actions{reviews};
             PRAGMA user_version={};",
            version + 1
        ))
        .map_err(error)?;
    }
    Ok(())
}

pub(super) fn validate_schema(db: &Connection) -> Result<(), String> {
    let enabled = has_history(db, "main")?;
    let count: i64 = db.query_one(
        "SELECT count(*) FROM sqlite_schema WHERE name IN ('history_actions','history_heads') AND type='table'",
        [], |row| row.get(0)).map_err(error)?;
    if count != if enabled { 2 } else { 0 } {
        return Err("Missing or incompatible history ledger".into());
    }
    if !enabled {
        return Ok(());
    }
    let valid: bool = db
        .query_one(
            "SELECT instr(lower(sql),'history_actions') > 0 AND instr(lower(sql),'pauses') > 0
            AND EXISTS(SELECT 1 FROM history_heads)
            AND NOT EXISTS(SELECT 1 FROM history_actions h
                LEFT JOIN changes c ON c.operation=h.operation AND c.phase=3
                WHERE c.digest IS NULL OR c.digest<>h.digest)
         FROM sqlite_schema WHERE type='view' AND name='used_commands'",
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !valid {
        return Err("Inconsistent history ledger".into());
    }
    check_heads(db, "main")?;
    let mut stmt = db
        .prepare(
            "SELECT h.operation, c.body, c.checksum, c.seq, c.digest FROM history_heads h
         LEFT JOIN changes c ON h.operation=c.operation AND c.phase=2",
        )
        .map_err(error)?;
    let mut rows = stmt.query([]).map_err(error)?;
    while let Some(row) = rows.next().map_err(error)? {
        let operation: String = row.get(0).map_err(error)?;
        let body: String = row.get(1).map_err(error)?;
        let checksum: String = row.get(2).map_err(error)?;
        let seq: i64 = row.get(3).map_err(error)?;
        let digest: String = row.get(4).map_err(error)?;
        let change = super::retention::decode(seq, &operation, &digest, &body, &checksum)?;
        let receipt = change.receipt.ok_or("Missing history receipt")?;
        if receipt.operation_id != operation || !receipt.undo_eligible {
            return Err("Mismatched history receipt".into());
        }
        read(db, "", &receipt, None)?;
    }
    Ok(())
}

// Cross-check a separate head in the same transaction. Losing the final
// action (or turning a pending NULL into arbitrary bytes) must not release
// a name, advance maintenance or rewind an operation to its original state.
fn check_heads(db: &Connection, schema: &str) -> Result<(), String> {
    let damaged:bool=db.query_one(&format!(
        "SELECT EXISTS(SELECT 1 FROM {schema}.history_heads h
            LEFT JOIN {schema}.history_actions a ON a.operation=h.operation AND a.version=h.version
            WHERE a.id IS NULL OR h.checksum<>a.checksum OR h.pending<>(a.revision IS NULL))
         OR EXISTS(SELECT 1 FROM {schema}.history_actions a
            LEFT JOIN {schema}.history_heads h ON a.operation=h.operation
            WHERE h.version IS NULL OR a.version>h.version OR (a.version<h.version AND a.revision IS NULL))"
    ),[],|r|r.get(0)).map_err(error)?;
    if damaged {
        return Err("History head disagrees with its actions".into());
    }
    Ok(())
}

pub(super) fn unsettled(db: &Connection) -> Result<bool, String> {
    if !has_history(db, "main")? {
        return Ok(false);
    }
    check_heads(db, "main")?;
    let filter = super::review::outstanding(db, "main", "h")?;
    db.query_one(
        &format!("SELECT EXISTS(SELECT 1 FROM history_heads h WHERE pending=1 AND {filter})"),
        [],
        |r| r.get(0),
    )
    .map_err(error)
}

// A crashed Undo may have vacated its output name. Keep it reserved even
// across engine restarts until the outcome has been independently reviewed.
pub(super) fn check_reservations(
    db: &Connection,
    schema: &str,
    checks: &catalog::Checks<'_>,
) -> Result<(), String> {
    if !has_history(db, schema)? {
        return Ok(());
    }
    check_heads(db, schema)?;
    let filter = super::review::outstanding(db, schema, "h")?;
    let mut stmt = db
        .prepare(&format!(
            "SELECT c.body,c.checksum,c.seq,h.operation,c.digest,h.checksum,h.version,a.id
         FROM {schema}.history_heads h
         JOIN {schema}.history_actions a ON a.operation=h.operation AND a.version=h.version
         LEFT JOIN {schema}.changes c ON c.operation=h.operation AND c.phase=2
         WHERE h.pending=1 AND {filter}"
        ))
        .map_err(error)?;
    let mut rows = stmt.query([]).map_err(error)?;
    while let Some(row) = rows.next().map_err(error)? {
        let body: String = row.get(0).map_err(error)?;
        let checksum: String = row.get(1).map_err(error)?;
        let seq: i64 = row.get(2).map_err(error)?;
        let operation: String = row.get(3).map_err(error)?;
        let digest: String = row.get(4).map_err(error)?;
        let change = super::retention::decode(seq, &operation, &digest, &body, &checksum)?;
        let receipt = change.receipt.ok_or("Missing history receipt")?;
        let pending: String = row.get(5).map_err(error)?;
        let version: i64 = row.get(6).map_err(error)?;
        let command: String = row.get(7).map_err(error)?;
        let partner = pending_partner(&receipt, &command, version, &pending)?;
        if checks.overlaps(&receipt.destination)?
            || matches!(receipt.reason.as_str(), "moved" | "verifiedMove")
                && checks.overlaps(&receipt.source)?
            || checks.owns(partner)
            || checks.owns(catalog::identity(&receipt.source_revision))
            || checks.owns(receipt.revision.as_deref().and_then(catalog::identity))
        {
            return Err("A previous history action needs review".into());
        }
    }
    Ok(())
}

fn original(epoch: &str, id: &str) -> Result<LocalCopyReceipt, String> {
    let (shared, live) = shared_session()?;
    if live != epoch || !catalog::valid_id(id) {
        return Err("Stale history request".into());
    }
    let fixture = session(id)?;
    let snapshot = store::Job::snapshot_shared(&fixture.profile, id, live, shared)?;
    let receipt = snapshot
        .receipt
        .filter(|r| {
            snapshot.acknowledged
                && r.undo_eligible
                && r.status == "completed"
                && matches!(r.reason.as_str(), "published" | "moved" | "verifiedMove")
                && r.revision.is_some()
        })
        .ok_or("Expected an acknowledged, completed transfer")?;
    // snapshot_shared validates the proposal's version-specific scope and
    // reconstructs both names from that same ticket. A v8 copy legitimately
    // has a different output leaf. Do not reinterpret it as a v4/v5 copy.
    Ok(receipt)
}

fn stamp(
    receipt: &LocalCopyReceipt,
    command: &str,
    version: i64,
    revision: Option<&str>,
) -> String {
    sha256_bytes(
        [
            "copy-history-v1",
            &receipt.receipt_id,
            &receipt.intent_digest,
            command,
            &version.to_string(),
            revision.unwrap_or_default(),
        ]
        .join("\0")
        .as_bytes(),
    )
}

// The receipt already identifies the source and the new file. Protect the
// original as well, even if it is renamed after a crash during Undo or Redo.
pub(super) fn pending_stamp(
    receipt: &LocalCopyReceipt,
    command: &str,
    version: i64,
    partner: Option<&str>,
) -> String {
    let base = stamp(receipt, command, version, None);
    match partner {
        None => base,
        Some(id) => {
            let digest = sha256_bytes(format!("replace-history-v1\0{base}\0{id}").as_bytes());
            format!("replace-v1:{id}:{digest}")
        }
    }
}

fn pending_partner<'a>(
    receipt: &LocalCopyReceipt,
    command: &str,
    version: i64,
    saved: &'a str,
) -> Result<Option<&'a str>, String> {
    let id = saved
        .strip_prefix("replace-v1:")
        .and_then(|s| s.split_once(':'))
        .map(|(id, _)| id);
    if saved != pending_stamp(receipt, command, version, id) {
        return Err("Invalid pending history identity".into());
    }
    Ok(id)
}

// Rename may advance ChangeTime. It must preserve the volume and file ID,
// length, creation time and last write time of the original publication.
fn same_publication(original: &str, current: &str) -> bool {
    let Some((prefix, changed)) = current.rsplit_once('.') else {
        return false;
    };
    let Some((published, _)) = original.rsplit_once('.') else {
        return false;
    };
    published == prefix
        && prefix.split('.').count() == 5
        && !changed.is_empty()
        && current.split('.').all(|field| {
            !field.is_empty() && field.len() <= 32 && field.bytes().all(|b| b.is_ascii_hexdigit())
        })
}

// A move never creates a new object. Require real change times on both
// sides, including every stored Undo/Redo revision.
pub(super) fn same_move(original: &str, current: &str) -> bool {
    !original.ends_with(".0") && !current.ends_with(".0") && same_publication(original, current)
}

// Read the bounded chain, including prior results needed for exact retries.
// The state alternates, so the version also binds the direction of the action.
fn read(
    db: &Connection,
    epoch: &str,
    receipt: &LocalCopyReceipt,
    retry: Option<&str>,
) -> Result<LocalCopyHistory, String> {
    read_in(db, "main", epoch, receipt, retry)
}

fn read_in(
    db: &Connection,
    schema: &str,
    epoch: &str,
    receipt: &LocalCopyReceipt,
    retry: Option<&str>,
) -> Result<LocalCopyHistory, String> {
    let mut state = LocalCopyHistory {
        epoch: epoch.into(),
        operation_id: receipt.operation_id.clone(),
        version: 0,
        state: if matches!(receipt.reason.as_str(), "moved" | "verifiedMove") {
            "moved"
        } else {
            "copied"
        }
        .into(),
        command_id: None,
        revision: receipt.revision.clone(),
    };
    if !has_history(db, schema)? {
        return Ok(state);
    }
    let mut stmt = db
        .prepare(&format!(
            "SELECT id,version,digest,revision,checksum FROM {schema}.history_actions
        WHERE operation=?1 ORDER BY version"
        ))
        .map_err(error)?;
    let mut rows = stmt.query([&receipt.operation_id]).map_err(error)?;
    let mut replay = None;
    let mut last_checksum = String::new();
    while let Some(row) = rows.next().map_err(error)? {
        let id: String = row.get(0).map_err(error)?;
        let version: i64 = row.get(1).map_err(error)?;
        let digest: String = row.get(2).map_err(error)?;
        let revision: Option<String> = row.get(3).map_err(error)?;
        let checksum: String = row.get(4).map_err(error)?;
        if !catalog::valid_id(&id)
            || state.revision.is_none()
            || version != state.version + 1
            || version > MAX_ACTIONS
            || digest != receipt.intent_digest
            || revision.as_deref().is_some_and(|rev| {
                let original = receipt.revision.as_deref().unwrap_or_default();
                if matches!(receipt.reason.as_str(), "moved" | "verifiedMove") {
                    !same_move(original, rev)
                } else {
                    !same_publication(original, rev)
                }
            })
            || match revision.as_deref() {
                Some(rev) => checksum != stamp(receipt, &id, version, Some(rev)),
                None => pending_partner(receipt, &id, version, &checksum).is_err(),
            }
        {
            return Err("Damaged history action".into());
        }
        last_checksum = checksum;
        state.state = if revision.is_none() {
            "needsReview"
        } else if version % 2 == 1 {
            "undone"
        } else {
            "restored"
        }
        .into();
        state.revision = revision;
        state.version = version;
        state.command_id = Some(id);
        if retry.is_some() && retry == state.command_id.as_deref() {
            replay = Some(state.clone());
        }
    }
    let head_valid:bool=db.query_one(
        &format!("SELECT CASE WHEN ?2=0 THEN NOT EXISTS(SELECT 1 FROM {schema}.history_heads WHERE operation=?1)
         ELSE EXISTS(SELECT 1 FROM {schema}.history_heads WHERE operation=?1 AND version=?2 AND checksum=?3 AND pending=?4) END"),
        params![receipt.operation_id,state.version,last_checksum,state.revision.is_none()],|r|r.get(0)).map_err(error)?;
    if !head_valid {
        return Err("History action head is missing or damaged".into());
    }
    Ok(replay.unwrap_or(state))
}

pub(crate) fn history_status(request: HistoryRequest) -> Result<LocalCopyHistory, String> {
    let receipt = original(&request.epoch, &request.operation_id)?;
    let mut db = shared_session()?.0.history_connection()?;
    let tx = db.transaction().map_err(error)?;
    read(&tx, &request.epoch, &receipt, None)
}

pub(super) fn confirmed_interruption(
    db: &Connection,
    schema: &str,
    receipt: &LocalCopyReceipt,
    version: i64,
) -> Result<(), String> {
    let head = read_in(db, schema, "", receipt, None)?;
    if head.state != "needsReview" || head.version != version || head.revision.is_some() {
        return Err("History no longer matches the reviewed action".into());
    }
    Ok(())
}

// Check the whole command chain and the exact intent this worker committed.
// A preservation decision leaves the pending record in place for review,
// but the worker must no longer use that record to authorize a rename.
pub(super) fn require_pending_write(
    db: &Connection,
    receipt: &LocalCopyReceipt,
    version: i64,
    pending: &str,
) -> Result<(), String> {
    confirmed_interruption(db, "catalog", receipt, version)?;
    let outstanding = super::review::outstanding(db, "catalog", "h")?;
    let live: bool = db
        .query_one(
            &format!(
                "SELECT EXISTS(SELECT 1 FROM catalog.history_heads h
            WHERE operation=?1 AND checksum=?2 AND {outstanding})"
            ),
            params![receipt.operation_id, pending],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !live {
        return Err("History command changed or was already reviewed".into());
    }
    Ok(())
}

pub(super) fn hold_owned(path: &Path, revision: &str) -> Result<File, String> {
    let file = OpenOptions::new()
        .access_mode(FILE_GENERIC_READ | DELETE)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot hold the selected file: {e}"))?;
    verify_owned(&file, revision)?;
    Ok(file)
}

pub(super) fn verify_owned(file: &File, revision: &str) -> Result<(), String> {
    let meta = file.metadata().map_err(|e| e.to_string())?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: this open file owns the handle for the entire call.
    let inspected = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) };
    if inspected == 0
        || info.nNumberOfLinks != 1
        || !meta.is_file()
        || meta.file_attributes()
            & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_DEVICE)
            != 0
        || staging::published_revision(file).as_deref() != Some(revision)
        || simplefile_core::file_ops::has_alternate_streams(file).map_err(|e| e.to_string())?
    {
        return Err("The selected file changed or is no longer exclusively owned".into());
    }
    Ok(())
}

pub(crate) fn apply_history(request: HistoryCommand) -> Result<LocalCopyHistory, String> {
    let id = &request.operation_id;
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch || !catalog::valid_id(id) {
        return Err("Stale history request".into());
    }
    let receipt = original(&request.epoch, id)?;
    let undo = request.expected_version % 2 == 0;
    if !catalog::valid_id(&request.command_id)
        || request.command_id == "00000000000000000000000000000000"
        || request.command_id == *id
        || !(0..MAX_ACTIONS).contains(&request.expected_version)
        || request.action != if undo { "undo" } else { "redo" }
        || receipt.receipt_id != request.receipt_id
        || receipt.intent_digest != request.intent_digest
    {
        return Err("Invalid history command or receipt".into());
    }
    let (fixture, lease) = super::claim(id)?;
    if receipt != original(&request.epoch, id)? {
        return Err("History receipt changed during admission".into());
    }
    let mut db = shared.history_connection()?;
    let command = &request.command_id;
    let current = {
        let tx = db.transaction().map_err(error)?;
        read(&tx, epoch, &receipt, Some(command))?
    };
    let next = request.expected_version + 1;
    if current.revision.is_none() {
        return Err("An interrupted history action needs review".into());
    }
    if current.command_id.as_ref() == Some(command) {
        return if current.version == next {
            Ok(current)
        } else {
            Err("History command ID was reused".into())
        };
    }
    if current.version != request.expected_version {
        return Err("Stale history version".into());
    }

    let plan = plan::Plan::prepare(fixture, &lease, &receipt, &current, undo)?;
    let claims = plan.capture_claims(&db, &fixture.profile)?;
    // Keep all handles and reservations through settlement. No transaction
    // spans a rename, and a pending command cannot be executed again.
    let tx = super::transaction::catalog(&mut db)?;
    enable(&tx)?;
    plan.check_claims(&tx, &receipt, claims)?;
    if read(&tx, epoch, &receipt, None)? != current {
        return Err("History changed during admission".into());
    }
    let pending = pending_stamp(&receipt, command, next, plan.partner_id()?);
    let inserted = tx
        .execute(
            "INSERT INTO history_actions(id,operation,version,digest,revision,checksum)
        SELECT ?1,?2,?3,?4,NULL,?5 WHERE (SELECT frozen FROM profile WHERE id=1)=0
        AND NOT EXISTS(SELECT 1 FROM used_commands WHERE id=?1)",
            params![command, id, next, receipt.intent_digest, pending],
        )
        .map_err(error)?;
    if inserted != 1 {
        return Err("Frozen admission or reused history command".into());
    }
    tx.execute("INSERT INTO history_heads(operation,version,checksum,pending) VALUES(?1,?2,?3,1)
        ON CONFLICT(operation) DO UPDATE SET version=excluded.version,checksum=excluded.checksum,pending=1",
        params![id,next,pending]).map_err(error)?;
    tx.commit().map_err(error)?;
    boundary(fixture, id, "after-history-intent");
    super::hold_for_test(fixture, id, "hold-after-history-intent", "history.ready")?;

    let intent = store::WriteIntent::History {
        receipt: &receipt,
        version: next,
        pending: &pending,
    };
    let revision = plan.apply(fixture, &lease, intent)?;
    super::hold_for_test(fixture, id, "hold-before-history-outcome", "history.ready")?;
    let checksum = stamp(&receipt, command, next, Some(&revision));
    // The rename has already happened. Keep the action pending if the
    // receipt, partner or command changed before the outcome committed.
    let tx = lease.begin_history_outcome(intent, &revision)?;
    let changed = tx
        .execute(
            "UPDATE catalog.history_actions SET revision=?1,checksum=?2
        WHERE id=?3 AND checksum=?4 AND revision IS NULL",
            params![revision, checksum, command, pending],
        )
        .map_err(error)?;
    if changed != 1
        || tx
            .execute(
                "UPDATE catalog.history_heads SET checksum=?1,pending=0
        WHERE operation=?2 AND version=?3 AND checksum=?4 AND pending=1",
                params![checksum, id, next, pending],
            )
            .map_err(error)?
            != 1
    {
        return Err("History outcome needs review".into());
    }
    let result = read_in(&tx, "catalog", epoch, &receipt, Some(command))?;
    tx.commit().map_err(error)?;
    boundary(fixture, id, "after-history-commit");
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_change_time_may_advance_during_a_history_rename() {
        let original = "1.2.3.4.5.6";
        assert!(same_publication(original, "1.2.3.4.5.7"));
        for revision in ["1.a.3.4.5.7", "1.2.3.4.b.6", "1.2.3.4.5.", "1.2.3.4.5.6.7"] {
            assert!(!same_publication(original, revision));
        }
    }

    #[test]
    fn move_refuses_either_file_of_an_interrupted_history_action_after_external_rename() {
        let db = Connection::open_in_memory().unwrap();
        catalog::initialize_schema(&db, "main").unwrap();
        enable(&db).unwrap();
        let wire: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-receipt.json"
        ))
        .unwrap();
        let mut receipt: LocalCopyReceipt =
            serde_json::from_value(wire["completed"]["result"].clone()).unwrap();
        receipt.source_revision = "1.a.3.4.5.6".into();
        receipt.revision = Some("1.b.3.4.5.6".into());
        let id = &receipt.operation_id;
        let digest = &receipt.intent_digest;
        let command = "0123456789abcdef0123456789abcdef";
        let pending = stamp(&receipt, command, 1, None);
        for (sequence, state, outcome) in [
            (1, "accepted", None),
            (2, "completed", Some(receipt.clone())),
            (3, "acknowledged", None),
        ] {
            let body = serde_json::to_string(&crate::local_copy::LocalCopyChange {
                sequence,
                operation_id: id.clone(),
                state: state.into(),
                receipt: outcome,
            })
            .unwrap();
            db.execute(
                "INSERT INTO changes VALUES(?1,?2,?1,?3,?4,?5)",
                params![sequence, id, digest, body, sha256_bytes(body.as_bytes())],
            )
            .unwrap();
        }
        db.execute("UPDATE profile SET high_water=3,jobs=1", [])
            .unwrap();
        db.execute(
            "INSERT INTO history_actions VALUES(?1,?2,1,?3,NULL,?4)",
            params![command, id, digest, pending],
        )
        .unwrap();
        db.execute(
            "INSERT INTO history_heads VALUES(?1,1,?2,1)",
            params![id, pending],
        )
        .unwrap();
        let renamed = r"D:\fixture\input\renamed.jpg";
        let unrelated = (r"D:\fixture\input\other.jpg", "1.d.3.4.5.7");
        for revision in ["1.a.3.4.5.7", "1.b.3.4.5.7"] {
            let owned = (renamed, revision);
            assert!(catalog::check_move_sources(&db, "main", owned, None).is_err());
            assert!(catalog::check_move_sources(&db, "main", unrelated, Some(owned)).is_err());
        }
        catalog::check_move_sources(&db, "main", (renamed, "1.c.3.4.5.7"), None).unwrap();
        let named = (receipt.destination.as_str(), "1.c.3.4.5.7");
        assert!(catalog::check_move_sources(&db, "main", unrelated, Some(named)).is_err());
        catalog::check_move_sources(&db, "main", unrelated, Some((renamed, named.1))).unwrap();
    }

    #[test]
    fn history_messages_match_client_goldens() {
        let wire: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-history.json"
        ))
        .unwrap();
        let _: HistoryRequest = serde_json::from_value(wire["get"]["params"].clone()).unwrap();
        for action in ["undo", "redo"] {
            let command: HistoryCommand =
                serde_json::from_value(wire[action]["params"].clone()).unwrap();
            assert_eq!(command.action, action);
        }
        for name in ["copied", "undone", "restored", "needsReview"] {
            let expected = &wire[name]["result"];
            let record: LocalCopyHistory = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(record.state, name);
            assert_eq!(serde_json::to_value(record).unwrap(), *expected);
        }
    }
}
