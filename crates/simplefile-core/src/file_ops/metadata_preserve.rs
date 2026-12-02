use std::fs;
use std::path::Path;

/// Timestamps and the read-only bit from `src` applied to `dst` by path. Used for
/// directories and symlinks, and by callers without an open destination handle.
/// Files written through an open handle use `apply_basic_metadata_to_handle`.
///
/// Security descriptors are deliberately not copied: like Explorer, a copied
/// file inherits the permissions of the folder it lands in.
pub fn preserve_basic_metadata(src: &Path, dst: &Path) -> Result<(), String> {
    let metadata = fs::metadata(src).map_err(|e| format!("Failed to stat copied source: {e}"))?;
    let mut times = fs::FileTimes::new();
    if let Ok(accessed) = metadata.accessed() {
        times = times.set_accessed(accessed);
    }
    if let Ok(modified) = metadata.modified() {
        times = times.set_modified(modified);
    }
    set_path_times(dst, times).map_err(|e| format!("Failed to preserve file timestamps: {e}"))?;
    preserve_creation_time(&metadata, dst)?;
    fs::set_permissions(dst, metadata.permissions())
        .map_err(|e| format!("Failed to preserve permissions: {e}"))
}

/// Sets the times of the file or folder at `path`, following a link, through
/// a handle opened only for that. On Windows a folder opens only with backup
/// semantics, and asking for no more than attribute access also lets a
/// read-only file's times be set.
pub(crate) fn set_path_times(path: &Path, times: fs::FileTimes) -> std::io::Result<()> {
    #[cfg(windows)]
    let file = {
        use std::os::windows::fs::OpenOptionsExt;
        use winapi::um::winbase::FILE_FLAG_BACKUP_SEMANTICS;
        use winapi::um::winnt::FILE_WRITE_ATTRIBUTES;
        fs::OpenOptions::new()
            .access_mode(FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)?
    };
    #[cfg(not(windows))]
    let file = fs::File::open(path)?;
    file.set_times(times)
}

/// Apply the source's creation, access and write times and its read-only bit to
/// an open destination file in one call, and clear the hidden attribute that
/// marks an unpublished staging file. Call after the last write and flush: the
/// system stops updating a timestamp on a handle once it has been set
/// explicitly, so the values survive the close.
#[cfg(windows)]
pub fn apply_basic_metadata_to_handle(
    file: &fs::File,
    source: &fs::Metadata,
    clear_hidden: bool,
) -> Result<(), String> {
    use std::os::windows::fs::MetadataExt;
    use std::os::windows::io::AsRawHandle;
    use winapi::um::fileapi::{SetFileInformationByHandle, FILE_BASIC_INFO};
    use winapi::um::minwinbase::FileBasicInfo;
    use winapi::um::winbase::GetFileInformationByHandleEx;
    use winapi::um::winnt::{
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NORMAL, FILE_ATTRIBUTE_READONLY, LARGE_INTEGER,
    };

    let handle = file.as_raw_handle() as _;
    let mut info: FILE_BASIC_INFO = unsafe { std::mem::zeroed() };
    let got = unsafe {
        GetFileInformationByHandleEx(
            handle,
            FileBasicInfo,
            (&mut info as *mut FILE_BASIC_INFO).cast(),
            std::mem::size_of::<FILE_BASIC_INFO>() as u32,
        )
    };
    if got == 0 {
        return Err(format!(
            "Failed to read destination attributes: {}",
            std::io::Error::last_os_error()
        ));
    }

    fn large(value: u64) -> LARGE_INTEGER {
        let mut out: LARGE_INTEGER = unsafe { std::mem::zeroed() };
        unsafe {
            *out.QuadPart_mut() = value as i64;
        }
        out
    }

    info.CreationTime = large(source.creation_time());
    info.LastAccessTime = large(source.last_access_time());
    info.LastWriteTime = large(source.last_write_time());
    // Zero leaves the change time to the system.
    info.ChangeTime = large(0);
    let mut attributes = info.FileAttributes;
    if clear_hidden {
        attributes &= !FILE_ATTRIBUTE_HIDDEN;
    }
    if source.permissions().readonly() {
        attributes |= FILE_ATTRIBUTE_READONLY;
    } else {
        attributes &= !FILE_ATTRIBUTE_READONLY;
    }
    if attributes == 0 {
        attributes = FILE_ATTRIBUTE_NORMAL;
    }
    info.FileAttributes = attributes;

    let ok = unsafe {
        SetFileInformationByHandle(
            handle,
            FileBasicInfo,
            (&mut info as *mut FILE_BASIC_INFO).cast(),
            std::mem::size_of::<FILE_BASIC_INFO>() as u32,
        )
    };
    if ok == 0 {
        return Err(format!(
            "Failed to preserve file metadata: {}",
            std::io::Error::last_os_error()
        ));
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn apply_basic_metadata_to_handle(
    file: &fs::File,
    source: &fs::Metadata,
    _clear_hidden: bool,
) -> Result<(), String> {
    let times = fs::FileTimes::new()
        .set_accessed(source.accessed().map_err(|e| e.to_string())?)
        .set_modified(source.modified().map_err(|e| e.to_string())?);
    file.set_times(times)
        .map_err(|e| format!("Failed to preserve file timestamps: {e}"))?;
    file.set_permissions(source.permissions())
        .map_err(|e| format!("Failed to preserve permissions: {e}"))
}

#[cfg(windows)]
fn preserve_creation_time(metadata: &fs::Metadata, dst: &Path) -> Result<(), String> {
    use std::os::windows::fs::MetadataExt;
    use std::os::windows::io::AsRawHandle;
    use winapi::shared::minwindef::FILETIME;
    use winapi::um::fileapi::SetFileTime;

    if !metadata.is_file() {
        return Ok(());
    }

    let created = metadata.creation_time();
    let creation_time = FILETIME {
        dwLowDateTime: created as u32,
        dwHighDateTime: (created >> 32) as u32,
    };
    let file = fs::OpenOptions::new().write(true).open(dst).map_err(|e| {
        format!(
            "Failed to open destination to preserve creation time: {}",
            e
        )
    })?;
    let ok = unsafe {
        SetFileTime(
            file.as_raw_handle() as _,
            &creation_time,
            std::ptr::null(),
            std::ptr::null(),
        )
    };
    if ok == 0 {
        Err(format!(
            "Failed to preserve creation time: {}",
            std::io::Error::last_os_error()
        ))
    } else {
        Ok(())
    }
}

#[cfg(not(windows))]
fn preserve_creation_time(_metadata: &fs::Metadata, _dst: &Path) -> Result<(), String> {
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, SystemTime, UNIX_EPOCH};

    fn folder(name: &str) -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let folder = std::env::temp_dir().join(format!("sumafile-times-{name}-{nanos}"));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    /// A folder's times are set by path too: copied folders and extracted
    /// entries keep their times. Windows opens a folder only with backup
    /// semantics.
    #[test]
    fn times_are_set_by_path_on_a_folder_and_on_a_read_only_file() {
        let root = folder("by-path");
        let inner = root.join("inner");
        fs::create_dir(&inner).unwrap();
        let file = root.join("read-only.txt");
        fs::write(&file, b"x").unwrap();
        let mut permissions = fs::metadata(&file).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&file, permissions).unwrap();
        let then = UNIX_EPOCH + Duration::from_secs(1_276_603_200);

        for path in [&inner, &file] {
            set_path_times(path, fs::FileTimes::new().set_modified(then)).unwrap();
            assert_eq!(
                fs::metadata(path).unwrap().modified().unwrap(),
                then,
                "{path:?}"
            );
        }

        let mut permissions = fs::metadata(&file).unwrap().permissions();
        #[allow(clippy::permissions_set_readonly_false)]
        permissions.set_readonly(false);
        fs::set_permissions(&file, permissions).unwrap();
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn preserve_basic_metadata_copies_the_access_and_write_times() {
        let root = folder("preserve");
        let source = root.join("source.txt");
        let copy = root.join("copy.txt");
        fs::write(&source, b"x").unwrap();
        fs::write(&copy, b"x").unwrap();
        let accessed = UNIX_EPOCH + Duration::from_secs(1_600_000_000);
        let modified = UNIX_EPOCH + Duration::from_secs(1_500_000_000);
        fs::File::options()
            .write(true)
            .open(&source)
            .unwrap()
            .set_times(
                fs::FileTimes::new()
                    .set_accessed(accessed)
                    .set_modified(modified),
            )
            .unwrap();

        preserve_basic_metadata(&source, &copy).unwrap();

        let copied = fs::metadata(&copy).unwrap();
        assert_eq!(copied.modified().unwrap(), modified);
        assert_eq!(copied.accessed().unwrap(), accessed);
        fs::remove_dir_all(root).unwrap();
    }
}
