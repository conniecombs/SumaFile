use crate::models::FileEntry;
use chrono::{DateTime, Local};
use std::fs;
use std::path::{Path, PathBuf};

pub fn dirs_home() -> Result<String, String> {
    std::env::var("HOME")
        .or_else(|_| std::env::var("USERPROFILE"))
        .map_err(|_| "Could not determine home directory".to_string())
}

pub fn format_system_time(time: std::time::SystemTime) -> String {
    let datetime: DateTime<Local> = time.into();
    datetime.format("%Y-%m-%d %H:%M").to_string()
}

fn format_modified(meta: &fs::Metadata) -> String {
    meta.modified()
        .map(format_system_time)
        .unwrap_or_else(|_| String::from("-"))
}

pub fn name_looks_hidden(name: &str) -> bool {
    name.starts_with('.') && name != "." && name != ".."
}

pub fn hidden_system_from_attrs(name: &str, attrs: u32) -> (bool, bool) {
    const FILE_ATTRIBUTE_HIDDEN: u32 = 0x0000_0002;
    const FILE_ATTRIBUTE_SYSTEM: u32 = 0x0000_0004;
    let hidden = (attrs & FILE_ATTRIBUTE_HIDDEN) != 0 || name_looks_hidden(name);
    let system = (attrs & FILE_ATTRIBUTE_SYSTEM) != 0;
    (hidden, system)
}

pub fn hidden_system_from_metadata(name: &str, meta: &fs::Metadata) -> (bool, bool) {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        hidden_system_from_attrs(name, meta.file_attributes())
    }
    #[cfg(not(windows))]
    {
        let _ = meta;
        (name_looks_hidden(name), false)
    }
}

/// What an entry builder knows about a link: its target as written and the
/// two link fields.
#[derive(Default)]
struct LinkRead {
    target: Option<String>,
    kind: Option<String>,
    state: Option<String>,
}

/// Reads the target of a link and its kind and state, as the listing does;
/// nothing for an entry that is not a link.
fn read_link_facts(path: &Path, is_symlink: bool) -> LinkRead {
    if !is_symlink {
        return LinkRead::default();
    }
    let target = fs::read_link(path).ok();
    let in_network_folder = path.parent().is_some_and(is_network_path);
    let (kind, state) = crate::links::link_fields_of(
        path,
        target.as_deref(),
        in_network_folder,
        &mut crate::links::DriveLooks::new(),
    );
    LinkRead {
        target: target.map(|t| t.to_string_lossy().to_string()),
        kind,
        state,
    }
}

fn build_file_entry(
    path: &Path,
    is_dir: bool,
    is_symlink: bool,
    size: u64,
    modified: String,
    link: LinkRead,
    meta: Option<&fs::Metadata>,
) -> Option<FileEntry> {
    let name = path.file_name()?.to_string_lossy().to_string();
    let file_path = path.to_string_lossy().to_string();
    let extension = if is_dir {
        String::new()
    } else {
        path.extension()
            .map(|e| e.to_string_lossy().to_string())
            .unwrap_or_default()
    };
    let (is_hidden, is_system) = meta
        .map(|metadata| hidden_system_from_metadata(&name, metadata))
        .unwrap_or_else(|| (name_looks_hidden(&name), false));
    let time_or_empty = |time: std::io::Result<std::time::SystemTime>| {
        time.map(format_system_time).unwrap_or_default()
    };
    let created = meta.map_or_else(String::new, |metadata| time_or_empty(metadata.created()));
    let accessed = meta.map_or_else(String::new, |metadata| time_or_empty(metadata.accessed()));
    let attributes = meta.map_or_else(String::new, attribute_letters_of);

    Some(FileEntry {
        name,
        path: file_path,
        is_dir,
        is_symlink,
        is_hidden,
        is_system,
        size,
        modified,
        extension,
        permissions: None,
        symlink_target: link.target,
        git_status: None,
        created,
        accessed,
        attributes,
        link_kind: link.kind,
        link_state: link.state,
    })
}

/// What a change record of the folder watcher says about an entry: the
/// values `ReadDirectoryChangesExW` reports with each change, so the entry
/// need not be opened to learn them.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WatchedEntryFacts {
    /// The `dwFileAttributes` value.
    pub attributes: u32,
    pub size: u64,
    pub modified: Option<std::time::SystemTime>,
    pub created: Option<std::time::SystemTime>,
    pub accessed: Option<std::time::SystemTime>,
}

/// The entry [`get_file_entry`] would build for `path`, from the facts a
/// change record carries. `None` for a reparse point (a symlink, a junction,
/// a cloud placeholder): what it points to is not in the record, so the
/// caller reads the entry itself.
pub fn file_entry_from_watched_facts(path: &Path, facts: &WatchedEntryFacts) -> Option<FileEntry> {
    const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x0000_0010;
    const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0000_0400;
    if facts.attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return None;
    }

    let name = path.file_name()?.to_string_lossy().to_string();
    let is_dir = facts.attributes & FILE_ATTRIBUTE_DIRECTORY != 0;
    let extension = if is_dir {
        String::new()
    } else {
        path.extension()
            .map(|e| e.to_string_lossy().to_string())
            .unwrap_or_default()
    };
    let (is_hidden, is_system) = hidden_system_from_attrs(&name, facts.attributes);
    let time_or_empty =
        |time: Option<std::time::SystemTime>| time.map(format_system_time).unwrap_or_default();
    Some(FileEntry {
        name,
        path: path.to_string_lossy().to_string(),
        is_dir,
        is_symlink: false,
        is_hidden,
        is_system,
        // A folder has no size of its own, as in an enumeration.
        size: if is_dir { 0 } else { facts.size },
        modified: facts
            .modified
            .map(format_system_time)
            .unwrap_or_else(|| String::from("-")),
        extension,
        permissions: None,
        symlink_target: None,
        git_status: None,
        created: time_or_empty(facts.created),
        accessed: time_or_empty(facts.accessed),
        attributes: crate::file_attributes::attribute_letters(facts.attributes),
        link_kind: None,
        link_state: None,
    })
}

/// Explorer's attribute letters for `meta`: the Windows attributes, or `R`
/// for a read-only file elsewhere.
fn attribute_letters_of(meta: &fs::Metadata) -> String {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        crate::file_attributes::attribute_letters(meta.file_attributes())
    }
    #[cfg(not(windows))]
    {
        if meta.permissions().readonly() {
            "R".to_string()
        } else {
            String::new()
        }
    }
}

/// Build a `FileEntry` from a path. Uses a single `symlink_metadata` call for
/// normal files/dirs. Only follows / `read_link`s when the node is a symlink.
pub fn get_file_entry(path: &PathBuf) -> Option<FileEntry> {
    let symlink_meta = fs::symlink_metadata(path).ok()?;
    let is_symlink = symlink_meta.file_type().is_symlink();

    // Properties / single-item info: follow symlink targets so size/type match
    // what users open. Listing uses DirEntry / FindFirstFile and never follows.
    let (is_dir, size, modified) = if is_symlink {
        match fs::metadata(path) {
            Ok(followed) => (
                followed.is_dir(),
                followed.len(),
                format_modified(&followed),
            ),
            Err(_) => (
                symlink_meta.is_dir(),
                symlink_meta.len(),
                format_modified(&symlink_meta),
            ),
        }
    } else {
        (
            symlink_meta.is_dir(),
            symlink_meta.len(),
            format_modified(&symlink_meta),
        )
    };

    build_file_entry(
        path,
        is_dir,
        is_symlink,
        size,
        modified,
        read_link_facts(path, is_symlink),
        Some(&symlink_meta),
    )
}

/// Whether a link (a symlink or a junction) is a folder's, by the link's own
/// type and not by its target. On Windows a folder link carries the
/// directory attribute, but `FileType::is_dir` is false for every link: a
/// folder link taken for a file's was removed with `remove_file` (access
/// denied), listed as a file, and recreated as a file link. A POSIX link is
/// removed as a file whatever it points to.
pub fn link_is_dir(file_type: &fs::FileType) -> bool {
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

/// Build a `FileEntry` from a `DirEntry` without re-opening the path for normal
/// files. `DirEntry::metadata()` reuses find-data on Windows; we only
/// `read_link` (never full follow-stat) when the entry is a symlink/reparse.
pub fn get_file_entry_from_dir_entry(entry: &fs::DirEntry) -> Option<FileEntry> {
    let path = entry.path();
    let file_type = entry.file_type().ok()?;
    let is_symlink = file_type.is_symlink();

    // Prefer DirEntry metadata (cheap / cached from enumeration).
    let meta = entry.metadata().ok()?;
    let is_dir = if is_symlink {
        // Symlink file_type is not a dir; directory symlinks still carry the
        // directory attribute on the reparse metadata on Windows.
        meta.is_dir() || file_type.is_dir() || link_is_dir(&file_type)
    } else {
        file_type.is_dir() || meta.is_dir()
    };

    build_file_entry(
        &path,
        is_dir,
        is_symlink,
        meta.len(),
        format_modified(&meta),
        read_link_facts(&path, is_symlink),
        Some(&meta),
    )
}

/// True for UNC paths (`\\server\share`), mapped network drive letters, and
/// virtual file systems that report themselves as fixed disks.
pub fn is_network_path(path: &Path) -> bool {
    let raw = path.to_string_lossy();
    let trimmed = raw.trim();
    let effective = if let Some(verbatim) = trimmed
        .strip_prefix("\\\\?\\")
        .or_else(|| trimmed.strip_prefix("\\\\.\\"))
    {
        if verbatim.get(..4).is_some_and(|prefix| {
            prefix.eq_ignore_ascii_case("UNC\\") || prefix.eq_ignore_ascii_case("UNC/")
        }) {
            return true;
        }
        verbatim
    } else if trimmed.starts_with("\\\\") || trimmed.starts_with("//") {
        return true;
    } else {
        trimmed
    };

    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::GetDriveTypeW;
        use windows_sys::Win32::System::WindowsProgramming::DRIVE_REMOTE;

        let bytes = effective.as_bytes();
        if bytes.len() >= 2 && bytes[1] == b':' {
            let letter = bytes[0].to_ascii_uppercase() as char;
            if letter.is_ascii_alphabetic() {
                let root = format!("{letter}:\\");
                let wide: Vec<u16> = std::ffi::OsStr::new(&root)
                    .encode_wide()
                    .chain(std::iter::once(0))
                    .collect();
                let drive_type = unsafe { GetDriveTypeW(wide.as_ptr()) };
                return drive_type == DRIVE_REMOTE
                    || windows_volume_file_system(&wide)
                        .as_deref()
                        .is_some_and(is_remote_like_file_system);
            }
        }
    }

    let _ = effective;
    false
}

/// What names the volume `path` is on, for telling whether two paths are on
/// one volume. A drive letter is the volume it shows: a letter given to a
/// folder with `subst` is that folder's volume, a mapped drive is the share
/// it connects to, and two letters of one volume give one name. A share path
/// names its share. `None` when the volume cannot be told. What a letter
/// stands for is kept for a minute.
///
/// A folder where another volume is mounted is not told apart from the
/// volume it is in.
#[cfg(windows)]
pub fn volume_identity(path: &Path) -> Option<String> {
    volume_identity_at(path, 0)
}

/// Elsewhere than on Windows a path's volume is not looked up.
#[cfg(not(windows))]
pub fn volume_identity(_path: &Path) -> Option<String> {
    None
}

#[cfg(windows)]
fn volume_identity_at(path: &Path, depth: usize) -> Option<String> {
    use std::path::{Component, Prefix};
    let Some(Component::Prefix(prefix)) = path.components().next() else {
        return None;
    };
    match prefix.kind() {
        Prefix::Disk(letter) | Prefix::VerbatimDisk(letter) => drive_identity(letter, depth),
        Prefix::UNC(server, share) | Prefix::VerbatimUNC(server, share) => Some(
            format!(
                r"\\{}\{}",
                server.to_string_lossy(),
                share.to_string_lossy()
            )
            .to_lowercase(),
        ),
        _ => None,
    }
}

#[cfg(windows)]
fn drive_identity(letter: u8, depth: usize) -> Option<String> {
    use std::sync::Mutex;
    use std::time::{Duration, Instant};
    static KNOWN: Mutex<Vec<(u8, Instant, Option<String>)>> = Mutex::new(Vec::new());
    const KEPT: Duration = Duration::from_secs(60);

    let letter = letter.to_ascii_uppercase();
    if !letter.is_ascii_uppercase() {
        return None;
    }
    if let Some((_, _, known)) = KNOWN
        .lock()
        .ok()?
        .iter()
        .find(|(known, at, _)| *known == letter && at.elapsed() < KEPT)
    {
        return known.clone();
    }
    let found = resolve_drive(letter, depth);
    if let Ok(mut known) = KNOWN.lock() {
        known.retain(|(known, _, _)| *known != letter);
        known.push((letter, Instant::now(), found.clone()));
    }
    found
}

#[cfg(windows)]
fn resolve_drive(letter: u8, depth: usize) -> Option<String> {
    use windows_sys::Win32::Storage::FileSystem::{
        GetVolumeNameForVolumeMountPointW, QueryDosDeviceW,
    };
    let text = |buffer: &[u16]| {
        let end = buffer
            .iter()
            .position(|&unit| unit == 0)
            .unwrap_or(buffer.len());
        String::from_utf16_lossy(&buffer[..end])
    };
    let drive = format!("{}:", letter as char);

    // A letter given to a folder with `subst` names that folder.
    let device: Vec<u16> = drive.encode_utf16().chain([0]).collect();
    let mut target = vec![0u16; 1024];
    let written =
        unsafe { QueryDosDeviceW(device.as_ptr(), target.as_mut_ptr(), target.len() as u32) };
    if written > 0 {
        if let Some(folder) = text(&target).strip_prefix(r"\??\") {
            if depth >= 4 {
                return None;
            }
            let folder = match folder.strip_prefix(r"UNC\") {
                Some(share) => format!(r"\\{share}"),
                None => folder.to_string(),
            };
            return volume_identity_at(Path::new(&folder), depth + 1);
        }
    }
    // A mapped drive names its share.
    if let Some(remote) = crate::drives::mapped_network_remote_path(&drive) {
        return volume_identity_at(Path::new(&remote), depth + 1);
    }
    // Any other letter names its volume, which other letters can show too.
    let root: Vec<u16> = format!("{drive}\\").encode_utf16().chain([0]).collect();
    let mut name = vec![0u16; 64];
    let ok = unsafe {
        GetVolumeNameForVolumeMountPointW(root.as_ptr(), name.as_mut_ptr(), name.len() as u32)
    };
    (ok != 0)
        .then(|| text(&name).to_lowercase())
        .filter(|name| !name.is_empty())
}

/// True only for a drive letter that Windows reports as a fixed disk and whose
/// filesystem is not a virtual/cloud mount. UNC paths, removable, remote and
/// unknown volumes are false, so callers fall back to sequential I/O.
pub fn is_local_fixed_volume(path: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::GetDriveTypeW;
        use windows_sys::Win32::System::WindowsProgramming::DRIVE_FIXED;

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
        if drive_type != DRIVE_FIXED {
            return false;
        }
        !windows_volume_file_system(&wide)
            .as_deref()
            .is_some_and(is_remote_like_file_system)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        false
    }
}

/// What the volume a path lies on says about itself.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct VolumeFacts {
    /// The name of its file system, as Windows gives it: "NTFS", "FAT32",
    /// "exFAT". `None` when the volume does not answer.
    pub file_system: Option<String>,
    /// The bytes the caller may still write there, which a quota can make
    /// fewer than the volume has free. `None` when the volume does not
    /// answer.
    pub free_bytes: Option<u64>,
}

/// Asks the volume that holds `path`, which is a folder that exists or one
/// that is to be created: the nearest folder above it that exists is asked.
/// Elsewhere than on Windows nothing is known.
pub fn volume_facts(path: &Path) -> VolumeFacts {
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{GetDiskFreeSpaceExW, GetVolumePathNameW};

        let Some(folder) = path.ancestors().find(|folder| folder.is_dir()) else {
            return VolumeFacts::default();
        };
        let wide: Vec<u16> = folder.as_os_str().encode_wide().chain([0]).collect();
        let mut free = 0u64;
        // SAFETY: `wide` is nul-terminated and outlives the call; `free`
        // is a valid place for the answer, and the other two are not asked.
        let free_bytes = (unsafe {
            GetDiskFreeSpaceExW(
                wide.as_ptr(),
                &mut free,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        } != 0)
            .then_some(free);
        // The root of the volume: a drive's, a share's, or the folder
        // another volume is mounted in.
        let mut root = vec![0u16; wide.len().max(260) + 2];
        // SAFETY: as above; `root` is as long as the call is told.
        let file_system =
            (unsafe { GetVolumePathNameW(wide.as_ptr(), root.as_mut_ptr(), root.len() as u32) }
                != 0)
                .then(|| windows_volume_file_system(&root))
                .flatten();
        VolumeFacts {
            file_system,
            free_bytes,
        }
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        VolumeFacts::default()
    }
}

#[cfg(windows)]
fn windows_volume_file_system(wide_root: &[u16]) -> Option<String> {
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
    crate::drives::file_system_is_remote_like(file_system)
}

/// Forwards to the one process-wide counter in `sumafile_transfer::ids`, so
/// transfer ids and every other operation id never collide.
pub fn generate_operation_id() -> String {
    sumafile_transfer::ids::generate_transfer_operation_id()
}

/// Validate a path that must exist while preserving the exact path supplied.
///
/// Some Windows filesystem targets can be opened and listed normally but fail
/// `canonicalize()` with OS error 1005. File-browser operations should keep the
/// supplied path intact instead of resolving it first.
pub fn validate_existing_path_no_resolve(path: &str) -> Result<PathBuf, String> {
    let path_buf = PathBuf::from(path);
    fs::metadata(&path_buf)
        .map_err(|e| format!("Path does not exist or is not accessible: {path} ({e})"))?;
    Ok(path_buf)
}

pub(crate) fn resolve_readable_path(
    path: &str,
) -> Result<crate::archive::MaterializedSource, String> {
    if crate::archive::is_archive_virtual_path(path) {
        return crate::archive::materialize_archive_entry_to_temp(path);
    }

    Ok(crate::archive::MaterializedSource::local(
        validate_existing_path_no_resolve(path)?,
    ))
}

pub(crate) fn hex_encode(bytes: impl AsRef<[u8]>) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let bytes = bytes.as_ref();
    let mut output = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        output.push(HEX[(byte >> 4) as usize] as char);
        output.push(HEX[(byte & 0x0f) as usize] as char);
    }
    output
}

/// Validate a path that must exist **without following symlinks** (lstat).
///
/// Use this whenever the operation must
/// act on the symlink itself rather than its target — e.g. delete, rename,
/// move, or `get_entry_info`.  Canonicalising the path first would silently
/// redirect all of those operations to the symlink target, which:
///   • causes `remove_dir_all` to wipe the target directory contents instead
///     of unlinking the shortcut;
///   • causes `rename`/`rename` to move the target instead of the symlink;
///   • causes `get_file_entry` to report `is_symlink = false` because it
///     never sees the symlink node.
pub fn validate_path_no_follow(path: &str) -> Result<PathBuf, String> {
    let path_buf = PathBuf::from(path);
    // symlink_metadata (lstat) succeeds for both regular files *and* symlinks,
    // but does not resolve the link — so the returned PathBuf still points to
    // the symlink itself.
    fs::symlink_metadata(&path_buf).map_err(|_| format!("Path does not exist: {path}"))?;
    Ok(path_buf)
}

/// Validate a single Windows file/directory name.
pub fn validate_name(name: &str) -> Result<(), String> {
    if name.is_empty() || name.trim().is_empty() {
        return Err("Name cannot be empty".to_string());
    }

    if name == "." || name == ".." {
        return Err("Invalid name".to_string());
    }

    if name.ends_with(' ') || name.ends_with('.') {
        return Err("Invalid name: cannot end with a space or period".to_string());
    }

    if name.chars().any(is_windows_invalid_name_character) {
        return Err(
            "Invalid name: cannot contain Windows reserved characters or control characters"
                .to_string(),
        );
    }

    if is_windows_reserved_device_name(name) {
        return Err("Invalid name: reserved Windows device name".to_string());
    }

    Ok(())
}

fn is_windows_invalid_name_character(ch: char) -> bool {
    ch.is_control() || matches!(ch, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
}

use sumafile_transfer::paths::is_windows_reserved_device_name;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SymlinkTargetKind {
    File,
    Directory,
}

fn symlink_target_classification_path(source_path: &Path, link_target: &Path) -> PathBuf {
    if link_target.is_absolute() {
        link_target.to_path_buf()
    } else {
        source_path.parent().map_or_else(
            || link_target.to_path_buf(),
            |parent| parent.join(link_target),
        )
    }
}

fn classify_symlink_target(
    source_path: &Path,
    link_target: &Path,
) -> Result<SymlinkTargetKind, String> {
    let classification_path = symlink_target_classification_path(source_path, link_target);
    if let Ok(metadata) = fs::metadata(&classification_path) {
        return Ok(if metadata.is_dir() {
            SymlinkTargetKind::Directory
        } else {
            SymlinkTargetKind::File
        });
    }

    // The target is not there (a dangling link): the link's own type says.
    let source_metadata =
        fs::symlink_metadata(source_path).map_err(|e| format!("Failed to stat symlink: {e}"))?;
    Ok(if link_is_dir(&source_metadata.file_type()) {
        SymlinkTargetKind::Directory
    } else {
        SymlinkTargetKind::File
    })
}

#[cfg(windows)]
#[path = "copy_junction.rs"]
mod copy_junction;

/// Makes `dst_path` again as the link `source_path` is: a junction as a
/// junction, pointing where the source points, and a symbolic link as a
/// symbolic link. A drive mounted into a folder is not made again, and no
/// junction is made on a network share.
pub fn recreate_symlink(source_path: &Path, dst_path: &Path) -> Result<(), String> {
    use crate::links::LinkKind;
    let kind = crate::links::link_kind_of(source_path);
    match kind {
        Some(LinkKind::MountPoint) => {
            return Err(crate::links::MOUNTED_DRIVE_NOT_COPIED.to_string());
        }
        Some(LinkKind::Junction) => {
            if let Some(refusal) = crate::links::junction_refusal(dst_path) {
                return Err(refusal.to_string());
            }
        }
        _ => {}
    }
    if let Some(parent) = dst_path.parent() {
        sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::CreateDir, parent);
        fs::create_dir_all(parent)
            .map_err(|e| format!("Failed to create parent directory: {e}"))?;
    }

    match fs::symlink_metadata(dst_path) {
        Ok(_) => {
            return Err(format!(
                "CONFLICT: destination already exists: {}",
                dst_path.to_string_lossy()
            ));
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(format!("Failed to stat destination: {e}")),
    }

    #[cfg(windows)]
    if kind == Some(LinkKind::Junction)
        && copy_junction::copy_if_junction(source_path, dst_path)
            .map_err(|e| format!("Could not preserve link [{}]: {e}", source_path.display()))?
    {
        return Ok(());
    }
    let link_target =
        fs::read_link(source_path).map_err(|e| format!("Failed to read symlink target: {e}"))?;
    let target_kind = classify_symlink_target(source_path, &link_target)?;
    sumafile_transfer::ops::crash_point(sumafile_transfer::ops::Op::Open, dst_path);
    let result = match target_kind {
        #[cfg(not(windows))]
        _ => std::os::unix::fs::symlink(&link_target, dst_path),
        #[cfg(windows)]
        SymlinkTargetKind::Directory => std::os::windows::fs::symlink_dir(&link_target, dst_path),
        // crash-point: the one above the match covers each of its arms.
        #[cfg(windows)]
        SymlinkTargetKind::File => std::os::windows::fs::symlink_file(&link_target, dst_path),
    };

    result.map_err(|e| {
        if e.kind() == std::io::ErrorKind::AlreadyExists {
            format!(
                "CONFLICT: destination already exists: {}",
                dst_path.to_string_lossy()
            )
        } else if target_kind == SymlinkTargetKind::Directory {
            format!("Failed to create directory symlink: {e}")
        } else {
            format!("Failed to create file symlink: {e}")
        }
    })
}

fn should_cancel(
    cancel: &std::sync::atomic::AtomicBool,
    generation: Option<(&std::sync::atomic::AtomicU64, u64)>,
) -> bool {
    use std::sync::atomic::Ordering;

    cancel.load(Ordering::Relaxed)
        || generation.is_some_and(|(current, expected)| current.load(Ordering::Relaxed) != expected)
}

/// Count direct children under `path`, excluding the root directory itself.
/// Returns `None` if cancelled or superseded by a newer count request.
pub fn count_directory_entries(
    path: &Path,
    cancel: &std::sync::atomic::AtomicBool,
    generation: Option<(&std::sync::atomic::AtomicU64, u64)>,
) -> Option<u64> {
    let entries = std::fs::read_dir(path).ok()?;
    let mut count = 0u64;
    for entry in entries {
        if should_cancel(cancel, generation) {
            return None;
        }
        if entry.is_ok() {
            count += 1;
        }
    }
    Some(count)
}

/// The extension that says what kind of file this is, in lower case.
///
/// `Path::extension` gives none for a dotfile: `.gitignore` is all name. For
/// deciding how to read a file, the text after that leading dot is the
/// extension (`gitignore`, `env`, `npmrc`), so such a file is recognized as
/// the text it is. A dotfile with a further dot keeps its last extension
/// (`.env.local` gives `local`, `.eslintrc.json` gives `json`).
pub fn effective_extension(path: &Path) -> String {
    if let Some(extension) = path.extension() {
        return extension.to_string_lossy().to_lowercase();
    }
    path.file_name()
        .and_then(|name| name.to_str())
        .and_then(|name| name.strip_prefix('.'))
        .filter(|rest| !rest.is_empty() && !rest.contains('.'))
        .map(str::to_lowercase)
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    /// A folder junction in `dir`, named `link`, to `dir/target`.
    #[cfg(windows)]
    fn junction(dir: &std::path::Path) -> std::path::PathBuf {
        let target = dir.join("target");
        std::fs::create_dir_all(&target).unwrap();
        let link = dir.join("link");
        let status = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&link)
            .arg(&target)
            .output()
            .expect("run mklink");
        assert!(
            status.status.success(),
            "{}",
            String::from_utf8_lossy(&status.stderr)
        );
        link
    }

    #[cfg(windows)]
    fn scratch(label: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-utils-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// A copied junction is a junction again, pointing where the first one
    /// points: as a folder symbolic link it would need Developer Mode.
    #[cfg(windows)]
    #[test]
    fn recreate_symlink_makes_a_junction_from_a_junction() {
        let dir = scratch("junction-recreated");
        let link = junction(&dir);
        let copy = dir.join("copy");
        super::recreate_symlink(&link, &copy).unwrap();
        let kind = crate::links::link_kind_of(&copy);
        let copied_target = std::fs::read_link(&copy).map(|t| crate::links::plain_target(&t));
        let first_target = std::fs::read_link(&link).map(|t| crate::links::plain_target(&t));
        let _ = std::fs::remove_dir(&copy);
        let _ = std::fs::remove_dir(&link);
        let target_kept = dir.join("target").is_dir();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(kind, Some(crate::links::LinkKind::Junction));
        assert_eq!(copied_target.unwrap(), first_target.unwrap());
        assert!(target_kept);
    }

    /// An entry that is not a link says nothing about links on the wire.
    #[test]
    fn a_plain_entry_has_no_link_fields_in_json() {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-utils-plain-json-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("plain.txt");
        std::fs::write(&file, b"x").unwrap();
        let entry = super::get_file_entry(&file).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(entry.link_kind, None);
        assert_eq!(entry.link_state, None);
        let json = serde_json::to_string(&entry).unwrap();
        assert!(!json.contains("link_kind"), "{json}");
        assert!(!json.contains("link_state"), "{json}");
    }

    /// Properties and the folder watcher read a junction as the listing does.
    #[cfg(windows)]
    #[test]
    fn get_file_entry_gives_a_junction_the_listings_kind_and_state() {
        let dir = scratch("junction-entry");
        let link = junction(&dir);
        let read = super::get_file_entry(&link).unwrap();
        let listed = std::fs::read_dir(&dir)
            .unwrap()
            .map(Result::unwrap)
            .find(|entry| entry.path() == link)
            .map(|entry| super::get_file_entry_from_dir_entry(&entry).unwrap())
            .unwrap();
        std::fs::remove_dir(dir.join("target")).unwrap();
        let broken = super::get_file_entry(&link).unwrap();
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(read.link_kind.as_deref(), Some("junction"));
        assert_eq!(read.link_state.as_deref(), Some("ok"));
        assert_eq!(listed.link_kind, read.link_kind);
        assert_eq!(listed.link_state, read.link_state);
        assert_eq!(broken.link_kind.as_deref(), Some("junction"));
        assert_eq!(broken.link_state.as_deref(), Some("broken"));
    }

    #[test]
    #[cfg(windows)]
    fn a_junction_copy_keeps_its_type_and_does_not_follow_a_missing_target() {
        let dir = scratch("junction-copy");
        let src = junction(&dir);
        let live = dir.join("copy-live");
        super::recreate_symlink(&src, &live).unwrap();
        assert_eq!(
            std::fs::read_link(&src).unwrap(),
            std::fs::read_link(&live).unwrap()
        );
        std::fs::remove_dir(dir.join("target")).unwrap();
        let broken = dir.join("copy-broken");
        super::recreate_symlink(&src, &broken).unwrap();
        assert!(super::copy_junction::copy_if_junction(&broken, &dir.join("copy-again")).unwrap());
        assert!(!broken.exists());
        assert!(super::recreate_symlink(&src, &live)
            .unwrap_err()
            .contains("CONFLICT"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// The slow listing, used where the fast one cannot be, lists a folder
    /// junction as a folder, as the fast one does.
    #[cfg(windows)]
    #[test]
    fn a_folder_junction_is_listed_as_a_folder() {
        let dir = scratch("junction-listed");
        let link = junction(&dir);
        let entry = std::fs::read_dir(&dir)
            .unwrap()
            .map(Result::unwrap)
            .find(|entry| entry.path() == link)
            .unwrap();

        let listed = super::get_file_entry_from_dir_entry(&entry).unwrap();

        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        assert!(listed.is_dir);
        assert!(listed.is_symlink);
    }

    /// A folder link whose target is gone is still a folder link: copied, it
    /// is made again as one.
    #[cfg(windows)]
    #[test]
    fn a_dangling_folder_junction_is_a_folder_link() {
        let dir = scratch("junction-dangling");
        let link = junction(&dir);
        std::fs::remove_dir(dir.join("target")).unwrap();
        let target = std::fs::read_link(&link).unwrap();

        let kind = super::classify_symlink_target(&link, &target);

        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        assert!(matches!(kind, Ok(super::SymlinkTargetKind::Directory)));
    }

    #[test]
    fn a_dotfile_is_known_by_the_text_after_its_dot() {
        use super::effective_extension;
        use std::path::Path;
        for (name, expected) in [
            (".gitignore", "gitignore"),
            (".env", "env"),
            (".NPMRC", "npmrc"),
            (".env.local", "local"),
            (".eslintrc.json", "json"),
            ("notes.TXT", "txt"),
            ("archive.tar.gz", "gz"),
            ("README", ""),
            (".", ""),
            ("..", ""),
        ] {
            assert_eq!(effective_extension(Path::new(name)), expected, "{name}");
            let nested = Path::new("C:\\repo.d").join(name);
            if name != "." && name != ".." {
                assert_eq!(
                    effective_extension(&nested),
                    expected,
                    "{}",
                    nested.display()
                );
            }
        }
    }

    #[cfg(windows)]
    use super::is_remote_like_file_system;
    use super::{
        classify_symlink_target, recreate_symlink, symlink_target_classification_path,
        validate_name, SymlinkTargetKind,
    };
    use std::fs;
    use std::io::ErrorKind;
    use std::path::{Path, PathBuf};
    use std::time::{SystemTime, UNIX_EPOCH};

    fn test_temp_dir(label: &str) -> PathBuf {
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-{label}-{}-{unique}",
            std::process::id()
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    /// The watcher builds a row from what a change record says instead of
    /// opening the entry: the two must agree, field for field.
    #[cfg(windows)]
    #[test]
    fn an_entry_built_from_watched_facts_is_the_entry_read_from_the_disk() {
        use std::os::windows::fs::MetadataExt;
        let dir = test_temp_dir("watched-facts");
        let file = dir.join("Report.Final.TXT");
        fs::write(&file, b"twelve bytes").unwrap();
        let dotfile = dir.join(".settings");
        fs::write(&dotfile, b"").unwrap();
        let folder = dir.join("Folder.d");
        fs::create_dir(&folder).unwrap();
        let mut permissions = fs::metadata(&file).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&file, permissions.clone()).unwrap();

        for path in [&file, &dotfile, &folder] {
            let meta = fs::symlink_metadata(path).unwrap();
            let facts = super::WatchedEntryFacts {
                attributes: meta.file_attributes(),
                size: meta.file_size(),
                modified: meta.modified().ok(),
                created: meta.created().ok(),
                accessed: meta.accessed().ok(),
            };
            let built = super::file_entry_from_watched_facts(path, &facts).unwrap();
            let read = super::get_file_entry(path).unwrap();
            assert_eq!(
                serde_json::to_string(&built).unwrap(),
                serde_json::to_string(&read).unwrap(),
                "{}",
                path.display()
            );
        }

        // A reparse point is left to be read: the facts do not say what it points to.
        let link = super::WatchedEntryFacts {
            attributes: 0x0000_0400 | 0x0000_0010,
            size: 0,
            modified: None,
            created: None,
            accessed: None,
        };
        assert!(super::file_entry_from_watched_facts(&dir.join("link"), &link).is_none());
        // No time at all reads as the dash and the blanks an unreadable time gives.
        let bare = super::WatchedEntryFacts {
            attributes: 0x20,
            size: 3,
            modified: None,
            created: None,
            accessed: None,
        };
        let entry = super::file_entry_from_watched_facts(&dir.join("bare.bin"), &bare).unwrap();
        assert_eq!(
            ("-", "", ""),
            (
                entry.modified.as_str(),
                entry.created.as_str(),
                entry.accessed.as_str()
            )
        );

        #[allow(clippy::permissions_set_readonly_false)]
        permissions.set_readonly(false);
        fs::set_permissions(&file, permissions).unwrap();
        remove_temp_dir(&dir);
    }

    #[test]
    fn core_and_transfer_operation_ids_share_one_counter() {
        let mut ids = std::collections::HashSet::new();
        for _ in 0..500 {
            assert!(ids.insert(super::generate_operation_id()));
            assert!(ids.insert(sumafile_transfer::ids::generate_transfer_operation_id()));
        }
        assert_eq!(ids.len(), 1000);
    }

    fn remove_temp_dir(path: &Path) {
        let _ = fs::remove_dir_all(path);
    }

    #[cfg(windows)]
    fn symlink_unavailable(error: &std::io::Error) -> bool {
        error.kind() == ErrorKind::PermissionDenied || error.raw_os_error() == Some(1314)
    }

    #[cfg(windows)]
    fn try_symlink_file(target: &Path, link: &Path) -> bool {
        match std::os::windows::fs::symlink_file(target, link) {
            Ok(()) => true,
            Err(e) if symlink_unavailable(&e) => false,
            Err(e) => panic!("failed to create test file symlink: {e}"),
        }
    }

    /// Denies everyone the listing of `link` itself, as Windows' own
    /// compatibility junctions do. False where icacls cannot, or where the
    /// deny does not refuse a read of the link (an account that bypasses it).
    #[cfg(windows)]
    fn deny_listing(link: &Path) -> bool {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        };
        let denied = std::process::Command::new("icacls")
            .arg(link)
            .args(["/L", "/deny", "*S-1-1-0:(RD)"])
            .output()
            .is_ok_and(|output| output.status.success());
        denied
            && std::fs::OpenOptions::new()
                .read(true)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
                .open(link)
                .is_err_and(|error| error.kind() == std::io::ErrorKind::PermissionDenied)
    }

    #[cfg(windows)]
    fn allow_listing(link: &Path) {
        let _ = std::process::Command::new("icacls")
            .arg(link)
            .args(["/L", "/remove:d", "*S-1-1-0"])
            .output();
    }

    /// Windows' compatibility junctions (Application Data, My Documents)
    /// deny everyone their listing. A junction is copied from its record,
    /// which needs only its attributes: such a junction is copied too.
    #[cfg(windows)]
    #[test]
    fn a_junction_that_denies_listing_is_copied_as_a_junction() {
        let dir = scratch("junction-denied");
        let link = junction(&dir);
        if !deny_listing(&link) {
            allow_listing(&link);
            let _ = std::fs::remove_dir(&link);
            let _ = std::fs::remove_dir_all(&dir);
            eprintln!("icacls cannot deny the listing of a junction here");
            return;
        }
        let copy = dir.join("copy");
        let copied = super::recreate_symlink(&link, &copy);
        let kind = crate::links::link_kind_of(&copy);
        let same = std::fs::read_link(&copy).ok() == std::fs::read_link(&link).ok();
        allow_listing(&link);
        let _ = std::fs::remove_dir(&copy);
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        copied.unwrap();
        assert_eq!(kind, Some(crate::links::LinkKind::Junction));
        assert!(same, "it points where the first one points");
    }

    #[cfg(windows)]
    #[test]
    fn a_junction_held_open_for_writing_is_still_copied() {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
            FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        let dir = scratch("junction-held");
        let link = junction(&dir);
        let held = std::fs::OpenOptions::new()
            .write(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(&link)
            .unwrap();
        let copy = dir.join("copy");
        let copied = super::recreate_symlink(&link, &copy);
        let kind = crate::links::link_kind_of(&copy);
        drop(held);
        let _ = std::fs::remove_dir(&copy);
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        copied.unwrap();
        assert_eq!(kind, Some(crate::links::LinkKind::Junction));
    }

    /// A folder symbolic link is made again from its target, read as std
    /// reads it: it never goes to the junction copier, which read every link.
    #[cfg(windows)]
    #[test]
    fn a_folder_symbolic_link_that_denies_listing_is_made_again_as_a_symbolic_link() {
        let dir = scratch("dir-symlink-denied");
        std::fs::create_dir_all(dir.join("target-dir")).unwrap();
        let link = dir.join("link");
        if !try_symlink_dir(Path::new("target-dir"), &link) {
            let _ = std::fs::remove_dir_all(&dir);
            return;
        }
        if !deny_listing(&link) {
            allow_listing(&link);
            let _ = std::fs::remove_dir(&link);
            let _ = std::fs::remove_dir_all(&dir);
            eprintln!("icacls cannot deny the listing of a link here");
            return;
        }
        let copy = dir.join("copy");
        let copied = super::recreate_symlink(&link, &copy);
        let is_link = std::fs::symlink_metadata(&copy).is_ok_and(|m| m.file_type().is_symlink());
        let target = std::fs::read_link(&copy).ok();
        allow_listing(&link);
        let _ = std::fs::remove_dir(&copy);
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        copied.unwrap();
        assert!(is_link);
        assert_eq!(target.as_deref(), Some(Path::new("target-dir")));
    }

    /// A junction on a network share would be resolved against the server's
    /// own drives: it is refused before anything is made, with no wait on
    /// the network.
    #[cfg(windows)]
    #[test]
    fn a_junction_is_refused_on_a_share_before_anything_is_made() {
        let dir = scratch("junction-share");
        let link = junction(&dir);
        let refused =
            super::recreate_symlink(&link, Path::new(r"\\sumafile-no-such-server\share\copy"));
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(refused.unwrap_err(), crate::links::JUNCTION_ON_A_SHARE);
    }

    #[cfg(windows)]
    fn try_symlink_dir(target: &Path, link: &Path) -> bool {
        match std::os::windows::fs::symlink_dir(target, link) {
            Ok(()) => true,
            Err(e) if symlink_unavailable(&e) => false,
            Err(e) => panic!("failed to create test directory symlink: {e}"),
        }
    }

    #[test]
    fn validate_name_rejects_windows_reserved_characters() {
        for name in [
            "bad<name.txt",
            "bad>name.txt",
            "bad:name.txt",
            "bad\"name.txt",
            "bad/name.txt",
            "bad\\name.txt",
            "bad|name.txt",
            "bad?name.txt",
            "bad*name.txt",
            "bad\u{0007}name.txt",
        ] {
            assert!(validate_name(name).is_err(), "{name} should be rejected");
        }
    }

    #[test]
    fn validate_name_rejects_windows_reserved_device_names() {
        for name in [
            "CON", "CON.txt", "PRN", "AUX", "NUL", "COM1", "COM9.log", "LPT1", "LPT9.txt",
        ] {
            assert!(validate_name(name).is_err(), "{name} should be rejected");
        }
    }

    #[test]
    fn validate_name_rejects_empty_dot_and_trailing_space_or_period() {
        for name in ["", "   ", ".", "..", "trailing.", "trailing "] {
            assert!(validate_name(name).is_err(), "{name:?} should be rejected");
        }
    }

    #[test]
    fn validate_name_allows_normal_windows_names() {
        for name in [
            "Report 2026.txt",
            "photo.final.jpg",
            "archive (1)",
            "name..with..dots.txt",
            " leading-space.txt",
        ] {
            assert!(validate_name(name).is_ok(), "{name} should be accepted");
        }
    }

    #[cfg(windows)]
    #[test]
    fn remote_like_file_system_detects_virtual_mounts() {
        // Same vocabulary as the drive list: a GoogleDriveFS volume is remote
        // for caching and multistream decisions too.
        assert!(is_remote_like_file_system("GoogleDriveFS"));
        assert!(is_remote_like_file_system("AirLiveDrive-7"));
        assert!(is_remote_like_file_system("FuseMountFS"));
        assert!(is_remote_like_file_system("SSHFS"));
        assert!(!is_remote_like_file_system("NTFS"));
    }

    #[test]
    fn relative_symlink_targets_are_classified_from_source_parent() {
        let root = test_temp_dir("relative-symlink-classification");
        let source_parent = root.join("source");
        let unrelated_parent = root.join("unrelated");
        fs::create_dir_all(&source_parent).unwrap();
        fs::create_dir_all(&unrelated_parent).unwrap();
        fs::create_dir(source_parent.join("target")).unwrap();
        fs::write(unrelated_parent.join("target"), b"wrong target").unwrap();

        let source_link = source_parent.join("link");
        let raw_target = Path::new("target");

        assert_eq!(
            symlink_target_classification_path(&source_link, raw_target),
            source_parent.join("target")
        );
        assert_eq!(
            classify_symlink_target(&source_link, raw_target).unwrap(),
            SymlinkTargetKind::Directory
        );

        remove_temp_dir(&root);
    }

    #[cfg(windows)]
    #[test]
    fn recreate_symlink_preserves_relative_file_target() {
        let root = test_temp_dir("recreate-file-symlink");
        let source_dir = root.join("source");
        let dest_dir = root.join("destination");
        fs::create_dir_all(&source_dir).unwrap();
        fs::create_dir_all(&dest_dir).unwrap();
        fs::write(source_dir.join("target.txt"), b"target").unwrap();

        let source_link = source_dir.join("link.txt");
        if !try_symlink_file(Path::new("target.txt"), &source_link) {
            remove_temp_dir(&root);
            return;
        }

        let dest_link = dest_dir.join("link.txt");
        recreate_symlink(&source_link, &dest_link).unwrap();

        assert!(fs::symlink_metadata(&dest_link)
            .unwrap()
            .file_type()
            .is_symlink());
        assert_eq!(
            fs::read_link(&dest_link).unwrap(),
            PathBuf::from("target.txt")
        );

        remove_temp_dir(&root);
    }

    #[cfg(windows)]
    #[test]
    fn recreate_symlink_preserves_relative_directory_target() {
        let root = test_temp_dir("recreate-directory-symlink");
        let source_dir = root.join("source");
        let dest_dir = root.join("destination");
        fs::create_dir_all(source_dir.join("target-dir")).unwrap();
        fs::create_dir_all(dest_dir.join("target-dir")).unwrap();

        let source_link = source_dir.join("link-dir");
        if !try_symlink_dir(Path::new("target-dir"), &source_link) {
            remove_temp_dir(&root);
            return;
        }

        let dest_link = dest_dir.join("link-dir");
        recreate_symlink(&source_link, &dest_link).unwrap();

        assert!(fs::symlink_metadata(&dest_link)
            .unwrap()
            .file_type()
            .is_symlink());
        assert_eq!(
            fs::read_link(&dest_link).unwrap(),
            PathBuf::from("target-dir")
        );
        assert!(fs::metadata(&dest_link).unwrap().is_dir());

        remove_temp_dir(&root);
    }

    #[cfg(windows)]
    #[test]
    fn recreate_symlink_reports_conflict_when_destination_exists() {
        let root = test_temp_dir("recreate-symlink-conflict");
        let source_dir = root.join("source");
        let dest_dir = root.join("destination");
        fs::create_dir_all(&source_dir).unwrap();
        fs::create_dir_all(&dest_dir).unwrap();
        fs::write(source_dir.join("target.txt"), b"target").unwrap();

        let source_link = source_dir.join("link.txt");
        if !try_symlink_file(Path::new("target.txt"), &source_link) {
            remove_temp_dir(&root);
            return;
        }

        let dest_link = dest_dir.join("link.txt");
        fs::write(&dest_link, b"occupied").unwrap();

        let err = recreate_symlink(&source_link, &dest_link).unwrap_err();
        assert!(err.starts_with("CONFLICT: destination already exists: "));
        assert_eq!(fs::read_to_string(&dest_link).unwrap(), "occupied");

        remove_temp_dir(&root);
    }
}
