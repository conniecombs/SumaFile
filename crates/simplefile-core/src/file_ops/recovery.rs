//! Ordinary commands must leave the engine's staged and parked files alone.
//! The writer lease ends before these names do. Check again at mutation time,
//! even when the path came from an earlier scan or an Undo entry.

use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};
use sumafile_transfer::paths::{is_recovery_name, is_recovery_path};

fn reserved(path: &Path) -> String {
    format!(
        "This name is reserved for transfer recovery: {}",
        path.display()
    )
}

pub(crate) fn require_ordinary(path: &Path) -> Result<(), String> {
    if is_recovery_path(path) {
        return Err(reserved(path));
    }
    Ok(())
}

pub(crate) fn validate_name(name: &str) -> Result<(), String> {
    crate::utils::validate_name(name)?;
    require_ordinary(Path::new(name))
}

pub(super) fn checked_source(path: &str) -> Result<(PathBuf, fs::Metadata), String> {
    let root = PathBuf::from(path);
    let metadata = check_tree(&root, || Ok(()))?;
    Ok((root, metadata))
}

pub(super) fn source_metadata(root: &Path) -> Result<fs::Metadata, String> {
    require_ordinary(root)?;
    root.symlink_metadata()
        .map_err(|_| format!("Path does not exist: {}", root.display()))
}

/// Preflight a tree before relocating, removing or archiving it. A rename of an
/// ancestor would strand a receipt just as surely as moving the parked file.
/// Inspect names only and never walk through directory links.
pub fn check_tree(
    root: &Path,
    check_cancelled: impl Fn() -> Result<(), String>,
) -> Result<fs::Metadata, String> {
    check_cancelled()?;
    let metadata = source_metadata(root)?;
    if metadata.is_dir() && !metadata.file_type().is_symlink() {
        check_folders(&HashSet::from([root.to_path_buf()]), check_cancelled)?;
    }
    Ok(metadata)
}

/// All roots are real directories checked by the caller. A batch may select
/// both a folder and one of its descendants. Visit each selected tree once.
pub(super) fn check_folders(
    roots: &HashSet<PathBuf>,
    check_cancelled: impl Fn() -> Result<(), String>,
) -> Result<(), String> {
    let mut pending: Vec<_> = roots.iter().cloned().collect();
    while let Some(folder) = pending.pop() {
        check_cancelled()?;
        let unreadable = |error| format!("Cannot check {}: {error}", folder.display());
        for entry in fs::read_dir(&folder).map_err(unreadable)? {
            check_cancelled()?;
            let entry = entry.map_err(unreadable)?;
            if is_recovery_name(&entry.file_name()) {
                return Err(reserved(&entry.path()));
            }
            let kind = entry.file_type().map_err(unreadable)?;
            if kind.is_dir() && !kind.is_symlink() {
                let child = entry.path();
                if !roots.contains(&child) {
                    pending.push(child);
                }
            }
        }
    }
    check_cancelled()
}

#[cfg(all(test, windows))]
#[test]
fn stream_and_trailing_dot_aliases_preserve_the_reservation() {
    for suffix in [":stream", "::$DATA", ". ", " ."] {
        let name = format!(".SUMAFILE-abcdef0123456789abcdef0123456789.ReAdY{suffix}");
        assert!(require_ordinary(Path::new(&name)).is_err());
    }
    assert!(require_ordinary(Path::new("photo.ready:stream")).is_ok());
}
