#[cfg(test)]
use crate::APP_IDENTIFIER;
use rusqlite::{Connection, OptionalExtension};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard, OnceLock};
pub use sumafile_transfer::app_data::app_data_dir;
use sumafile_transfer::app_data::{app_data_dir_candidates, APP_DATA_DIR_ENV};
#[cfg(all(windows, test))]
use sumafile_transfer::app_data::{LEGACY_PRODUCT_NAME, PRODUCT_NAME};

const METADATA_DB_NAME: &str = "metadata.db";
const METADATA_DB_ENV: &str = "SIMPLEFILE_METADATA_DB";

pub fn get_db_setting(key: String) -> Result<Option<String>, String> {
    validate_key(&key)?;
    let path = metadata_db_path()?;
    get_db_setting_at(&path, &key)
}

pub fn get_db_settings(keys: Vec<String>) -> Result<HashMap<String, Option<String>>, String> {
    for key in &keys {
        validate_key(key)?;
    }

    let path = metadata_db_path()?;
    get_db_settings_at(&path, &keys)
}

fn get_db_settings_at(
    path: &Path,
    keys: &[String],
) -> Result<HashMap<String, Option<String>>, String> {
    let connection = open_metadata_db_reader_at(path)?;
    // A separate process may commit an import between two rows. Keep all
    // keys on one snapshot, including the values used for undo.
    let snapshot = connection
        .unchecked_transaction()
        .map_err(|e| e.to_string())?;
    let mut statement = snapshot
        .prepare_cached("SELECT value FROM settings WHERE key = ?1")
        .map_err(|error| error.to_string())?;
    let mut values = HashMap::with_capacity(keys.len());
    for key in keys {
        let value = statement
            .query_row([key.as_str()], |row| row.get::<_, String>(0))
            .optional()
            .map_err(|error| error.to_string())?;
        values.insert(key.clone(), value);
    }

    drop(statement);
    snapshot.commit().map_err(|error| error.to_string())?;
    Ok(values)
}

/// Compare the caller's snapshot and publish all changes under one writer
/// transaction, even when a different SumaFile process has the same profile.
/// None represents a missing row. An empty expectation is a plain batch.
pub fn update_db_settings(
    expected: &HashMap<String, Option<String>>,
    changes: &HashMap<String, Option<String>>,
) -> Result<bool, String> {
    let applied = update_db_settings_at(&metadata_db_path()?, expected, changes)?;
    if applied && changes.contains_key(crate::file_attributes::READ_ONLINE_ONLY_SETTING_KEY) {
        crate::file_attributes::invalidate_online_only_setting();
    }
    Ok(applied)
}

fn update_db_settings_at(
    path: &Path,
    expected: &HashMap<String, Option<String>>,
    changes: &HashMap<String, Option<String>>,
) -> Result<bool, String> {
    if expected.len() > 256 || changes.len() > 256 || changes.is_empty() {
        return Err("A settings update needs between 1 and 256 changes.".to_string());
    }
    for key in expected.keys().chain(changes.keys()) {
        validate_key(key)?;
    }
    if !expected.is_empty() && changes.keys().any(|key| !expected.contains_key(key)) {
        return Err("Each change needs a previous value.".to_string());
    }

    let mut connection = open_metadata_db_at(path)?;
    let tx = connection
        .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        .map_err(|error| error.to_string())?;
    if !expected.is_empty() {
        let mut read = tx
            .prepare_cached("SELECT value FROM settings WHERE key = ?1")
            .map_err(|error| error.to_string())?;
        for (key, before) in expected {
            let current = read
                .query_row([key], |row| row.get::<_, String>(0))
                .optional()
                .map_err(|error| error.to_string())?;
            if current != *before {
                return Ok(false);
            }
        }
    }
    {
        let mut write = tx
            .prepare_cached(
                "INSERT INTO settings (key, value) VALUES (?1, ?2)
             ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            )
            .map_err(|error| error.to_string())?;
        let mut remove = tx
            .prepare_cached("DELETE FROM settings WHERE key = ?1")
            .map_err(|error| error.to_string())?;
        for (key, value) in changes {
            match value {
                Some(value) => write.execute([key, value]),
                None => remove.execute([key]),
            }
            .map_err(|error| error.to_string())?;
        }
    }
    tx.commit().map_err(|error| error.to_string())?;
    Ok(true)
}

pub fn set_db_setting(key: String, value: String) -> Result<(), String> {
    validate_key(&key)?;
    let path = metadata_db_path()?;
    set_db_setting_at(&path, &key, &value)?;
    if key == crate::file_attributes::READ_ONLINE_ONLY_SETTING_KEY {
        crate::file_attributes::invalidate_online_only_setting();
    }
    Ok(())
}

pub fn set_db_settings(entries: &[(String, String)]) -> Result<(), String> {
    for (key, _) in entries {
        validate_key(key)?;
    }
    if entries.is_empty() {
        return Ok(());
    }
    let path = metadata_db_path()?;
    let connection = open_metadata_db_at(&path)?;
    let tx = connection
        .unchecked_transaction()
        .map_err(|error| error.to_string())?;
    {
        let mut stmt = tx
            .prepare_cached(
                "INSERT INTO settings (key, value) VALUES (?1, ?2)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            )
            .map_err(|error| error.to_string())?;
        for (key, value) in entries {
            stmt.execute([key.as_str(), value.as_str()])
                .map_err(|error| error.to_string())?;
        }
    }
    tx.commit().map_err(|error| error.to_string())?;
    drop(connection);
    if entries
        .iter()
        .any(|(key, _)| key == crate::file_attributes::READ_ONLINE_ONLY_SETTING_KEY)
    {
        crate::file_attributes::invalidate_online_only_setting();
    }
    Ok(())
}

#[derive(PartialEq, Eq)]
struct MetadataEnvFingerprint {
    explicit_db: Option<std::ffi::OsString>,
    app_data_override: Option<std::ffi::OsString>,
    appdata: Option<std::ffi::OsString>,
    localappdata: Option<std::ffi::OsString>,
    xdg: Option<std::ffi::OsString>,
    home: Option<std::ffi::OsString>,
}

impl MetadataEnvFingerprint {
    fn current() -> Self {
        Self {
            explicit_db: std::env::var_os(METADATA_DB_ENV).filter(|v| !v.is_empty()),
            app_data_override: std::env::var_os(APP_DATA_DIR_ENV).filter(|v| !v.is_empty()),
            appdata: std::env::var_os("APPDATA").filter(|v| !v.is_empty()),
            localappdata: std::env::var_os("LOCALAPPDATA").filter(|v| !v.is_empty()),
            xdg: std::env::var_os("XDG_CONFIG_HOME").filter(|v| !v.is_empty()),
            home: std::env::var_os("HOME").filter(|v| !v.is_empty()),
        }
    }
}

static CACHED_METADATA_DB_PATH: OnceLock<Mutex<Option<(MetadataEnvFingerprint, PathBuf)>>> =
    OnceLock::new();

// Dedicated copy workers share file operations with the desktop service,
// but even a read of a preference can create or migrate its SQLite store.
// Set once at startup before accepting work. There is no runtime opt-in.
static METADATA_DISABLED: OnceLock<()> = OnceLock::new();

pub fn disable_desktop_metadata() {
    METADATA_DISABLED.get_or_init(|| ());
}

pub fn desktop_metadata_enabled() -> bool {
    METADATA_DISABLED.get().is_none()
}

pub fn metadata_db_path() -> Result<PathBuf, String> {
    if !desktop_metadata_enabled() {
        return Err("The transfer engine does not own desktop settings".into());
    }
    let fingerprint = MetadataEnvFingerprint::current();
    if let Some(path) = &fingerprint.explicit_db {
        return Ok(PathBuf::from(path));
    }

    let slot = CACHED_METADATA_DB_PATH.get_or_init(|| Mutex::new(None));
    if let Some((cached_fp, cached_path)) = slot
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .as_ref()
    {
        if cached_fp == &fingerprint && cached_path.exists() {
            return Ok(cached_path.clone());
        }
    }

    let candidates = app_data_dir_candidates();
    if candidates.is_empty() {
        return Err("Could not resolve an app data directory for settings".to_string());
    }

    let resolved = candidates
        .iter()
        .map(|candidate| candidate.join(METADATA_DB_NAME))
        .find(|candidate| candidate.exists())
        .unwrap_or_else(|| candidates[0].join(METADATA_DB_NAME));

    if resolved.exists() {
        *slot.lock().unwrap_or_else(|poisoned| poisoned.into_inner()) =
            Some((fingerprint, resolved.clone()));
    }

    Ok(resolved)
}

fn validate_key(key: &str) -> Result<(), String> {
    if key.trim().is_empty() {
        return Err("settings key cannot be empty".to_string());
    }

    Ok(())
}

/// A locked handle to the shared metadata connection for one database path.
/// Connections are opened once per path and reused: opening SQLite and
/// re-running schema creation on every settings read was a measurable cost
/// on hot paths such as thumbnail generation and transfer tuning.
pub type MetadataDb = MutexGuard<'static, Connection>;

static CONNECTIONS: OnceLock<Mutex<HashMap<PathBuf, &'static Mutex<Connection>>>> = OnceLock::new();

pub fn open_metadata_db() -> Result<MetadataDb, String> {
    let path = metadata_db_path()?;
    open_metadata_db_at(&path)
}

pub(crate) fn open_metadata_db_at(path: &Path) -> Result<MetadataDb, String> {
    Ok(writer_for(path)?
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner()))
}

/// The writing connection for `path`, opened and given its tables on first use.
fn writer_for(path: &Path) -> Result<&'static Mutex<Connection>, String> {
    let registry = CONNECTIONS.get_or_init(|| Mutex::new(HashMap::new()));
    let mut registry = registry
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if let Some(shared) = registry.get(path) {
        return Ok(*shared);
    }
    let connection = open_fresh_connection(path)?;
    let shared: &'static Mutex<Connection> = Box::leak(Box::new(Mutex::new(connection)));
    registry.insert(path.to_path_buf(), shared);
    Ok(shared)
}

/// A second connection to the same database, for reads only.
///
/// The connection that writes is held for a whole batch of cached facts, and
/// everything else that touched `metadata.db` waited behind it: a settings
/// read for a thumbnail, the cached facts of the next rows. With the journal
/// in WAL mode a reader on its own connection sees the last committed state
/// without waiting for the writer.
static READERS: OnceLock<Mutex<HashMap<PathBuf, &'static Mutex<Connection>>>> = OnceLock::new();

pub fn open_metadata_db_reader() -> Result<MetadataDb, String> {
    let path = metadata_db_path()?;
    open_metadata_db_reader_at(&path)
}

pub(crate) fn open_metadata_db_reader_at(path: &Path) -> Result<MetadataDb, String> {
    let registry = READERS.get_or_init(|| Mutex::new(HashMap::new()));
    let mut registry = registry
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let shared = match registry.get(path) {
        Some(shared) => *shared,
        None => {
            // The writer creates the file and its tables. It is only made to
            // exist here, not locked: a caller may be holding it.
            writer_for(path)?;
            let connection = open_reader_connection(path)?;
            let shared: &'static Mutex<Connection> = Box::leak(Box::new(Mutex::new(connection)));
            registry.insert(path.to_path_buf(), shared);
            shared
        }
    };
    drop(registry);
    Ok(shared
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner()))
}

fn open_reader_connection(path: &Path) -> Result<Connection, String> {
    let connection = Connection::open(path).map_err(|error| error.to_string())?;
    let _ = connection.busy_timeout(std::time::Duration::from_secs(5));
    let _ = connection.execute_batch(
        "PRAGMA temp_store = MEMORY;
         PRAGMA cache_size = -8000;",
    );
    // A statement that would change the database fails on this connection.
    connection
        .execute_batch("PRAGMA query_only = ON;")
        .map_err(|error| error.to_string())?;
    Ok(connection)
}

#[cfg(test)]
pub(crate) fn connection_is_cached(path: &Path) -> bool {
    CONNECTIONS.get().is_some_and(|registry| {
        registry
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .contains_key(path)
    })
}

fn open_fresh_connection(path: &Path) -> Result<Connection, String> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }

    let connection = Connection::open(path).map_err(|error| error.to_string())?;
    let _ = connection.busy_timeout(std::time::Duration::from_secs(5));
    let _ = connection.execute_batch(
        "PRAGMA journal_mode = WAL;
         PRAGMA synchronous = NORMAL;
         PRAGMA temp_store = MEMORY;
         PRAGMA cache_size = -8000;",
    );
    connection
        .execute("PRAGMA foreign_keys = ON", [])
        .map_err(|error| error.to_string())?;
    init_schema(&connection).map_err(|error| error.to_string())?;
    Ok(connection)
}

fn table_exists(connection: &Connection, name: &str) -> rusqlite::Result<bool> {
    let count: i64 = connection.query_row(
        "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = ?1",
        [name],
        |row| row.get(0),
    )?;
    Ok(count > 0)
}

fn init_schema(connection: &Connection) -> rusqlite::Result<()> {
    // Seed the default tags only when the table is first created. Seeding on
    // "table is empty" resurrected them every time a user deleted them all.
    let seed_tags = !table_exists(connection, "tags")?;
    connection.execute(
        "CREATE TABLE IF NOT EXISTS settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        )",
        [],
    )?;
    connection.execute(
        "CREATE TABLE IF NOT EXISTS tags (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL UNIQUE,
            color TEXT NOT NULL
        )",
        [],
    )?;
    connection.execute(
        "CREATE TABLE IF NOT EXISTS file_tags (
            file_path TEXT NOT NULL,
            tag_id INTEGER NOT NULL,
            PRIMARY KEY (file_path, tag_id),
            FOREIGN KEY (tag_id) REFERENCES tags(id) ON DELETE CASCADE
        )",
        [],
    )?;

    connection.execute_batch(
        "CREATE INDEX IF NOT EXISTS file_tags_nocase ON file_tags(file_path COLLATE NOCASE);
         CREATE TABLE IF NOT EXISTS file_annotations (
            file_path TEXT PRIMARY KEY NOT NULL,
            path_key TEXT NOT NULL,
            rating INTEGER NOT NULL CHECK(rating BETWEEN 0 AND 5),
            note TEXT NOT NULL
         );
         CREATE INDEX IF NOT EXISTS annotation_keys ON file_annotations(path_key);
         CREATE TABLE IF NOT EXISTS annotation_state (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            revision INTEGER NOT NULL
         );
         INSERT OR IGNORE INTO annotation_state (id, revision) VALUES (1, 0);",
    )?;

    // Cover every writer, including a move, a cascade when a label is deleted
    // and a second window still using a previous version of the app.
    crate::tags::init_label_revision(connection)?;

    // Lazy column values, keyed by the file's size and modified time so a changed file is read again.
    connection.execute(
        "CREATE TABLE IF NOT EXISTS entry_facts (
            path TEXT NOT NULL,
            kind TEXT NOT NULL,
            size INTEGER NOT NULL,
            modified TEXT NOT NULL,
            state TEXT NOT NULL,
            text TEXT NOT NULL,
            sort REAL,
            PRIMARY KEY (path, kind)
        )",
        [],
    )?;

    if seed_tags {
        seed_default_tags(connection)?;
    }

    Ok(())
}

fn seed_default_tags(connection: &Connection) -> rusqlite::Result<()> {
    for (name, color) in [
        ("Important", "#ff3b30"),
        ("Work", "#ff9500"),
        ("Personal", "#4cd964"),
        ("To Do", "#5ac8fa"),
        ("Later", "#007aff"),
    ] {
        connection.execute(
            "INSERT INTO tags (name, color) VALUES (?1, ?2)",
            [name, color],
        )?;
    }

    Ok(())
}

fn get_db_setting_at(path: &Path, key: &str) -> Result<Option<String>, String> {
    let connection = open_metadata_db_reader_at(path)?;
    let mut statement = connection
        .prepare_cached("SELECT value FROM settings WHERE key = ?1")
        .map_err(|error| error.to_string())?;
    statement
        .query_row([key], |row| row.get(0))
        .optional()
        .map_err(|error| error.to_string())
}

fn set_db_setting_at(path: &Path, key: &str, value: &str) -> Result<(), String> {
    let connection = open_metadata_db_at(path)?;
    let mut statement = connection
        .prepare_cached(
            "INSERT INTO settings (key, value) VALUES (?1, ?2)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value",
        )
        .map_err(|error| error.to_string())?;
    statement
        .execute([key, value])
        .map_err(|error| error.to_string())?;

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::OsString;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_db(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile-settings-{name}-{nanos}.db"))
    }

    fn temp_dir(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile-settings-{name}-{nanos}"))
    }

    struct EnvVarGuard {
        name: &'static str,
        original: Option<OsString>,
    }

    impl EnvVarGuard {
        fn set(name: &'static str, value: &Path) -> Self {
            let original = std::env::var_os(name);
            std::env::set_var(name, value);
            Self { name, original }
        }

        fn remove(name: &'static str) -> Self {
            let original = std::env::var_os(name);
            std::env::remove_var(name);
            Self { name, original }
        }
    }

    impl Drop for EnvVarGuard {
        fn drop(&mut self) {
            if let Some(value) = &self.original {
                std::env::set_var(self.name, value);
            } else {
                std::env::remove_var(self.name);
            }
        }
    }

    #[test]
    fn online_only_permission_tracks_committed_changes_immediately() {
        use crate::file_attributes::{leave_unread_with, READ_ONLINE_ONLY_SETTING_KEY};
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db("online-only");
        let _env = EnvVarGuard::set(METADATA_DB_ENV, &db);
        let key = READ_ONLINE_ONLY_SETTING_KEY.to_owned();
        const OFFLINE: u32 = 0x1000;
        set_db_setting(key.clone(), "false".into()).unwrap();
        assert!(leave_unread_with(OFFLINE));
        set_db_settings(&[(key.clone(), "true".into())]).unwrap();
        assert!(!leave_unread_with(OFFLINE));
        let enabled = HashMap::from([(key.clone(), Some("true".into()))]);
        let remove = HashMap::from([(key.clone(), None)]);
        assert!(!update_db_settings(&remove, &remove).unwrap());
        assert!(!leave_unread_with(OFFLINE));
        assert!(update_db_settings(&enabled, &remove).unwrap());
        assert!(leave_unread_with(OFFLINE));
        set_db_setting(key, "true".into()).unwrap();
        assert!(!leave_unread_with(OFFLINE));
        crate::file_attributes::invalidate_online_only_setting();
        let _ = std::fs::remove_file(db);
    }

    #[test]
    fn settings_round_trip_uses_metadata_db_table() {
        let db = temp_db("round-trip");

        set_db_setting_at(&db, "workspace", r#"{"path":"C:\\Users\\test"}"#).expect("set");
        let value = get_db_setting_at(&db, "workspace").expect("get");

        assert_eq!(value.as_deref(), Some(r#"{"path":"C:\\Users\\test"}"#));
        assert_eq!(get_db_setting_at(&db, "missing").expect("missing"), None);

        let connection = Connection::open(&db).expect("open");
        let table_count: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'settings'",
                [],
                |row| row.get(0),
            )
            .expect("query table");
        assert_eq!(table_count, 1);

        let _ = std::fs::remove_file(db);
    }

    #[test]
    fn guarded_settings_batch_never_overwrites_a_concurrent_edit() {
        let path = temp_db("guarded");
        let keys = ["theme".to_string(), "workspace".to_string()];
        let empty = get_db_settings_at(&path, &keys).unwrap();
        let changes = HashMap::from([
            ("theme".to_string(), Some("dark".to_string())),
            ("workspace".to_string(), Some(String::new())),
        ]);
        assert!(update_db_settings_at(&path, &empty, &changes).unwrap());
        assert_eq!(get_db_settings_at(&path, &keys).unwrap(), changes);
        let another_window = open_fresh_connection(&path).unwrap();
        another_window
            .execute(
                "UPDATE settings SET value = 'light' WHERE key = 'theme'",
                [],
            )
            .unwrap();
        assert!(!update_db_settings_at(&path, &changes, &empty).unwrap());
        let newer = get_db_settings_at(&path, &keys).unwrap();
        assert_eq!(newer["theme"].as_deref(), Some("light"));
        assert_eq!(newer["workspace"].as_deref(), Some(""));
        assert!(update_db_settings_at(&path, &newer, &empty).unwrap());
        assert_eq!(get_db_settings_at(&path, &keys).unwrap(), empty);
    }

    #[test]
    fn failing_sql_rolls_back_the_entire_settings_batch() {
        let path = temp_db("rollback");
        let keys = [
            "theme".to_string(),
            "undo".to_string(),
            "details".to_string(),
        ];
        let before = get_db_settings_at(&path, &keys).unwrap();
        let changes = keys
            .iter()
            .map(|key| (key.clone(), Some(key.to_string())))
            .collect();
        let connection = open_fresh_connection(&path).unwrap();
        connection.execute_batch(
            "CREATE TRIGGER interrupt_import AFTER INSERT ON settings
             WHEN (SELECT count(*) FROM settings) = 2 BEGIN SELECT RAISE(ABORT, 'test interruption'); END;"
        ).unwrap();
        let error = update_db_settings_at(&path, &before, &changes).unwrap_err();
        assert!(error.contains("test interruption"), "{error}");
        assert_eq!(get_db_settings_at(&path, &keys).unwrap(), before);
        connection
            .execute_batch("DROP TRIGGER interrupt_import;")
            .unwrap();
        assert!(update_db_settings_at(&path, &HashMap::new(), &changes).unwrap());
        assert_eq!(get_db_settings_at(&path, &keys).unwrap(), changes);
    }

    #[test]
    fn invalid_or_partially_guarded_settings_batches_are_rejected() {
        let path = temp_db("batch-invalid");
        let empty = HashMap::new();
        let before = HashMap::from([("theme".to_string(), None)]);
        let different = HashMap::from([("other".to_string(), None)]);
        let bad = HashMap::from([("".to_string(), None)]);
        let many = (0..257).map(|n| (n.to_string(), None)).collect();
        for (expected, changes) in [
            (&empty, &empty),
            (&before, &different),
            (&empty, &bad),
            (&bad, &before),
            (&empty, &many),
        ] {
            assert!(update_db_settings_at(&path, expected, changes).is_err());
        }
        assert!(!path.exists());
    }

    #[test]
    fn batch_settings_return_present_and_missing_values() {
        let db = temp_db("batch");
        set_db_setting_at(&db, "theme", "dark").expect("set theme");
        set_db_setting_at(&db, "previewVisible", "false").expect("set preview");

        let values = get_db_settings_at(
            &db,
            &[
                "theme".to_string(),
                "previewVisible".to_string(),
                "missing".to_string(),
            ],
        )
        .expect("get batch");

        assert_eq!(
            values.get("theme").and_then(|value| value.as_deref()),
            Some("dark")
        );
        assert_eq!(
            values
                .get("previewVisible")
                .and_then(|value| value.as_deref()),
            Some("false")
        );
        assert_eq!(values.get("missing"), Some(&None));

        let _ = std::fs::remove_file(db);
    }

    #[test]
    fn setting_keys_must_not_be_empty() {
        assert!(validate_key("workspace").is_ok());
        assert!(validate_key("  ").is_err());
    }

    #[test]
    fn default_tags_are_seeded_once_not_resurrected() {
        let path = temp_db("seed-once");
        {
            let connection = open_metadata_db_at(&path).expect("open");
            let seeded: i64 = connection
                .query_row("SELECT COUNT(*) FROM tags", [], |row| row.get(0))
                .unwrap();
            assert_eq!(seeded, 5);
            connection.execute("DELETE FROM tags", []).unwrap();
        }
        let connection = open_metadata_db_at(&path).expect("reopen");
        let after: i64 = connection
            .query_row("SELECT COUNT(*) FROM tags", [], |row| row.get(0))
            .unwrap();
        assert_eq!(after, 0, "deleting every tag must stick across reopens");
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn repeated_opens_reuse_one_connection_per_path() {
        let path = temp_db("shared-connection");
        assert!(!connection_is_cached(&path));
        {
            let _first = open_metadata_db_at(&path).expect("open");
        }
        assert!(connection_is_cached(&path));
        let second = open_metadata_db_at(&path).expect("reopen");
        // The reopened handle is the same connection: a temp table created on
        // the first handle is still visible on the second.
        second
            .execute("CREATE TEMP TABLE IF NOT EXISTS probe (x INTEGER)", [])
            .unwrap();
        drop(second);
        let third = open_metadata_db_at(&path).expect("third open");
        let probe: i64 = third
            .query_row(
                "SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'probe'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(
            probe, 1,
            "temp tables live on the connection, so a fresh connection would lose it"
        );
        let _ = std::fs::remove_file(&path);
    }

    /// Users' data is found by this name. A different value would start every
    /// installation with empty settings.
    #[test]
    fn the_app_identifier_is_the_name_existing_data_is_stored_under() {
        assert_eq!(APP_IDENTIFIER, "com.simplefile.desktop");
        assert_eq!(sumafile_transfer::app_data::APP_IDENTIFIER, APP_IDENTIFIER);
    }

    #[test]
    fn the_reader_sees_what_the_writer_committed_and_cannot_write() {
        let path = temp_db("reader");
        set_db_setting_at(&path, "theme", "dark").expect("set");
        assert_eq!(
            get_db_setting_at(&path, "theme").expect("get").as_deref(),
            Some("dark")
        );
        set_db_setting_at(&path, "theme", "light").expect("set again");
        assert_eq!(
            get_db_setting_at(&path, "theme").expect("get").as_deref(),
            Some("light"),
            "a read after a write returns the written value"
        );

        let reader = open_metadata_db_reader_at(&path).expect("reader");
        let refused = reader.execute(
            "INSERT INTO settings (key, value) VALUES ('from-reader', '1')",
            [],
        );
        assert!(refused.is_err(), "the reader is read-only");
        drop(reader);
        assert_eq!(get_db_setting_at(&path, "from-reader").expect("get"), None);
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn a_read_does_not_wait_for_the_connection_that_writes() {
        let path = temp_db("reader-not-blocked");
        set_db_setting_at(&path, "theme", "dark").expect("set");

        // Someone holds the writing connection, as a batch of cached facts does.
        let writer = open_metadata_db_at(&path).expect("writer");
        let read_path = path.clone();
        let (sender, receiver) = std::sync::mpsc::channel();
        let reading = std::thread::spawn(move || {
            let _ = sender.send(get_db_setting_at(&read_path, "theme"));
        });
        let read = receiver
            .recv_timeout(std::time::Duration::from_secs(10))
            .expect("the read finished while the writer was held");
        assert_eq!(read.expect("get").as_deref(), Some("dark"));
        drop(writer);
        reading.join().unwrap();
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn a_reader_can_be_opened_while_the_writer_is_held() {
        let path = temp_db("reader-first-open");
        let writer = open_metadata_db_at(&path).expect("writer");
        // The first reader for a path must not need the writer's lock.
        let reader = open_metadata_db_reader_at(&path).expect("reader");
        let count: i64 = reader
            .query_row("SELECT COUNT(*) FROM settings", [], |row| row.get(0))
            .expect("the tables exist");
        assert_eq!(count, 0);
        drop(reader);
        drop(writer);
        let _ = std::fs::remove_file(&path);
    }

    #[cfg(windows)]
    #[test]
    fn metadata_db_path_prefers_stable_compatibility_folder() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let root = temp_dir("stable-appdata");
        let roaming = root.join("roaming");
        let local = root.join("local");
        let stable = roaming.join(APP_IDENTIFIER).join(METADATA_DB_NAME);
        let product = roaming.join(PRODUCT_NAME).join(METADATA_DB_NAME);
        let legacy = roaming.join(LEGACY_PRODUCT_NAME).join(METADATA_DB_NAME);
        std::fs::create_dir_all(stable.parent().expect("stable parent")).expect("stable dir");
        std::fs::create_dir_all(product.parent().expect("product parent")).expect("product dir");
        std::fs::create_dir_all(legacy.parent().expect("legacy parent")).expect("legacy dir");
        std::fs::write(&stable, b"stable").expect("stable db");
        std::fs::write(&product, b"product").expect("product db");
        std::fs::write(&legacy, b"legacy").expect("legacy db");

        let _metadata = EnvVarGuard::remove(METADATA_DB_ENV);
        let _override_dir = EnvVarGuard::remove(APP_DATA_DIR_ENV);
        let _app_data = EnvVarGuard::set("APPDATA", &roaming);
        let _local_app_data = EnvVarGuard::set("LOCALAPPDATA", &local);

        assert_eq!(metadata_db_path().expect("metadata path"), stable);

        let _ = std::fs::remove_dir_all(root);
    }

    #[cfg(windows)]
    #[test]
    fn metadata_db_path_falls_back_to_legacy_simplefile_database() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let root = temp_dir("legacy-appdata");
        let roaming = root.join("roaming");
        let local = root.join("local");
        let legacy = roaming.join(LEGACY_PRODUCT_NAME).join(METADATA_DB_NAME);
        std::fs::create_dir_all(legacy.parent().expect("legacy parent")).expect("legacy dir");
        std::fs::write(&legacy, b"legacy").expect("legacy db");

        let _metadata = EnvVarGuard::remove(METADATA_DB_ENV);
        let _override_dir = EnvVarGuard::remove(APP_DATA_DIR_ENV);
        let _app_data = EnvVarGuard::set("APPDATA", &roaming);
        let _local_app_data = EnvVarGuard::set("LOCALAPPDATA", &local);

        assert_eq!(metadata_db_path().expect("metadata path"), legacy);

        let _ = std::fs::remove_dir_all(root);
    }
}
