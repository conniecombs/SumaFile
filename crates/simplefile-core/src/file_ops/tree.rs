//! A folder's own mtime says nothing about a grandchild being added. Enumerate
//! direct children on each expansion and reuse only the unchanged children's
//! expander hints. On NTFS a parent enumeration can carry an older timestamp
//! than a query against the child itself.
use crate::models::TreeNode;
use crate::utils::{is_network_path, validate_existing_path_no_resolve};
use std::collections::HashMap;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime};

#[derive(Debug, Clone, Copy)]
struct Hint {
    modified: SystemTime,
    checked: Instant,
    expandable: bool,
}

#[derive(Debug, Clone, Default)]
pub struct TreeHints(Arc<HashMap<PathBuf, Hint>>);

impl TreeHints {
    pub fn estimated_bytes(&self) -> usize {
        self.0.capacity() * (std::mem::size_of::<(PathBuf, Hint)>() + 2)
            + self.0.keys().map(|path| path.capacity()).sum::<usize>()
            + 64
    }
}

pub fn list_subdirectories(path: &str) -> Result<Vec<TreeNode>, String> {
    list_subdirectories_with_hints(path, &mut TreeHints::default())
}

pub fn list_subdirectories_with_hints(
    path: &str,
    hints: &mut TreeHints,
) -> Result<Vec<TreeNode>, String> {
    if crate::recycle_bin::is_recycle_bin_path(path) {
        return Ok(Vec::new());
    }
    let folder = validate_existing_path_no_resolve(path)?;
    if !folder.is_dir() {
        return Err(format!("Path is not a directory: {path}"));
    }
    tree_children(&folder, hints, &AtomicBool::new(false))
        .map_err(|error| format!("Failed to read directory: {error}"))
}

fn active(cancel: &AtomicBool) -> io::Result<()> {
    if cancel.load(Ordering::Relaxed) {
        return Err(io::ErrorKind::Interrupted.into());
    }
    Ok(())
}

pub(super) fn tree_children(
    dir: &Path,
    hints: &mut TreeHints,
    cancel: &AtomicBool,
) -> io::Result<Vec<TreeNode>> {
    active(cancel)?;
    collect_children(dir, hints, cancel, is_network_path(dir))
}

fn collect_children(
    dir: &Path,
    hints: &mut TreeHints,
    cancel: &AtomicBool,
    remote: bool,
) -> io::Result<Vec<TreeNode>> {
    let mut nodes = Vec::new();
    let mut updated = HashMap::new();
    for entry in fs::read_dir(dir)?.flatten() {
        active(cancel)?;
        let Some(name) = tree_folder_name(&entry) else {
            continue;
        };
        let path = entry.path();
        // A share, a junction or an offline placeholder can lead to another
        // provider. Let the user expand it explicitly. Never open it just to
        // decide whether to draw an arrow in its parent's listing.
        let modified = if remote || entry.metadata().is_ok_and(|meta| opaque(&meta)) {
            None
        } else {
            fs::symlink_metadata(&path)
                .ok()
                .filter(|meta| !opaque(meta))
                .and_then(|meta| meta.modified().ok())
        };
        let has_children = if let Some(modified) = modified {
            let old = hints.0.get(&path).filter(|hint| {
                hint.modified == modified && hint.checked.elapsed() < Duration::from_secs(30)
            });
            let hint = match old {
                Some(hint) => Some(*hint),
                None => probe_child(&path, cancel)?.map(|expandable| Hint {
                    modified,
                    checked: Instant::now(),
                    expandable,
                }),
            };
            if let Some(hint) = hint {
                if updated.len() < 16_384 {
                    updated.insert(path.clone(), hint);
                }
                hint.expandable
            } else {
                true
            }
        } else {
            true
        };
        nodes.push(TreeNode {
            name,
            path: path.to_string_lossy().into_owned(),
            has_children,
            children: Vec::new(),
        });
    }
    active(cancel)?;
    nodes.sort_by_cached_key(|node| crate::native_accel::case_fold_for_sort(&node.name));
    *hints = TreeHints(Arc::new(updated));
    Ok(nodes)
}

/// An inaccessible child is unknown, not empty. Keep it expandable and never cache a failure.
fn probe_child(path: &Path, cancel: &AtomicBool) -> io::Result<Option<bool>> {
    let Ok(entries) = fs::read_dir(path) else {
        return Ok(None);
    };
    for child in entries {
        active(cancel)?;
        let Ok(child) = child else { return Ok(None) };
        if tree_folder_name(&child).is_some() {
            return Ok(Some(true));
        }
    }
    Ok(Some(false))
}

pub(super) fn opaque(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT,
        };
        metadata.file_attributes() & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE) != 0
    }
    #[cfg(not(windows))]
    {
        metadata.file_type().is_symlink()
    }
}

fn tree_folder_name(entry: &fs::DirEntry) -> Option<String> {
    let name = entry.file_name().to_string_lossy().into_owned();
    if name.starts_with('.') {
        return None;
    }
    let kind = entry.file_type().ok()?;
    #[cfg(windows)]
    let linked_directory = {
        use std::os::windows::fs::FileTypeExt;
        kind.is_symlink_dir()
    };
    #[cfg(not(windows))]
    let linked_directory =
        kind.is_symlink() && fs::metadata(entry.path()).is_ok_and(|m| m.is_dir());
    (kind.is_dir() || linked_directory).then_some(name)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture(label: &str) -> PathBuf {
        let root =
            std::env::temp_dir().join(format!("sumafile-tree-{label}-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        root
    }

    #[test]
    fn a_share_advertises_possible_children_without_probing() {
        let root = fixture("share");
        fs::create_dir_all(root.join("Empty")).unwrap();
        let mut hints = TreeHints::default();
        let nodes = collect_children(&root, &mut hints, &AtomicBool::new(false), true).unwrap();
        assert!(nodes[0].has_children);
        assert!(hints.0.is_empty());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn cancelling_a_scan_does_not_publish_half_a_cache() {
        let root = fixture("stop");
        fs::create_dir_all(root.join("Child")).unwrap();
        let mut hints = TreeHints::default();
        collect_children(&root, &mut hints, &AtomicBool::new(false), false).unwrap();
        let previous = hints.clone();
        assert!(tree_children(&root, &mut hints, &AtomicBool::new(true)).is_err());
        assert!(Arc::ptr_eq(&previous.0, &hints.0));
        fs::remove_dir_all(root).unwrap();
    }
}
