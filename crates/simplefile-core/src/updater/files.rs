//! Read-only pins shared by the updater and Setup's extracted reader.
use sha2::{Digest, Sha256};
use std::fs::{self, File};
use std::io::{self, Read};
use std::path::Path;

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub(super) use windows::{check_plain, hold_folder, hold_root, open_plain};

pub(super) fn invalid() -> io::Error {
    io::ErrorKind::InvalidData.into()
}

pub(super) fn present(path: &Path) -> io::Result<bool> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e),
    }
}

pub(super) fn hash(file: &mut File, len: u64) -> io::Result<[u8; 32]> {
    let mut hash = Sha256::new();
    let mut buffer = [0u8; 32 * 1024];
    let mut left = len;
    while left != 0 {
        let n = buffer.len().min(left as usize);
        file.read_exact(&mut buffer[..n])?;
        hash.update(&buffer[..n]);
        left -= n as u64;
    }
    Ok(hash.finalize().into())
}

#[cfg(not(windows))]
mod portable {
    use super::*;

    pub(in crate::updater) fn hold_root(path: &Path) -> io::Result<Vec<File>> {
        hold_folder(path).map(|file| vec![file])
    }

    pub(in crate::updater) fn hold_folder(path: &Path) -> io::Result<File> {
        if !path.symlink_metadata()?.is_dir() {
            return Err(invalid());
        }
        File::open(path)
    }

    pub(in crate::updater) fn open_plain(path: &Path) -> io::Result<File> {
        if !path.symlink_metadata()?.is_file() {
            return Err(invalid());
        }
        File::open(path)
    }
}

#[cfg(not(windows))]
pub(super) use portable::{hold_folder, hold_root, open_plain};
