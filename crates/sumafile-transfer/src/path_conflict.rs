//! Path conflict helpers shared by the service, core and plugin transfer engines.

use std::fs;
use std::path::Path;

pub fn path_exists_no_follow(path: &Path) -> bool {
    crate::ops::record(crate::ops::Op::Stat, path);
    fs::symlink_metadata(path).is_ok()
}

pub fn path_collision_key(path: &Path) -> String {
    path.to_string_lossy().to_lowercase()
}

pub fn paths_refer_to_same_entry(a: &Path, b: &Path) -> bool {
    if let (Ok(a_canonical), Ok(b_canonical)) = (a.canonicalize(), b.canonicalize()) {
        return path_collision_key(&a_canonical) == path_collision_key(&b_canonical);
    }

    path_collision_key(a) == path_collision_key(b)
}

pub fn is_keep_both_action(conflict_action: &str) -> bool {
    matches!(
        conflict_action.to_ascii_lowercase().as_str(),
        "rename" | "keep-both" | "keep_both"
    )
}

/// A Windows path with every run of separators after the root collapsed to one
/// backslash: `V:\\sync\Movies` becomes `V:\sync\Movies`. A leading `\\` (a UNC
/// path) and a `\\?\` or `\\.\` prefix are kept. Windows accepts the doubled
/// form when creating and writing a file, but `MoveFileExW` refuses it with
/// "The parameter is incorrect", so every path a transfer receives goes
/// through here before it is planned.
pub fn collapse_separators(path: &str) -> String {
    let (prefix, rest) = if path.starts_with(r"\\?\") || path.starts_with(r"\\.\") {
        path.split_at(4)
    } else if path.starts_with(r"\\") {
        path.split_at(2)
    } else {
        ("", path)
    };
    let mut out = String::with_capacity(path.len());
    out.push_str(prefix);
    let mut in_run = false;
    for ch in rest.chars() {
        if ch == '\\' || ch == '/' {
            if !in_run {
                out.push(if ch == '/' && !rest.contains('\\') {
                    '/'
                } else {
                    '\\'
                });
                in_run = true;
            }
        } else {
            in_run = false;
            out.push(ch);
        }
    }
    out
}

pub fn is_already_exists_error(error: &std::io::Error) -> bool {
    error.kind() == std::io::ErrorKind::AlreadyExists
        || matches!(error.raw_os_error(), Some(80 | 183))
}

/// A nul-terminated path for a raw Win32 call. Those calls stop at `MAX_PATH`
/// unless the path is verbatim (`\\?\`), and this process is not marked
/// long-path aware; `std::fs` converts long paths the same way, so a file it
/// wrote can otherwise not be renamed. Short paths are passed through as given.
#[cfg(windows)]
pub(crate) fn wide_path(path: &Path) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    use std::path::{Component, Prefix};

    /// Shortest limit among the Win32 path calls (directory creation).
    const LEGACY_LIMIT: usize = 248;
    const SLASH: u16 = b'/' as u16;
    const BACKSLASH: u16 = b'\\' as u16;

    let normalize_verbatim = |mut units: Vec<u16>| -> Vec<u16> {
        for ch in &mut units {
            if *ch == SLASH {
                *ch = BACKSLASH;
            }
        }
        units.push(0);
        units
    };

    let raw_units: Vec<u16> = path.as_os_str().encode_wide().collect();
    if raw_units.starts_with(&[BACKSLASH, BACKSLASH, b'?' as u16, BACKSLASH]) {
        return normalize_verbatim(raw_units);
    }
    if raw_units.len() < LEGACY_LIMIT {
        let mut plain = raw_units;
        plain.push(0);
        return plain;
    }
    let Ok(absolute) = std::path::absolute(path) else {
        let mut plain = raw_units;
        plain.push(0);
        return plain;
    };
    let Some(Component::Prefix(prefix)) = absolute.components().next() else {
        let mut plain = raw_units;
        plain.push(0);
        return plain;
    };
    let units = absolute.as_os_str().encode_wide();
    let wide: Vec<u16> = match prefix.kind() {
        Prefix::Disk(_) => r"\\?\".encode_utf16().chain(units).collect(),
        // `\\server\share\..` becomes `\\?\UNC\server\share\..`.
        Prefix::UNC(..) => r"\\?\UNC\".encode_utf16().chain(units.skip(2)).collect(),
        // Already verbatim, or a device path.
        _ => absolute.as_os_str().encode_wide().collect(),
    };
    normalize_verbatim(wide)
}

#[cfg(windows)]
pub fn rename_exclusive(source: &Path, destination: &Path) -> std::io::Result<()> {
    use windows_sys::Win32::Storage::FileSystem::MoveFileExW;

    crate::ops::record(crate::ops::Op::Rename, destination);
    let src_wide = wide_path(source);
    let dst_wide = wide_path(destination);
    // Flags = 0: omit MOVEFILE_REPLACE_EXISTING so Windows atomically refuses replacement.
    crate::ops::crash_point(crate::ops::Op::Rename, destination);
    let ok = unsafe { MoveFileExW(src_wide.as_ptr(), dst_wide.as_ptr(), 0) };
    if ok != 0 {
        Ok(())
    } else {
        let err = std::io::Error::last_os_error();
        if is_already_exists_error(&err) {
            Err(std::io::Error::new(
                std::io::ErrorKind::AlreadyExists,
                err.to_string(),
            ))
        } else {
            Err(err)
        }
    }
}

#[cfg(not(windows))]
pub fn rename_exclusive(source: &Path, destination: &Path) -> std::io::Result<()> {
    // Not counted: Windows refuses an existing destination in the rename
    // itself, and the counter stands for what a transfer costs there.
    if fs::symlink_metadata(destination).is_ok() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::AlreadyExists,
            "destination already exists",
        ));
    }
    crate::ops::record(crate::ops::Op::Rename, destination);
    crate::ops::crash_point(crate::ops::Op::Rename, destination);
    fs::rename(source, destination)
}

/// Gives `source` the name `destination`, in place of a file that has it.
///
/// One step: there is no moment at which the name holds neither file, and
/// nothing to undo after a stop. A folder under the name is refused; it is
/// never what a file replaces.
pub fn rename_replacing(source: &Path, destination: &Path) -> std::io::Result<()> {
    if fs::symlink_metadata(destination).is_ok_and(|meta| meta.is_dir()) {
        return Err(std::io::Error::new(
            std::io::ErrorKind::AlreadyExists,
            "the destination is a folder",
        ));
    }
    crate::ops::record(crate::ops::Op::Rename, destination);
    #[cfg(windows)]
    {
        use windows_sys::Win32::Foundation::ERROR_ACCESS_DENIED;
        use windows_sys::Win32::Storage::FileSystem::{
            GetFileAttributesW, MoveFileExW, SetFileAttributesW, FILE_ATTRIBUTE_NORMAL,
            FILE_ATTRIBUTE_READONLY, INVALID_FILE_ATTRIBUTES, MOVEFILE_REPLACE_EXISTING,
        };
        let src_wide = wide_path(source);
        let dst_wide = wide_path(destination);
        crate::ops::crash_point(crate::ops::Op::Rename, destination);
        // SAFETY: both are nul-terminated wide strings that outlive the call.
        let replace = || unsafe {
            MoveFileExW(
                src_wide.as_ptr(),
                dst_wide.as_ptr(),
                MOVEFILE_REPLACE_EXISTING,
            )
        } != 0;
        if replace() {
            return Ok(());
        }
        let error = std::io::Error::last_os_error();
        if error.raw_os_error() != Some(ERROR_ACCESS_DENIED as i32) {
            return Err(error);
        }
        // Windows does not rename over a read-only file. The file is being
        // replaced, as the swap through a backup name would replace it: it
        // loses the attribute first, and gets it back if it stays.
        // SAFETY: a nul-terminated wide string that outlives the call.
        let attributes = unsafe { GetFileAttributesW(dst_wide.as_ptr()) };
        if attributes == INVALID_FILE_ATTRIBUTES || attributes & FILE_ATTRIBUTE_READONLY == 0 {
            return Err(error);
        }
        let writable = match attributes & !FILE_ATTRIBUTE_READONLY {
            0 => FILE_ATTRIBUTE_NORMAL,
            other => other,
        };
        crate::ops::record(crate::ops::Op::Set, destination);
        crate::ops::crash_point(crate::ops::Op::Set, destination);
        // SAFETY: as above.
        if unsafe { SetFileAttributesW(dst_wide.as_ptr(), writable) } == 0 {
            return Err(error);
        }
        crate::ops::record(crate::ops::Op::Rename, destination);
        crate::ops::crash_point(crate::ops::Op::Rename, destination);
        if replace() {
            return Ok(());
        }
        let error = std::io::Error::last_os_error();
        crate::ops::record(crate::ops::Op::Set, destination);
        crate::ops::crash_point(crate::ops::Op::Set, destination);
        // SAFETY: as above.
        unsafe { SetFileAttributesW(dst_wide.as_ptr(), attributes) };
        Err(error)
    }
    #[cfg(not(windows))]
    {
        crate::ops::crash_point(crate::ops::Op::Rename, destination);
        fs::rename(source, destination)
    }
}

pub fn create_dir_exclusive(path: &Path) -> Result<(), String> {
    crate::ops::record(crate::ops::Op::CreateDir, path);
    crate::ops::crash_point(crate::ops::Op::CreateDir, path);
    fs::create_dir(path).map_err(|error| {
        if is_already_exists_error(&error) {
            format!(
                "CONFLICT: destination already exists: {}",
                path.to_string_lossy()
            )
        } else {
            format!("Failed to create directory: {error}")
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn temp_path(name: &str) -> PathBuf {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("system time")
            .as_nanos();
        std::env::temp_dir().join(format!("sumafile-path-conflict-{name}-{nanos}"))
    }

    #[test]
    fn a_replacing_rename_puts_the_file_in_place_of_the_other() {
        let root = temp_path("replacing");
        fs::create_dir_all(&root).unwrap();
        let new = root.join("new.txt");
        let old = root.join("old.txt");
        fs::write(&new, b"new").unwrap();
        fs::write(&old, b"old").unwrap();

        rename_replacing(&new, &old).unwrap();

        assert_eq!(fs::read(&old).unwrap(), b"new");
        assert!(!new.exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_replacing_rename_to_a_free_name_is_a_rename() {
        let root = temp_path("replacing-free");
        fs::create_dir_all(&root).unwrap();
        let new = root.join("new.txt");
        fs::write(&new, b"new").unwrap();

        rename_replacing(&new, &root.join("free.txt")).unwrap();

        assert_eq!(fs::read(root.join("free.txt")).unwrap(), b"new");
        fs::remove_dir_all(root).unwrap();
    }

    /// Replace without a recovery record happens in one rename. The swap
    /// through a backup name replaces a read-only file, since a read-only
    /// file can be renamed; the one rename must replace it too, though
    /// Windows refuses to rename over one.
    #[test]
    fn a_replacing_rename_replaces_a_read_only_file() {
        let root = temp_path("replacing-read-only");
        fs::create_dir_all(&root).unwrap();
        let new = root.join("new.txt");
        let old = root.join("old.txt");
        fs::write(&new, b"new").unwrap();
        fs::write(&old, b"old").unwrap();
        let mut permissions = fs::metadata(&old).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&old, permissions).unwrap();

        rename_replacing(&new, &old).unwrap();

        assert_eq!(fs::read(&old).unwrap(), b"new");
        assert!(!new.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A folder under the name is somebody's data, never what a file replaces.
    #[test]
    fn a_replacing_rename_refuses_a_folder() {
        let root = temp_path("replacing-folder");
        fs::create_dir_all(&root).unwrap();
        let new = root.join("new.txt");
        let folder = root.join("taken");
        fs::write(&new, b"new").unwrap();
        fs::create_dir(&folder).unwrap();
        fs::write(folder.join("kept.txt"), b"kept").unwrap();

        rename_replacing(&new, &folder).expect_err("a folder is not replaced");

        assert_eq!(fs::read(&new).unwrap(), b"new");
        assert_eq!(fs::read(folder.join("kept.txt")).unwrap(), b"kept");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn collapse_separators_keeps_roots_and_prefixes_and_collapses_the_rest() {
        assert_eq!(collapse_separators(r"V:\\sync\Movies"), r"V:\sync\Movies");
        assert_eq!(
            collapse_separators(r"V:\sync\\\Movies\"),
            r"V:\sync\Movies\"
        );
        assert_eq!(collapse_separators(r"V:\sync\Movies"), r"V:\sync\Movies");
        assert_eq!(
            collapse_separators(r"\\server\\share\dir"),
            r"\\server\share\dir"
        );
        assert_eq!(collapse_separators(r"\\?\V:\\sync"), r"\\?\V:\sync");
        assert_eq!(collapse_separators(r"V:/sync//Movies"), "V:/sync/Movies");
        assert_eq!(collapse_separators(r"V:\sync//Movies"), r"V:\sync\Movies");
        assert_eq!(collapse_separators("/mnt//data/file"), "/mnt/data/file");
        assert_eq!(collapse_separators(""), "");
    }

    #[test]
    fn keep_both_aliases_are_case_insensitive() {
        assert!(is_keep_both_action("rename"));
        assert!(is_keep_both_action("KEEP-BOTH"));
        assert!(is_keep_both_action("keep_both"));
        assert!(!is_keep_both_action("replace"));
        assert!(!is_keep_both_action("skip"));
    }

    #[test]
    fn collision_key_case_folds_paths() {
        assert_eq!(
            path_collision_key(Path::new(r"C:\Temp\Report.TXT")),
            path_collision_key(Path::new(r"c:\temp\report.txt"))
        );
    }

    #[test]
    fn no_follow_existence_uses_symlink_metadata_semantics() {
        let path = temp_path("exists");
        fs::write(&path, b"sample").expect("write temp file");

        assert!(path_exists_no_follow(&path));
        assert!(!path_exists_no_follow(&path.with_extension("missing")));

        let _ = fs::remove_file(path);
    }

    #[test]
    fn exclusive_directory_reports_conflict_for_existing_path() {
        let path = temp_path("exclusive-dir");
        create_dir_exclusive(&path).expect("create temp dir");

        let error = create_dir_exclusive(&path).expect_err("existing path must conflict");
        assert!(error.starts_with("CONFLICT: destination already exists:"));

        let _ = fs::remove_dir(path);
    }

    /// The staging name pushes many ordinary destinations past 260 characters;
    /// the finalize rename has to work there like every other file call does.
    #[test]
    fn rename_exclusive_handles_paths_longer_than_max_path() {
        let root = temp_path("long");
        let mut dir = root.clone();
        while dir.as_os_str().len() < 250 {
            dir.push("nested-directory-name");
        }
        fs::create_dir_all(&dir).expect("create deep directory");
        let staged = dir.join(".photo.jpg.0123456789abcdef.sumafile-partial");
        let final_path = dir.join("photo.jpg");
        fs::write(&staged, b"data").expect("write staged file");

        rename_exclusive(&staged, &final_path).expect("rename beyond MAX_PATH");
        assert_eq!(fs::read(&final_path).expect("read renamed"), b"data");

        fs::write(&staged, b"second").expect("write staged file again");
        let error = rename_exclusive(&staged, &final_path).expect_err("must not replace");
        assert_eq!(error.kind(), std::io::ErrorKind::AlreadyExists);
        assert_eq!(fs::read(&final_path).expect("read kept"), b"data");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn rename_exclusive_refuses_to_overwrite_existing_file() {
        let src = temp_path("rename-src");
        let dst = temp_path("rename-dst");
        fs::write(&src, b"new-data").expect("write src");
        fs::write(&dst, b"existing-data").expect("write dst");

        let error = rename_exclusive(&src, &dst).expect_err("existing destination must fail");
        assert_eq!(error.kind(), std::io::ErrorKind::AlreadyExists);
        assert_eq!(fs::read(&dst).expect("read dst"), b"existing-data");
        assert_eq!(fs::read(&src).expect("read src"), b"new-data");

        let _ = fs::remove_file(src);
        let _ = fs::remove_file(dst);
    }
}
