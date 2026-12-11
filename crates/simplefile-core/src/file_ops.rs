//! Reusable file operation logic for the SumaFile backend.
//!
//! This module contains host-independent file system operations that are callable
//! from the service crate, tests, and future tools.

use crate::models::{FileEntry, PathOutcome, TreeNode};
use crate::path_conflict::{path_collision_key, path_exists_no_follow, rename_exclusive};
use crate::utils::{
    get_file_entry, validate_existing_path_no_resolve, validate_name, validate_path_no_follow,
};
use serde::Deserialize;
use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

mod folder_metadata;
mod folder_metrics;
mod metadata_preserve;
mod shortcut;

pub use folder_metadata::{folder_part, folder_retirement, FolderMetadata, FolderRetirement};
pub use folder_metrics::{calculate_folder_size, count_folder_items, get_folder_metrics};
pub(crate) use metadata_preserve::set_path_times;
pub use metadata_preserve::StreamsNotCopied;
pub use metadata_preserve::{apply_basic_metadata_to_handle, preserve_basic_metadata};
#[cfg(windows)]
pub use metadata_preserve::{
    copy_alternate_streams, copy_alternate_streams_checked, guard_folder_metadata,
    pin_destination_folder, preserve_directory_streams,
};
pub use shortcut::{create_shortcut, ShortcutRequest};

// ============================================================================
// Data types
// ============================================================================

#[derive(Debug, Deserialize)]
pub struct RenameRequest {
    pub path: String,
    pub new_name: String,
}

#[derive(Debug)]
struct RenamePlan {
    source_path: PathBuf,
    temp_path: Option<PathBuf>,
    final_path: PathBuf,
}

// ============================================================================
// Basic File Operations
// ============================================================================

pub fn create_directory(path: &str, name: &str) -> Result<String, String> {
    if crate::archive::split_archive_path(path)?.is_some() {
        return crate::archive::create_archive_directory(path.to_string(), name.to_string());
    }

    validate_name(name)?;
    let parent = validate_existing_path_no_resolve(path)?;
    let new_path = parent.join(name);
    fs::create_dir(&new_path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::AlreadyExists {
            format!("Directory already exists: {name}")
        } else {
            format!("Failed to create directory: {e}")
        }
    })?;
    Ok(new_path.to_string_lossy().to_string())
}

pub fn create_file(path: &str, name: &str) -> Result<String, String> {
    if crate::archive::split_archive_path(path)?.is_some() {
        return crate::archive::create_archive_file(path.to_string(), name.to_string());
    }

    validate_name(name)?;
    let parent = validate_existing_path_no_resolve(path)?;
    let new_path = parent.join(name);
    fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&new_path)
        .map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                format!("File already exists: {name}")
            } else {
                format!("Failed to create file: {e}")
            }
        })?;
    Ok(new_path.to_string_lossy().to_string())
}

pub fn delete_entry(path: &str) -> Result<(), String> {
    if crate::archive::is_archive_virtual_path(path) {
        return crate::archive::delete_archive_entry(path);
    }

    if crate::recycle_bin::is_recycle_bin_item_path(Path::new(path)) {
        return crate::recycle_bin::delete_recycle_item(path);
    }

    let path_buf = validate_path_no_follow(path)?;
    let lstat = fs::symlink_metadata(&path_buf).map_err(|e| format!("Failed to stat path: {e}"))?;
    if lstat.file_type().is_symlink() {
        if crate::utils::link_is_dir(&lstat.file_type()) {
            fs::remove_dir(&path_buf)
                .map_err(|e| format!("Failed to delete directory symlink: {}", e))?;
        } else {
            fs::remove_file(&path_buf).map_err(|e| format!("Failed to delete symlink: {}", e))?;
        }
    } else if lstat.is_dir() {
        delete_filesystem_entry(&path_buf, true)
            .map_err(|e| format!("Failed to delete directory: {e}"))?;
    } else {
        delete_filesystem_entry(&path_buf, false)
            .map_err(|e| format!("Failed to delete file: {e}"))?;
    }
    Ok(())
}

fn delete_filesystem_entry(path: &Path, is_dir: bool) -> io::Result<()> {
    let result = if is_dir {
        fs::remove_dir_all(path)
    } else {
        fs::remove_file(path)
    };

    match result {
        Ok(()) => Ok(()),
        Err(error) => delete_filesystem_entry_after_error(path, is_dir, error),
    }
}

#[cfg(windows)]
fn delete_filesystem_entry_after_error(
    path: &Path,
    is_dir: bool,
    original_error: io::Error,
) -> io::Result<()> {
    if original_error.kind() != io::ErrorKind::PermissionDenied {
        return Err(original_error);
    }

    clear_readonly_attributes_for_delete(path);

    let retry = if is_dir {
        fs::remove_dir_all(path)
    } else {
        fs::remove_file(path)
    };

    match retry {
        Ok(()) => Ok(()),
        Err(retry_error) if retry_error.kind() == io::ErrorKind::PermissionDenied => {
            delete_with_shell_permanently(path).map_err(|_| retry_error)
        }
        Err(retry_error) => Err(retry_error),
    }
}

#[cfg(not(windows))]
fn delete_filesystem_entry_after_error(
    _path: &Path,
    _is_dir: bool,
    original_error: io::Error,
) -> io::Result<()> {
    Err(original_error)
}

#[cfg(windows)]
#[allow(clippy::permissions_set_readonly_false)]
fn clear_readonly_attributes_for_delete(path: &Path) {
    fn clear_one(path: &Path) {
        let Ok(metadata) = fs::symlink_metadata(path) else {
            return;
        };
        if metadata.file_type().is_symlink() {
            return;
        }

        let mut permissions = metadata.permissions();
        if permissions.readonly() {
            permissions.set_readonly(false);
            let _ = fs::set_permissions(path, permissions);
        }
    }

    let Ok(metadata) = fs::symlink_metadata(path) else {
        return;
    };
    if metadata.is_dir() && !metadata.file_type().is_symlink() {
        if let Ok(entries) = fs::read_dir(path) {
            for entry in entries.flatten() {
                let child = entry.path();
                let Ok(child_metadata) = fs::symlink_metadata(&child) else {
                    clear_one(&child);
                    continue;
                };

                if child_metadata.is_dir() && !child_metadata.file_type().is_symlink() {
                    clear_readonly_attributes_for_delete(&child);
                } else {
                    clear_one(&child);
                }
            }
        }
    }

    clear_one(path);
}

#[cfg(windows)]
fn delete_with_shell_permanently(path: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::UI::Shell::{
        SHFileOperationW, FOF_NOCONFIRMATION, FOF_NOERRORUI, FOF_SILENT, FO_DELETE, SHFILEOPSTRUCTW,
    };

    let from: Vec<u16> = path.as_os_str().encode_wide().chain([0, 0]).collect();
    let mut operation = SHFILEOPSTRUCTW {
        hwnd: null_mut(),
        wFunc: FO_DELETE,
        pFrom: from.as_ptr(),
        pTo: null(),
        // The flags of this structure are 16 bits wide; these three fit.
        fFlags: (FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT) as u16,
        fAnyOperationsAborted: 0,
        hNameMappings: null_mut(),
        lpszProgressTitle: null(),
    };

    let result = unsafe { SHFileOperationW(&mut operation) };
    if result == 0 && operation.fAnyOperationsAborted == 0 {
        return Ok(());
    }

    if result != 0 {
        return Err(io::Error::from_raw_os_error(result));
    }

    Err(io::Error::new(
        io::ErrorKind::Interrupted,
        "delete operation was aborted",
    ))
}

pub fn move_to_trash(paths: &[String]) -> Result<Vec<String>, String> {
    let previous_recycle_paths = crate::recycle_bin::recycle_bin_data_path_set();
    let mut trashed_original_paths = Vec::new();
    let mut failures = Vec::new();
    let mut trash_unavailable = false;

    // Archive entries are deleted together, so an engine archive changes
    // once for the whole selection instead of once per entry.
    let (archive_paths, local_paths): (Vec<String>, Vec<String>) = paths
        .iter()
        .cloned()
        .partition(|path| crate::archive::is_archive_virtual_path(path));
    if !archive_paths.is_empty() {
        failures.extend(crate::archive::delete_archive_entries(&archive_paths));
    }

    // Keep going past a failed item so one locked or missing file does not
    // abandon the rest of the selection; report every failure at the end.
    for path in &local_paths {
        match trash_local(path) {
            Ok(original) => trashed_original_paths.push(original),
            Err(failure) => {
                trash_unavailable |= failure.trash_unavailable;
                failures.push(failure.message);
            }
        }
    }

    if !failures.is_empty() {
        let message = failures.join("; ");
        return Err(if trash_unavailable {
            format!("TRASH_UNAVAILABLE: {message}")
        } else {
            message
        });
    }

    if trashed_original_paths.is_empty() {
        return Ok(Vec::new());
    }

    Ok(crate::recycle_bin::recycle_bin_paths_for_originals(
        &trashed_original_paths,
        &previous_recycle_paths,
    ))
}

/// Moves each path to the Recycle Bin and answers, path by path in the order given, what became
/// of it: the Recycle Bin item it went to (`None` when it is not found there) or why it was not
/// moved. Unlike [`move_to_trash`], a path that fails does not hide what was done with the others.
pub fn move_to_trash_each(paths: &[String]) -> Vec<PathOutcome> {
    let previous_recycle_paths = crate::recycle_bin::recycle_bin_data_path_set();
    let mut outcomes: Vec<PathOutcome> = paths
        .iter()
        .map(|path| PathOutcome::done(path, None))
        .collect();

    // Archive entries are deleted together, as in `move_to_trash`. The archive
    // does not say which of its entries failed, so a failure counts for each.
    let archive_indices: Vec<usize> = (0..paths.len())
        .filter(|&index| crate::archive::is_archive_virtual_path(&paths[index]))
        .collect();
    if !archive_indices.is_empty() {
        let archive_paths: Vec<String> = archive_indices
            .iter()
            .map(|&index| paths[index].clone())
            .collect();
        let errors = crate::archive::delete_archive_entries(&archive_paths);
        if !errors.is_empty() {
            let message = errors.join("; ");
            for &index in &archive_indices {
                outcomes[index].error = Some(message.clone());
            }
        }
    }

    let mut trashed: Vec<(usize, String)> = Vec::new();
    for (index, path) in paths.iter().enumerate() {
        if crate::archive::is_archive_virtual_path(path) {
            continue;
        }
        match trash_local(path) {
            Ok(original) => trashed.push((index, original)),
            // With the mark `move_to_trash` puts before its message, so that
            // the app can offer a permanent delete where there is no Recycle Bin.
            Err(failure) => {
                outcomes[index].error = Some(if failure.trash_unavailable {
                    format!("TRASH_UNAVAILABLE: {}", failure.message)
                } else {
                    failure.message
                })
            }
        }
    }

    if !trashed.is_empty() {
        let originals: Vec<String> = trashed.iter().map(|(_, path)| path.clone()).collect();
        let items = crate::recycle_bin::recycle_bin_items_for_originals(
            &originals,
            &previous_recycle_paths,
        );
        for ((index, _), item) in trashed.into_iter().zip(items) {
            outcomes[index].result = item;
        }
    }

    outcomes
}

struct TrashFailure {
    message: String,
    /// The Recycle Bin refused the path, rather than the path being invalid.
    trash_unavailable: bool,
}

/// Moves one local path to the Recycle Bin and returns the checked path it had.
fn trash_local(path: &str) -> Result<String, TrashFailure> {
    let validated = validate_path_no_follow(path).map_err(|message| TrashFailure {
        message,
        trash_unavailable: false,
    })?;
    trash::delete(&validated).map_err(|error| TrashFailure {
        message: format!("{}: {error}", validated.display()),
        trash_unavailable: true,
    })?;
    Ok(validated.to_string_lossy().to_string())
}

// ============================================================================
// Rename
// ============================================================================

pub fn rename_entry(path: &str, new_name: &str) -> Result<String, String> {
    if crate::archive::is_archive_virtual_path(path) {
        return crate::archive::rename_archive_entry(path.to_string(), new_name.to_string());
    }

    validate_name(new_name)?;
    let path_buf = validate_path_no_follow(path)?;
    let parent = path_buf
        .parent()
        .ok_or_else(|| "Cannot get parent directory".to_string())?;
    let new_path = parent.join(new_name);
    if new_path == path_buf {
        return Ok(new_path.to_string_lossy().to_string());
    }

    let same_target_on_case_insensitive_fs =
        path_collision_key(&path_buf) == path_collision_key(&new_path);
    if path_exists_no_follow(&new_path) && !same_target_on_case_insensitive_fs {
        return Err(format!(
            "A file or directory with that name already exists: {new_name}"
        ));
    }

    if same_target_on_case_insensitive_fs && path_exists_no_follow(&new_path) {
        let temp_path = move_to_unique_rename_temp(&path_buf, parent, 0)?;
        if let Err(e) = rename_no_replace(&temp_path, &new_path) {
            let _ = rename_no_replace(&temp_path, &path_buf);
            return Err(format!("Failed to rename: {e}"));
        }
    } else {
        rename_no_replace(&path_buf, &new_path).map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                format!("A file or directory with that name already exists: {new_name}")
            } else {
                format!("Failed to rename: {e}")
            }
        })?;
    }
    Ok(new_path.to_string_lossy().to_string())
}

pub fn batch_rename(entries: Vec<RenameRequest>) -> Result<Vec<String>, String> {
    if entries.is_empty() {
        return Ok(Vec::new());
    }

    let mut plans: Vec<RenamePlan> = Vec::with_capacity(entries.len());
    let mut source_keys = HashSet::new();
    let mut final_keys = HashSet::new();

    for req in &entries {
        validate_name(&req.new_name)?;
        let source_path = validate_path_no_follow(&req.path)?;
        let parent = source_path
            .parent()
            .ok_or_else(|| "Cannot get parent directory".to_string())?;
        let final_path = parent.join(&req.new_name);
        let source_key = path_collision_key(&source_path);
        let final_key = path_collision_key(&final_path);

        if !source_keys.insert(source_key) {
            return Err(format!("Duplicate source in batch rename: {}", req.path));
        }
        if !final_keys.insert(final_key) {
            return Err(format!(
                "Two selected files would be renamed to the same name: {}",
                req.new_name
            ));
        }

        plans.push(RenamePlan {
            source_path,
            temp_path: None,
            final_path,
        });
    }

    for plan in &plans {
        let final_key = path_collision_key(&plan.final_path);
        if path_exists_no_follow(&plan.final_path) && !source_keys.contains(&final_key) {
            let name = plan.final_path.file_name().map_or_else(
                || plan.final_path.to_string_lossy().to_string(),
                |n| n.to_string_lossy().to_string(),
            );
            return Err(format!(
                "A file or directory with that name already exists: {name}"
            ));
        }
    }

    // Deepest entries first, one depth at a time: a folder is renamed only
    // when everything inside it has its new name. In the order given, a
    // folder renamed before its entries took their old paths away.
    let depth = |plan: &RenamePlan| plan.source_path.components().count();
    let mut depths: Vec<usize> = plans.iter().map(depth).collect();
    depths.sort_unstable_by(|a, b| b.cmp(a));
    depths.dedup();
    let mut done: Vec<Vec<usize>> = Vec::new();
    for at in depths {
        let group: Vec<usize> = (0..plans.len())
            .filter(|&index| depth(&plans[index]) == at)
            .collect();
        if let Err(error) = rename_group(&mut plans, &group) {
            // The entries renamed before, inside the folders of this group,
            // get their names back too.
            let mut failures = Vec::new();
            for earlier in done.iter().rev() {
                let renamed: Vec<(PathBuf, PathBuf)> = earlier
                    .iter()
                    .map(|&index| {
                        (
                            plans[index].final_path.clone(),
                            plans[index].source_path.clone(),
                        )
                    })
                    .collect();
                put_back(&renamed, &mut failures);
            }
            if failures.is_empty() {
                return Err(error);
            }
            return Err(format!(
                "{error}. Some paths could not be restored: {}",
                failures.join("; ")
            ));
        }
        done.push(group);
    }

    // Each entry's path as it is now: under the new names of the folders
    // above it that were renamed with it.
    let renamed_folders: Vec<(PathBuf, PathBuf)> = {
        let mut folders: Vec<(PathBuf, PathBuf)> = plans
            .iter()
            .map(|plan| (plan.source_path.clone(), plan.final_path.clone()))
            .collect();
        folders.sort_by_key(|(source, _)| std::cmp::Reverse(source.components().count()));
        folders
    };
    Ok(plans
        .into_iter()
        .map(|plan| {
            let mut path = plan.final_path;
            for (source, renamed) in &renamed_folders {
                // Only a folder the entry was in. The test is on the path
                // the entry had: its new path can be the old name of an
                // entry beside it (a chain, a swap), which is no folder
                // above it and used to be taken for one.
                let was_above = *source != plan.source_path && plan.source_path.starts_with(source);
                if was_above {
                    if let Ok(below) = path.strip_prefix(source) {
                        path = renamed.join(below);
                    }
                }
            }
            path.to_string_lossy().to_string()
        })
        .collect())
}

/// Renames the entries `group` of `plans`, which lie at one depth: all to
/// spare names first, so that names can be swapped or handed on, then each
/// to its new name. When one fails, all of them have their old names again.
fn rename_group(plans: &mut [RenamePlan], group: &[usize]) -> Result<(), String> {
    // Phase 1: move all to temp names
    let mut moved_to_temp: Vec<(PathBuf, PathBuf)> = Vec::new();
    for &idx in group {
        let plan = &mut plans[idx];
        let parent = plan
            .source_path
            .parent()
            .ok_or_else(|| "Cannot get parent directory".to_string())?;
        match move_to_unique_rename_temp(&plan.source_path, parent, idx) {
            Ok(temp_path) => {
                moved_to_temp.push((temp_path.clone(), plan.source_path.clone()));
                plan.temp_path = Some(temp_path);
            }
            Err(e) => {
                let mut recovery_failures = Vec::new();
                for (temp, source) in moved_to_temp.iter().rev() {
                    if let Err(rollback_err) = rename_no_replace(temp, source) {
                        recovery_failures.push(rollback_detail(temp, source, &rollback_err));
                    }
                }
                if recovery_failures.is_empty() {
                    return Err(e);
                }
                return Err(format!(
                    "{}. Some paths could not be restored: {}",
                    e,
                    recovery_failures.join("; ")
                ));
            }
        }
    }

    // Phase 2: move from temp to final names
    let mut finalized: Vec<(PathBuf, PathBuf)> = Vec::new();
    for &idx in group {
        let plan = &plans[idx];
        let temp_path = plan
            .temp_path
            .as_ref()
            .ok_or_else(|| "Batch rename temp path was not prepared".to_string())?;
        if let Err(e) = finalize_rename(temp_path, &plan.final_path) {
            let mut recovery_failures = Vec::new();
            put_back(&finalized, &mut recovery_failures);
            for &remaining in group {
                let remaining = &plans[remaining];
                if let Some(temp_path) = remaining.temp_path.as_ref() {
                    if path_exists_no_follow(temp_path) {
                        if let Err(rollback_err) =
                            rename_no_replace(temp_path, &remaining.source_path)
                        {
                            recovery_failures.push(rollback_detail(
                                temp_path,
                                &remaining.source_path,
                                &rollback_err,
                            ));
                        }
                    }
                }
            }
            return Err(batch_rename_recovery_error(&e, recovery_failures));
        }
        finalized.push((plan.final_path.clone(), plan.source_path.clone()));
    }
    Ok(())
}

/// Gives the entries `(where it is now, the name it had)` their names back,
/// each by way of a spare name: put straight back, B could not return to A
/// while A's entry sat at B, and swapped or chained names stayed as they
/// were. What cannot be put back is added to `failures`.
fn put_back(renamed: &[(PathBuf, PathBuf)], failures: &mut Vec<String>) {
    let mut spare: Vec<(PathBuf, &PathBuf)> = Vec::new();
    for (idx, (now, source)) in renamed.iter().enumerate().rev() {
        let Some(parent) = source.parent() else {
            continue;
        };
        match move_to_unique_rename_temp(now, parent, idx) {
            Ok(temp) => spare.push((temp, source)),
            Err(error) => failures.push(format!(
                "{} -> {} ({error})",
                now.display(),
                source.display()
            )),
        }
    }
    for (temp, source) in spare {
        if let Err(error) = rename_no_replace(&temp, source) {
            failures.push(rollback_detail(&temp, source, &error));
        }
    }
}

// ============================================================================
// Directory Tree / Info
// ============================================================================

pub fn list_subdirectories(path: &str) -> Result<Vec<TreeNode>, String> {
    if crate::recycle_bin::is_recycle_bin_path(path) {
        return Ok(Vec::new());
    }

    let path_buf = validate_existing_path_no_resolve(path)?;
    if !path_buf.is_dir() {
        return Err(format!("Path is not a directory: {path}"));
    }

    let mut nodes: Vec<TreeNode> = Vec::new();
    let read_dir = fs::read_dir(&path_buf).map_err(|e| format!("Failed to read directory: {e}"))?;

    for entry in read_dir.flatten() {
        if let Ok(file_type) = entry.file_type() {
            let entry_path = entry.path();
            // Junctions and directory symlinks list as folders in the pane;
            // the tree must show them too.
            let is_dir = file_type.is_dir()
                || (file_type.is_symlink() && fs::metadata(&entry_path).is_ok_and(|m| m.is_dir()));
            if is_dir {
                let name = entry_path
                    .file_name()
                    .map(|n| n.to_string_lossy().to_string())
                    .unwrap_or_default();
                if name.starts_with('.') {
                    continue;
                }
                let has_children = fs::read_dir(&entry_path).is_ok_and(|entries| {
                    entries
                        .filter_map(std::result::Result::ok)
                        .any(|e| e.file_type().is_ok_and(|ft| ft.is_dir()))
                });
                nodes.push(TreeNode {
                    name,
                    path: entry_path.to_string_lossy().to_string(),
                    has_children,
                    children: Vec::new(),
                });
            }
        }
    }
    nodes.sort_by_cached_key(|node| crate::native_accel::case_fold_for_sort(&node.name));
    Ok(nodes)
}

pub fn get_entry_info_simple(path: &str) -> Result<FileEntry, String> {
    if crate::recycle_bin::is_recycle_bin_path(path) {
        return Ok(crate::recycle_bin::recycle_bin_entry());
    }

    let path_buf = validate_path_no_follow(path)?;
    get_file_entry(&path_buf).ok_or_else(|| "Failed to get file info".to_string())
}

// ============================================================================
// Private helpers
// ============================================================================

fn unique_rename_temp_path(parent: &Path, idx: usize) -> Result<PathBuf, String> {
    let mut random = [0u8; 16];
    getrandom::fill(&mut random)
        .map_err(|e| format!("Failed to generate secure temporary name: {e}"))?;
    let token = random
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect::<String>();
    Ok(parent.join(format!(".simplefile-rename-tmp-{idx}-{token}")))
}

fn rename_no_replace(source: &Path, destination: &Path) -> std::io::Result<()> {
    rename_exclusive(source, destination)
}

#[cfg(test)]
thread_local! {
    static FAIL_FINALIZING: std::cell::RefCell<Option<String>> = const { std::cell::RefCell::new(None) };
}

/// The rename that gives an entry the name `name` fails once, on this thread.
#[cfg(test)]
fn fail_finalizing(name: &str) {
    FAIL_FINALIZING.with(|failing| *failing.borrow_mut() = Some(name.to_string()));
}

/// A batch's rename to a final name.
fn finalize_rename(temp: &Path, final_path: &Path) -> std::io::Result<()> {
    #[cfg(test)]
    if FAIL_FINALIZING.with(|failing| {
        let mut failing = failing.borrow_mut();
        let hit = failing.as_deref() == final_path.file_name().and_then(|name| name.to_str());
        if hit {
            *failing = None;
        }
        hit
    }) {
        return Err(std::io::Error::other("injected: the name is refused"));
    }
    rename_no_replace(temp, final_path)
}

fn move_to_unique_rename_temp(source: &Path, parent: &Path, idx: usize) -> Result<PathBuf, String> {
    for _ in 0..128 {
        let candidate = unique_rename_temp_path(parent, idx)?;
        match rename_no_replace(source, &candidate) {
            Ok(()) => return Ok(candidate),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(format!("Failed to prepare rename: {e}")),
        }
    }
    Err("Failed to choose a unique temporary rename path".to_string())
}

fn rollback_detail(from: &Path, to: &Path, error: &std::io::Error) -> String {
    format!("{} -> {} ({})", from.display(), to.display(), error)
}

fn batch_rename_recovery_error(
    phase_error: &std::io::Error,
    recovery_failures: Vec<String>,
) -> String {
    if recovery_failures.is_empty() {
        format!("Failed to finish batch rename: {phase_error}")
    } else {
        format!(
            "Failed to finish batch rename: {}. Some paths could not be restored: {}",
            phase_error,
            recovery_failures.join("; ")
        )
    }
}

#[cfg(test)]
mod batch_rename_tests {
    use super::{batch_rename, RenameRequest};
    use std::fs;
    use std::path::{Path, PathBuf};

    fn scratch(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "simplefile-batch-rename-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn rename(path: &Path, new_name: &str) -> RenameRequest {
        RenameRequest {
            path: path.to_string_lossy().into_owned(),
            new_name: new_name.to_string(),
        }
    }

    /// F19 of the audit of 2026-12-09. One entry takes the name another had
    /// (a chain, or a swap). The files were renamed rightly, but the paths
    /// answered were not: the name an entry got was taken for a folder that
    /// was renamed above it, and rewritten once more. Labels and Undo go by
    /// these paths.
    #[test]
    fn a_batch_answers_with_the_path_each_entry_has_when_names_are_handed_on() {
        let dir = scratch("handed-on");
        for name in ["a", "aa", "x", "y"] {
            fs::write(dir.join(name), name).unwrap();
        }

        let renamed = batch_rename(vec![
            // A chain: a takes the name aa had.
            rename(&dir.join("a"), "aa"),
            rename(&dir.join("aa"), "aaa"),
            // A swap.
            rename(&dir.join("x"), "y"),
            rename(&dir.join("y"), "x"),
        ])
        .unwrap();

        let expected: Vec<String> = ["aa", "aaa", "y", "x"]
            .iter()
            .map(|name| dir.join(name).to_string_lossy().to_string())
            .collect();
        assert_eq!(renamed, expected);
        assert_eq!(fs::read_to_string(dir.join("aa")).unwrap(), "a");
        assert_eq!(fs::read_to_string(dir.join("aaa")).unwrap(), "aa");
        assert_eq!(fs::read_to_string(dir.join("y")).unwrap(), "x");
        assert_eq!(fs::read_to_string(dir.join("x")).unwrap(), "y");
        let _ = fs::remove_dir_all(dir);
    }

    /// A folder that takes the name of a folder renamed with it: what is
    /// below each is answered under its own folder's new name.
    #[test]
    fn a_batch_answers_for_entries_below_folders_that_handed_their_names_on() {
        let dir = scratch("folders-handed-on");
        fs::create_dir_all(dir.join("one")).unwrap();
        fs::create_dir_all(dir.join("two")).unwrap();
        fs::write(dir.join("one").join("f.txt"), "in one").unwrap();
        fs::write(dir.join("two").join("g.txt"), "in two").unwrap();

        let renamed = batch_rename(vec![
            rename(&dir.join("one"), "two"),
            rename(&dir.join("two"), "three"),
            rename(&dir.join("one").join("f.txt"), "f2.txt"),
            rename(&dir.join("two").join("g.txt"), "g2.txt"),
        ])
        .unwrap();

        let expected: Vec<String> = [
            dir.join("two"),
            dir.join("three"),
            dir.join("two").join("f2.txt"),
            dir.join("three").join("g2.txt"),
        ]
        .iter()
        .map(|path| path.to_string_lossy().to_string())
        .collect();
        assert_eq!(renamed, expected);
        assert_eq!(
            fs::read_to_string(dir.join("two").join("f2.txt")).unwrap(),
            "in one"
        );
        assert_eq!(
            fs::read_to_string(dir.join("three").join("g2.txt")).unwrap(),
            "in two"
        );
        let _ = fs::remove_dir_all(dir);
    }

    /// A rename that fails after others got their new names puts them all
    /// back, also names that were swapped or handed on in a chain: each goes
    /// by way of a spare name. Put straight back, B could not return to A
    /// while A's file sat at B, and the two stayed swapped.
    #[test]
    fn a_failed_batch_puts_swapped_and_chained_names_back() {
        let dir = scratch("rollback");
        for (name, content) in [
            ("a", "was a"),
            ("b", "was b"),
            ("c", "was c"),
            ("x", "was x"),
        ] {
            fs::write(dir.join(name), content).unwrap();
        }
        super::fail_finalizing("y");

        let failed = batch_rename(vec![
            // A swap, and a chain behind it.
            rename(&dir.join("a"), "b"),
            rename(&dir.join("b"), "a"),
            rename(&dir.join("c"), "d"),
            rename(&dir.join("x"), "y"),
        ]);

        assert!(failed.is_err());
        for (name, content) in [
            ("a", "was a"),
            ("b", "was b"),
            ("c", "was c"),
            ("x", "was x"),
        ] {
            assert_eq!(
                fs::read_to_string(dir.join(name)).unwrap(),
                content,
                "{name}"
            );
        }
        assert_eq!(
            fs::read_dir(&dir).unwrap().count(),
            4,
            "a spare name was left"
        );
        let _ = fs::remove_dir_all(dir);
    }

    /// A folder and entries inside it are renamed in one batch, as a
    /// recursive Advanced Rename asks: the entries first, while the folder
    /// still has its name. Renamed in the order given, the folder went first
    /// and nothing inside it was found under its old path. The names come
    /// back as they are afterwards, in the order asked.
    #[test]
    fn a_folder_and_what_is_inside_it_are_renamed_together() {
        let dir = scratch("nested");
        let trip = dir.join("Trip 2024");
        fs::create_dir_all(trip.join("day 1")).unwrap();
        fs::write(trip.join("img 1.jpg"), b"one").unwrap();
        fs::write(trip.join("day 1").join("img 2.jpg"), b"two").unwrap();

        let renamed = batch_rename(vec![
            rename(&trip, "Trip_2024"),
            rename(&trip.join("img 1.jpg"), "img_1.jpg"),
            rename(&trip.join("day 1"), "day_1"),
            rename(&trip.join("day 1").join("img 2.jpg"), "img_2.jpg"),
        ])
        .expect("the folder and its entries are renamed");

        let new_trip = dir.join("Trip_2024");
        assert_eq!(
            renamed,
            [
                new_trip.clone(),
                new_trip.join("img_1.jpg"),
                new_trip.join("day_1"),
                new_trip.join("day_1").join("img_2.jpg"),
            ]
            .map(|path| path.to_string_lossy().into_owned())
        );
        assert_eq!(fs::read(new_trip.join("img_1.jpg")).unwrap(), b"one");
        assert_eq!(
            fs::read(new_trip.join("day_1").join("img_2.jpg")).unwrap(),
            b"two"
        );
        assert!(!trip.exists());
        let _ = fs::remove_dir_all(dir);
    }

    /// When the folder's own rename fails, what was renamed inside it gets
    /// its old names back too.
    #[test]
    fn a_failed_folder_rename_puts_its_entries_back() {
        let dir = scratch("nested-rollback");
        let trip = dir.join("Trip 2024");
        fs::create_dir_all(&trip).unwrap();
        fs::write(trip.join("img 1.jpg"), b"one").unwrap();
        super::fail_finalizing("Trip_2024");

        let failed = batch_rename(vec![
            rename(&trip, "Trip_2024"),
            rename(&trip.join("img 1.jpg"), "img_1.jpg"),
        ]);

        assert!(failed.is_err());
        assert_eq!(fs::read(trip.join("img 1.jpg")).unwrap(), b"one");
        assert_eq!(fs::read_dir(&trip).unwrap().count(), 1);
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 1);
        let _ = fs::remove_dir_all(dir);
    }
}

#[cfg(all(test, windows))]
mod tests {
    use super::{delete_entry, move_to_trash, move_to_trash_each, preserve_basic_metadata};
    use std::fs;
    use std::path::Path;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir(label: &str) -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("system time after unix epoch")
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-file-ops-{label}-{}-{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&path).expect("create temp dir");
        path
    }

    /// Undo of a made junction sends it to the Recycle Bin: the link goes, the
    /// folder it points to and the files in it stay.
    #[test]
    fn recycling_a_junction_keeps_its_folder_and_files() {
        let dir = temp_dir("junction-recycle");
        let target = dir.join("target");
        fs::create_dir_all(&target).expect("create target");
        fs::write(target.join("kept.txt"), b"kept").expect("write file");
        let link = dir.join("link");
        crate::links::make_junction(&link, &target).expect("make the junction");

        let recycled = move_to_trash(&[link.to_string_lossy().into_owned()]);

        let link_gone = fs::symlink_metadata(&link).is_err();
        let kept = fs::read(target.join("kept.txt")).ok();
        let _ = fs::remove_dir(&link);
        let _ = fs::remove_dir_all(&dir);
        assert!(recycled.is_ok(), "{recycled:?}");
        assert!(link_gone, "the link went to the Recycle Bin");
        assert_eq!(
            kept.as_deref(),
            Some(&b"kept"[..]),
            "its folder and files stay"
        );
    }

    /// Deleting a folder junction removes the link and leaves its folder. Taken
    /// for a file's link, it was removed with `remove_file`, which Windows
    /// refuses for a folder link: the delete always failed.
    #[test]
    fn deleting_a_folder_junction_removes_the_link_and_keeps_its_folder() {
        let dir = temp_dir("junction-delete");
        let target = dir.join("target");
        fs::create_dir_all(&target).expect("create target");
        fs::write(target.join("kept.txt"), b"kept").expect("write file");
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

        delete_entry(&link.to_string_lossy()).expect("the link is deleted");

        assert!(
            fs::symlink_metadata(&link).is_err(),
            "the link is still there"
        );
        assert_eq!(
            fs::read(target.join("kept.txt")).expect("its folder stays"),
            b"kept"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[allow(clippy::permissions_set_readonly_false)]
    fn clear_readonly(path: &Path) {
        if let Ok(metadata) = fs::metadata(path) {
            let mut permissions = metadata.permissions();
            if permissions.readonly() {
                permissions.set_readonly(false);
                let _ = fs::set_permissions(path, permissions);
            }
        }
    }

    fn set_readonly(path: &Path) {
        let mut permissions = fs::metadata(path).expect("metadata").permissions();
        permissions.set_readonly(true);
        fs::set_permissions(path, permissions).expect("set readonly");
    }

    #[test]
    fn copy_readonly_file_sets_timestamps_before_permissions() {
        let root = temp_dir("readonly-copy");
        let src = root.join("source.txt");
        let dst = root.join("destination.txt");
        fs::write(&src, b"readonly payload").expect("write source");
        let mut permissions = fs::metadata(&src).expect("source metadata").permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&src, permissions).expect("make source readonly");

        fs::write(&dst, b"readonly payload").expect("write destination");
        preserve_basic_metadata(&src, &dst).expect("preserve metadata on readonly file");

        assert_eq!(
            fs::read(&dst).expect("read destination"),
            b"readonly payload"
        );
        assert!(fs::metadata(&dst)
            .expect("destination metadata")
            .permissions()
            .readonly());

        clear_readonly(&src);
        clear_readonly(&dst);
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn delete_entry_outside_a_real_recycle_root_never_touches_siblings() {
        // A folder whose name merely contains "$Recycle.Bin" is an ordinary
        // folder: deleting "Archive.zip" must not also remove "AIchive.zip".
        let root = temp_dir("not-a-recycle-root").join("$Recycle.Bin-old");
        fs::create_dir_all(&root).unwrap();
        let archive = root.join("Archive.zip");
        let lookalike = root.join("AIchive.zip");
        fs::write(&archive, b"zip").unwrap();
        fs::write(&lookalike, b"other").unwrap();

        delete_entry(&archive.to_string_lossy()).expect("delete the archive");

        assert!(!archive.exists());
        assert!(lookalike.exists(), "unrelated sibling was deleted");
        let _ = fs::remove_dir_all(root.parent().unwrap());
    }

    #[test]
    fn delete_entry_of_missing_path_is_an_error_even_near_recycle_bin() {
        let root = temp_dir("missing-recycle").join("$Recycle.Bin-copy");
        fs::create_dir_all(&root).unwrap();
        let missing = root.join("$Rnothing.txt");
        assert!(delete_entry(&missing.to_string_lossy()).is_err());
        let _ = fs::remove_dir_all(root.parent().unwrap());
    }

    #[test]
    fn move_to_trash_reports_every_failed_path_instead_of_stopping_at_the_first() {
        let root = temp_dir("trash-missing");
        let first = root.join("missing-one.txt");
        let second = root.join("missing-two.txt");
        let error = move_to_trash(&[
            first.to_string_lossy().to_string(),
            second.to_string_lossy().to_string(),
        ])
        .expect_err("missing paths cannot be trashed");
        assert!(error.contains("missing-one.txt"), "{error}");
        assert!(error.contains("missing-two.txt"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn move_to_trash_each_answers_for_every_path_in_order() {
        let root = temp_dir("trash-each");
        let first = root.join("missing-one.txt").to_string_lossy().to_string();
        let second = root.join("missing-two.txt").to_string_lossy().to_string();

        let outcomes = move_to_trash_each(&[first.clone(), second.clone()]);

        assert_eq!(outcomes.len(), 2);
        assert_eq!(outcomes[0].path, first);
        assert_eq!(outcomes[1].path, second);
        for outcome in &outcomes {
            assert_eq!(outcome.result, None);
            let error = outcome
                .error
                .as_deref()
                .expect("a missing path is not trashed");
            assert!(error.contains(&outcome.path), "{error}");
        }
        assert!(move_to_trash_each(&[]).is_empty());
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn delete_entry_removes_readonly_directory_tree() {
        let root = temp_dir("readonly-delete");
        let target = root.join("target");
        let nested = target.join("nested");
        let readonly_file = nested.join("readonly.txt");
        fs::create_dir_all(&nested).expect("create nested directory");
        fs::write(&readonly_file, b"readonly payload").expect("write readonly file");
        set_readonly(&readonly_file);
        set_readonly(&nested);
        set_readonly(&target);

        delete_entry(&target.to_string_lossy()).expect("delete readonly directory tree");

        assert!(!target.exists());
        let _ = fs::remove_dir_all(root);
    }
}
