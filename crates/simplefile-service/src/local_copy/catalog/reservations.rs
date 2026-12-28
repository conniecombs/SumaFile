//! Catalog reservations protect pending destinations and the source of
//! a rename. Only a settled operation without a review releases its claim.

use super::{append, capacity_block, error, MAX_PENDING};
use crate::local_copy::{admission, history, retention, review, LocalCopyReceipt};
use rusqlite::{params, Connection, OptionalExtension};
use simplefile_core::checksum::sha256_bytes;

// Called exclusively inside the ticket's SQLite transaction.
pub(in crate::local_copy) fn accept(
    db: &Connection,
    id: &str,
    digest: &str,
    destination: &str,
) -> Result<(), String> {
    accept_transfer(db, id, digest, destination, None)
}

pub(in crate::local_copy) fn accept_transfer(
    db: &Connection,
    id: &str,
    digest: &str,
    destination: &str,
    moving: Option<(&str, &str)>,
) -> Result<(), String> {
    admission::require_session()?;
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
    history::check_destination(db, "catalog", destination, None)?;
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
pub(in crate::local_copy) fn identity(revision: &str) -> Option<&str> {
    let (volume, rest) = revision.split_once('.')?;
    let (file, _) = rest.split_once('.')?;
    Some(&revision[..volume.len() + 1 + file.len()])
}

fn move_guard(id: &str, destination: &str, identity: &str) -> String {
    let digest =
        sha256_bytes(format!("move-pending-v1\0{id}\0{destination}\0{identity}").as_bytes());
    format!("move-v1:{identity}:{digest}")
}

// Verify the original path even if a different reservation has a valid
// checksum. Reviews retain their claims through ACK and explicit preservation.
pub(in crate::local_copy) fn verify_reservation(
    db: &Connection,
    receipt: &LocalCopyReceipt,
    rename: bool,
) -> Result<(), String> {
    let id = &receipt.operation_id;
    let destination = &receipt.destination;
    let saved: Option<(String, String)> = db
        .query_row(
            "SELECT destination,checksum FROM catalog.pending WHERE operation=?1",
            [id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()
        .map_err(error)?;
    let expected = match receipt.status.as_str() {
        "accepted" | "needsReview" => {
            let guard = if rename {
                let file = identity(&receipt.source_revision).ok_or("Missing move identity")?;
                move_guard(id, destination, file)
            } else {
                pending_checksum(id, destination)
            };
            Some((destination.clone(), guard))
        }
        _ => None,
    };
    if saved != expected {
        return Err("The destination reservation disagrees with the accepted ticket".into());
    }
    Ok(())
}

pub(in crate::local_copy) fn check_move_source(
    db: &Connection,
    schema: &str,
    source: &str,
    revision: &str,
) -> Result<(), String> {
    let current = identity(revision).ok_or("Missing move identity")?;
    check_reservations(db, schema, Some(source), Some(current))?;
    history::check_destination(db, schema, source, Some(current))
}

pub(super) fn count_for_control(db: &Connection, confirm: bool) -> Result<i64, String> {
    if confirm {
        return check_pending(db, "main", None);
    }
    // An ordinary progress poll only estimates available capacity. Actual
    // acceptance checks every reservation under the write lock.
    let filter = review::outstanding(db, "main", "p")?;
    db.query_one(
        &format!("SELECT count(*) FROM pending p WHERE {filter}"),
        [],
        |r| r.get(0),
    )
    .map_err(error)
}

// A lost or misdirected pending row must not turn an abandoned acceptance
// or an acknowledged review into permission to reuse that destination.
pub(in crate::local_copy) fn check_pending(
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
    review::validate(db, schema)?;
    // The unique (operation, phase) index must describe a prefix of
    // acceptance, outcome, ACK. Scan that index in order and read the
    // outcome bodies sequentially instead of seeking once per old GUID.
    //
    // Every reservation must belong to an accepted, unfinished or reviewed
    // operation. That makes the reservations and released outcomes disjoint
    // subsets of the accepted IDs. Their counts must cover the entire set.
    let consistent: bool = db
        .query_one(
            &format!(
                "SELECT NOT EXISTS(
                    SELECT operation FROM {schema}.changes GROUP BY operation
                    HAVING count(*)<>max(phase) OR count(*) FILTER (WHERE phase NOT IN (1,2,3))<>0
                ) AND NOT EXISTS(
                    SELECT 1 FROM {schema}.pending p
                    LEFT JOIN {schema}.changes a ON a.operation=p.operation AND a.phase=1
                    LEFT JOIN {schema}.changes t ON t.operation=p.operation AND t.phase=2
                    WHERE a.seq IS NULL OR (t.seq IS NOT NULL AND json_extract(t.body,'$.state') IS NOT 'needsReview')
                ) AND (SELECT count(*) FROM {schema}.changes WHERE phase=1) =
                    (SELECT count(*) FROM {schema}.pending) +
                    (SELECT count(*) FROM {schema}.changes
                     WHERE phase=2 AND json_extract(body,'$.state') IN ('completed','failed'))"
            ),
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !consistent {
        return Err("Inconsistent destination reservations".into());
    }
    let filter = review::outstanding(db, schema, "p")?;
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
