//! Explicit, one-way upgrade of an isolated G1 pilot. Keep the same owner
//! handle throughout. Neither service generation accepts a fenced binding.
//! The v4 ticket, staging evidence, history and file contents never change.

use super::{catalog, store::Job, LocalCopyReceipt};
use catalog::error;
use rusqlite::{params, Connection};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_REPARSE_POINT,
    FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

const SHARED: &str = "shared-v1";
const INDEX: &str = "copy-index.db";

pub(super) fn prepare(profile: &Path, owner: &mut File, requested: &str) -> Result<(), String> {
    let Some(id) = std::env::var_os("SUMAFILE_COPY_MIGRATE_FROM") else {
        if requested != SHARED && exists(&profile.join("transfer-queue").join(INDEX))? {
            return Err("Mismatched local copy profile".into());
        }
        return Ok(());
    };
    if requested != SHARED {
        return Err("Migration requires a shared copy profile".into());
    }
    let id = id.into_string().map_err(|_| "Invalid migration ID")?;
    let stop = std::env::var("SUMAFILE_COPY_PILOT_CUT").ok();
    let stop_id = std::env::var("SUMAFILE_COPY_PILOT_CUT_ID").ok();
    migrate(profile, owner, &id, |point| {
        if stop.as_deref() == Some(point) && stop_id.as_ref().is_none_or(|want| want == &id) {
            std::process::exit(86);
        }
        Ok(())
    })
}

fn exists(path: &Path) -> Result<bool, String> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e.to_string()),
    }
}

pub(super) fn ordinary(file: &File) -> Result<(), String> {
    let meta = file.metadata().map_err(|e| e.to_string())?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the handle remains open and info is writable for this call.
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) };
    if ok == 0
        || info.nNumberOfLinks != 1
        || !meta.is_file()
        || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
    {
        return Err("The copy profile requires ordinary, unaliased files".into());
    }
    Ok(())
}

pub(super) fn pin(path: &Path) -> Result<File, String> {
    let handle = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| e.to_string())?;
    ordinary(&handle)?;
    Ok(handle)
}

// Before publication a G1 profile can contain only this one ticket and its
// bookkeeping. Check the whole queue before any change to the owner or index.
fn check_queue(folder: &Path, id: &str, fenced: bool) -> Result<(), String> {
    let ticket = format!("{id}.queue");
    let lease = format!("{id}.busy");
    let journal = format!("{ticket}-journal");
    for entry in fs::read_dir(folder).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        let name = entry
            .file_name()
            .into_string()
            .map_err(|_| "Unknown queue entry")?;
        if name == ticket || name == lease || (fenced && name == INDEX) {
            continue;
        }
        if name == journal || (fenced && name == "copy-index.db-journal") {
            // SQLite needs to delete a hot journal during recovery.
            pin(&entry.path())?;
            continue;
        }
        return Err("Migration requires a single isolated copy ticket".into());
    }
    Ok(())
}

fn persist(owner: &mut File, bytes: &[u8]) -> Result<(), String> {
    // crash-point: The migration checkpoints fence each call to persist.
    owner
        .write_all(bytes)
        .and_then(|_| owner.sync_all())
        .map_err(|e| e.to_string())
}

pub(super) fn migrate(
    profile: &Path,
    owner: &mut File,
    id: &str,
    checkpoint: impl Fn(&str) -> Result<(), String>,
) -> Result<(), String> {
    if !catalog::valid_id(id) || exists(&profile.join("local-copy.new"))? {
        return Err("Expected an existing single-ticket copy profile".into());
    }
    ordinary(owner)?;
    let mut marker = Vec::new();
    owner.rewind().map_err(|e| e.to_string())?;
    // A GUID, separator, proposal binding (SHA-256), and commit indicator.
    (&mut *owner)
        .take(99)
        .read_to_end(&mut marker)
        .map_err(|e| e.to_string())?;
    let first = marker == id.as_bytes();
    let published = marker == SHARED.as_bytes();
    let folder = profile.join("transfer-queue");
    if !published {
        if !first && !matches!(marker.len(), 97 | 98) {
            return Err("Mismatched local copy profile".into());
        }
        check_queue(&folder, id, !first)?;
    }
    let _ticket = pin(&folder.join(format!("{id}.queue")))?;
    let (mut job, input) = Job::for_migration(profile, id)?;
    let fence = format!("{id}!{}", input.fingerprint()?);
    let indexed = format!("{fence}+");
    let initializing = first || marker == fence.as_bytes();
    // The shared prefix is flushed before truncation. An interruption there
    // can leave a partial prefix, but only with the exact committed suffix.
    if !initializing
        && !published
        && !(0..=SHARED.len()).any(|n| {
            marker.starts_with(&SHARED.as_bytes()[..n]) && marker[n..] == indexed.as_bytes()[n..]
        })
    {
        return Err("Mismatched migration binding".into());
    }
    if first {
        checkpoint("migration-before-fence")?;
        persist(owner, &fence.as_bytes()[id.len()..])?;
        checkpoint("migration-fenced")?;
    }

    let path = folder.join(INDEX);
    if initializing && !exists(&path)? {
        File::create_new(&path).map_err(|e| e.to_string())?;
        checkpoint("migration-created")?;
    }
    let _index = pin(&path)?;
    job.index_for_migration(&path, &input, initializing, &checkpoint)?;
    if !published {
        if initializing {
            checkpoint("migration-committed")?;
            persist(owner, b"+")?;
        }
        checkpoint("migration-indexed")?;
        owner.rewind().map_err(|e| e.to_string())?;
        persist(owner, SHARED.as_bytes())?;
        checkpoint("migration-before-truncate")?;
        owner
            .set_len(SHARED.len() as u64)
            .and_then(|_| owner.sync_all())
            .map_err(|e| e.to_string())?;
        checkpoint("migration-bound")?;
    }
    owner.rewind().map_err(|e| e.to_string())
}

// This transaction writes only the attached catalog. A hot rollback journal
// leaves either an empty index or the complete import, never an admitted job
// without its replay entries or a review without its pending destination.
pub(super) fn index(
    db: &Connection,
    id: &str,
    binding: &str,
    initializing: bool,
    attempt: Option<&(LocalCopyReceipt, bool)>,
) -> Result<(), String> {
    let version: i64 = db
        .query_one("PRAGMA catalog.user_version", [], |r| r.get(0))
        .map_err(error)?;
    if version == 0 && initializing {
        catalog::initialize_schema(db, "catalog")?;
        db.execute(
            "CREATE TABLE catalog.migration(operation TEXT PRIMARY KEY, binding TEXT NOT NULL)",
            [],
        )
        .map_err(error)?;
        db.execute(
            "INSERT INTO catalog.migration VALUES(?1,?2)",
            params![id, binding],
        )
        .map_err(error)?;
        if let Some((receipt, acknowledged)) = attempt {
            let digest = &receipt.intent_digest;
            catalog::accept(db, id, digest, &receipt.destination)?;
            if receipt.sequence == 2 {
                catalog::append(db, id, digest, &receipt.status, Some(receipt))?;
            }
            if *acknowledged {
                catalog::append(db, id, digest, "acknowledged", None)?;
            }
        }
    } else if !(1..=4).contains(&version) {
        return Err("Missing or unsupported migration index".into());
    }
    let verified: bool = db
        .query_one(
            "SELECT operation=?1 AND binding=?2 FROM catalog.migration",
            params![id, binding],
            |r| r.get(0),
        )
        .map_err(error)?;
    if !verified {
        return Err("The shared profile was not migrated from this ticket".into());
    }
    catalog::validate_index(db, "catalog")?;
    Ok(())
}
