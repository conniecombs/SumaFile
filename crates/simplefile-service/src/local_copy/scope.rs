use super::{admission, directory, staging, Submit};
use std::fs::{self, File};
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};

pub(super) fn background(root: &Path) -> bool {
    root.file_name()
        .is_some_and(|name| name.eq_ignore_ascii_case("background-v1"))
}

fn overlaps(a: &Path, b: &Path) -> Result<bool, String> {
    for (left, right) in a.components().zip(b.components()) {
        let name = |part: std::path::Component<'_>| {
            part.as_os_str()
                .to_str()
                .map(str::to_owned)
                .ok_or("Invalid transfer path")
        };
        if !admission::same_name(&name(left)?, &name(right)?)? {
            return Ok(false);
        }
    }
    Ok(true)
}

// Ticket decoding must be possible when a volume is absent. No stat, path
// resolution or drive probe here. Admission pins and checks every component
// before use, including both selected parents even for a flat product copy.
pub(super) fn base(root: &Path, side: &str, raw: &str) -> Result<PathBuf, String> {
    if !background(root) {
        return Ok(root.join(side));
    }
    if !matches!(raw.as_bytes(), [drive, b':', b'\\', ..] if drive.is_ascii_uppercase())
        || raw.contains('/')
        || !raw[3..].contains('\\')
        || raw[3..].split('\\').any(private_leaf)
    {
        return Err("Expected an ordinary file or folder below a local drive".into());
    }
    let path = Path::new(raw);
    let state = root.parent().ok_or("Missing application state directory")?;
    let image = std::env::current_exe().map_err(|e| e.to_string())?;
    if overlaps(state, path)?
        || overlaps(
            image.parent().ok_or("Missing installation directory")?,
            path,
        )?
    {
        return Err("Transfers cannot include application files or state".into());
    }
    Ok(PathBuf::from(&raw[..3]))
}

fn selected<'a>(root: &Path, side: &str, raw: &'a str) -> Result<(&'a str, bool), String> {
    let (name, nested) = relative(&base(root, side, raw)?, raw)?;
    Ok((name, nested || background(root)))
}

// Do not adopt another operation's ready copy or parked output as a new
// input or conflicting target. Existing receipts still have to be readable.
pub(super) fn private_leaf(path: &str) -> bool {
    let Some(name) = Path::new(path).file_name().and_then(|n| n.to_str()) else {
        return false;
    };
    let name = name.to_ascii_lowercase();
    name.strip_prefix(".sumafile-")
        .and_then(|s| {
            [".ready", ".undo", ".original"]
                .iter()
                .find_map(|suffix| s.strip_suffix(suffix))
        })
        .is_some_and(super::catalog::valid_id)
}

// Every retirement is a no-replace rename on the object's own volume.
// Keep the existing profile layout where possible. A foreign drive uses
// a reserved sibling in the exact parent pinned by the ticket, never a
// cross-volume rename or a copy-and-delete fallback. Match LocalCopyScope.
pub(super) enum Retained {
    Copy,
    Replaced,
    Moved,
}

pub(super) fn retained(profile: &Path, id: &str, item: &Path, kind: Retained) -> PathBuf {
    let (prefix, suffix) = match kind {
        Retained::Copy => ("undo", "undo"),
        Retained::Replaced => ("replace", "original"),
        Retained::Moved => ("move", "original"),
    };
    if profile.parent().is_some_and(background)
        && profile.components().next() != item.components().next()
    {
        item.with_file_name(format!(".sumafile-{id}.{suffix}"))
    } else {
        profile.join(format!("{prefix}-{id}.kept"))
    }
}

// Validate the actual spelling before constructing Paths. Components() would
// normalize repeated separators and "." before the policy can reject them.
fn relative<'a>(base: &Path, raw: &'a str) -> Result<(&'a str, bool), String> {
    let suffix = raw
        .strip_prefix(
            base.to_str()
                .ok_or("Invalid copy root")?
                .trim_end_matches('\\'),
        )
        .and_then(|s| s.strip_prefix('\\'))
        .ok_or("Copy path is outside the workspace")?;
    let parts = suffix.split('\\').enumerate();
    let mut last = None;
    for (depth, part) in parts {
        admission::validate_part(part)?;
        let lower = part.to_ascii_lowercase();
        if depth > 32
            || lower == ".sumafile-versions"
            || (lower.starts_with('.')
                && (lower.ends_with(".sumafile-partial")
                    || lower.ends_with(".sumafile-partial.state")
                    || lower.ends_with(".sumafile-replace-backup")
                    || lower.starts_with(".sumafile-recycle-check-")
                    || lower.starts_with(".sumafile-sync-")))
        {
            return Err("Unsupported copy path".into());
        }
        last = Some((part, depth != 0));
    }
    last.ok_or_else(|| "Missing copy name".into())
}

pub(super) fn validate_scope(root: &Path, request: &Submit) -> Result<bool, String> {
    // Historical v4 proposals allowed names that the nested picker hides.
    // Preserve their original scope for recovery and Undo.
    if let Some(name) = Path::new(&request.source)
        .file_name()
        .and_then(|part| part.to_str())
    {
        if !background(root)
            && !name.contains(':')
            && !name.ends_with(['.', ' '])
            && root.join("input").join(name).to_str() == Some(request.source.as_str())
            && root.join("output").join(name).to_str() == Some(request.destination.as_str())
        {
            return Ok(false);
        }
    }
    let (source, from_child) = selected(root, "input", &request.source)?;
    let (destination, to_child) = selected(root, "output", &request.destination)?;
    if source != destination || admission::same_name(&request.source, &request.destination)? {
        return Err("The copy must keep its original file name".into());
    }
    Ok(from_child || to_child)
}

// Only new v7 moves reach this check. Keep previous receipts readable
// without inspecting live drives. Equal serials on two letters cannot
// authorize a rename. Admission also checks the actual pinned identities.
pub(super) fn require_rename_drive(from: &Path, to: &Path) -> Result<(), String> {
    if !from.is_absolute()
        || !to.is_absolute()
        || from.components().next() != to.components().next()
    {
        return Err("A move between drives requires a verified move".into());
    }
    Ok(())
}

// A v10 target may change the drive letter only. Checking a ticket for
// replay must never open, resolve or enumerate the other drive.
pub(super) fn validate_verified_move(
    root: &Path,
    source: &str,
    destination: &str,
) -> Result<(), String> {
    if background(root) {
        return validate_replacement(root, source, destination);
    }
    let root = root.to_str().ok_or("Invalid verified move workspace")?;
    if !matches!(destination.as_bytes(), [letter, b':', b'\\', ..] if letter.is_ascii_uppercase())
        || !matches!(root.as_bytes(), [letter, b':', b'\\', ..] if letter.is_ascii_alphabetic())
    {
        return Err("Expected a fixed drive workspace".into());
    }
    let local = format!("{}{}", &root[..1], &destination[1..]);
    validate_replacement(Path::new(root), source, &local)
}

pub(super) fn validate_replacement(
    root: &Path,
    source: &str,
    destination: &str,
) -> Result<(), String> {
    let (original, _) = selected(root, "input", source)?;
    let (target, _) = selected(root, "output", destination)?;
    if original != target
        || source.trim_end() != source
        || destination.trim_end() != destination
        || admission::same_name(source, destination)?
    {
        return Err("Replacement requires the exact original file name".into());
    }
    Ok(())
}

// Only v8 can change the leaf. Use the full component policy even when
// both files are at the root. Exact-item planning must never trim a path.
pub(super) fn validate_keep_both(
    root: &Path,
    source: &str,
    destination: &str,
) -> Result<(), String> {
    let (original, _) = selected(root, "input", source)?;
    let (alternate, _) = selected(root, "output", destination)?;
    if admission::same_name(original, alternate)?
        || source.trim_end() != source
        || destination.trim_end() != destination
    {
        return Err("Expected a distinct, exact Keep both name".into());
    }
    Ok(())
}

// Only called with the admission walk's ancestor handles still pinned.
// The parent survives sibling changes, but moving a replacement into the
// same directory entry must invalidate the command, including Redo.
pub(super) fn verify_parent(path: &str, expected: &str) -> Result<(), String> {
    let parent = Path::new(path).parent().ok_or("Missing copy parent")?;
    let handle = directory(parent)?;
    let id = staging::file_id_from_handle(&handle).ok_or("Missing folder identity")?;
    let created = handle
        .metadata()
        .map_err(|e| e.to_string())?
        .creation_time();
    if created == 0 || expected != format!("{:x}.{:x}.0.{created:x}", id.0, id.1) {
        return Err("A copy folder changed".into());
    }
    verify_spelling(parent)
}

pub(super) fn verify_spelling(path: &Path) -> Result<(), String> {
    resolve_spelling(path).map(|_| ())
}

// Replacement must restore the reviewed name, including its original case.
pub(super) fn verify_exact_leaf(path: &Path) -> Result<(), String> {
    if resolve_spelling(path)?.file_name() != path.file_name() {
        return Err("The reviewed file name differs in case".into());
    }
    Ok(())
}

fn resolve_spelling(path: &Path) -> Result<std::path::PathBuf, String> {
    let resolved = fs::canonicalize(path).map_err(|e| e.to_string())?;
    let normal = resolved
        .to_str()
        .and_then(|s| s.strip_prefix(r"\\?\"))
        .ok_or("Unknown copy path")?;
    if !admission::same_name(normal, path.to_str().ok_or("Invalid copy path")?)? {
        return Err("A copy path is an alias".into());
    }
    Ok(resolved)
}

// The ordinary copier can warn when a destination refuses metadata. The
// isolated NTFS route requires a positive match before publishing. Check
// through both held handles, without opening either name again. A new file
// inherits its destination ACL and archive bit. Reads can change access time.
pub(super) fn check_fidelity(source: &File, staged: &File) -> Result<(), String> {
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_COMPRESSED, FILE_ATTRIBUTE_ENCRYPTED, FILE_ATTRIBUTE_HIDDEN,
        FILE_ATTRIBUTE_NOT_CONTENT_INDEXED, FILE_ATTRIBUTE_READONLY, FILE_ATTRIBUTE_REPARSE_POINT,
        FILE_ATTRIBUTE_SPARSE_FILE, FILE_ATTRIBUTE_SYSTEM,
    };
    let input = source.metadata().map_err(|e| e.to_string())?;
    let output = staged.metadata().map_err(|e| e.to_string())?;
    let carried = FILE_ATTRIBUTE_HIDDEN
        | FILE_ATTRIBUTE_COMPRESSED
        | FILE_ATTRIBUTE_READONLY
        | FILE_ATTRIBUTE_SYSTEM
        | FILE_ATTRIBUTE_NOT_CONTENT_INDEXED
        | FILE_ATTRIBUTE_SPARSE_FILE;
    let from = input.file_attributes();
    let to = output.file_attributes();
    if input.len() != output.len()
        || input.creation_time() != output.creation_time()
        || input.last_write_time() != output.last_write_time()
        || (from ^ to) & carried != 0
        || (from | to) & FILE_ATTRIBUTE_REPARSE_POINT != 0
        || from & !to & FILE_ATTRIBUTE_ENCRYPTED != 0
        || simplefile_core::file_ops::has_alternate_streams(source).map_err(|e| e.to_string())?
        || simplefile_core::file_ops::has_alternate_streams(staged).map_err(|e| e.to_string())?
        || !simplefile_core::file_ops::user_extended_attributes_match(source, staged)
            .map_err(|e| format!("Cannot verify the staged extended attributes: {e}"))?
    {
        return Err("The staged copy did not preserve the selected file metadata".into());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rename_cannot_cross_drive_letters_even_before_opening_the_parents() {
        let source = Path::new(r"R:\in\item");
        require_rename_drive(source, Path::new(r"R:\out\item")).unwrap();
        assert!(require_rename_drive(source, Path::new(r"D:\out\item")).is_err());
        assert!(require_rename_drive(source, Path::new(r"R:out\item")).is_err());
    }

    #[test]
    fn keep_both_requires_a_distinct_ordinary_leaf_on_both_flat_and_nested_paths() {
        let root = Path::new(r"R:\work");
        for folder in ["", "sub\\"] {
            let source = format!(r"R:\work\input\{folder}item.txt");
            let check = |name: &str| {
                validate_keep_both(root, &source, &format!(r"R:\work\output\{folder}{name}"))
            };
            check("item (2).txt").unwrap();
            for name in [
                "item.txt",
                "ITEM.TXT",
                ".sumafile-versions",
                ".item.sumafile-partial",
                "NUL.txt",
                "COM².txt",
                "other.txt:hidden",
                r"..\other.txt",
                "other.txt\u{2002}",
            ] {
                assert!(check(name).is_err(), "{name}");
            }
            assert!(validate_keep_both(root, &source, r"R:\work\outside\other.txt").is_err());
        }
    }

    #[test]
    fn private_names_are_reserved_even_through_case_aliases() {
        for suffix in ["ready", "undo", "UNDO"] {
            let name = format!(r"R:\folder\.sumafile-abcdef1234567890abcdef1234567890.{suffix}");
            assert!(private_leaf(&name));
        }
        assert!(!private_leaf(".sumafile-not-a-ticket.ready"));
        assert!(!private_leaf("document.undo"));
    }

    #[test]
    fn only_unambiguous_relative_paths_under_both_roots() {
        for (a, b) in [
            (r"R:\out\Foo", r"R:\out\foo\x"),
            (r"R:\out\a\foo\x", r"R:\out\new\Foo"),
        ] {
            assert!(admission::pending_overlap(a, b).unwrap());
            assert!(admission::pending_overlap(b, a).unwrap());
        }
        assert!(!admission::pending_overlap(r"R:\out\bar\x", r"R:\out\bar\y").unwrap());
        let root = Path::new(r"R:\work");
        let mut proposal = Submit {
            operation_id: String::new(),
            source: r"R:\work\input\item.txt".into(),
            destination: r"R:\work\output\item.txt".into(),
        };
        assert!(!validate_scope(root, &proposal).unwrap());
        proposal.source = r"R:\work\input\写真\🌿\item.txt".into();
        assert!(validate_scope(root, &proposal).unwrap());
        for suffix in [
            r"sub\..\item.txt",
            r"sub\\item.txt",
            r".\item.txt",
            r"CON\item.txt",
            r".sumafile-versions\item.txt",
            r"X:\item.txt",
            r"bad.\item.txt",
            r"item.txt:hidden",
            r"sub/other\item.txt",
            r"item.txt\",
            r"LPT²\item.txt",
            r"other.txt",
        ] {
            proposal.destination = format!(r"R:\work\output\{suffix}");
            assert!(validate_scope(root, &proposal).is_err(), "{suffix}");
        }
        proposal.destination = format!(r"R:\work\output\{}item.txt", r"a\".repeat(33));
        assert!(validate_scope(root, &proposal).is_err());
        assert!(
            admission::pending_overlap(r"R:\output\old\ITEM.TXT", r"R:\output\new\item.txt")
                .unwrap()
        );
    }
}
