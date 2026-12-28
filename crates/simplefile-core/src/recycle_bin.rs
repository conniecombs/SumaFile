//! Recycle Bin listing, restore, and empty for Windows `$Recycle.Bin`.

use crate::file_ops::recovery;
use crate::models::{DirectoryListing, FileEntry, PathOutcome};
use crate::path_conflict::{path_collision_key, path_exists_no_follow};
use crate::utils::{format_system_time, name_looks_hidden};
use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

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
    // A missing data file leaves just its orphaned info. A dangling link is
    // still a data file. Check the actual entry without following its target.
    if !matches!(data.symlink_metadata(), Err(e) if e.kind() == std::io::ErrorKind::NotFound) {
        let kind = recovery::check_tree(&data, || Ok(()))?.file_type();
        let removed = if crate::utils::link_is_dir(&kind) {
            fs::remove_dir(&data)
        } else if kind.is_dir() {
            fs::remove_dir_all(&data)
        } else {
            fs::remove_file(&data)
        };
        removed.map_err(|error| format!("Failed to delete Recycle Bin item: {error}"))?;
    }
    if info.exists() {
        let _ = fs::remove_file(&info);
    }
    Ok(())
}

use sumafile_transfer::recycle::for_each_item;
pub use sumafile_transfer::recycle::{
    keeps_files, parse_recycle_info, recycle_replaced, restore_replaced, Receipt, RecycleInfo,
};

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

pub use sumafile_transfer::recycle::paired_info_path;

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
    recovery::check_tree(&data, || Ok(()))?;
    let destination = unique_destination(&original)?;
    if let Some(parent) = original.parent() {
        for ancestor in parent.ancestors() {
            recovery::require_ordinary(ancestor)?;
        }
        fs::create_dir_all(parent)
            .map_err(|error| format!("Could not recreate original folder: {error}"))?;
    }
    rename_or_copy(&data, &destination)?;
    let _ = fs::remove_file(&info_path);
    Ok(destination.to_string_lossy().to_string())
}

fn unique_destination(path: &Path) -> Result<PathBuf, String> {
    let (Some(parent), Some(name)) = (path.parent(), path.file_name()) else {
        return Err("Missing original Recycle Bin name".to_string());
    };
    // A receipt may need its vacant name back later. Restore an actual
    // recovery file under a numbered name, but refuse stream aliases.
    if !sumafile_transfer::paths::is_recovery_name(name) {
        recovery::require_ordinary(path)?;
        if !path_exists_no_follow(path) {
            return Ok(path.to_path_buf());
        }
    }
    sumafile_transfer::paths::unique_destination_path(parent, name, &HashSet::new())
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
    fn restore_numbers_a_reserved_name_even_when_the_receipt_path_is_vacant() {
        let root = unique_temp("reserved");
        let original = root.join(".sumafile-0123456789abcdef0123456789ABCDEF.UNDO");
        let collision = root.join(".sumafile-0123456789abcdef0123456789ABCDEF (1).UNDO");
        let expected = root.join(".sumafile-0123456789abcdef0123456789ABCDEF (2).UNDO");
        let data = root.join("$Rabc.undo");
        fs::write(&collision, b"keep").unwrap();
        fs::write(&data, b"restored").unwrap();
        write_info_v2(&paired_info_path(&data), &original.to_string_lossy(), 8);

        let restored = restore_one(data.to_str().unwrap()).unwrap();
        assert_eq!(Path::new(&restored), expected);
        assert_eq!(fs::read(expected).unwrap(), b"restored");
        assert_eq!(fs::read(collision).unwrap(), b"keep");
        assert!(!original.exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn restoring_or_emptying_a_bin_folder_preserves_nested_recovery_data_and_info() {
        let root = unique_temp("protected");
        let bin = root.join("$Recycle.Bin");
        let data = bin.join("S-1-5-21-1/$Rabc");
        let info = paired_info_path(&data);
        let original = root.join("absent/album");
        let parked = data.join("sub/.sumafile-0123456789abcdef0123456789abcdef.original");
        fs::create_dir_all(parked.parent().unwrap()).unwrap();
        fs::write(&parked, b"retained").unwrap();
        write_info_v2(&info, &original.to_string_lossy(), 8);
        let before = fs::read(&info).unwrap();

        assert!(restore_one(data.to_str().unwrap()).is_err());
        assert!(!original.parent().unwrap().exists());
        assert!(empty_recycle_bin_from_roots(&[bin]).is_err());
        assert!(crate::file_ops::delete_entry(data.to_str().unwrap()).is_err());
        assert_eq!(fs::read(&info).unwrap(), before);
        assert_eq!(fs::read(parked).unwrap(), b"retained");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn restore_cannot_recreate_a_reserved_parent_folder() {
        let root = unique_temp("reserved-parent");
        let parent = root.join(".sumafile-0123456789abcdef0123456789abcdef.ready");
        let data = root.join("$Rabc");
        let info = paired_info_path(&data);
        fs::write(&data, b"safe").unwrap();
        write_info_v2(&info, &parent.join("child").to_string_lossy(), 4);
        assert!(restore_one(data.to_str().unwrap()).is_err());
        assert!(!parent.exists());
        assert!(info.is_file());
        assert_eq!(fs::read(&data).unwrap(), b"safe");
        fs::remove_dir_all(root).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn deleting_a_recycled_junction_leaves_the_parked_target_alone() {
        use crate::links::{create_link, NewLink};

        let root = unique_temp("junction");
        let target = root.join("target");
        let parked = target.join(".sumafile-0123456789abcdef0123456789abcdef.undo");
        let link = root.join("$Rlink");
        let info = paired_info_path(&link);
        fs::create_dir(&target).unwrap();
        fs::write(&parked, b"retained").unwrap();
        create_link(
            NewLink::Junction,
            target.to_str().unwrap(),
            link.to_str().unwrap(),
        )
        .unwrap();
        write_info_v2(&info, &root.join("link").to_string_lossy(), 0);
        delete_recycle_item(link.to_str().unwrap()).unwrap();
        assert!(link.symlink_metadata().is_err());
        assert!(!info.exists());
        assert_eq!(fs::read(parked).unwrap(), b"retained");
        fs::remove_dir_all(root).unwrap();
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
