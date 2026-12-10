//! Making links. The crash-point coverage check scans this file: every call
//! that changes the file system has its crash point just above it.

use super::{plain_target, IO_REPARSE_TAG_MOUNT_POINT};
use std::fs;
use std::path::Path;
use sumafile_transfer::ops::{crash_point, Op};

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
