//! Return to the exact retained generation only during the same checked
//! handoff. There is no rollback command, arbitrary destination or retry.
use super::{inventory, Admission, Registration, SETUP};
use crate::updater::{checkpoint, files, is_newer_version};
use std::path::Path;
use windows_sys::Win32::Foundation::ERROR_SUCCESS;
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegSetValueExW, HKEY_CURRENT_USER, KEY_SET_VALUE, REG_SZ,
};

const BLOCKED: &str = "Could not confirm the previous installation. Run Setup to repair SumaFile.";

pub(super) struct Previous<'a> {
    pub(super) files: inventory::Installation<'a>,
    root: &'a Path,
    version: String,
}

impl<'a> Previous<'a> {
    pub(super) fn open(root: &'a Path, owner: &Registration, key: &str) -> Option<Self> {
        let version = inventory::previous_version(root).ok()?;
        if !is_newer_version(&owner.version, &version) {
            return None;
        }
        let files = inventory::Installation::retained(root, &version, owner.choices, key).ok()?;
        Some(Self {
            files,
            root,
            version,
        })
    }

    // The activated generation and its predecessor have remained pinned
    // across the entire launch. Setup still owns the user registration gate.
    pub(super) fn select(
        self,
        owner: &Registration,
        installed: inventory::Installation<'_>,
        key: &str,
        database: &Path,
    ) -> Result<(), String> {
        let root = owner
            .checked_folder(Some(Path::new(&owner.location)))
            .ok_or(BLOCKED)?;
        let parents = files::hold_root(root).map_err(|_| BLOCKED)?;
        let _lease = crate::installation::maintenance(parents.last().ok_or(BLOCKED)?)
            .map_err(|_| BLOCKED)?;
        let reader = self.root.join("SumaFile.exe");
        self.files.verify_retained().map_err(|_| BLOCKED)?;
        checkpoint::with_fallback_reader(&reader, database, |workspace| {
            self.replace(
                owner,
                installed,
                key,
                Registration::read,
                set_version,
                || workspace.verify(),
            )
        })
    }

    // From the first write until the final check the pending marker blocks
    // every participating launcher, including after process interruption.
    pub(super) fn replace(
        self,
        owner: &Registration,
        installed: inventory::Installation<'_>,
        key: &str,
        read: impl Fn() -> Option<Registration>,
        publish: impl FnOnce(&str) -> Result<(), String>,
        verify: impl Fn() -> Result<(), String>,
    ) -> Result<(), String> {
        let confirm = |expected: &Registration| -> Result<(), String> {
            verify()?;
            self.files.verify_retained().map_err(|_| BLOCKED)?;
            if read().as_ref() != Some(expected) {
                return Err(BLOCKED.into());
            }
            Ok(())
        };
        confirm(owner)?;
        installed
            .restore(&self.files, || {
                confirm(owner).map_err(std::io::Error::other)
            })
            .map_err(|_| BLOCKED)?;
        let root = Path::new(&owner.location);
        let restored = inventory::Installation::open(
            root,
            &self.version,
            owner.choices,
            key,
            Admission::Pending,
        )
        .map_err(|_| BLOCKED)?;
        if !restored.matches_retained(&self.files) {
            return Err(BLOCKED.into());
        }
        confirm(owner)?;
        publish(&self.version)?;
        let mut expected = owner.clone();
        expected.version.clone_from(&self.version);
        confirm(&expected)?;
        restored.complete_rollback().map_err(|_| BLOCKED)?;
        Ok(())
    }
}

// Never create an owner, change an install path or execute a registry
// command. This is the single version field committed last by Setup.
fn set_version(version: &str) -> Result<(), String> {
    let key: Vec<_> = SETUP.encode_utf16().chain([0]).collect();
    let name: Vec<_> = "DisplayVersion".encode_utf16().chain([0]).collect();
    let value: Vec<_> = version.encode_utf16().chain([0]).collect();
    let bytes = u32::try_from(value.len() * 2).map_err(|_| BLOCKED)?;
    let mut handle = std::ptr::null_mut();
    // SAFETY: fixed terminated key and an initialized output slot.
    let status = unsafe {
        RegOpenKeyExW(
            HKEY_CURRENT_USER,
            key.as_ptr(),
            0,
            KEY_SET_VALUE,
            &mut handle,
        )
    };
    if status != ERROR_SUCCESS {
        return Err(BLOCKED.into());
    }
    // SAFETY: live terminated strings and byte length including NUL.
    // Close the handle exactly once regardless of the write result.
    let status = unsafe {
        let result = RegSetValueExW(
            handle,
            name.as_ptr(),
            0,
            REG_SZ,
            value.as_ptr().cast(),
            bytes,
        );
        RegCloseKey(handle);
        result
    };
    if status != ERROR_SUCCESS {
        return Err(BLOCKED.into());
    }
    Ok(())
}
