//! Match UpdateTransferInventory in the desktop. Only hash the already
//! validated queue files. Never follow the paths inside a transfer ticket.
use super::files::{self, invalid, present};
use crate::utils::hex_encode;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

const JOBS: usize = 16_384;
const UNAVAILABLE: &str = "Could not verify saved transfers. Setup was not started.";
const CHANGED: &str = "Saved transfers changed. Review the queue and check for updates again.";

pub(super) struct CheckedTransfers<'a> {
    pub(super) expected: &'a str,
    root: PathBuf,
}

impl<'a> CheckedTransfers<'a> {
    pub(super) fn confirm(expected: Option<&'a str>) -> Result<Self, String> {
        let expected = expected
            .filter(|s| s.len() == 64 && lower_hex(s))
            .ok_or("Check saved transfers again before installing.")?;
        let root = sumafile_transfer::app_data::desktop_data_dir().ok_or(UNAVAILABLE)?;
        let selected = Self { expected, root };
        selected.recheck()?;
        Ok(selected)
    }

    pub(super) fn recheck(&self) -> Result<(), String> {
        if digest(&self.root).map_err(|_| UNAVAILABLE)? != self.expected {
            return Err(CHANGED.into());
        }
        Ok(())
    }
}

fn lower_hex(value: &str) -> bool {
    value
        .bytes()
        .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
}

fn digest(data: &Path) -> io::Result<String> {
    let _root = files::hold_root(data)?;
    let mut inventory = Inventory {
        root: data,
        files: BTreeMap::new(),
        remaining: 4 * 1024 * 1024 * 1024,
    };
    inventory.queue(data, false)?;
    let background = data.join("background-v1");
    if present(&background)? {
        let _parent = files::hold_folder(&background)?;
        let profile = background.join("profile");
        let _owner = files::hold_folder(&profile)?;
        inventory.queue(&profile, true)?;
        inventory.history(&profile)?;
    }
    let mut hash = Sha256::new();
    hash.update(b"SumaFile update transfers v1\0");
    for (name, bytes) in inventory.files {
        hash.update(name.as_bytes());
        hash.update([0]);
        hash.update(bytes);
    }
    Ok(hex_encode(hash.finalize()))
}

struct Inventory<'a> {
    root: &'a Path,
    files: BTreeMap<String, [u8; 32]>,
    remaining: u64,
}

impl Inventory<'_> {
    fn queue(&mut self, owner: &Path, background: bool) -> io::Result<()> {
        let queue = owner.join("transfer-queue");
        if !background && !present(&queue)? {
            return Ok(());
        }
        let _pin = files::hold_folder(&queue)?;
        for (index, entry) in fs::read_dir(queue)?.enumerate() {
            let entry = entry?;
            let name = entry.file_name().into_string().map_err(|_| invalid())?;
            if index > 2 * JOBS
                || !(ticket(&name, ".queue")
                    || background && (name == "copy-index.db" || ticket(&name, ".busy")))
            {
                return Err(invalid());
            }
            self.add(&entry.path())?;
        }
        Ok(())
    }

    fn history(&mut self, profile: &Path) -> io::Result<()> {
        let mut archived = 0;
        for entry in fs::read_dir(profile)? {
            let entry = entry?;
            let name = entry.file_name().into_string().map_err(|_| invalid())?;
            match name.to_ascii_lowercase().as_str() {
                "copy-history.db"
                | "local-copy.owner"
                | "engine-session.bin"
                | "ordinary-release.sha256" => {}
                other if other.starts_with("legacy-") => {
                    archived += 1;
                    if archived > JOBS
                        || !name
                            .strip_prefix("legacy-")
                            .is_some_and(|id| ticket(id, ".saved"))
                    {
                        return Err(invalid());
                    }
                }
                other if other.starts_with("copy-history.db-") => return Err(invalid()),
                _ => continue,
            }
            self.add(&entry.path())?;
        }
        Ok(())
    }

    fn add(&mut self, path: &Path) -> io::Result<()> {
        let mut file = files::open_plain(path)?;
        let len = file.metadata()?.len();
        if len > 128 * 1024 * 1024 || len > self.remaining {
            return Err(invalid());
        }
        self.remaining -= len;
        let hash = files::hash(&mut file, len)?;
        let relative = path.strip_prefix(self.root).map_err(|_| invalid())?;
        let name = relative.to_str().ok_or_else(invalid)?.replace('\\', "/");
        if self.files.insert(name, hash).is_some() {
            return Err(invalid());
        }
        Ok(())
    }
}

fn ticket(name: &str, suffix: &str) -> bool {
    name.strip_suffix(suffix)
        .is_some_and(|id| id.len() == 32 && lower_hex(id) && id.bytes().any(|b| b != b'0'))
}

#[cfg(test)]
mod tests;
