//! Transactions that can change the transfer ledger or authorize a file operation.
//! No supported ticket or catalog version uses persistent SQL triggers. SQLite
//! counts only direct changes, so a trigger could silently undo a successful
//! write or modify another operation even with trusted_schema disabled.

use super::catalog::error;
use rusqlite::{Connection, Transaction, TransactionBehavior};

pub(super) fn catalog(db: &mut Connection) -> Result<Transaction<'_>, String> {
    let tx = db
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .map_err(error)?;
    check(&tx, false)?;
    Ok(tx)
}

pub(super) fn ticket(
    db: &Connection,
    mode: TransactionBehavior,
    indexed: bool,
) -> Result<Transaction<'_>, String> {
    // The worker also checks a borrowed ticket before a filesystem change.
    // SQLite rejects nested transactions on the same connection.
    let tx = Transaction::new_unchecked(db, mode).map_err(super::store::storage_error)?;
    check(&tx, indexed)?;
    Ok(tx)
}

// The worker holds the ticket lease. Stage and exchange records write only
// that ticket. BEGIN IMMEDIATE would also reserve the attached catalog and
// require its readers to leave at commit. Keep both schema checks in the
// transaction, but acquire a write lock only on the database we change.
pub(super) fn evidence(db: &Connection, indexed: bool) -> Result<Transaction<'_>, String> {
    ticket(db, TransactionBehavior::Deferred, indexed)
}

// Check inside the transaction. The schema may have changed since claim.
// Only inspect persisted objects. Fault tests use connection-local TEMP triggers.
fn check(tx: &Transaction<'_>, indexed: bool) -> Result<(), String> {
    let sql = if indexed {
        "SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type='trigger')
             OR EXISTS(SELECT 1 FROM catalog.sqlite_schema WHERE type='trigger')"
    } else {
        "SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type='trigger')"
    };
    let unexpected: bool = tx
        .prepare_cached(sql)
        .map_err(error)?
        .query_one([], |row| row.get(0))
        .map_err(error)?;
    if unexpected {
        return Err("Unsupported trigger in transfer storage".into());
    }
    Ok(())
}
