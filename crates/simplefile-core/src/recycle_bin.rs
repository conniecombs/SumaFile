//! Recycle Bin listing, restore, and empty for Windows `$Recycle.Bin`.

use crate::models::{DirectoryListing, FileEntry, PathOutcome};
use crate::path_conflict::path_collision_key;
use crate::utils::{format_system_time, name_looks_hidden};
use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub const RECYCLE_BIN_PATH: &str = "recycle-bin:";

pub fn is_recycle_bin_path(path: &str) -> bool {
    path.trim().eq_ignore_ascii_case(RECYCLE_BIN_PATH)
}

pub fn recycle_bin_entry() -> FileEntry {
    FileEntry {
        name: "Recycle Bin".to_string(),
        path: RECYCLE_BIN_PATH.to_string(),
        is_dir: true,
        is_symlink: false,
        is_hidden: false,
        is_system: false,
        size: 0,
        modified: "-".to_string(),
        extension: String::new(),
        permissions: None,
        symlink_target: None,
        git_status: None,
        created: String::new(),
        accessed: String::new(),
        attributes: String::new(),
        link_kind: None,
        link_state: None,
    }
}

pub fn list_recycle_bin() -> Result<DirectoryListing, String> {
    list_recycle_bin_from_roots(&recycle_bin_roots())
}

pub fn list_recycle_bin_from_roots(roots: &[PathBuf]) -> Result<DirectoryListing, String> {
    let mut entries = Vec::new();
    for root in roots {
        collect_sid_entries(root, &mut entries);
    }
    entries.sort_by_cached_key(|entry| {
        crate::native_accel::dirs_first_name_key(entry.is_dir, &entry.name)
    });
    Ok(DirectoryListing {
        path: RECYCLE_BIN_PATH.to_string(),
        parent: None,
        entries,
        is_network: false,
    })
}

pub fn restore_recycle_bin(paths: &[String]) -> Result<Vec<String>, String> {
    let mut restored = Vec::new();
    for path in paths {
        restored.push(restore_one(path)?);
    }
    Ok(restored)
}

/// Restores each Recycle Bin item and answers, item by item in the order given, where it went
/// back to or why it was not restored. Unlike [`restore_recycle_bin`], an item that cannot be
/// restored neither stops the others nor hides the ones restored before it.
pub fn restore_recycle_bin_each(paths: &[String]) -> Vec<PathOutcome> {
    paths
        .iter()
        .map(|path| match restore_one(path) {
            Ok(restored) => PathOutcome::done(path, Some(restored)),
            Err(error) => PathOutcome::failed(path, error),
        })
        .collect()
}

pub fn empty_recycle_bin() -> Result<(), String> {
    empty_recycle_bin_from_roots(&recycle_bin_roots())
}

pub fn empty_recycle_bin_from_roots(roots: &[PathBuf]) -> Result<(), String> {
    let listing = list_recycle_bin_from_roots(roots)?;
    for entry in listing.entries {
        delete_recycle_item(&entry.path)?;
    }
    Ok(())
}

pub fn delete_recycle_item(path: &str) -> Result<(), String> {
    let data = PathBuf::from(path);
    let info = paired_info_path(&data);
    if data.is_dir() {
        fs::remove_dir_all(&data)
            .map_err(|error| format!("Failed to delete Recycle Bin item: {error}"))?;
    } else if data.exists() {
        fs::remove_file(&data)
            .map_err(|error| format!("Failed to delete Recycle Bin item: {error}"))?;
    }
    if info.exists() {
        let _ = fs::remove_file(&info);
    }
    Ok(())
}

/// What a Replace notes of the file it sends to the Recycle Bin, so that the
/// bin's item of that file can be told from any other of the same name: one
/// the user deleted last month, or one an earlier Replace sent there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Receipt {
    /// The moment before the file was sent.
    pub since: SystemTime,
    /// The file's length.
    pub size: u64,
}

/// How far the time in a bin item's record may lie before the moment its
/// file was sent: the two come from one clock, read through two calls.
const RECEIPT_SLACK: Duration = Duration::from_secs(2);

impl Receipt {
    fn is_for(&self, item: &RecycleInfo) -> bool {
        item.size == self.size
            && item
                .deleted
                .checked_add(RECEIPT_SLACK)
                .is_some_and(|deleted| deleted >= self.since)
    }
}

/// Sends the file a transfer is about to replace to the Recycle Bin, and
/// sees that the bin holds it. After `Ok` nothing is under `path`.
///
/// A file the bin refuses (too large for it) is an error and stays where it
/// is. So is a file that is gone and not in the bin: on a drive whose bin is
/// turned off, the system deletes for good and reports nothing. The error
/// then says so; [`keeps_files`] is how a caller avoids it.
pub fn recycle_replaced(path: &Path) -> Result<Receipt, String> {
    let size = fs::symlink_metadata(path)
        .map_err(|error| format!("{}: {error}", path.display()))?
        .len();
    let receipt = Receipt {
        since: SystemTime::now(),
        size,
    };
    trash::delete(path).map_err(|error| format!("{}: {error}", path.display()))?;
    match fs::symlink_metadata(path) {
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        _ => {
            return Err(format!(
                "{}: the Recycle Bin did not take the file",
                path.display()
            ))
        }
    }
    if !bin_holds(&bins_of(path), path, &receipt) {
        return Err(format!(
            "{}: the file was deleted and is not in the Recycle Bin; the bin of its drive keeps no files",
            path.display()
        ));
    }
    Ok(receipt)
}

/// Whether the Recycle Bin of the drive `folder` is on keeps the files sent
/// to it. A drive whose bin is turned off, and a letter that stands for a
/// folder of another drive, delete for good instead, without a word.
///
/// Found out by sending the bin a small file made for it in `folder`, which
/// is taken out of the bin again: what the bin does is the only thing that
/// says what it does. Slow enough that a caller asks once for a drive.
#[cfg(windows)]
pub fn keeps_files(folder: &Path) -> bool {
    static CHECKS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let check = folder.join(format!(
        ".sumafile-recycle-check-{}-{}.tmp",
        std::process::id(),
        CHECKS.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
    ));
    if fs::write(&check, "SumaFile made this file to see whether this drive's Recycle Bin keeps files. It can be deleted.").is_err() {
        return false;
    }
    match recycle_replaced(&check) {
        Ok(receipt) => {
            let _ = discard_replaced_from_roots(&bins_of(&check), &check, &receipt);
            true
        }
        Err(_) => {
            let _ = fs::remove_file(&check);
            false
        }
    }
}

/// Elsewhere than on Windows there is no Recycle Bin of this kind.
#[cfg(not(windows))]
pub fn keeps_files(_folder: &Path) -> bool {
    false
}

/// Puts the file that [`recycle_replaced`] took from `original` back under
/// exactly that name: the bin's item of that very file, by `receipt`. A name
/// that is in use is not taken over; the error then says under which name
/// the file lies in the bin.
pub fn restore_replaced(original: &Path, receipt: &Receipt) -> Result<(), String> {
    restore_replaced_from_roots(&bins_of(original), original, receipt)
}

/// The bins a file deleted from `original` can lie in, under each spelling
/// of its path.
fn bins_of(original: &Path) -> Vec<PathBuf> {
    let mut roots = Vec::new();
    for spelling in spellings_of(original) {
        for bin in bins_above(&spelling) {
            if !roots.contains(&bin) {
                roots.push(bin);
            }
        }
    }
    roots
}

/// The bin's item of the file `receipt` was written for: its record and its
/// contents. Of several that fit, the one deleted last.
fn item_of(roots: &[PathBuf], original: &Path, receipt: &Receipt) -> Option<(PathBuf, PathBuf)> {
    let spellings = spellings_of(original);
    let mut last: Option<(SystemTime, PathBuf, PathBuf)> = None;
    for root in roots {
        for_each_item(root, |info, data, parsed| {
            let from_here = spellings
                .iter()
                .any(|spelling| same_original(&parsed.original_path, spelling));
            if from_here
                && receipt.is_for(&parsed)
                && last.as_ref().is_none_or(|(at, ..)| parsed.deleted > *at)
            {
                last = Some((parsed.deleted, info.to_path_buf(), data.to_path_buf()));
            }
        });
    }
    last.map(|(_, info, data)| (info, data))
}

/// Whether the bins hold the file `receipt` was written for.
fn bin_holds(roots: &[PathBuf], original: &Path, receipt: &Receipt) -> bool {
    item_of(roots, original, receipt).is_some()
}

fn restore_replaced_from_roots(
    roots: &[PathBuf],
    original: &Path,
    receipt: &Receipt,
) -> Result<(), String> {
    let Some((info, data)) = item_of(roots, original, receipt) else {
        return Err(format!(
            "The Recycle Bin does not hold {}",
            original.display()
        ));
    };
    // The bin of a volume lies on that volume, so a rename is all it takes,
    // and one that takes no name in use.
    crate::path_conflict::rename_exclusive(&data, original).map_err(|error| {
        format!(
            "{} is in the Recycle Bin as {}: {error}",
            original.display(),
            data.display()
        )
    })?;
    let _ = fs::remove_file(&info);
    Ok(())
}

/// Takes the file `receipt` was written for out of the bin for good: one
/// that was sent there only as a check.
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn discard_replaced_from_roots(
    roots: &[PathBuf],
    original: &Path,
    receipt: &Receipt,
) -> Result<(), String> {
    let Some((info, data)) = item_of(roots, original, receipt) else {
        return Err(format!(
            "The Recycle Bin does not hold {}",
            original.display()
        ));
    };
    fs::remove_file(&data).map_err(|error| format!("{}: {error}", data.display()))?;
    let _ = fs::remove_file(&info);
    Ok(())
}

/// The path as it was given and as the bin records it: with the folder under
/// its own full name, where the given path may reach it through a short name
/// (`C:\Users\RUNNER~1`) or a link.
fn spellings_of(original: &Path) -> Vec<PathBuf> {
    let mut all = vec![original.to_path_buf()];
    if let (Some(folder), Some(name)) = (original.parent(), original.file_name()) {
        if let Ok(folder) = folder.canonicalize() {
            let full = folder.join(name);
            if full != original {
                all.push(full);
            }
        }
    }
    all
}

/// The bins a file deleted from `path` can lie in, nearest first: that of
/// its drive, and that of a volume mounted in a folder above it.
fn bins_above(path: &Path) -> Vec<PathBuf> {
    path.ancestors()
        .skip(1)
        .map(|folder| folder.join("$Recycle.Bin"))
        .filter(|bin| bin.is_dir())
        .collect()
}

/// Whether a bin item's record names `wanted` as where it came from. Windows
/// records the path without the `\\?\` prefix and in the spelling it was
/// deleted under.
fn same_original(recorded: &str, wanted: &Path) -> bool {
    fn key(path: &str) -> String {
        path.strip_prefix(r"\\?\").unwrap_or(path).to_lowercase()
    }
    key(recorded) == key(&wanted.to_string_lossy())
}

pub(crate) fn recycle_bin_data_path_set() -> HashSet<String> {
    list_recycle_bin()
        .map(|listing| {
            listing
                .entries
                .into_iter()
                .map(|entry| path_collision_key(Path::new(&entry.path)))
                .collect()
        })
        .unwrap_or_default()
}

pub(crate) fn recycle_bin_paths_for_originals(
    original_paths: &[String],
    excluded_data_paths: &HashSet<String>,
) -> Vec<String> {
    recycle_bin_items_for_originals(original_paths, excluded_data_paths)
        .into_iter()
        .flatten()
        .collect()
}

/// The Recycle Bin item of each original path, in the order given: `None` for one that is not
/// found there.
pub(crate) fn recycle_bin_items_for_originals(
    original_paths: &[String],
    excluded_data_paths: &HashSet<String>,
) -> Vec<Option<String>> {
    match list_recycle_bin() {
        Ok(listing) => recycle_bin_items_for_originals_from_entries(
            original_paths,
            &listing.entries,
            excluded_data_paths,
        ),
        Err(_) => vec![None; original_paths.len()],
    }
}

#[cfg(test)]
fn recycle_bin_paths_for_originals_from_entries(
    original_paths: &[String],
    entries: &[FileEntry],
    excluded_data_paths: &HashSet<String>,
) -> Vec<String> {
    recycle_bin_items_for_originals_from_entries(original_paths, entries, excluded_data_paths)
        .into_iter()
        .flatten()
        .collect()
}

fn recycle_bin_items_for_originals_from_entries(
    original_paths: &[String],
    entries: &[FileEntry],
    excluded_data_paths: &HashSet<String>,
) -> Vec<Option<String>> {
    let mut used_data_paths = HashSet::new();
    let mut matched = Vec::with_capacity(original_paths.len());

    for original_path in original_paths {
        let original_key = path_collision_key(Path::new(original_path));
        let entry = entries.iter().find(|entry| {
            let data_key = path_collision_key(Path::new(&entry.path));
            if excluded_data_paths.contains(&data_key) || used_data_paths.contains(&data_key) {
                return false;
            }

            entry
                .symlink_target
                .as_ref()
                .is_some_and(|target| path_collision_key(Path::new(target)) == original_key)
        });
        if let Some(entry) = entry {
            used_data_paths.insert(path_collision_key(Path::new(&entry.path)));
        }
        matched.push(entry.map(|entry| entry.path.clone()));
    }

    matched
}

/// True only for a `$R…` data entry directly inside a per-user SID folder of a
/// volume's `$Recycle.Bin`, e.g. `C:\$Recycle.Bin\S-1-5-21-…\$RABC123.txt`.
/// Anything looser (a folder whose name merely contains `$Recycle.Bin`) is an
/// ordinary path and must go through normal validation and deletion.
pub fn is_recycle_bin_item_path(path: &Path) -> bool {
    let Some(name) = path.file_name().and_then(|name| name.to_str()) else {
        return false;
    };
    // By bytes: the second character of a name may be several bytes long,
    // and a slice that ends inside it panics.
    let is_data_entry = name.len() > 2 && matches!(name.as_bytes()[..2], [b'$', b'R' | b'r']);
    if !is_data_entry {
        return false;
    }
    let Some(sid_dir) = path.parent() else {
        return false;
    };
    let sid_ok = sid_dir
        .file_name()
        .and_then(|name| name.to_str())
        .is_some_and(|name| name.to_ascii_uppercase().starts_with("S-1-"));
    let bin_ok = sid_dir
        .parent()
        .and_then(|bin| bin.file_name())
        .and_then(|name| name.to_str())
        .is_some_and(|name| name.eq_ignore_ascii_case("$Recycle.Bin"));
    sid_ok && bin_ok
}

pub fn paired_info_path(data_path: &Path) -> PathBuf {
    match data_path.file_name().and_then(|name| name.to_str()) {
        Some(name) if name.len() >= 2 && name.as_bytes()[1].eq_ignore_ascii_case(&b'R') => {
            let mut info_name = name.to_string();
            info_name.replace_range(1..2, "I");
            data_path.with_file_name(info_name)
        }
        _ => data_path.with_file_name("$I"),
    }
}

pub fn parse_recycle_info(bytes: &[u8]) -> Option<RecycleInfo> {
    if bytes.len() < 24 {
        return None;
    }
    let version = u64::from_le_bytes(bytes[0..8].try_into().ok()?);
    let size = u64::from_le_bytes(bytes[8..16].try_into().ok()?);
    let filetime = u64::from_le_bytes(bytes[16..24].try_into().ok()?);
    let original_path = if version >= 2 {
        if bytes.len() < 28 {
            return None;
        }
        let chars = u32::from_le_bytes(bytes[24..28].try_into().ok()?) as usize;
        let end = 28usize.saturating_add(chars.saturating_mul(2));
        if bytes.len() < end {
            return None;
        }
        utf16_lossy(&bytes[28..end])
    } else {
        utf16_lossy_nul(&bytes[24..])
    };
    if original_path.is_empty() {
        return None;
    }
    Some(RecycleInfo {
        size,
        original_path,
        deleted: filetime_to_system(filetime),
    })
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RecycleInfo {
    pub size: u64,
    pub original_path: String,
    pub deleted: SystemTime,
}

fn restore_one(path: &str) -> Result<String, String> {
    let data = PathBuf::from(path);
    // The item itself: a deleted link whose target is gone is still there.
    if fs::symlink_metadata(&data).is_err() {
        return Err(format!("Recycle Bin item is no longer available: {path}"));
    }
    let info_path = paired_info_path(&data);
    let bytes = fs::read(&info_path)
        .map_err(|error| format!("Could not read Recycle Bin info: {error}"))?;
    let parsed =
        parse_recycle_info(&bytes).ok_or_else(|| "Recycle Bin info is unreadable".to_string())?;
    let original = PathBuf::from(&parsed.original_path);
    if let Some(parent) = original.parent() {
        fs::create_dir_all(parent)
            .map_err(|error| format!("Could not recreate original folder: {error}"))?;
    }
    let destination = unique_destination(&original)?;
    rename_or_copy(&data, &destination)?;
    let _ = fs::remove_file(&info_path);
    Ok(destination.to_string_lossy().to_string())
}

fn unique_destination(path: &Path) -> Result<PathBuf, String> {
    if !path.exists() {
        return Ok(path.to_path_buf());
    }
    let parent = path.parent().unwrap_or(path);
    let stem = path
        .file_stem()
        .map(|value| value.to_string_lossy().to_string())
        .unwrap_or_else(|| "restored".to_string());
    let extension = path
        .extension()
        .map(|value| format!(".{}", value.to_string_lossy()))
        .unwrap_or_default();
    for index in 1..10_000 {
        let candidate = parent.join(format!("{stem} ({index}){extension}"));
        if !candidate.exists() {
            return Ok(candidate);
        }
    }
    Err(format!(
        "Could not find a unique restore path after 9,999 attempts for {}",
        path.display()
    ))
}

fn rename_or_copy(source: &Path, destination: &Path) -> Result<(), String> {
    // Never replace a file that appeared between choosing the destination and
    // moving: the unique name was picked a moment ago, not atomically.
    match crate::path_conflict::rename_exclusive(source, destination) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => Err(format!(
            "Restore destination already exists: {}",
            destination.display()
        )),
        Err(_) => restore_by_copy(source, destination),
    }
}

/// Restores an item that cannot be renamed back (it is not on the drive of
/// its folder) by copying it and then removing it from the Recycle Bin.
///
/// The name was chosen as free a moment ago, not atomically, so the copy is
/// made to a name that must not exist: a file is created anew or not at all,
/// and a folder is made, never merged into. What arrived under the name
/// meanwhile stays as it is, and the item stays in the Recycle Bin.
fn restore_by_copy(source: &Path, destination: &Path) -> Result<(), String> {
    let exists = |error: std::io::Error, what: &str| {
        if error.kind() == std::io::ErrorKind::AlreadyExists {
            format!(
                "Restore destination already exists: {}",
                destination.display()
            )
        } else {
            format!("Failed to restore {what}: {error}")
        }
    };
    // By what the item itself is: a link is restored as a link, not as a
    // copy of what it points to.
    let item = fs::symlink_metadata(source)
        .map_err(|error| format!("Failed to restore: {error}"))?
        .file_type();
    if item.is_symlink() {
        if fs::symlink_metadata(destination).is_ok() {
            return Err(format!(
                "Restore destination already exists: {}",
                destination.display()
            ));
        }
        crate::utils::recreate_symlink(source, destination)?;
        let removed = if crate::utils::link_is_dir(&item) {
            fs::remove_dir(source)
        } else {
            fs::remove_file(source)
        };
        removed
            .map_err(|error| format!("Restored, but could not remove Recycle Bin copy: {error}"))?;
    } else if item.is_dir() {
        // `create_dir` fails on a folder that is there; `copy_dir_all` then
        // fills the folder this call made.
        fs::create_dir(destination).map_err(|error| exists(error, "folder"))?;
        if let Err(error) = copy_dir_all(source, destination) {
            let _ = fs::remove_dir_all(destination);
            return Err(error);
        }
        fs::remove_dir_all(source)
            .map_err(|error| format!("Restored, but could not remove Recycle Bin copy: {error}"))?;
    } else {
        let mut from =
            fs::File::open(source).map_err(|error| format!("Failed to restore file: {error}"))?;
        let mut to = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(destination)
            .map_err(|error| exists(error, "file"))?;
        let copied = std::io::copy(&mut from, &mut to)
            .and_then(|_| to.sync_all())
            .and_then(|()| from.metadata())
            .and_then(|meta| {
                // What `fs::copy` carried: the file's time, and read-only.
                if let Ok(modified) = meta.modified() {
                    to.set_modified(modified)?;
                }
                drop(to);
                fs::set_permissions(destination, meta.permissions())
            });
        if let Err(error) = copied {
            // This call made the file, so what it left of it is its to remove.
            let _ = fs::remove_file(destination);
            return Err(format!("Failed to restore file: {error}"));
        }
        fs::remove_file(source)
            .map_err(|error| format!("Restored, but could not remove Recycle Bin copy: {error}"))?;
    }
    Ok(())
}

fn copy_dir_all(source: &Path, destination: &Path) -> Result<(), String> {
    fs::create_dir_all(destination)
        .map_err(|error| format!("Failed to restore folder: {error}"))?;
    for entry in
        fs::read_dir(source).map_err(|error| format!("Failed to restore folder: {error}"))?
    {
        let entry = entry.map_err(|error| format!("Failed to restore folder: {error}"))?;
        let next = destination.join(entry.file_name());
        let kind = entry
            .file_type()
            .map_err(|error| format!("Failed to restore folder: {error}"))?;
        if kind.is_symlink() {
            // Made again as a link: followed, a link to a folder elsewhere
            // was restored as a copy of that folder, and one whose target is
            // gone failed the restore.
            crate::utils::recreate_symlink(&entry.path(), &next)?;
        } else if kind.is_dir() {
            copy_dir_all(&entry.path(), &next)?;
        } else {
            fs::copy(entry.path(), next)
                .map_err(|error| format!("Failed to restore file: {error}"))?;
        }
    }
    Ok(())
}

fn recycle_bin_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    // Light mode skips the per-drive network probes (3 s each): network and
    // optical drives are filtered out below anyway, and this runs on every
    // trash operation.
    if let Ok(drives) = crate::drives::list_drives_light() {
        for drive in drives {
            let kind = drive.drive_type.to_ascii_lowercase();
            if kind == "network" || kind == "cd-rom" || kind == "optical" {
                continue;
            }
            if drive.drive_status != "available" {
                continue;
            }
            let mut root = PathBuf::from(&drive.path);
            root.push("$Recycle.Bin");
            if root.is_dir() {
                roots.push(root);
            }
        }
    }
    roots
}

/// Calls `found` for every item of one volume's bin, of every user: the
/// item's record (`$I…`), its contents (`$R…`), and what the record says.
/// A record without contents, or one that cannot be read, is passed over.
fn for_each_item(recycle_root: &Path, mut found: impl FnMut(&Path, &Path, RecycleInfo)) {
    let Ok(sids) = fs::read_dir(recycle_root) else {
        return;
    };
    for sid in sids.flatten() {
        let sid_path = sid.path();
        if !sid_path.is_dir() {
            continue;
        }
        let Some(name) = sid_path.file_name().and_then(|value| value.to_str()) else {
            continue;
        };
        if !name.starts_with("S-1-") {
            continue;
        }
        let Ok(files) = fs::read_dir(&sid_path) else {
            continue;
        };
        for file in files.flatten() {
            let info_path = file.path();
            let Some(file_name) = info_path.file_name().and_then(|value| value.to_str()) else {
                continue;
            };
            if file_name.len() < 2 || !file_name.as_bytes()[1].eq_ignore_ascii_case(&b'I') {
                continue;
            }
            if !file_name.as_bytes()[0].eq_ignore_ascii_case(&b'$') {
                continue;
            }
            let Ok(bytes) = fs::read(&info_path) else {
                continue;
            };
            let Some(parsed) = parse_recycle_info(&bytes) else {
                continue;
            };
            let data_path = paired_data_path(&info_path);
            if fs::symlink_metadata(&data_path).is_err() {
                continue;
            }
            found(&info_path, &data_path, parsed);
        }
    }
}

fn collect_sid_entries(recycle_root: &Path, entries: &mut Vec<FileEntry>) {
    for_each_item(recycle_root, |_, data_path, parsed| {
        let original = PathBuf::from(&parsed.original_path);
        let display_name = original
            .file_name()
            .map(|value| value.to_string_lossy().to_string())
            .unwrap_or_else(|| parsed.original_path.clone());
        let is_dir = data_path.is_dir();
        let extension = if is_dir {
            String::new()
        } else {
            original
                .extension()
                .map(|value| value.to_string_lossy().to_string())
                .unwrap_or_default()
        };
        entries.push(FileEntry {
            name: display_name,
            path: data_path.to_string_lossy().to_string(),
            is_dir,
            is_symlink: false,
            is_hidden: Path::new(&parsed.original_path)
                .file_name()
                .is_some_and(|name| name_looks_hidden(&name.to_string_lossy())),
            is_system: false,
            size: if is_dir { 0 } else { parsed.size },
            modified: format_system_time(parsed.deleted),
            extension,
            permissions: None,
            symlink_target: Some(parsed.original_path),
            git_status: None,
            created: String::new(),
            accessed: String::new(),
            attributes: String::new(),
            link_kind: None,
            link_state: None,
        });
    });
}

fn paired_data_path(info_path: &Path) -> PathBuf {
    match info_path.file_name().and_then(|name| name.to_str()) {
        Some(name) if name.len() >= 2 => {
            let mut data_name = name.to_string();
            data_name.replace_range(1..2, "R");
            info_path.with_file_name(data_name)
        }
        _ => info_path.with_file_name("$R"),
    }
}

fn utf16_lossy(bytes: &[u8]) -> String {
    let units: Vec<u16> = bytes
        .as_chunks::<2>()
        .0
        .iter()
        .map(|chunk| u16::from_le_bytes(*chunk))
        .take_while(|unit| *unit != 0)
        .collect();
    String::from_utf16_lossy(&units)
}

fn utf16_lossy_nul(bytes: &[u8]) -> String {
    utf16_lossy(bytes)
}

fn filetime_to_system(filetime: u64) -> SystemTime {
    const EPOCH_DIFF: u64 = 116_444_736_000_000_000;
    if filetime <= EPOCH_DIFF {
        return UNIX_EPOCH;
    }
    let nanos = (filetime - EPOCH_DIFF).saturating_mul(100);
    UNIX_EPOCH + Duration::from_nanos(nanos)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-recycle-{label}-{}-{nanos}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn write_info_v2(path: &Path, original: &str, size: u64) {
        write_info_v2_at(path, original, size, 132_000_000_000_000_000);
    }

    /// As [`write_info_v2`], with the time of deletion (a Windows file time).
    fn write_info_v2_at(path: &Path, original: &str, size: u64, deleted: u64) {
        let utf16: Vec<u16> = original.encode_utf16().chain(std::iter::once(0)).collect();
        let mut bytes = Vec::new();
        bytes.extend_from_slice(&2u64.to_le_bytes());
        bytes.extend_from_slice(&size.to_le_bytes());
        bytes.extend_from_slice(&deleted.to_le_bytes());
        bytes.extend_from_slice(&(utf16.len() as u32).to_le_bytes());
        for unit in utf16 {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        fs::write(path, bytes).unwrap();
    }

    fn recycle_entry(data_path: &str, original_path: &str) -> FileEntry {
        FileEntry {
            name: Path::new(original_path)
                .file_name()
                .map(|value| value.to_string_lossy().to_string())
                .unwrap_or_else(|| original_path.to_string()),
            path: data_path.to_string(),
            is_dir: false,
            is_symlink: false,
            is_hidden: false,
            is_system: false,
            size: 0,
            modified: "-".to_string(),
            extension: String::new(),
            permissions: None,
            symlink_target: Some(original_path.to_string()),
            git_status: None,
            created: String::new(),
            accessed: String::new(),
            attributes: String::new(),
            link_kind: None,
            link_state: None,
        }
    }

    #[test]
    fn parse_version2_original_path() {
        let mut bytes = Vec::new();
        bytes.extend_from_slice(&2u64.to_le_bytes());
        bytes.extend_from_slice(&12u64.to_le_bytes());
        bytes.extend_from_slice(&132_000_000_000_000_000u64.to_le_bytes());
        let name: Vec<u16> = "C:\\Users\\a\\notes.txt"
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        bytes.extend_from_slice(&(name.len() as u32).to_le_bytes());
        for unit in name {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        let parsed = parse_recycle_info(&bytes).unwrap();
        assert_eq!(parsed.size, 12);
        assert_eq!(parsed.original_path, r"C:\Users\a\notes.txt");
    }

    #[test]
    fn recycle_bin_path_matching_excludes_existing_duplicates() {
        let old = r"C:\$Recycle.Bin\S-1-5-21-1\$ROLD.txt";
        let new = r"C:\$Recycle.Bin\S-1-5-21-1\$RNEW.txt";
        let other = r"C:\$Recycle.Bin\S-1-5-21-1\$ROTHER.txt";
        let entries = vec![
            recycle_entry(old, r"C:\Users\a\notes.txt"),
            recycle_entry(other, r"C:\Users\a\other.txt"),
            recycle_entry(new, r"C:\Users\a\notes.txt"),
        ];
        let excluded = HashSet::from([path_collision_key(Path::new(old))]);

        let matched = recycle_bin_paths_for_originals_from_entries(
            &[r"C:\Users\a\notes.txt".to_string()],
            &entries,
            &excluded,
        );

        assert_eq!(matched, vec![new.to_string()]);
    }

    #[test]
    fn recycle_bin_items_keep_the_order_of_the_originals_and_mark_those_not_found() {
        let notes = r"C:\$Recycle.Bin\S-1-5-21-1\$RNOTES.txt";
        let other = r"C:\$Recycle.Bin\S-1-5-21-1\$ROTHER.txt";
        let entries = vec![
            recycle_entry(other, r"C:\Users\a\other.txt"),
            recycle_entry(notes, r"C:\Users\a\notes.txt"),
        ];

        let items = recycle_bin_items_for_originals_from_entries(
            &[
                r"C:\Users\a\notes.txt".to_string(),
                r"C:\Users\a\gone.txt".to_string(),
                r"C:\Users\a\other.txt".to_string(),
            ],
            &entries,
            &HashSet::new(),
        );

        assert_eq!(
            items,
            vec![Some(notes.to_string()), None, Some(other.to_string())]
        );
    }

    #[test]
    fn path_outcomes_match_the_ipc_golden() {
        let golden = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../ipc/schema/v1/goldens/move_to_trash_each.result.json");
        let golden: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(golden).unwrap()).unwrap();
        let outcomes = vec![
            PathOutcome::done(
                r"C:\Users\Public\Photos\a.jpg",
                Some(r"C:\$Recycle.Bin\S-1-5-21-1\$RABC123.jpg".to_string()),
            ),
            PathOutcome::failed(
                r"C:\Users\Public\Photos\b.jpg",
                r"C:\Users\Public\Photos\b.jpg: The process cannot access the file because it is being used by another process. (os error 32)".to_string(),
            ),
        ];

        assert_eq!(serde_json::to_value(&outcomes).unwrap(), golden["result"]);
    }

    #[test]
    fn restore_each_goes_on_past_an_item_it_cannot_restore_and_says_which() {
        let root = unique_temp("each");
        let sid = root.join("S-1-5-21-3");
        fs::create_dir_all(&sid).unwrap();
        let original_dir = unique_temp("each-dest");
        let mut items = Vec::new();
        for name in ["a", "b"] {
            let data = sid.join(format!("$R{name}.txt"));
            fs::write(&data, name).unwrap();
            let original = original_dir.join(format!("{name}.txt"));
            write_info_v2(
                &sid.join(format!("$I{name}.txt")),
                &original.to_string_lossy(),
                1,
            );
            items.push(data.to_string_lossy().to_string());
        }
        let gone = sid.join("$Rgone.txt").to_string_lossy().to_string();
        items.insert(1, gone.clone());

        let outcomes = restore_recycle_bin_each(&items);

        assert_eq!(outcomes.len(), 3);
        assert_eq!(outcomes[0].path, items[0]);
        assert_eq!(
            outcomes[0].result.as_deref(),
            Some(original_dir.join("a.txt").to_string_lossy().as_ref())
        );
        assert_eq!(outcomes[0].error, None);
        assert_eq!(outcomes[1].path, gone);
        assert_eq!(outcomes[1].result, None);
        assert!(outcomes[1]
            .error
            .as_deref()
            .is_some_and(|error| error.contains("no longer available")));
        assert_eq!(outcomes[2].error, None);
        assert_eq!(fs::read(original_dir.join("a.txt")).unwrap(), b"a");
        assert_eq!(fs::read(original_dir.join("b.txt")).unwrap(), b"b");

        let _ = fs::remove_dir_all(&root);
        let _ = fs::remove_dir_all(&original_dir);
    }

    #[test]
    fn lists_and_restores_from_synthetic_roots() {
        let root = unique_temp("root");
        let sid = root.join("S-1-5-21-1");
        fs::create_dir_all(&sid).unwrap();
        let original_dir = unique_temp("dest");
        let original = original_dir.join("notes.txt");
        let info = sid.join("$Iabc.txt");
        let data = sid.join("$Rabc.txt");
        fs::write(&data, b"hello").unwrap();
        write_info_v2(&info, &original.to_string_lossy(), 5);

        let listing = list_recycle_bin_from_roots(std::slice::from_ref(&root)).unwrap();
        assert_eq!(listing.entries.len(), 1);
        assert_eq!(listing.entries[0].name, "notes.txt");
        assert_eq!(
            listing.entries[0].symlink_target.as_deref(),
            Some(original.to_string_lossy().as_ref())
        );

        let restored = restore_recycle_bin(&[data.to_string_lossy().to_string()]).unwrap();
        assert_eq!(restored.len(), 1);
        assert_eq!(fs::read(original).unwrap(), b"hello");
        assert!(!data.exists());
        assert!(!info.exists());

        let _ = fs::remove_dir_all(&root);
        let _ = fs::remove_dir_all(&original_dir);
    }

    /// One volume's bin with one user's folder in it, and the folder its
    /// items were deleted from.
    struct Bin {
        root: PathBuf,
        sid: PathBuf,
        folder: PathBuf,
    }

    impl Bin {
        fn new(label: &str) -> Self {
            let root = unique_temp(label);
            let sid = root.join("S-1-5-21-7");
            fs::create_dir_all(&sid).unwrap();
            let folder = unique_temp(&format!("{label}-from"));
            Self { root, sid, folder }
        }

        /// Puts an item in the bin as Windows does: its contents under
        /// `$R<id>` and where it came from under `$I<id>`.
        fn holds(&self, id: &str, original: &Path, contents: &str, deleted: u64) -> PathBuf {
            let data = self.sid.join(format!("$R{id}.txt"));
            fs::write(&data, contents).unwrap();
            write_info_v2_at(
                &self.sid.join(format!("$I{id}.txt")),
                &original.to_string_lossy(),
                contents.len() as u64,
                deleted,
            );
            data
        }

        fn roots(&self) -> &[PathBuf] {
            std::slice::from_ref(&self.root)
        }
    }

    impl Drop for Bin {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
            let _ = fs::remove_dir_all(&self.folder);
        }
    }

    const EARLIER: u64 = 132_000_000_000_000_000;
    const LATER: u64 = 133_000_000_000_000_000;

    /// What a Replace notes of a file with these contents that it sends to
    /// the bin at `filetime`.
    fn since(filetime: u64, contents: &str) -> Receipt {
        Receipt {
            since: filetime_to_system(filetime),
            size: contents.len() as u64,
        }
    }

    #[test]
    fn a_replaced_file_comes_back_under_its_name_and_it_is_the_one_deleted_last() {
        let bin = Bin::new("replaced");
        let original = bin.folder.join("notes.txt");
        let later = bin.holds("later", &original, "replaced today", LATER);
        let earlier = bin.holds("earlier", &original, "replaced last week", EARLIER);
        let other = bin.holds(
            "other",
            &bin.folder.join("other.txt"),
            "another file",
            LATER,
        );

        restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "replaced today"))
            .unwrap();

        assert_eq!(fs::read_to_string(&original).unwrap(), "replaced today");
        assert!(!later.exists(), "the item left the bin");
        assert!(!paired_info_path(&later).exists(), "and its record with it");
        assert_eq!(
            fs::read_to_string(&earlier).unwrap(),
            "replaced last week",
            "an earlier file of the same name stays in the bin"
        );
        assert!(paired_info_path(&earlier).exists());
        assert!(other.exists(), "a file of another name stays in the bin");
    }

    #[test]
    fn a_replaced_file_is_not_put_back_over_a_file_that_has_its_name() {
        let bin = Bin::new("taken");
        let original = bin.folder.join("notes.txt");
        let item = bin.holds("item", &original, "the replaced file", LATER);
        fs::write(&original, "someone else's file").unwrap();

        let error =
            restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "the replaced file"))
                .unwrap_err();

        assert_eq!(
            fs::read_to_string(&original).unwrap(),
            "someone else's file"
        );
        assert_eq!(fs::read_to_string(&item).unwrap(), "the replaced file");
        assert!(
            paired_info_path(&item).exists(),
            "the item can still be restored by hand"
        );
        assert!(
            error.contains(&item.to_string_lossy().to_string()),
            "the error says where the file is: {error}"
        );
    }

    #[test]
    fn a_file_the_bin_does_not_hold_cannot_be_put_back() {
        let bin = Bin::new("absent");
        let original = bin.folder.join("notes.txt");
        bin.holds(
            "other",
            &bin.folder.join("other.txt"),
            "another file",
            LATER,
        );

        let error =
            restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "another file"))
                .unwrap_err();

        assert!(!original.exists());
        assert!(error.contains("notes.txt"), "{error}");
    }

    /// The bin may hold older files of the same name: one the user deleted
    /// last month, or the file an earlier Replace sent there. Only the file
    /// this Replace recycled is put back, told by when it was deleted and by
    /// its length. With that one missing (the drive's bin deleted it for
    /// good), nothing is put back and the older file stays in the bin.
    #[test]
    fn only_the_file_this_replace_recycled_is_put_back() {
        let bin = Bin::new("only-this-one");
        let original = bin.folder.join("notes.txt");
        let last_month = bin.holds("old", &original, "deleted last month", EARLIER);
        let receipt = since(LATER, "the replaced file");

        assert!(!bin_holds(bin.roots(), &original, &receipt));
        let error = restore_replaced_from_roots(bin.roots(), &original, &receipt).unwrap_err();
        assert!(!original.exists(), "an older file was put back: {error}");
        assert_eq!(
            fs::read_to_string(&last_month).unwrap(),
            "deleted last month"
        );

        // A file of the same name deleted now, of another length, is not it.
        let another = bin.holds("another", &original, "another length", LATER);
        assert!(!bin_holds(bin.roots(), &original, &receipt));
        assert!(restore_replaced_from_roots(bin.roots(), &original, &receipt).is_err());
        assert!(another.exists() && !original.exists());

        // The clock of the bin's record may be a moment behind.
        let mine = bin.holds("mine", &original, "the replaced file", LATER - 10_000_000);
        assert!(bin_holds(bin.roots(), &original, &receipt));
        restore_replaced_from_roots(bin.roots(), &original, &receipt).unwrap();
        assert_eq!(fs::read_to_string(&original).unwrap(), "the replaced file");
        assert!(!mine.exists());
        assert!(last_month.exists() && another.exists());
    }

    /// A file the bin was given only to see whether it keeps files is taken
    /// out of it again, and nothing else is.
    #[test]
    fn a_file_recycled_as_a_check_is_taken_out_of_the_bin_again() {
        let bin = Bin::new("discard");
        let probe = bin.folder.join(".sumafile-recycle-check.tmp");
        let item = bin.holds("probe", &probe, "check", LATER);
        let other = bin.holds("other", &bin.folder.join("notes.txt"), "check", LATER);

        discard_replaced_from_roots(bin.roots(), &probe, &since(LATER, "check")).unwrap();

        assert!(!item.exists() && !paired_info_path(&item).exists());
        assert!(other.exists() && paired_info_path(&other).exists());
        assert!(!probe.exists(), "nothing is put back");
    }

    #[cfg(unix)]
    #[test]
    fn a_replaced_file_is_found_when_its_folder_was_reached_by_another_name() {
        let bin = Bin::new("linked");
        let link = bin.folder.with_extension("link");
        std::os::unix::fs::symlink(&bin.folder, &link).unwrap();
        // The bin records the folder under its own full name, whatever name
        // the file was deleted through: a short name, a link.
        let recorded = bin.folder.canonicalize().unwrap().join("notes.txt");
        bin.holds("item", &recorded, "the replaced file", LATER);

        let restored = restore_replaced_from_roots(
            bin.roots(),
            &link.join("notes.txt"),
            &since(LATER, "the replaced file"),
        );
        let _ = fs::remove_file(&link);

        restored.unwrap();
        assert_eq!(
            fs::read_to_string(bin.folder.join("notes.txt")).unwrap(),
            "the replaced file"
        );
    }

    /// The Recycle Bin of this PC takes a file and gives it back. The file
    /// lies in the temporary folder, which a short name can lead to.
    #[cfg(windows)]
    #[test]
    fn the_recycle_bin_takes_a_replaced_file_and_gives_it_back() {
        let folder = unique_temp("real");
        let file = folder.join("replaced by a transfer.txt");
        fs::write(&file, "the replaced file").unwrap();

        let receipt = recycle_replaced(&file).unwrap();
        assert!(!file.exists(), "the name is free for the new file");

        restore_replaced(&file, &receipt).unwrap();
        assert_eq!(fs::read_to_string(&file).unwrap(), "the replaced file");
        let _ = fs::remove_dir_all(&folder);
    }

    /// Whether a drive's bin keeps files is found out by sending it one,
    /// which is taken out again: nothing of the check is left in the folder
    /// or in the bin.
    #[cfg(windows)]
    #[test]
    fn the_check_whether_a_bin_keeps_files_leaves_nothing_behind() {
        let folder = unique_temp("keeps");
        assert!(
            keeps_files(&folder),
            "the temporary folder's drive has a bin"
        );
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 0);
        let mut left = 0;
        for bin in bins_above(&folder.join("x")) {
            for_each_item(&bin, |_, _, parsed| {
                if parsed.original_path.contains(".sumafile-recycle-check") {
                    left += 1;
                }
            });
        }
        assert_eq!(left, 0, "the check left a file in the Recycle Bin");
        let _ = fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_bin_item_is_matched_to_its_name_whatever_the_spelling_of_the_path() {
        let recorded = r"C:\Users\a\Notes.txt";
        for wanted in [
            r"C:\Users\a\Notes.txt",
            r"c:\users\A\notes.TXT",
            r"\\?\C:\Users\a\Notes.txt",
            r"\\?\c:\users\a\notes.txt",
        ] {
            assert!(same_original(recorded, Path::new(wanted)), "{wanted}");
        }
        for wanted in [
            r"C:\Users\a\Notes.txt.bak",
            r"C:\Users\b\Notes.txt",
            r"D:\Users\a\Notes.txt",
        ] {
            assert!(!same_original(recorded, Path::new(wanted)), "{wanted}");
        }
    }

    #[test]
    fn the_bins_searched_for_a_file_are_those_of_the_folders_above_it() {
        let volume = unique_temp("volume");
        let folder = volume.join("a").join("b");
        fs::create_dir_all(&folder).unwrap();
        fs::create_dir_all(volume.join("$Recycle.Bin")).unwrap();
        // A volume mounted in a folder has its own bin there.
        fs::create_dir_all(volume.join("a").join("$Recycle.Bin")).unwrap();
        let both = vec![
            volume.join("a").join("$Recycle.Bin"),
            volume.join("$Recycle.Bin"),
        ];

        // Nearest first. On a real drive its own bin lies further up, and
        // comes after these two.
        let above = |path: &Path| {
            let found = bins_above(path);
            assert!(
                found.iter().skip(2).all(|bin| !bin.starts_with(&volume)),
                "{found:?}"
            );
            found.into_iter().take(2).collect::<Vec<_>>()
        };
        assert_eq!(above(&folder.join("notes.txt")), both);
        // A file at the top of a volume lies beside that volume's bin.
        assert_eq!(above(&volume.join("a").join("notes.txt")), both);
        let _ = fs::remove_dir_all(&volume);
    }

    /// A name that starts with `$` and a character of several bytes is an
    /// ordinary name. Sliced at byte 2, inside that character, the check
    /// panicked, and with it every permanent delete of such a file.
    #[test]
    fn a_dollar_name_with_a_wide_second_character_is_no_recycle_item() {
        for name in ["$€budget.xlsx", "$é.txt", "$日本語.txt", "$R", "$"] {
            assert!(
                !is_recycle_bin_item_path(&Path::new("/tmp/any").join(name)),
                "{name}"
            );
        }
    }

    fn restore_scratch(label: &str) -> std::path::PathBuf {
        let root = std::env::temp_dir().join(format!(
            "simplefile-recycle-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(root.join("bin")).unwrap();
        std::fs::create_dir_all(root.join("home")).unwrap();
        root
    }

    /// F17 of the audit of 2026-12-09. An item that cannot be renamed back
    /// (it is on another drive than its folder by now) is copied back. The
    /// copy went onto the chosen name whatever had arrived there meanwhile:
    /// it truncated a file, and merged into a folder.
    #[test]
    fn an_item_restored_by_copy_never_lands_on_something_that_is_there() {
        let root = restore_scratch("copy-collision");
        let item = root.join("bin").join("$Rnotes.txt");
        std::fs::write(&item, b"from the bin").unwrap();
        let taken = root.join("home").join("notes.txt");
        std::fs::write(&taken, b"arrived meanwhile").unwrap();

        let error = super::restore_by_copy(&item, &taken).unwrap_err();

        assert!(error.contains("already exists"), "{error}");
        assert_eq!(std::fs::read(&taken).unwrap(), b"arrived meanwhile");
        assert_eq!(
            std::fs::read(&item).unwrap(),
            b"from the bin",
            "the item stays in the bin"
        );

        // A folder likewise: nothing is merged into the one that is there.
        let folder = root.join("bin").join("$RAlbum");
        std::fs::create_dir_all(&folder).unwrap();
        std::fs::write(folder.join("a.jpg"), b"a").unwrap();
        let there = root.join("home").join("Album");
        std::fs::create_dir_all(&there).unwrap();
        std::fs::write(there.join("mine.jpg"), b"mine").unwrap();

        let error = super::restore_by_copy(&folder, &there).unwrap_err();

        assert!(error.contains("already exists"), "{error}");
        assert!(!there.join("a.jpg").exists(), "nothing was merged in");
        assert!(folder.join("a.jpg").exists(), "the folder stays in the bin");
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn an_item_restored_by_copy_to_a_free_name_arrives_whole_with_its_time() {
        let root = restore_scratch("copy-free");
        let item = root.join("bin").join("$Rnotes.txt");
        std::fs::write(&item, b"from the bin").unwrap();
        let then =
            std::time::SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
        std::fs::File::options()
            .write(true)
            .open(&item)
            .unwrap()
            .set_modified(then)
            .unwrap();
        let free = root.join("home").join("notes.txt");

        super::restore_by_copy(&item, &free).unwrap();

        assert_eq!(std::fs::read(&free).unwrap(), b"from the bin");
        assert_eq!(std::fs::metadata(&free).unwrap().modified().unwrap(), then);
        assert!(!item.exists(), "the item has left the bin");

        let folder = root.join("bin").join("$RAlbum");
        std::fs::create_dir_all(folder.join("inner")).unwrap();
        std::fs::write(folder.join("inner").join("a.jpg"), b"a").unwrap();
        let free = root.join("home").join("Album");
        super::restore_by_copy(&folder, &free).unwrap();
        assert_eq!(
            std::fs::read(free.join("inner").join("a.jpg")).unwrap(),
            b"a"
        );
        assert!(!folder.exists());
        let _ = std::fs::remove_dir_all(root);
    }

    /// A folder restored to another drive is copied there, and a link in it
    /// is made again as a link. Followed, a link to a folder elsewhere was
    /// restored as a copy of that whole folder, and a link whose target is
    /// gone failed the restore.
    #[cfg(unix)]
    #[test]
    fn a_folder_restored_by_copy_keeps_its_links_as_links() {
        let root = std::env::temp_dir().join(format!(
            "simplefile-recycle-links-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let folder = root.join("bin").join("folder");
        let outside = root.join("outside");
        std::fs::create_dir_all(&folder).unwrap();
        std::fs::create_dir_all(&outside).unwrap();
        std::fs::write(folder.join("a.txt"), b"a").unwrap();
        std::fs::write(outside.join("big.bin"), b"elsewhere").unwrap();
        std::os::unix::fs::symlink(&outside, folder.join("out")).unwrap();
        std::os::unix::fs::symlink(root.join("nowhere"), folder.join("gone")).unwrap();
        let restored = root.join("restored");

        super::copy_dir_all(&folder, &restored).expect("the folder is restored");

        let is_link = |name: &str| {
            std::fs::symlink_metadata(restored.join(name))
                .is_ok_and(|meta| meta.file_type().is_symlink())
        };
        assert_eq!(std::fs::read(restored.join("a.txt")).unwrap(), b"a");
        assert!(is_link("out"), "the link was followed");
        assert!(is_link("gone"), "the link whose target is gone was lost");
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn recycle_item_path_requires_bin_sid_and_data_prefix() {
        assert!(is_recycle_bin_item_path(Path::new(
            r"C:\$Recycle.Bin\S-1-5-21-1234\$RABC123.txt"
        )));
        assert!(is_recycle_bin_item_path(Path::new(
            r"d:\$recycle.bin\s-1-5-21-1234\$rfolder"
        )));
        assert!(!is_recycle_bin_item_path(Path::new(
            r"C:\$Recycle.Bin\S-1-5-21-1234\$IABC123.txt"
        )));
        assert!(!is_recycle_bin_item_path(Path::new(
            r"D:\Backup\$Recycle.Bin-old\Archive.zip"
        )));
        assert!(!is_recycle_bin_item_path(Path::new(
            r"C:\$Recycle.Bin\$RABC123.txt"
        )));
    }

    #[test]
    fn empty_removes_info_and_data() {
        let root = unique_temp("empty");
        let sid = root.join("S-1-5-21-2");
        fs::create_dir_all(&sid).unwrap();
        let info = sid.join("$Izzz.bin");
        let data = sid.join("$Rzzz.bin");
        fs::write(&data, b"x").unwrap();
        write_info_v2(&info, r"C:\gone.bin", 1);
        empty_recycle_bin_from_roots(std::slice::from_ref(&root)).unwrap();
        assert!(!data.exists());
        assert!(!info.exists());
        let _ = fs::remove_dir_all(&root);
    }
}
