//! The copy's junction maker: preserves the mount-point record of a junction,
//! including a dangling target. The source is never followed. The new
//! directory is created and populated through one exclusive handle so a
//! competing entry cannot receive the reparse record. A new junction (Create
//! link, Paste as junction) is made by `links::make_junction`.
use std::ffi::OsStr;
use std::fs::{File, OpenOptions};
use std::io;
use std::mem::size_of;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle};
use std::path::Path;
use std::ptr::{null, null_mut};
use windows_sys::{
    Wdk::{Foundation::OBJECT_ATTRIBUTES, Storage::FileSystem::*},
    Win32::{
        Foundation::{RtlNtStatusToDosError, OBJ_CASE_INSENSITIVE, UNICODE_STRING},
        Storage::FileSystem::*,
        System::{
            Ioctl::{FSCTL_GET_REPARSE_POINT, FSCTL_SET_REPARSE_POINT},
            SystemServices::{IO_REPARSE_TAG_MOUNT_POINT, IO_REPARSE_TAG_SYMLINK},
            IO::{DeviceIoControl, IO_STATUS_BLOCK},
        },
    },
};

// FILE_CREATE returns the new object's handle atomically. Opening a
// directory again after creation could pick up a different object.
pub(super) fn create_directory(
    parent: &File,
    leaf: &OsStr,
    destination: &Path,
    access: u32,
) -> io::Result<File> {
    let mut name: Vec<u16> = leaf.encode_wide().collect();
    let size = u16::try_from(name.len() * 2).map_err(io::Error::other)?;
    let name = UNICODE_STRING {
        Length: size,
        MaximumLength: size,
        Buffer: name.as_mut_ptr(),
    };
    let attrs = OBJECT_ATTRIBUTES {
        Length: size_of::<OBJECT_ATTRIBUTES>() as u32,
        ObjectName: &name,
        RootDirectory: parent.as_raw_handle(),
        Attributes: OBJ_CASE_INSENSITIVE,
        ..Default::default()
    };
    let mut handle = null_mut();
    let mut status = IO_STATUS_BLOCK::default();
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::CreateDir, destination);
    let code = unsafe {
        NtCreateFile(
            &mut handle,
            access,
            &attrs,
            &mut status,
            null(),
            FILE_ATTRIBUTE_NORMAL,
            0,
            FILE_CREATE,
            FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_REPARSE_POINT,
            null(),
            0,
        )
    };
    if code < 0 {
        return Err(io::Error::from_raw_os_error(
            unsafe { RtlNtStatusToDosError(code) } as i32,
        ));
    }
    Ok(unsafe { File::from_raw_handle(handle) })
}

pub(super) fn copy_if_junction(src: &Path, dst: &Path) -> io::Result<bool> {
    let source = crate::links::open_link_itself(src)?;
    let mut record = [0u8; 16 * 1024]; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE
    let mut bytes = 0;
    // crash-point: FSCTL_GET_REPARSE_POINT reads the source's record and changes nothing
    if unsafe {
        DeviceIoControl(
            source.as_raw_handle(),
            FSCTL_GET_REPARSE_POINT,
            null(),
            0,
            record.as_mut_ptr().cast(),
            record.len() as u32,
            &mut bytes,
            null_mut(),
        )
    } == 0
    {
        return Err(io::Error::last_os_error());
    }
    let data = record
        .get(..bytes as usize)
        .ok_or(io::ErrorKind::InvalidData)?;
    let tag = data.first_chunk::<4>().copied().map(u32::from_le_bytes);
    if tag == Some(IO_REPARSE_TAG_SYMLINK) {
        return Ok(false);
    }
    if tag != Some(IO_REPARSE_TAG_MOUNT_POINT) || data.len() < 16 {
        return Err(io::Error::new(
            io::ErrorKind::Unsupported,
            "Unsupported link type; source retained",
        ));
    }
    // A drive mounted into a folder carries the same tag as a junction. Never
    // duplicate the operating system's volume mount or traverse its contents.
    let offset = 16 + u16::from_le_bytes([data[8], data[9]]) as usize;
    let length = u16::from_le_bytes([data[10], data[11]]) as usize;
    let target = data
        .get(offset..offset + length)
        .filter(|_| length.is_multiple_of(2))
        .ok_or(io::ErrorKind::InvalidData)?;
    let path: Vec<u16> = target
        .as_chunks::<2>()
        .0
        .iter()
        .copied()
        .map(u16::from_le_bytes)
        .collect();
    if String::from_utf16_lossy(&path)
        .to_ascii_lowercase()
        .starts_with(r"\??\volume{")
    {
        return Err(io::Error::new(
            io::ErrorKind::Unsupported,
            "A mounted drive cannot be copied as a junction; source retained",
        ));
    }
    let parent = dst.parent().ok_or(io::ErrorKind::InvalidInput)?;
    let parent = OpenOptions::new()
        .access_mode(FILE_TRAVERSE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(if parent.as_os_str().is_empty() {
            Path::new(".")
        } else {
            parent
        })?;
    let leaf = dst.file_name().ok_or(io::ErrorKind::InvalidInput)?;
    let folder = create_directory(&parent, leaf, dst, FILE_GENERIC_WRITE | DELETE)?;
    let mut written = 0;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
    if unsafe {
        DeviceIoControl(
            folder.as_raw_handle(),
            FSCTL_SET_REPARSE_POINT,
            data.as_ptr().cast(),
            bytes,
            null_mut(),
            0,
            &mut written,
            null_mut(),
        )
    } == 0
    {
        let error = io::Error::last_os_error();
        let remove = FILE_DISPOSITION_INFO { DeleteFile: true };
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Delete, dst);
        if unsafe {
            SetFileInformationByHandle(
                folder.as_raw_handle(),
                FileDispositionInfo,
                (&raw const remove).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as u32,
            )
        } == 0
        {
            return Err(io::Error::other(format!(
                "Set junction: {error}; clean up its empty staging directory: {}",
                io::Error::last_os_error()
            )));
        }
        return Err(error);
    }
    Ok(true)
}
