use crate::models::{FolderMetrics, TreeNode};
use crate::utils::{count_directory_entries, validate_existing_path_no_resolve};
use std::fs;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};

pub fn calculate_folder_size(path: &str, cancel: &AtomicBool) -> Option<u64> {
    let path_buf = match validate_existing_path_no_resolve(path) {
        Ok(p) => p,
        Err(_) => return None,
    };
    if !path_buf.is_dir() {
        return None;
    }
    calculate_size_recursive(&path_buf, cancel)
}

pub fn count_folder_items(path: &str, cancel: &AtomicBool) -> Option<u64> {
    if let Ok(Some(listing)) = crate::archive::list_archive_directory(path) {
        return Some(listing.entries.len() as u64);
    }

    let path_buf = match validate_existing_path_no_resolve(path) {
        Ok(p) => p,
        Err(_) => return None,
    };
    if !path_buf.is_dir() {
        return None;
    }
    count_directory_entries(&path_buf, cancel, None)
}

pub fn get_folder_metrics(path: &str, cancel: &AtomicBool) -> Option<FolderMetrics> {
    get_folder_metrics_with_hints(path, cancel, &mut super::TreeHints::default())
}

pub fn get_folder_metrics_with_hints(
    path: &str,
    cancel: &AtomicBool,
    hints: &mut super::TreeHints,
) -> Option<FolderMetrics> {
    if cancel.load(Ordering::Relaxed) {
        return None;
    }
    if let Ok(Some(listing)) = crate::archive::list_archive_directory(path) {
        let mut subdirectories: Vec<TreeNode> = listing
            .entries
            .iter()
            .filter(|entry| entry.is_dir)
            .map(|entry| TreeNode {
                name: entry.name.clone(),
                path: entry.path.clone(),
                has_children: false,
                children: Vec::new(),
            })
            .collect();
        subdirectories
            .sort_by_cached_key(|node| crate::native_accel::case_fold_for_sort(&node.name));
        return Some(FolderMetrics {
            size: listing.entries.iter().map(|entry| entry.size).sum(),
            item_count: listing.entries.len() as u64,
            total_files: listing.entries.iter().filter(|entry| !entry.is_dir).count() as u64,
            total_folders: subdirectories.len() as u64,
            subdirectories,
        });
    }

    let path_buf = match validate_existing_path_no_resolve(path) {
        Ok(p) => p,
        Err(_) => return None,
    };
    if !path_buf.is_dir() {
        return None;
    }
    calculate_metrics_recursive(&path_buf, cancel, hints)
}

fn calculate_size_recursive(path: &Path, cancel: &AtomicBool) -> Option<u64> {
    let mut total = 0u64;
    let mut stack = vec![path.to_path_buf()];
    while let Some(current) = stack.pop() {
        if cancel.load(Ordering::Relaxed) {
            return None;
        }
        if let Ok(entries) = fs::read_dir(&current) {
            for entry in entries.flatten() {
                if cancel.load(Ordering::Relaxed) {
                    return None;
                }
                let Ok(ft) = entry.file_type() else { continue };
                if ft.is_dir() {
                    stack.push(entry.path());
                } else if ft.is_file() {
                    if let Ok(metadata) = entry.metadata() {
                        total += metadata.len();
                    }
                }
            }
        }
    }
    Some(total)
}

fn calculate_metrics_recursive(
    path: &Path,
    cancel: &AtomicBool,
    hints: &mut super::TreeHints,
) -> Option<FolderMetrics> {
    let mut size = 0u64;
    let mut item_count = 0u64;
    let mut total_files = 0u64;
    let mut total_folders = 0u64;
    let mut stack = Vec::new();

    let entries = fs::read_dir(path).ok()?;
    for entry in entries.flatten() {
        if cancel.load(Ordering::Relaxed) {
            return None;
        }

        item_count += 1;
        let Ok(ft) = entry.file_type() else { continue };
        if ft.is_dir() {
            stack.push(entry.path());
            total_folders += 1;
        } else {
            // Links and other non-directories count as files, but only regular files have a size to add.
            total_files += 1;
            if ft.is_file() {
                if let Ok(metadata) = entry.metadata() {
                    size += metadata.len();
                }
            }
        }
    }

    while let Some(current) = stack.pop() {
        if cancel.load(Ordering::Relaxed) {
            return None;
        }

        if let Ok(entries) = fs::read_dir(&current) {
            for entry in entries.flatten() {
                if cancel.load(Ordering::Relaxed) {
                    return None;
                }

                let Ok(ft) = entry.file_type() else { continue };
                if ft.is_dir() {
                    stack.push(entry.path());
                    total_folders += 1;
                } else {
                    total_files += 1;
                    if ft.is_file() {
                        if let Ok(metadata) = entry.metadata() {
                            size += metadata.len();
                        }
                    }
                }
            }
        }
    }

    if cancel.load(Ordering::Relaxed) {
        return None;
    }
    // The size job's answer also fills the folder tree's cache, so its
    // subfolders follow the tree's rule rather than this walk's, which
    // leaves links out and counts '.' folders.
    let subdirectories = super::tree::tree_children(path, hints, cancel).unwrap_or_default();
    if cancel.load(Ordering::Relaxed) {
        return None;
    }
    Some(FolderMetrics {
        size,
        item_count,
        subdirectories,
        total_files,
        total_folders,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;
    use std::sync::atomic::AtomicBool;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir() -> PathBuf {
        let suffix = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("clock should be after epoch")
            .as_nanos();
        let root = std::env::temp_dir().join(format!(
            "simplefile-folder-metrics-{}-{suffix}",
            std::process::id()
        ));
        fs::create_dir_all(&root).expect("create temp folder");
        root
    }

    #[test]
    fn get_folder_metrics_combines_size_items_and_subdirectories() {
        let root = temp_dir();
        let photos = root.join("Photos");
        let projects = root.join("Projects");
        fs::create_dir_all(photos.join("Nested")).expect("create nested folder");
        fs::create_dir_all(&projects).expect("create sibling folder");
        fs::write(root.join("readme.txt"), b"abcd").expect("write root file");
        fs::write(photos.join("image.bin"), b"abc").expect("write direct child file");
        fs::write(photos.join("Nested").join("raw.bin"), b"abcde").expect("write nested file");
        fs::write(projects.join("notes.txt"), b"ab").expect("write sibling child file");

        let cancel = AtomicBool::new(false);
        let metrics = get_folder_metrics(root.to_string_lossy().as_ref(), &cancel)
            .expect("folder metrics should be returned");

        assert_eq!(14, metrics.size);
        assert_eq!(3, metrics.item_count);
        assert_eq!(4, metrics.total_files);
        assert_eq!(3, metrics.total_folders);
        assert_eq!(2, metrics.subdirectories.len());
        assert_eq!("Photos", metrics.subdirectories[0].name);
        assert!(metrics.subdirectories[0].has_children);
        assert_eq!("Projects", metrics.subdirectories[1].name);
        assert!(!metrics.subdirectories[1].has_children);

        fs::remove_dir_all(root).expect("cleanup temp folder");
    }

    fn link_folder(link: &Path, target: &Path) {
        #[cfg(unix)]
        std::os::unix::fs::symlink(target, link).expect("make a folder symlink");
        #[cfg(windows)]
        crate::links::make_junction(link, target).expect("make a junction");
    }

    fn tree_view(nodes: &[TreeNode]) -> Vec<(String, String, bool)> {
        nodes
            .iter()
            .map(|node| (node.name.clone(), node.path.clone(), node.has_children))
            .collect()
    }

    /// The folder tree is served from one cache that both the tree listing
    /// and the folder size job fill, so they must agree on a folder's
    /// children: '.' folders are left out, linked folders count, and a folder
    /// whose only subfolder is `.git` has no expander.
    #[test]
    fn folder_metrics_and_the_tree_listing_give_the_same_children() {
        let root = temp_dir();
        let outside = temp_dir();
        fs::create_dir_all(outside.join("Inner")).expect("create the linked folder's child");
        fs::create_dir_all(root.join(".git").join("objects")).expect("create .git");
        fs::create_dir_all(root.join(".vscode")).expect("create a hidden folder");
        fs::create_dir_all(root.join("Code").join(".git")).expect("create a repository");
        fs::write(root.join("Code").join("main.rs"), b"fn main() {}").expect("write file");
        fs::create_dir_all(root.join("Photos").join("2026")).expect("create a nested folder");
        fs::create_dir_all(root.join("Shortcuts")).expect("create a folder of links");
        link_folder(&root.join("Shortcuts").join("Elsewhere"), &outside);
        link_folder(&root.join("Linked"), &outside);

        let cancel = AtomicBool::new(false);
        let metrics = get_folder_metrics(root.to_string_lossy().as_ref(), &cancel)
            .expect("folder metrics should be returned");
        let listed = crate::file_ops::list_subdirectories(root.to_string_lossy().as_ref())
            .expect("list the tree's children");

        let child = |name: &str| root.join(name).to_string_lossy().to_string();
        let expected = vec![
            ("Code".to_string(), child("Code"), false),
            ("Linked".to_string(), child("Linked"), true),
            ("Photos".to_string(), child("Photos"), true),
            ("Shortcuts".to_string(), child("Shortcuts"), true),
        ];
        let from_tree = tree_view(&listed);
        let from_metrics = tree_view(&metrics.subdirectories);
        let _ = fs::remove_file(root.join("Linked"));
        let _ = fs::remove_dir(root.join("Linked"));
        let _ = fs::remove_file(root.join("Shortcuts").join("Elsewhere"));
        let _ = fs::remove_dir(root.join("Shortcuts").join("Elsewhere"));
        fs::remove_dir_all(&root).expect("cleanup temp folder");
        fs::remove_dir_all(&outside).expect("cleanup linked folder");

        assert_eq!(from_tree, expected);
        assert_eq!(from_metrics, expected);
    }

    #[test]
    fn get_folder_metrics_respects_pre_cancelled_token() {
        let root = temp_dir();
        fs::write(root.join("readme.txt"), b"abcd").expect("write root file");

        let cancel = AtomicBool::new(true);
        let metrics = get_folder_metrics(root.to_string_lossy().as_ref(), &cancel);

        assert!(metrics.is_none());
        fs::remove_dir_all(root).expect("cleanup temp folder");
    }
}
