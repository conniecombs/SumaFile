//! Match UpdateTransferInventory in the desktop. Only hash the already
//! validated queue files. Never follow the paths inside a transfer ticket.
use super::files::{self, invalid, present};
use crate::utils::hex_encode;
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
use std::fs::{self, File};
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
    pub(super) fn from_request(expected: Option<&'a str>) -> Result<Self, String> {
        let expected = expected
            .filter(|s| s.len() == 64 && lower_hex(s))
            .ok_or("Check saved transfers again before installing.")?;
        let root = sumafile_transfer::app_data::desktop_data_dir().ok_or(UNAVAILABLE)?;
        Ok(Self { expected, root })
    }

    // A fresh pin at each boundary. The preflight pin is dropped before
    // downloading, and the launch pin is kept until process creation returns.
    pub(super) fn pin(&self) -> Result<PinnedTransfers, String> {
        let (digest, pins) = PinnedTransfers::capture(&self.root)?;
        if digest != self.expected {
            return Err(CHANGED.into());
        }
        Ok(pins)
    }
}

pub(super) struct PinnedTransfers {
    members: Inventory,
    _files: Vec<File>,
}

impl PinnedTransfers {
    pub(super) fn capture(root: &Path) -> Result<(String, Self), String> {
        let members = Inventory::read(root).map_err(|_| UNAVAILABLE)?;
        let (digest, files) = members.hash_files().map_err(|_| UNAVAILABLE)?;
        Ok((
            digest,
            Self {
                members,
                _files: files,
            },
        ))
    }

    // Read sharing protects existing files, but a new ticket, lease, sidecar
    // or archive can still appear. Re-enumerate immediately at the decision.
    pub(super) fn verify_membership(&self) -> Result<(), String> {
        let current = Inventory::read(&self.members.root).map_err(|_| UNAVAILABLE)?;
        if current.files != self.members.files {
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

struct Inventory {
    root: PathBuf,
    files: BTreeSet<String>,
    folders: Vec<File>,
}

impl Inventory {
    fn read(data: &Path) -> io::Result<Self> {
        let mut inventory = Self {
            root: data.to_owned(),
            files: BTreeSet::new(),
            folders: files::hold_root(data)?,
        };
        inventory.queue(data, false)?;
        let background = data.join("background-v1");
        if present(&background)? {
            inventory.folders.push(files::hold_folder(&background)?);
            let profile = background.join("profile");
            inventory.folders.push(files::hold_folder(&profile)?);
            inventory.queue(&profile, true)?;
            inventory.history(&profile)?;
        }
        Ok(inventory)
    }

    fn queue(&mut self, owner: &Path, background: bool) -> io::Result<()> {
        let queue = owner.join("transfer-queue");
        if !background && !present(&queue)? {
            return Ok(());
        }
        self.folders.push(files::hold_folder(&queue)?);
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
        let relative = path.strip_prefix(&self.root).map_err(|_| invalid())?;
        let name = relative.to_str().ok_or_else(invalid)?.replace('\\', "/");
        if !self.files.insert(name) {
            return Err(invalid());
        }
        Ok(())
    }

    fn hash_files(&self) -> io::Result<(String, Vec<File>)> {
        let mut remaining = 4_u64 * 1024 * 1024 * 1024;
        let mut files = Vec::with_capacity(self.files.len());
        let mut hash = Sha256::new();
        hash.update(b"SumaFile update transfers v1\0");
        for name in &self.files {
            let mut file = files::open_plain(&self.root.join(name))?;
            let len = file.metadata()?.len();
            if len > 128 * 1024 * 1024 || len > remaining {
                return Err(invalid());
            }
            remaining -= len;
            hash.update(name.as_bytes());
            hash.update([0]);
            hash.update(files::hash(&mut file, len)?);
            files.push(file);
        }
        Ok((hex_encode(hash.finalize()), files))
    }
}

fn ticket(name: &str, suffix: &str) -> bool {
    name.strip_suffix(suffix)
        .is_some_and(|id| id.len() == 32 && lower_hex(id) && id.bytes().any(|b| b != b'0'))
}

#[cfg(test)]
mod tests;
