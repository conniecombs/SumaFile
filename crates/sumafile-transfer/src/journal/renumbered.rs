//! FAT and exFAT can reuse a directory entry's ID immediately after a rename.
//! Neither that ID nor the combination of length and rounded time proves
//! which file to restore or delete. Record the bytes of both participants.
use super::{FileIdentity, Record, FOLDER_RECORD, OWN_RECORD, RESUME_RECORD, REVIEW_RECORD};
use crate::staging;
use serde::{Deserialize, Serialize};
use std::borrow::Cow;
use std::fs::{self, OpenOptions};
use std::path::{Path, PathBuf};

// Older readers recognize the JSON but leave unknown versions alone. Keep
// the distinction between an own, folder and resumable record when decoding.
const VERIFIED_OWN: u32 = 5;
const VERIFIED_FOLDER: u32 = 6;
const VERIFIED_RESUME: u32 = 7;

impl Record {
    pub(super) fn for_storage(&self) -> Cow<'_, Self> {
        if self.look.is_none() {
            return Cow::Borrowed(self);
        }
        let version = match self.version {
            OWN_RECORD => VERIFIED_OWN,
            FOLDER_RECORD => VERIFIED_FOLDER,
            RESUME_RECORD => VERIFIED_RESUME,
            _ => return Cow::Borrowed(self),
        };
        Cow::Owned(Self {
            version,
            ..self.clone()
        })
    }

    pub(super) fn decode(line: &[u8]) -> Option<Self> {
        let mut record = serde_json::from_slice::<Self>(line).ok()?;
        let proven =
            record.backup.is_some() && record.look.is_some_and(|look| look.contents.is_some());
        record.version = match record.version {
            VERIFIED_OWN if proven => OWN_RECORD,
            VERIFIED_FOLDER if proven => FOLDER_RECORD,
            VERIFIED_RESUME if proven => RESUME_RECORD,
            // A legacy size-only record or incomplete upgrade must never
            // authorize cleanup, even if the old ID happens to match.
            VERIFIED_OWN | VERIFIED_FOLDER | VERIFIED_RESUME => REVIEW_RECORD,
            OWN_RECORD | FOLDER_RECORD | RESUME_RECORD if record.look.is_some() => REVIEW_RECORD,
            other => other,
        };
        Some(record)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub(super) struct ReplaceLook {
    backup_size: u64,
    backup_modified: i64,
    placed_size: u64,
    #[serde(default)]
    contents: Option<Contents>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
struct Contents {
    backup: [u8; 32],
    placed: [u8; 32],
}

// Do not discard a complete journal line when a digest is malformed.
// An earlier line may still grant cleanup of the staging file.
pub(super) fn decode_look<'de, D: serde::Deserializer<'de>>(
    input: D,
) -> Result<Option<ReplaceLook>, D::Error> {
    let value = serde_json::Value::deserialize(input)?;
    // Retain the record as unproven so decode() selects REVIEW_RECORD.
    Ok(Some(serde_json::from_value(value).unwrap_or(ReplaceLook {
        backup_size: 0,
        backup_modified: 0,
        placed_size: 0,
        contents: None,
    })))
}

impl ReplaceLook {
    pub(super) fn capture(
        original: &Path,
        original_id: FileIdentity,
        info: staging::Look,
        incoming: &Path,
        incoming_id: FileIdentity,
    ) -> Result<Self, String> {
        let backup_modified = info.modified.ok_or("Missing original modification time")?;
        let (backup_size, backup) = fingerprint(original, Some(original_id))?;
        if backup_size != info.size || !staging::looks_like(original, backup_size, backup_modified)
        {
            return Err("The original changed before replacement".into());
        }
        let (placed_size, placed) = fingerprint(incoming, Some(incoming_id))?;
        Ok(Self {
            backup_size,
            backup_modified,
            placed_size,
            contents: Some(Contents { backup, placed }),
        })
    }

    pub(super) fn matches_backup(&self, path: &Path) -> bool {
        staging::looks_like(path, self.backup_size, self.backup_modified)
            && self
                .contents
                .is_some_and(|c| fingerprint(path, None) == Ok((self.backup_size, c.backup)))
    }

    pub(super) fn matches_placed(&self, path: &Path) -> bool {
        self.hold_placed(path).is_ok()
    }

    fn hold_placed(&self, path: &Path) -> Result<fs::File, String> {
        let mut file = open(path, false)?;
        if digest(&mut file, None)? != (self.placed_size, self.placed_digest()?) {
            return Err("The published replacement changed".into());
        }
        Ok(file)
    }

    pub(super) fn restore(&self, path: &Path, destination: &Path) -> Result<(), String> {
        let _original = self.hold_backup(path)?;
        #[cfg(windows)]
        let result = staging::rename_handle_exclusive(&_original, destination);
        #[cfg(not(windows))]
        let result = super::rename_exclusive(path, destination);
        result.map_err(|e| format!("Restore interrupted replacement [{}]: {e}", path.display()))
    }

    fn hold_backup(&self, path: &Path) -> Result<fs::File, String> {
        let mut file = open(path, true)?;
        let contents = self.contents.ok_or("Missing original contents")?;
        if !staging::looks_like(path, self.backup_size, self.backup_modified)
            || digest(&mut file, None)? != (self.backup_size, contents.backup)
        {
            return Err("The replacement backup changed".into());
        }
        Ok(file)
    }

    pub(super) fn placed_digest(&self) -> Result<[u8; 32], String> {
        self.contents
            .map(|c| c.placed)
            .ok_or_else(|| "Missing replacement contents".into())
    }
}

// Before the first rename, verify the exact object previously selected.
// After a rename its ID is no longer useful. Finish verification even if
// the user cancels once publication may have occurred.
fn fingerprint(path: &Path, before: Option<FileIdentity>) -> Result<(u64, [u8; 32]), String> {
    digest(&mut open(path, false)?, before)
}

fn open(path: &Path, _backup: bool) -> Result<fs::File, String> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_FLAG_OPEN_REPARSE_POINT, FILE_GENERIC_READ, FILE_SHARE_READ,
            FILE_WRITE_ATTRIBUTES,
        };
        if _backup {
            options.access_mode(FILE_GENERIC_READ | FILE_WRITE_ATTRIBUTES | DELETE);
        }
        options
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let error = |e: std::io::Error| format!("Inspect replacement [{}]: {e}", path.display());
    if !fs::symlink_metadata(path).map_err(error)?.is_file() {
        return Err(format!("Expected a plain file [{}]", path.display()));
    }
    let file = options.open(path).map_err(error)?;
    let metadata = file.metadata().map_err(error)?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Err("Replacement is a reparse point".into());
        }
    }
    if !metadata.is_file() {
        return Err(format!("Replacement identity changed [{}]", path.display()));
    }
    Ok(file)
}

fn digest(file: &mut fs::File, before: Option<FileIdentity>) -> Result<(u64, [u8; 32]), String> {
    if before.is_some_and(|id| staging::open_file_identity(file) != Some(id)) {
        return Err("Replacement identity changed".into());
    }
    let metadata = file.metadata().map_err(|e| e.to_string())?;
    let digest = if before.is_some() {
        staging::hash_file_contents(file)?
    } else {
        staging::hash_file_contents_to_the_end(file)?
    };
    Ok((metadata.len(), digest))
}

/// A successful check grants cleanup of this exact backup. On FAT-family
/// volumes hold both files through deletion, even during a long read-back.
pub struct VerifiedBackup {
    path: PathBuf,
    #[cfg(windows)]
    pins: Option<(fs::File, fs::File)>,
}

impl Record {
    pub(super) fn verified_backup(&self) -> Result<VerifiedBackup, String> {
        self.check_review()?;
        let (path, _) = self.backup.as_ref().ok_or("Missing backup intent")?;
        let pins = if let Some(look) = self.look {
            let placed = look.hold_placed(&self.destination)?;
            let original = look.hold_backup(path)?;
            if !self.previous_name_absent() {
                return Err("The previous replacement name is occupied".into());
            }
            Some((original, placed))
        } else {
            if !self.backup_is_there() || !self.is_placed() {
                return Err("Could not verify the published replacement and its backup".into());
            }
            None
        };
        #[cfg(not(windows))]
        drop(pins);
        Ok(VerifiedBackup {
            path: path.clone(),
            #[cfg(windows)]
            pins,
        })
    }
}

impl VerifiedBackup {
    pub fn remove(self) -> Result<(), String> {
        #[cfg(windows)]
        if let Some((original, _placed)) = self.pins {
            return staging::delete_open_source(&original, &self.path);
        }
        staging::remove_file_or_link(&self.path, "destination backup")
    }
}
