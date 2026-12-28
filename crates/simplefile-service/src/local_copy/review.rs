//! Acknowledgement confirms durable presentation, not a decision about an
//! interrupted transfer. Only a separate, explicit preservation decision can
//! retire its reservation. Never delete, resume, guess a result or grant Undo.
use super::{
    catalog::{self, error},
    history, retention, shared_session, LocalCopyReceipt,
};
use rusqlite::{params, Connection, OptionalExtension, TransactionBehavior};
use serde::Deserialize;
use simplefile_core::checksum::sha256_bytes;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ReviewRequest {
    epoch: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ReviewCommand {
    epoch: String,
    operation_id: String,
    command_id: String,
    receipt_id: String,
    intent_digest: String,
    history_version: i64,
}

// Catalogs 5..8 are 1..4 with durable review decisions. Older engines
// must refuse these catalogs rather than accidentally reclaiming a path.
pub(super) fn command_union(format: i64) -> &'static str {
    if format >= 5 {
        " UNION ALL SELECT id FROM reviews"
    } else {
        ""
    }
}

fn enable(db: &Connection) -> Result<(), String> {
    let format = retention::version(db, "main")?;
    if format < 5 {
        let history = if format % 2 == 0 {
            " UNION ALL SELECT id FROM history_actions"
        } else {
            ""
        };
        db.execute_batch(&format!(
            "CREATE TABLE reviews(id TEXT PRIMARY KEY, operation TEXT NOT NULL UNIQUE,
                version INTEGER NOT NULL CHECK(version BETWEEN 0 AND 64), checksum TEXT NOT NULL);
             DROP VIEW used_commands;
             CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
                SELECT id FROM cancellations UNION ALL SELECT id FROM skips UNION ALL
                SELECT id FROM pauses UNION ALL SELECT id FROM reviews{history};
             PRAGMA user_version={};",
            format + 4
        ))
        .map_err(error)?;
    }
    Ok(())
}

// Retain the original pending row, file identities and history head as
// evidence. All admission, move, drain and restart queries share this filter.
pub(super) fn outstanding(db: &Connection, schema: &str, alias: &str) -> Result<String, String> {
    Ok(if retention::version(db, schema)? >= 5 {
        format!("NOT EXISTS(SELECT 1 FROM {schema}.reviews r WHERE r.operation={alias}.operation)")
    } else {
        "1".into()
    })
}

fn stamp(receipt: &LocalCopyReceipt, command: &str, version: i64) -> String {
    sha256_bytes(
        format!(
            "preserve-v1\0{}\0{}\0{}\0{command}\0{version}",
            receipt.operation_id, receipt.receipt_id, receipt.intent_digest
        )
        .as_bytes(),
    )
}

fn verify(
    db: &Connection,
    schema: &str,
    receipt: &LocalCopyReceipt,
    version: i64,
) -> Result<(), String> {
    if version == 0 && receipt.status == "needsReview" {
        return Ok(());
    }
    if version > 0 && receipt.undo_eligible {
        return history::confirmed_interruption(db, schema, receipt, version);
    }
    Err("This action does not require review".into())
}

pub(super) fn validate(db: &Connection, schema: &str) -> Result<(), String> {
    let enabled = retention::version(db, schema)? >= 5;
    let present: bool = db
        .query_one(
            &format!("SELECT EXISTS(SELECT 1 FROM {schema}.sqlite_schema WHERE name='reviews' AND type='table')"),
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if enabled != present {
        return Err("Unexpected preservation ledger".into());
    }
    if !enabled {
        return Ok(());
    }
    let valid: bool = db
        .query_one(
            &format!(
                "SELECT instr(lower(sql),'reviews')>0 AND EXISTS(SELECT 1 FROM {schema}.reviews)
           AND NOT EXISTS(SELECT id FROM {schema}.used_commands GROUP BY id HAVING count(*)<>1)
         FROM {schema}.sqlite_schema WHERE name='used_commands' AND type='view'"
            ),
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !valid {
        return Err("Inconsistent preservation commands".into());
    }
    let mut query = db
        .prepare(&format!(
            "SELECT r.id,r.operation,r.version,r.checksum,c.seq,c.digest,c.body,c.checksum,
                    a.digest,a.seq,a.body,a.checksum
         FROM {schema}.reviews r LEFT JOIN {schema}.changes c ON c.operation=r.operation AND c.phase=2
         LEFT JOIN {schema}.changes a ON a.operation=r.operation AND a.phase=3"
        ))
        .map_err(error)?;
    let mut rows = query.query([]).map_err(error)?;
    while let Some(row) = rows.next().map_err(error)? {
        let command: String = row.get(0).map_err(error)?;
        let operation: String = row.get(1).map_err(error)?;
        let version: i64 = row.get(2).map_err(error)?;
        let saved: String = row.get(3).map_err(error)?;
        let digest: String = row.get(5).map_err(error)?;
        let change = retention::decode(
            row.get(4).map_err(error)?,
            &operation,
            &digest,
            &row.get::<_, String>(6).map_err(error)?,
            &row.get::<_, String>(7).map_err(error)?,
        )?;
        let receipt = change.receipt.ok_or("Missing reviewed receipt")?;
        let ack = retention::decode(
            row.get(9).map_err(error)?,
            &operation,
            &digest,
            &row.get::<_, String>(10).map_err(error)?,
            &row.get::<_, String>(11).map_err(error)?,
        )?;
        if !catalog::valid_id(&command)
            || command == operation
            || command == "00000000000000000000000000000000"
            || receipt.operation_id != operation
            || receipt.intent_digest != digest
            || change.state != receipt.status
            || ack.state != "acknowledged"
            || ack.sequence <= change.sequence
            || ack.receipt.is_some()
            || row.get::<_, String>(8).map_err(error)? != digest
            || stamp(&receipt, &command, version) != saved
        {
            return Err("Invalid preservation command".into());
        }
        verify(db, schema, &receipt, version)?;
    }
    Ok(())
}

pub(crate) fn reviews(request: ReviewRequest) -> Result<Vec<String>, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch {
        return Err("Stale review request".into());
    }
    let mut db = shared.history_connection()?;
    let tx = db.transaction().map_err(error)?;
    let history = if retention::version(&tx, "main")? % 2 == 0 {
        "OR EXISTS(SELECT 1 FROM history_heads h WHERE h.operation=c.operation AND h.pending=1)"
    } else {
        ""
    };
    let filter = outstanding(&tx, "main", "c")?;
    let mut query = tx
        .prepare(&format!(
            "SELECT c.operation FROM changes c WHERE c.phase=2 AND {filter}
          AND (EXISTS(SELECT 1 FROM pending p WHERE p.operation=c.operation) {history})
          ORDER BY c.seq LIMIT 64"
        ))
        .map_err(error)?;
    let rows = query.query_map([], |row| row.get(0)).map_err(error)?;
    rows.collect::<Result<Vec<_>, _>>().map_err(error)
}

pub(crate) fn preserve(request: ReviewCommand) -> Result<bool, String> {
    let (shared, epoch) = shared_session()?;
    let id = &request.operation_id;
    let command = &request.command_id;
    if request.epoch != epoch
        || !catalog::valid_id(id)
        || !catalog::valid_id(command)
        || command == id
        || command == "00000000000000000000000000000000"
    {
        return Err("Stale or invalid preservation command".into());
    }
    // A pending history action also exists while its original worker is
    // still live. Taking the same ticket lease must precede every read.
    let (fixture, _lease) = super::claim(id)?;
    // A managed rollback reader must be able to reopen the catalog
    // before the first preservation command changes its format.
    let _reader =
        super::membership::pin(&fixture.profile, super::membership::Reader::Preservation)?;
    let snapshot = super::snapshot(super::Lookup {
        operation_id: id.clone(),
    })?;
    let receipt = snapshot.receipt.ok_or("Missing terminal receipt")?;
    if !snapshot.acknowledged
        || receipt.receipt_id != request.receipt_id
        || receipt.intent_digest != request.intent_digest
    {
        return Err("Review the acknowledged receipt before preserving".into());
    }
    record(shared, &receipt, command, request.history_version)
}

pub(super) fn record(
    shared: &catalog::Shared,
    receipt: &LocalCopyReceipt,
    command: &str,
    version: i64,
) -> Result<bool, String> {
    let id = &receipt.operation_id;
    let digest = stamp(receipt, command, version);
    let mut db = shared.history_connection()?;
    let tx = db
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .map_err(error)?;
    let (frozen, _) = catalog::validate_index(&tx, "main")?;
    verify(&tx, "main", receipt, version)?;
    enable(&tx)?;
    let prior: Option<String> = tx
        .query_row(
            "SELECT checksum FROM reviews WHERE operation=?1",
            [id],
            |r| r.get(0),
        )
        .optional()
        .map_err(error)?;
    if let Some(saved) = prior {
        return if saved == digest {
            Ok(true)
        } else {
            Err("The interruption was already reviewed".into())
        };
    }
    if frozen {
        return Err("Admission is frozen".into());
    }
    let changed = tx.execute(
        "INSERT INTO reviews SELECT ?1,?2,?3,?4 WHERE NOT EXISTS(SELECT 1 FROM used_commands WHERE id=?1)",
        params![command,id,version,digest]
    ).map_err(error)?;
    if changed != 1 {
        return Err("Conflicting review command".into());
    }
    // Re-read the evidence inside the catalog transaction. A preceding
    // ticket snapshot alone cannot prove a matching committed ACK here.
    validate(&tx, "main")?;
    tx.commit().map_err(error)?;
    Ok(true)
}
