#[cfg(windows)]
use super::folder_metadata::FolderMetadata;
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
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
    let mut times = fs::FileTimes::new();
    if let Ok(accessed) = metadata.accessed() {
        times = times.set_accessed(accessed);
    }
    if let Ok(modified) = metadata.modified() {
        times = times.set_modified(modified);
    }
    set_path_times(dst, times).map_err(|e| format!("Failed to preserve file timestamps: {e}"))?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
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
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_WRITE_ATTRIBUTES,
        };
        fs::OpenOptions::new()
            .access_mode(FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)?
    };
    #[cfg(not(windows))]
    let file = fs::File::open(path)?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, path);
    file.set_times(times)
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

/// Why a file's alternate data streams and extended attributes were not all
/// copied.
#[derive(Debug, PartialEq, Eq)]
pub enum StreamsNotCopied {
    /// The destination cannot hold the source's named streams or extended
    /// attributes. The transfer must obtain consent before publishing.
    Unsupported,
    /// A stream or an extended attribute could not be listed, read or
    /// written; the message names each.
    Failed(String),
    /// With verification, a stream read back from the destination's drive
    /// differs from the source's; the message names each.
    Differs(String),
}

/// The volume flag that says it holds named streams (winnt.h).
#[cfg_attr(not(windows), allow(dead_code))]
const FILE_NAMED_STREAMS: u32 = 0x0004_0000;
/// The volume flag that says it holds extended attributes (winnt.h).
#[cfg_attr(not(windows), allow(dead_code))]
const FILE_SUPPORTS_EXTENDED_ATTRIBUTES: u32 = 0x0080_0000;

/// One extended attribute: a `FILE_FULL_EA_INFORMATION` entry's flags, name
/// (without its NUL) and value.
#[derive(Debug, Clone, PartialEq, Eq)]
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) struct ExtendedAttribute {
    pub flags: u8,
    pub name: Vec<u8>,
    pub value: Vec<u8>,
}

/// Whether `name` is one of Windows' own extended attributes (`$KERNEL.` in
/// any case). Only the kernel sets them, so they are never copied and never
/// compared.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn is_kernel_ea(name: &[u8]) -> bool {
    name.get(..8)
        .is_some_and(|prefix| prefix.eq_ignore_ascii_case(b"$KERNEL."))
}

/// The entries of one `FILE_FULL_EA_INFORMATION` list as `NtQueryEaFile`
/// writes it. A list that does not hold together is an error, never a panic.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn parse_ea_list(list: &[u8]) -> std::io::Result<Vec<ExtendedAttribute>> {
    let malformed = || {
        std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "Malformed extended attribute list",
        )
    };
    let mut entries = Vec::new();
    if list.is_empty() {
        return Ok(entries);
    }
    let mut at = 0usize;
    loop {
        let header = list.get(at..at + 8).ok_or_else(malformed)?;
        let next = u32::from_le_bytes([header[0], header[1], header[2], header[3]]) as usize;
        let flags = header[4];
        let name_end = at + 8 + header[5] as usize;
        let end = name_end + 1 + u16::from_le_bytes([header[6], header[7]]) as usize;
        if end > list.len() || list[name_end] != 0 {
            return Err(malformed());
        }
        entries.push(ExtendedAttribute {
            flags,
            name: list[at + 8..name_end].to_vec(),
            value: list[name_end + 1..end].to_vec(),
        });
        if next == 0 {
            return Ok(entries);
        }
        if !next.is_multiple_of(4) || next < end - at || at + next >= list.len() {
            return Err(malformed());
        }
        at += next;
    }
}

/// The entries of `list` without Windows' own: what is copied and compared.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn user_extended_attributes(list: &[u8]) -> std::io::Result<Vec<ExtendedAttribute>> {
    let mut entries = parse_ea_list(list)?;
    entries.retain(|entry| !is_kernel_ea(&entry.name));
    Ok(entries)
}

/// One `FILE_FULL_EA_INFORMATION` list holding `entries`, for one
/// `NtSetEaFile`: each entry but the last is padded to four bytes. Empty for
/// none. The entries come from `parse_ea_list`, so their lengths fit.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn build_ea_list(entries: &[ExtendedAttribute]) -> Vec<u8> {
    let mut list = Vec::new();
    for (index, entry) in entries.iter().enumerate() {
        let start = list.len();
        let last = index + 1 == entries.len();
        let size = 8 + entry.name.len() + 1 + entry.value.len();
        let padded = if last { size } else { size.next_multiple_of(4) };
        let next = if last { 0 } else { padded as u32 };
        list.extend_from_slice(&next.to_le_bytes());
        list.push(entry.flags);
        list.push(entry.name.len() as u8);
        list.extend_from_slice(&(entry.value.len() as u16).to_le_bytes());
        list.extend_from_slice(&entry.name);
        list.push(0);
        list.extend_from_slice(&entry.value);
        list.resize(start + padded, 0);
    }
    list
}

/// Whether two lists hold the same user extended attributes: names in any
/// case (NTFS gives them back in upper case), in any order, Windows' own left
/// out.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn same_extended_attributes(a: &[ExtendedAttribute], b: &[ExtendedAttribute]) -> bool {
    fn normal(list: &[ExtendedAttribute]) -> Vec<(Vec<u8>, u8, &[u8])> {
        let mut entries: Vec<(Vec<u8>, u8, &[u8])> = list
            .iter()
            .filter(|entry| !is_kernel_ea(&entry.name))
            .map(|entry| {
                (
                    entry.name.to_ascii_uppercase(),
                    entry.flags,
                    entry.value.as_slice(),
                )
            })
            .collect();
        entries.sort();
        entries
    }
    normal(a) == normal(b)
}

/// Whether `NtSetEaFile`'s answer says the destination holds no extended
/// attributes at all, rather than that it refused these.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn destination_holds_no_eas(status: i32) -> bool {
    const STATUS_INVALID_DEVICE_REQUEST: u32 = 0xC000_0010;
    const STATUS_EAS_NOT_SUPPORTED: u32 = 0xC000_004F;
    const STATUS_NOT_SUPPORTED: u32 = 0xC000_00BB;
    matches!(
        status as u32,
        STATUS_INVALID_DEVICE_REQUEST | STATUS_EAS_NOT_SUPPORTED | STATUS_NOT_SUPPORTED
    )
}

/// Whether a volume's flags say it lacks `flag`. A volume that did not
/// answer (`None`) is taken to hold what it is asked about; the write then
/// tells.
#[cfg_attr(not(windows), allow(dead_code))]
fn volume_lacks(flags: Option<u32>, flag: u32) -> bool {
    flags.is_some_and(|flags| flags & flag == 0)
}

/// What copying a file's metadata comes to once its extended attributes
/// (`attributes`) and its named streams (`streams`) were both tried: a
/// failure of either is kept, and neither hides the other.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn metadata_outcome(
    attributes: Result<(), String>,
    streams: Result<usize, StreamsNotCopied>,
) -> Result<usize, StreamsNotCopied> {
    match (attributes, streams) {
        (Ok(()), streams) => streams,
        (Err(a), Ok(_)) => Err(StreamsNotCopied::Failed(a)),
        (Err(a), Err(StreamsNotCopied::Failed(s))) => {
            Err(StreamsNotCopied::Failed(format!("{a}; {s}")))
        }
        (Err(a), Err(StreamsNotCopied::Unsupported)) => Err(StreamsNotCopied::Failed(format!(
            "{a}; the destination cannot hold named streams"
        ))),
        (Err(a), Err(StreamsNotCopied::Differs(s))) => {
            Err(StreamsNotCopied::Differs(format!("{s}; {a}")))
        }
    }
}

/// Why one named stream was not copied.
#[derive(Debug)]
#[cfg_attr(not(windows), allow(dead_code))]
enum StreamFailure {
    /// The destination refused a named stream as such.
    Unsupported,
    Io(std::io::Error),
    /// Read back from the destination's drive, it differs from the source.
    Differs,
}

impl std::fmt::Display for StreamFailure {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            StreamFailure::Unsupported => f.write_str("the destination cannot hold named streams"),
            StreamFailure::Io(error) => write!(f, "{error}"),
            StreamFailure::Differs => {
                f.write_str("what was read back from the destination differs from the source")
            }
        }
    }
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

/// `copy_alternate_streams` with the extended attributes too, and with each
/// stream read back from the destination's drive when `verify` is set. The
/// extended attributes are copied first. A failure of either operation must
/// survive the other, and only unsupported metadata is eligible for consent.
/// Windows' own extended attributes (`$KERNEL.`) are never copied.
#[cfg(windows)]
pub fn copy_alternate_streams_checked(
    source: &fs::File,
    source_path: &Path,
    destination: &fs::File,
    destination_path: &Path,
    sync: bool,
    verify: bool,
) -> Result<usize, StreamsNotCopied> {
    let attributes = copy_extended_attributes(source, destination, destination_path);
    let streams = copy_named_streams(
        source,
        source_path,
        destination,
        destination_path,
        sync,
        verify,
    );
    match attributes {
        Ok(false) if streams.is_ok() => Err(StreamsNotCopied::Unsupported),
        result => metadata_outcome(result.map(|_| ()), streams),
    }
}

/// True when all user attributes reached the destination or there were none.
/// False only for a destination that explicitly cannot store them. Access
/// denied and read failures must never be interpreted as an empty list.
#[cfg(windows)]
fn copy_extended_attributes(
    source: &fs::File,
    destination: &fs::File,
    destination_path: &Path,
) -> Result<bool, String> {
    let attributes = extended_attributes(source)
        .map_err(|error| format!("Read extended attributes: {error}"))?;
    if attributes.is_empty() {
        return Ok(true);
    }
    if holds_no_eas(destination) {
        return Ok(false);
    }
    match write_extended_attributes(destination, destination_path, &build_ea_list(&attributes)) {
        Ok(()) => Ok(true),
        Err(EaRefused::NotHeld) => Ok(false),
        Err(EaRefused::Failed(error)) => Err(format!("Preserve extended attributes: {error}")),
    }
}

/// Copies the named data streams of `source` to `destination`; see
/// `copy_alternate_streams`.
#[cfg(windows)]
fn copy_named_streams(
    source: &fs::File,
    source_path: &Path,
    destination: &fs::File,
    destination_path: &Path,
    sync: bool,
    verify: bool,
) -> Result<usize, StreamsNotCopied> {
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
    let mut differing = Vec::new();
    for name in &names {
        match copy_stream(source_path, destination_path, name, sync, verify) {
            Ok(()) => {}
            // Never let a later rejection hide a mismatch or a write failure.
            Err(StreamFailure::Unsupported) if failures.is_empty() && differing.is_empty() => {
                return Err(StreamsNotCopied::Unsupported);
            }
            Err(StreamFailure::Unsupported) => break,
            Err(StreamFailure::Differs) => differing.push(name.to_string_lossy().into_owned()),
            Err(StreamFailure::Io(error)) => {
                failures.push(format!("{}: {error}", name.to_string_lossy()))
            }
        }
    }
    let failed = (!failures.is_empty())
        .then(|| format!("Failed to copy data streams ({})", failures.join("; ")));
    if !differing.is_empty() {
        let mut message = format!(
            "Data streams read back from the destination differ from the source ({})",
            differing.join(", ")
        );
        if let Some(failed) = failed {
            message.push_str("; ");
            message.push_str(&failed);
        }
        return Err(StreamsNotCopied::Differs(message));
    }
    match failed {
        None => Ok(names.len()),
        Some(failed) => Err(StreamsNotCopied::Failed(failed)),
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

/// Capture once, before creating any destination. Do not mistake an access
/// error for a source with no streams or extended attributes.
#[cfg(windows)]
pub struct DirectoryMetadata {
    source: fs::File,
    source_attributes: u32,
    attributes: Vec<ExtendedAttribute>,
    names: Vec<std::ffi::OsString>,
}

#[cfg(windows)]
fn directory(path: &Path, access: u32) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    };
    fs::OpenOptions::new()
        .access_mode(access)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
}

#[cfg(windows)]
impl DirectoryMetadata {
    pub fn read(src: &Path) -> Result<Self, String> {
        use windows_sys::Win32::Storage::FileSystem::{FILE_READ_ATTRIBUTES, FILE_READ_EA};
        let source = directory(src, FILE_READ_ATTRIBUTES | FILE_READ_EA).map_err(|e| {
            format!(
                "Open folder for extended attributes [{}]: {e}",
                src.display()
            )
        })?;
        let source_attributes = checked_directory_attributes(&source)?;
        let attributes = extended_attributes(&source)
            .map_err(|e| format!("Read folder extended attributes [{}]: {e}", src.display()))?;
        let names = alternate_stream_names(&source)
            .map_err(|e| format!("List folder streams [{}]: {e}", src.display()))?;
        Ok(Self {
            source,
            source_attributes,
            attributes,
            names,
        })
    }

    /// Use the actual folder or its parent on a new target. A volume that
    /// doesn't answer is tried and the actual write is checked as well.
    pub fn unsupported_at(&self, dst: &Path) -> bool {
        use windows_sys::Win32::Storage::FileSystem::FILE_READ_ATTRIBUTES;
        if self.names.is_empty() && self.attributes.is_empty() {
            return false;
        }
        let destination = directory(dst, FILE_READ_ATTRIBUTES).or_else(|error| {
            if error.kind() == std::io::ErrorKind::NotFound {
                if let Some(parent) = dst.parent() {
                    return directory(parent, FILE_READ_ATTRIBUTES);
                }
            }
            Err(error)
        });
        destination.is_ok_and(|folder| {
            (!self.names.is_empty() && holds_no_streams(&folder))
                || (!self.attributes.is_empty() && holds_no_eas(&folder))
        })
    }

    /// An existing folder in a copy keeps its own metadata. A move must
    /// prove any metadata there is compatible before it can retire the source.
    pub fn apply(
        self,
        src: &Path,
        dst: &Path,
        created: bool,
        moving: bool,
    ) -> Result<FolderMetadata, String> {
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ATTRIBUTE_ENCRYPTED, FILE_READ_ATTRIBUTES, FILE_READ_EA, FILE_WRITE_EA,
        };
        let Self {
            source,
            source_attributes,
            attributes,
            names,
        } = self;
        if !created {
            if !moving {
                return Ok(FolderMetadata::Untouched);
            }
            let plan = own_metadata(&source, src, false).and_then(|source_own| {
                // Nothing of its own to carry: the folder there is not read.
                if source_own.is_empty() {
                    return Ok(super::folder_metadata::ExistingFolder::Leave);
                }
                let destination_own = directory(dst, FILE_READ_ATTRIBUTES | FILE_READ_EA)
                    .map_err(|e| {
                        format!("Open the folder that was there for its own metadata: {e}")
                    })
                    .and_then(|there| own_metadata(&there, dst, true))?;
                let unfinished = destination_own
                    .unfinished_against(&source_own)
                    .into_iter()
                    .filter(|name| unfinished_stream(src, dst, name))
                    .collect();
                Ok(super::folder_metadata::existing_folder(
                    true,
                    &source_own,
                    &destination_own.with_unfinished(unfinished),
                ))
            });
            match plan.map(|plan| plan.outcome()) {
                Err(reason) => {
                    let outcome = FolderMetadata::Failed(reason);
                    log_folder_part(&outcome, "own metadata", src, dst);
                    return Ok(outcome);
                }
                Ok(Some(outcome)) => {
                    if let FolderMetadata::Failed(reason) = &outcome {
                        log::warn!(
                            "{} keeps its own metadata, and {} keeps its own: {reason}",
                            dst.display(),
                            src.display()
                        );
                    }
                    return Ok(outcome);
                }
                // The folder there gets the moved folder's metadata, as one this
                // pass made would; its encryption is its own.
                Ok(None) => {}
            }
        } else if source_attributes & FILE_ATTRIBUTE_ENCRYPTED != 0 {
            if let Err(reason) = encrypt_created_folder(dst) {
                log::warn!(
                "{} was made without the encryption of {}: {reason}. Its encrypted files are copied encrypted one by one, and fail where they cannot be",
                dst.display(),
                src.display()
            );
            }
        }

        let mut outcome = FolderMetadata::Untouched;
        if !attributes.is_empty() {
            let part = match directory(dst, FILE_READ_ATTRIBUTES | FILE_WRITE_EA) {
                Err(error) => FolderMetadata::Failed(format!(
                    "Open the folder for its extended attributes: {error}"
                )),
                Ok(dest) if holds_no_eas(&dest) => FolderMetadata::Dropped,
                Ok(dest) => {
                    match write_extended_attributes(&dest, dst, &build_ea_list(&attributes)) {
                        Ok(()) => FolderMetadata::Carried,
                        Err(EaRefused::NotHeld) => FolderMetadata::Dropped,
                        Err(EaRefused::Failed(error)) => FolderMetadata::Failed(format!(
                            "Preserve folder extended attributes: {error}"
                        )),
                    }
                }
            };
            log_folder_part(&part, "extended attributes", src, dst);
            outcome = outcome.and(part);
        }
        let streams = if names.is_empty() {
            None
        } else {
            Some(match directory(dst, FILE_READ_ATTRIBUTES) {
                Err(error) => FolderMetadata::Failed(format!(
                    "Open the folder for its named streams: {error}"
                )),
                Ok(dest) if holds_no_streams(&dest) => FolderMetadata::Dropped,
                Ok(_) => {
                    let mut part = FolderMetadata::Carried;
                    let mut failures = Vec::new();
                    for name in &names {
                        match copy_stream(src, dst, name, true, true) {
                            Ok(()) => {}
                            Err(StreamFailure::Unsupported) => {
                                part = FolderMetadata::Dropped;
                                break;
                            }
                            Err(error) => {
                                failures.push(format!("{}: {error}", name.to_string_lossy()))
                            }
                        }
                    }
                    if failures.is_empty() {
                        part
                    } else {
                        FolderMetadata::Failed(format!(
                            "Copy the folder streams ({})",
                            failures.join("; ")
                        ))
                    }
                }
            })
        };
        if let Some(part) = streams {
            log_folder_part(&part, "named streams", src, dst);
            outcome = outcome.and(part);
        }
        Ok(outcome)
    }
}

#[cfg(windows)]
pub fn preserve_directory_streams(
    src: &Path,
    dst: &Path,
    created: bool,
    moving: bool,
) -> Result<FolderMetadata, String> {
    DirectoryMetadata::read(src)?.apply(src, dst, created, moving)
}

/// Read both sides strictly before merging folder metadata on a move.
#[cfg(windows)]
fn own_metadata(
    folder: &fs::File,
    path: &Path,
    destination: bool,
) -> Result<super::folder_metadata::OwnMetadata, String> {
    let attributes = if destination && holds_no_eas(folder) {
        Vec::new()
    } else {
        extended_attributes(folder).map_err(|error| {
            format!(
                "Read folder extended attributes [{}]: {error}",
                path.display()
            )
        })?
    };
    let names = if destination && holds_no_streams(folder) {
        Vec::new()
    } else {
        alternate_stream_names(folder)
            .map_err(|e| format!("List the folder's named streams: {e}"))?
    };
    let mut streams = Vec::with_capacity(names.len());
    for name in names {
        let hash = fs::File::open(stream_path(path, &name))
            .map_err(|e| e.to_string())
            .and_then(|mut stream| sumafile_transfer::staging::hash_file_contents(&mut stream))
            .map_err(|e| {
                format!(
                    "Read the folder stream {} of {}: {e}",
                    name.to_string_lossy(),
                    path.display()
                )
            })?;
        streams.push((name.to_string_lossy().into_owned(), hash));
    }
    Ok(super::folder_metadata::OwnMetadata::new(
        attributes
            .into_iter()
            .map(|entry| (entry.name, entry.flags, entry.value))
            .collect(),
        streams,
    ))
}

/// Whether the stream `name` of the folder at `dst` is what a pass stopped or
/// failed while writing the same stream of `src` leaves (`unfinished_copy`).
/// One that cannot be read counts as not.
#[cfg(windows)]
fn unfinished_stream(src: &Path, dst: &Path, name: &str) -> bool {
    let name = std::ffi::OsStr::new(name);
    let opened = fs::File::open(stream_path(dst, name))
        .and_then(|there| Ok((there, fs::File::open(stream_path(src, name))?)));
    match opened.and_then(|(mut there, mut moved)| {
        super::folder_metadata::unfinished_copy(&mut there, &mut moved)
    }) {
        Ok(unfinished) => unfinished,
        Err(error) => {
            log::debug!(
                "The stream {} of {} could not be compared with that of {}: {error}",
                name.to_string_lossy(),
                dst.display(),
                src.display()
            );
            false
        }
    }
}

#[cfg(windows)]
fn log_folder_part(part: &FolderMetadata, what: &str, src: &Path, dst: &Path) {
    match part {
        FolderMetadata::Dropped => log::warn!(
            "{} was made without the {what} of {}: the destination cannot hold them",
            dst.display(),
            src.display()
        ),
        FolderMetadata::Failed(reason) => log::warn!(
            "{} was made without the {what} of {}: {reason}",
            dst.display(),
            src.display()
        ),
        FolderMetadata::Untouched | FolderMetadata::Carried => {}
    }
}

/// Encrypts the folder this pass made at `dst`, as its source is. No handle
/// is held on it meanwhile: EncryptFile needs the folder to itself, and one
/// that another program holds for a moment (Explorer, an antivirus) is tried
/// again.
#[cfg(windows)]
fn encrypt_created_folder(dst: &Path) -> Result<(), String> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{EncryptFileW, FILE_ATTRIBUTE_ENCRYPTED};
    let encrypted = || -> Result<bool, String> {
        let folder = folder_for_its_attributes(dst)?;
        Ok(checked_directory_attributes(&folder)? & FILE_ATTRIBUTE_ENCRYPTED != 0)
    };
    // A folder made in an encrypted folder is encrypted already.
    if encrypted()? {
        return Ok(());
    }
    let name: Vec<u16> = dst.as_os_str().encode_wide().chain(Some(0)).collect();
    const TRIES: u32 = 5;
    for attempt in 1..=TRIES {
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, dst);
        if unsafe { EncryptFileW(name.as_ptr()) } != 0 {
            break;
        }
        let error = std::io::Error::last_os_error();
        if error.raw_os_error() == Some(32) && attempt < TRIES {
            std::thread::sleep(std::time::Duration::from_millis(50));
            continue;
        }
        return Err(format!("it cannot encrypt it ({error})"));
    }
    if encrypted()? {
        Ok(())
    } else {
        Err("it was not encrypted".to_string())
    }
}

/// `dst` opened only to read its attributes, sharing everything.
#[cfg(windows)]
fn folder_for_its_attributes(dst: &Path) -> Result<fs::File, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES,
        FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE,
    };
    fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(dst)
        .map_err(|e| {
            format!(
                "The destination folder could not be opened [{}]: {e}",
                dst.display()
            )
        })
}

/// The destination folder of a moved folder, checked to be a real folder and
/// held so that nobody deletes or renames it while the source folder is
/// deleted. Other programs may still write in it and list it: the hold is
/// the one `cmd.exe` keeps on its current folder. Where even that is refused,
/// the folder is checked without being held.
#[cfg(windows)]
pub fn pin_destination_folder(dst: &Path) -> Result<fs::File, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_TRAVERSE,
    };
    let held = fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES | FILE_TRAVERSE)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(dst);
    let folder = match held {
        Ok(folder) => folder,
        Err(error) if matches!(error.raw_os_error(), Some(5 | 32)) => {
            folder_for_its_attributes(dst)?
        }
        Err(error) => {
            return Err(format!(
                "The destination folder could not be opened [{}]: {error}",
                dst.display()
            ))
        }
    };
    checked_directory_attributes(&folder).map_err(|e| format!("{e} [{}]", dst.display()))?;
    Ok(folder)
}

/// What a move needs of a folder it made and gave the source folder's own
/// metadata, before it deletes the source folder (open as `source`, at
/// `src`): the destination is still a real folder, held meanwhile
/// (`pin_destination_folder`), and the extended attributes and named streams
/// copied to it still match the source's.
#[cfg(windows)]
pub fn guard_folder_metadata(
    source: &fs::File,
    src: &Path,
    dst: &Path,
) -> Result<Option<fs::File>, String> {
    check_retirement_metadata(source, src, dst, false)
}

/// A lost rename reply gives no proof that the final file is our staging
/// object. Check user attributes and the contents of every required stream
/// while the caller pins both regular files against writes and deletion.
#[cfg(windows)]
pub fn copied_metadata_matches(
    source: &fs::File,
    src: &Path,
    destination: &fs::File,
    dst: &Path,
) -> Result<bool, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ};

    let attributes = extended_attributes(source).map_err(|e| e.to_string())?;
    if !attributes.is_empty()
        && !same_extended_attributes(
            &attributes,
            &extended_attributes(destination).map_err(|e| e.to_string())?,
        )
    {
        return Ok(false);
    }
    for name in alternate_stream_names(source).map_err(|e| e.to_string())? {
        let open = |path: &Path| {
            fs::OpenOptions::new()
                .read(true)
                .share_mode(FILE_SHARE_READ)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
                .open(stream_path(path, &name))
                .map_err(|e| e.to_string())
        };
        let mut left = open(src)?;
        let mut right = open(dst)?;
        if sumafile_transfer::staging::hash_file_contents(&mut left)?
            != sumafile_transfer::staging::hash_file_contents(&mut right)?
        {
            return Ok(false);
        }
    }
    Ok(true)
}

/// Even with consent for unsupported metadata, recheck everything the
/// destination can store before deleting a source folder.
#[cfg(windows)]
pub fn check_retirement_metadata(
    source: &fs::File,
    src: &Path,
    dst: &Path,
    consent: bool,
) -> Result<Option<fs::File>, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_EA, FILE_SHARE_DELETE,
        FILE_SHARE_READ, FILE_SHARE_WRITE,
    };
    let pin = pin_destination_folder(dst)?;
    let attributes = extended_attributes(source).map_err(|e| e.to_string())?;
    if !attributes.is_empty() && !(consent && holds_no_eas(&pin)) {
        let copied = fs::OpenOptions::new()
            .access_mode(FILE_READ_EA)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(dst)
            .and_then(|folder| extended_attributes(&folder))
            .map_err(|e| e.to_string())?;
        if !same_extended_attributes(&attributes, &copied) {
            return Err(format!(
                "The folder's extended attributes changed after they were copied [{}]",
                dst.display()
            ));
        }
    }
    if consent && holds_no_streams(&pin) {
        return Ok(Some(pin));
    }
    for name in alternate_stream_names(source).map_err(|e| e.to_string())? {
        let hash = |p: &Path| {
            let mut stream = fs::File::open(stream_path(p, &name)).map_err(|e| e.to_string())?;
            // The move is finishing: a cancel does not stop it here.
            sumafile_transfer::staging::hash_file_contents_to_the_end(&mut stream)
        };
        let copied = hash(dst).map_err(|e| {
            format!(
                "The folder stream {} is not at the destination [{}]: {e}",
                name.to_string_lossy(),
                dst.display()
            )
        })?;
        if hash(src)? != copied {
            return Err(format!(
                "The folder stream {} changed after it was copied [{}]",
                name.to_string_lossy(),
                dst.display()
            ));
        }
    }
    Ok(Some(pin))
}

/// The user extended attributes of the already-open object, without Windows'
/// own (`$KERNEL.`). The common empty case allocates nothing. NT can return a
/// partial list on overflow, so the query restarts with a larger buffer and no
/// entry is lost. A list that does not hold together is an error.
#[cfg(windows)]
pub(crate) fn extended_attributes(file: &fs::File) -> std::io::Result<Vec<ExtendedAttribute>> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::{Wdk::Storage::FileSystem::NtQueryEaFile, Win32::Foundation::*};
    let mut short = [0u32; 64];
    let mut large = Vec::new();
    let mut attributes = Vec::new();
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
        #[cfg(test)]
        let status = tests::ea_query_status().unwrap_or(status);
        match status {
            STATUS_NO_EAS_ON_FILE | STATUS_NO_MORE_EAS => return Ok(attributes),
            STATUS_EAS_NOT_SUPPORTED | STATUS_NOT_SUPPORTED | STATUS_INVALID_DEVICE_REQUEST
                if restart =>
            {
                return Ok(attributes)
            }
            STATUS_BUFFER_OVERFLOW | STATUS_BUFFER_TOO_SMALL if size < 128 * 1024 => {
                large.resize(32 * 1024, 0);
                attributes.clear();
                restart = true;
            }
            STATUS_SUCCESS if io.Information == 0 => return Ok(attributes),
            STATUS_SUCCESS if io.Information <= size => {
                // NtQueryEaFile returned precisely this many initialized bytes.
                attributes.extend(user_extended_attributes(unsafe {
                    std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), io.Information)
                })?);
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

/// Why a destination did not take a list of extended attributes.
#[cfg(windows)]
#[derive(Debug)]
enum EaRefused {
    /// It holds no extended attributes at all.
    NotHeld,
    Failed(std::io::Error),
}

/// Writes one `FILE_FULL_EA_INFORMATION` list (`build_ea_list`) to `file`,
/// open at `path`, in one call.
#[cfg(windows)]
fn write_extended_attributes(file: &fs::File, path: &Path, list: &[u8]) -> Result<(), EaRefused> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::{
        Wdk::Storage::FileSystem::NtSetEaFile, Win32::Foundation::RtlNtStatusToDosError,
    };
    // NtSetEaFile reads the list in four-byte words.
    let mut words = vec![0u32; list.len().div_ceil(4)];
    // SAFETY: `words` owns at least `list.len()` initialized bytes.
    unsafe { std::slice::from_raw_parts_mut(words.as_mut_ptr().cast::<u8>(), list.len()) }
        .copy_from_slice(list);
    let mut io = windows_sys::Win32::System::IO::IO_STATUS_BLOCK::default();
    // A test's status stands in for the call, so nothing is written when the
    // test says the drive refused.
    #[cfg(test)]
    let injected = tests::ea_set_status();
    #[cfg(not(test))]
    let injected: Option<i32> = None;
    let status = match injected {
        Some(status) => status,
        None => {
            sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Set, path);
            unsafe {
                NtSetEaFile(
                    file.as_raw_handle().cast(),
                    &mut io,
                    words.as_ptr().cast(),
                    list.len() as u32,
                )
            }
        }
    };
    if status == 0 {
        Ok(())
    } else if destination_holds_no_eas(status) {
        Err(EaRefused::NotHeld)
    } else {
        Err(EaRefused::Failed(std::io::Error::from_raw_os_error(
            unsafe { RtlNtStatusToDosError(status) } as i32,
        )))
    }
}

/// The flags of the volume `file` is on, or `None` when it does not answer.
#[cfg(windows)]
fn volume_flags(file: &fs::File) -> Option<u32> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::GetVolumeInformationByHandleW;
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
    answered.then_some(flags)
}

/// Whether the volume of `file` says it holds no named streams. A volume
/// that does not answer is taken to hold them; creating a stream then tells.
#[cfg(windows)]
fn holds_no_streams(file: &fs::File) -> bool {
    #[cfg(test)]
    if tests::no_streams() {
        return true;
    }
    volume_lacks(volume_flags(file), FILE_NAMED_STREAMS)
}

/// Whether the volume of `file` says it holds no extended attributes. A
/// volume that does not answer is taken to hold them; the write then tells.
#[cfg(windows)]
fn holds_no_eas(file: &fs::File) -> bool {
    volume_lacks(volume_flags(file), FILE_SUPPORTS_EXTENDED_ATTRIBUTES)
}

/// The names of a file's named data streams, without the leading colon and
/// the `:$DATA` type: `Zone.Identifier`.
#[cfg(windows)]
pub(crate) fn alternate_stream_names(file: &fs::File) -> std::io::Result<Vec<std::ffi::OsString>> {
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
pub(crate) fn stream_path(path: &Path, name: &std::ffi::OsStr) -> std::path::PathBuf {
    let mut full = stream_base(path).as_os_str().to_os_string();
    full.push(":");
    full.push(name);
    full.into()
}

/// `path` without a trailing separator, which a folder reached as
/// `root.join(relative)` with nothing relative has: a stream's name goes
/// straight after the file's or folder's name. A drive's root keeps its own.
#[cfg_attr(not(windows), allow(dead_code))]
fn stream_base(path: &Path) -> &Path {
    path.components().as_path()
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
    if sync || verify {
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Flush, destination);
        output.sync_all().map_err(StreamFailure::Io)?;
    }
    drop(output);
    if verify {
        // Like the file's own bytes, the copy is read back from the drive,
        // past the cache that holds what was just written.
        use sumafile_transfer::staging::{hash_file_contents, hash_file_from_disk};
        let source = hash_file_contents(&mut input)
            .map_err(|e| StreamFailure::Io(std::io::Error::other(e)))?;
        let (copy, _) = hash_file_from_disk(&stream_path(destination, name))
            .map_err(|e| StreamFailure::Io(std::io::Error::other(e)))?;
        if source != copy {
            return Err(StreamFailure::Differs);
        }
    }
    Ok(())
}

/// Times set with the standard library (main's a8ea87a), on every platform.
#[cfg(test)]
mod times_tests {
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

/// Tests that run on every platform: the decisions and the list formats,
/// apart from the calls that make them.
#[cfg(test)]
mod neutral_tests {
    use super::{
        build_ea_list, destination_holds_no_eas, is_kernel_ea, metadata_outcome, parse_ea_list,
        user_extended_attributes, volume_lacks, ExtendedAttribute, StreamFailure, StreamsNotCopied,
        FILE_NAMED_STREAMS, FILE_SUPPORTS_EXTENDED_ATTRIBUTES,
    };

    fn ea(flags: u8, name: &[u8], value: &[u8]) -> ExtendedAttribute {
        ExtendedAttribute {
            flags,
            name: name.to_vec(),
            value: value.to_vec(),
        }
    }

    /// A folder reached as `root.join(relative)` with nothing relative ends in
    /// a separator ("C:\\out\\album\\"), and "album\\:tag" is no name Windows
    /// takes (os error 123): a stream goes straight after the folder's name.
    #[test]
    fn a_stream_goes_straight_after_the_folder_s_name() {
        use std::path::Path;
        let root = Path::new("/out");
        let album = root.join("album").join("");
        assert!(album
            .as_os_str()
            .to_string_lossy()
            .ends_with(std::path::MAIN_SEPARATOR));
        assert_eq!(super::stream_base(&album), Path::new("/out/album"));
        assert_eq!(
            super::stream_base(Path::new("/out/album")),
            Path::new("/out/album")
        );
        assert_eq!(super::stream_base(Path::new("/")), Path::new("/"));
    }

    #[test]
    fn kernel_eas_are_told_by_their_prefix_in_any_case() {
        for name in [
            &b"$KERNEL.PURGE.ESBCACHE"[..],
            b"$Kernel.Purge.CIpCache",
            b"$kernel.smartlocker.originclaim",
            b"$KERNEL.",
        ] {
            assert!(is_kernel_ea(name), "{}", String::from_utf8_lossy(name));
        }
        for name in [
            &b"$KERNEL"[..],
            b"$KERNELX.A",
            b"KERNEL.A",
            b"SumaFile",
            b"",
        ] {
            assert!(!is_kernel_ea(name), "{}", String::from_utf8_lossy(name));
        }
    }

    #[test]
    fn an_ea_list_reads_back_as_it_was_built() {
        // The list the Windows test builds by hand: one entry, SumaFile=abc.
        let mut one = vec![0, 0, 0, 0, 0, 8, 3, 0];
        one.extend_from_slice(b"SumaFile\0abc");
        assert_eq!(build_ea_list(&[ea(0, b"SumaFile", b"abc")]), one);

        let three = vec![
            ea(0x80, b"A", b""),
            ea(0, b"FIVE5", b"xyz"),
            ea(0x80, b"EIGHT888", b"0123"),
        ];
        let list = build_ea_list(&three);
        assert_eq!(parse_ea_list(&list).unwrap(), three);
        let mut at = 0;
        loop {
            let next = u32::from_le_bytes(list[at..at + 4].try_into().unwrap()) as usize;
            if next == 0 {
                break;
            }
            assert_eq!(next % 4, 0, "each entry starts on a four-byte boundary");
            at += next;
        }
        assert!(build_ea_list(&[]).is_empty());
        assert!(parse_ea_list(&[]).unwrap().is_empty());
    }

    #[test]
    fn kernel_eas_are_left_out_of_what_is_copied() {
        let list = build_ea_list(&[
            ea(0, b"SumaFile", b"abc"),
            ea(0, b"$KERNEL.PURGE.ESBCACHE", b"xyz"),
            ea(0x80, b"user.b", b""),
            ea(0, b"$Kernel.Smartlocker.OriginClaim", b"1"),
        ]);
        assert_eq!(
            user_extended_attributes(&list).unwrap(),
            vec![ea(0, b"SumaFile", b"abc"), ea(0x80, b"user.b", b"")]
        );
        let only_kernel = build_ea_list(&[ea(0, b"$KERNEL.PURGE.ESBCACHE", b"xyz")]);
        assert!(user_extended_attributes(&only_kernel).unwrap().is_empty());
    }

    #[test]
    fn a_malformed_ea_list_is_an_error_not_a_panic() {
        let good = build_ea_list(&[ea(0, b"AB", b"cd"), ea(0, b"EF", b"gh")]);
        let mut cases: Vec<Vec<u8>> = (1..8).map(|n| good[..n].to_vec()).collect();
        let mut long_name = good.clone();
        long_name[5] = 200; // a name past the end
        cases.push(long_name);
        let mut no_nul = good.clone();
        no_nul[10] = b'X'; // the NUL after "AB"
        cases.push(no_nul);
        let mut long_value = good.clone();
        long_value[6] = 0xff; // a value past the end
        cases.push(long_value);
        let mut odd_next = good.clone();
        odd_next[0] = 13; // not a multiple of four
        cases.push(odd_next);
        let mut short_next = good.clone();
        short_next[0] = 4; // inside its own entry
        cases.push(short_next);
        let mut far_next = good.clone();
        far_next[0] = 200; // past the end
        cases.push(far_next);
        for case in cases {
            let error = parse_ea_list(&case).unwrap_err();
            assert_eq!(error.kind(), std::io::ErrorKind::InvalidData, "{case:?}");
        }
    }

    #[test]
    fn kernel_eas_order_and_case_do_not_make_two_lists_differ() {
        use super::same_extended_attributes;
        let source = [ea(0, b"user.b", b"2"), ea(0, b"SumaFile", b"abc")];
        let copied = [
            ea(0, b"SUMAFILE", b"abc"),
            ea(0, b"$KERNEL.PURGE.ESBCACHE", b"x"),
            ea(0, b"USER.B", b"2"),
        ];
        assert!(same_extended_attributes(&source, &copied));
        assert!(!same_extended_attributes(
            &source,
            &[ea(0, b"SUMAFILE", b"abc")]
        ));
        assert!(!same_extended_attributes(
            &source,
            &[ea(0, b"SUMAFILE", b"abd"), ea(0, b"USER.B", b"2")]
        ));
        assert!(same_extended_attributes(&[], &[ea(0, b"$Kernel.X", b"1")]));
    }

    #[test]
    fn the_statuses_of_a_destination_without_eas() {
        for status in [0xC000_004F_u32, 0xC000_00BB, 0xC000_0010] {
            assert!(destination_holds_no_eas(status as i32), "{status:#x}");
        }
        for status in [
            0_u32,
            0xC000_0022, // access denied
            0xC000_007F, // disk full
            0xC000_0043, // sharing violation
            0x8000_0013, // invalid EA name
            0xC000_0050, // EA too large
        ] {
            assert!(!destination_holds_no_eas(status as i32), "{status:#x}");
        }
    }

    #[test]
    fn a_volume_that_does_not_answer_is_taken_to_hold_what_it_is_asked() {
        assert!(!volume_lacks(None, FILE_SUPPORTS_EXTENDED_ATTRIBUTES));
        assert!(volume_lacks(
            Some(0x0004_0000),
            FILE_SUPPORTS_EXTENDED_ATTRIBUTES
        ));
        assert!(!volume_lacks(
            Some(0x0084_0000),
            FILE_SUPPORTS_EXTENDED_ATTRIBUTES
        ));
        assert!(volume_lacks(Some(0), FILE_NAMED_STREAMS));
        assert!(!volume_lacks(Some(0x0004_0000), FILE_NAMED_STREAMS));
    }

    #[test]
    fn an_ea_failure_does_not_hide_what_happened_to_the_streams() {
        let failed = |m: &str| Err::<(), String>(m.to_string());
        assert_eq!(metadata_outcome(Ok(()), Ok(2)), Ok(2));
        assert_eq!(
            metadata_outcome(Ok(()), Err(StreamsNotCopied::Unsupported)),
            Err(StreamsNotCopied::Unsupported)
        );
        assert_eq!(
            metadata_outcome(failed("Preserve extended attributes: x"), Ok(2)),
            Err(StreamsNotCopied::Failed(
                "Preserve extended attributes: x".to_string()
            ))
        );
        assert_eq!(
            metadata_outcome(failed("a"), Err(StreamsNotCopied::Failed("s".to_string()))),
            Err(StreamsNotCopied::Failed("a; s".to_string()))
        );
        assert_eq!(
            metadata_outcome(failed("a"), Err(StreamsNotCopied::Unsupported)),
            Err(StreamsNotCopied::Failed(
                "a; the destination cannot hold named streams".to_string()
            ))
        );
        assert_eq!(
            metadata_outcome(failed("a"), Err(StreamsNotCopied::Differs("s".to_string()))),
            Err(StreamsNotCopied::Differs("s; a".to_string()))
        );
    }

    #[test]
    fn a_stream_failure_says_why() {
        assert_eq!(
            StreamFailure::Unsupported.to_string(),
            "the destination cannot hold named streams"
        );
        let busy = StreamFailure::Io(std::io::Error::from_raw_os_error(32)).to_string();
        assert!(busy.contains("(os error 32)"), "{busy}");
        assert!(StreamFailure::Differs
            .to_string()
            .contains("differs from the source"));
    }
}

#[cfg(all(test, windows))]
pub(crate) mod tests {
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
        static EA_SET_STATUS: Cell<Option<i32>> = const { Cell::new(None) };
        static EA_QUERY_STATUS: Cell<Option<i32>> = const { Cell::new(None) };
        static NO_STREAMS: Cell<bool> = const { Cell::new(false) };
    }

    /// Whether this thread's volumes say they hold no named streams.
    pub(super) fn no_streams() -> bool {
        NO_STREAMS.get()
    }

    /// A folder with one named stream, tag, and one user extended attribute.
    fn folder_with_metadata(path: &Path, tag: &[u8]) {
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_ATTRIBUTES, FILE_WRITE_EA,
        };
        fs::create_dir_all(path).unwrap();
        fs::write(super::stream_path(path, std::ffi::OsStr::new("tag")), tag).unwrap();
        let folder = fs::OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_EA)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)
            .unwrap();
        give_an_extended_attribute(&folder, path);
    }

    fn folder_extended_attributes(path: &Path) -> Vec<super::ExtendedAttribute> {
        use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_EA};
        let folder = fs::OpenOptions::new()
            .access_mode(FILE_READ_EA)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)
            .unwrap();
        super::extended_attributes(&folder).unwrap()
    }

    fn folder_stream(path: &Path) -> std::io::Result<Vec<u8>> {
        fs::read(super::stream_path(path, std::ffi::OsStr::new("tag")))
    }

    #[test]
    fn a_new_folder_takes_the_source_folder_s_stream_and_extended_attribute() {
        let root = folder("folder-carried");
        let (src, dst) = (root.join("src"), root.join("dst"));
        folder_with_metadata(&src, b"folder stream");
        fs::create_dir(&dst).unwrap();
        assert_eq!(
            super::preserve_directory_streams(&src, &dst, true, true),
            Ok(super::FolderMetadata::Carried)
        );
        assert_eq!(folder_stream(&dst).unwrap(), b"folder stream");
        assert_eq!(
            folder_extended_attributes(&dst),
            folder_extended_attributes(&src)
        );
        remove(&root);
    }

    #[test]
    fn a_new_folder_on_a_volume_without_streams_is_made_without_them() {
        let root = folder("folder-no-streams");
        let (src, dst) = (root.join("src"), root.join("dst"));
        fs::create_dir_all(&src).unwrap();
        fs::write(super::stream_path(&src, std::ffi::OsStr::new("tag")), b"x").unwrap();
        fs::create_dir(&dst).unwrap();
        NO_STREAMS.set(true);
        let outcome = super::preserve_directory_streams(&src, &dst, true, true);
        NO_STREAMS.set(false);
        assert_eq!(outcome, Ok(super::FolderMetadata::Dropped));
        assert!(folder_stream(&dst).is_err());
        remove(&root);
    }

    #[test]
    fn a_folder_extended_attribute_the_destination_cannot_hold_is_left_out() {
        let root = folder("folder-ea-not-held");
        let (src, dst) = (root.join("src"), root.join("dst"));
        fs::create_dir_all(&src).unwrap();
        {
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_ATTRIBUTES, FILE_WRITE_EA,
            };
            let folder = fs::OpenOptions::new()
                .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_EA)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
                .open(&src)
                .unwrap();
            give_an_extended_attribute(&folder, &src);
        }
        fs::create_dir(&dst).unwrap();
        EA_SET_STATUS.set(Some(0xC000_004F_u32 as i32)); // STATUS_EAS_NOT_SUPPORTED
        let outcome = super::preserve_directory_streams(&src, &dst, true, true);
        EA_SET_STATUS.set(None);
        assert_eq!(outcome, Ok(super::FolderMetadata::Dropped));
        assert!(folder_extended_attributes(&dst).is_empty());
        remove(&root);
    }

    #[test]
    fn a_folder_extended_attribute_that_fails_to_be_written_is_a_failure_for_the_move() {
        let root = folder("folder-ea-failed");
        let (src, dst) = (root.join("src"), root.join("dst"));
        folder_with_metadata(&src, b"folder stream");
        fs::create_dir(&dst).unwrap();
        EA_SET_STATUS.set(Some(0xC000_0022_u32 as i32)); // STATUS_ACCESS_DENIED
        let outcome = super::preserve_directory_streams(&src, &dst, true, true);
        EA_SET_STATUS.set(None);
        match outcome {
            Ok(super::FolderMetadata::Failed(reason)) => {
                assert!(reason.contains("extended attributes"), "{reason}")
            }
            other => panic!("{other:?}"),
        }
        // The stream still went.
        assert_eq!(folder_stream(&dst).unwrap(), b"folder stream");
        remove(&root);
    }

    #[test]
    fn a_merge_leaves_the_folder_that_was_there_as_it_is() {
        let root = folder("folder-merge");
        let (src, dst) = (root.join("src"), root.join("dst"));
        folder_with_metadata(&src, b"new");
        fs::create_dir_all(&dst).unwrap();
        fs::write(
            super::stream_path(&dst, std::ffi::OsStr::new("tag")),
            b"old",
        )
        .unwrap();
        assert_eq!(
            super::preserve_directory_streams(&src, &dst, false, false),
            Ok(super::FolderMetadata::Untouched)
        );
        assert_eq!(folder_stream(&dst).unwrap(), b"old");
        remove(&root);
    }

    /// A move retried after the folder it made did not take the moved
    /// folder's metadata finds that folder there: it is given the metadata
    /// now, so the source folder is not deleted with the only copy.
    #[test]
    fn a_folder_moved_into_one_that_has_nothing_of_its_own_gives_it_its_metadata() {
        let root = folder("folder-there-empty");
        let (src, dst) = (root.join("src"), root.join("dst"));
        folder_with_metadata(&src, b"moved");
        fs::create_dir_all(&dst).unwrap();
        assert_eq!(
            super::preserve_directory_streams(&src, &dst, false, true),
            Ok(super::FolderMetadata::Carried)
        );
        assert_eq!(folder_stream(&dst).unwrap(), b"moved");
        assert!(super::same_extended_attributes(
            &folder_extended_attributes(&src),
            &folder_extended_attributes(&dst)
        ));
        // Once it holds the same, a further pass counts it as carried.
        assert_eq!(
            super::preserve_directory_streams(&src, &dst, false, true),
            Ok(super::FolderMetadata::Carried)
        );
        remove(&root);
    }

    /// A pass stopped or failed while it wrote the folder stream left an
    /// empty or shortened copy of it: the next pass finishes it, and the
    /// source folder can go.
    #[test]
    fn a_folder_stream_an_earlier_pass_left_unfinished_is_finished() {
        for (label, left) in [("empty", &b""[..]), ("short", &b"mov"[..])] {
            let root = folder(&format!("folder-there-unfinished-{label}"));
            let (src, dst) = (root.join("src"), root.join("dst"));
            folder_with_metadata(&src, b"moved");
            fs::create_dir_all(&dst).unwrap();
            fs::write(super::stream_path(&dst, std::ffi::OsStr::new("tag")), left).unwrap();
            assert_eq!(
                super::preserve_directory_streams(&src, &dst, false, true),
                Ok(super::FolderMetadata::Carried),
                "{label}"
            );
            assert_eq!(folder_stream(&dst).unwrap(), b"moved", "{label}");
            remove(&root);
        }
    }

    /// A moved folder with nothing of its own leaves the folder there, and
    /// what it holds, unread and as it is: a stream there that cannot be read
    /// (held here by another handle that shares nothing) keeps no source.
    #[test]
    fn a_moved_folder_with_nothing_of_its_own_leaves_the_folder_there() {
        let root = folder("folder-there-nothing-moved");
        let (src, dst) = (root.join("src"), root.join("dst"));
        fs::create_dir_all(&src).unwrap();
        fs::create_dir_all(&dst).unwrap();
        let stream = super::stream_path(&dst, std::ffi::OsStr::new("tag"));
        fs::write(&stream, b"its own").unwrap();
        let held = fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&stream)
            .unwrap();
        assert!(
            fs::File::open(&stream).is_err(),
            "the stream cannot be read"
        );
        assert_eq!(
            super::preserve_directory_streams(&src, &dst, false, true),
            Ok(super::FolderMetadata::Untouched)
        );
        drop(held);
        assert_eq!(folder_stream(&dst).unwrap(), b"its own");
        remove(&root);
    }

    #[test]
    fn a_folder_moved_into_one_with_its_own_metadata_leaves_both_as_they_are() {
        let root = folder("folder-there-own");
        let (src, dst) = (root.join("src"), root.join("dst"));
        folder_with_metadata(&src, b"moved");
        fs::create_dir_all(&dst).unwrap();
        fs::write(
            super::stream_path(&dst, std::ffi::OsStr::new("tag")),
            b"its own",
        )
        .unwrap();
        match super::preserve_directory_streams(&src, &dst, false, true) {
            Ok(super::FolderMetadata::Failed(reason)) => {
                assert!(reason.contains("already there"), "{reason}")
            }
            other => panic!("{other:?}"),
        }
        assert_eq!(folder_stream(&dst).unwrap(), b"its own");
        assert!(folder_extended_attributes(&dst).is_empty());
        assert_eq!(folder_stream(&src).unwrap(), b"moved");
        remove(&root);
    }

    #[test]
    fn a_destination_folder_another_program_writes_into_is_still_held() {
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ADD_FILE, FILE_FLAG_BACKUP_SEMANTICS, FILE_LIST_DIRECTORY, FILE_SHARE_DELETE,
            FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        let root = folder("folder-held-writer");
        let (src, dst) = (root.join("src"), root.join("dst"));
        fs::create_dir(&src).unwrap();
        fs::create_dir(&dst).unwrap();
        let source = fs::File::options()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&src)
            .unwrap();
        let writer = fs::OpenOptions::new()
            .access_mode(FILE_LIST_DIRECTORY | FILE_ADD_FILE)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&dst)
            .unwrap();
        let held = super::guard_folder_metadata(&source, &src, &dst)
            .expect("checked while another program writes in it")
            .expect("and held");
        drop(writer);
        assert!(
            fs::remove_dir(&dst).is_err(),
            "nobody deletes it while it is held"
        );
        drop((held, source));
        remove(&root);
    }

    #[test]
    fn a_destination_folder_another_program_may_delete_is_still_checked() {
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_FLAG_BACKUP_SEMANTICS, FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE,
            FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        let root = folder("folder-held-deleter");
        let (src, dst) = (root.join("src"), root.join("dst"));
        fs::create_dir(&src).unwrap();
        fs::create_dir(&dst).unwrap();
        let source = fs::File::options()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&src)
            .unwrap();
        let deleter = fs::OpenOptions::new()
            .access_mode(DELETE | FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&dst)
            .unwrap();
        assert!(super::guard_folder_metadata(&source, &src, &dst).is_ok());
        drop((deleter, source));
        remove(&root);
    }

    /// The answer this thread's `NtSetEaFile` gives instead of its own.
    pub(super) fn ea_set_status() -> Option<i32> {
        EA_SET_STATUS.get()
    }

    /// The answer this thread's `NtQueryEaFile` gives instead of its own.
    pub(super) fn ea_query_status() -> Option<i32> {
        EA_QUERY_STATUS.get()
    }

    fn open_new(path: &Path) -> fs::File {
        fs::OpenOptions::new()
            .create_new(true)
            .read(true)
            .write(true)
            .open(path)
            .unwrap()
    }

    /// Gives `file`, open at `path`, one user extended attribute: SumaFile=abc.
    pub(crate) fn give_an_extended_attribute(file: &fs::File, path: &Path) {
        let list = super::build_ea_list(&[super::ExtendedAttribute {
            flags: 0,
            name: b"SumaFile".to_vec(),
            value: b"abc".to_vec(),
        }]);
        super::write_extended_attributes(file, path, &list).unwrap();
    }

    /// A source with an extended attribute and a download mark, and a hidden
    /// partial file to copy them to, in `root`.
    fn download_with_an_extended_attribute(root: &Path) -> (PathBuf, fs::File, PathBuf, fs::File) {
        let source = root.join("setup.exe");
        let opened = open_new(&source);
        give_an_extended_attribute(&opened, &source);
        fs::write(
            root.join("setup.exe:Zone.Identifier"),
            b"[ZoneTransfer]\r\nZoneId=3\r\n",
        )
        .unwrap();
        let copy = root.join("copy.exe");
        let written = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .create_new(true)
            .attributes(FILE_ATTRIBUTE_HIDDEN)
            .open(&copy)
            .unwrap();
        (source, opened, copy, written)
    }

    #[test]
    fn a_real_named_extended_attribute_survives_copy() {
        let root = folder("ea-copy");
        let incoming = root.join("incoming");
        let outgoing = root.join("outgoing");
        let source = open_new(&incoming);
        let destination = open_new(&outgoing);
        give_an_extended_attribute(&source, &incoming);
        super::copy_alternate_streams(&source, &incoming, &destination, &outgoing, true).unwrap();
        let copied = super::extended_attributes(&source).unwrap();
        assert!(!copied.is_empty());
        assert_eq!(copied, super::extended_attributes(&destination).unwrap());
        drop((source, destination));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_destination_without_eas_reports_unsupported_even_when_the_stream_was_copied() {
        let root = folder("ea-not-held");
        let (source, opened, copy, written) = download_with_an_extended_attribute(&root);
        EA_SET_STATUS.set(Some(0xC000_004F_u32 as i32)); // STATUS_EAS_NOT_SUPPORTED
        let copied =
            super::copy_alternate_streams_checked(&opened, &source, &written, &copy, true, false);
        EA_SET_STATUS.set(None);
        assert_eq!(copied, Err(super::StreamsNotCopied::Unsupported));
        assert!(fs::read(root.join("copy.exe:Zone.Identifier")).is_ok());
        assert!(super::extended_attributes(&written).unwrap().is_empty());
        drop((opened, written));
        remove(&root);
    }

    #[test]
    fn an_ea_the_destination_refuses_is_a_failure_and_the_streams_are_still_copied() {
        let root = folder("ea-refused");
        let (source, opened, copy, written) = download_with_an_extended_attribute(&root);
        EA_SET_STATUS.set(Some(0xC000_0022_u32 as i32)); // STATUS_ACCESS_DENIED
        let copied =
            super::copy_alternate_streams_checked(&opened, &source, &written, &copy, true, false);
        EA_SET_STATUS.set(None);
        match copied {
            Err(super::StreamsNotCopied::Failed(message)) => {
                assert!(
                    message.contains("Preserve extended attributes"),
                    "{message}"
                )
            }
            other => panic!("{other:?}"),
        }
        assert!(super::extended_attributes(&written).unwrap().is_empty());
        assert_eq!(
            fs::read(root.join("copy.exe:Zone.Identifier")).unwrap(),
            fs::read(root.join("setup.exe:Zone.Identifier")).unwrap()
        );
        drop((opened, written));
        remove(&root);
    }

    #[test]
    fn an_unreadable_ea_list_fails_even_when_the_download_mark_was_copied() {
        let root = folder("ea-unreadable");
        let (source, opened, copy, written) = download_with_an_extended_attribute(&root);
        EA_QUERY_STATUS.set(Some(0xC000_0002_u32 as i32)); // STATUS_NOT_IMPLEMENTED
        let copied =
            super::copy_alternate_streams_checked(&opened, &source, &written, &copy, true, false);
        EA_QUERY_STATUS.set(None);
        assert!(
            matches!(copied, Err(super::StreamsNotCopied::Failed(message)) if message.contains("Read extended attributes"))
        );
        assert!(fs::read(root.join("copy.exe:Zone.Identifier")).is_ok());
        assert!(super::extended_attributes(&written).unwrap().is_empty());
        drop((opened, written));
        remove(&root);
    }

    /// On the FAT32 and exFAT disks CI makes (SUMAFILE_TEST_ROOT): the source
    /// is on this PC's NTFS temporary folder, the copy on the test disk.
    #[test]
    fn an_ea_and_a_stream_copied_to_a_drive_without_streams_or_eas() {
        let Some(test_root) = std::env::var_os("SUMAFILE_TEST_ROOT").map(PathBuf::from) else {
            eprintln!("SUMAFILE_TEST_ROOT is not set: no FAT32 or exFAT disk to copy to");
            return;
        };
        let root = folder("ea-to-fat");
        let target = test_root.join(format!("simplefile-ea-to-fat-{}", std::process::id()));
        fs::create_dir_all(&target).unwrap();
        let (source, opened, _, written) = download_with_an_extended_attribute(&root);
        drop(written);
        let copy = target.join("copy.exe");
        let written = partial(&copy);
        assert_eq!(
            super::copy_alternate_streams_checked(&opened, &source, &written, &copy, true, false),
            Err(super::StreamsNotCopied::Unsupported)
        );
        drop(written);

        let plain = root.join("plain.exe");
        let only_ea = open_new(&plain);
        give_an_extended_attribute(&only_ea, &plain);
        let copy = target.join("plain.exe");
        let written = partial(&copy);
        assert_eq!(
            super::copy_alternate_streams_checked(&only_ea, &plain, &written, &copy, true, false),
            Err(super::StreamsNotCopied::Unsupported)
        );
        drop((opened, only_ea, written));
        remove(&root);
        remove(&target);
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
