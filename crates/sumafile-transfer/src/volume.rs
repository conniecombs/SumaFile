//! Drive classification shared by the service and plugin transfer workers.
use std::path::Path;

/// Estimated data space when the destination stores this file in whole
/// allocation units. This excludes metadata, compression and sparse ranges.
pub fn allocation_bytes(bytes: u64, unit: Option<u64>) -> u64 {
    let Some(unit) = unit.filter(|v| *v > 1) else {
        return bytes;
    };
    bytes.div_ceil(unit).saturating_mul(unit)
}

/// File-system name fragments that mark a volume as backed by something
/// remote (cloud mounts, FUSE, network redirectors). Shared with `utils` so
/// drive listing, caching and multistream decisions agree.
const REMOTE_LIKE_FILE_SYSTEM_TOKENS: &[&str] = &[
    "network",
    "remote",
    "webdav",
    "air live drive",
    "airlivedrive",
    "googledrive",
    "virtual",
    "sshfs",
    "sftp",
    "fuse",
];

pub fn file_system_is_remote_like(file_system: &str) -> bool {
    let lower = file_system.to_ascii_lowercase();
    REMOTE_LIKE_FILE_SYSTEM_TOKENS
        .iter()
        .any(|token| lower.contains(token))
}

/// True only for a drive letter that Windows reports as a fixed disk and whose
/// filesystem is not a virtual/cloud mount. UNC paths, removable, remote and
/// unknown volumes are false, so callers fall back to sequential I/O.
pub fn is_local_fixed_volume(path: &Path) -> bool {
    is_local_disk(path, false)
}

/// An explicitly selected data location, never the queue, log, installer
/// or an authorization to use parallel I/O. Callers still check the exact
/// filesystem format and bind both parents before admitting any mutation.
pub fn is_local_data_volume(path: &Path) -> bool {
    is_local_disk(path, true)
}

fn is_local_disk(path: &Path, allow_removable: bool) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::GetDriveTypeW;
        use windows_sys::Win32::System::WindowsProgramming::{DRIVE_FIXED, DRIVE_REMOVABLE};

        let raw = path.to_string_lossy();
        let trimmed = raw.trim().trim_start_matches("\\\\?\\");
        let bytes = trimmed.as_bytes();
        if bytes.len() < 2 || bytes[1] != b':' {
            return false;
        }
        let letter = bytes[0].to_ascii_uppercase() as char;
        if !letter.is_ascii_alphabetic() {
            return false;
        }
        let root = format!("{letter}:\\");
        let wide: Vec<u16> = std::ffi::OsStr::new(&root)
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let drive_type = unsafe { GetDriveTypeW(wide.as_ptr()) };
        if drive_type != DRIVE_FIXED && !(allow_removable && drive_type == DRIVE_REMOVABLE) {
            return false;
        }
        !windows_volume_file_system(&wide)
            .as_deref()
            .is_some_and(is_remote_like_file_system)
    }
    #[cfg(not(windows))]
    {
        let _ = (path, allow_removable);
        false
    }
}
#[cfg(windows)]
pub fn windows_volume_file_system(wide_root: &[u16]) -> Option<String> {
    use std::ptr::null_mut;

    let mut file_system_name = [0u16; 260];
    let ok = unsafe {
        windows_sys::Win32::Storage::FileSystem::GetVolumeInformationW(
            wide_root.as_ptr(),
            null_mut(),
            0,
            null_mut(),
            null_mut(),
            null_mut(),
            file_system_name.as_mut_ptr(),
            file_system_name.len() as u32,
        ) != 0
    };

    if !ok {
        return None;
    }

    let len = file_system_name
        .iter()
        .position(|&c| c == 0)
        .unwrap_or(file_system_name.len());
    let value = String::from_utf16_lossy(&file_system_name[..len])
        .trim()
        .to_string();
    if value.is_empty() {
        None
    } else {
        Some(value)
    }
}

#[cfg(windows)]
fn is_remote_like_file_system(file_system: &str) -> bool {
    file_system_is_remote_like(file_system)
}
