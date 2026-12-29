//! Match the desktop's saved workspace at both ends of the download.
//! This is a consistency check. Only the pinned publisher key can authorize Setup.
use crate::settings_store::{open_metadata_db, open_metadata_db_reader};
use crate::utils::hex_encode;
use rusqlite::{Connection, TransactionBehavior};
use sha2::{Digest, Sha256};

// UpdateWorkspaceCheckpoint.Digest in the desktop uses this order and
// signed little-endian UTF-8 byte lengths. -1 denotes a missing row.
pub(super) const READERS: [(&str, u16, u16); 6] = [
    ("workspace-layout", 1, 2),
    ("workspace-profiles", 1, 1),
    ("workspace-layouts", 1, 1),
    ("shortcutOverrides", 0, 1),
    ("commandSurface.layout", 1, 2),
    ("lastPath", 0, 0),
];
const CHANGED: &str =
    "The workspace or settings changed. Check for updates again before installing.";
const UNREADABLE: &str = "Could not verify saved settings. Setup was not started.";

pub(super) struct CheckedProfile<'a>(pub(super) &'a str);

impl<'a> CheckedProfile<'a> {
    pub(super) fn confirm(expected: Option<&'a str>) -> Result<Self, String> {
        let expected = expected
            .filter(|s| s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit()))
            .ok_or("Save the workspace and check for updates again before installing.")?;
        let connection = open_metadata_db_reader()?;
        let snapshot = connection.unchecked_transaction().map_err(|_| UNREADABLE)?;
        let profile = Self(expected);
        profile.verify(&snapshot)?;
        Ok(profile)
    }

    fn verify(&self, db: &Connection) -> Result<(), String> {
        if digest(db).map_err(|_| UNREADABLE)? != self.0 {
            return Err(CHANGED.into());
        }
        Ok(())
    }

    pub(super) fn launch(&self, start: impl FnOnce() -> Result<(), String>) -> Result<(), String> {
        let mut db = open_metadata_db()?;
        self.launch_at(&mut db, start)
    }

    fn launch_at(
        &self,
        db: &mut Connection,
        start: impl FnOnce() -> Result<(), String>,
    ) -> Result<(), String> {
        // No network waits under the writer lock. Keep other settings
        // writers out only through process creation. The read-only check
        // makes no changes and the transaction rolls back on every exit.
        let snapshot = db
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| UNREADABLE)?;
        self.verify(&snapshot)?;
        start()
    }
}

pub(super) fn digest(db: &Connection) -> rusqlite::Result<String> {
    let mut hash = Sha256::new();
    hash.update(b"SumaFile update profile v1\0");
    let mut statement = db.prepare(
        "SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB))<=1048576
                AND instr(value,char(0))=0 THEN value END FROM settings WHERE key=?1 LIMIT 2",
    )?;
    for (key, ..) in READERS {
        hash.update((key.len() as i32).to_le_bytes());
        hash.update(key.as_bytes());
        let mut rows = statement.query([key])?;
        if let Some(row) = rows.next()? {
            let value: String = row.get(0)?;
            hash.update((value.len() as i32).to_le_bytes());
            hash.update(value.as_bytes());
            if rows.next()?.is_some() {
                return Err(rusqlite::Error::InvalidQuery);
            }
        } else {
            hash.update((-1i32).to_le_bytes());
        }
    }
    Ok(hex_encode(hash.finalize()))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture() -> Connection {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch("CREATE TABLE settings(key TEXT, value TEXT)")
            .unwrap();
        db
    }

    #[test]
    fn matches_desktop_vectors_for_absent_empty_and_unicode_text() {
        let db = fixture();
        assert_eq!(
            digest(&db).unwrap(),
            "5120aaa44db5fe13396947fea3aaf55d871aeaf0dfe4234f56c86b2816ae2918"
        );
        db.execute("INSERT INTO settings VALUES ('lastPath','')", [])
            .unwrap();
        assert_eq!(
            digest(&db).unwrap(),
            "5b9908f25809efd104f5fa828ee7988bb73629ac6b1120cc4853d8df8b0dfaea"
        );
        db.execute("UPDATE settings SET value=?1", [r"R:\Café\📁"])
            .unwrap();
        assert_eq!(
            digest(&db).unwrap(),
            "1f239ce92cd3c930e08907e367937a919f49a81a6979dd231214d5c8255873dc"
        );
    }

    #[test]
    fn holds_the_writer_only_while_launching_and_releases_it_on_failure() {
        let mut nonce = [0; 16];
        getrandom::fill(&mut nonce).unwrap();
        let path = std::env::temp_dir().join(format!("setup-check-{}.db", hex_encode(nonce)));
        std::fs::File::create_new(&path).unwrap();
        {
            let mut db = Connection::open(&path).unwrap();
            db.execute_batch("CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)")
                .unwrap();
            let other = Connection::open(&path).unwrap();
            other.busy_timeout(std::time::Duration::ZERO).unwrap();
            let saved = digest(&db).unwrap();
            let write = || other.execute("INSERT INTO settings VALUES ('lastPath','new')", []);
            let result = CheckedProfile(&saved).launch_at(&mut db, || {
                assert_eq!(
                    write().unwrap_err().sqlite_error_code(),
                    Some(rusqlite::ErrorCode::DatabaseBusy)
                );
                Err("cancelled".into())
            });
            assert_eq!(result.unwrap_err(), "cancelled");
            assert_eq!(write().unwrap(), 1);
            assert_ne!(digest(&db).unwrap(), saved);
        }
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn a_changed_document_or_unreadable_row_prevents_launch() {
        let mut db = fixture();
        let saved = digest(&db).unwrap();
        let checked = CheckedProfile(&saved);
        for (key, ..) in READERS {
            db.execute("INSERT INTO settings VALUES (?1,'{}')", [key])
                .unwrap();
            assert_eq!(
                checked
                    .launch_at(&mut db, || panic!("started"))
                    .unwrap_err(),
                CHANGED
            );
            db.execute("DELETE FROM settings", []).unwrap();
        }
        db.execute("INSERT INTO settings VALUES ('unrelated','changed')", [])
            .unwrap();
        checked.launch_at(&mut db, || Ok(())).unwrap();
        db.execute("INSERT INTO settings VALUES ('lastPath',x'00')", [])
            .unwrap();
        assert_eq!(
            checked
                .launch_at(&mut db, || panic!("started"))
                .unwrap_err(),
            UNREADABLE
        );
        assert!(db.is_autocommit());
    }
}
