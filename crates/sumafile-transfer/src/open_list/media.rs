//! A drive letter surviving a restart says nothing about the medium behind it.
//! Bind once per letter, before creating files, and recheck before even looking
//! for folders. A missing folder on a replacement disk is not evidence of loss.
use super::Origin;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::Path;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) enum Stamp {
    Local(String),
    Remote,
    Unverified,
}

pub(crate) type Bindings = BTreeMap<char, Stamp>;

fn letter(path: &str) -> Option<char> {
    let path = path.strip_prefix(r"\\?\").unwrap_or(path);
    match path.as_bytes() {
        [drive, b':', b'\\' | b'/', ..] if drive.is_ascii_alphabetic() => {
            Some(drive.to_ascii_uppercase() as char)
        }
        _ => None,
    }
}

fn paths<'a>(
    sources: &'a [String],
    pairs: &'a [(String, String)],
) -> impl Iterator<Item = &'a str> {
    sources
        .iter()
        .chain(pairs.iter().flat_map(|(from, to)| [from, to]))
        .map(String::as_str)
}

pub(super) fn capture(destination: &Path, origin: &Origin) -> Bindings {
    if !cfg!(windows) {
        return Bindings::new();
    }
    let mut bindings = Bindings::new();
    let compact = origin
        .compact
        .iter()
        .flat_map(|names| std::iter::once(names.from.as_str()).chain(names.to.as_deref()));
    for drive in std::iter::once(destination.to_string_lossy().as_ref())
        .chain(paths(&origin.sources, &origin.pairs))
        .chain(compact)
        .filter_map(letter)
    {
        bindings.entry(drive).or_insert_with(|| current(drive));
    }
    bindings
}

pub(crate) fn matches(list: &crate::interrupted::ParsedList) -> bool {
    let Some(bindings) = &list.volumes else {
        // Versions 1 and 2 predate volume bindings.
        return true;
    };
    let covered = |path: &str| letter(path).is_none_or(|drive| bindings.contains_key(&drive));
    !bindings.is_empty()
        && covered(&list.destination.to_string_lossy())
        && paths(&list.sources, &list.pairs).all(covered)
        && list
            .folders
            .iter()
            .all(|folder| covered(&folder.to_string_lossy()))
        && bindings.iter().all(|(&drive, stamp)| {
            drive.is_ascii_uppercase() && *stamp != Stamp::Unverified && current(drive) == *stamp
        })
}

#[cfg(not(windows))]
fn current(_: char) -> Stamp {
    Stamp::Unverified
}

#[cfg(windows)]
fn current(drive: char) -> Stamp {
    use std::ptr::null_mut;
    use windows_sys::Win32::Storage::FileSystem::{
        GetDriveTypeW, GetVolumeInformationW, GetVolumeNameForVolumeMountPointW,
    };
    use windows_sys::Win32::System::WindowsProgramming::{
        DRIVE_FIXED, DRIVE_RAMDISK, DRIVE_REMOTE, DRIVE_REMOVABLE,
    };

    let root = [drive as u16, b':' as u16, b'\\' as u16, 0];
    // SAFETY: the drive root is NUL terminated. Never query a remote server.
    match unsafe { GetDriveTypeW(root.as_ptr()) } {
        DRIVE_REMOTE => return Stamp::Remote,
        DRIVE_FIXED | DRIVE_REMOVABLE | DRIVE_RAMDISK => {}
        _ => return Stamp::Unverified,
    }
    let mut guid = [0u16; 64];
    let mut serial = 0;
    // SAFETY: Windows returns a terminated GUID path in the supplied buffer.
    // Read the format serial through that path so both identify one volume.
    let ok = unsafe {
        GetVolumeNameForVolumeMountPointW(root.as_ptr(), guid.as_mut_ptr(), guid.len() as u32) != 0
            && GetVolumeInformationW(
                guid.as_ptr(),
                null_mut(),
                0,
                &mut serial,
                null_mut(),
                null_mut(),
                null_mut(),
                0,
            ) != 0
    };
    if !ok {
        return Stamp::Unverified;
    }
    let name = String::from_utf16_lossy(&guid)
        .trim_end_matches('\0')
        .to_ascii_lowercase();
    let key = blake3::hash(format!("{name}:{serial}").as_bytes());
    Stamp::Local(key.to_hex().to_string())
}
