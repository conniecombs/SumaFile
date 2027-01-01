//! Compact only duplicate replay data. The v4 ticket, history projection,
//! command identities, stage records, sequence slots and original checksum
//! remain intact. Clients always see the same complete, immutable receipt.
use super::{catalog::error, migration, LocalCopyChange, LocalCopyReceipt};
use rusqlite::{params, Connection, OpenFlags};
use serde::{Deserialize, Serialize};
use simplefile_core::checksum::sha256_bytes;
use std::path::Path;

pub(super) const MAX_IDENTITIES: i64 = 16_384;
pub(super) const START_AT: i64 = 1024;
const KEEP_RECENT: i64 = 256;
const BATCH: i64 = 64;

// The permanent key is (operation, phase, digest) in changes. The receipt
// and attempt IDs are deterministic. Keep both paths verbatim, including case.
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Tombstone {
    state: String,
    retained: Retained,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Retained {
    source: String,
    destination: String,
    source_revision: String,
    revision: Option<String>,
    reason: String,
}

fn pack(receipt: &LocalCopyReceipt) -> Result<String, String> {
    serde_json::to_string(&Tombstone {
        state: receipt.status.clone(),
        retained: Retained {
            source: receipt.source.clone(),
            destination: receipt.destination.clone(),
            source_revision: receipt.source_revision.clone(),
            revision: receipt.revision.clone(),
            reason: receipt.reason.clone(),
        },
    })
    .map_err(|e| e.to_string())
}

// Always check the checksum of the *original* full event. This binds the
// permanent columns to the compact body and prevents reassigning a slot.
pub(super) fn decode(
    seq: i64,
    id: &str,
    digest: &str,
    body: &str,
    checksum: &str,
) -> Result<LocalCopyChange, String> {
    if let Ok(change) = serde_json::from_str::<LocalCopyChange>(body) {
        if change.sequence != seq
            || change.operation_id != id
            || checksum != sha256_bytes(body.as_bytes())
        {
            return Err("Damaged copy change or sequence gap".into());
        }
        return Ok(change);
    }
    let compact: Tombstone =
        serde_json::from_str(body).map_err(|_| "Invalid compact copy receipt")?;
    let Tombstone { state, retained } = compact;
    if !matches!(state.as_str(), "completed" | "failed") {
        return Err("Unsettled compact copy receipt".into());
    }
    let receipt = LocalCopyReceipt {
        operation_id: id.into(),
        attempt_id: format!("{id}-1"),
        receipt_id: format!("{id}-1-terminal"),
        intent_digest: digest.into(),
        sequence: 2,
        undo_eligible: super::store::undo_eligible(&state, &retained.reason),
        status: state.clone(),
        source: retained.source,
        destination: retained.destination,
        source_revision: retained.source_revision,
        revision: retained.revision,
        reason: retained.reason,
    };
    if pack(&receipt)? != body {
        return Err("Noncanonical compact copy receipt".into());
    }
    let change = LocalCopyChange {
        sequence: seq,
        operation_id: id.into(),
        state,
        receipt: Some(receipt),
    };
    let full = serde_json::to_vec(&change).map_err(|e| e.to_string())?;
    if checksum != sha256_bytes(&full) {
        return Err("Damaged compact copy receipt".into());
    }
    Ok(change)
}

pub(super) fn version(db: &Connection, schema: &str) -> Result<i64, String> {
    let version: i64 = db
        .query_one(&format!("PRAGMA {schema}.user_version"), [], |r| r.get(0))
        .map_err(error)?;
    match version {
        1..=8 => Ok(version),
        _ => Err("Unsupported copy history catalog".into()),
    }
}

// The first preservation decision adds 4 to the format. The lower two
// feature bits (history and tombstones) remain independent of that fence.
fn compacted(format: i64) -> bool {
    (format - 1) & 2 != 0
}

pub(super) fn counts(db: &Connection, schema: &str) -> Result<(i64, i64), String> {
    let column = if compacted(version(db, schema)?) {
        "compacted"
    } else {
        "0"
    };
    let (jobs, compacted): (i64, i64) = db
        .query_one(
            &format!("SELECT jobs,{column} FROM {schema}.profile WHERE id=1"),
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .map_err(error)?;
    if !(0..=MAX_IDENTITIES).contains(&jobs) || !(0..=jobs).contains(&compacted) {
        return Err("Invalid copy retention counts".into());
    }
    Ok((jobs, jobs - compacted))
}

pub(super) fn validate(db: &Connection, schema: &str) -> Result<(), String> {
    let format = version(db, schema)?;
    let (jobs, detailed) = counts(db, schema)?;
    let (total, invalid): (i64, i64) = db
        .query_one(
            &format!(
                "SELECT count(*),count(*) FILTER (WHERE t.phase<>2 OR a.seq IS NULL
            OR t.seq>=a.seq OR t.digest<>a.digest OR p.operation IS NOT NULL)
         FROM {schema}.changes t
         LEFT JOIN {schema}.changes a ON a.operation=t.operation AND a.phase=3
         LEFT JOIN {schema}.pending p ON p.operation=t.operation
         WHERE json_type(t.body,'$.retained') IS NOT NULL"
            ),
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .map_err(error)?;
    let has_column:bool=db.query_one(&format!(
        "SELECT EXISTS(SELECT 1 FROM pragma_table_info('profile','{schema}') WHERE name='compacted')"
    ),[],|r|r.get(0)).map_err(error)?;
    if invalid != 0
        || total != jobs - detailed
        || has_column != compacted(format)
        || has_column != (total != 0)
        || detailed > super::catalog::MAX_JOBS
    {
        return Err("Damaged or incompatible copy retention ledger".into());
    }
    Ok(())
}

// Keep this in step with LocalCopyProjection. Even an exact match cannot
// authorize compaction if another row claims either identity. Older tables
// can lack one of the unique indexes or use a case-insensitive collation.
const MATCH_RECEIPT: &str =
    "SELECT coalesce(receipt_id=?1 COLLATE BINARY AND operation_id=?2 COLLATE BINARY
            AND attempt_id=?3 COLLATE BINARY AND intent_digest=?4 COLLATE BINARY
            AND status=?5 COLLATE BINARY AND source=?6 COLLATE BINARY
            AND destination=?7 COLLATE BINARY AND revision IS ?8 COLLATE BINARY
            AND source_revision=?9 COLLATE BINARY AND sequence=2
            AND reason=?10 COLLATE BINARY AND undo_eligible=?11,0)
        FROM copy_history WHERE receipt_id=?1 OR operation_id=?2 LIMIT 2";

fn projected(query: &mut rusqlite::Statement<'_>, r: &LocalCopyReceipt) -> Result<bool, String> {
    let mut rows = query
        .query(params![
            r.receipt_id,
            r.operation_id,
            r.attempt_id,
            r.intent_digest,
            r.status,
            r.source,
            r.destination,
            r.revision,
            r.source_revision,
            r.reason,
            r.undo_eligible
        ])
        .map_err(error)?;
    let Some(row) = rows.next().map_err(error)? else {
        return Ok(false);
    };
    Ok(row.get::<_, bool>(0).map_err(error)? && rows.next().map_err(error)?.is_none())
}

// Only run with exclusive profile ownership after all tickets and ledgers
// validated, at startup or a drained thaw. Never modify a trial or a frozen
// profile. A missing projection cannot authorize shrinking the index.
pub(super) fn on_open(db: &mut Connection, profile: &Path, jobs: i64) -> Result<(), String> {
    let testing = cfg!(feature = "local-copy-pilot")
        && std::env::var("SUMAFILE_COPY_TEST_TRACE").as_deref() == Ok("1")
        && std::env::var("SUMAFILE_COPY_TEST_COMPACT").as_deref() == Ok("1");
    if jobs < START_AT && !testing {
        return Ok(());
    }
    let path = profile.join("copy-history.db");
    if !path.try_exists().map_err(|e| e.to_string())? {
        return Ok(());
    }
    // Even a read-only WAL connection can create shared memory. Leave any
    // outstanding checkpoint entirely to the frontend that owns this DB.
    for suffix in ["-journal", "-shm", "-wal"] {
        let sidecar = profile.join(format!("copy-history.db{suffix}"));
        match std::fs::symlink_metadata(sidecar) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
            _ => return Ok(()),
        }
    }
    let mut pin = migration::pin(&path)?;
    let mut header = [0u8; 20];
    if std::io::Read::read_exact(&mut pin, &mut header).is_err()
        || !header.starts_with(b"SQLite format 3\0")
        || header[18..] != [1, 1]
    {
        return Ok(());
    }
    let mut projection = Connection::open_with_flags(
        path,
        OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NOFOLLOW,
    )
    .map_err(error)?;
    projection
        .execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")
        .map_err(error)?;
    let projection = projection.transaction().map_err(error)?;
    compact(
        db,
        &projection,
        if testing { 0 } else { KEEP_RECENT },
        |_| Ok(()),
    )?;
    Ok(())
}

pub(super) fn compact(
    db: &mut Connection,
    projection: &Connection,
    keep: i64,
    checkpoint: impl Fn(&str) -> Result<(), String>,
) -> Result<i64, String> {
    // A missing or incompatible desktop checkpoint leaves full receipts
    // available. Check its schema in the same read snapshot as its rows.
    let compatible: bool = projection
        .query_one(
            "SELECT EXISTS(SELECT 1 FROM sqlite_schema
                       WHERE type='table' AND name='copy_history' AND rootpage>0)
                AND NOT EXISTS(SELECT 1 FROM sqlite_schema WHERE type IN ('trigger','view')
                       AND tbl_name COLLATE NOCASE IN ('copy_history','copy_replay_events','copy_replay_cursor'))",
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !compatible {
        return Ok(0);
    }
    let mut lookup = projection.prepare(MATCH_RECEIPT).map_err(error)?;
    let mut changed = 0;
    let mut after = 0;
    loop {
        let tx = super::transaction::catalog(db)?;
        let format = version(&tx, "main")?;
        let history = if format % 2 == 0 {
            "AND NOT EXISTS(SELECT 1 FROM history_actions h WHERE h.operation=t.operation)"
        } else {
            ""
        };
        let mut batch = Vec::new();
        let mut scanned = 0;
        {
            let mut query = tx
                .prepare(&format!(
                    "SELECT t.seq,t.operation,t.digest,t.body,t.checksum FROM changes t
                 JOIN changes a ON a.operation=t.operation AND a.phase=3 AND a.digest=t.digest
                 WHERE t.phase=2 AND t.seq>?1 AND t.seq<a.seq AND a.seq<=coalesce(
                    (SELECT seq FROM changes WHERE phase=3 ORDER BY seq DESC LIMIT 1 OFFSET ?2),0)
                 AND json_type(t.body,'$.retained') IS NULL
                 AND json_extract(t.body,'$.state') IN ('completed','failed')
                 AND NOT EXISTS(SELECT 1 FROM pending p WHERE p.operation=t.operation)
                 {history} ORDER BY t.seq LIMIT ?3"
                ))
                .map_err(error)?;
            let mut rows = query.query(params![after, keep, BATCH]).map_err(error)?;
            while let Some(row) = rows.next().map_err(error)? {
                let seq: i64 = row.get(0).map_err(error)?;
                let id: String = row.get(1).map_err(error)?;
                let digest: String = row.get(2).map_err(error)?;
                let body: String = row.get(3).map_err(error)?;
                let stamp: String = row.get(4).map_err(error)?;
                let change = decode(seq, &id, &digest, &body, &stamp)?;
                let receipt = change.receipt.as_ref().ok_or("Missing copy receipt")?;
                if projected(&mut lookup, receipt)? {
                    let compact = pack(receipt)?;
                    if change != decode(seq, &id, &digest, &compact, &stamp)? {
                        return Err("Compaction changed a copy receipt".into());
                    }
                    batch.push((seq, compact));
                }
                scanned += 1;
                after = seq;
            }
        }
        if !batch.is_empty() {
            if !compacted(format) {
                tx.execute_batch(
                    "ALTER TABLE profile ADD COLUMN compacted INTEGER NOT NULL DEFAULT 0;",
                )
                .map_err(error)?;
                tx.pragma_update(None, "user_version", format + 2)
                    .map_err(error)?;
                checkpoint("retention-fence")?;
            }
            for (seq, body) in &batch {
                if tx
                    .execute(
                        "UPDATE changes SET body=?1 WHERE seq=?2 AND phase=2",
                        params![body, seq],
                    )
                    .map_err(error)?
                    != 1
                {
                    return Err("Missing copy during compaction".into());
                }
            }
            checkpoint("retention-rewritten")?;
            let count = batch.len() as i64;
            if tx
                .execute(
                    "UPDATE profile SET compacted=compacted+?1 WHERE id=1 AND compacted+?1<=jobs",
                    [count],
                )
                .map_err(error)?
                != 1
            {
                return Err("Copy retention counts disagree".into());
            }
            checkpoint("retention-counted")?;
            tx.commit().map_err(error)?;
            changed += count;
            checkpoint("retention-committed")?;
        }
        if scanned < BATCH {
            break;
        }
    }
    Ok(changed)
}
