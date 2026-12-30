//! A new copy on a configured mount can keep its ownership record beside
//! the local pass list. The mount must never receive a fallback record
//! when the local directory is unavailable. Only the live lease can act
//! on a remote file. An interrupted receipt is evidence for review.
use super::OpenList;
use crate::ops::{crash_point, Op};
use crate::policy::Policy;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::PoisonError;

pub(super) struct Directory {
    path: PathBuf,
    #[cfg(windows)]
    pin: Option<fs::File>,
}

fn plain_directory(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return false;
        }
    }
    metadata.is_dir() && !metadata.is_symlink()
}

impl Directory {
    fn create(path: PathBuf, policy: &Policy) -> io::Result<Self> {
        // Check once per pass. A drive letter by itself cannot rule out
        // a junction to a share or a mount inside the profile.
        if !path.is_absolute()
            || policy.touches_mounted_cloud(&path)
            || (cfg!(windows) && !crate::volume::is_local_fixed_volume(&path))
        {
            return Err(io::Error::other("Expected a local transfer profile"));
        }
        for ancestor in path.ancestors().skip(1) {
            if !plain_directory(&fs::symlink_metadata(ancestor)?) {
                return Err(io::Error::other("Linked transfer profile"));
            }
        }
        // Never borrow an old task's receipts, even for a repeated ID.
        crash_point(Op::CreateDir, &path);
        fs::create_dir(&path)?;
        #[cfg(windows)]
        let pin = {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ, FILE_SHARE_WRITE,
            };
            let file = fs::File::options()
                .access_mode(FILE_READ_ATTRIBUTES)
                .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
                .open(&path)?;
            if !plain_directory(&file.metadata()?) {
                return Err(io::Error::other("Linked cloud receipt directory"));
            }
            Some(file)
        };
        Ok(Self {
            path,
            #[cfg(windows)]
            pin,
        })
    }
}

impl Drop for Directory {
    fn drop(&mut self) {
        #[cfg(windows)]
        drop(self.pin.take());
        // Only an empty directory created by this pass can go away.
        crash_point(Op::Delete, &self.path);
        let _ = fs::remove_dir(&self.path);
    }
}

impl OpenList {
    pub(crate) fn cloud_directory(&self, policy: &Policy) -> Result<PathBuf, String> {
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        if open.file.is_none() || open.broken {
            return Err("Cloud copy needs a working local transfer list".into());
        }
        if let Some(directory) = &open.cloud {
            return Ok(directory.path.clone());
        }
        let path = self.path.with_extension("cloud");
        let directory = Directory::create(path.clone(), policy)
            .map_err(|error| format!("Create local cloud copy records: {error}"))?;
        open.cloud = Some(directory);
        Ok(path)
    }
}

/// Called only while recovery holds the pass list. An unreadable receipt
/// or a torn write cannot prove that an interrupted copy is safe to replay.
/// No path from a local receipt is used to mutate the mount at startup.
pub(crate) fn pending(list: &Path) -> Option<PathBuf> {
    let path = list.with_extension("cloud");
    match fs::symlink_metadata(&path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => None,
        Ok(meta)
            if plain_directory(&meta)
                && fs::read_dir(&path).is_ok_and(|mut d| d.next().is_none()) =>
        {
            None
        }
        _ => Some(path),
    }
}
