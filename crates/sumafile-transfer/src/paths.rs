//! Destination naming shared by transfer engines.

use crate::path_conflict::{path_collision_key, path_exists_no_follow};
use std::collections::HashSet;
use std::ffi::OsStr;
use std::path::{Path, PathBuf};

/// Reserved siblings of staged or retired transfers, including Windows case
/// aliases. Match TransferArtifacts.IsRecoveryName without decoding an entire
/// listing or assuming that every OS name is valid UTF-8.
pub fn is_recovery_name(name: &OsStr) -> bool {
    recovery_bytes(name.as_encoded_bytes())
}

/// A user-supplied path can name the same file through a Win32 suffix or
/// alternate data stream. Directory listings already supply the actual name.
pub fn is_recovery_path(path: &Path) -> bool {
    let Some(name) = path.file_name() else {
        return false;
    };
    let bytes = name.as_encoded_bytes();
    #[cfg(windows)]
    let bytes = {
        // Do not require a stream name to be valid UTF-8 to check the base.
        let mut base = bytes.split(|&b| b == b':').next().unwrap_or_default();
        while let [rest @ .., b'.' | b' '] = base {
            base = rest;
        }
        base
    };
    recovery_bytes(bytes)
}

fn recovery_bytes(name: &[u8]) -> bool {
    const PREFIX: &[u8] = b".sumafile-";
    const END: usize = PREFIX.len() + 32;
    if name.len() <= END || !name[..PREFIX.len()].eq_ignore_ascii_case(PREFIX) {
        return false;
    }
    let suffix = &name[END..];
    (suffix.eq_ignore_ascii_case(b".ready")
        || suffix.eq_ignore_ascii_case(b".undo")
        || suffix.eq_ignore_ascii_case(b".original"))
        && name[PREFIX.len()..END].iter().all(u8::is_ascii_hexdigit)
}

/// The first `name (n).ext` beside `file_name` in `dest_dir` that neither
/// exists nor is already planned (`planned_destinations` holds collision keys).
pub fn unique_destination_path(
    dest_dir: &Path,
    file_name: &std::ffi::OsStr,
    planned_destinations: &HashSet<String>,
) -> Result<PathBuf, String> {
    unique_destination_path_checked(dest_dir, file_name, planned_destinations, || Ok(()))
}

/// During planning the search for a free suffix can itself take thousands
/// of filesystem probes. Allow cancellation between them.
pub fn unique_destination_path_checked(
    dest_dir: &Path,
    file_name: &std::ffi::OsStr,
    planned_destinations: &HashSet<String>,
    mut check: impl FnMut() -> Result<(), String>,
) -> Result<PathBuf, String> {
    unique_name_checked(file_name, |candidate| {
        check()?;
        let candidate = dest_dir.join(candidate);
        Ok(
            planned_destinations.contains(&path_collision_key(&candidate))
                || path_exists_no_follow(&candidate),
        )
    })
    .map(|name| dest_dir.join(name))
}

/// The first `name (n).ext` for `file_name`, counting from 1, that `taken`
/// does not report as in use. This is the "Keep both" naming rule, for a
/// place that is not a folder on a disk (the inside of an archive) as well.
pub fn unique_name(
    file_name: &std::ffi::OsStr,
    mut taken: impl FnMut(&str) -> bool,
) -> Result<String, String> {
    unique_name_checked(file_name, |candidate| Ok(taken(candidate)))
}

fn unique_name_checked(
    file_name: &std::ffi::OsStr,
    mut taken: impl FnMut(&str) -> Result<bool, String>,
) -> Result<String, String> {
    let original = Path::new(file_name);
    let stem = original.file_stem().map_or_else(
        || original.to_string_lossy().to_string(),
        |stem| stem.to_string_lossy().to_string(),
    );
    let ext = original
        .extension()
        .map(|extension| extension.to_string_lossy().to_string());

    for index in 1..10_000u32 {
        let candidate = match &ext {
            Some(ext) if !ext.is_empty() => format!("{stem} ({index}).{ext}"),
            _ => format!("{stem} ({index})"),
        };
        if !taken(&candidate)? {
            return Ok(candidate);
        }
    }

    Err(format!(
        "Could not choose a unique destination for {}",
        original.to_string_lossy()
    ))
}

/// Whether Windows reads `name` as a device, not a file: `CON`, `PRN`, `AUX`,
/// `NUL`, `COM1`-`COM9` and `LPT1`-`LPT9`, in any case, with any extension,
/// and with spaces before the dot (`con .txt`).
pub fn is_windows_reserved_device_name(name: &str) -> bool {
    let base = name
        .split('.')
        .next()
        .unwrap_or(name)
        .trim_end_matches(' ')
        .to_ascii_uppercase();
    if matches!(base.as_str(), "CON" | "PRN" | "AUX" | "NUL") {
        return true;
    }
    ["COM", "LPT"].iter().any(|prefix| {
        base.strip_prefix(prefix)
            .is_some_and(|digit| digit.len() == 1 && matches!(digit.as_bytes()[0], b'1'..=b'9'))
    })
}

#[cfg(test)]
mod tests {
    use super::{is_windows_reserved_device_name, unique_name};
    use std::ffi::OsStr;

    #[test]
    fn a_unique_name_is_the_first_numbered_one_that_is_free() {
        let taken = ["report (1).txt", "report (2).txt", "notes (1)"];
        let free =
            |name: &str| unique_name(OsStr::new(name), |candidate| taken.contains(&candidate));

        assert_eq!(free("report.txt").unwrap(), "report (3).txt");
        assert_eq!(free("notes").unwrap(), "notes (2)");
        assert_eq!(free("archive.tar.gz").unwrap(), "archive.tar (1).gz");
        assert_eq!(free(".gitignore").unwrap(), ".gitignore (1)");
        assert!(unique_name(OsStr::new("always.txt"), |_| true).is_err());
    }

    #[test]
    fn suffix_search_observes_cancellation_before_the_next_probe() {
        let mut probes = 0;
        let taken = (1..10).map(|i| format!("file ({i})")).collect();
        let result = super::unique_destination_path_checked(
            std::path::Path::new(""),
            OsStr::new("file"),
            &taken,
            || {
                probes += 1;
                if probes == 4 {
                    Err("cancelled".to_string())
                } else {
                    Ok(())
                }
            },
        );
        assert_eq!(result, Err("cancelled".into()));
        assert_eq!(probes, 4);
    }

    #[test]
    fn device_names_are_reserved_with_any_case_extension_or_padding() {
        for name in [
            "CON",
            "con",
            "CON.txt",
            "con .txt",
            "PRN",
            "AUX",
            "NUL",
            "nul.tar.gz",
            "COM1",
            "com9.log",
            "LPT1",
            "LPT9.txt",
        ] {
            assert!(is_windows_reserved_device_name(name), "{name}");
        }
        for name in [
            "CONSOLE",
            "con1",
            "COM0",
            "COM10",
            "LPT",
            "LPT0",
            "notes.con",
            "a.NUL",
            "",
            ".con",
            "COM\u{b9}",
        ] {
            assert!(!is_windows_reserved_device_name(name), "{name}");
        }
    }
}
