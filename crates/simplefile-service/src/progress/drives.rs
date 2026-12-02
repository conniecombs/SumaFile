//! The drives a transfer uses, for the one question a failed file raises:
//! is its drive still there?
//!
//! A drive that dropped out (a stick pulled out, a share that went offline)
//! fails every file with whatever error the system happens to give. The
//! transfer does not go by the error: it looks at the roots of the file's
//! source and destination, and waits for a root that no longer answers.

use std::path::{Path, PathBuf};
use sumafile_transfer::task::Task;

/// The drive or share a path is on, as its root: `E:\`, `\\nas\media\`. A
/// `\\?\` prefix is left out. `None` for a path that names neither.
pub(crate) fn root_of(path: &Path) -> Option<PathBuf> {
    #[cfg(test)]
    if let Some(root) = super::execute::test_faults::drive_of(path) {
        return Some(root);
    }
    root_in(&path.to_string_lossy()).map(PathBuf::from)
}

/// [`root_of`], from the path's text.
fn root_in(path: &str) -> Option<String> {
    let path = path.replace('/', "\\");
    let (path, unc) = match path.strip_prefix(r"\\?\") {
        Some(rest) => match rest
            .get(..4)
            .filter(|start| start.eq_ignore_ascii_case(r"UNC\"))
        {
            Some(_) => (&rest[4..], true),
            None => (rest, false),
        },
        None => match path.strip_prefix(r"\\") {
            Some(rest) => (rest, true),
            None => (path.as_str(), false),
        },
    };
    if unc {
        let mut parts = path.split('\\').filter(|part| !part.is_empty());
        let (server, share) = (parts.next()?, parts.next()?);
        return Some(format!(r"\\{server}\{share}\"));
    }
    let bytes = path.as_bytes();
    (bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':')
        .then(|| format!(r"{}:\", bytes[0].to_ascii_uppercase() as char))
}

/// Looks at the drive at `root`: `None` while nothing answers there, and
/// otherwise what tells the drive from another under the same name (its
/// volume serial number), `None` inside when it does not say.
pub(crate) fn ask(root: &Path) -> Option<Option<String>> {
    #[cfg(test)]
    if let Some(says) = super::execute::test_faults::drive_says(root) {
        return says;
    }
    std::fs::metadata(root).ok()?;
    Some(serial_of(root))
}

#[cfg(windows)]
fn serial_of(root: &Path) -> Option<String> {
    use std::os::windows::ffi::OsStrExt;
    let wide: Vec<u16> = root.as_os_str().encode_wide().chain(Some(0)).collect();
    let mut serial = 0u32;
    // SAFETY: `wide` is a NUL-terminated path, `serial` outlives the call,
    // and every other out-parameter is null with a length of zero.
    let answered = unsafe {
        windows_sys::Win32::Storage::FileSystem::GetVolumeInformationW(
            wide.as_ptr(),
            std::ptr::null_mut(),
            0,
            &mut serial,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            0,
        )
    };
    (answered != 0).then(|| format!("{serial:08x}"))
}

#[cfg(not(windows))]
fn serial_of(_: &Path) -> Option<String> {
    None
}

/// The drive of `destination` or of `source` that does not answer now.
pub(crate) fn lost(source: &Path, destination: &Path) -> Option<PathBuf> {
    let destination = root_of(destination);
    let source = root_of(source).filter(|root| Some(root) != destination.as_ref());
    [destination, source]
        .into_iter()
        .flatten()
        .find(|root| ask(root).is_none())
}

/// Tells a task that starts what its drives are, so that a drive that comes
/// back after it dropped out can be told from another.
pub(crate) fn remember<'a>(task: &Task, paths: impl IntoIterator<Item = &'a Path>) {
    let mut seen: Vec<PathBuf> = Vec::new();
    for root in paths.into_iter().filter_map(root_of) {
        if seen.contains(&root) {
            continue;
        }
        if let Some(identity) = ask(&root) {
            task.knows_drive(&root, identity);
        }
        seen.push(root);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_path_is_on_the_drive_or_share_it_begins_with() {
        for (path, root) in [
            (r"E:\Photos\2025\a.jpg", r"E:\"),
            (r"e:\", r"E:\"),
            (r"E:", r"E:\"),
            (r"e:/Photos/a.jpg", r"E:\"),
            (r"\\?\E:\Photos\a.jpg", r"E:\"),
            (r"\\nas\media\Films\a.mkv", r"\\nas\media\"),
            (r"\\nas\media", r"\\nas\media\"),
            (r"\\?\UNC\nas\media\Films", r"\\nas\media\"),
            (r"\\?\unc\nas\media", r"\\nas\media\"),
        ] {
            assert_eq!(root_in(path).as_deref(), Some(root), "{path}");
        }
        for path in [r"\\nas", r"\\", r"Photos\a.jpg", "", r"\Photos", "/tmp/a"] {
            assert_eq!(root_in(path), None, "{path}");
        }
    }

    /// A drive that is there answers, and one that is not does not. The
    /// folder stands in for a drive through the hook the transfer tests use.
    #[test]
    fn a_drive_that_is_pulled_out_is_the_one_that_is_lost() {
        use super::super::execute::test_faults;
        let root = std::env::temp_dir().join(format!(
            "sumafile_drives_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        let (stick, disk) = (root.join("stick"), root.join("disk"));
        std::fs::create_dir_all(&stick).unwrap();
        std::fs::create_dir_all(&disk).unwrap();
        test_faults::plug_drive(&stick, "stick-1");
        test_faults::plug_drive(&disk, "disk-1");
        let (source, destination) = (disk.join("a.bin"), stick.join("album").join("a.bin"));

        assert_eq!(root_of(&destination), Some(stick.clone()));
        assert_eq!(ask(&stick), Some(Some("stick-1".to_string())));
        assert_eq!(lost(&source, &destination), None);

        test_faults::unplug_drive(&stick);
        assert_eq!(ask(&stick), None);
        assert_eq!(lost(&source, &destination), Some(stick.clone()));
        // The other way round, it is the source's drive that is gone.
        assert_eq!(lost(&destination, &source), Some(stick.clone()));

        let task = Task::default();
        test_faults::plug_drive(&stick, "stick-2");
        remember(
            &task,
            [destination.as_path(), source.as_path(), source.as_path()],
        );
        task.poll_drives_every(std::time::Duration::from_millis(5));
        let cancel = std::sync::atomic::AtomicBool::new(false);
        assert_eq!(
            task.wait_for_drive(&stick, &cancel, &ask),
            sumafile_transfer::task::DriveWait::Back
        );
        test_faults::plug_drive(&stick, "stick-3");
        assert_eq!(
            task.wait_for_drive(&stick, &cancel, &ask),
            sumafile_transfer::task::DriveWait::Another
        );

        test_faults::forget_drive(&stick);
        test_faults::forget_drive(&disk);
        std::fs::remove_dir_all(root).unwrap();
    }
}
