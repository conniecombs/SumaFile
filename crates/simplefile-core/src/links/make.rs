//! Making links. The crash-point coverage check scans this file: every call
//! that changes the file system has its crash point just above it.

use super::{plain_target, IO_REPARSE_TAG_MOUNT_POINT};
use std::fs;
use std::path::{Path, PathBuf};
use sumafile_transfer::ops::{crash_point, Op};

/// What a symbolic link needs that a PC without Developer Mode lacks, and how
/// to turn it on.
pub const DEVELOPER_MODE_HINT: &str =
    "Symbolic links need Developer Mode on this PC (Settings > System > For developers).";

/// The kinds of link `create_link` makes.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NewLink {
    Hard,
    Symbolic,
    Junction,
}

impl NewLink {
    pub fn from_wire(name: &str) -> Option<Self> {
        match name {
            "hard" => Some(NewLink::Hard),
            "symbolic" => Some(NewLink::Symbolic),
            "junction" => Some(NewLink::Junction),
            _ => None,
        }
    }
}

/// The most names NTFS gives one file.
const MOST_NAMES: u32 = 1023;

/// Makes a link at `link_path` to `target` and returns its path. `target` is
/// kept as written for a symbolic link (relative or absolute); a hard link
/// and a junction go to the target itself. Every rule of the kind is checked
/// first and refused in words; a name that is taken is a `CONFLICT:`.
pub fn create_link(kind: NewLink, target: &str, link_path: &str) -> Result<PathBuf, String> {
    let link = PathBuf::from(link_path);
    // A path inside an archive, not an archive file: a link to `photos.zip`,
    // or one named `copy.zip`, is an ordinary link.
    if crate::archive::is_archive_virtual_path(link_path)
        || crate::archive::is_archive_virtual_path(target)
    {
        return Err("Links cannot be made inside an archive.".to_string());
    }
    if !link.is_absolute() {
        return Err(format!("A link needs a full path, not \"{link_path}\"."));
    }
    let name = link
        .file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .ok_or_else(|| format!("A link needs a name: \"{link_path}\"."))?;
    crate::file_ops::recovery::validate_name(&name)?;
    let folder = link
        .parent()
        .filter(|folder| fs::metadata(folder).is_ok_and(|meta| meta.is_dir()))
        .ok_or_else(|| {
            format!(
                "The folder does not exist: {}",
                link.parent().unwrap_or(&link).display()
            )
        })?;
    if sumafile_transfer::path_conflict::path_exists_no_follow(&link) {
        return Err(taken(&link));
    }
    let written = Path::new(target);
    let resolved = if written.is_absolute() {
        written.to_path_buf()
    } else {
        folder.join(written)
    };
    crate::file_ops::recovery::require_ordinary(&resolved)?;
    let Ok(target_meta) = fs::metadata(&resolved) else {
        return Err(format!("The target does not exist: {target}"));
    };
    match kind {
        NewLink::Hard => make_hard_link(&resolved, &target_meta, folder, &link)?,
        NewLink::Junction => {
            if !target_meta.is_dir() {
                return Err("Junctions are for folders.".to_string());
            }
            if !written.is_absolute() {
                return Err("A junction needs the full path of its folder.".to_string());
            }
            if crate::utils::is_network_path(&resolved) {
                return Err("Junctions point to folders on a local drive.".to_string());
            }
            if let Some(refusal) = junction_refusal(&link) {
                return Err(refusal.to_string());
            }
            make_junction(&link, &resolved)?;
        }
        NewLink::Symbolic => make_symbolic_link(written, target_meta.is_dir(), &link)?,
    }
    Ok(link)
}

fn taken(link: &Path) -> String {
    format!("CONFLICT: destination already exists: {}", link.display())
}

fn make_hard_link(
    target: &Path,
    target_meta: &fs::Metadata,
    folder: &Path,
    link: &Path,
) -> Result<(), String> {
    const SAME_DRIVE: &str = "Hard links need both names on the same NTFS drive.";
    if target_meta.is_dir() {
        return Err("Hard links are for files.".to_string());
    }
    let volume = |path: &Path| {
        sumafile_transfer::staging::file_identity(path)
            .ok()
            .map(|id| id.0)
    };
    if let (Some(there), Some(here)) = (volume(target), volume(folder)) {
        if there != here {
            return Err(SAME_DRIVE.to_string());
        }
    }
    if super::link_names(target)
        .count
        .is_some_and(|count| count >= MOST_NAMES)
    {
        return Err(format!(
            "This file already has {MOST_NAMES} names, the most NTFS allows."
        ));
    }
    crash_point(Op::Open, link);
    fs::hard_link(target, link).map_err(|error| match error.raw_os_error() {
        Some(17) => SAME_DRIVE.to_string(),
        Some(1142) => format!("This file already has {MOST_NAMES} names, the most NTFS allows."),
        Some(1 | 50) => "Hard links need an NTFS drive.".to_string(),
        _ if error.kind() == std::io::ErrorKind::AlreadyExists => taken(link),
        _ => format!("The hard link could not be made: {error}"),
    })
}

fn make_symbolic_link(target: &Path, is_dir: bool, link: &Path) -> Result<(), String> {
    crash_point(Op::Open, link);
    #[cfg(windows)]
    let made = if is_dir {
        std::os::windows::fs::symlink_dir(target, link)
    } else {
        // crash-point: the one above covers both kinds.
        std::os::windows::fs::symlink_file(target, link)
    };
    #[cfg(not(windows))]
    let made = {
        let _ = is_dir;
        // crash-point: the one above covers it.
        std::os::unix::fs::symlink(target, link)
    };
    made.map_err(|error| {
        if error.kind() == std::io::ErrorKind::AlreadyExists {
            taken(link)
        } else {
            symlink_error_message(&error)
        }
    })
}

/// What a failed symbolic link says. Only a missing right (error 1314) asks
/// for elevation; access denied is a folder that refuses, not a missing
/// right.
pub fn symlink_error_message(error: &std::io::Error) -> String {
    const ERROR_PRIVILEGE_NOT_HELD: i32 = 1314;
    if error.raw_os_error() == Some(ERROR_PRIVILEGE_NOT_HELD) {
        format!("NEEDS_ELEVATION: {DEVELOPER_MODE_HINT}")
    } else {
        format!("The symbolic link could not be made: {error}")
    }
}

/// Why a junction is not made at a destination on a network share: the
/// server would read its target on its own drives.
pub const JUNCTION_ON_A_SHARE: &str = "A junction cannot be made on a network share.";

/// Why a copy leaves out a drive mounted into a folder.
pub const MOUNTED_DRIVE_NOT_COPIED: &str = "A mounted drive is not copied.";

/// The most a reparse point may hold (MAXIMUM_REPARSE_DATA_BUFFER_SIZE).
const MAXIMUM_REPARSE_DATA: usize = 16 * 1024;

/// The reparse data of a junction to `target`, as `FSCTL_SET_REPARSE_POINT`
/// takes it: the tag, the data length, a reserved word, the offsets and
/// lengths of the substitute name (`\??\C:\…`) and of the print name
/// (`C:\…`), then both names in UTF-16, each with a NUL. A junction needs the
/// full path of its folder.
pub fn mount_point_reparse_buffer(target: &Path) -> Result<Vec<u8>, String> {
    let print = plain_target(target).to_string_lossy().into_owned();
    let bytes = print.as_bytes();
    let absolute =
        bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && bytes[2] == b'\\';
    if !absolute {
        return Err(format!(
            "A junction needs the full path of its folder, not \"{}\".",
            target.display()
        ));
    }
    let substitute: Vec<u16> = format!(r"\??\{print}").encode_utf16().collect();
    let print: Vec<u16> = print.encode_utf16().collect();
    let names = (substitute.len() + 1 + print.len() + 1) * 2;
    let data_length = 8 + names;
    if 8 + data_length > MAXIMUM_REPARSE_DATA {
        return Err("The junction's target is too long.".to_string());
    }
    let mut buffer = Vec::with_capacity(8 + data_length);
    buffer.extend_from_slice(&IO_REPARSE_TAG_MOUNT_POINT.to_le_bytes());
    buffer.extend_from_slice(&(data_length as u16).to_le_bytes());
    buffer.extend_from_slice(&0u16.to_le_bytes());
    buffer.extend_from_slice(&0u16.to_le_bytes());
    buffer.extend_from_slice(&((substitute.len() * 2) as u16).to_le_bytes());
    buffer.extend_from_slice(&(((substitute.len() + 1) * 2) as u16).to_le_bytes());
    buffer.extend_from_slice(&((print.len() * 2) as u16).to_le_bytes());
    for unit in substitute.iter().chain(&[0]).chain(&print).chain(&[0]) {
        buffer.extend_from_slice(&unit.to_le_bytes());
    }
    Ok(buffer)
}

/// Why no junction can be made at `destination`, or `None`.
pub fn junction_refusal(destination: &Path) -> Option<&'static str> {
    crate::utils::is_network_path(destination).then_some(JUNCTION_ON_A_SHARE)
}

#[cfg(test)]
thread_local! {
    static FAIL_NEXT_SET: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

/// The next reparse point set on this thread is refused, as Windows would
/// refuse it.
#[cfg(test)]
pub(crate) fn fail_next_set() {
    FAIL_NEXT_SET.with(|fail| fail.set(true));
}

/// Makes a junction at `link`, which must not exist, to the folder `target`
/// (a full path; it need not exist). There is no system call for it: an
/// empty folder is made and given the junction's reparse data. If that fails
/// the folder is removed again.
pub fn make_junction(link: &Path, target: &Path) -> Result<(), String> {
    let buffer = mount_point_reparse_buffer(target)?;
    crash_point(Op::CreateDir, link);
    fs::create_dir(link).map_err(|error| {
        if error.kind() == std::io::ErrorKind::AlreadyExists {
            format!("CONFLICT: destination already exists: {}", link.display())
        } else {
            format!("The junction could not be made: {error}")
        }
    })?;
    if let Err(error) = set_reparse_data(link, &buffer) {
        crash_point(Op::Delete, link);
        let _ = fs::remove_dir(link);
        return Err(format!("The junction could not be made: {error}"));
    }
    Ok(())
}

#[cfg(windows)]
fn set_reparse_data(folder: &Path, buffer: &[u8]) -> Result<(), String> {
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    };
    use windows_sys::Win32::System::IO::DeviceIoControl;
    const FSCTL_SET_REPARSE_POINT: u32 = 0x0009_00A4;

    #[cfg(test)]
    if FAIL_NEXT_SET.with(|fail| fail.replace(false)) {
        return Err("the reparse point was refused (test)".to_string());
    }
    let file = fs::OpenOptions::new()
        .write(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
        .open(folder)
        .map_err(|error| error.to_string())?;
    let mut returned = 0u32;
    crash_point(Op::Set, folder);
    // SAFETY: the handle stays open for the call, the input pointer and
    // length describe `buffer`, and there is no output buffer and no
    // overlapped I/O.
    let ok = unsafe {
        DeviceIoControl(
            file.as_raw_handle(),
            FSCTL_SET_REPARSE_POINT,
            buffer.as_ptr().cast(),
            buffer.len() as u32,
            std::ptr::null_mut(),
            0,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 {
        return Err(std::io::Error::last_os_error().to_string());
    }
    Ok(())
}

#[cfg(not(windows))]
fn set_reparse_data(_folder: &Path, _buffer: &[u8]) -> Result<(), String> {
    Err("junctions are made only on Windows".to_string())
}

#[cfg(test)]
mod tests;
