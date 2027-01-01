//! Setup keeps a second, independently verifiable generation under its
//! private directory. Only the selected installation inventory ever moves
//! between generations. Registration and admission belong to the caller.
use super::{files, invalid, open_file_identity, Admission, Installation, Layout, PENDING};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Seek};
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;

#[cfg(test)]
mod tests;

impl<'a> Installation<'a> {
    pub(in crate::updater) fn retain(
        &self,
        dir: &'a Path,
        version: &str,
        key: &str,
    ) -> io::Result<Self> {
        self.verify_membership()?;
        // Inherit the private parent's permissions. Never merge with an
        // existing tree or resolve a child before its parent is pinned.
        let _ancestors = files::hold_root(dir.parent().ok_or_else(invalid)?)?;
        fs::create_dir(dir)?;
        let mut folders = vec![files::hold_folder(dir)?];
        let destination = |path: &Path| {
            path.strip_prefix(self.pins.root)
                .map(|relative| dir.join(relative))
                .map_err(|_| invalid())
        };
        // The ordered inventory places each parent before its children.
        for folder in self.pins.dirs.keys() {
            let path = destination(folder)?;
            fs::create_dir(&path)?;
            folders.push(files::hold_folder(&path)?);
        }
        for (path, source) in &self.pins.files {
            let mut target = OpenOptions::new()
                .create_new(true)
                .write(true)
                .share_mode(0)
                .open(destination(path)?)?;
            copy_contents(source, &mut target)?;
        }
        let saved = Self::retained(dir, version, self.choices, key)?;
        if !self.matches_retained(&saved) {
            return Err(invalid());
        }
        self.verify_membership()?;
        Ok(saved)
    }

    pub(in crate::updater) fn retained(
        dir: &'a Path,
        version: &str,
        choices: [bool; 6],
        key: &str,
    ) -> io::Result<Self> {
        let saved = Self::open(dir, version, choices, key, Admission::Current)?;
        saved.verify_retained()?;
        Ok(saved)
    }

    pub(in crate::updater) fn verify_retained(&self) -> io::Result<()> {
        self.pins.check_members(Layout::Trial)
    }

    pub(in crate::updater) fn matches_retained(&self, previous: &Self) -> bool {
        self.choices == previous.choices
            && self.manifest == previous.manifest
            && self.uninstaller == previous.uninstaller
    }

    pub(in crate::updater) fn complete_rollback(mut self) -> io::Result<()> {
        use std::os::windows::{fs::MetadataExt, io::AsRawHandle};
        use windows_sys::Win32::Foundation::ERROR_FILE_NOT_FOUND;
        use windows_sys::Win32::Storage::FileSystem::{
            FileDispositionInfo, SetFileInformationByHandle, DELETE, FILE_ATTRIBUTE_DEVICE,
            FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT,
            FILE_DISPOSITION_INFO, FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_ATTRIBUTES,
        };

        self.verify_membership()?;
        // Release only the marker's read pin. Its parent and every payload
        // file stay pinned while we reopen the same empty directory for DELETE.
        let path = self.pins.root.join(PENDING);
        let pin = self.pins.dirs.remove(&path).ok_or_else(invalid)?;
        let id = open_file_identity(&pin).ok_or_else(invalid)?;
        drop(pin);
        let marker = OpenOptions::new()
            .access_mode(DELETE | FILE_READ_ATTRIBUTES)
            .share_mode(0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(&path)?;
        let mask = FILE_ATTRIBUTE_DIRECTORY
            | FILE_ATTRIBUTE_DEVICE
            | FILE_ATTRIBUTE_OFFLINE
            | FILE_ATTRIBUTE_REPARSE_POINT;
        if marker.metadata()?.file_attributes() & mask != FILE_ATTRIBUTE_DIRECTORY
            || open_file_identity(&marker) != Some(id)
        {
            return Err(invalid());
        }

        // SAFETY: the checked handle and disposition are live throughout
        // the call. Windows refuses the operation if a child appeared.
        let remove = FILE_DISPOSITION_INFO { DeleteFile: true };
        if unsafe {
            SetFileInformationByHandle(
                marker.as_raw_handle(),
                FileDispositionInfo,
                (&raw const remove).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as u32,
            )
        } == 0
        {
            return Err(io::Error::last_os_error());
        }
        drop(marker);
        match fs::symlink_metadata(path) {
            Err(e) if e.raw_os_error() == Some(ERROR_FILE_NOT_FOUND as i32) => {
                self.verify_membership()
            }
            _ => Err(invalid()),
        }
    }

    /// Called under exclusive maintenance with the installed candidate and
    /// its authenticated predecessor. A layout change needs manual repair:
    /// rollback cannot create, rename or delete any payload path.
    pub(in crate::updater) fn restore(
        mut self,
        previous: &Self,
        confirm: impl FnOnce() -> io::Result<()>,
    ) -> io::Result<()> {
        let changes = self.changes(previous)?;
        // Acquire every writer without truncation before closing admission.
        // Keep the read pins for unchanged files and all ancestor pins.
        for change in &changes {
            let pin = self.pins.files.remove(&change.path).ok_or_else(invalid)?;
            let writer = open_writer(&change.path, pin, change.expected)?;
            self.pins.files.insert(change.path.clone(), writer);
        }
        self.verify_membership()?;
        previous.verify_retained()?;
        confirm()?;

        // Only Setup can remove the marker, after checking the restored
        // bytes, the registered owner and the stopped workspace again.
        let marker = self.pins.root.join(PENDING);
        fs::create_dir(&marker)?;
        let pin = files::hold_folder(&marker)?;
        self.pins.dirs.insert(marker, pin);
        self.verify_membership()?;
        for change in changes {
            let writer = self.pins.files.get_mut(&change.path).ok_or_else(invalid)?;
            files::check_plain(writer)?;
            copy_contents(change.source, writer)?;
        }
        Ok(())
    }

    fn changes<'p>(&self, previous: &'p Self) -> io::Result<Vec<Change<'p>>> {
        self.verify_membership()?;
        previous.verify_retained()?;
        if self.choices != previous.choices || self.pins.files.len() != previous.pins.files.len() {
            return Err(invalid());
        }
        let mut changes = Vec::new();
        for (path, current) in &self.pins.files {
            let relative = path.strip_prefix(self.pins.root).map_err(|_| invalid())?;
            let old = previous.pins.root.join(relative);
            let source = previous.pins.files.get(&old).ok_or_else(invalid)?;
            let expected = digest(current)?;
            if expected != digest(source)? {
                changes.push(Change {
                    path: path.clone(),
                    source,
                    expected,
                });
            }
        }
        if changes.is_empty() {
            return Err(invalid());
        }
        Ok(changes)
    }
}

struct Change<'p> {
    path: PathBuf,
    source: &'p File,
    expected: [u8; 32],
}

fn digest(pin: &File) -> io::Result<[u8; 32]> {
    let mut reader = pin.try_clone()?;
    reader.rewind()?;
    files::hash(&mut reader, pin.metadata()?.len())
}

fn open_writer(path: &Path, pin: File, expected: [u8; 32]) -> io::Result<File> {
    // Read-only pins exclude writers. Bridge the gap between handles by
    // matching both identity and bytes while the replacement is exclusive.
    let id = open_file_identity(&pin).ok_or_else(invalid)?;
    drop(pin);
    let writer = OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    files::check_plain(&writer)?;
    if open_file_identity(&writer) != Some(id) || digest(&writer)? != expected {
        return Err(invalid());
    }
    Ok(writer)
}

fn copy_contents(mut source: &File, target: &mut File) -> io::Result<()> {
    source.rewind()?;
    target.rewind()?;
    let len = source.metadata()?.len();
    if io::copy(&mut source, target)? != len {
        return Err(invalid());
    }
    target.set_len(len)?;
    target.sync_all()
}
