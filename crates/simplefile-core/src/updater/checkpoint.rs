//! The service extracted by Setup has no IPC, plugins, migrations or writable
//! connection. It checks the stopped installation under the maintenance gate.
use super::files::{self, present};
use super::transfers::CheckedTransfers;
use super::{configured_public_key, inventory, profile};
use rusqlite::{Connection, OpenFlags};
use std::io;
use std::path::{Path, PathBuf};

const INVALID: &str = "Could not verify the closed SumaFile workspace.";

pub fn verify_setup_checkpoint(checkpoint: &str) -> Result<(), String> {
    checked_database(checkpoint).map(|_| ())
}

fn checked_database(checkpoint: &str) -> Result<PathBuf, String> {
    if checkpoint.len() != 128
        || !checkpoint
            .bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
    {
        return Err(INVALID.into());
    }
    let (profile, transfers) = checkpoint.split_at(64);
    CheckedTransfers::confirm(Some(transfers))?;
    let path = crate::settings_store::metadata_db_path().map_err(|_| INVALID)?;
    if saved(&path).map_err(|_| INVALID)? != profile {
        return Err(INVALID.into());
    }
    Ok(path)
}

// The extracted target must be able to read this workspace without
// migration. The in-app caller cannot specify an executable, working
// directory, metadata location or plugin set over IPC.
pub fn verify_setup_trial(checkpoint: &str) -> Result<(), String> {
    let key = configured_public_key().ok_or(INVALID)?;
    let database = checked_database(checkpoint)?;
    let service = std::env::current_exe().map_err(|_| INVALID)?;
    let root = service.parent().ok_or(INVALID)?;
    inventory::with_trial(root, key, |app| run_reader(app, &database, checkpoint)).map_err(|_| {
        "The new desktop could not verify the saved workspace and transfers.".to_owned()
    })
}

fn run_reader(app: &Path, database: &Path, checkpoint: &str) -> io::Result<()> {
    use std::process::{Command, Stdio};
    use std::time::{Duration, Instant};
    let mut child = Command::new(app)
        .arg("--verify-setup-readers")
        .arg(checkpoint)
        .current_dir(app.parent().ok_or_else(files::invalid)?)
        .env("SIMPLEFILE_METADATA_DB", database)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let start = Instant::now();
    loop {
        if let Some(status) = child.try_wait()? {
            // An ordinary zero exit cannot confirm the read-only startup branch.
            return if status.code() == Some(42) {
                Ok(())
            } else {
                Err(files::invalid())
            };
        }
        if start.elapsed() >= Duration::from_secs(100) {
            // This is our private trial child, never an installed owner.
            child.kill()?;
            child.wait()?;
            return Err(io::ErrorKind::TimedOut.into());
        }
        std::thread::sleep(Duration::from_millis(50));
    }
}

fn sidecar(path: &Path, suffix: &str) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(suffix);
    PathBuf::from(name)
}

fn saved(path: &Path) -> io::Result<String> {
    let _folder = files::hold_root(path.parent().ok_or(io::ErrorKind::InvalidData)?)?;
    let _main = files::open_plain(path)?;
    let wal = sidecar(path, "-wal");
    let shm = sidecar(path, "-shm");
    if present(&sidecar(path, "-journal"))? {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let wal_pin = present(&wal)?
        .then(|| files::open_plain(&wal))
        .transpose()?;
    let shm_pin = present(&shm)?
        .then(|| files::open_plain(&shm))
        .transpose()?;
    let flags = OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NOFOLLOW;
    let db = if wal_pin
        .as_ref()
        .map(|file| file.metadata())
        .transpose()?
        .is_some_and(|m| m.len() > 0)
    {
        // A service exit can leave committed data only in the WAL. Never
        // open that database as immutable or reconstruct missing sidecars.
        if shm_pin.is_none() {
            return Err(io::ErrorKind::InvalidData.into());
        }
        Connection::open_with_flags(path, flags)
    } else {
        // SQLite would otherwise create empty -wal and -shm files, even
        // when asked only to read a completely checkpointed WAL database.
        let path = path
            .to_str()
            .ok_or(io::ErrorKind::InvalidData)?
            .replace('\\', "/")
            .replace('%', "%25")
            .replace('?', "%3F")
            .replace('#', "%23");
        Connection::open_with_flags(
            format!("file:/{path}?immutable=1"),
            flags | OpenFlags::SQLITE_OPEN_URI,
        )
    }
    .map_err(io::Error::other)?;
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA temp_store=MEMORY;")
        .map_err(io::Error::other)?;
    let regular: bool = db.query_row(
        "SELECT count(*)=1 FROM sqlite_schema WHERE type='table' AND name='settings' AND rootpage>0",
        [], |row| row.get(0),
    ).map_err(io::Error::other)?;
    if !regular {
        return Err(io::ErrorKind::InvalidData.into());
    }
    profile::digest(&db).map_err(io::Error::other)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn reads_closed_and_uncheckpointed_wal_profiles_without_creating_or_changing_files() {
        let mut nonce = [0; 12];
        getrandom::fill(&mut nonce).unwrap();
        let root =
            std::env::temp_dir().join(format!("Setup #{} %📁", crate::utils::hex_encode(nonce)));
        fs::create_dir(&root).unwrap();
        let path = root.join("metadata.db");
        let db = Connection::open(&path).unwrap();
        db.execute_batch(
            "PRAGMA journal_mode=WAL;
            CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT);
            PRAGMA wal_checkpoint(TRUNCATE);
            INSERT INTO settings VALUES ('lastPath', 'pending');",
        )
        .unwrap();
        let expected = profile::digest(&db).unwrap();
        let after_exit = root.join("after exit.db");
        for suffix in ["", "-wal", "-shm"] {
            fs::copy(sidecar(&path, suffix), sidecar(&after_exit, suffix)).unwrap();
        }
        drop(db);
        let snapshot = || -> std::collections::BTreeMap<_, _> {
            fs::read_dir(&root)
                .unwrap()
                .map(|entry| {
                    let path = entry.unwrap().path();
                    let bytes = fs::read(&path).unwrap();
                    (path, bytes)
                })
                .collect()
        };
        let before = snapshot();
        assert_eq!(saved(&path).unwrap(), expected);
        assert_eq!(saved(&after_exit).unwrap(), expected);
        assert_eq!(before, snapshot());
        fs::remove_file(sidecar(&after_exit, "-shm")).unwrap();
        assert!(saved(&after_exit).is_err());
        assert!(!sidecar(&after_exit, "-shm").exists());
        fs::write(sidecar(&path, "-journal"), b"unfinished").unwrap();
        assert!(saved(&path).is_err());
        fs::remove_dir_all(root).unwrap();
    }
}
