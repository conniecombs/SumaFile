//! A lost reply can be retried after a restart. Validate the entire command
//! history before accepting its freeze state or certifying a drain. Keep these
//! checks in step with the read-only updater's TransferControlLedger.
use super::{error, retention, transaction, MAX_COMMANDS, MAX_PAUSE_TRANSITIONS};
use rusqlite::Connection;

fn has_pauses(db: &Connection, schema: &str) -> Result<bool, String> {
    db.query_one(
        &format!("SELECT EXISTS(SELECT 1 FROM {schema}.sqlite_schema WHERE type='table' AND name='pauses')"),
        [],
        |r| r.get(0),
    )
    .map_err(error)
}

// Use the same ledger list for creation, each schema upgrade and replay.
fn selects(version: i64, pauses: bool) -> Vec<&'static str> {
    let mut queries = vec![
        "select id from commands",
        "select id from cancellations",
        "select id from skips",
    ];
    if pauses {
        queries.push("select id from pauses");
    }
    if version % 2 == 0 {
        queries.push("select id from history_actions");
    }
    if version >= 5 {
        queries.push("select id from reviews");
    }
    queries
}

pub(super) fn create_view(schema: &str, version: i64, pauses: bool) -> String {
    let queries = selects(version, pauses).join(" UNION ALL ");
    format!("CREATE VIEW {schema}.used_commands AS {queries};")
}

// A schema upgrade must never silently repair a damaged command fence.
pub(in crate::local_copy) fn upgrade_command_view(
    db: &Connection,
    version: i64,
) -> Result<String, String> {
    validate(db, "main")?;
    let view = create_view("main", version, true);
    Ok(format!(
        "DROP VIEW used_commands; {view} PRAGMA user_version={version};"
    ))
}

// Even an empty ledger has to participate in future command-ID checks.
// Older history and review upgrades appended their own ledger last.
fn check_view(db: &Connection, schema: &str, pauses: bool) -> Result<(), String> {
    let version = retention::version(db, schema)?;
    if !pauses && (version % 2 == 0 || version >= 5) {
        return Err("Missing copy pause history".into());
    }
    let expected = selects(version, pauses);
    let sql: String = db
        .query_one(
            &format!(
                "SELECT sql FROM {schema}.sqlite_schema WHERE type='view' AND name='used_commands'"
            ),
            [],
            |r| r.get(0),
        )
        .map_err(error)?;
    let sql = sql
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_ascii_lowercase();
    let saved: Vec<_> = sql
        .strip_prefix("create view used_commands as ")
        .ok_or("Unsupported copy command history view")?
        .split(" union all ")
        .collect();
    if saved.len() != expected.len() || !expected.iter().all(|query| saved.contains(query)) {
        return Err("Copy command history does not match the catalog version or ledgers".into());
    }
    Ok(())
}

pub(super) fn validate(db: &Connection, schema: &str) -> Result<(), String> {
    let pauses = has_pauses(db, schema)?;
    check_view(db, schema, pauses)?;
    let valid: bool = db.query_one(&format!(
        "SELECT (SELECT count(*) FROM {schema}.profile)=1
         AND EXISTS(SELECT 1 FROM {schema}.profile WHERE id=1
             AND typeof(version)='integer' AND version BETWEEN 0 AND {MAX_COMMANDS}
             AND typeof(frozen)='integer' AND frozen=version%2
             AND version=(SELECT count(*) FROM {schema}.commands))
         AND NOT EXISTS(SELECT 1 FROM {schema}.commands
             WHERE typeof(expected)<>'integer' OR expected<0 OR expected>=(SELECT version FROM {schema}.profile)
                OR typeof(frozen)<>'integer' OR frozen<>1-expected%2)
         AND NOT EXISTS(SELECT expected FROM {schema}.commands GROUP BY expected HAVING count(*)<>1)
         AND NOT EXISTS(SELECT 1 FROM {schema}.cancellations c
             WHERE typeof(expected)<>'integer' OR expected<>1
                OR NOT EXISTS(SELECT 1 FROM {schema}.changes WHERE operation=c.operation AND phase=1))
         AND NOT EXISTS(SELECT operation FROM {schema}.cancellations GROUP BY operation HAVING count(*)<>1)
         AND NOT EXISTS(SELECT 1 FROM {schema}.skips s
             WHERE typeof(version)<>'text' OR length(CAST(version AS BLOB))<>64
                OR instr(version,char(0))<>0 OR version GLOB '*[^0-9a-f]*'
                OR NOT EXISTS(SELECT 1 FROM {schema}.changes WHERE operation=s.operation AND phase=2
                    AND json_extract(body,'$.state')='failed'
                    AND coalesce(json_extract(body,'$.receipt.reason'),json_extract(body,'$.retained.reason'))='destinationExists'))
         AND NOT EXISTS(SELECT operation FROM {schema}.skips GROUP BY operation HAVING count(*)<>1)
         AND NOT EXISTS(SELECT 1 FROM {schema}.used_commands WHERE typeof(id)<>'text'
             OR length(CAST(id AS BLOB))<>32 OR instr(id,char(0))<>0 OR id GLOB '*[^0-9a-f]*')
         AND NOT EXISTS(SELECT id FROM {schema}.used_commands GROUP BY id HAVING count(*)<>1)"
    ), [], |r| r.get(0)).map_err(error)?;
    if !valid {
        return Err("Damaged copy control history".into());
    }
    if pauses {
        let invalid: bool = db.query_one(&format!(
            "SELECT EXISTS(SELECT 1 FROM {schema}.pauses p
                WHERE typeof(expected)<>'integer' OR expected<0 OR expected>={MAX_PAUSE_TRANSITIONS}
                   OR typeof(paused)<>'integer' OR paused<>1-expected%2
                   OR NOT EXISTS(SELECT 1 FROM {schema}.changes WHERE operation=p.operation AND phase=1))
             OR EXISTS(SELECT operation FROM {schema}.pauses GROUP BY operation
                HAVING count(*)<>max(expected)+1 OR min(expected)<>0 OR count(DISTINCT expected)<>count(*))"
        ), [], |r| r.get(0)).map_err(error)?;
        if invalid {
            return Err("Damaged copy pause history".into());
        }
    }
    Ok(())
}

// Only a complete legacy ledger may be upgraded. Recheck under the writer
// lock before replacing the view so the upgrade cannot mask lost evidence.
pub(super) fn enable_pauses(db: &mut Connection) -> Result<(), String> {
    if has_pauses(db, "main")? {
        return Ok(());
    }
    let tx = transaction::catalog(db)?;
    let upgrade = upgrade_command_view(&tx, retention::version(&tx, "main")?)?;
    tx.execute_batch(&format!(
        "CREATE TABLE pauses(id TEXT PRIMARY KEY, operation TEXT NOT NULL,
           expected INTEGER NOT NULL CHECK(expected >= 0 AND expected < {MAX_PAUSE_TRANSITIONS}),
           paused INTEGER NOT NULL CHECK(paused = 1 - expected % 2),
           UNIQUE(operation,expected));
         {upgrade}"
    ))
    .map_err(error)?;
    tx.commit().map_err(error)
}
