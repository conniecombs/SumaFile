use crate::path_conflict::{is_already_exists_error, path_exists_no_follow, rename_exclusive};
use crate::reliability::{Failure, Retry};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

mod read_back;

/// Legacy Win32 64-bit `FILE_INVALID_FILE_ID` (`0xFFFF_FFFF_FFFF_FFFF`), returned by
/// `GetFileInformationByHandle` on ReFS / Dev Drive files whose ID exceeds 64 bits.
pub const INVALID_LEGACY_FILE_ID_64: u64 = u64::MAX;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct FileIdentity(pub u64, pub u128);

impl Serialize for FileIdentity {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let low = self.1 as u64;
        let high = (self.1 >> 64) as u64;
        if high == 0 && low != INVALID_LEGACY_FILE_ID_64 {
            (self.0, low).serialize(serializer)
        } else {
            (self.0, low, high).serialize(serializer)
        }
    }
}

impl<'de> Deserialize<'de> for FileIdentity {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        #[serde(untagged)]
        enum WireIdentity {
            Legacy64((u64, u64)),
            Full128((u64, u64, u64)),
        }

        match WireIdentity::deserialize(deserializer)? {
            WireIdentity::Legacy64((volume, low)) => {
                if low == 0 || low == INVALID_LEGACY_FILE_ID_64 {
                    return Err(serde::de::Error::custom(
                        "invalid legacy 64-bit file identity sentinel",
                    ));
                }
                Ok(FileIdentity(volume, u128::from(low)))
            }
            WireIdentity::Full128((volume, low, high)) => {
                let index = u128::from(low) | (u128::from(high) << 64);
                if index == 0 {
                    return Err(serde::de::Error::custom("zero 128-bit file identity"));
                }
                Ok(FileIdentity(volume, index))
            }
        }
    }
}

pub fn file_identity(path: &Path) -> Result<FileIdentity, String> {
    query_identity(path).map_err(|error| {
        format!(
            "Cannot establish file identity [{}]: {error}",
            path.display()
        )
    })
}

/// Only an open reporting NotFound is a missing name. An ID query can itself
/// fail after a successful open (for example when an SMB handle is lost).
fn query_identity(path: &Path) -> std::io::Result<FileIdentity> {
    crate::ops::record(crate::ops::Op::Stat, path);
    #[cfg(windows)]
    {
        let file = open_identity_handle(path)?;
        query_handle_id(&file)
            .map_err(|error| std::io::Error::other(format!("Query file ID: {error}")))
    }
    #[cfg(not(windows))]
    {
        use std::os::unix::fs::MetadataExt;
        let meta = fs::symlink_metadata(path)?;
        Ok(FileIdentity(meta.dev(), u128::from(meta.ino())))
    }
}

/// One read-only observation of a staging name or final name. Used only for
/// diagnostics when a rename's reply is in doubt. In particular, observing the
/// recorded ID at the destination cannot prove durability or completed moves.
pub(crate) fn check_identity(path: &Path, expected: FileIdentity) -> Result<(), String> {
    identity_observation(path, expected, query_identity(path))
}

/// A drop box can accept a file yet deny reopening it. A query of the
/// exact directory entry can still prove its full ID. This fallback is
/// only for direct completion. It never authorizes cleanup or retry.
pub fn check_direct_copy(path: &Path, expected: FileIdentity) -> Result<(), String> {
    let result = query_identity(path);
    #[cfg(windows)]
    let result = match result {
        Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
            directory_entry_identity(path)
        }
        other => other,
    };
    identity_observation(path, expected, result)
}

#[cfg(windows)]
fn directory_entry_identity(path: &Path) -> std::io::Result<FileIdentity> {
    use std::os::windows::{ffi::OsStrExt, fs::OpenOptionsExt, io::AsRawHandle};
    use windows_sys::Wdk::Storage::FileSystem::{
        FileIdExtdDirectoryInformation, NtQueryDirectoryFile, FILE_ID_EXTD_DIR_INFORMATION,
    };
    use windows_sys::Win32::Foundation::{RtlNtStatusToDosError, STATUS_SUCCESS, UNICODE_STRING};
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS,
        FILE_LIST_DIRECTORY,
    };
    use windows_sys::Win32::System::IO::IO_STATUS_BLOCK;

    let invalid = || std::io::Error::other("Cannot confirm the exact destination directory entry");
    let mut name: Vec<u16> = path
        .file_name()
        .ok_or_else(invalid)?
        .encode_wide()
        .collect();
    if name.is_empty() || name.len() > 255 {
        return Err(invalid());
    }
    let length = (name.len() * 2) as u16;
    let filter = UNICODE_STRING {
        Buffer: name.as_mut_ptr(),
        Length: length,
        MaximumLength: length,
    };
    let parent = fs::OpenOptions::new()
        .access_mode(FILE_LIST_DIRECTORY)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(path.parent().ok_or_else(invalid)?)?;
    let volume = query_handle_id(&parent)?.0;
    let mut completion = IO_STATUS_BLOCK::default();
    const CAPACITY: usize = std::mem::size_of::<FILE_ID_EXTD_DIR_INFORMATION>() + 255 * 2;
    #[repr(align(8))]
    struct Buffer([u8; CAPACITY]);
    let mut buffer = Buffer([0; CAPACITY]);
    // SAFETY: the handle is synchronous. The UTF-16 filter, output and
    // completion block live through the call. Ask for this leaf only.
    let status = unsafe {
        NtQueryDirectoryFile(
            parent.as_raw_handle() as _,
            std::ptr::null_mut(),
            None,
            std::ptr::null(),
            &mut completion,
            buffer.0.as_mut_ptr().cast(),
            buffer.0.len() as u32,
            FileIdExtdDirectoryInformation,
            true,
            &filter,
            true,
        )
    };
    if status != STATUS_SUCCESS {
        // SAFETY: convert a returned NTSTATUS without touching memory.
        let code = unsafe { RtlNtStatusToDosError(status) };
        return Err(std::io::Error::from_raw_os_error(code as i32));
    }
    let start = std::mem::offset_of!(FILE_ID_EXTD_DIR_INFORMATION, FileName);
    let end = start + usize::from(length);
    if completion.Information < end || completion.Information > buffer.0.len() {
        return Err(invalid());
    }
    // SAFETY: the fixed header contains only integers and fits the
    // initialized buffer. Check the variable-length name separately.
    let entry = unsafe {
        buffer
            .0
            .as_ptr()
            .cast::<FILE_ID_EXTD_DIR_INFORMATION>()
            .read_unaligned()
    };
    let id = u128::from_le_bytes(entry.FileId.Identifier);
    if id == 0
        || entry.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) != 0
        || entry.FileNameLength != u32::from(length)
        || !buffer.0[start..end]
            .iter()
            .copied()
            .eq(name.into_iter().flat_map(u16::to_le_bytes))
    {
        return Err(invalid());
    }
    Ok(FileIdentity(volume, id))
}

fn identity_observation(
    path: &Path,
    expected: FileIdentity,
    result: std::io::Result<FileIdentity>,
) -> Result<(), String> {
    match result {
        Ok(actual) if actual == expected => Ok(()),
        Ok(_) => Err(format!("File identity changed [{}]", path.display())),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            Err(format!("Name missing [{}]: {error}", path.display()))
        }
        Err(error) => Err(format!(
            "Cannot check file identity [{}]: {error}",
            path.display()
        )),
    }
}

pub(crate) fn describe_identity(path: &Path, expected: FileIdentity) -> String {
    check_identity(path, expected)
        .err()
        .unwrap_or_else(|| format!("Recorded file ID observed [{}]", path.display()))
}

/// Revision for an Undo receipt. Open the entry itself, never the link target or the
/// contents of a cloud placeholder. Keep the handle alive for all the queries.
#[cfg(windows)]
pub fn undo_revision(path: &Path, expected: Option<FileIdentity>) -> Option<String> {
    let file = open_for_identity(path).ok()?;
    let actual = file_id_from_handle(&file)?;
    if expected.is_some_and(|original| original != actual) && !renumbers_files(&file) {
        return None;
    }
    handle_revision(&file, actual)
}

/// Record a new folder before its contents and inherited timestamps change.
#[cfg(windows)]
pub fn directory_revision(path: &Path) -> Option<(FileIdentity, String)> {
    identity_and_revision(&open_for_identity(path).ok()?)
}

/// Bind a revision to the exact ID observed on the open file. Call again
/// after a rename or a pause rather than carrying this observation across it.
#[cfg(windows)]
pub fn identity_and_revision(file: &fs::File) -> Option<(FileIdentity, String)> {
    let identity = file_id_from_handle(file)?;
    Some((identity, handle_revision(file, identity)?))
}

/// Called after a successful rename by handle. Looking up the name again here
/// both costs an extra open and can accidentally adopt a replacement.
#[cfg(windows)]
pub fn published_revision(file: &fs::File) -> Option<String> {
    identity_and_revision(file).map(|(_, revision)| revision)
}

#[cfg(windows)]
fn handle_revision(file: &fs::File, FileIdentity(volume, id): FileIdentity) -> Option<String> {
    use std::os::windows::fs::MetadataExt;
    let meta = file.metadata().ok()?;
    let length = if meta.is_dir() { 0 } else { meta.len() };
    Some(format!(
        "{volume:x}.{id:x}.{length:x}.{:x}.{:x}.{:x}",
        meta.creation_time(),
        meta.last_write_time(),
        file_change_time(file).unwrap_or_default()
    ))
}

/// The identity of the file an open handle is of, wherever its path points
/// by now. `None` where the system cannot say.
pub fn open_file_identity(file: &fs::File) -> Option<FileIdentity> {
    #[cfg(windows)]
    {
        file_id_from_handle(file)
    }
    #[cfg(not(windows))]
    {
        use std::os::unix::fs::MetadataExt;
        let meta = file.metadata().ok()?;
        Some(FileIdentity(meta.dev(), u128::from(meta.ino())))
    }
}

#[cfg(test)]
thread_local! {
    static IDS_CHANGE_ON_RENAME: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

/// For a test, on its thread: every volume counts as one where a rename
/// gives a file a new ID.
#[cfg(test)]
pub(crate) fn pretend_ids_change_on_rename(pretend: bool) {
    IDS_CHANGE_ON_RENAME.with(|cell| cell.set(pretend));
}

fn pretended_ids_change() -> bool {
    #[cfg(test)]
    {
        IDS_CHANGE_ON_RENAME.with(std::cell::Cell::get)
    }
    #[cfg(not(test))]
    {
        false
    }
}

/// Whether the volume of `path` gives a file a new ID when the file is
/// renamed. FAT and exFAT do: a file's ID there is the place of its entry in
/// its folder, and a rename writes a new entry. An ownership record that
/// tells a file by its ID alone loses it there with the first rename.
///
/// A record asks this of a file it has open ([`identity_and_look`]); by path
/// it is asked by the tests, which behave otherwise on such a volume.
#[cfg(test)]
pub(crate) fn ids_change_on_rename(path: &Path) -> bool {
    if pretended_ids_change() {
        return true;
    }
    #[cfg(windows)]
    {
        open_for_identity(path).is_ok_and(|file| renumbers_files(&file))
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        false
    }
}

#[cfg(windows)]
fn query_renumbering(file: &fs::File) -> std::io::Result<bool> {
    if pretended_ids_change() {
        return Ok(true);
    }
    volume_renumbers_files(file)
}

#[cfg(windows)]
fn volume_renumbers_files(file: &fs::File) -> std::io::Result<bool> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::GetVolumeInformationByHandleW;

    let mut name = [0u16; 32];
    let ok = unsafe {
        GetVolumeInformationByHandleW(
            file.as_raw_handle() as _,
            std::ptr::null_mut(),
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            name.as_mut_ptr(),
            name.len() as u32,
        )
    };
    if ok == 0 {
        return Err(std::io::Error::last_os_error());
    }
    let length = name
        .iter()
        .position(|&unit| unit == 0)
        .filter(|&length| length > 0)
        .ok_or_else(|| std::io::Error::other("Missing file system name"))?;
    let name = String::from_utf16(&name[..length]).map_err(std::io::Error::other)?;
    Ok(is_fat_family(&name))
}

/// Whether the file open as `file` is on a volume without lasting file IDs
/// (FAT, FAT32, exFAT). There a file gets a new ID when it is renamed, and
/// also when it is encrypted, which writes it anew.
#[cfg(windows)]
pub fn renumbers_files(file: &fs::File) -> bool {
    // An unknown volume cannot justify relaxing a file ID check. Creating
    // an ownership record needs a definite answer in either direction.
    query_renumbering(file).unwrap_or(false)
}

/// Windows names the file system of a volume: `FAT` (for FAT12 and FAT16),
/// `FAT32` and `exFAT` are the ones without lasting file IDs.
#[cfg(any(windows, test))]
fn is_fat_family(file_system: &str) -> bool {
    let name = file_system.to_ascii_uppercase();
    name == "EXFAT" || name.starts_with("FAT")
}

/// What a file looks like, for a record that cannot go by the file's ID.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct Look {
    pub size: u64,
    /// The modification time in nanoseconds since 1970, when it can be
    /// read and written as such.
    pub modified: Option<i64>,
}

impl Look {
    fn of(meta: &fs::Metadata) -> Self {
        Self {
            size: meta.len(),
            modified: modified_nanos(meta),
        }
    }
}

fn modified_nanos(meta: &fs::Metadata) -> Option<i64> {
    let modified = meta.modified().ok()?;
    match modified.duration_since(SystemTime::UNIX_EPOCH) {
        Ok(after) => i64::try_from(after.as_nanos()).ok(),
        Err(before) => i64::try_from(before.duration().as_nanos())
            .ok()
            .map(|nanos| -nanos),
    }
}

/// Only a confirmed stable ID allows a replacement record without a look.
#[cfg(any(windows, test))]
fn replacement_look(
    renumbers: std::io::Result<bool>,
    metadata: impl FnOnce() -> std::io::Result<fs::Metadata>,
) -> std::io::Result<Option<Look>> {
    renumbers?
        .then(|| metadata().map(|meta| Look::of(&meta)))
        .transpose()
}

/// The identity of the file at `path`, and, on a volume that gives a renamed
/// file a new ID ([`ids_change_on_rename`]), also what the file looks like.
/// The file is opened once for both.
pub(crate) fn identity_and_look(path: &Path) -> Result<(FileIdentity, Option<Look>), String> {
    crate::ops::record(crate::ops::Op::Stat, path);
    #[cfg(windows)]
    {
        let file = open_for_identity(path)?;
        let identity = file_id_from_handle(&file)
            .ok_or_else(|| format!("Cannot establish file identity [{}]", path.display()))?;
        let look = replacement_look(query_renumbering(&file), || file.metadata()).map_err(|e| {
            format!(
                "Cannot establish replacement identity [{}]: {e}",
                path.display()
            )
        })?;
        Ok((identity, look))
    }
    #[cfg(not(windows))]
    {
        use std::os::unix::fs::MetadataExt;
        let meta = fs::symlink_metadata(path).map_err(|e| e.to_string())?;
        let identity = FileIdentity(meta.dev(), u128::from(meta.ino()));
        Ok((identity, pretended_ids_change().then(|| Look::of(&meta))))
    }
}

/// Whether a file of this length and this modification time is at `path`.
///
/// Two seconds either way count as the same time. FAT keeps times in steps
/// of two seconds, and a time read while a file was open can be finer than
/// the one the volume gives back later.
pub(crate) fn looks_like(path: &Path, size: u64, modified: i64) -> bool {
    const STEP_OF_A_FAT_TIME: u64 = 2_000_000_000;
    crate::ops::record(crate::ops::Op::Stat, path);
    fs::symlink_metadata(path).is_ok_and(|meta| {
        meta.is_file()
            && meta.len() == size
            && modified_nanos(&meta).is_some_and(|now| now.abs_diff(modified) <= STEP_OF_A_FAT_TIME)
    })
}

/// Whether the file at `path` is the one an ownership record names as
/// `recorded`.
///
/// A record written by 1.1.5 or earlier holds the identity as it was read
/// then: the 32-bit volume serial number and the 64-bit file index. The file
/// is read that way as well, so that what an interrupted transfer of such a
/// version left is still recognised after an upgrade.
pub fn is_recorded_file(path: &Path, recorded: &FileIdentity) -> bool {
    recorded_identity_matches(path, recorded).unwrap_or(false)
}

/// A failed lookup is not an unproven match. In particular a retry must
/// not acquire cleanup rights by name alone when the share is inaccessible.
pub(crate) fn recorded_identity_matches(
    path: &Path,
    recorded: &FileIdentity,
) -> Result<bool, String> {
    #[cfg(windows)]
    {
        crate::ops::record(crate::ops::Op::Stat, path);
        let file = open_for_identity(path)?;
        let current = query_handle_id(&file)
            .map_err(|error| format!("Query file ID [{}]: {error}", path.display()))?;
        Ok(current == *recorded || legacy_file_id_from_handle(&file) == Some(*recorded))
    }
    #[cfg(not(windows))]
    {
        file_identity(path).map(|current| current == *recorded)
    }
}

/// The identity of an open file as 1.1.5 and earlier recorded it.
#[cfg(windows)]
fn legacy_file_id_from_handle(file: &fs::File) -> Option<FileIdentity> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION,
    };

    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) };
    let index = ((info.nFileIndexHigh as u64) << 32) | (info.nFileIndexLow as u64);
    (ok != 0 && index != 0 && index != INVALID_LEGACY_FILE_ID_64)
        .then(|| FileIdentity(u64::from(info.dwVolumeSerialNumber), u128::from(index)))
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SourceVersion {
    pub is_symlink: bool,
    pub is_dir: bool,
    pub len: u64,
    // Signed nanoseconds also round-trip valid filesystem dates before 1970.
    pub modified: Option<i128>,
    #[cfg(windows)]
    pub creation_time: u64,
    #[cfg(windows)]
    pub last_write_time: u64,
    #[cfg(windows)]
    #[serde(default)]
    pub change_time: Option<i64>,
    #[cfg(windows)]
    pub file_id: Option<FileIdentity>,
    pub content_hash: Option<[u8; 32]>,
}

impl SourceVersion {
    /// For a file that was moved by renaming it. The rename is the whole
    /// move: no source is left to compare or to delete, so nothing is read
    /// from the disk for it. The value matches no existing file, and
    /// [`delete_verified_source`] refuses it.
    pub fn renamed() -> Self {
        Self {
            is_symlink: false,
            is_dir: false,
            len: 0,
            modified: None,
            #[cfg(windows)]
            creation_time: 0,
            #[cfg(windows)]
            last_write_time: 0,
            #[cfg(windows)]
            change_time: None,
            #[cfg(windows)]
            file_id: None,
            content_hash: None,
        }
    }
}

#[derive(Debug, Default, Clone)]
pub struct TreeCopyManifest {
    pub files: Vec<(PathBuf, SourceVersion)>,
    pub source_dirs: Vec<(PathBuf, SourceVersion)>,
}

/// The checksum of Checksum mode: BLAKE3. A verified copy is to be held up
/// by its drives and not by its processor, and on one core the hash is
/// slower than a fast drive reads (measured: 2.5 GiB/s, 4.8 with AVX-512), so
/// a large piece is hashed on several ([`HASH_WIDE_FROM`],
/// [`hash_threads`]). The hash is the same however many cores made it, and
/// independent of read boundaries, including short and resumed reads.
///
/// A hash is compared with another of the same algorithm: one made by the
/// same run, or a block's fingerprint in the record of a large file that is
/// continued (`resume`).
#[derive(Clone, Default)]
pub struct ContentHasher(blake3::Hasher);

/// From this size a piece is hashed on several cores. Below it the hand-over
/// costs more than it saves: measured with four cores, a piece of 16 KiB was
/// hashed a little slower that way, one of 64 KiB 1.6 times as fast, one of
/// 128 KiB 1.9 times and one of 1 MiB 3.2 times.
pub const HASH_WIDE_FROM: usize = 128 * 1024;

/// How many cores hash a large piece on a PC with `cores` of them: at most
/// four, which hash more than a drive reads, and one fewer than there are,
/// so that one is left to everything else. One means the piece is hashed
/// where it is.
pub fn hash_threads(cores: usize) -> usize {
    cores.saturating_sub(1).clamp(1, 4)
}

/// The cores that hash, started with the first large piece; `None` where
/// there are too few of them, or they could not be started.
fn hash_pool() -> Option<&'static rayon_core::ThreadPool> {
    static POOL: std::sync::OnceLock<Option<rayon_core::ThreadPool>> = std::sync::OnceLock::new();
    POOL.get_or_init(|| {
        let cores = std::thread::available_parallelism().map_or(1, std::num::NonZeroUsize::get);
        let threads = hash_threads(cores);
        if threads < 2 {
            return None;
        }
        rayon_core::ThreadPoolBuilder::new()
            .num_threads(threads)
            .thread_name(|index| format!("sumafile-hash-{index}"))
            .build()
            .ok()
    })
    .as_ref()
}

#[cfg(test)]
thread_local! {
    static WIDE_UPDATES: std::cell::Cell<u64> = const { std::cell::Cell::new(0) };
}

/// How many pieces this thread has handed to several cores.
#[cfg(test)]
fn wide_updates() -> u64 {
    WIDE_UPDATES.with(std::cell::Cell::get)
}

impl ContentHasher {
    pub fn new() -> Self {
        Self::default()
    }

    fn workers(bytes: &[u8]) -> Option<&'static rayon_core::ThreadPool> {
        if bytes.len() < HASH_WIDE_FROM {
            return None;
        }
        let pool = hash_pool()?;
        #[cfg(test)]
        WIDE_UPDATES.with(|count| count.set(count.get() + 1));
        Some(pool)
    }

    pub fn update(&mut self, bytes: &[u8]) {
        if let Some(pool) = Self::workers(bytes) {
            pool.install(|| {
                self.0.update_rayon(bytes);
            });
        } else {
            self.0.update(bytes);
        }
    }

    /// Hash an immutable piece while the caller performs I/O. Only hashing
    /// leaves this thread, so pause/cancel and I/O accounting stay with the
    /// task. The scope joins the hash before the buffer can be reused, even
    /// on an I/O error.
    pub fn update_while<T>(&mut self, bytes: &[u8], io: impl FnOnce() -> T) -> T {
        let Some(pool) = Self::workers(bytes) else {
            self.0.update(bytes);
            return io();
        };
        pool.in_place_scope(|scope| {
            scope.spawn(|_| {
                self.0.update_rayon(bytes);
            });
            io()
        })
    }

    /// A checkpoint may reuse the whole-stream state only at its exact end.
    pub fn snapshot_at(&self, end: u64) -> Option<Self> {
        (self.0.count() == end).then(|| self.clone())
    }

    pub fn finish(self) -> [u8; 32] {
        *self.0.finalize().as_bytes()
    }
}

#[cfg(windows)]
pub fn preallocate_file(file: &fs::File, size: u64) {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileAllocationInfo, SetFileInformationByHandle, FILE_ALLOCATION_INFO,
    };
    if size < 64 * 1024 || size > i64::MAX as u64 {
        return;
    }
    let info = FILE_ALLOCATION_INFO {
        AllocationSize: size as i64,
    };
    unsafe {
        // crash-point: the caller's, which knows the path
        let _ = SetFileInformationByHandle(
            file.as_raw_handle() as _,
            FileAllocationInfo,
            (&info as *const FILE_ALLOCATION_INFO).cast(),
            std::mem::size_of::<FILE_ALLOCATION_INFO>() as u32,
        );
    }
}

#[cfg(not(windows))]
pub fn preallocate_file(_file: &fs::File, _size: u64) {}

#[cfg(windows)]
pub fn file_id_from_handle(file: &fs::File) -> Option<FileIdentity> {
    query_handle_id(file).ok()
}

#[cfg(windows)]
pub(crate) fn query_handle_id(file: &fs::File) -> std::io::Result<FileIdentity> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileIdInfo, GetFileInformationByHandle, GetFileInformationByHandleEx,
        BY_HANDLE_FILE_INFORMATION, FILE_ID_INFO,
    };

    let mut extended: FILE_ID_INFO = unsafe { std::mem::zeroed() };
    let ok_ex = unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle() as _,
            FileIdInfo,
            (&mut extended as *mut FILE_ID_INFO).cast(),
            std::mem::size_of::<FILE_ID_INFO>() as u32,
        )
    };
    if ok_ex != 0 {
        let index = u128::from_le_bytes(extended.FileId.Identifier);
        if index != 0 {
            return Ok(FileIdentity(extended.VolumeSerialNumber, index));
        }
    }
    let extended_error = (ok_ex == 0).then(std::io::Error::last_os_error);

    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) };
    if ok != 0 {
        let index = ((info.nFileIndexHigh as u64) << 32) | (info.nFileIndexLow as u64);
        if index != 0 && index != INVALID_LEGACY_FILE_ID_64 {
            return Ok(FileIdentity(
                u64::from(info.dwVolumeSerialNumber),
                u128::from(index),
            ));
        }
    }
    let legacy_error = (ok == 0).then(std::io::Error::last_os_error);
    let explain = |error: Option<std::io::Error>| {
        error.map_or_else(|| "invalid file ID".to_string(), |error| error.to_string())
    };
    Err(std::io::Error::other(format!(
        "extended ID: {}, legacy ID: {}",
        explain(extended_error),
        explain(legacy_error)
    )))
}

/// Read size for verification passes: large enough to keep a network share or
/// cloud mount streaming, small enough to come from the shared buffer pool.
pub const VERIFY_CHUNK: usize = 1024 * 1024;

/// Before each piece a verification reads: waits while the task this thread
/// works for is paused, and answers [`CANCELLED_MESSAGE`] once it is
/// cancelled. A read back of a large file takes minutes on a hard disk or a
/// share, and Cancel would otherwise wait for its end.
///
/// [`CANCELLED_MESSAGE`]: crate::reliability::CANCELLED_MESSAGE
fn go_on_verifying() -> Result<(), String> {
    crate::task::pause_point();
    if crate::task::cancelled() {
        return Err(crate::reliability::CANCELLED_MESSAGE.to_string());
    }
    Ok(())
}

/// Hashes all of `file`, and stops with [`CANCELLED_MESSAGE`] when the task
/// is cancelled: for a copy that is not finished yet.
///
/// [`CANCELLED_MESSAGE`]: crate::reliability::CANCELLED_MESSAGE
pub fn hash_file_contents(file: &mut fs::File) -> Result<[u8; 32], String> {
    hash_file(file, true)
}

/// Hashes all of `file`, whether or not the task is cancelled: for the
/// checks that finish a move once its copy has its name. The move ends with
/// its source deleted or kept by those checks; a cancel there would leave
/// both files in place and the move reported nowhere.
pub fn hash_file_contents_to_the_end(file: &mut fs::File) -> Result<[u8; 32], String> {
    hash_file(file, false)
}

fn hash_file(file: &mut fs::File, cancellable: bool) -> Result<[u8; 32], String> {
    file.seek(SeekFrom::Start(0))
        .map_err(|e| format!("Failed to seek source file for hashing: {e}"))?;
    let mut buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);
    let mut hasher = ContentHasher::new();
    loop {
        // A paused task reads no further piece of a file it verifies, and a
        // cancelled one stops unless it finishes a move.
        if cancellable {
            go_on_verifying()?;
        } else {
            crate::task::pause_point();
        }
        let read = file
            .read(buffer.as_mut_slice())
            .map_err(|e| format!("Failed to read source file for hashing: {e}"))?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.finish())
}

#[cfg(any(test, feature = "test-support"))]
static READ_BACK: std::sync::Mutex<Vec<PathBuf>> = std::sync::Mutex::new(Vec::new());

/// The files [`hash_file_from_disk`] was asked for since the process
/// started, for a test to see that a copy was read back that way.
#[cfg(any(test, feature = "test-support"))]
pub fn read_back_log() -> Vec<PathBuf> {
    READ_BACK
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .clone()
}

/// How a file was read for [`hash_file_from_disk`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ReadBack {
    /// Past the Windows cache: the bytes the drive gave.
    FromDisk,
    /// Through the cache, which may answer from memory: no handle that
    /// bypasses it could be opened or read here.
    ThroughCache,
}

/// The hash of the file at `path` as its drive holds it.
///
/// Checksum mode reads a copy back to see that it arrived. A read through
/// the Windows cache is answered from the pages the copy itself left in
/// memory, whatever the drive took, so the file is read through a handle
/// that bypasses the cache. Where the volume takes no such handle (some
/// network and virtual drives, a drive with sectors larger than the buffer's
/// alignment), it is read through the cache and `ThroughCache` says so.
pub fn hash_file_from_disk(path: &Path) -> Result<([u8; 32], ReadBack), String> {
    #[cfg(any(test, feature = "test-support"))]
    READ_BACK
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .push(path.to_path_buf());
    if let Some(hash) = read_back::direct_hash(path)? {
        return Ok((hash, ReadBack::FromDisk));
    }
    crate::ops::record(crate::ops::Op::Open, path);
    let mut file =
        fs::File::open(path).map_err(|e| format!("Failed to open the file for hashing: {e}"))?;
    Ok((hash_file_contents(&mut file)?, ReadBack::ThroughCache))
}

/// What [`verify_blocks`] found.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BlocksRead {
    /// The end of the last block that holds what its fingerprint says, from
    /// the first block on that was looked at.
    pub good: u64,
    /// Whether the block after `good` holds other bytes, or is not all
    /// there. False when the blocks ended, or the next one has no
    /// fingerprint to be compared with.
    pub differs: bool,
    pub read_back: ReadBack,
}

/// Reads the blocks of a file that can be continued back from the drive,
/// from byte `from` on, and compares each with the fingerprint that was
/// taken of it when it was read from the source ([`crate::resume`]).
///
/// The file is read past the Windows cache where the drive gives such a
/// handle, as [`hash_file_from_disk`] reads it, and through the cache
/// otherwise. `from` is where a block begins; when it is not, the block it
/// lies in is read from its start.
pub fn verify_blocks(
    path: &Path,
    blocks: &[crate::resume::Block],
    from: u64,
) -> Result<BlocksRead, String> {
    let start = blocks
        .iter()
        .map(|block| block.end)
        .filter(|end| *end <= from)
        .max()
        .unwrap_or(0);
    let blocks: Vec<&crate::resume::Block> =
        blocks.iter().filter(|block| block.end > start).collect();
    if blocks.is_empty() {
        return Ok(BlocksRead {
            good: start,
            differs: false,
            read_back: ReadBack::FromDisk,
        });
    }
    if let Some(Ok(mut file)) = crate::direct_io::open_for_reading(path) {
        let sector = crate::direct_io::ALIGNMENT as u64;
        let aligned = start - start % sector;
        if file.seek_to(aligned).is_ok() {
            let mut buffer = crate::direct_io::AlignedBuffer::new(VERIFY_CHUNK);
            // After the file's last, partial sector the position is on no
            // sector boundary, and a further read is refused: the file has
            // ended there.
            let mut ended = false;
            let read = |into: &mut [u8]| {
                if ended {
                    return Ok(0);
                }
                crate::ops::record(crate::ops::Op::Read, path);
                let got = file.read(into)?;
                ended = got < into.len();
                Ok(got)
            };
            let skip = (start - aligned) as usize;
            match compare_blocks(read, buffer.as_mut_slice(), skip, start, &blocks) {
                Ok((good, differs)) => {
                    return Ok(BlocksRead {
                        good,
                        differs,
                        read_back: ReadBack::FromDisk,
                    })
                }
                Err(_) if crate::task::cancelled() => {
                    return Err(crate::reliability::CANCELLED_MESSAGE.to_string())
                }
                // Refused part-way or at once: the cached read decides.
                Err(_) => {}
            }
        }
    }
    crate::ops::record(crate::ops::Op::Open, path);
    let mut file = fs::File::open(path)
        .and_then(|mut file| file.seek(SeekFrom::Start(start)).map(|_| file))
        .map_err(|e| format!("Failed to open the file to verify it: {e}"))?;
    let mut buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);
    let read = |into: &mut [u8]| {
        crate::ops::record(crate::ops::Op::Read, path);
        file.read(into)
    };
    let (good, differs) =
        compare_blocks(read, buffer.as_mut_slice(), 0, start, &blocks).map_err(|e| {
            if crate::task::cancelled() {
                crate::reliability::CANCELLED_MESSAGE.to_string()
            } else {
                format!("Failed to read the file to verify it: {e}")
            }
        })?;
    Ok(BlocksRead {
        good,
        differs,
        read_back: ReadBack::ThroughCache,
    })
}

/// Reads on from `start` (after dropping `skip` bytes that lie before it)
/// and compares block after block with its fingerprint. Answers the end of
/// the last block that matched, and whether the one after it differs. Ends
/// with an error when the task is cancelled; the caller tells that error by
/// [`crate::task::cancelled`].
fn compare_blocks(
    mut read: impl FnMut(&mut [u8]) -> std::io::Result<usize>,
    buffer: &mut [u8],
    mut skip: usize,
    start: u64,
    blocks: &[&crate::resume::Block],
) -> std::io::Result<(u64, bool)> {
    let (mut good, mut position) = (start, start);
    let mut hasher = ContentHasher::new();
    let mut next = 0;
    while next < blocks.len() {
        if blocks[next].hash.is_none() {
            return Ok((good, false));
        }
        // A paused task reads no further piece of a file it verifies, and a
        // cancelled one stops.
        go_on_verifying().map_err(std::io::Error::other)?;
        let got = read(buffer)?;
        if got == 0 {
            // The file ends before the block does: its bytes are not there.
            return Ok((good, true));
        }
        let dropped = skip.min(got);
        skip -= dropped;
        let mut bytes = &buffer[dropped..got];
        while !bytes.is_empty() && next < blocks.len() {
            let Some(fingerprint) = blocks[next].hash else {
                return Ok((good, false));
            };
            let left = blocks[next].end.saturating_sub(position);
            let take = usize::try_from(left).unwrap_or(usize::MAX).min(bytes.len());
            hasher.update(&bytes[..take]);
            position += take as u64;
            bytes = &bytes[take..];
            if position >= blocks[next].end {
                if std::mem::take(&mut hasher).finish() != fingerprint {
                    return Ok((good, true));
                }
                good = position;
                next += 1;
            }
        }
    }
    Ok((good, false))
}

fn modified_timestamp(meta: &fs::Metadata) -> Option<i128> {
    meta.modified()
        .ok()
        .map(|time| match time.duration_since(SystemTime::UNIX_EPOCH) {
            Ok(duration) => duration.as_nanos() as i128,
            Err(error) => -(error.duration().as_nanos() as i128),
        })
}

/// `FILE_ATTRIBUTE_OFFLINE` and `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`: a file
/// whose data is brought in as it is read. `FILE_ATTRIBUTE_RECALL_ON_OPEN` is
/// left out on purpose: it shares its bit with `FILE_ATTRIBUTE_EA`, which a
/// file with extended attributes reports.
const BROUGHT_IN_ON_READ: u32 = 0x0000_1000 | 0x0040_0000;

/// Whether a file with these attributes is guarded by its change time while
/// it is moved: not one whose data is brought in as it is read (an offline
/// file, an online-only file in a cloud folder), as bringing it in changes
/// its state and its change time while its bytes and last-write time stay.
pub fn change_time_guards_reads(attributes: u32) -> bool {
    attributes & BROUGHT_IN_ON_READ == 0
}

/// The change time of the source open as `file`, with `attributes`, when it
/// is to guard the move (`change_time_guards_reads`).
#[cfg(windows)]
pub fn guarding_change_time(file: &fs::File, attributes: u32) -> Option<i64> {
    change_time_guards_reads(attributes)
        .then(|| file_change_time(file))
        .flatten()
}

/// A provider's change timestamp also detects in-place edits that restore the last-write time.
#[cfg(windows)]
pub fn file_change_time(file: &fs::File) -> Option<i64> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileBasicInfo, GetFileInformationByHandleEx, FILE_BASIC_INFO,
    };
    let mut info = FILE_BASIC_INFO::default();
    let ok = unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle().cast(),
            FileBasicInfo,
            std::ptr::from_mut(&mut info).cast(),
            std::mem::size_of_val(&info) as u32,
        )
    };
    (ok != 0 && info.ChangeTime != 0).then_some(info.ChangeTime)
}

pub fn capture_source_version_from_open_file(
    // Only Windows reads the file identity from the handle.
    #[cfg_attr(not(windows), allow(unused_variables))] file: &fs::File,
    meta: &fs::Metadata,
    content_hash: Option<[u8; 32]>,
) -> SourceVersion {
    #[cfg(windows)]
    use std::os::windows::fs::MetadataExt;

    SourceVersion {
        is_symlink: meta.file_type().is_symlink(),
        is_dir: meta.is_dir(),
        len: meta.len(),
        modified: modified_timestamp(meta),
        #[cfg(windows)]
        creation_time: meta.creation_time(),
        #[cfg(windows)]
        last_write_time: meta.last_write_time(),
        #[cfg(windows)]
        change_time: file_change_time(file),
        #[cfg(windows)]
        file_id: file_id_from_handle(file),
        content_hash,
    }
}

/// The version of a source that is copied, not moved: its size and times, but
/// not its file ID, which only the deletion of a moved source compares.
pub fn source_version_from_metadata(
    meta: &fs::Metadata,
    content_hash: Option<[u8; 32]>,
) -> SourceVersion {
    #[cfg(windows)]
    use std::os::windows::fs::MetadataExt;

    SourceVersion {
        is_symlink: meta.file_type().is_symlink(),
        is_dir: meta.is_dir(),
        len: meta.len(),
        modified: modified_timestamp(meta),
        #[cfg(windows)]
        creation_time: meta.creation_time(),
        #[cfg(windows)]
        last_write_time: meta.last_write_time(),
        #[cfg(windows)]
        change_time: None,
        #[cfg(windows)]
        file_id: None,
        content_hash,
    }
}

pub fn capture_source_version_for_path(path: &Path) -> Result<SourceVersion, String> {
    crate::ops::record(crate::ops::Op::Stat, path);
    let meta = fs::symlink_metadata(path)
        .map_err(|e| format!("Failed to stat source [{}]: {e}", path.display()))?;
    #[cfg(windows)]
    use std::os::windows::fs::MetadataExt;

    if meta.file_type().is_symlink() || meta.is_dir() {
        return Ok(SourceVersion {
            is_symlink: meta.file_type().is_symlink(),
            is_dir: meta.is_dir(),
            len: meta.len(),
            modified: modified_timestamp(&meta),
            #[cfg(windows)]
            creation_time: meta.creation_time(),
            #[cfg(windows)]
            last_write_time: meta.last_write_time(),
            #[cfg(windows)]
            change_time: None,
            #[cfg(windows)]
            file_id: open_source_handle(path, false, meta.file_type().is_symlink())
                .ok()
                .and_then(|file| file_id_from_handle(&file)),
            content_hash: None,
        });
    }

    let file = open_source_for_verification(path)?;
    crate::ops::record(crate::ops::Op::Query, path);
    let file_meta = file
        .metadata()
        .map_err(|e| format!("Failed to stat opened source [{}]: {e}", path.display()))?;
    crate::ops::record(crate::ops::Op::Query, path);
    Ok(capture_source_version_from_open_file(
        &file, &file_meta, None,
    ))
}

/// Like `capture_source_version_for_path`, with a hash of a regular file's
/// content so a later verification can detect same-size, same-time rewrites.
#[allow(dead_code)]
pub fn capture_source_version_for_path_hashed(path: &Path) -> Result<SourceVersion, String> {
    let mut version = capture_source_version_for_path(path)?;
    if !version.is_symlink && !version.is_dir {
        let mut file = fs::File::open(path)
            .map_err(|e| format!("Failed to open source [{}]: {e}", path.display()))?;
        version.content_hash = Some(hash_file_contents(&mut file)?);
    }
    Ok(version)
}

/// A sibling name that does not exist yet, for swapping a destination aside.
pub fn unique_backup_path(final_path: &Path) -> Result<PathBuf, String> {
    let parent = final_path
        .parent()
        .ok_or_else(|| "Cannot get destination directory".to_string())?;
    let file_name = final_path
        .file_name()
        .ok_or_else(|| "Cannot get destination file name".to_string())?
        .to_string_lossy();
    let process_id = std::process::id();
    for index in 0..10_000u32 {
        let candidate = parent.join(fitted_name(
            ".",
            &file_name,
            &format!(".{process_id}.{index}.sumafile-replace-backup"),
            0,
        ));
        if !path_exists_no_follow(&candidate) {
            return Ok(candidate);
        }
    }
    Err(format!(
        "Could not choose replacement backup path for {}",
        final_path.to_string_lossy()
    ))
}

fn metadata_matches_source_version(meta: &fs::Metadata, expected: &SourceVersion) -> bool {
    #[cfg(windows)]
    use std::os::windows::fs::MetadataExt;

    if meta.file_type().is_symlink() != expected.is_symlink || meta.is_dir() != expected.is_dir {
        return false;
    }
    if !expected.is_symlink && !expected.is_dir && meta.len() != expected.len {
        return false;
    }
    if !expected.is_dir && modified_timestamp(meta) != expected.modified {
        return false;
    }
    #[cfg(windows)]
    {
        if meta.creation_time() != expected.creation_time
            || (!expected.is_dir && meta.last_write_time() != expected.last_write_time)
        {
            return false;
        }
    }
    true
}

pub fn verify_source_unchanged(path: &Path, expected: &SourceVersion) -> Result<(), String> {
    crate::ops::record(crate::ops::Op::Stat, path);
    let lstat = fs::symlink_metadata(path)
        .map_err(|e| format!("Failed to stat source [{}]: {e}", path.display()))?;
    if !metadata_matches_source_version(&lstat, expected) {
        return Err(format!(
            "Source changed before move completion and was retained: {}",
            path.display()
        ));
    }
    #[cfg(not(windows))]
    if expected.is_symlink || expected.is_dir {
        return Ok(());
    }

    #[cfg(windows)]
    let mut file = open_source_handle(path, false, expected.is_symlink)?;
    #[cfg(not(windows))]
    let mut file = open_source_for_verification(path)?;
    crate::ops::record(crate::ops::Op::Query, path);
    let file_meta = file
        .metadata()
        .map_err(|e| format!("Failed to stat source handle [{}]: {e}", path.display()))?;
    if !metadata_matches_source_version(&file_meta, expected) {
        return Err(format!(
            "Source changed before move completion and was retained: {}",
            path.display()
        ));
    }
    #[cfg(windows)]
    {
        crate::ops::record(crate::ops::Op::Query, path);
        if expected.file_id.is_none()
            || expected.file_id != file_id_from_handle(&file)
            || expected
                .change_time
                .is_some_and(|stamp| Some(stamp) != file_change_time(&file))
        {
            return Err(format!(
                "Source identity changed before move completion and was retained: {}",
                path.display()
            ));
        }
    }
    if let Some(expected_hash) = expected.content_hash {
        let actual_hash = hash_file_contents_to_the_end(&mut file)?;
        if actual_hash != expected_hash {
            return Err(format!(
                "Source content changed before move completion and was retained: {}",
                path.display()
            ));
        }
    }
    Ok(())
}

/// The source opened for its version to be checked (and, with `deleting`,
/// for it to be deleted). A link (`link`) is opened with attributes access
/// only: its version is its times and its file ID, and a link whose ACL
/// denies listing (Windows' compatibility junctions) refuses a request to read
/// its data.
#[cfg(windows)]
fn open_source_handle(path: &Path, deleting: bool, link: bool) -> Result<fs::File, String> {
    use std::os::windows::fs::OpenOptionsExt;
    crate::ops::record(crate::ops::Op::Open, path);
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
        FILE_SHARE_READ,
    };
    const GENERIC_READ: u32 = 0x8000_0000;
    const DELETE_ACCESS: u32 = 0x0001_0000;
    const FILE_WRITE_ATTRIBUTES_ACCESS: u32 = 0x100;
    const FILE_READ_ATTRIBUTES_ACCESS: u32 = 0x80;
    fs::OpenOptions::new()
        .access_mode(
            (if link {
                FILE_READ_ATTRIBUTES_ACCESS
            } else {
                GENERIC_READ
            }) | if deleting {
                DELETE_ACCESS | FILE_WRITE_ATTRIBUTES_ACCESS
            } else {
                0
            },
        )
        .share_mode(FILE_SHARE_READ | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| {
            format!(
                "Failed to lock source for verification [{}]: {e}",
                path.display()
            )
        })
}

#[cfg(windows)]
fn open_source_for_verification(path: &Path) -> Result<fs::File, String> {
    open_source_handle(path, false, false)
}

/// Identity only: attribute access with full sharing, so the check succeeds while
/// this process (the lease still holds the handle it created the staging file
/// with) or anyone else has the object open for writing. `open_source_handle`
/// deliberately refuses writers; used here it reported every live owned staging
/// file as "identity changed".
#[cfg(windows)]
fn open_for_identity(path: &Path) -> Result<fs::File, String> {
    open_identity_handle(path)
        .map_err(|e| format!("Failed to open [{}] for identity: {e}", path.display()))
}

#[cfg(windows)]
fn open_identity_handle(path: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
        FILE_SHARE_READ, FILE_SHARE_WRITE,
    };
    const FILE_READ_ATTRIBUTES_ACCESS: u32 = 0x80;
    fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES_ACCESS)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
}

#[cfg(not(windows))]
fn open_source_for_verification(path: &Path) -> Result<fs::File, String> {
    crate::ops::record(crate::ops::Op::Open, path);
    fs::File::open(path).map_err(|e| format!("Failed to open source [{}]: {e}", path.display()))
}

#[cfg(windows)]
pub(crate) fn delete_open_source(file: &fs::File, path: &Path) -> Result<(), String> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileBasicInfo, FileDispositionInfo, FileDispositionInfoEx, GetFileInformationByHandleEx,
        SetFileInformationByHandle, FILE_ATTRIBUTE_NORMAL, FILE_ATTRIBUTE_READONLY,
        FILE_BASIC_INFO, FILE_DISPOSITION_FLAG_DELETE,
        FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE, FILE_DISPOSITION_INFO,
        FILE_DISPOSITION_INFO_EX,
    };
    let handle = file.as_raw_handle() as _;
    let info = FILE_DISPOSITION_INFO_EX {
        Flags: FILE_DISPOSITION_FLAG_DELETE | FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
    };
    // Delete the verified object, never whichever object now occupies `path`.
    if unsafe {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        SetFileInformationByHandle(
            handle,
            FileDispositionInfoEx,
            (&info as *const FILE_DISPOSITION_INFO_EX).cast(),
            std::mem::size_of_val(&info) as u32,
        )
    } != 0
    {
        return Ok(());
    }
    let extended_error = std::io::Error::last_os_error();
    if !matches!(extended_error.raw_os_error(), Some(1 | 50 | 87)) {
        return Err(format!(
            "Failed to delete verified source [{}]: {extended_error}",
            path.display()
        ));
    }
    // Older filesystems/SMB servers need the original disposition class.
    // Read-only changes also use this same handle and are restored on failure.
    let mut original: FILE_BASIC_INFO = unsafe { std::mem::zeroed() };
    let got_basic = unsafe {
        GetFileInformationByHandleEx(
            handle,
            FileBasicInfo,
            (&mut original as *mut FILE_BASIC_INFO).cast(),
            std::mem::size_of_val(&original) as u32,
        )
    } != 0;
    let readonly = got_basic && original.FileAttributes & FILE_ATTRIBUTE_READONLY != 0;
    if readonly {
        let mut writable = original;
        writable.FileAttributes &= !FILE_ATTRIBUTE_READONLY;
        if writable.FileAttributes == 0 {
            writable.FileAttributes = FILE_ATTRIBUTE_NORMAL;
        }
        if unsafe {
            crate::ops::crash_point(crate::ops::Op::Set, path);
            SetFileInformationByHandle(
                handle,
                FileBasicInfo,
                (&writable as *const FILE_BASIC_INFO).cast(),
                std::mem::size_of_val(&writable) as u32,
            )
        } == 0
        {
            return Err(format!(
                "Failed to clear verified source read-only attribute [{}]: {}",
                path.display(),
                std::io::Error::last_os_error()
            ));
        }
    }
    let info = FILE_DISPOSITION_INFO { DeleteFile: true };
    if unsafe {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        SetFileInformationByHandle(
            handle,
            FileDispositionInfo,
            (&info as *const FILE_DISPOSITION_INFO).cast(),
            std::mem::size_of_val(&info) as u32,
        )
    } != 0
    {
        return Ok(());
    }
    let error = std::io::Error::last_os_error();
    if readonly {
        unsafe {
            crate::ops::crash_point(crate::ops::Op::Set, path);
            SetFileInformationByHandle(
                handle,
                FileBasicInfo,
                (&original as *const FILE_BASIC_INFO).cast(),
                std::mem::size_of_val(&original) as u32,
            );
        }
    }
    Err(format!(
        "Failed to delete verified source [{}]: {error}",
        path.display()
    ))
}

pub fn delete_verified_source(path: &Path, expected: &SourceVersion) -> Result<(), String> {
    delete_source_after(path, expected, |_| Ok(None))
}

fn delete_source_after(
    path: &Path,
    expected: &SourceVersion,
    verify: impl FnOnce(&fs::File) -> Result<Option<fs::File>, String>,
) -> Result<(), String> {
    crate::ops::record(crate::ops::Op::Stat, path);
    let lstat = fs::symlink_metadata(path)
        .map_err(|e| format!("Failed to stat source [{}]: {e}", path.display()))?;
    if !metadata_matches_source_version(&lstat, expected) {
        return Err(format!(
            "Source changed before move completion and was retained: {}",
            path.display()
        ));
    }

    #[cfg(not(windows))]
    if expected.is_symlink {
        if lstat.is_dir() {
            crate::ops::crash_point(crate::ops::Op::Delete, path);
            return fs::remove_dir(path)
                .map_err(|e| format!("Failed to delete source symlink [{}]: {e}", path.display()));
        }
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        return fs::remove_file(path)
            .map_err(|e| format!("Failed to delete source symlink [{}]: {e}", path.display()));
    }

    #[cfg(not(windows))]
    if expected.is_dir {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        return fs::remove_dir(path).map_err(|e| {
            format!(
                "Source directory retained because new or uncopied items remain in {}: {e}",
                path.display()
            )
        });
    }

    #[cfg(windows)]
    let mut file = open_source_handle(path, true, expected.is_symlink)?;
    #[cfg(not(windows))]
    let mut file = open_source_for_verification(path)?;
    crate::ops::record(crate::ops::Op::Query, path);
    let file_meta = file
        .metadata()
        .map_err(|e| format!("Failed to stat source handle [{}]: {e}", path.display()))?;
    if !metadata_matches_source_version(&file_meta, expected) {
        return Err(format!(
            "Source changed before move completion and was retained: {}",
            path.display()
        ));
    }
    #[cfg(windows)]
    {
        crate::ops::record(crate::ops::Op::Query, path);
        if expected.file_id.is_none()
            || expected.file_id != file_id_from_handle(&file)
            || expected
                .change_time
                .is_some_and(|stamp| Some(stamp) != file_change_time(&file))
        {
            return Err(format!(
                "Source identity changed before move completion and was retained: {}",
                path.display()
            ));
        }
    }
    if let Some(expected_hash) = expected.content_hash {
        let actual_hash = hash_file_contents_to_the_end(&mut file)?;
        if actual_hash != expected_hash {
            return Err(format!(
                "Source content changed before move completion and was retained: {}",
                path.display()
            ));
        }
    }

    crate::ops::record(crate::ops::Op::Delete, path);
    let _destination = verify(&file)?;
    #[cfg(windows)]
    {
        delete_open_source(&file, path)
    }
    #[cfg(not(windows))]
    {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        fs::remove_file(path)
            .map_err(|e| format!("Failed to delete source [{}]: {e}", path.display()))
    }
}

/// `failed_sources` are files or directories reported as failed for this
/// operation; a source directory that stays because one of them lives in it is
/// not a second error.
pub fn delete_verified_source_tree(
    root: &Path,
    manifest: &TreeCopyManifest,
    failed_sources: &[PathBuf],
) -> Result<(), String> {
    delete_verified_source_tree_recording(root, manifest, failed_sources, |_| {})
}

pub fn delete_verified_source_tree_recording(
    root: &Path,
    manifest: &TreeCopyManifest,
    failed_sources: &[PathBuf],
    removed: impl FnMut(&Path),
) -> Result<(), String> {
    delete_verified_tree_with_destination(root, manifest, failed_sources, |_, _| Ok(None), removed)
}

pub fn delete_verified_tree_with_destination(
    root: &Path,
    manifest: &TreeCopyManifest,
    failed_sources: &[PathBuf],
    verify_dir: impl Fn(&Path, &fs::File) -> Result<Option<fs::File>, String>,
    mut removed: impl FnMut(&Path),
) -> Result<(), String> {
    let mut errors = Vec::new();
    for (file_path, expected) in &manifest.files {
        if let Err(err) = delete_verified_source(file_path, expected) {
            errors.push(err);
        }
    }

    if !manifest.source_dirs.iter().any(|(path, _)| path == root) {
        return Err(
            "Move completion manifest is missing the source root; directory retained".into(),
        );
    }
    let explained_dirs = ancestors_within(root, failed_sources);
    for (dir_path, version) in manifest.source_dirs.iter().rev() {
        if let Err(error) =
            delete_source_after(dir_path, version, |source| verify_dir(dir_path, source))
        {
            if explained_dirs.contains(dir_path.as_path()) {
                continue;
            }
            errors.push(format!(
                "Source directory retained [{}]: {error}",
                dir_path.display()
            ));
        } else {
            removed(dir_path);
        }
    }

    if errors.is_empty() {
        Ok(())
    } else {
        Err(errors.join("; "))
    }
}

/// Every path in `paths` that lies in `root`, and each directory between it
/// and `root`, `root` included: the directories that cannot be empty while
/// those paths stay behind.
///
/// Looked up once per source directory, this replaces a scan of all of
/// `paths` for each directory. A move that leaves most of a large tree
/// behind (every file skipped, or every file a conflict) otherwise spends
/// minutes on comparisons after its last file: directories times files.
fn ancestors_within<'a>(root: &Path, paths: &'a [PathBuf]) -> std::collections::HashSet<&'a Path> {
    let mut ancestors = std::collections::HashSet::new();
    for path in paths {
        if !path.starts_with(root) {
            continue;
        }
        let mut current = Some(path.as_path());
        while let Some(ancestor) = current {
            // Stop at the first one already recorded: everything above it is too.
            if !ancestors.insert(ancestor) || ancestor == root {
                break;
            }
            current = ancestor.parent();
        }
    }
    ancestors
}

pub fn conflict_for_existing_destination(path: &Path) -> String {
    format!(
        "CONFLICT: destination already exists: {}",
        path.to_string_lossy()
    )
}

#[cfg(windows)]
#[allow(clippy::permissions_set_readonly_false)]
fn clear_readonly_for_delete(path: &Path) {
    fn clear_one(target: &Path) {
        let Ok(meta) = fs::symlink_metadata(target) else {
            return;
        };
        if meta.file_type().is_symlink() {
            return;
        }
        let mut perms = meta.permissions();
        if perms.readonly() {
            perms.set_readonly(false);
            crate::ops::crash_point(crate::ops::Op::Set, target);
            let _ = fs::set_permissions(target, perms);
        }
    }

    let Ok(meta) = fs::symlink_metadata(path) else {
        return;
    };
    if meta.is_dir() && !meta.file_type().is_symlink() {
        if let Ok(entries) = fs::read_dir(path) {
            for entry in entries.flatten() {
                let child = entry.path();
                if fs::symlink_metadata(&child)
                    .is_ok_and(|m| m.is_dir() && !m.file_type().is_symlink())
                {
                    clear_readonly_for_delete(&child);
                } else {
                    clear_one(&child);
                }
            }
        }
    }
    clear_one(path);
}

#[cfg(not(windows))]
fn clear_readonly_for_delete(_path: &Path) {}

/// Whether a link is a folder's (a junction, a folder symbolic link), by the
/// link's own type: on Windows `is_dir` is false for every link, and a folder
/// link is removed with `remove_dir`, never `remove_file`. A POSIX link is
/// removed as a file whatever it points to.
fn link_is_a_folders(file_type: &fs::FileType) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileTypeExt;
        // crash-point: asks what kind of link this is; changes nothing.
        file_type.is_symlink_dir()
    }
    #[cfg(not(windows))]
    {
        let _ = file_type;
        false
    }
}

pub fn remove_path(path: &Path, label: &str) -> Result<(), String> {
    #[cfg(any(test, feature = "test-support"))]
    if in_use::is(path) {
        return Err(format!(
            "Failed to delete {label}: the file is in use by another program"
        ));
    }
    crate::ops::record(crate::ops::Op::Stat, path);
    let meta =
        fs::symlink_metadata(path).map_err(|error| format!("Failed to stat {label}: {error}"))?;
    crate::ops::record(crate::ops::Op::Delete, path);
    crate::ops::crash_point(crate::ops::Op::Delete, path);
    if meta.file_type().is_symlink() {
        if link_is_a_folders(&meta.file_type()) {
            fs::remove_dir(path)
                .map_err(|error| format!("Failed to delete {label} symlink: {error}"))
        } else {
            crate::ops::crash_point(crate::ops::Op::Delete, path);
            fs::remove_file(path)
                .map_err(|error| format!("Failed to delete {label} symlink: {error}"))
        }
    } else if meta.is_dir() {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        match fs::remove_dir_all(path) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
                clear_readonly_for_delete(path);
                crate::ops::crash_point(crate::ops::Op::Delete, path);
                fs::remove_dir_all(path)
                    .map_err(|retry| format!("Failed to delete {label} directory: {retry}"))
            }
            Err(error) => Err(format!("Failed to delete {label} directory: {error}")),
        }
    } else {
        crate::ops::crash_point(crate::ops::Op::Delete, path);
        match fs::remove_file(path) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
                clear_readonly_for_delete(path);
                crate::ops::crash_point(crate::ops::Op::Delete, path);
                fs::remove_file(path)
                    .map_err(|retry| format!("Failed to delete {label} file: {retry}"))
            }
            Err(error) => Err(format!("Failed to delete {label} file: {error}")),
        }
    }
}

/// Whether `path` carries the Hidden attribute, which a partial file has
/// until its last byte is written. Always false where there is none.
#[cfg(windows)]
pub fn is_hidden(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    crate::ops::record(crate::ops::Op::Stat, path);
    const FILE_ATTRIBUTE_HIDDEN: u32 = 0x2;
    fs::symlink_metadata(path).is_ok_and(|meta| meta.file_attributes() & FILE_ATTRIBUTE_HIDDEN != 0)
}

#[cfg(not(windows))]
pub fn is_hidden(_path: &Path) -> bool {
    false
}

/// Clears the Hidden attribute of an open file, which a partial file carries
/// until its last byte is written; its other attributes and its times stay.
/// A file that is not hidden is left alone. Elsewhere than on Windows there
/// is no such attribute.
#[cfg(windows)]
pub fn clear_hidden(file: &fs::File) -> std::io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FileBasicInfo, GetFileInformationByHandleEx, SetFileInformationByHandle,
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NORMAL, FILE_BASIC_INFO,
    };
    let handle = file.as_raw_handle() as _;
    let mut info: FILE_BASIC_INFO = unsafe { std::mem::zeroed() };
    let size = std::mem::size_of::<FILE_BASIC_INFO>() as u32;
    if unsafe {
        GetFileInformationByHandleEx(
            handle,
            FileBasicInfo,
            (&mut info as *mut FILE_BASIC_INFO).cast(),
            size,
        )
    } == 0
    {
        return Err(std::io::Error::last_os_error());
    }
    if info.FileAttributes & FILE_ATTRIBUTE_HIDDEN == 0 {
        return Ok(());
    }
    // The attributes the set may name (FILE_ATTRIBUTE_VALID_SET_FLAGS); zero
    // times leave the times as they are.
    let attributes = info.FileAttributes & 0x31a7 & !FILE_ATTRIBUTE_HIDDEN & !FILE_ATTRIBUTE_NORMAL;
    let cleared = FILE_BASIC_INFO {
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
    if unsafe {
        // crash-point: the caller's, which knows the path
        SetFileInformationByHandle(
            handle,
            FileBasicInfo,
            (&cleared as *const FILE_BASIC_INFO).cast(),
            size,
        )
    } == 0
    {
        return Err(std::io::Error::last_os_error());
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn clear_hidden(_file: &fs::File) -> std::io::Result<()> {
    Ok(())
}

/// Whether `path` is a folder itself, not a link to one.
pub fn is_real_directory(path: &Path) -> bool {
    crate::ops::record(crate::ops::Op::Stat, path);
    fs::symlink_metadata(path).is_ok_and(|meta| meta.is_dir() && !meta.file_type().is_symlink())
}

/// Removes a file or a link, never a folder. Recovery and the clean-up after a
/// Replace deal in single files: a folder under one of their names is not
/// theirs, and removing it would take everything in it along.
pub fn remove_file_or_link(path: &Path, label: &str) -> Result<(), String> {
    if is_real_directory(path) {
        return Err(format!(
            "{label} [{}] is a folder; it was not removed",
            path.display()
        ));
    }
    remove_path(path, label)
}

/// Opens `path` with `options`, which ask for write access, for a moved file
/// that still owes its destination a flush or, on a retry, its streams.
/// Windows lets nobody open a read-only file to write. A refused open of a
/// regular file that is read-only has the attribute taken off, the open is
/// made again, and the attribute is put back at once through the new handle,
/// which keeps its write access and can still flush the file.
pub fn open_past_read_only(path: &Path, options: &fs::OpenOptions) -> std::io::Result<fs::File> {
    open_past_read_only_with(path, || {
        #[cfg(any(test, feature = "test-support"))]
        if read_only_rule::refuses(path) {
            return Err(std::io::ErrorKind::PermissionDenied.into());
        }
        options.open(path)
    })
}

fn open_past_read_only_with(
    path: &Path,
    mut open: impl FnMut() -> std::io::Result<fs::File>,
) -> std::io::Result<fs::File> {
    let refused = match open() {
        Ok(file) => return Ok(file),
        Err(error) => error,
    };
    if refused.kind() != std::io::ErrorKind::PermissionDenied {
        return Err(refused);
    }
    let read_only = match fs::symlink_metadata(path) {
        Ok(meta) if meta.is_file() && meta.permissions().readonly() => meta.permissions(),
        _ => return Err(refused),
    };
    crate::ops::record(crate::ops::Op::Set, path);
    crate::ops::crash_point(crate::ops::Op::Set, path);
    if fs::set_permissions(path, writable(&read_only)).is_err() {
        return Err(refused);
    }
    let opened = open();
    crate::ops::record(crate::ops::Op::Set, path);
    crate::ops::crash_point(crate::ops::Op::Set, path);
    let put_back = match &opened {
        Ok(file) => file
            .set_permissions(read_only.clone())
            .or_else(|_| fs::set_permissions(path, read_only)),
        Err(_) => fs::set_permissions(path, read_only),
    };
    if let Err(error) = put_back {
        log::warn!(
            "A moved file was left without its read-only attribute [{}]: {error}",
            path.display()
        );
    }
    opened
}

/// Runs `write`, which writes to the file open as `file` at `path` by its
/// path (its named streams, which Windows refuses on a read-only file). A
/// read-only file has its attribute off only while `write` runs; it is put
/// back through `file`.
///
/// The attribute is taken off by path, as [`open_past_read_only`] does.
/// Through a handle, Windows reads attributes of 0 as "leave them as they
/// are", so a file whose only attribute is read-only would keep it.
pub fn with_read_only_lifted<T>(file: &fs::File, path: &Path, write: impl FnOnce() -> T) -> T {
    let read_only = match file.metadata() {
        Ok(meta) if meta.permissions().readonly() => meta.permissions(),
        _ => return write(),
    };
    crate::ops::record(crate::ops::Op::Set, path);
    crate::ops::crash_point(crate::ops::Op::Set, path);
    let lifted = fs::set_permissions(path, writable(&read_only))
        .or_else(|_| file.set_permissions(writable(&read_only)));
    if let Err(error) = lifted {
        log::debug!(
            "The read-only attribute of [{}] could not be taken off: {error}",
            path.display()
        );
        return write();
    }
    let answer = write();
    crate::ops::record(crate::ops::Op::Set, path);
    crate::ops::crash_point(crate::ops::Op::Set, path);
    if let Err(error) = file.set_permissions(read_only) {
        log::warn!(
            "A moved file was left without its read-only attribute [{}]: {error}",
            path.display()
        );
    }
    answer
}

/// `read_only` without the attribute: the owner may write.
fn writable(read_only: &fs::Permissions) -> fs::Permissions {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::Permissions::from_mode(read_only.mode() | 0o200)
    }
    #[cfg(not(unix))]
    {
        let mut writable = read_only.clone();
        #[allow(clippy::permissions_set_readonly_false)]
        writable.set_readonly(false);
        writable
    }
}

/// The rule Windows keeps and a test run as root on Linux does not: a
/// read-only file is opened to write by nobody. Under the folders given, a
/// write open through [`open_past_read_only`] is refused as Windows refuses it,
/// so a Linux run takes the helper's lift, reopen and put-back. A write open
/// that does not go through the helper is not refused here: only a Windows run
/// shows such an open failing on a read-only file.
#[cfg(any(test, feature = "test-support"))]
pub mod read_only_rule {
    use std::fs;
    use std::path::{Path, PathBuf};
    use std::sync::{Mutex, PoisonError};

    static UNDER: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    /// From now on, a read-only file under `root` cannot be opened to write.
    pub fn applies_under(root: &Path) {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .push(root.to_path_buf());
    }

    pub fn lifted(root: &Path) {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .retain(|under| under != root);
    }

    pub(super) fn refuses(path: &Path) -> bool {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .iter()
            .any(|root| path.starts_with(root))
            && fs::symlink_metadata(path)
                .is_ok_and(|meta| meta.is_file() && meta.permissions().readonly())
    }
}

/// For the tests of what a delete that is refused leaves behind: files that
/// another program has open, which no test can have on every system.
#[cfg(any(test, feature = "test-support"))]
pub mod in_use {
    use std::path::{Path, PathBuf};
    use std::sync::{Mutex, PoisonError};

    static UNDER: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    /// Nothing under `root` can be deleted until [`release`].
    pub fn hold(root: &Path) {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .push(root.to_path_buf());
    }

    pub fn release(root: &Path) {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .retain(|held| held != root);
    }

    pub(super) fn is(path: &Path) -> bool {
        UNDER
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .iter()
            .any(|root| path.starts_with(root))
    }
}

/// Workers must already be joined. Windows directory watchers can briefly keep
/// deletion pending; finish bounded cleanup even when the job was cancelled.
pub fn cleanup_owned_path(path: &Path) -> Result<(), String> {
    cleanup_owned(path, remove_path)
}

/// [`cleanup_owned_path`] for what can only be a file: a folder is kept.
pub fn cleanup_owned_file(path: &Path) -> Result<(), String> {
    if is_real_directory(path) {
        return Err(format!(
            "Temporary path [{}] is a folder; it was not removed",
            path.display()
        ));
    }
    cleanup_owned(path, remove_file_or_link)
}

fn cleanup_owned(path: &Path, remove: fn(&Path, &str) -> Result<(), String>) -> Result<(), String> {
    let mut last = String::new();
    for attempt in 0..5 {
        crate::ops::record(crate::ops::Op::Stat, path);
        match fs::symlink_metadata(path) {
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(error) => last = error.to_string(),
            Ok(_) => {
                if let Err(error) = remove(path, "operation temporary path") {
                    last = error;
                }
                crate::ops::record(crate::ops::Op::Stat, path);
                if matches!(fs::symlink_metadata(path), Err(error) if error.kind() == std::io::ErrorKind::NotFound)
                {
                    return Ok(());
                }
            }
        }
        if attempt < 4 {
            std::thread::sleep(std::time::Duration::from_millis(25 << attempt));
        }
    }
    Err(format!(
        "Temporary path remains [{}]: {last}",
        path.display()
    ))
}

pub fn staging_path_for(final_path: &Path, operation_id: &str) -> Result<PathBuf, String> {
    staging_path_with_salt(final_path, Some(operation_id))
}

#[cfg(test)]
pub fn resumable_staging_path_for(
    final_path: &Path,
    operation_id: &str,
) -> Result<PathBuf, String> {
    staging_path_with_salt(final_path, Some(operation_id))
}

pub(crate) fn fnv1a_64(chunks: &[&[u8]]) -> u64 {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    for chunk in chunks {
        for &byte in *chunk {
            hash ^= u64::from(byte);
            hash = hash.wrapping_mul(0x0100_0000_01b3);
        }
    }
    hash
}

fn staging_path_with_salt(final_path: &Path, salt: Option<&str>) -> Result<PathBuf, String> {
    let parent = final_path
        .parent()
        .ok_or_else(|| "Cannot get destination directory".to_string())?;
    let file_name = final_path
        .file_name()
        .ok_or_else(|| "Cannot get destination file name".to_string())?
        .to_string_lossy();
    let path_str = final_path.to_string_lossy();
    let key = match salt {
        Some(salt) => fnv1a_64(&[path_str.as_bytes(), &[0xff], salt.as_bytes()]),
        None => fnv1a_64(&[path_str.as_bytes()]),
    };

    // Room is kept for the `.state` that a file's own record adds.
    Ok(parent.join(fitted_name(
        ".",
        &file_name,
        &format!(".{key:016x}.sumafile-partial"),
        ".state".len(),
    )))
}

/// The longest file name NTFS, FAT, exFAT and the usual Linux file systems
/// take: 255 UTF-16 units on Windows, 255 bytes on Linux, and so on a share a
/// NAS serves from a Linux file system.
const NAME_LIMIT: usize = 255;

/// The length of a file name in the units its file system counts: the larger
/// of its UTF-16 units and its UTF-8 bytes, so that a name that fits fits on
/// either kind of file system.
pub(crate) fn name_units(name: &str) -> usize {
    name.encode_utf16().count().max(name.len())
}

/// A temporary name for the file named `name`: `before`, the name and `after`.
/// When that would leave fewer than `spare` units of a file name, the name is
/// cut at its end and marked with `~`. What makes the temporary name unique
/// is in `after`, which is never cut.
fn fitted_name(before: &str, name: &str, after: &str, spare: usize) -> String {
    let fits = |name: &str| name_units(name) + spare <= NAME_LIMIT;
    let whole = format!("{before}{name}{after}");
    if fits(&whole) {
        return whole;
    }
    let mut cut = String::new();
    for character in name.chars() {
        cut.push(character);
        if !fits(&format!("{before}{cut}~{after}")) {
            cut.pop();
            break;
        }
    }
    format!("{before}{cut}~{after}")
}

#[cfg(test)]
pub fn promote_staged_path(staged: &Path, destination: &Path, replace: bool) -> Result<(), String> {
    promote_attempt(staged, destination, replace).map_err(String::from)
}

#[cfg(test)]
fn promote_attempt(
    staged_path: &Path,
    final_path: &Path,
    replace_existing: bool,
) -> Result<(), Failure> {
    promote_attempt_leased(staged_path, final_path, replace_existing, None, None)
}

/// A slow producer such as a network download can pin the file the user
/// agreed to replace. Recheck it on every promotion attempt, including after
/// waiting out a sharing violation. New files always use an exclusive rename.
pub struct DestinationGuard {
    replace: bool,
    revision: Option<String>,
}

impl From<bool> for DestinationGuard {
    fn from(replace: bool) -> Self {
        Self {
            replace,
            revision: None,
        }
    }
}

impl DestinationGuard {
    pub fn replacing(path: &Path) -> Result<Self, String> {
        let revision = Self::revision(path).ok_or_else(|| {
            format!(
                "Cannot identify the file to replace [{}]. Choose Keep both or try again.",
                path.display()
            )
        })?;
        Ok(Self {
            replace: true,
            revision: Some(revision),
        })
    }

    #[cfg(windows)]
    fn revision(path: &Path) -> Option<String> {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        let file = open_for_identity(path).ok()?;
        let meta = file.metadata().ok()?;
        if !meta.is_file() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return None;
        }
        published_revision(&file)
    }

    #[cfg(not(windows))]
    fn revision(path: &Path) -> Option<String> {
        use std::os::unix::fs::MetadataExt;
        let meta = fs::symlink_metadata(path).ok()?;
        meta.is_file().then(|| {
            format!(
                "{}.{}.{}.{}.{}.{}.{}",
                meta.dev(),
                meta.ino(),
                meta.len(),
                meta.mtime(),
                meta.mtime_nsec(),
                meta.ctime(),
                meta.ctime_nsec()
            )
        })
    }

    fn check(&self, path: &Path) -> Result<(), Failure> {
        if let Some(expected) = &self.revision {
            if Self::revision(path).as_ref() != Some(expected) {
                return Err(Failure::conflict(format!(
                    "Destination changed during transfer [{}]. Review the current file before replacing it.",
                    path.display()
                )));
            }
        }
        Ok(())
    }
}

/// Gives a fully written partial file its final name.
///
/// `handle` is the partial file's own open handle, when the caller still has
/// it. A new name is then given through it: the file renamed is the one that
/// was written, which the rename by path proves only by opening the partial
/// file again to compare its ID first. Where the handle cannot be renamed (no
/// delete access, a file system or a version of Windows that refuses it), the
/// rename by path is used.
///
/// Returns the handle, still open, when the file was renamed through it: a
/// move flushes the file under its new name before it deletes the source.
#[allow(clippy::too_many_arguments)]
pub fn promote_leased_with_policy(
    staged: &Path,
    destination: &Path,
    guard: impl Into<DestinationGuard>,
    cancel: &std::sync::atomic::AtomicBool,
    policy: &crate::policy::Policy,
    lease: &mut crate::journal::StagingLease,
    // Where the file a Replace replaces goes instead of being deleted, when
    // replaced files are recycled and its volume has a bin.
    bin: Option<&dyn crate::task::Recycler>,
    handle: Option<fs::File>,
    mut waiting: impl FnMut(std::time::Duration, &str),
) -> Result<Option<fs::File>, Failure> {
    let guard = guard.into();
    let replace = guard.replace;
    // Every byte is already written: a file held open by a scanner for a
    // while is waited out with the whole retry budget, not three attempts.
    let mut retry = Retry::from_policy(policy).patient_with_busy();
    // A Replace moves the existing file aside by path first; only a new name
    // is given through the handle. The handle is closed before any rename by
    // path: a file system that refused the rename through the handle may well
    // refuse to rename a file that is still open for writing.
    // Only the Windows implementation can rename via an open handle.
    let mut by_handle = handle.filter(|_| cfg!(windows) && !replace);
    loop {
        crate::reliability::wait(std::time::Duration::ZERO, cancel)
            .map_err(|_| Failure::cancelled())?;
        if let Some(file) = &by_handle {
            match rename_handle_exclusive(file, destination) {
                // Renamed through the handle: the caller gets it back,
                // still open, to flush the file under its new name.
                Ok(()) => return Ok(by_handle),
                Err(error) => {
                    // A server may have applied an exclusive rename before the
                    // client lost the reply. Even a conflict can come from a
                    // replay. Never replay a rename on a missing or foreign
                    // staging object, or at all after a transport failure.
                    // An unsupported handle rename may legitimately need
                    // the path fallback. If the new name already appeared,
                    // error 87 can also be a lost reply on a nested mount.
                    if cfg!(windows)
                        && error.raw_os_error() == Some(87)
                        && path_exists_no_follow(destination)
                    {
                        return Err(lease.uncertain_destination(format!("Rename reported {error}")));
                    }
                    confirmed_refusal(Some(lease), destination, &error)?;
                    if is_already_exists_error(&error) {
                        return Err(conflict_for_existing_destination(destination).into());
                    }
                    let failure = Failure::io("Finalize destination", destination, error);
                    if failure.kind == crate::reliability::FailureKind::Busy {
                        let reason = failure.to_string();
                        let delay = retry.failed_with(failure)?;
                        waiting(delay, &reason);
                        crate::reliability::wait(delay, cancel)
                            .map_err(|_| Failure::cancelled())?;
                        continue;
                    }
                    log::debug!("Renaming by path instead: {failure}");
                    by_handle = None;
                }
            }
        }
        if let Err(reason) = lease.check_staged() {
            return Err(lease.uncertain_destination(format!("Before rename: {reason}")));
        }
        guard.check(destination)?;
        match promote_attempt_leased(staged, destination, replace, Some(lease), bin) {
            Ok(()) => return Ok(None),
            Err(error) if error.is_uncertain_destination() => return Err(error),
            Err(error) => {
                let reason = error.to_string();
                // Keep the kind: a sharing violation or transient error on the
                // final rename is deferred to the high-level retry, not reported
                // as permanent with the fully copied file thrown away.
                let delay = retry.failed_with(error)?;
                waiting(delay, &reason);
                crate::reliability::wait(delay, cancel).map_err(|_| Failure::cancelled())?;
            }
        }
    }
}

/// Require evidence that the temporary file is still ours before interpreting
/// a refusal as permission to retry, use a path fallback, or roll back a
/// replacement. An interrupted request may still be executing on the server.
fn confirmed_refusal(
    lease: Option<&mut crate::journal::StagingLease>,
    destination: &Path,
    error: &std::io::Error,
) -> Result<(), Failure> {
    let Some(owner) = lease else {
        return Ok(());
    };
    if crate::reliability::transient_io(error) {
        return Err(owner.uncertain_destination(format!("Rename interrupted: {error}")));
    }
    if let Err(reason) = owner.check_staged() {
        let observation = describe_identity(destination, owner.staged_identity());
        return Err(owner.uncertain_destination(format!(
            "Rename reported {error}. Staging: {reason}. Destination: {observation}"
        )));
    }
    Ok(())
}

/// Gives the file open as `file` the name `destination`, in the same folder,
/// through the handle. Refuses a name that exists, as [`rename_exclusive`]
/// does. The handle must have been opened with delete access.
#[cfg(windows)]
pub fn rename_handle_exclusive(file: &fs::File, destination: &Path) -> std::io::Result<()> {
    rename_by_handle(file, destination, false)
}

/// Publish a verified hard link while the caller still holds the target open
/// to exclude writers. Refuse a filesystem without POSIX rename support.
#[cfg(windows)]
pub fn replace_open_by_handle(file: &fs::File, destination: &Path) -> std::io::Result<()> {
    rename_by_handle(file, destination, true)
}

#[cfg(windows)]
fn rename_by_handle(
    file: &fs::File,
    destination: &Path,
    replace_open: bool,
) -> std::io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Wdk::Storage::FileSystem::{
        FILE_RENAME_POSIX_SEMANTICS, FILE_RENAME_REPLACE_IF_EXISTS,
    };
    use windows_sys::Win32::Storage::FileSystem::{
        FileRenameInfo, FileRenameInfoEx, SetFileInformationByHandle, FILE_RENAME_INFO,
    };

    crate::ops::record(crate::ops::Op::Rename, destination);
    let absolute = std::path::absolute(destination)?;
    // Nul-terminated, and verbatim when long, as for `MoveFileExW`.
    let name = crate::path_conflict::wide_path(&absolute);
    let name_units = name.len() - 1;
    let header = std::mem::offset_of!(FILE_RENAME_INFO, FileName);
    let size = (header + name.len() * 2).max(std::mem::size_of::<FILE_RENAME_INFO>());
    let mut buffer = vec![0u64; size.div_ceil(8)];
    let info = buffer.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    // SAFETY: `buffer` is zeroed, aligned for the structure and large enough
    // for its header and the name; a zero `Flags` leaves an existing name
    // alone, and a null `RootDirectory` makes the name a full path.
    unsafe {
        if replace_open {
            (*info).Anonymous.Flags = FILE_RENAME_POSIX_SEMANTICS | FILE_RENAME_REPLACE_IF_EXISTS;
        }
        (*info).FileNameLength = (name_units * 2) as u32;
        std::ptr::copy_nonoverlapping(
            name.as_ptr(),
            std::ptr::addr_of_mut!((*info).FileName).cast::<u16>(),
            name_units,
        );
    }
    let ok = unsafe {
        crate::ops::crash_point(crate::ops::Op::Rename, destination);
        SetFileInformationByHandle(
            file.as_raw_handle() as _,
            if replace_open {
                FileRenameInfoEx
            } else {
                FileRenameInfo
            },
            info.cast(),
            size as u32,
        )
    };
    if ok != 0 {
        Ok(())
    } else {
        Err(std::io::Error::last_os_error())
    }
}

/// Elsewhere a file is renamed by path.
#[cfg(not(windows))]
pub fn rename_handle_exclusive(_file: &fs::File, _destination: &Path) -> std::io::Result<()> {
    Err(std::io::Error::from(std::io::ErrorKind::Unsupported))
}

/// What sending the replaced file to the Recycle Bin came to.
enum ThroughTheBin {
    /// The new file has the name and the old one is in the bin.
    Replaced,
    /// The bin was not used: the Replace goes on as it does without one.
    NotUsed,
    /// The old file went to the bin and the new one could not take the name.
    Failed(Failure),
}

/// A Replace that could not first record, on disk, that the file it replaces
/// goes to the Recycle Bin. Nothing has changed yet. The record can be held
/// for a moment by another pass replacing the same name, so the failure is
/// tried again.
pub fn unrecorded_replacement(destination: &Path, error: &str) -> Failure {
    Failure::new(
        format!(
            "Could not record the recoverable replacement [{}]: {error}; the existing file was left as it was",
            destination.display()
        ),
        true,
    )
}

/// The Shell reports a failed recycle as text and can collapse a sharing
/// violation into a generic refusal. Probe the right the operation needs so
/// the ordinary busy-file retry can wait without altering either file. Both
/// files the swap renames are probed, `path` (the existing file) and
/// `incoming` (the file that takes its name), so that a file another program
/// holds is waited for without sending the existing file to the bin and back.
pub fn recycle_replacement(
    bin: &dyn crate::task::Recycler,
    path: &Path,
    incoming: &Path,
) -> Result<(), Failure> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
            FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        let busy = |probed: &Path| {
            fs::OpenOptions::new()
                .access_mode(DELETE)
                .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
                .open(probed)
                .err()
                .filter(|error| matches!(error.raw_os_error(), Some(32 | 33)))
        };
        if let Some(error) = busy(path) {
            return Err(Failure::io(
                "Send existing file to the Recycle Bin",
                path,
                error,
            ));
        }
        if let Some(error) = busy(incoming) {
            return Err(Failure::io(
                "Give the file its name (the existing file was left where it is)",
                incoming,
                error,
            ));
        }
    }
    #[cfg(not(windows))]
    let _ = incoming;
    bin.recycle(path).map_err(|error| {
        Failure::from(format!(
            "Could not send the existing file to the Recycle Bin [{}]: {error}",
            path.display()
        ))
    })
}

/// Replaces the file at `final_path` with the complete partial file by
/// sending the old one to the Recycle Bin, under its own name, and then
/// giving the new one the name.
///
/// The record says first, on disk, that the original is being recycled: a
/// stop between the two steps leaves the name free and the original in the
/// bin, and recovery reports it. When the new file cannot take the name the
/// original is put back, unless another program took the name meanwhile:
/// its file is left alone and the failure says where the original is.
fn replace_through_the_bin(
    staged_path: &Path,
    final_path: &Path,
    mut lease: Option<&mut crate::journal::StagingLease>,
    bin: &dyn crate::task::Recycler,
) -> ThroughTheBin {
    // A folder under the name is somebody's data; the Replace without a bin
    // reports it.
    if is_real_directory(final_path) {
        return ThroughTheBin::NotUsed;
    }
    if let Some(owner) = lease.as_deref_mut() {
        if let Err(error) = owner.recycle_intent() {
            return ThroughTheBin::Failed(unrecorded_replacement(final_path, &error));
        }
    }
    crate::ops::record(crate::ops::Op::Delete, final_path);
    crate::ops::crash_point(crate::ops::Op::Delete, final_path);
    if let Err(error) = recycle_replacement(bin, final_path, staged_path) {
        return ThroughTheBin::Failed(error);
    }
    // Recycling can take long enough for the partial to disappear. If
    // both names are definitively absent *before* asking for a rename,
    // publication never started and the original can safely be restored.
    // A failed lookup after issuing a rename cannot prove that.
    let error = match fs::symlink_metadata(staged_path) {
        Err(missing)
            if missing.kind() == std::io::ErrorKind::NotFound
                && fs::symlink_metadata(final_path)
                    .is_err_and(|e| e.kind() == std::io::ErrorKind::NotFound) =>
        {
            missing
        }
        _ => {
            if let Some(owner) = lease.as_deref_mut() {
                if let Err(reason) = owner.check_staged() {
                    return ThroughTheBin::Failed(owner.uncertain_destination(format!(
                        "Original in the Recycle Bin. Before rename: {reason}"
                    )));
                }
            }
            let error = match rename_exclusive(staged_path, final_path) {
                Ok(()) => return ThroughTheBin::Replaced,
                Err(error) => error,
            };
            if let Err(failure) = confirmed_refusal(lease, final_path, &error) {
                return ThroughTheBin::Failed(failure);
            }
            error
        }
    };
    if is_already_exists_error(&error) || path_exists_no_follow(final_path) {
        return ThroughTheBin::Failed(Failure::conflict(format!(
            "{}; the file that had the name before is in the Recycle Bin",
            conflict_for_existing_destination(final_path)
                .trim_start_matches(crate::reliability::CONFLICT_PREFIX)
                .trim()
        )));
    }
    ThroughTheBin::Failed(match bin.restore(final_path) {
        Ok(()) => Failure::io(
            "Finalize destination (original destination was restored)",
            final_path,
            error,
        ),
        Err(restore) => Failure::new(
            format!(
                "Finalize destination [{}]: {error}; the original is in the Recycle Bin, and putting it back failed: {restore}",
                final_path.display()
            ),
            false,
        ),
    })
}

fn promote_attempt_leased(
    staged_path: &Path,
    final_path: &Path,
    replace_existing: bool,
    mut lease: Option<&mut crate::journal::StagingLease>,
    bin: Option<&dyn crate::task::Recycler>,
) -> Result<(), Failure> {
    let refusal = match rename_exclusive(staged_path, final_path) {
        Ok(()) => return Ok(()),
        Err(error) => error,
    };
    // Some SMB-backed mounts still list a stale partial name when a
    // path rename reports ERROR_INVALID_PARAMETER. Never retry, roll back
    // or start a replacement from that reply alone.
    if cfg!(windows) && refusal.raw_os_error() == Some(87) {
        if let Some(owner) = lease.as_deref_mut() {
            return Err(owner.uncertain_destination(format!("Rename reported {refusal}")));
        }
    }
    confirmed_refusal(lease.as_deref_mut(), final_path, &refusal)?;
    if !replace_existing {
        return Err(
            if is_already_exists_error(&refusal) || path_exists_no_follow(final_path) {
                conflict_for_existing_destination(final_path).into()
            } else {
                Failure::io("Finalize destination", final_path, refusal)
            },
        );
    }

    // A rename refused for a reason other than the existing destination (a
    // malformed path, a volume that cannot rename) is remembered: when moving
    // the existing file aside then fails too, that first reason is the one
    // worth reading.
    let first_refusal = match refusal {
        e if is_already_exists_error(&e) => None,
        e if path_exists_no_follow(final_path) => Some(e),
        e => return Err(Failure::io("Finalize destination", final_path, e)),
    };

    if let Some(bin) = bin {
        match replace_through_the_bin(staged_path, final_path, lease.as_deref_mut(), bin) {
            ThroughTheBin::Replaced => return Ok(()),
            ThroughTheBin::Failed(failure) => return Err(failure),
            ThroughTheBin::NotUsed => {}
        }
    }

    let backup_path = move_existing_to_backup_leased(final_path, lease.as_deref_mut())
        .map_err(|error| with_first_refusal(error, first_refusal.as_ref()))?;
    if let Err(error) = rename_exclusive(staged_path, final_path) {
        confirmed_refusal(lease.as_deref_mut(), final_path, &error)?;
        return Err(match rename_exclusive(&backup_path, final_path) {
            Ok(()) => Failure::io(
                "Finalize destination (original destination was restored)",
                final_path,
                error,
            ),
            Err(restore) => {
                let reason = format!(
                    "Finalize destination [{}]: {error}; restore from [{}] failed: {restore}",
                    final_path.display(),
                    backup_path.display()
                );
                match lease {
                    Some(owner) => owner.uncertain_destination(reason),
                    None => Failure::from(reason),
                }
            }
        });
    }
    // Promotion already committed: never replay it just because backup cleanup failed.
    let cleanup = match lease.as_deref_mut() {
        Some(owner) => owner.check_replacement()?.remove(),
        None => remove_file_or_link(&backup_path, "destination backup"),
    };
    cleanup.map_err(|e| {
        let reason = format!(
            "Published, but backup cleanup failed [{}]: {e}",
            backup_path.display()
        );
        match lease {
            Some(owner) => owner.uncertain_destination(reason),
            None => Failure::from(reason),
        }
    })?;
    Ok(())
}

/// The backup step's failure, with the rename refusal that preceded it, if any.
fn with_first_refusal(error: Failure, first: Option<&std::io::Error>) -> Failure {
    match first {
        Some(first) => Failure::with_kind(
            format!(
                "{}; the rename into place itself was refused first: {first}",
                error.message
            ),
            error.kind,
        ),
        None => error,
    }
}

fn move_existing_to_backup_leased(
    final_path: &Path,
    mut lease: Option<&mut crate::journal::StagingLease>,
) -> Result<PathBuf, Failure> {
    let parent = final_path
        .parent()
        .ok_or_else(|| Failure::new("Cannot get destination directory", false))?;
    let file_name = final_path
        .file_name()
        .ok_or_else(|| Failure::new("Cannot get destination file name", false))?
        .to_string_lossy();
    // The type was checked before the bytes were copied, which can be long
    // ago. A folder that has taken the name since is somebody's data: it is
    // reported, never moved aside to be deleted with everything in it.
    let folder_in_the_way = || {
        Failure::conflict(format!(
            "destination exists with a different type: {}",
            final_path.display()
        ))
    };
    if is_real_directory(final_path) {
        return Err(folder_in_the_way());
    }
    let process_id = std::process::id();
    for index in 0..10_000u32 {
        let candidate = parent.join(fitted_name(
            ".",
            &file_name,
            &format!(".{process_id}.{index}.sumafile-replace-backup"),
            0,
        ));
        if path_exists_no_follow(&candidate) {
            continue;
        }
        if let Some(owner) = lease.as_deref_mut() {
            owner.backup_intent(&candidate, final_path)?;
        }
        match rename_exclusive(final_path, &candidate) {
            // A folder that appeared between the check and the rename is put
            // back under its name.
            Ok(()) if is_real_directory(&candidate) => {
                return Err(match rename_exclusive(&candidate, final_path) {
                    Ok(()) => folder_in_the_way(),
                    Err(restore) => Failure::new(
                        format!(
                            "A folder took the name [{}] and was moved to [{}]; moving it back failed: {restore}",
                            final_path.display(),
                            candidate.display()
                        ),
                        false,
                    ),
                });
            }
            Ok(()) => return Ok(candidate),
            Err(e) if is_already_exists_error(&e) => continue,
            Err(e) => {
                if let Some(owner) = lease.filter(|_| crate::reliability::transient_io(&e)) {
                    return Err(owner.uncertain_destination(format!(
                        "Move original to backup [{}] interrupted: {e}",
                        candidate.display()
                    )));
                }
                return Err(Failure::io(
                    "Prepare destination replacement",
                    final_path,
                    e,
                ));
            }
        }
    }

    Err(Failure::new(
        format!(
            "Could not choose replacement backup path for {}",
            final_path.to_string_lossy()
        ),
        false,
    ))
}

#[cfg(test)]
pub fn existing_file_matches_source(src: &Path, dst: &Path) -> Result<bool, String> {
    existing_file_matches_source_with_mode(src, dst, crate::policy::CheckMode::Checksum)
}

/// Whether an existing destination already holds the source, by the selected
/// integrity mode: `SizeOnly` compares sizes; `SizeAndModTime` sizes and
/// modification times; `IgnoreTimes` and `Checksum` compare the bytes.
pub fn existing_file_matches_source_with_mode(
    src: &Path,
    dst: &Path,
    check_mode: crate::policy::CheckMode,
) -> Result<bool, String> {
    use crate::policy::CheckMode;

    crate::ops::record(crate::ops::Op::Stat, src);
    crate::ops::record(crate::ops::Op::Stat, dst);
    let source = fs::symlink_metadata(src)
        .map_err(|error| format!("Failed to stat source file: {error}"))?;
    let destination = fs::symlink_metadata(dst)
        .map_err(|error| format!("Failed to stat resumable destination file: {error}"))?;
    if !source.file_type().is_file()
        || !destination.file_type().is_file()
        || source.len() != destination.len()
    {
        return Ok(false);
    }
    match check_mode {
        CheckMode::SizeOnly => Ok(true),
        CheckMode::SizeAndModTime => Ok(modified_timestamp(&source).is_some()
            && modified_timestamp(&source) == modified_timestamp(&destination)),
        CheckMode::IgnoreTimes | CheckMode::Checksum => files_have_same_contents(src, dst),
    }
}

/// Whether a file that is tried again was transferred by the pass that
/// reported it as failed: its destination already holds the source, by
/// `check_mode`.
///
/// When the source is deleted afterwards (`deletes_source`, a move), nothing
/// but the same bytes counts, whatever the mode. Two different files of one
/// size, or of one size and time, would otherwise cost the source of a file
/// that was never copied.
pub fn retried_file_already_transferred(
    src: &Path,
    dst: &Path,
    check_mode: crate::policy::CheckMode,
    deletes_source: bool,
) -> Result<bool, String> {
    let check_mode = if deletes_source {
        crate::policy::CheckMode::Checksum
    } else {
        check_mode
    };
    existing_file_matches_source_with_mode(src, dst, check_mode)
}

/// For a move that is tried again: the version of the source whose bytes the
/// destination already holds, or `None` when the destination holds anything
/// else.
///
/// The version is taken from the one handle the comparison reads the source
/// through, and carries the hash of what was read. The source is deleted
/// next, by [`delete_verified_source`] against this version, so a file saved
/// over the source while the two were compared, or after, is another file
/// (or has another hash) and is kept. A comparison that only said "equal"
/// left the caller to open the path again for the version, and what it
/// found there, compared with nothing, was what it then deleted.
pub fn source_already_moved(src: &Path, dst: &Path) -> Result<Option<SourceVersion>, String> {
    Ok(compare_move_destination(src, dst, false)?.map(|(version, _)| version))
}

/// Lock the committed directory entry through deletion of the source, including a copied reparse point.
#[cfg(windows)]
pub fn guard_published_destination(
    path: &Path,
    expected: FileIdentity,
    source_path: &Path,
    version: &mut SourceVersion,
) -> Result<fs::File, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
    };
    // Attribute-only opens do not participate in Windows data sharing checks.
    // Read access is necessary to exclude competing writers and deletions.
    let mut file = fs::OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
        .open(path)
        .map_err(|e| {
            format!(
                "Copied, source retained: could not lock the destination [{}]: {e}",
                path.display()
            )
        })?;
    let unstable = renumbers_files(&file);
    if !unstable && file_id_from_handle(&file) != Some(expected) {
        return Err(format!(
            "Copied, source retained: the published destination changed [{}]",
            path.display()
        ));
    }
    // A reopened regular file can have been edited in place even on NTFS.
    // Compare under the lock before deleting the source. A link is opened
    // without following it and has no regular data stream to compare.
    if unstable || (!version.is_dir && !version.is_symlink) {
        // FAT can also reuse the *same* directory-entry ID for another file.
        // Prove what survived the gap between the writer and this lock even
        // when the numeric ID matches.
        if version.is_dir || version.is_symlink {
            return Err(format!(
                "Copied, source retained: could not establish destination identity [{}]",
                path.display()
            ));
        }
        let (source_hash, recheck) = match version.content_hash {
            Some(hash) => (hash, true),
            None => {
                let mut source = open_source_for_verification(source_path)?;
                let hash = hash_file_contents_to_the_end(&mut source)?;
                // Query the source independently of any simulated destination.
                // Skip hashing at deletion only for a known stable volume
                // with a change timestamp.
                let recheck = version.change_time.is_none()
                    || volume_renumbers_files(&source).unwrap_or(true);
                (hash, recheck)
            }
        };
        if hash_file_contents_to_the_end(&mut file)? != source_hash {
            return Err(format!(
                "Copied, source retained: destination contents changed [{}]",
                path.display()
            ));
        }
        if recheck {
            version.content_hash = Some(source_hash);
        }
    }
    Ok(file)
}

/// Keeps the compared destination open through finalization and retirement of the source.
/// On Windows the sharing mode prevents replacement or writes to the compared data stream.
pub fn matched_move_destination(
    src: &Path,
    dst: &Path,
) -> Result<Option<(SourceVersion, fs::File)>, String> {
    compare_move_destination(src, dst, true)
}

fn compare_move_destination(
    src: &Path,
    dst: &Path,
    finalize: bool,
) -> Result<Option<(SourceVersion, fs::File)>, String> {
    let source = fs::symlink_metadata(src)
        .map_err(|error| format!("Failed to stat source [{}]: {error}", src.display()))?;
    let destination = fs::symlink_metadata(dst)
        .map_err(|error| format!("Failed to stat destination [{}]: {error}", dst.display()))?;
    if !source.is_file() || !destination.is_file() || source.len() != destination.len() {
        return Ok(None);
    }

    let mut source = open_source_for_verification(src)?;
    crate::ops::record(crate::ops::Op::Query, src);
    let opened = source
        .metadata()
        .map_err(|error| format!("Failed to stat opened source [{}]: {error}", src.display()))?;
    crate::ops::record(crate::ops::Op::Open, dst);
    let mut options = fs::OpenOptions::new();
    options.read(true).write(finalize);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        };
        options
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let destination_opened = if finalize {
        open_past_read_only(dst, &options)
    } else {
        options.open(dst)
    };
    let mut destination = destination_opened.map_err(|error| {
        format!(
            "Could not secure the destination for a move; source retained [{}]: {error}",
            dst.display()
        )
    })?;
    #[cfg(windows)]
    if finalize
        && file_id_from_handle(&source)
            .is_some_and(|id| Some(id) == file_id_from_handle(&destination))
    {
        return Err(format!(
            "Source and destination name the same file; source retained [{}]",
            src.display()
        ));
    }
    if !destination
        .metadata()
        .map_err(|error| error.to_string())?
        .is_file()
    {
        return Ok(None);
    }
    let mut source_buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);
    let mut destination_buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);
    let mut hasher = ContentHasher::new();
    loop {
        crate::task::pause_point();
        if crate::task::cancelled() {
            return Err(crate::reliability::CANCELLED_MESSAGE.to_string());
        }
        let source_read = read_fully(&mut source, source_buffer.as_mut_slice())
            .map_err(|error| format!("Failed to read source file: {error}"))?;
        let destination_read = read_fully(&mut destination, destination_buffer.as_mut_slice())
            .map_err(|error| format!("Failed to read destination file: {error}"))?;
        if source_read != destination_read
            || source_buffer[..source_read] != destination_buffer[..destination_read]
        {
            return Ok(None);
        }
        if source_read == 0 {
            break;
        }
        hasher.update(&source_buffer[..source_read]);
    }
    let version = capture_source_version_from_open_file(&source, &opened, Some(hasher.finish()));
    Ok(Some((version, destination)))
}

fn files_have_same_contents(left: &Path, right: &Path) -> Result<bool, String> {
    // The reads are not counted: a comparison reads both files in full.
    crate::ops::record(crate::ops::Op::Open, left);
    crate::ops::record(crate::ops::Op::Open, right);
    let mut left =
        fs::File::open(left).map_err(|error| format!("Failed to open source file: {error}"))?;
    let mut right = fs::File::open(right)
        .map_err(|error| format!("Failed to open resumable destination file: {error}"))?;
    let mut left_buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);
    let mut right_buffer = crate::resources::PooledBuffer::acquire(VERIFY_CHUNK);

    loop {
        // Two large files take minutes to compare: a paused task reads no
        // further piece of them, and a cancelled one stops.
        crate::task::pause_point();
        if crate::task::cancelled() {
            return Err(crate::reliability::CANCELLED_MESSAGE.to_string());
        }
        let left_read = read_fully(&mut left, left_buffer.as_mut_slice())
            .map_err(|error| format!("Failed to read source file: {error}"))?;
        let right_read = read_fully(&mut right, right_buffer.as_mut_slice())
            .map_err(|error| format!("Failed to read resumable destination file: {error}"))?;
        if left_read != right_read {
            return Ok(false);
        }
        if left_read == 0 {
            return Ok(true);
        }
        if left_buffer[..left_read] != right_buffer[..right_read] {
            return Ok(false);
        }
    }
}

/// Fill `buffer` as far as the file allows; short reads from network
/// filesystems must not be mistaken for a length difference.
pub fn read_fully(file: &mut fs::File, buffer: &mut [u8]) -> std::io::Result<usize> {
    let mut filled = 0;
    while filled < buffer.len() {
        match file.read(&mut buffer[filled..]) {
            Ok(0) => break,
            Ok(n) => filled += n,
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(error) => return Err(error),
        }
    }
    Ok(filled)
}

#[cfg(test)]
mod tests {
    use super::{
        capture_source_version_for_path, capture_source_version_for_path_hashed,
        delete_verified_source, delete_verified_source_tree, existing_file_matches_source,
        promote_staged_path, remove_file_or_link, resumable_staging_path_for, staging_path_for,
        unique_backup_path, verify_blocks, ContentHasher, ReadBack, TreeCopyManifest,
    };
    use std::fs;
    use std::path::{Path, PathBuf};
    use std::time::{SystemTime, UNIX_EPOCH};

    fn read_only_root(label: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!(
            "sumafile-staging-read-only-{label}-{}",
            crate::ids::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&root).unwrap();
        super::read_only_rule::applies_under(&root);
        root
    }

    fn make_read_only(path: &Path, read_only: bool) {
        let mut permissions = fs::metadata(path).unwrap().permissions();
        #[allow(clippy::permissions_set_readonly_false)]
        permissions.set_readonly(read_only);
        fs::set_permissions(path, permissions).unwrap();
    }

    fn done_with(root: &Path) {
        super::read_only_rule::lifted(root);
        for entry in fs::read_dir(root).unwrap() {
            let path = entry.unwrap().path();
            if path.is_file() {
                make_read_only(&path, false);
            }
        }
        let _ = fs::remove_dir_all(root);
    }

    /// A file whose data is brought in as it is read (offline, or online
    /// only in a cloud folder) changes its state, and its change time, while
    /// it is read: its change time guards no move. Every other file's does.
    #[test]
    fn only_a_file_whose_data_is_on_the_drive_is_guarded_by_its_change_time() {
        for attributes in [0u32, 0x20, 0x400, 0x8_0000, 0x10_0000, 0x4_0000] {
            assert!(
                super::change_time_guards_reads(attributes),
                "{attributes:#x}"
            );
        }
        for attributes in [0x1000u32, 0x40_0000, 0x40_0000 | 0x400 | 0x10_0000] {
            assert!(
                !super::change_time_guards_reads(attributes),
                "{attributes:#x}"
            );
        }
    }

    /// A Replace that could not first write down that the file it replaces
    /// goes to the Recycle Bin has changed nothing, and the record may only
    /// be held for a moment by another pass: it is tried again.
    #[test]
    fn a_replacement_that_could_not_be_recorded_is_tried_again() {
        let failure = super::unrecorded_replacement(Path::new("/x/report.txt"), "in use");
        assert_eq!(failure.kind, crate::reliability::FailureKind::Retryable);
        assert!(
            failure
                .message
                .starts_with("Could not record the recoverable replacement ["),
            "{}",
            failure.message
        );
        assert!(
            failure.message.contains("report.txt"),
            "{}",
            failure.message
        );
        assert!(
            failure
                .message
                .ends_with("the existing file was left as it was"),
            "{}",
            failure.message
        );
    }

    /// A moved file that is read-only still owes its destination a flush:
    /// it is opened to write past its attribute, which is put back at once
    /// through the handle, and the handle can still flush it.
    #[test]
    fn a_read_only_file_is_opened_to_write_and_left_read_only() {
        let root = read_only_root("open");
        let file = root.join("moved.txt");
        fs::write(&file, b"moved").unwrap();
        make_read_only(&file, true);

        let opened = super::open_past_read_only(&file, fs::OpenOptions::new().write(true))
            .expect("opened past its attribute");
        opened.sync_all().unwrap();
        drop(opened);
        assert!(fs::metadata(&file).unwrap().permissions().readonly());
        assert_eq!(fs::read(&file).unwrap(), b"moved");

        // A folder is not a file to open past its attribute.
        let folder = root.join("folder");
        fs::create_dir(&folder).unwrap();
        let before = fs::metadata(&folder).unwrap().permissions();
        assert!(super::open_past_read_only(&folder, fs::OpenOptions::new().write(true)).is_err());
        assert_eq!(fs::metadata(&folder).unwrap().permissions(), before);

        // An open refused again once the attribute is off fails as it was
        // refused, and the attribute is back.
        let mut calls = 0;
        let mut writable_on_second = false;
        let refused = super::open_past_read_only_with(&file, || {
            calls += 1;
            if calls == 1 {
                Err(std::io::ErrorKind::PermissionDenied.into())
            } else {
                writable_on_second = !fs::metadata(&file).unwrap().permissions().readonly();
                Err(std::io::Error::other("refused again"))
            }
        })
        .unwrap_err();
        assert_eq!(refused.kind(), std::io::ErrorKind::Other);
        assert_eq!(calls, 2);
        assert!(writable_on_second, "the second open saw the file writable");
        assert!(fs::metadata(&file).unwrap().permissions().readonly());
        done_with(&root);
    }

    /// A destination that a retried move found complete is written by path
    /// for its streams: its attribute is off only while that happens.
    #[test]
    fn streams_are_written_with_the_read_only_attribute_lifted_and_put_back() {
        let root = read_only_root("lifted");
        let file = root.join("moved.txt");
        fs::write(&file, b"moved").unwrap();
        make_read_only(&file, true);
        let handle = super::open_past_read_only(&file, fs::OpenOptions::new().write(true)).unwrap();

        let answer = super::with_read_only_lifted(&handle, &file, || {
            assert!(!fs::metadata(&file).unwrap().permissions().readonly());
            Err::<(), &str>("refused")
        });
        assert_eq!(answer, Err("refused"));
        assert!(fs::metadata(&file).unwrap().permissions().readonly());

        let plain = root.join("plain.txt");
        fs::write(&plain, b"plain").unwrap();
        let handle_plain = fs::OpenOptions::new().write(true).open(&plain).unwrap();
        let before = fs::metadata(&plain).unwrap().permissions();
        let ran = super::with_read_only_lifted(&handle_plain, &plain, || true);
        assert!(ran);
        assert_eq!(fs::metadata(&plain).unwrap().permissions(), before);
        drop((handle, handle_plain));
        done_with(&root);
    }

    /// A file whose only attribute is read-only (a share that keeps no
    /// archive bit, or one a backup tool cleared) still has it taken off:
    /// through a handle, attributes of 0 mean "leave them as they are".
    #[cfg(windows)]
    #[test]
    fn a_file_whose_only_attribute_is_read_only_has_it_lifted_for_its_streams() {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{
            GetFileAttributesW, SetFileAttributesW, FILE_ATTRIBUTE_READONLY,
        };
        let root = read_only_root("only-read-only");
        let file = root.join("moved.txt");
        fs::write(&file, b"moved").unwrap();
        let wide: Vec<u16> = file.as_os_str().encode_wide().chain([0]).collect();
        assert_ne!(
            unsafe { SetFileAttributesW(wide.as_ptr(), FILE_ATTRIBUTE_READONLY) },
            0
        );
        assert_eq!(
            unsafe { GetFileAttributesW(wide.as_ptr()) },
            FILE_ATTRIBUTE_READONLY
        );
        let handle = super::open_past_read_only(&file, fs::OpenOptions::new().write(true)).unwrap();

        let mut stream = file.as_os_str().to_owned();
        stream.push(":Zone.Identifier");
        let written = super::with_read_only_lifted(&handle, &file, || fs::write(&stream, b"zone"));
        written.unwrap();
        assert_eq!(fs::read(&stream).unwrap(), b"zone");
        assert!(fs::metadata(&file).unwrap().permissions().readonly());
        drop(handle);
        done_with(&root);
    }

    /// A staged or replaced folder link (a junction, a folder symbolic link)
    /// is removed as a link: on Windows its type says file, and remove_file
    /// refused it, so the temporary name stayed behind.
    #[cfg(windows)]
    #[test]
    fn removing_a_folder_link_removes_the_link_and_keeps_its_folder() {
        let root = std::env::temp_dir().join(format!(
            "sumafile-staging-folder-link-{}",
            crate::ids::generate_transfer_operation_id()
        ));
        let target = root.join("target");
        fs::create_dir_all(&target).unwrap();
        fs::write(target.join("kept.txt"), b"kept").unwrap();
        let link = root.join("link.sumafile-partial");
        let made = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&link)
            .arg(&target)
            .output()
            .expect("run mklink");
        assert!(
            made.status.success(),
            "{}",
            String::from_utf8_lossy(&made.stderr)
        );

        let removed = super::remove_path(&link, "temporary link");

        let link_gone = fs::symlink_metadata(&link).is_err();
        let kept = fs::read(target.join("kept.txt")).ok();
        let _ = fs::remove_dir(&link);
        let _ = fs::remove_dir_all(&root);
        assert_eq!(removed, Ok(()));
        assert!(link_gone);
        assert_eq!(kept.as_deref(), Some(&b"kept"[..]));
    }

    #[test]
    fn a_backup_failure_names_the_rename_refusal_that_came_first() {
        let second = super::Failure::io(
            "Prepare destination replacement",
            "V:\\\\sync\\a.mp4",
            std::io::Error::other("The parameter is incorrect. (os error 87)"),
        );
        let first = std::io::Error::other("The parameter is incorrect. (os error 87)");
        let combined = super::with_first_refusal(second.clone(), Some(&first));
        assert!(combined
            .message
            .starts_with("Prepare destination replacement ["));
        assert!(combined
            .message
            .ends_with("the rename into place itself was refused first: The parameter is incorrect. (os error 87)"));
        assert_eq!(combined.kind, second.kind);
        assert_eq!(
            super::with_first_refusal(second.clone(), None).message,
            second.message
        );
    }

    fn unique_temp_dir(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir =
            std::env::temp_dir().join(format!("simplefile_service_staging_test_{name}_{nanos}"));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Checksum mode reads the copy back to see what the drive holds. Read
    /// through the Windows cache, the answer can be what was written to
    /// memory, whatever the drive took: the read-back bypasses the cache.
    /// Such a read takes whole sectors, and a file ends where it ends.
    #[test]
    fn a_file_is_hashed_as_the_drive_holds_it_whatever_its_length() {
        let root = unique_temp_dir("from_disk");
        for length in [
            0usize,
            1,
            511,
            512,
            513,
            4095,
            4096,
            4097,
            super::VERIFY_CHUNK - 1,
            super::VERIFY_CHUNK,
            super::VERIFY_CHUNK + 1,
            3 * super::VERIFY_CHUNK + 7,
        ] {
            let path = root.join(format!("file-{length}.bin"));
            let bytes: Vec<u8> = (0..length).map(|index| (index * 31 % 251) as u8).collect();
            fs::write(&path, &bytes).unwrap();
            let mut cached = fs::File::open(&path).unwrap();
            let expected = super::hash_file_contents(&mut cached).unwrap();

            let (hash, how) = super::hash_file_from_disk(&path).unwrap();

            assert_eq!(hash, expected, "{length} bytes");
            // A temporary folder on Windows is on a local disk, which takes
            // such a handle; elsewhere there is only the cached read.
            let wanted = if cfg!(windows) {
                super::ReadBack::FromDisk
            } else {
                super::ReadBack::ThroughCache
            };
            assert_eq!(how, wanted, "{length} bytes");
        }
        assert!(super::hash_file_from_disk(&root.join("missing.bin")).is_err());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn direct_read_ahead_handles_exact_slots_tails_and_short_reads() {
        let root = unique_temp_dir("read_ahead");
        crate::direct_io::seam::allow_under(&root);
        let path = root.join("copy.bin");
        let slot = super::VERIFY_CHUNK / 2;
        for length in [3 * slot, 4 * slot + 513] {
            let bytes: Vec<_> = (0..length).map(|n| (n % 251) as u8).collect();
            fs::write(&path, &bytes).unwrap();
            let expected = *blake3::hash(&bytes).as_bytes();
            assert_eq!(
                super::hash_file_from_disk(&path).unwrap(),
                (expected, ReadBack::FromDisk)
            );
        }
        crate::direct_io::seam::cut_a_read_short_under(&root, 1, 513);
        let expected = *blake3::hash(&fs::read(&path).unwrap()).as_bytes();
        assert_eq!(
            super::hash_file_from_disk(&path).unwrap(),
            (expected, ReadBack::ThroughCache)
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn overlapping_io_stays_on_the_caller_and_joins_each_hash_in_order() {
        let caller = std::thread::current().id();
        let mut hasher = ContentHasher::new();
        let mut bytes = Vec::new();
        for length in [7, super::HASH_WIDE_FROM, super::VERIFY_CHUNK, 13] {
            let piece = vec![bytes.len() as u8; length];
            let result = hasher.update_while(&piece, || {
                assert_eq!(std::thread::current().id(), caller);
                bytes.extend_from_slice(&piece);
                Err::<(), _>("write refused")
            });
            assert_eq!(result, Err("write refused"));
            let end = bytes.len() as u64;
            assert!(hasher.snapshot_at(end - 1).is_none());
            assert!(hasher.snapshot_at(end + 1).is_none());
            assert_eq!(
                hasher.snapshot_at(end).unwrap().finish(),
                *blake3::hash(&bytes).as_bytes()
            );
        }
    }

    /// A large piece is hashed on several cores. The hash is the one a
    /// single core makes of the same bytes, whatever the sizes of the pieces
    /// and wherever one of them reaches the size from which several cores
    /// take it.
    #[test]
    fn a_hash_made_on_several_cores_is_the_hash_one_core_makes() {
        let wide = super::HASH_WIDE_FROM;
        crate::fuzz::cases(60, |_, random| {
            let lengths = [
                0,
                1,
                wide - 1,
                wide,
                wide + 1,
                3 * wide + 5,
                4 * 1024 * 1024 + 7,
            ];
            let length = *random.pick(&lengths);
            let bytes = random.bytes(length);
            let mut hasher = super::ContentHasher::new();
            let mut rest = &bytes[..];
            while !rest.is_empty() {
                let most = *random.pick(&[64, wide, 2 * 1024 * 1024]);
                let take = (1 + random.below(most)).min(rest.len());
                hasher.update(&rest[..take]);
                rest = &rest[take..];
            }
            assert_eq!(
                hasher.finish(),
                *blake3::hash(&bytes).as_bytes(),
                "{length} bytes"
            );
        });
    }

    /// Hashing is not to take the PC: four cores hash a drive's worth and
    /// more, and one core is always left to everything else.
    #[test]
    fn at_most_four_cores_hash_and_one_is_left_over() {
        for (cores, threads) in [(1, 1), (2, 1), (3, 2), (4, 3), (5, 4), (8, 4), (128, 4)] {
            assert_eq!(super::hash_threads(cores), threads, "{cores} cores");
        }
    }

    /// Below 128 KiB the hand-over to other cores costs more than it saves,
    /// so a small piece is hashed where it is.
    #[test]
    fn a_piece_goes_to_several_cores_from_128_kib_where_there_are_cores_for_it() {
        let cores = std::thread::available_parallelism().map_or(1, std::num::NonZeroUsize::get);
        let there_are = u64::from(super::hash_threads(cores) >= 2);
        let taken = |length: usize| {
            let before = super::wide_updates();
            super::ContentHasher::new().update(&vec![7u8; length]);
            super::wide_updates() - before
        };
        assert_eq!(super::HASH_WIDE_FROM, 128 * 1024);
        assert_eq!(taken(0), 0);
        assert_eq!(taken(super::HASH_WIDE_FROM - 1), 0);
        assert_eq!(taken(super::HASH_WIDE_FROM), there_are);
        assert_eq!(taken(4 * 1024 * 1024), there_are);
    }

    /// Checksum mode compares a BLAKE3 hash of what was read with one of
    /// what was written. The hash of a file is the same however its bytes
    /// were cut into reads, short and resumed ones included.
    #[test]
    fn the_checksum_is_blake3_whatever_the_read_boundaries() {
        let hex = |hash: [u8; 32]| hash.iter().map(|b| format!("{b:02x}")).collect::<String>();
        // The published test values of the algorithm.
        assert_eq!(
            hex(super::ContentHasher::new().finish()),
            "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"
        );
        let mut abc = super::ContentHasher::new();
        abc.update(b"a");
        abc.update(b"bc");
        assert_eq!(
            hex(abc.finish()),
            "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85"
        );
        let bytes: Vec<u8> = (0..65539).map(|i| (i % 251) as u8).collect();
        let mut complete = super::ContentHasher::new();
        complete.update(&bytes);
        let expected = complete.finish();
        for size in [1, 3, 4, 7, 8, 9, 63, 64, 65536] {
            let mut partitioned = super::ContentHasher::new();
            for chunk in bytes.chunks(size) {
                partitioned.update(chunk);
            }
            assert_eq!(partitioned.finish(), expected, "chunk size {size}");
        }
    }

    /// Two files are compared byte for byte for a retry, and for the rule
    /// "replace if different" in Checksum mode, which can take minutes for
    /// a large pair. The comparison stops reading while its task is paused
    /// and ends when the task is cancelled.
    #[test]
    fn comparing_two_files_waits_for_a_pause_and_ends_on_cancel() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::Arc;
        let root = unique_temp_dir("compare_paused");
        let (left, right) = (root.join("left.bin"), root.join("right.bin"));
        let bytes = vec![7u8; 3 * super::VERIFY_CHUNK + 5];
        fs::write(&left, &bytes).unwrap();
        fs::write(&right, &bytes).unwrap();

        let task = Arc::new(crate::task::Task::default());
        let cancel = Arc::new(AtomicBool::new(false));
        task.pause();
        let compare = {
            let (task, cancel, left, right) =
                (task.clone(), cancel.clone(), left.clone(), right.clone());
            std::thread::spawn(move || {
                crate::task::working_for(&task, &cancel, || {
                    super::files_have_same_contents(&left, &right)
                })
            })
        };
        std::thread::sleep(std::time::Duration::from_millis(150));
        assert!(
            !compare.is_finished(),
            "it read on while the task was paused"
        );
        task.resume();
        assert_eq!(compare.join().unwrap(), Ok(true));

        cancel.store(true, Ordering::Relaxed);
        let cancelled = crate::task::working_for(&task, &cancel, || {
            super::files_have_same_contents(&left, &right)
        });
        assert_eq!(
            cancelled,
            Err(crate::reliability::CANCELLED_MESSAGE.to_string())
        );
        // With no task behind the thread it compares as ever.
        assert_eq!(super::files_have_same_contents(&left, &right), Ok(true));
        fs::remove_dir_all(root).unwrap();
    }

    /// Checksum mode reads the source and the copy again to hash them, which
    /// takes minutes for a large file on a hard disk or a share. Each of
    /// those reads ends when its task is cancelled, through the cache and
    /// past it, and says so: never as a read that failed, nor as blocks
    /// that differ.
    #[test]
    fn reading_a_file_back_ends_on_cancel() {
        use std::sync::atomic::AtomicBool;
        let root = unique_temp_dir("read_back_cancelled");
        let cached = root.join("cached");
        let past = root.join("past");
        fs::create_dir_all(&cached).unwrap();
        fs::create_dir_all(&past).unwrap();
        crate::direct_io::seam::allow_under(&past);
        let bytes: Vec<u8> = (0..3 * super::VERIFY_CHUNK + 5)
            .map(|at| (at % 241) as u8)
            .collect();
        let blocks: Vec<crate::resume::Block> = [super::VERIFY_CHUNK, bytes.len()]
            .into_iter()
            .scan(0, |start, end| {
                let block = crate::resume::Block {
                    end: end as u64,
                    hash: fingerprint(&bytes[*start..end]),
                };
                *start = end;
                Some(block)
            })
            .collect();
        let task = crate::task::Task::default();
        let cancel = AtomicBool::new(true);
        let cancelled = Some(crate::reliability::CANCELLED_MESSAGE.to_string());

        for folder in [&cached, &past] {
            let path = folder.join("copy.bin");
            fs::write(&path, &bytes).unwrap();
            let mut file = fs::File::open(&path).unwrap();
            let whole = super::hash_file_contents(&mut file).unwrap();
            crate::task::working_for(&task, &cancel, || {
                let at = path.display();
                assert_eq!(
                    super::hash_file_contents(&mut file).err(),
                    cancelled,
                    "{at}"
                );
                assert_eq!(super::hash_file_from_disk(&path).err(), cancelled, "{at}");
                assert_eq!(verify_blocks(&path, &blocks, 0).err(), cancelled, "{at}");
                // The checks that finish a move read on to the end.
                assert_eq!(
                    super::hash_file_contents_to_the_end(&mut file).ok(),
                    Some(whole),
                    "{at}"
                );
            });
            // With no task behind the thread it reads as ever.
            assert!(super::hash_file_from_disk(&path).is_ok());
            assert!(!verify_blocks(&path, &blocks, 0).unwrap().differs);
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_stored_source_version_keeps_a_time_before_1970() {
        let root = unique_temp_dir("pre_epoch_manifest");
        let source = root.join("old.txt");
        fs::write(&source, b"old content").unwrap();
        let file = fs::OpenOptions::new().write(true).open(&source).unwrap();
        let modified = UNIX_EPOCH - std::time::Duration::from_secs(1);
        file.set_times(fs::FileTimes::new().set_modified(modified))
            .unwrap();
        drop(file);
        let expected = capture_source_version_for_path(&source).unwrap();
        assert_eq!(expected.modified, Some(-1_000_000_000));
        let stored = serde_json::to_string(&expected).unwrap();
        let restored: super::SourceVersion = serde_json::from_str(&stored).unwrap();
        assert_eq!(restored, expected);
        super::verify_source_unchanged(&source, &restored).unwrap();
        fs::remove_dir_all(root).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn deletion_uses_verified_handle_after_path_replacement_and_handles_readonly() {
        for readonly in [false, true] {
            let root = unique_temp_dir("source_handle_delete");
            let source = root.join("source");
            let moved = root.join("renamed-source");
            fs::write(&source, b"copied").unwrap();
            if readonly {
                let mut permissions = fs::metadata(&source).unwrap().permissions();
                permissions.set_readonly(true);
                fs::set_permissions(&source, permissions).unwrap();
            }
            let handle = super::open_source_handle(&source, true, false).unwrap();
            fs::rename(&source, &moved).unwrap();
            fs::write(&source, b"replacement-must-survive").unwrap();
            super::delete_open_source(&handle, &source).unwrap();
            drop(handle);
            assert!(!moved.exists());
            assert_eq!(fs::read(&source).unwrap(), b"replacement-must-survive");
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    #[cfg(windows)]
    fn direct_completion_requires_an_exact_file_entry_and_id() {
        let root = unique_temp_dir("directory_entry_id");
        let destination = root.join("report-📁.txt");
        fs::write(&destination, b"report").unwrap();
        let original = super::file_identity(&destination).unwrap();
        assert_eq!(
            super::directory_entry_identity(&destination).unwrap(),
            original
        );
        // The file system can accept this case variant as a filter. Only
        // the exact returned entry is eligible for the fallback.
        assert!(super::directory_entry_identity(&root.join("REPORT-📁.txt")).is_err());
        fs::rename(&destination, root.join("aside")).unwrap();
        assert!(super::directory_entry_identity(&destination).is_err());
        fs::create_dir(&destination).unwrap();
        assert!(super::directory_entry_identity(&destination).is_err());
        fs::remove_dir(&destination).unwrap();
        fs::write(&destination, b"report").unwrap();
        assert_ne!(
            super::directory_entry_identity(&destination).unwrap(),
            original
        );
        assert!(super::check_direct_copy(&destination, original).is_err());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn inaccessible_missing_and_replaced_staging_have_distinct_diagnostics() {
        let path = Path::new("temporary");
        let expected = super::FileIdentity(8, 7);
        let observe = |result| super::identity_observation(path, expected, result).unwrap_err();
        let denied = observe(Err(std::io::Error::new(
            std::io::ErrorKind::PermissionDenied,
            "access denied (os error 5)",
        )));
        assert!(denied.contains("Cannot check file identity"));
        assert!(denied.contains("os error 5"));
        let missing = observe(Err(std::io::ErrorKind::NotFound.into()));
        assert!(missing.contains("Name missing"));
        let replaced = observe(Ok(super::FileIdentity(8, 10)));
        assert!(replaced.contains("File identity changed"));
    }

    #[test]
    fn a_rename_applied_before_an_error_is_neither_a_conflict_nor_permission_to_replay() {
        use crate::journal::{recover_directory_into, StagingLease};
        let root = unique_temp_dir("lost_reply");
        let destination = root.join("file.txt");
        let stage = staging_path_for(&destination, "lost").unwrap();
        let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        drop(lease.take_staged_file());
        fs::write(&stage, b"wanted").unwrap();
        // A server renamed it, then returned a non-transport error, as a
        // filesystem extension can do after processing the actual rename.
        fs::rename(&stage, &destination).unwrap();
        let refusal = std::io::Error::from_raw_os_error(87);
        let failure =
            super::confirmed_refusal(Some(&mut lease), &destination, &refusal).unwrap_err();
        assert!(failure.is_uncertain_destination(), "{failure}");
        assert!(!failure.retryable());
        assert!(failure.message.contains("os error 87"));
        assert!(failure.message.contains("Name missing"));
        if !super::ids_change_on_rename(&root) {
            assert!(failure.message.contains("Recorded file ID observed"));
        }
        assert!(lease.abort().is_err());
        for _ in 0..2 {
            let mut report = crate::interrupted::Report::default();
            recover_directory_into(&root, &mut report).unwrap();
            assert_eq!(report.review_required, 1);
            assert!(report.removed.is_empty());
            assert_eq!(fs::read(&destination).unwrap(), b"wanted");
            assert!(StagingLease::begin("source", &destination, &stage, false).is_err());
            assert!(!stage.exists());
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn promotion_will_not_retry_or_remove_an_interlopers_file() {
        use crate::journal::{recover_directory, StagingLease};
        let root = unique_temp_dir("replaced_stage");
        let destination = root.join("file.txt");
        let stage = staging_path_for(&destination, "replaced").unwrap();
        let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        drop(lease.take_staged_file());
        fs::write(&destination, b"original").unwrap();
        fs::write(&stage, b"actual").unwrap();
        // Keep the original allocated to prevent file ID reuse.
        let ours = root.join("elsewhere");
        fs::rename(&stage, &ours).unwrap();
        fs::write(&stage, b"stranger").unwrap();
        if !super::ids_change_on_rename(&root) {
            let failure = super::promote_leased_with_policy(
                &stage,
                &destination,
                true,
                &std::sync::atomic::AtomicBool::new(false),
                &Default::default(),
                &mut lease,
                None,
                None,
                |_, _| panic!("retried"),
            )
            .unwrap_err();
            assert!(failure.is_uncertain_destination(), "{failure}");
            assert!(failure.message.contains("File identity changed"));
            assert!(lease.discard().is_err());
            recover_directory(&root).unwrap();
            assert_eq!(fs::read(&destination).unwrap(), b"original");
            assert_eq!(fs::read(&stage).unwrap(), b"stranger");
            assert_eq!(fs::read(&ours).unwrap(), b"actual");
        } else {
            drop(lease);
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn timeout_with_both_names_visible_keeps_backup_and_stage_through_folder_recovery() {
        use crate::journal::{recover_directory_into, FolderRecords};
        let root = unique_temp_dir("folder_timeout");
        let destination = root.join("file.txt");
        let stage = staging_path_for(&destination, "copy").unwrap();
        let records = FolderRecords::new("copy");
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease.take_staged_file());
        fs::write(&stage, b"ours").unwrap();
        fs::write(&destination, b"initial").unwrap();
        let backup = unique_backup_path(&destination).unwrap();
        lease.backup_intent(&backup, &destination).unwrap();
        fs::rename(&destination, &backup).unwrap();
        fs::write(&destination, b"different").unwrap();
        let failure = super::confirmed_refusal(
            Some(&mut lease),
            &destination,
            &std::io::ErrorKind::TimedOut.into(),
        )
        .unwrap_err();
        assert!(failure.is_uncertain_destination());
        assert!(lease.finish().is_err());
        assert!(records.begin("source", &destination, &stage, None).is_err());

        // Unrelated members of the same folder record remain recoverable.
        let other = root.join("other");
        let other_stage = staging_path_for(&other, "copy").unwrap();
        drop(records.begin("other", &other, &other_stage, None).unwrap());
        drop(records);
        let mut report = crate::interrupted::Report::default();
        recover_directory_into(&root, &mut report).unwrap();
        assert_eq!(report.review_required, 1);
        assert_eq!(report.removed, vec![other_stage]);
        assert_eq!(fs::read(&stage).unwrap(), b"ours");
        assert_eq!(fs::read(&destination).unwrap(), b"different");
        assert_eq!(fs::read(&backup).unwrap(), b"initial");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn promote_replace_restores_original_when_staged_rename_fails() {
        let root = unique_temp_dir("restore_original");
        let destination = root.join("item.txt");
        let staged = root.join("missing-staged.txt");
        fs::write(&destination, b"original").unwrap();

        let error = promote_staged_path(&staged, &destination, true)
            .expect_err("missing staged file should fail promotion");

        assert!(error.contains("original destination was restored"));
        assert_eq!(fs::read(&destination).unwrap(), b"original");
        assert_eq!(
            fs::read_dir(&root).unwrap().count(),
            1,
            "backup should not be left behind after successful restore"
        );

        let _ = fs::remove_dir_all(root);
    }

    /// The type of the destination is checked before the bytes are copied. A
    /// folder that takes the name in the meantime (the old file deleted, a
    /// folder created) is somebody's data: Replace must report it, never move
    /// it aside and delete it with everything in it.
    #[test]
    fn replace_keeps_a_folder_that_took_the_destination_name() {
        let root = unique_temp_dir("replace_folder_appeared");
        let destination = root.join("report");
        let staged = root.join(".report.partial");
        fs::write(&staged, b"new file").unwrap();
        fs::create_dir(&destination).unwrap();
        fs::write(destination.join("inside.txt"), b"kept").unwrap();

        let error = promote_staged_path(&staged, &destination, true)
            .expect_err("a folder under the final name is a conflict");

        assert!(
            error.starts_with("CONFLICT: destination exists with a different type:"),
            "unexpected error: {error}"
        );
        assert_eq!(fs::read(destination.join("inside.txt")).unwrap(), b"kept");
        assert_eq!(fs::read(&staged).unwrap(), b"new file");
        let leftovers: Vec<_> = fs::read_dir(&root)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .filter(|name| name.ends_with(".sumafile-replace-backup"))
            .collect();
        assert!(leftovers.is_empty(), "a backup was left: {leftovers:?}");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn remove_file_or_link_refuses_a_folder_and_removes_a_file() {
        let root = unique_temp_dir("remove_file_or_link");
        let folder = root.join("folder");
        fs::create_dir(&folder).unwrap();
        fs::write(folder.join("inside.txt"), b"kept").unwrap();
        let file = root.join("file.txt");
        fs::write(&file, b"x").unwrap();

        remove_file_or_link(&file, "test file").unwrap();
        let error = remove_file_or_link(&folder, "test folder").unwrap_err();

        assert!(!file.exists());
        assert!(error.contains("is a folder"), "unexpected error: {error}");
        assert_eq!(fs::read(folder.join("inside.txt")).unwrap(), b"kept");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn promote_no_replace_preserves_destination_created_before_promotion() {
        let root = unique_temp_dir("no_replace_atomic");
        let destination = root.join("item.txt");
        let staged = root.join(".item.txt.partial");
        fs::write(&staged, b"staged-replacement").unwrap();
        // Destination created immediately before promotion
        fs::write(&destination, b"concurrently-created-destination").unwrap();

        let error = promote_staged_path(&staged, &destination, false)
            .expect_err("existing destination must not be overwritten when replace is false");

        assert!(
            error.starts_with("CONFLICT: destination already exists:"),
            "unexpected error: {error}"
        );
        assert_eq!(
            fs::read(&destination).unwrap(),
            b"concurrently-created-destination"
        );
        assert_eq!(fs::read(&staged).unwrap(), b"staged-replacement");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn delete_verified_source_retains_modified_file() {
        let root = unique_temp_dir("verified_source_modified");
        let source = root.join("source.txt");
        fs::write(&source, b"v1").unwrap();
        let snapshot = capture_source_version_for_path_hashed(&source).unwrap();

        // Modify file with same length so even size-preserving edits are caught
        fs::write(&source, b"v2").unwrap();

        let err = delete_verified_source(&source, &snapshot)
            .expect_err("modified source must not be deleted");
        assert!(err.contains("retained"), "unexpected error: {err}");
        assert_eq!(fs::read(&source).unwrap(), b"v2");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn delete_verified_source_tree_retains_newly_added_file() {
        let root = unique_temp_dir("verified_tree_added_file");
        let src_dir = root.join("folder");
        let nested_dir = src_dir.join("sub");
        fs::create_dir_all(&nested_dir).unwrap();
        let copied_file = nested_dir.join("copied.txt");
        fs::write(&copied_file, b"copied").unwrap();

        let manifest = TreeCopyManifest {
            files: vec![(
                copied_file.clone(),
                capture_source_version_for_path(&copied_file).unwrap(),
            )],
            source_dirs: vec![
                (
                    src_dir.clone(),
                    capture_source_version_for_path(&src_dir).unwrap(),
                ),
                (
                    nested_dir.clone(),
                    capture_source_version_for_path(&nested_dir).unwrap(),
                ),
            ],
        };

        // Another application adds a new file after folder enumeration
        let new_file = nested_dir.join("uncopied.txt");
        fs::write(&new_file, b"must-not-be-lost").unwrap();

        let err = delete_verified_source_tree(&src_dir, &manifest, &[])
            .expect_err("tree with new uncopied file must report partial move");
        assert!(err.contains("retained"), "unexpected error: {err}");
        assert!(!copied_file.exists(), "verified copied file is deleted");
        assert!(new_file.exists(), "new uncopied file must be retained");
        assert_eq!(fs::read(&new_file).unwrap(), b"must-not-be-lost");

        let _ = fs::remove_dir_all(root);
    }

    /// A source directory that stays because a failed or skipped item is
    /// somewhere below it is not reported; one that stays for any other
    /// reason is.
    #[test]
    fn a_retained_directory_is_explained_by_any_failed_item_below_it() {
        let root = unique_temp_dir("explained_dirs");
        let src_dir = root.join("folder");
        let explained = src_dir.join("explained");
        let deep = explained.join("deep");
        let unexplained = src_dir.join("unexplained");
        fs::create_dir_all(&deep).unwrap();
        fs::create_dir_all(&unexplained).unwrap();
        let skipped = deep.join("skipped.txt");
        let added = unexplained.join("added-during-the-move.txt");
        fs::write(&skipped, b"left on purpose").unwrap();
        fs::write(&added, b"nobody reported this one").unwrap();
        let manifest = TreeCopyManifest {
            files: Vec::new(),
            source_dirs: [&src_dir, &explained, &unexplained, &deep]
                .into_iter()
                .map(|dir| (dir.clone(), capture_source_version_for_path(dir).unwrap()))
                .collect(),
        };
        // A path outside the tree explains nothing, whatever it starts with.
        let outside = root.join("folder-elsewhere").join("unexplained").join("x");

        let error = delete_verified_source_tree(&src_dir, &manifest, &[skipped.clone(), outside])
            .expect_err("the directory holding an unreported file is reported");

        assert!(error.contains("unexplained"), "{error}");
        assert!(!error.contains("deep"), "{error}");
        assert_eq!(
            error.matches("Source directory retained [").count(),
            1,
            "{error}"
        );
        assert!(skipped.exists() && added.exists());

        let _ = fs::remove_dir_all(root);
    }

    /// The placeholder for a renamed file must never authorize a deletion.
    #[test]
    fn the_version_of_a_renamed_file_matches_no_file() {
        let root = unique_temp_dir("renamed_version");
        for body in [&b""[..], b"content"] {
            let file = root.join("file");
            fs::write(&file, body).unwrap();
            let error = delete_verified_source(&file, &super::SourceVersion::renamed())
                .expect_err("a renamed file's version deletes nothing");
            assert!(error.contains("retained"), "{error}");
            assert_eq!(fs::read(&file).unwrap(), body);
            assert!(
                super::verify_source_unchanged(&file, &super::SourceVersion::renamed()).is_err()
            );
        }
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn ancestors_stop_at_the_root_and_ignore_paths_outside_it() {
        let root = PathBuf::from("/data/src");
        let paths = [
            root.join("a").join("b").join("file"),
            root.join("a").join("other"),
            PathBuf::from("/data/src-backup/a/file"),
            root.clone(),
        ];
        let ancestors = super::ancestors_within(&root, &paths);
        let mut found: Vec<_> = ancestors.into_iter().collect();
        found.sort();
        assert_eq!(
            found,
            [
                root.as_path(),
                root.join("a").as_path(),
                root.join("a").join("b").as_path(),
                root.join("a").join("b").join("file").as_path(),
                root.join("a").join("other").as_path(),
            ]
        );
    }

    /// The length of a path's file name in the units its file system counts.
    fn name_length(path: &Path) -> usize {
        super::name_units(&path.file_name().unwrap().to_string_lossy())
    }

    /// A partial file's name is the file's own with 35 characters around it,
    /// and its own record's 41: a name of more than about 214 characters
    /// could not be copied, nor replaced, nor written directly.
    #[test]
    fn the_temporary_names_of_a_file_with_a_long_name_fit_in_a_name() {
        let root = unique_temp_dir("long_name");
        // 255 units on Windows; on Linux, 255 bytes in the second name.
        for name in ["n".repeat(251) + ".txt", "é".repeat(125) + ".txt"] {
            let destination = root.join(&name);
            let partial = staging_path_for(&destination, "op").unwrap();
            let mut record = partial.clone().into_os_string();
            record.push(".state");
            let record = PathBuf::from(record);
            let backup = unique_backup_path(&destination).unwrap();

            assert!(name_length(&record) <= 255, "{}", record.display());
            assert!(name_length(&backup) <= 255, "{}", backup.display());
            let partial_name = partial.file_name().unwrap().to_string_lossy().into_owned();
            assert!(partial_name.starts_with('.') && partial_name.ends_with(".sumafile-partial"));
            assert!(backup
                .file_name()
                .unwrap()
                .to_string_lossy()
                .ends_with(".sumafile-replace-backup"));
            for path in [&destination, &partial, &record, &backup] {
                fs::write(path, b"x").unwrap_or_else(|e| panic!("{}: {e}", path.display()));
            }
        }
        let _ = fs::remove_dir_all(root);
    }

    /// On Windows a name is counted in UTF-16 units, but a share served from
    /// a Linux file system (a NAS) takes names of up to 255 bytes: a name of
    /// 80 CJK characters is 240 bytes and fits there, and its partial name of
    /// 275 bytes did not.
    #[test]
    fn temporary_names_fit_in_255_bytes_as_well() {
        let root = unique_temp_dir("long_bytes");
        let destination = root.join("報".repeat(80) + ".txt");
        let partial = staging_path_for(&destination, "op").unwrap();
        let backup = unique_backup_path(&destination).unwrap();
        for path in [&partial, &backup] {
            let name = path.file_name().unwrap().to_string_lossy().into_owned();
            assert!(name.len() <= 255, "{} bytes: {name}", name.len());
        }
        assert!(
            partial.file_name().unwrap().to_string_lossy().len() + ".state".len() <= 255,
            "and the partial file's own record"
        );
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn two_long_names_that_begin_alike_get_partial_files_of_their_own() {
        let root = unique_temp_dir("long_alike");
        let one = staging_path_for(&root.join("b".repeat(240) + "-one.txt"), "op").unwrap();
        let two = staging_path_for(&root.join("b".repeat(240) + "-two.txt"), "op").unwrap();
        assert_ne!(one, two);
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn a_short_name_keeps_the_temporary_names_it_had() {
        let root = unique_temp_dir("short_name");
        let partial = staging_path_for(&root.join("photo.jpg"), "op").unwrap();
        let name = partial.file_name().unwrap().to_string_lossy().into_owned();
        assert!(name.starts_with(".photo.jpg."), "{name}");
        assert_eq!(
            name.len(),
            ".photo.jpg.".len() + 16 + ".sumafile-partial".len()
        );
        let backup = unique_backup_path(&root.join("photo.jpg")).unwrap();
        let name = backup.file_name().unwrap().to_string_lossy().into_owned();
        assert_eq!(
            name,
            format!(
                ".photo.jpg.{}.0.sumafile-replace-backup",
                std::process::id()
            )
        );
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn resumable_staging_path_is_operation_owned() {
        let root = unique_temp_dir("operation_owned");
        let destination = root.join("Album");

        let first = resumable_staging_path_for(&destination, "op-one").unwrap();
        let second = resumable_staging_path_for(&destination, "op-two").unwrap();

        assert_ne!(first, second);
        assert_eq!(first.parent(), Some(root.as_path()));
        assert_eq!(second.parent(), Some(root.as_path()));

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn existing_file_matches_source_rejects_same_size_different_bytes() {
        let root = unique_temp_dir("content_identity");
        let source = root.join("source.txt");
        let partial = root.join("partial.txt");
        fs::write(&source, b"NEW").unwrap();
        fs::write(&partial, b"OLD").unwrap();

        assert!(!existing_file_matches_source(&source, &partial).unwrap());

        fs::write(&partial, b"NEW").unwrap();
        assert!(existing_file_matches_source(&source, &partial).unwrap());

        let _ = fs::remove_dir_all(root);
    }

    /// F01 of the audit of 2026-12-09. A move is tried again, its destination
    /// is found to hold the source, and before the source is deleted a
    /// program saves another file under the source's name. That file was
    /// never copied: it stays.
    #[test]
    fn a_file_saved_over_the_source_after_it_was_compared_is_not_deleted() {
        let dir = unique_temp_dir("moved_already_replaced");
        let source = dir.join("report.docx");
        let destination = dir.join("moved.docx");
        fs::write(&source, b"the first version").unwrap();
        fs::write(&destination, b"the first version").unwrap();

        let version = super::source_already_moved(&source, &destination)
            .unwrap()
            .expect("the destination holds the source");
        assert!(
            version.content_hash.is_some(),
            "the version says what was compared"
        );

        // Saved by replacement, as editors save: to the same length, so that
        // only what the file holds tells the two apart where there is no file ID.
        let saved = dir.join("report.docx.tmp");
        fs::write(&saved, b"the other version").unwrap();
        fs::rename(&saved, &source).unwrap();

        let refused = super::delete_verified_source(&source, &version).unwrap_err();
        assert!(refused.contains("retained"), "{refused}");
        assert_eq!(fs::read(&source).unwrap(), b"the other version");
        assert_eq!(fs::read(&destination).unwrap(), b"the first version");
    }

    #[test]
    fn a_source_that_was_moved_already_is_deleted_by_the_version_that_was_compared() {
        let dir = unique_temp_dir("moved_already_deleted");
        let source = dir.join("a.bin");
        let destination = dir.join("b.bin");
        let bytes: Vec<u8> = (0..300_000u32).map(|index| (index % 251) as u8).collect();
        fs::write(&source, &bytes).unwrap();
        fs::write(&destination, &bytes).unwrap();

        let version = super::source_already_moved(&source, &destination)
            .unwrap()
            .expect("the same bytes");
        super::delete_verified_source(&source, &version).unwrap();
        assert!(!source.exists());
        assert_eq!(fs::read(&destination).unwrap(), bytes);
    }

    #[test]
    fn a_destination_that_holds_something_else_is_not_the_moved_source() {
        let dir = unique_temp_dir("moved_already_other");
        let source = dir.join("a.bin");
        fs::write(&source, b"source bytes").unwrap();
        for other in [&b"SOURCE BYTES"[..], b"shorter", b""] {
            let destination = dir.join("b.bin");
            fs::write(&destination, other).unwrap();
            assert!(super::source_already_moved(&source, &destination)
                .unwrap()
                .is_none());
        }
        // A folder under the name, and a name that is not there.
        let folder = dir.join("folder");
        fs::create_dir(&folder).unwrap();
        assert!(super::source_already_moved(&source, &folder)
            .unwrap()
            .is_none());
        assert!(super::source_already_moved(&source, &dir.join("gone")).is_err());
    }

    /// A retried move deletes its source when the destination counts as
    /// already transferred. By size, or by size and time, a different file
    /// counted, and the source was deleted for a file that was never copied.
    #[cfg(windows)]
    #[test]
    fn a_move_on_a_volume_that_renumbers_files_requires_matching_contents() {
        let root = unique_temp_dir("renumbered-move");
        let src = root.join("src");
        let dst = root.join("dst");
        fs::write(&src, b"original").unwrap();
        fs::write(&dst, b"modified").unwrap();
        let mut version = super::capture_source_version_for_path(&src).unwrap();
        let previous = super::file_id_from_handle(&fs::File::open(&dst).unwrap()).unwrap();
        super::pretend_ids_change_on_rename(true);
        let different = super::guard_published_destination(&dst, previous, &src, &mut version);
        assert!(different
            .unwrap_err()
            .contains("destination contents changed"));
        fs::copy(&src, &dst).unwrap();
        let same = super::guard_published_destination(&dst, previous, &src, &mut version);
        super::pretend_ids_change_on_rename(false);
        let guard = same.unwrap();
        assert!(
            version.content_hash.is_none(),
            "a source with a change time is proven by it at its deletion"
        );
        assert!(fs::OpenOptions::new().write(true).open(&dst).is_err());
        assert!(fs::remove_file(&dst).is_err());
        drop(guard);
        // A source without a change time is hashed again at its deletion.
        let mut timeless = super::capture_source_version_for_path(&src).unwrap();
        timeless.change_time = None;
        super::pretend_ids_change_on_rename(true);
        let guard = super::guard_published_destination(&dst, previous, &src, &mut timeless);
        super::pretend_ids_change_on_rename(false);
        drop(guard.unwrap());
        assert!(timeless.content_hash.is_some());
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_retried_move_counts_a_file_as_transferred_only_when_the_bytes_match() {
        use crate::policy::CheckMode;
        let root = unique_temp_dir("retried_move_match");
        let source = root.join("source.txt");
        let different = root.join("different.txt");
        let same = root.join("same.txt");
        fs::write(&source, b"NEW").unwrap();
        fs::write(&different, b"OLD").unwrap();
        fs::write(&same, b"NEW").unwrap();
        let stamp =
            std::time::SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
        for path in [&source, &different, &same] {
            let file = fs::OpenOptions::new().write(true).open(path).unwrap();
            file.set_times(fs::FileTimes::new().set_modified(stamp))
                .unwrap();
        }

        for mode in [
            CheckMode::SizeOnly,
            CheckMode::SizeAndModTime,
            CheckMode::IgnoreTimes,
            CheckMode::Checksum,
        ] {
            assert!(
                !super::retried_file_already_transferred(&source, &different, mode, true).unwrap(),
                "{mode:?}: a move must not take a different file for its copy"
            );
            assert!(
                super::retried_file_already_transferred(&source, &same, mode, true).unwrap(),
                "{mode:?}: the same bytes are the copy"
            );
        }
        // A copy deletes nothing, so it keeps the chosen mode.
        assert!(super::retried_file_already_transferred(
            &source,
            &different,
            CheckMode::SizeOnly,
            false
        )
        .unwrap());
        assert!(super::retried_file_already_transferred(
            &source,
            &different,
            CheckMode::SizeAndModTime,
            false
        )
        .unwrap());
        assert!(!super::retried_file_already_transferred(
            &source,
            &different,
            CheckMode::Checksum,
            false
        )
        .unwrap());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_failed_volume_or_metadata_read_cannot_create_an_id_only_replacement_record() {
        use super::replacement_look;
        use std::io::ErrorKind;

        let unreadable = || Err(ErrorKind::PermissionDenied.into());
        let unknown = replacement_look(Err(ErrorKind::TimedOut.into()), unreadable);
        assert_eq!(unknown.unwrap_err().kind(), ErrorKind::TimedOut);
        let fat = replacement_look(Ok(true), unreadable);
        assert_eq!(fat.unwrap_err().kind(), ErrorKind::PermissionDenied);
        assert_eq!(
            replacement_look(Ok(false), || unreachable!()).unwrap(),
            None
        );
    }

    #[test]
    fn fat_and_exfat_are_the_file_systems_without_lasting_file_ids() {
        for name in ["FAT", "FAT32", "exFAT", "fat32", "EXFAT"] {
            assert!(super::is_fat_family(name), "{name}");
        }
        for name in ["NTFS", "ReFS", "UDF", "CDFS", "", "NFS"] {
            assert!(!super::is_fat_family(name), "{name}");
        }
    }

    #[test]
    fn a_recorded_file_is_recognised_and_another_file_is_not() {
        let root = unique_temp_dir("recorded_file");
        let recorded = root.join("recorded");
        let other = root.join("other");
        fs::write(&recorded, b"x").unwrap();
        fs::write(&other, b"x").unwrap();
        let identity = super::file_identity(&recorded).unwrap();

        assert!(super::is_recorded_file(&recorded, &identity));
        assert!(!super::is_recorded_file(&other, &identity));
        assert!(!super::is_recorded_file(&root.join("missing"), &identity));
        // A rename keeps the identity: the file is still the recorded one.
        let renamed = root.join("renamed");
        fs::rename(&recorded, &renamed).unwrap();
        assert!(super::is_recorded_file(&renamed, &identity));
        fs::remove_dir_all(root).unwrap();
    }

    /// Version 1.1.5 recorded a file's identity as its 32-bit volume serial
    /// and 64-bit file index; this version records the 64-bit serial and the
    /// 128-bit ID. A record 1.1.5 left must still name its file, or recovery
    /// keeps a partial file it should remove. The test above passes without
    /// the fallback: it records the new form only.
    #[cfg(windows)]
    #[test]
    fn a_file_recorded_by_115_is_recognised() {
        let root = unique_temp_dir("recorded_by_115");
        let recorded = root.join("recorded");
        let other = root.join("other");
        fs::write(&recorded, b"x").unwrap();
        fs::write(&other, b"x").unwrap();
        let old_form =
            super::legacy_file_id_from_handle(&fs::File::open(&recorded).unwrap()).unwrap();
        assert_ne!(
            Some(&old_form),
            super::file_identity(&recorded).ok().as_ref()
        );

        assert!(super::is_recorded_file(&recorded, &old_form));
        assert!(!super::is_recorded_file(&other, &old_form));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn existing_file_check_modes_do_what_their_names_say() {
        use crate::policy::CheckMode;
        let root = unique_temp_dir("check_modes");
        let source = root.join("source.txt");
        let other = root.join("other.txt");
        fs::write(&source, b"NEW").unwrap();
        fs::write(&other, b"OLD").unwrap();
        let stamp =
            std::time::SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
        for path in [&source, &other] {
            let file = fs::OpenOptions::new().write(true).open(path).unwrap();
            file.set_times(fs::FileTimes::new().set_modified(stamp))
                .unwrap();
        }
        // Same size and time, different bytes.
        assert!(super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::SizeOnly
        )
        .unwrap());
        assert!(super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::SizeAndModTime
        )
        .unwrap());
        assert!(!super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::IgnoreTimes
        )
        .unwrap());
        assert!(!super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::Checksum
        )
        .unwrap());
        // Same bytes, different time.
        fs::write(&other, b"NEW").unwrap();
        assert!(!super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::SizeAndModTime
        )
        .unwrap());
        assert!(super::existing_file_matches_source_with_mode(
            &source,
            &other,
            CheckMode::IgnoreTimes
        )
        .unwrap());
        let _ = fs::remove_dir_all(root);
    }

    fn fingerprint(bytes: &[u8]) -> Option<[u8; 32]> {
        let mut hasher = ContentHasher::new();
        hasher.update(bytes);
        Some(hasher.finish())
    }

    /// A file of three blocks that end at 1000, 3000 and 3500, with their
    /// fingerprints.
    fn file_of_blocks(root: &Path) -> (PathBuf, Vec<u8>, Vec<crate::resume::Block>) {
        let bytes: Vec<u8> = (0..3500u32).map(|at| (at % 251) as u8).collect();
        let path = root.join("blocks.bin");
        fs::write(&path, &bytes).unwrap();
        let blocks = [(0, 1000), (1000, 3000), (3000, 3500)]
            .into_iter()
            .map(|(start, end)| crate::resume::Block {
                end: end as u64,
                hash: fingerprint(&bytes[start..end]),
            })
            .collect();
        (path, bytes, blocks)
    }

    #[test]
    fn blocks_are_verified_by_their_fingerprints() {
        let root = crate::test_folder().join(crate::ids::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        let (path, mut bytes, mut blocks) = file_of_blocks(&root);

        let whole = verify_blocks(&path, &blocks, 0).unwrap();
        assert_eq!((whole.good, whole.differs), (3500, false));
        // From a block's start on, and from the middle of a block: that
        // block is read from its start.
        assert_eq!(verify_blocks(&path, &blocks, 1000).unwrap().good, 3500);
        assert_eq!(verify_blocks(&path, &blocks, 1700).unwrap().good, 3500);
        // Nothing is left to look at.
        let none = verify_blocks(&path, &blocks, 3500).unwrap();
        assert_eq!((none.good, none.differs), (3500, false));

        // A byte of the second block is another one.
        bytes[2000] ^= 0xff;
        fs::write(&path, &bytes).unwrap();
        let damaged = verify_blocks(&path, &blocks, 0).unwrap();
        assert_eq!((damaged.good, damaged.differs), (1000, true));
        let from_it = verify_blocks(&path, &blocks, 1000).unwrap();
        assert_eq!((from_it.good, from_it.differs), (1000, true));
        bytes[2000] ^= 0xff;

        // A file that ends before its last block does.
        fs::write(&path, &bytes[..3200]).unwrap();
        let short = verify_blocks(&path, &blocks, 0).unwrap();
        assert_eq!((short.good, short.differs), (3000, true));
        fs::write(&path, &bytes).unwrap();

        // A block without a fingerprint cannot be compared: the answer
        // ends before it, and says nothing differs.
        blocks[1].hash = None;
        let unknown = verify_blocks(&path, &blocks, 0).unwrap();
        assert_eq!((unknown.good, unknown.differs), (1000, false));
        fs::remove_dir_all(root).unwrap();
    }

    /// Past the Windows cache a file is read from a sector boundary in whole
    /// sectors. A block rarely begins on one.
    #[test]
    fn blocks_are_read_past_the_cache_where_the_drive_gives_such_a_handle() {
        let root = crate::test_folder().join(crate::ids::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        crate::direct_io::seam::allow_under(&root);
        let bytes: Vec<u8> = (0..20_000u32).map(|at| (at % 241) as u8).collect();
        let path = root.join("blocks.bin");
        fs::write(&path, &bytes).unwrap();
        let blocks: Vec<crate::resume::Block> = [(0, 5000), (5000, 13_000), (13_000, 20_000)]
            .into_iter()
            .map(|(start, end)| crate::resume::Block {
                end: end as u64,
                hash: fingerprint(&bytes[start..end]),
            })
            .collect();

        for from in [0, 5000, 13_000] {
            let read = verify_blocks(&path, &blocks, from).unwrap();
            assert_eq!(
                (read.good, read.differs, read.read_back),
                (20_000, false, ReadBack::FromDisk),
                "from {from}"
            );
        }
        let mut damaged = bytes.clone();
        damaged[13_500] ^= 1;
        fs::write(&path, &damaged).unwrap();
        let read = verify_blocks(&path, &blocks, 5000).unwrap();
        assert_eq!((read.good, read.differs), (13_000, true));
        fs::remove_dir_all(root).unwrap();
    }
}
