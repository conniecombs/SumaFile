use super::{is_cancelled, lines, lines::Scan, rules, SearchCoverage};
use regex::Regex;
use simplefile_core::models::ContentHit;
use std::fs;
use std::io::{self, Read};
use std::path::Path;
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

const LIMIT: usize = 2_000_000;

fn leave_unread(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        simplefile_core::file_attributes::leave_unread_with(meta.file_attributes())
    }
    #[cfg(not(windows))]
    {
        let _ = meta;
        false
    }
}

fn same_file(listed: &fs::Metadata, current: &fs::Metadata) -> bool {
    if !current.is_file()
        || listed.len() != current.len()
        || listed.modified().ok() != current.modified().ok()
    {
        return false;
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if listed.dev() != current.dev() || listed.ino() != current.ino() {
            return false;
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if listed.creation_time() != current.creation_time() {
            return false;
        }
    }
    true
}

fn open_candidate(path: &Path, listed: &fs::Metadata) -> io::Result<fs::File> {
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, FILE_FLAG_SEQUENTIAL_SCAN,
        };
        // A regular file may have turned into a link since enumeration.
        // Cloud placeholders already marked as reparse points still need
        // their provider's normal open when reading them is allowed.
        let mut flags = FILE_FLAG_SEQUENTIAL_SCAN;
        if listed.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
            flags |= FILE_FLAG_OPEN_REPARSE_POINT;
        }
        options.custom_flags(flags);
    }
    #[cfg(not(windows))]
    let _ = listed;
    options.open(path)
}

/// Use the directory listing to avoid opening disallowed online-only
/// files. Recheck the open handle before reading and before reporting a
/// hit. Both modes stop at the listed size even if a log keeps growing.
pub(super) fn read_hit(
    path: &Path,
    listed: &fs::Metadata,
    plan: &rules::Plan,
    coverage: &mut SearchCoverage,
    cancel: &Arc<AtomicBool>,
) -> Option<ContentHit> {
    let size = listed.len();
    if size == 0 || is_cancelled(cancel) {
        return None;
    }
    let Some(pattern) = plan.content.as_ref() else {
        coverage.content_skipped += 1;
        return None;
    };
    let too_large = if plan.line_search.is_some() {
        size > lines::MAX_BYTES
    } else {
        size >= LIMIT as u64
    };
    if too_large || !listed.is_file() || leave_unread(listed) {
        coverage.content_skipped += 1;
        return None;
    }
    let scan = || -> io::Result<Scan> {
        #[cfg(not(windows))]
        if !same_file(listed, &fs::symlink_metadata(path)?) {
            return Ok(Scan::Skipped);
        }
        let mut file = open_candidate(path, listed)?;
        let before = file.metadata()?;
        if !same_file(listed, &before) || leave_unread(&before) {
            return Ok(Scan::Skipped);
        }
        let result = match plan.line_search {
            Some(mode) => lines::search(&mut file, size, pattern, mode, cancel)?,
            None => whole(&mut file, size as usize, pattern, cancel)?,
        };
        if is_cancelled(cancel) {
            return Ok(Scan::Cancelled);
        }
        if matches!(result, Scan::Checked(_)) && !same_file(&before, &file.metadata()?) {
            return Ok(Scan::Skipped);
        }
        // The opened file can still be intact after a rename. Report its
        // match only while the original name still refers to this version.
        if matches!(result, Scan::Checked(Some(_)))
            && !same_file(&before, &fs::symlink_metadata(path)?)
        {
            return Ok(Scan::Skipped);
        }
        Ok(result)
    };
    match scan() {
        Ok(Scan::Checked(hit)) => hit,
        Ok(Scan::Cancelled) => None,
        Ok(Scan::Skipped) => {
            coverage.content_skipped += 1;
            None
        }
        Err(err) if err.kind() == io::ErrorKind::UnexpectedEof => {
            coverage.content_skipped += 1;
            None
        }
        Err(_) => {
            coverage.unreadable += 1;
            None
        }
    }
}

fn whole(
    input: &mut impl Read,
    size: usize,
    pattern: &Regex,
    cancel: &Arc<AtomicBool>,
) -> io::Result<Scan> {
    const BLOCK: usize = 16 * 1024;
    let mut bytes = Vec::with_capacity(size.min(BLOCK));
    let mut wide = false;
    while bytes.len() < size {
        if is_cancelled(cancel) {
            return Ok(Scan::Cancelled);
        }
        let start = bytes.len();
        bytes.resize((start + BLOCK).min(size), 0);
        input.read_exact(&mut bytes[start..])?;
        if start == 0 {
            wide = matches!(bytes.as_slice(), [0xff, 0xfe, ..] | [0xfe, 0xff, ..]);
        }
        if !wide && bytes[start..].contains(&0) {
            return Ok(Scan::Skipped);
        }
        // Sniff the first block before reserving the rest of the file.
        if start == 0 {
            bytes.reserve_exact(size - bytes.len());
        }
    }
    if is_cancelled(cancel) {
        return Ok(Scan::Cancelled);
    }
    let mut decoded = String::new();
    let Some(text) = lines::decode_complete(&bytes, &mut decoded) else {
        return Ok(Scan::Skipped);
    };
    if wide && text.contains('\0') {
        return Ok(Scan::Skipped);
    }
    Ok(Scan::Checked(rules::excerpt(text, pattern, &bytes)))
}
