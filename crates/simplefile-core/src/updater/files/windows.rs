use super::{invalid, io, File, Path};
use std::fs::OpenOptions;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Component, Prefix};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_DEVICE,
    FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT,
    FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_LIST_DIRECTORY,
    FILE_READ_ATTRIBUTES, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

pub(in crate::updater) fn hold_root(path: &Path) -> io::Result<Vec<File>> {
    if !path.is_absolute()
        || !matches!(path.components().next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_)))
        || path.components().any(|p| matches!(p, Component::ParentDir))
        || crate::utils::is_network_path(path)
    {
        return Err(invalid());
    }
    // Hold each ancestor against rename before resolving the next component.
    path.ancestors()
        .collect::<Vec<_>>()
        .into_iter()
        .rev()
        .map(hold_folder)
        .collect()
}

pub(in crate::updater) fn hold_folder(path: &Path) -> io::Result<File> {
    let file = OpenOptions::new()
        // An attributes-only handle does not exclude delete or rename on
        // Windows. Request directory read access so the share mask applies.
        .access_mode(FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    check(&file, true)?;
    Ok(file)
}

pub(in crate::updater) fn open_plain(path: &Path) -> io::Result<File> {
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    check_plain(&file)?;
    Ok(file)
}

pub(in crate::updater) fn check_plain(file: &File) -> io::Result<()> {
    check(file, false)?;
    if crate::file_ops::has_alternate_streams(file)? {
        return Err(invalid());
    }
    Ok(())
}

fn check(file: &File, folder: bool) -> io::Result<()> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the open file owns this handle for the call and info is writable.
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
        return Err(io::Error::last_os_error());
    }
    let flags = info.dwFileAttributes;
    if flags & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DEVICE | FILE_ATTRIBUTE_OFFLINE) != 0
        || (flags & FILE_ATTRIBUTE_DIRECTORY != 0) != folder
        || (!folder && info.nNumberOfLinks != 1)
    {
        return Err(invalid());
    }
    Ok(())
}
