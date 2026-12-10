use std::fs;
use std::path::Path;

/// The source's times and attributes applied to `dst` by path. Used for the
/// folders a transfer creates, and by callers without an open destination
/// handle. Files written through an open handle use
/// `apply_basic_metadata_to_handle`. A link is followed, on both sides: called
/// for one, this would change its target.
///
/// Security descriptors are deliberately not copied: like Explorer, a copied
/// file inherits the permissions of the folder it lands in.
#[cfg(windows)]
pub fn preserve_basic_metadata(src: &Path, dst: &Path) -> Result<(), String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_ATTRIBUTES, FILE_WRITE_ATTRIBUTES,
    };

    let metadata = fs::metadata(src).map_err(|e| format!("Failed to stat copied source: {e}"))?;
    // Attribute access is all that setting times and attributes needs, and
    // backup semantics is what opens a folder: one handle for files and
    // folders alike, with every time (the creation time too) and every
    // attribute set in one call.
    let handle = fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(dst)
        .map_err(|e| format!("Failed to open the copy to preserve its metadata: {e}"))?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
    apply_basic_metadata_to_handle(&handle, &metadata)
}

#[cfg(not(windows))]
pub fn preserve_basic_metadata(src: &Path, dst: &Path) -> Result<(), String> {
    let metadata = fs::metadata(src).map_err(|e| format!("Failed to stat copied source: {e}"))?;
    filetime::set_file_times(
        dst,
        filetime::FileTime::from_last_access_time(&metadata),
        filetime::FileTime::from_last_modification_time(&metadata),
    )
    .map_err(|e| format!("Failed to preserve file timestamps: {e}"))?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
    fs::set_permissions(dst, metadata.permissions())
        .map_err(|e| format!("Failed to preserve permissions: {e}"))
}

/// The attributes a copy takes from its source: read-only, hidden, system
/// and not content indexed. The others are the destination's own: archive,
/// which Windows sets on every new file, and those a copy cannot set this
/// way (compressed, encrypted, sparse, offline).
#[cfg(windows)]
const CARRIED_ATTRIBUTES: u32 = {
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NOT_CONTENT_INDEXED, FILE_ATTRIBUTE_READONLY,
        FILE_ATTRIBUTE_SYSTEM,
    };
    FILE_ATTRIBUTE_READONLY
        | FILE_ATTRIBUTE_HIDDEN
        | FILE_ATTRIBUTE_SYSTEM
        | FILE_ATTRIBUTE_NOT_CONTENT_INDEXED
};

/// The attributes the copy ends with: its own, with the carried ones taken
/// from the source. A partial file's Hidden attribute goes with it unless the
/// source is hidden too.
#[cfg(windows)]
fn carried_attributes(destination: u32, source: u32) -> u32 {
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_NORMAL;
    // The attributes a set may name (FILE_ATTRIBUTE_VALID_SET_FLAGS): read-only,
    // hidden, system, archive, normal, temporary, offline, not content indexed.
    // The folder attribute and the others are what the file is, not settings.
    const SETTABLE: u32 = 0x31a7;
    let attributes = (destination & SETTABLE & !FILE_ATTRIBUTE_NORMAL & !CARRIED_ATTRIBUTES)
        | (source & CARRIED_ATTRIBUTES);
    if attributes == 0 {
        FILE_ATTRIBUTE_NORMAL
    } else {
        attributes
    }
}

/// Apply the source's creation, access and write times and its carried
/// attributes (see `CARRIED_ATTRIBUTES`) to an open destination, in one call.
/// This also clears the Hidden attribute that marks an unpublished partial
/// file, unless the source is hidden. Call after the last write and flush: the
/// system stops updating a timestamp on a handle once it has been set
/// explicitly, so the values survive the close.
///
/// When the destination refuses the call (FAT keeps no date before 1980, and
/// some shares refuse a creation time), the attributes and the times are set
/// apart, so that the attributes, which decide whether the copy can be seen,
/// do not go with the times. The error then says what was not kept.
#[cfg(windows)]
pub fn apply_basic_metadata_to_handle(
    file: &fs::File,
    source: &fs::Metadata,
) -> Result<(), String> {
    use std::os::windows::fs::MetadataExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileBasicInfo, GetFileInformationByHandleEx, FILE_BASIC_INFO,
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

    // File times are 100 ns ticks since 1601, well inside an i64.
    info.CreationTime = source.creation_time() as i64;
    info.LastAccessTime = source.last_access_time() as i64;
    info.LastWriteTime = source.last_write_time() as i64;
    // Zero leaves the change time to the system.
    info.ChangeTime = 0;
    let own_attributes = info.FileAttributes;
    info.FileAttributes = carried_attributes(info.FileAttributes, source.file_attributes());

    let Err(both) = set_basic_info(handle, &info) else {
        return Ok(());
    };
    // A zero time and zero attributes each mean "leave as it is".
    let attributes_only = FILE_BASIC_INFO {
        CreationTime: 0,
        LastAccessTime: 0,
        LastWriteTime: 0,
        ..info
    };
    let times_only = FILE_BASIC_INFO {
        FileAttributes: 0,
        ..info
    };
    let attributes = set_basic_info(handle, &attributes_only).inspect_err(|_| {
        // A destination that refuses one of the carried attributes (System,
        // not indexed) refuses them all. Whether the copy can be seen, and
        // whether it is read-only, are set on their own.
        set_visibility(handle, own_attributes, source.file_attributes());
    });
    match (attributes, set_basic_info(handle, &times_only)) {
        (Ok(()), Ok(())) => Ok(()),
        (Ok(()), Err(error)) => Err(format!("The destination refused the file's times: {error}")),
        (Err(error), Ok(())) => Err(format!(
            "The destination refused some of the file's attributes: {error}"
        )),
        (Err(_), Err(_)) => Err(format!(
            "The destination refused the file's times and some of its attributes: {both}"
        )),
    }
}

/// The copy's own attributes, with the Hidden attribute of its partial file
/// taken off unless its source is hidden; then with read-only added when its
/// source is read-only. Each is a set of its own, so that a destination
/// that refuses read-only still makes the copy visible.
#[cfg(windows)]
fn set_visibility(handle: windows_sys::Win32::Foundation::HANDLE, own: u32, source: u32) {
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NORMAL, FILE_ATTRIBUTE_READONLY, FILE_BASIC_INFO,
    };
    const SETTABLE: u32 = 0x31a7;
    let only = |attributes: u32| FILE_BASIC_INFO {
        CreationTime: 0,
        LastAccessTime: 0,
        LastWriteTime: 0,
        ChangeTime: 0,
        FileAttributes: if attributes == 0 {
            FILE_ATTRIBUTE_NORMAL
        } else {
            attributes
        },
    };
    let visible = (own & SETTABLE & !FILE_ATTRIBUTE_NORMAL & !FILE_ATTRIBUTE_HIDDEN)
        | (source & FILE_ATTRIBUTE_HIDDEN);
    if set_basic_info(handle, &only(visible)).is_ok() && source & FILE_ATTRIBUTE_READONLY != 0 {
        let _ = set_basic_info(handle, &only(visible | FILE_ATTRIBUTE_READONLY));
    }
}

#[cfg(windows)]
fn set_basic_info(
    handle: windows_sys::Win32::Foundation::HANDLE,
    info: &windows_sys::Win32::Storage::FileSystem::FILE_BASIC_INFO,
) -> std::io::Result<()> {
    use windows_sys::Win32::Storage::FileSystem::{
        FileBasicInfo, SetFileInformationByHandle, FILE_BASIC_INFO,
    };
    #[cfg(test)]
    if tests::refuses_times()
        && (info.CreationTime != 0 || info.LastAccessTime != 0 || info.LastWriteTime != 0)
    {
        // What FAT answers for a time it cannot hold.
        return Err(std::io::Error::from_raw_os_error(87));
    }
    #[cfg(test)]
    if tests::refuses_system()
        && info.FileAttributes & windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_SYSTEM != 0
    {
        // What a server answers for an attribute it does not hold.
        return Err(std::io::Error::from_raw_os_error(87));
    }
    let ok = unsafe {
        // crash-point: the caller's, which knows the path
        SetFileInformationByHandle(
            handle,
            FileBasicInfo,
            (info as *const FILE_BASIC_INFO).cast(),
            std::mem::size_of::<FILE_BASIC_INFO>() as u32,
        )
    };
    if ok == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(())
    }
}

#[cfg(not(windows))]
pub fn apply_basic_metadata_to_handle(
    file: &fs::File,
    source: &fs::Metadata,
) -> Result<(), String> {
    // crash-point: the times are only built here; the caller's crash point,
    // which knows the path, is before them being set
    let times = fs::FileTimes::new()
        .set_accessed(source.accessed().map_err(|e| e.to_string())?)
        .set_modified(source.modified().map_err(|e| e.to_string())?);
    // crash-point: the caller's, which knows the path
    file.set_times(times)
        .map_err(|e| format!("Failed to preserve file timestamps: {e}"))?;
    // crash-point: the caller's, which knows the path
    file.set_permissions(source.permissions())
        .map_err(|e| format!("Failed to preserve permissions: {e}"))
}

/// Why a file's alternate data streams were not all copied.
#[cfg(windows)]
#[derive(Debug, PartialEq, Eq)]
pub enum StreamsNotCopied {
    /// The destination's file system holds no named streams (FAT, some
    /// shares): the copy can only be had without them.
    Unsupported,
    /// A stream could not be listed, read or written; the message names each.
    Failed(String),
}

/// Copies the named data streams of `source` (open, at `source_path`) to
/// `destination` (open, at `destination_path`): the mark Windows puts on a
/// downloaded file (`Zone.Identifier`) and whatever else programs keep beside
/// a file's bytes. Each stream is forced to disk when `sync` is set. Returns
/// how many streams were copied; a source on a file system without streams
/// has none. A failure names every stream that could not be copied, after
/// all were tried.
#[cfg(windows)]
pub fn copy_alternate_streams(
    source: &fs::File,
    source_path: &Path,
    destination: &fs::File,
    destination_path: &Path,
    sync: bool,
) -> Result<usize, StreamsNotCopied> {
    copy_alternate_streams_checked(
        source,
        source_path,
        destination,
        destination_path,
        sync,
        false,
    )
}

#[cfg(windows)]
pub fn copy_alternate_streams_checked(
    source: &fs::File,
    source_path: &Path,
    destination: &fs::File,
    destination_path: &Path,
    sync: bool,
    verify: bool,
) -> Result<usize, StreamsNotCopied> {
    for batch in extended_attributes(source)
        .map_err(|e| StreamsNotCopied::Failed(format!("Read extended attributes: {e}")))?
    {
        write_extended_attributes(destination, &batch)
            .map_err(|e| StreamsNotCopied::Failed(format!("Preserve extended attributes: {e}")))?;
    }
    let names = alternate_stream_names(source).map_err(|e| {
        StreamsNotCopied::Failed(format!("Failed to list the source's data streams: {e}"))
    })?;
    if names.is_empty() {
        return Ok(0);
    }
    if holds_no_streams(destination) {
        return Err(StreamsNotCopied::Unsupported);
    }
    let mut failures = Vec::new();
    for name in &names {
        match copy_stream(source_path, destination_path, name, sync, verify) {
            Ok(()) => {}
            Err(StreamFailure::Unsupported) => return Err(StreamsNotCopied::Unsupported),
            Err(StreamFailure::Io(error)) => {
                failures.push(format!("{}: {error}", name.to_string_lossy()))
            }
        }
    }
    if failures.is_empty() {
        Ok(names.len())
    } else {
        Err(StreamsNotCopied::Failed(format!(
            "Failed to copy data streams ({})",
            failures.join("; ")
        )))
    }
}

#[cfg(windows)]
fn checked_directory_attributes(file: &fs::File) -> Result<u32, String> {
    use std::os::windows::fs::MetadataExt;
    let metadata = file.metadata().map_err(|e| e.to_string())?;
    // Read through the no-follow handle. Name-surrogate reparse points are
    // links; provider placeholders can represent ordinary directories.
    if !metadata.is_dir() || metadata.file_type().is_symlink() {
        return Err("Folder was replaced by a file or directory link".to_string());
    }
    Ok(metadata.file_attributes())
}

/// Copy named directory data before any child of a moved directory can be retired.
/// Merging into an existing directory must never overwrite its streams without a decision.
#[cfg(windows)]
pub fn preserve_directory_streams(src: &Path, dst: &Path, created: bool) -> Result<(), String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES,
        FILE_READ_EA, FILE_WRITE_EA,
    };
    let directory = |path: &Path, access| {
        fs::OpenOptions::new()
            .access_mode(access)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(path)
    };
    let source = directory(src, FILE_READ_ATTRIBUTES | FILE_READ_EA).map_err(|e| e.to_string())?;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED;
    if checked_directory_attributes(&source)? & FILE_ATTRIBUTE_ENCRYPTED != 0 {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{
            EncryptFileW, FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        let target = fs::OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(dst)
            .map_err(|e| e.to_string())?;
        if checked_directory_attributes(&target)? & FILE_ATTRIBUTE_ENCRYPTED == 0 {
            let name: Vec<_> = dst.as_os_str().encode_wide().chain(Some(0)).collect();
            if !created
                || unsafe { EncryptFileW(name.as_ptr()) } == 0
                || checked_directory_attributes(&target)? & FILE_ATTRIBUTE_ENCRYPTED == 0
            {
                return Err(format!("The destination cannot preserve the folder's encryption. Choose an encrypted destination. Source retained [{}]", src.display()));
            }
        }
    }
    let names = alternate_stream_names(&source).map_err(|e| e.to_string())?;
    let attributes = extended_attributes(&source).map_err(|e| {
        format!(
            "Inspect folder extended attributes [{}]: {e}",
            src.display()
        )
    })?;
    if names.is_empty() && attributes.is_empty() {
        return Ok(());
    }
    if !created {
        // A resumed merge can find exactly the streams installed by its earlier pass.
        // Verify them before allowing child sources to be retired.
        return guard_folder_metadata(&source, src, dst).map(|_| ()).map_err(|e|
            format!("Existing folder metadata could not be matched [{}]: {e}. Choose a new destination folder.", dst.display()));
    }
    let access = if attributes.is_empty() {
        FILE_READ_ATTRIBUTES
    } else {
        FILE_READ_ATTRIBUTES | FILE_WRITE_EA
    };
    let dest = directory(dst, access).map_err(|e| e.to_string())?;
    for batch in attributes {
        write_extended_attributes(&dest, &batch).map_err(|e| {
            format!(
                "Preserve folder extended attributes [{}]: {e}",
                dst.display()
            )
        })?;
    }
    if names.is_empty() {
        return Ok(());
    }
    if holds_no_streams(&dest) {
        return Err(format!(
            "The destination cannot preserve the folder's named streams [{}]",
            dst.display()
        ));
    }
    for name in names {
        copy_stream(src, dst, &name, true, true).map_err(|_| {
            format!(
                "Could not copy the folder stream {} [{}]",
                name.to_string_lossy(),
                dst.display()
            )
        })?;
    }
    Ok(())
}

/// Recheck folder streams and EAs that could have been changed since enumeration.
#[cfg(windows)]
pub fn guard_folder_metadata(
    source: &fs::File,
    src: &Path,
    dst: &Path,
) -> Result<Option<fs::File>, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
    };
    let names = alternate_stream_names(source).map_err(|e| e.to_string())?;
    let attributes = extended_attributes(source).map_err(|e| e.to_string())?;
    let guard = fs::File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(dst)
        .map_err(|e| e.to_string())?;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED;
    let protection = checked_directory_attributes(source)? & FILE_ATTRIBUTE_ENCRYPTED;
    if checked_directory_attributes(&guard)? & protection != protection {
        return Err(format!(
            "Destination folder lost its encryption [{}]",
            dst.display()
        ));
    }
    if !attributes.is_empty()
        && attributes != extended_attributes(&guard).map_err(|e| e.to_string())?
    {
        return Err(format!(
            "Folder extended attributes differ [{}]",
            dst.display()
        ));
    }
    for name in names {
        let hash = |p: &Path| {
            let mut stream = fs::File::open(stream_path(p, &name)).map_err(|e| e.to_string())?;
            sumafile_transfer::staging::hash_file_contents(&mut stream)
        };
        if hash(src)? != hash(dst)? {
            return Err(format!("Folder data stream differs [{}]", dst.display()));
        }
    }
    Ok(Some(guard))
}

/// Enumerate EA batches on the already-open object. The common empty case allocates nothing.
/// NT can return a partial list on overflow. Restart with a larger buffer so no entry is lost.
#[cfg(windows)]
fn extended_attributes(file: &fs::File) -> std::io::Result<Vec<Vec<u8>>> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::{Wdk::Storage::FileSystem::NtQueryEaFile, Win32::Foundation::*};
    let mut short = [0u32; 64];
    let mut large = Vec::new();
    let mut batches = Vec::new();
    let mut restart = true;
    loop {
        let buffer: &mut [u32] = if large.is_empty() {
            &mut short
        } else {
            &mut large
        };
        let mut io = windows_sys::Win32::System::IO::IO_STATUS_BLOCK::default();
        let size = std::mem::size_of_val(buffer);
        let status = unsafe {
            NtQueryEaFile(
                file.as_raw_handle().cast(),
                &mut io,
                buffer.as_mut_ptr().cast(),
                size as u32,
                false,
                std::ptr::null(),
                0,
                std::ptr::null(),
                restart,
            )
        };
        match status {
            STATUS_NO_EAS_ON_FILE | STATUS_NO_MORE_EAS => return Ok(batches),
            STATUS_EAS_NOT_SUPPORTED | STATUS_NOT_SUPPORTED | STATUS_INVALID_DEVICE_REQUEST
                if restart =>
            {
                return Ok(batches)
            }
            STATUS_BUFFER_OVERFLOW | STATUS_BUFFER_TOO_SMALL if size < 128 * 1024 => {
                large.resize(32 * 1024, 0);
                batches.clear();
                restart = true;
            }
            STATUS_SUCCESS if io.Information == 0 => return Ok(batches),
            STATUS_SUCCESS if io.Information <= size => {
                // NtQueryEaFile returned precisely this many initialized bytes.
                batches.push(
                    unsafe {
                        std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), io.Information)
                    }
                    .to_vec(),
                );
                restart = false;
            }
            _ => {
                return Err(std::io::Error::from_raw_os_error(unsafe {
                    RtlNtStatusToDosError(status)
                } as i32))
            }
        }
    }
}

#[cfg(windows)]
fn write_extended_attributes(file: &fs::File, batch: &[u8]) -> std::io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::{
        Wdk::Storage::FileSystem::NtSetEaFile, Win32::Foundation::RtlNtStatusToDosError,
    };
    let mut io = windows_sys::Win32::System::IO::IO_STATUS_BLOCK::default();
    let status = unsafe {
        NtSetEaFile(
            file.as_raw_handle().cast(),
            &mut io,
            batch.as_ptr().cast(),
            batch.len() as u32,
        )
    };
    if status == 0 {
        Ok(())
    } else {
        Err(std::io::Error::from_raw_os_error(
            unsafe { RtlNtStatusToDosError(status) } as i32,
        ))
    }
}

/// Whether the volume of `file` says it holds no named streams. A volume
/// that does not answer is taken to hold them; creating a stream then tells.
#[cfg(windows)]
fn holds_no_streams(file: &fs::File) -> bool {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::GetVolumeInformationByHandleW;
    // The volume flag that says it holds named streams (winnt.h).
    const FILE_NAMED_STREAMS: u32 = 0x0004_0000;
    let mut flags = 0u32;
    let answered = unsafe {
        GetVolumeInformationByHandleW(
            file.as_raw_handle() as _,
            std::ptr::null_mut(),
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut flags,
            std::ptr::null_mut(),
            0,
        )
    } != 0;
    answered && flags & FILE_NAMED_STREAMS == 0
}

/// The names of a file's named data streams, without the leading colon and
/// the `:$DATA` type: `Zone.Identifier`.
#[cfg(windows)]
fn alternate_stream_names(file: &fs::File) -> std::io::Result<Vec<std::ffi::OsString>> {
    use std::os::windows::ffi::OsStringExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{FileStreamInfo, GetFileInformationByHandleEx};
    const ERROR_INVALID_FUNCTION: i32 = 1;
    const ERROR_HANDLE_EOF: i32 = 38;
    const ERROR_NOT_SUPPORTED: i32 = 50;
    const ERROR_INVALID_PARAMETER: i32 = 87;
    const ERROR_INSUFFICIENT_BUFFER: i32 = 122;
    const ERROR_MORE_DATA: i32 = 234;

    // u64 words keep the entries 8-byte aligned, as the system writes them.
    let mut local = [0u64; 512];
    let mut overflow = Vec::new();
    let mut buffer: &mut [u64] = &mut local;
    loop {
        let ok = unsafe {
            GetFileInformationByHandleEx(
                file.as_raw_handle() as _,
                FileStreamInfo,
                buffer.as_mut_ptr().cast(),
                (buffer.len() * 8) as u32,
            )
        };
        if ok != 0 {
            break;
        }
        let error = std::io::Error::last_os_error();
        match error.raw_os_error() {
            Some(ERROR_MORE_DATA | ERROR_INSUFFICIENT_BUFFER) if buffer.len() < 1 << 17 => {
                let grown = buffer.len() * 4;
                overflow.resize(grown, 0);
                buffer = &mut overflow;
            }
            // No stream at all, or a file system without them (FAT, some
            // shares).
            Some(
                ERROR_HANDLE_EOF
                | ERROR_INVALID_PARAMETER
                | ERROR_NOT_SUPPORTED
                | ERROR_INVALID_FUNCTION,
            ) => return Ok(Vec::new()),
            _ => return Err(error),
        }
    }

    // FILE_STREAM_INFO: the offset of the next entry (0 for the last), the
    // name's length in bytes, the stream's size and allocation (8 bytes
    // each), then the name, `:Zone.Identifier:$DATA`; `::$DATA` is the
    // file's own bytes.
    // Both buffers own initialized words; the API finished writing before this shared byte view.
    let bytes = unsafe {
        std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), std::mem::size_of_val(buffer))
    };
    let malformed = || {
        std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "Malformed file stream information",
        )
    };
    let word = |at: usize| -> std::io::Result<usize> {
        let four = bytes.get(at..at + 4).ok_or_else(malformed)?;
        Ok(u32::from_le_bytes([four[0], four[1], four[2], four[3]]) as usize)
    };
    let mut names = Vec::new();
    let mut entry = 0;
    const DATA: &[u8] = b":\0$\0D\0A\0T\0A\0";
    loop {
        let next = word(entry)?;
        let length = word(entry + 4)?;
        let name = bytes
            .get(entry + 24..entry + 24 + length)
            .ok_or_else(malformed)?;
        if !length.is_multiple_of(2) {
            return Err(malformed());
        }
        if let Some(raw) = name
            .strip_prefix(b":\0")
            .and_then(|s| s.strip_suffix(DATA))
            .filter(|s| !s.is_empty())
        {
            let units: Vec<u16> = raw
                .as_chunks::<2>()
                .0
                .iter()
                .map(|p| u16::from_le_bytes([p[0], p[1]]))
                .collect();
            names.push(std::ffi::OsString::from_wide(&units));
        }
        if next == 0 {
            break;
        }
        if next < 24 + length || next > bytes.len() - entry {
            return Err(malformed());
        }
        entry += next;
    }
    Ok(names)
}

#[cfg(windows)]
fn stream_path(path: &Path, name: &std::ffi::OsStr) -> std::path::PathBuf {
    let mut full = path.as_os_str().to_os_string();
    full.push(":");
    full.push(name);
    full.into()
}

#[cfg(windows)]
enum StreamFailure {
    /// The destination refused a named stream as such.
    Unsupported,
    Io(std::io::Error),
}

#[cfg(windows)]
fn copy_stream(
    source: &Path,
    destination: &Path,
    name: &std::ffi::OsStr,
    sync: bool,
    verify: bool,
) -> Result<(), StreamFailure> {
    // What a file system without named streams answers for a name with one.
    const ERROR_INVALID_FUNCTION: i32 = 1;
    const ERROR_NOT_SUPPORTED: i32 = 50;
    const ERROR_INVALID_PARAMETER: i32 = 87;
    const ERROR_INVALID_NAME: i32 = 123;

    let mut input = fs::File::open(stream_path(source, name)).map_err(StreamFailure::Io)?;
    // Emptied through the handle rather than by an open that truncates: the
    // file the stream belongs to can be a hidden partial file.
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Open, destination);
    let mut output = fs::OpenOptions::new()
        .read(verify)
        .write(true)
        .create(true)
        .truncate(false)
        .open(stream_path(destination, name))
        .map_err(|error| match error.raw_os_error() {
            Some(
                ERROR_INVALID_FUNCTION
                | ERROR_NOT_SUPPORTED
                | ERROR_INVALID_PARAMETER
                | ERROR_INVALID_NAME,
            ) => StreamFailure::Unsupported,
            _ => StreamFailure::Io(error),
        })?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, destination);
    output.set_len(0).map_err(StreamFailure::Io)?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Write, destination);
    std::io::copy(&mut input, &mut output).map_err(StreamFailure::Io)?;
    if sync {
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Flush, destination);
        output.sync_all().map_err(StreamFailure::Io)?;
    }
    if verify {
        use sumafile_transfer::staging::hash_file_contents;
        let hash = |file: &mut fs::File| {
            hash_file_contents(file).map_err(|e| StreamFailure::Io(std::io::Error::other(e)))
        };
        if hash(&mut input)? != hash(&mut output)? {
            return Err(StreamFailure::Io(std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                "Named stream verification failed",
            )));
        }
    }
    Ok(())
}

#[cfg(all(test, windows))]
mod tests {
    use super::{apply_basic_metadata_to_handle, preserve_basic_metadata};
    use std::cell::Cell;
    use std::fs;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use std::path::{Path, PathBuf};
    use std::time::{Duration, SystemTime};
    use windows_sys::Win32::Storage::FileSystem::{
        SetFileAttributesW, FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NORMAL, FILE_ATTRIBUTE_READONLY,
        FILE_ATTRIBUTE_SYSTEM,
    };

    thread_local! {
        static REFUSE_TIMES: Cell<bool> = const { Cell::new(false) };
        static REFUSE_SYSTEM: Cell<bool> = const { Cell::new(false) };
    }

    #[test]
    fn a_real_named_extended_attribute_survives_copy() {
        let root = folder("ea-copy");
        let incoming = root.join("incoming");
        let outgoing = root.join("outgoing");
        let open = |p: &Path| {
            fs::OpenOptions::new()
                .create_new(true)
                .read(true)
                .write(true)
                .open(p)
                .unwrap()
        };
        let source = open(&incoming);
        let destination = open(&outgoing);
        // FILE_FULL_EA_INFORMATION with one entry named SumaFile and three value bytes.
        let mut ea = vec![0, 0, 0, 0, 0, 8, 3, 0];
        ea.extend_from_slice(b"SumaFile\0abc");
        super::write_extended_attributes(&source, &ea).unwrap();
        super::copy_alternate_streams(&source, &incoming, &destination, &outgoing, true).unwrap();
        assert_eq!(
            super::extended_attributes(&source).unwrap(),
            super::extended_attributes(&destination).unwrap()
        );
        drop((source, destination));
        fs::remove_dir_all(root).unwrap();
    }

    /// Whether this thread's destination refuses every time it is given.
    pub(super) fn refuses_times() -> bool {
        REFUSE_TIMES.get()
    }

    /// Whether this thread's destination refuses the System attribute.
    pub(super) fn refuses_system() -> bool {
        REFUSE_SYSTEM.get()
    }

    fn folder(label: &str) -> PathBuf {
        let stamp = SystemTime::now()
            .duration_since(SystemTime::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-metadata-{label}-{}-{stamp}",
            std::process::id()
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn set_attributes(path: &Path, attributes: u32) {
        let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
        assert_ne!(
            unsafe { SetFileAttributesW(wide.as_ptr(), attributes) },
            0,
            "{}",
            path.display()
        );
    }

    fn attributes(path: &Path) -> u32 {
        fs::symlink_metadata(path).unwrap().file_attributes()
    }

    /// A file created the way a partial file is: hidden.
    fn partial(path: &Path) -> fs::File {
        fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .attributes(FILE_ATTRIBUTE_HIDDEN)
            .open(path)
            .unwrap()
    }

    fn remove(root: &Path) {
        for entry in walk(root) {
            set_attributes(&entry, FILE_ATTRIBUTE_NORMAL);
        }
        let _ = fs::remove_dir_all(root);
    }

    fn walk(root: &Path) -> Vec<PathBuf> {
        let mut found = vec![root.to_path_buf()];
        let mut index = 0;
        while index < found.len() {
            if found[index].is_dir() {
                let children: Vec<PathBuf> = fs::read_dir(&found[index])
                    .unwrap()
                    .map(|entry| entry.unwrap().path())
                    .collect();
                found.extend(children);
            }
            index += 1;
        }
        found
    }

    #[test]
    fn a_copy_takes_hidden_system_and_read_only_from_its_source() {
        let root = folder("carried");
        let source = root.join("source.ini");
        fs::write(&source, b"[.ShellClassInfo]").unwrap();
        set_attributes(
            &source,
            FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_READONLY,
        );
        let copy = root.join("copy.ini");
        let file = partial(&copy);

        apply_basic_metadata_to_handle(&file, &fs::metadata(&source).unwrap()).unwrap();
        drop(file);

        let carried = FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_READONLY;
        assert_eq!(attributes(&copy) & carried, carried);
        remove(&root);
    }

    #[test]
    fn the_copy_of_a_visible_file_is_visible() {
        let root = folder("visible");
        let source = root.join("source.txt");
        fs::write(&source, b"visible").unwrap();
        let copy = root.join("copy.txt");
        let file = partial(&copy);

        apply_basic_metadata_to_handle(&file, &fs::metadata(&source).unwrap()).unwrap();
        drop(file);

        let shown = FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_READONLY;
        assert_eq!(attributes(&copy) & shown, 0);
        remove(&root);
    }

    #[test]
    fn a_destination_that_refuses_the_times_still_gets_the_attributes() {
        let root = folder("refused");
        let source = root.join("source.txt");
        fs::write(&source, b"refused").unwrap();
        let copy = root.join("copy.txt");
        let file = partial(&copy);

        REFUSE_TIMES.set(true);
        let applied = apply_basic_metadata_to_handle(&file, &fs::metadata(&source).unwrap());
        REFUSE_TIMES.set(false);
        drop(file);

        let error = applied.expect_err("the times were refused");
        assert!(error.contains("refused the file's times"), "{error}");
        assert_eq!(
            attributes(&copy) & FILE_ATTRIBUTE_HIDDEN,
            0,
            "the copy kept the Hidden attribute of its partial file"
        );
        remove(&root);
    }

    #[test]
    fn an_empty_folder_move_requires_a_live_destination_directory() {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_BACKUP_SEMANTICS;
        let root = folder("destination-folder-guard");
        let src = root.join("source");
        let dst = root.join("destination");
        fs::create_dir(&src).unwrap();
        let source = fs::File::options()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&src)
            .unwrap();
        assert!(super::guard_folder_metadata(&source, &src, &dst).is_err());
        fs::write(&dst, b"other file").unwrap();
        assert!(super::guard_folder_metadata(&source, &src, &dst).is_err());
        fs::remove_file(&dst).unwrap();
        fs::create_dir(&dst).unwrap();
        let guard = super::guard_folder_metadata(&source, &src, &dst)
            .unwrap()
            .unwrap();
        assert!(fs::remove_dir(&dst).is_err());
        drop((guard, source));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn the_download_mark_and_the_other_streams_go_with_the_copy() {
        let root = folder("streams");
        let source = root.join("setup.exe");
        fs::write(&source, b"MZ").unwrap();
        let mark = b"[ZoneTransfer]\r\nZoneId=3\r\n".to_vec();
        fs::write(root.join("setup.exe:Zone.Identifier"), &mark).unwrap();
        fs::write(root.join("setup.exe:notes"), b"a stream of its own").unwrap();
        let copy = root.join("copy.exe");
        let written = partial(&copy);

        let opened = fs::File::open(&source).unwrap();
        let copied =
            super::copy_alternate_streams(&opened, &source, &written, &copy, false).unwrap();
        drop(written);

        assert_eq!(copied, 2);
        assert_eq!(
            fs::read(root.join("copy.exe:Zone.Identifier")).unwrap(),
            mark
        );
        assert_eq!(
            fs::read(root.join("copy.exe:notes")).unwrap(),
            b"a stream of its own"
        );
        assert_eq!(
            fs::read(&copy).unwrap(),
            b"",
            "the file's own bytes are not a stream"
        );
        remove(&root);
    }

    #[test]
    fn a_file_without_streams_copies_none() {
        let root = folder("no-streams");
        let source = root.join("plain.txt");
        fs::write(&source, b"plain").unwrap();
        let copy = root.join("copy.txt");
        fs::write(&copy, b"plain").unwrap();

        let opened = fs::File::open(&source).unwrap();
        let written = fs::OpenOptions::new().write(true).open(&copy).unwrap();
        assert_eq!(
            super::copy_alternate_streams(&opened, &source, &written, &copy, true).unwrap(),
            0
        );
        drop(written);
        remove(&root);
    }

    /// A stream that cannot be read (another program holds it) is a failure
    /// of its own, apart from a destination that holds no streams: a move
    /// that deleted its source after it lost the source's streams with it.
    #[test]
    fn a_stream_that_cannot_be_read_is_a_failure_not_a_destination_without_streams() {
        let root = folder("held-stream");
        let source = root.join("setup.exe");
        fs::write(&source, b"MZ").unwrap();
        let mark = root.join("setup.exe:Zone.Identifier");
        fs::write(&mark, b"[ZoneTransfer]\r\nZoneId=3\r\n").unwrap();
        // Read and write by nobody else, as an antivirus scan can hold it.
        let holder = fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&mark)
            .unwrap();
        let copy = root.join("copy.exe");
        let written = partial(&copy);

        let opened = fs::File::open(&source).unwrap();
        let result = super::copy_alternate_streams(&opened, &source, &written, &copy, false);

        drop(holder);
        drop(written);
        match result {
            Err(super::StreamsNotCopied::Failed(message)) => {
                assert!(message.contains("Zone.Identifier"), "{message}")
            }
            other => panic!("expected a failure, got {other:?}"),
        }
        remove(&root);
    }

    /// A destination that refuses one of the attributes a copy carries over
    /// (System here) refused them all, the Hidden attribute's removal with
    /// them, and the copy of a file that is not hidden was published hidden.
    #[test]
    fn a_destination_that_refuses_one_attribute_still_makes_the_copy_visible() {
        let root = folder("refused-system");
        let source = root.join("source.txt");
        fs::write(&source, b"system").unwrap();
        set_attributes(&source, FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_READONLY);
        let copy = root.join("copy.txt");
        let file = partial(&copy);

        REFUSE_SYSTEM.set(true);
        let applied = apply_basic_metadata_to_handle(&file, &fs::metadata(&source).unwrap());
        REFUSE_SYSTEM.set(false);
        drop(file);

        let error = applied.expect_err("the System attribute was refused");
        assert!(error.contains("attributes"), "{error}");
        assert_eq!(
            attributes(&copy) & FILE_ATTRIBUTE_HIDDEN,
            0,
            "the copy is visible"
        );
        assert_ne!(
            attributes(&copy) & FILE_ATTRIBUTE_READONLY,
            0,
            "and read-only, as its source"
        );
        remove(&root);
    }

    #[test]
    fn a_folder_takes_its_times_and_hidden_and_system_from_its_source() {
        let root = folder("folder");
        let source = root.join("source");
        let copy = root.join("copy");
        fs::create_dir(&source).unwrap();
        fs::create_dir(&copy).unwrap();
        let created = SystemTime::UNIX_EPOCH + Duration::from_secs(1_500_000_000);
        let handle = fs::OpenOptions::new()
            .access_mode(windows_sys::Win32::Storage::FileSystem::FILE_WRITE_ATTRIBUTES)
            .custom_flags(windows_sys::Win32::Storage::FileSystem::FILE_FLAG_BACKUP_SEMANTICS)
            .open(&source)
            .unwrap();
        handle
            .set_times(
                fs::FileTimes::new()
                    .set_modified(created)
                    .set_accessed(created),
            )
            .unwrap();
        drop(handle);
        set_attributes(&source, FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM);

        preserve_basic_metadata(&source, &copy).unwrap();

        let copied = fs::metadata(&copy).unwrap();
        let original = fs::metadata(&source).unwrap();
        assert!(copied.is_dir());
        assert_eq!(copied.modified().unwrap(), created);
        assert_eq!(copied.creation_time(), original.creation_time());
        let carried = FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM;
        assert_eq!(attributes(&copy) & carried, carried);
        remove(&root);
    }
}
