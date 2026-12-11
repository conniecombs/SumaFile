//! What a link is: hard links, symbolic links and junctions.
//!
//! Everything here reads. Making links lives in `make.rs`, which the
//! crash-point coverage check scans.

mod make;

pub use make::{
    create_link, junction_refusal, make_junction, mount_point_reparse_buffer,
    symlink_error_message, NewLink, DEVELOPER_MODE_HINT, JUNCTION_ON_A_SHARE,
    MOUNTED_DRIVE_NOT_COPIED,
};

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};

/// The reparse tag of a junction, and of a drive mounted into a folder.
pub const IO_REPARSE_TAG_MOUNT_POINT: u32 = 0xA000_0003;
/// The reparse tag of a symbolic link.
pub const IO_REPARSE_TAG_SYMLINK: u32 = 0xA000_000C;

/// What kind of link an entry is. Hard links are not here: every name of a
/// file with several names is the file itself.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum LinkKind {
    SymbolicFile,
    SymbolicFolder,
    Junction,
    /// A drive mounted into a folder.
    MountPoint,
}

impl LinkKind {
    pub fn as_wire(self) -> &'static str {
        match self {
            LinkKind::SymbolicFile => "symbolic-file",
            LinkKind::SymbolicFolder => "symbolic-folder",
            LinkKind::Junction => "junction",
            LinkKind::MountPoint => "mount-point",
        }
    }

    pub fn from_wire(name: &str) -> Option<Self> {
        [
            LinkKind::SymbolicFile,
            LinkKind::SymbolicFolder,
            LinkKind::Junction,
            LinkKind::MountPoint,
        ]
        .into_iter()
        .find(|kind| kind.as_wire() == name)
    }
}

/// Whether a link's target is there.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum LinkState {
    Ok,
    Broken,
    /// The target is on a share, a removable or missing drive, or the link
    /// lies in a network folder: nobody looked, so nobody waited.
    NotChecked,
}

impl LinkState {
    pub fn as_wire(self) -> &'static str {
        match self {
            LinkState::Ok => "ok",
            LinkState::Broken => "broken",
            LinkState::NotChecked => "not-checked",
        }
    }
}

/// The kind of a link from its reparse tag, its own folder flag and its
/// target as written. `None` for any other reparse point (cloud placeholders,
/// dedup stubs), which are ordinary files and folders.
pub fn link_kind_from(tag: u32, is_dir: bool, target: Option<&Path>) -> Option<LinkKind> {
    match tag {
        IO_REPARSE_TAG_SYMLINK if is_dir => Some(LinkKind::SymbolicFolder),
        IO_REPARSE_TAG_SYMLINK => Some(LinkKind::SymbolicFile),
        IO_REPARSE_TAG_MOUNT_POINT if target.is_some_and(names_a_volume) => {
            Some(LinkKind::MountPoint)
        }
        IO_REPARSE_TAG_MOUNT_POINT => Some(LinkKind::Junction),
        _ => None,
    }
}

fn names_a_volume(target: &Path) -> bool {
    let text = target.to_string_lossy();
    let rest = text
        .strip_prefix(r"\\?\")
        .or_else(|| text.strip_prefix(r"\??\"))
        .unwrap_or("");
    rest.get(..7)
        .is_some_and(|head| head.eq_ignore_ascii_case("Volume{"))
}

/// The reparse tag of `path` itself and whether it is a folder, or `None`
/// when it is not a reparse point (or cannot be opened).
pub fn reparse_tag_of(path: &Path) -> Option<(u32, bool)> {
    #[cfg(windows)]
    {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::Storage::FileSystem::{
            FileAttributeTagInfo, GetFileInformationByHandleEx, FILE_ATTRIBUTE_DIRECTORY,
            FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_TAG_INFO,
        };

        let file = open_link_itself(path).ok()?;
        let mut info: FILE_ATTRIBUTE_TAG_INFO = unsafe { std::mem::zeroed() };
        // SAFETY: the handle is open for the call, and the buffer is a
        // FILE_ATTRIBUTE_TAG_INFO of the size passed.
        let got = unsafe {
            GetFileInformationByHandleEx(
                file.as_raw_handle() as _,
                FileAttributeTagInfo,
                (&mut info as *mut FILE_ATTRIBUTE_TAG_INFO).cast(),
                std::mem::size_of::<FILE_ATTRIBUTE_TAG_INFO>() as u32,
            )
        };
        if got == 0 || info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
            return None;
        }
        Some((
            info.ReparseTag,
            info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY != 0,
        ))
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        None
    }
}

/// Opens `path` itself, a link included, only to read its attributes, which
/// is all `FSCTL_GET_REPARSE_POINT` needs: a link whose ACL denies listing
/// (Windows' compatibility junctions) opens, as `std::fs::read_link` opens
/// it, and nobody else is kept out.
#[cfg(windows)]
pub(crate) fn open_link_itself(path: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
        FILE_SHARE_READ, FILE_SHARE_WRITE,
    };
    const FILE_READ_ATTRIBUTES: u32 = 0x80;
    fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
}

/// The kind of link `path` is, read from the link itself; `None` for
/// anything that is not one of the four kinds.
pub fn link_kind_of(path: &Path) -> Option<LinkKind> {
    let (tag, is_dir) = reparse_tag_of(path)?;
    let target = fs::read_link(path).ok();
    link_kind_from(tag, is_dir, target.as_deref())
}

/// The kind and the state of a link as the two `FileEntry` fields carry them.
pub fn wire_fields(
    kind: Option<LinkKind>,
    state: Option<LinkState>,
) -> (Option<String>, Option<String>) {
    (
        kind.map(|kind| kind.as_wire().to_string()),
        state.map(|state| state.as_wire().to_string()),
    )
}

/// The two `FileEntry` link fields of `link`, read from the link itself:
/// its kind, and for a link that is one of the four kinds whether its target
/// is there. Opens the link once; call it only for links.
pub fn link_fields_of(
    link: &Path,
    target: Option<&Path>,
    in_network_folder: bool,
    drives: &mut DriveLooks,
) -> (Option<String>, Option<String>) {
    let kind = reparse_tag_of(link).and_then(|(tag, is_dir)| link_kind_from(tag, is_dir, target));
    let state = match (kind, target) {
        (Some(_), Some(target)) => Some(link_state_of(link, target, in_network_folder, drives)),
        _ => None,
    };
    wire_fields(kind, state)
}

/// A target as a person writes it: `\\?\C:\x` and `\??\C:\x` become `C:\x`,
/// `\\?\UNC\srv\s` becomes `\\srv\s`. A volume name keeps its prefix, which is
/// the only way to write it.
pub fn plain_target(target: &Path) -> PathBuf {
    PathBuf::from(plain_text(&target.to_string_lossy()))
}

fn plain_text(text: &str) -> String {
    let Some(rest) = text
        .strip_prefix(r"\\?\")
        .or_else(|| text.strip_prefix(r"\??\"))
    else {
        return text.to_string();
    };
    if let Some(unc) = rest
        .get(..4)
        .filter(|head| head.eq_ignore_ascii_case(r"UNC\"))
        .map(|_| &rest[4..])
    {
        return format!(r"\\{unc}");
    }
    let bytes = rest.as_bytes();
    if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        return rest.to_string();
    }
    format!(r"\\?\{rest}")
}

/// Where a link's target is: a relative target is read from the link's own
/// folder, as Windows reads it. Worked on the text, so that `..` steps up
/// without asking the disk.
pub fn resolve_target(link: &Path, target: &Path) -> PathBuf {
    let target = plain_text(&target.to_string_lossy());
    if is_absolute_text(&target) {
        return PathBuf::from(target);
    }
    let link = plain_text(&link.to_string_lossy());
    let parent = match link.rfind(['\\', '/']) {
        Some(at) => &link[..at],
        None => "",
    };
    PathBuf::from(normalize(&format!(r"{parent}\{target}")))
}

fn is_absolute_text(text: &str) -> bool {
    let bytes = text.as_bytes();
    matches!(bytes.first(), Some(b'\\' | b'/'))
        || (bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':')
}

/// Drops `.` and steps up for `..`, never above the drive or the share.
fn normalize(text: &str) -> String {
    let (root, rest) = if let Some(unc) = text.strip_prefix(r"\\") {
        let mut parts = unc.splitn(3, ['\\', '/']);
        let server = parts.next().unwrap_or("");
        let share = parts.next().unwrap_or("");
        (format!(r"\\{server}\{share}"), parts.next().unwrap_or(""))
    } else if text.len() >= 2 && text.as_bytes()[1] == b':' {
        (text[..2].to_string(), &text[2..])
    } else {
        (String::new(), text)
    };
    let mut kept: Vec<&str> = Vec::new();
    for part in rest.split(['\\', '/']) {
        match part {
            "" | "." => {}
            ".." => {
                kept.pop();
            }
            name => kept.push(name),
        }
    }
    let mut out = root;
    for part in kept {
        out.push('\\');
        out.push_str(part);
    }
    out
}

/// Remembers, for one listing, which drives are local fixed drives, so a
/// folder of many links asks about each drive once.
pub struct DriveLooks {
    known: HashMap<char, bool>,
    #[cfg(test)]
    assumed: Option<bool>,
    #[cfg(test)]
    looks: usize,
}

impl Default for DriveLooks {
    fn default() -> Self {
        Self::new()
    }
}

impl DriveLooks {
    pub fn new() -> Self {
        Self {
            known: HashMap::new(),
            #[cfg(test)]
            assumed: None,
            #[cfg(test)]
            looks: 0,
        }
    }

    /// Every drive letter counts as `local_fixed`, without asking Windows.
    #[cfg(test)]
    pub(crate) fn assuming(local_fixed: bool) -> Self {
        Self {
            assumed: Some(local_fixed),
            ..Self::new()
        }
    }

    /// How many drives were asked about.
    #[cfg(test)]
    pub(crate) fn looks(&self) -> usize {
        self.looks
    }

    /// Whether `path` lies on a local fixed drive. Only drive-letter paths can;
    /// shares and volume names are never looked up.
    pub fn local_fixed(&mut self, path: &Path) -> bool {
        let text = path.to_string_lossy();
        let text = text.strip_prefix(r"\\?\").unwrap_or(&text);
        let bytes = text.as_bytes();
        if bytes.len() < 2 || !bytes[0].is_ascii_alphabetic() || bytes[1] != b':' {
            #[cfg(test)]
            if self.assumed.is_some() && text.starts_with('/') {
                // A temporary folder of a test run off Windows.
                return self.assumed.unwrap_or(false);
            }
            return false;
        }
        let letter = bytes[0].to_ascii_uppercase() as char;
        if let Some(known) = self.known.get(&letter) {
            return *known;
        }
        #[cfg(test)]
        {
            self.looks += 1;
        }
        #[cfg(test)]
        let answer = match self.assumed {
            Some(assumed) => assumed,
            None => crate::utils::is_local_fixed_volume(path),
        };
        #[cfg(not(test))]
        let answer = crate::utils::is_local_fixed_volume(path);
        self.known.insert(letter, answer);
        answer
    }
}

/// Whether the target of `link` is there. Looks only for links outside network
/// folders whose target is on a local fixed drive, and only at the first
/// target: a target that is itself a link is not followed further.
pub fn link_state_of(
    link: &Path,
    target: &Path,
    in_network_folder: bool,
    drives: &mut DriveLooks,
) -> LinkState {
    if in_network_folder {
        return LinkState::NotChecked;
    }
    let resolved = resolve_target(link, target);
    if !drives.local_fixed(&resolved) {
        return LinkState::NotChecked;
    }
    if fs::symlink_metadata(&resolved).is_ok() {
        LinkState::Ok
    } else {
        LinkState::Broken
    }
}

/// What Properties shows for `path`: for a link its kind, its target as
/// written and as a full path, and whether the target is there (looked at
/// wherever it is: Properties asks about one item); for a file that is not a
/// link its number of names and its other names. Nothing for a folder, or for
/// a path that is gone.
pub fn link_info(path: &Path) -> crate::models::LinkInfo {
    let Ok(metadata) = fs::symlink_metadata(path) else {
        return crate::models::LinkInfo::default();
    };
    if let Some(kind) = link_kind_of(path) {
        let target = fs::read_link(path).ok();
        let resolved = target.as_deref().map(|target| resolve_target(path, target));
        let in_network_folder = path.parent().is_some_and(crate::utils::is_network_path);
        let state = resolved.as_deref().map(|resolved| {
            properties_state(resolved, in_network_folder, |there| {
                fs::symlink_metadata(there).is_ok()
            })
        });
        return crate::models::LinkInfo {
            kind: Some(kind.as_wire().to_string()),
            target: target.map(|t| t.to_string_lossy().into_owned()),
            resolved_target: resolved.map(|r| r.to_string_lossy().into_owned()),
            state: state.map(|state| state.as_wire().to_string()),
            ..Default::default()
        };
    }
    if metadata.is_dir() || metadata.file_type().is_symlink() {
        return crate::models::LinkInfo::default();
    }
    let names = link_names(path);
    crate::models::LinkInfo {
        name_count: names.count,
        other_names: names.others.filter(|others| !others.is_empty()),
        ..Default::default()
    }
}

/// Whether Properties may say a link's target is there. It looks wherever
/// the target is, since it asks about one item, except for a drive-letter
/// target of a link in a network folder: that is the server's drive, and
/// this PC's drive of the same letter says nothing about it.
pub(crate) fn properties_state(
    resolved: &Path,
    in_network_folder: bool,
    exists: impl Fn(&Path) -> bool,
) -> LinkState {
    let text = resolved.to_string_lossy();
    let bytes = text.as_bytes();
    let drive_letter = bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':';
    if in_network_folder && drive_letter {
        return LinkState::NotChecked;
    }
    if exists(resolved) {
        LinkState::Ok
    } else {
        LinkState::Broken
    }
}

/// How many names a file has, and its other names where the drive lists them.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct LinkNames {
    /// `None` where the drive does not say (a share, or the file could not be opened).
    pub count: Option<u32>,
    /// The other names, as full paths, on a local NTFS drive; at most
    /// [`MAX_OTHER_NAMES`]. `None` where the drive does not list them.
    pub others: Option<Vec<String>>,
}

/// The most other names Properties lists.
pub const MAX_OTHER_NAMES: usize = 100;

/// The number of names of the file at `path` (a link's own names, not its
/// target's), and on a local NTFS drive the other names.
pub fn link_names(path: &Path) -> LinkNames {
    #[cfg(windows)]
    {
        if crate::utils::is_network_path(path) {
            return LinkNames::default();
        }
        let Ok(file) = open_link_itself(path) else {
            return LinkNames::default();
        };
        let Some(count) = name_count(&file) else {
            return LinkNames::default();
        };
        let others = if count > 1 && on_ntfs(&file) {
            other_names(path)
        } else if count <= 1 {
            Some(Vec::new())
        } else {
            None
        };
        LinkNames {
            count: Some(count),
            others,
        }
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        LinkNames::default()
    }
}

#[cfg(windows)]
fn name_count(file: &fs::File) -> Option<u32> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION,
    };
    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    // SAFETY: the handle is open for the call and the buffer is the struct.
    let got = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) };
    (got != 0).then_some(info.nNumberOfLinks)
}

#[cfg(windows)]
fn on_ntfs(file: &fs::File) -> bool {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::GetVolumeInformationByHandleW;
    let mut name = [0u16; 64];
    // SAFETY: the handle is open for the call; only the file system name is
    // asked for, into a buffer of the length passed.
    let got = unsafe {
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
    if got == 0 {
        return false;
    }
    let len = name.iter().position(|c| *c == 0).unwrap_or(name.len());
    String::from_utf16_lossy(&name[..len]).eq_ignore_ascii_case("NTFS")
}

/// Every other name of the file, each a full path; `None` when Windows does
/// not list them.
#[cfg(windows)]
fn other_names(path: &Path) -> Option<Vec<String>> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{GetLastError, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        FindClose, FindFirstFileNameW, FindNextFileNameW, GetVolumePathNameW,
    };
    const ERROR_MORE_DATA: u32 = 234;

    // The long, final form of the path, to tell this name from the others.
    let own = fs::canonicalize(path)
        .map(|full| plain_target(&full))
        .unwrap_or_else(|_| path.to_path_buf());
    let wide: Vec<u16> = own
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    let mut root = vec![0u16; 1024];
    // SAFETY: both buffers are NUL-terminated or of the length passed.
    if unsafe { GetVolumePathNameW(wide.as_ptr(), root.as_mut_ptr(), root.len() as u32) } == 0 {
        return None;
    }
    let root_len = root.iter().position(|c| *c == 0).unwrap_or(root.len());
    let root = String::from_utf16_lossy(&root[..root_len]);
    let root = plain_text(root.trim_end_matches('\\'));

    let own_text = own.to_string_lossy().to_lowercase();
    let mut names = Vec::new();
    let mut buffer = vec![0u16; 512];
    let mut length = buffer.len() as u32;
    // SAFETY: the name buffer holds `length` characters; a too-small buffer is
    // reported with ERROR_MORE_DATA and the needed length, and asked again.
    let mut handle =
        unsafe { FindFirstFileNameW(wide.as_ptr(), 0, &mut length, buffer.as_mut_ptr()) };
    if handle == INVALID_HANDLE_VALUE && unsafe { GetLastError() } == ERROR_MORE_DATA {
        buffer = vec![0u16; length as usize + 1];
        length = buffer.len() as u32;
        handle = unsafe { FindFirstFileNameW(wide.as_ptr(), 0, &mut length, buffer.as_mut_ptr()) };
    }
    if handle == INVALID_HANDLE_VALUE {
        return None;
    }
    loop {
        let len = buffer.iter().position(|c| *c == 0).unwrap_or(buffer.len());
        let name = format!("{root}{}", String::from_utf16_lossy(&buffer[..len]));
        if name.to_lowercase() != own_text && names.len() < MAX_OTHER_NAMES {
            names.push(name);
        }
        length = buffer.len() as u32;
        // SAFETY: as above, for the next name of the same search.
        let more = unsafe { FindNextFileNameW(handle, &mut length, buffer.as_mut_ptr()) };
        if more == 0 {
            let error = unsafe { GetLastError() };
            if error == ERROR_MORE_DATA {
                buffer = vec![0u16; length as usize + 1];
                length = buffer.len() as u32;
                // SAFETY: as above, with the buffer the call asked for.
                if unsafe { FindNextFileNameW(handle, &mut length, buffer.as_mut_ptr()) } != 0 {
                    continue;
                }
            }
            break;
        }
    }
    // SAFETY: the search handle came from FindFirstFileNameW.
    unsafe {
        FindClose(handle);
    }
    Some(names)
}

#[cfg(test)]
mod tests;
