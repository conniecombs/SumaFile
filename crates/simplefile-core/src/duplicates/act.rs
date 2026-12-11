//! What is checked before the duplicate checker removes or replaces a copy,
//! and replacing copies with hard links.
//!
//! A scan's result is a picture of the files when they were read. Between
//! then and the moment the user acts on it a file can be changed, moved or
//! deleted, and a copy that was to be kept can be the one that changed. So
//! before an action every file of a group is looked at again: the ones that
//! are to go must be as the scan found them, and so must at least one that
//! stays. Where a file's hash came from the hash cache, and not from a read
//! during the scan, the file is read again, since a file can be changed and
//! given its old size and time back.

use super::read;
use super::Ctx;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::time::UNIX_EPOCH;

/// A file of a group as the scan found it.
#[derive(Clone, Debug, Default, Deserialize, Serialize)]
pub struct DuplicateFileAsScanned {
    pub path: String,
    pub size: u64,
    #[serde(rename = "modifiedMs")]
    pub modified_ms: u64,
    /// Read the file again and compare its hash with the group's.
    #[serde(rename = "checkContent", default)]
    pub check_content: bool,
}

/// A group of copies, with the ones that stay and the ones an action is for.
#[derive(Clone, Debug, Default, Deserialize, Serialize)]
pub struct DuplicateGroupToCheck {
    /// The hash the scan found the group's files to have. Empty for a group
    /// matched by name, which no action is taken on.
    pub hash: String,
    pub keep: Vec<DuplicateFileAsScanned>,
    #[serde(rename = "actOn")]
    pub act_on: Vec<DuplicateFileAsScanned>,
}

/// Whether an action may be taken on a group, and if not, why.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct DuplicateGroupCheck {
    pub ok: bool,
    pub reason: Option<String>,
}

impl DuplicateGroupCheck {
    fn refused(reason: String) -> Self {
        Self {
            ok: false,
            reason: Some(reason),
        }
    }
}

/// Checks each group; `Err` only when cancelled.
pub fn verify_groups(
    groups: &[DuplicateGroupToCheck],
    cancel: &AtomicBool,
) -> Result<Vec<DuplicateGroupCheck>, String> {
    let ctx = Ctx::new(cancel);
    let mut checks = Vec::with_capacity(groups.len());
    for group in groups {
        if ctx.cancelled() {
            return Err("cancelled".to_string());
        }
        checks.push(verify_group(group, &ctx));
    }
    Ok(checks)
}

fn verify_group(group: &DuplicateGroupToCheck, ctx: &Ctx) -> DuplicateGroupCheck {
    if let Some(why) = refused_outright(group) {
        return DuplicateGroupCheck::refused(why);
    }
    for file in &group.act_on {
        if let Some(why) = changed(file, &group.hash, ctx) {
            return DuplicateGroupCheck::refused(why);
        }
    }
    if group
        .keep
        .iter()
        .all(|file| changed(file, &group.hash, ctx).is_some())
    {
        return DuplicateGroupCheck::refused(NO_KEPT_COPY.to_string());
    }
    DuplicateGroupCheck {
        ok: true,
        reason: None,
    }
}

fn key(path: &str) -> String {
    crate::path_conflict::path_collision_key(Path::new(path))
}

/// Why a file is not as the scan found it, or None.
fn changed(file: &DuplicateFileAsScanned, hash: &str, ctx: &Ctx) -> Option<String> {
    let path = Path::new(&file.path);
    let about = match fs::metadata(path) {
        Ok(about) if about.is_file() => about,
        Ok(_) => return Some(format!("{} is no longer a file", file.path)),
        Err(_) => return Some(format!("{} is gone", file.path)),
    };
    let modified_ms = about
        .modified()
        .ok()
        .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
        .map_or(0, |since| {
            u64::try_from(since.as_millis()).unwrap_or(u64::MAX)
        });
    if about.len() != file.size || modified_ms != file.modified_ms {
        return Some(format!("{} has changed since the scan", file.path));
    }
    if file.check_content {
        match read::whole(path, ctx) {
            Ok(now) if crate::utils::hex_encode(now) == hash => {}
            Ok(_) => {
                return Some(format!(
                    "{} no longer has the contents of its copies",
                    file.path
                ))
            }
            Err(error) => return Some(format!("{} cannot be read: {error}", file.path)),
        }
    }
    None
}

/// What became of one file that was to be replaced by a hard link.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct HardLinkOutcome {
    pub path: String,
    pub error: Option<String>,
}

/// Why no action may be taken on a group whatever its files are now, or None.
fn refused_outright(group: &DuplicateGroupToCheck) -> Option<String> {
    if group.hash.is_empty() {
        return Some(
            "These files were matched by their names, not their contents: scan by content to act on them".to_string(),
        );
    }
    if group.keep.is_empty() {
        return Some("Every copy is selected: one copy is always kept".to_string());
    }
    let keep_paths: Vec<String> = group.keep.iter().map(|file| key(&file.path)).collect();
    group
        .act_on
        .iter()
        .find(|file| keep_paths.contains(&key(&file.path)))
        .map(|file| format!("{} is both kept and selected", file.path))
}

const NO_KEPT_COPY: &str =
    "No copy that is kept is still as the scan found it: nothing in this group was touched";

/// Replaces each file the group's action is for with a hard link to a copy
/// the group keeps: one file on the drive with several names, which takes
/// the space of one.
///
/// The files are looked at here, at the moment of the link, and not taken
/// on the word of a check made before a dialog was answered. The link goes
/// to the first kept copy that is still as the scan found it, never to one
/// that changed since; a file to replace that changed since keeps its own
/// bytes. Each name is replaced in two steps that never leave it empty: a
/// link is made beside it under a hidden temporary name, and is then renamed
/// over it. A file whose link cannot be made (another drive, a drive without
/// hard links) or whose name cannot be taken (it is open, or read-only) is
/// left as it was.
///
/// After this, a change made to one name is seen under all of them.
pub fn replace_with_hard_links(
    group: &DuplicateGroupToCheck,
    cancel: &AtomicBool,
) -> Vec<HardLinkOutcome> {
    let ctx = Ctx::new(cancel);
    let all = |why: &str| {
        group
            .act_on
            .iter()
            .map(|file| HardLinkOutcome {
                path: file.path.clone(),
                error: Some(why.to_string()),
            })
            .collect::<Vec<_>>()
    };
    if let Some(why) = refused_outright(group) {
        return all(&why);
    }
    let Some(keep) = group
        .keep
        .iter()
        .find(|file| changed(file, &group.hash, &ctx).is_none())
    else {
        return all(NO_KEPT_COPY);
    };
    let keep_path = Path::new(&keep.path);
    let kept = sumafile_transfer::staging::file_identity(keep_path).ok();
    group
        .act_on
        .iter()
        .map(|target| HardLinkOutcome {
            path: target.path.clone(),
            error: if ctx.cancelled() {
                Some("cancelled".to_string())
            } else if already_the_kept_file(Path::new(&target.path), kept.as_ref()) {
                // Linked before, by this action on the same scan: it is the kept file, which was found
                // unchanged above. It has the kept file's time now, so it is not held to its own as scanned.
                None
            } else if let Some(why) = changed(target, &group.hash, &ctx) {
                Some(why)
            } else {
                link_over(keep_path, Path::new(&target.path), kept.as_ref()).err()
            },
        })
        .collect()
}

/// Whether `target` is another name of the kept file.
fn already_the_kept_file(
    target: &Path,
    kept: Option<&sumafile_transfer::staging::FileIdentity>,
) -> bool {
    kept.is_some()
        && sumafile_transfer::staging::file_identity(target)
            .ok()
            .as_ref()
            == kept
}

fn link_over(
    keep: &Path,
    target: &Path,
    kept: Option<&sumafile_transfer::staging::FileIdentity>,
) -> Result<(), String> {
    if !target.is_file() {
        return Err("It is gone".to_string());
    }
    // Already a name of the same file.
    if already_the_kept_file(target, kept) {
        return Ok(());
    }
    let temporary = beside(target)?;
    fs::hard_link(keep, &temporary).map_err(|error| {
        format!(
            "A hard link could not be made: {error}. Hard links need both files on one NTFS drive"
        )
    })?;
    if let Err(error) = fs::rename(&temporary, target) {
        let _ = fs::remove_file(&temporary);
        return Err(format!("The file could not be replaced: {error}"));
    }
    Ok(())
}

/// A hidden name beside `target` that nothing has.
fn beside(target: &Path) -> Result<PathBuf, String> {
    let folder = target.parent().ok_or("It is not in a folder")?;
    let name = target
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_default();
    for _ in 0..8 {
        let mut random = [0u8; 4];
        getrandom::fill(&mut random).map_err(|error| error.to_string())?;
        let candidate = folder.join(format!(
            ".{name}.{}.sumafile-link",
            crate::utils::hex_encode(random)
        ));
        if fs::symlink_metadata(&candidate).is_err() {
            return Ok(candidate);
        }
    }
    Err("No free temporary name was found beside it".to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::SystemTime;

    fn folder(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!(
            "sumafile_dup_act_{name}_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    fn as_scanned(path: &Path, check_content: bool) -> DuplicateFileAsScanned {
        let about = fs::metadata(path).unwrap();
        DuplicateFileAsScanned {
            path: path.to_string_lossy().to_string(),
            size: about.len(),
            modified_ms: about
                .modified()
                .unwrap()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_millis() as u64,
            check_content,
        }
    }

    fn hash_of(bytes: &[u8]) -> String {
        let mut hasher = sumafile_transfer::staging::ContentHasher::new();
        hasher.update(bytes);
        crate::utils::hex_encode(hasher.finish())
    }

    fn check(group: &DuplicateGroupToCheck) -> DuplicateGroupCheck {
        verify_groups(std::slice::from_ref(group), &AtomicBool::new(false))
            .unwrap()
            .remove(0)
    }

    #[test]
    fn a_group_as_the_scan_found_it_may_be_acted_on() {
        let folder = folder("as-found");
        let (a, b) = (folder.join("a.jpg"), folder.join("b.jpg"));
        fs::write(&a, b"same").unwrap();
        fs::write(&b, b"same").unwrap();
        let group = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, true)],
            act_on: vec![as_scanned(&b, true)],
        };
        assert_eq!(
            check(&group),
            DuplicateGroupCheck {
                ok: true,
                reason: None
            }
        );
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_file_that_changed_or_went_since_the_scan_stops_its_group() {
        let folder = folder("changed");
        let (a, b, c) = (folder.join("a"), folder.join("b"), folder.join("c"));
        for path in [&a, &b, &c] {
            fs::write(path, b"same").unwrap();
        }
        let group = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![as_scanned(&b, false), as_scanned(&c, false)],
        };
        // Another size.
        fs::write(&c, b"longer now").unwrap();
        let refused = check(&group);
        assert!(!refused.ok);
        assert!(refused
            .reason
            .unwrap()
            .contains("has changed since the scan"));
        // Gone.
        fs::remove_file(&c).unwrap();
        assert!(check(&group).reason.unwrap().contains("is gone"));
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn the_copy_that_stays_must_still_be_there_as_it_was() {
        let folder = folder("kept-gone");
        let (a, b) = (folder.join("a"), folder.join("b"));
        fs::write(&a, b"same").unwrap();
        fs::write(&b, b"same").unwrap();
        let group = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![as_scanned(&b, false)],
        };
        fs::remove_file(&a).unwrap();
        let refused = check(&group);
        assert!(!refused.ok);
        assert!(refused.reason.unwrap().contains("No copy that is kept"));
        let _ = fs::remove_dir_all(folder);
    }

    /// A file can be changed and given its old size and time back. Where its
    /// hash came from the cache, its contents are read again.
    #[test]
    fn a_file_with_its_old_size_and_time_but_other_contents_is_found_when_its_contents_are_checked()
    {
        let folder = folder("same-time");
        let (a, b) = (folder.join("a"), folder.join("b"));
        fs::write(&a, b"same").unwrap();
        fs::write(&b, b"same").unwrap();
        let scanned_b = as_scanned(&b, true);
        let time = fs::metadata(&b).unwrap().modified().unwrap();
        fs::write(&b, b"diff").unwrap();
        crate::file_ops::set_path_times(&b, fs::FileTimes::new().set_modified(time)).unwrap();
        let group = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![scanned_b.clone()],
        };
        let refused = check(&group);
        assert!(!refused.ok, "{refused:?}");
        assert!(refused
            .reason
            .unwrap()
            .contains("no longer has the contents"));
        // Without the content check it would have passed: that is why the check is asked for.
        let unchecked = DuplicateGroupToCheck {
            act_on: vec![DuplicateFileAsScanned {
                check_content: false,
                ..scanned_b
            }],
            ..group
        };
        assert!(check(&unchecked).ok);
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_group_with_no_copy_kept_or_matched_by_name_is_never_acted_on() {
        let folder = folder("rules");
        let (a, b) = (folder.join("a"), folder.join("b"));
        fs::write(&a, b"same").unwrap();
        fs::write(&b, b"same").unwrap();
        let all = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![],
            act_on: vec![as_scanned(&a, false), as_scanned(&b, false)],
        };
        assert!(check(&all)
            .reason
            .unwrap()
            .contains("one copy is always kept"));
        let by_name = DuplicateGroupToCheck {
            hash: String::new(),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![as_scanned(&b, false)],
        };
        assert!(check(&by_name)
            .reason
            .unwrap()
            .contains("matched by their names"));
        let both = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![as_scanned(&a, false)],
        };
        assert!(check(&both)
            .reason
            .unwrap()
            .contains("both kept and selected"));
        let _ = fs::remove_dir_all(folder);
    }

    fn to_link(keep: &[&Path], act_on: &[&Path], bytes: &[u8]) -> DuplicateGroupToCheck {
        DuplicateGroupToCheck {
            hash: hash_of(bytes),
            keep: keep.iter().map(|path| as_scanned(path, true)).collect(),
            act_on: act_on.iter().map(|path| as_scanned(path, true)).collect(),
        }
    }

    fn link(group: &DuplicateGroupToCheck) -> Vec<HardLinkOutcome> {
        replace_with_hard_links(group, &AtomicBool::new(false))
    }

    #[test]
    fn a_copy_replaced_by_a_hard_link_is_the_kept_file_under_its_own_name() {
        let folder = folder("link");
        let (keep, other) = (
            folder.join("keep.jpg"),
            folder.join("sub").join("other.jpg"),
        );
        fs::create_dir_all(other.parent().unwrap()).unwrap();
        fs::write(&keep, b"picture").unwrap();
        fs::write(&other, b"picture").unwrap();
        // The two copies were written at different times, as copies are. Linked, the copy takes the kept
        // file's time, and a second action on the same scan found it "changed since the scan": on Windows,
        // where the two writes above fall at different times, it failed so (CI run 48594750488).
        fs::File::options()
            .write(true)
            .open(&keep)
            .unwrap()
            .set_modified(std::time::SystemTime::now() - std::time::Duration::from_secs(60))
            .unwrap();
        let group = to_link(&[&keep], &[&other], b"picture");
        let outcomes = link(&group);
        assert_eq!(outcomes[0].error, None);
        assert_eq!(fs::read(&other).unwrap(), b"picture");
        assert_eq!(
            sumafile_transfer::staging::file_identity(&keep).unwrap(),
            sumafile_transfer::staging::file_identity(&other).unwrap()
        );
        // Nothing of the temporary name is left, and a second time changes nothing.
        let names = |dir: &Path| {
            fs::read_dir(dir)
                .unwrap()
                .map(|entry| entry.unwrap().file_name())
                .collect::<Vec<_>>()
        };
        assert_eq!(names(other.parent().unwrap()).len(), 1);
        assert_eq!(link(&group)[0].error, None);
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_copy_that_cannot_be_linked_is_left_as_it_was() {
        let folder = folder("no-link");
        let other = folder.join("other.jpg");
        fs::write(&other, b"picture").unwrap();
        // The file to keep is not there: no link can be made to it.
        let mut group = to_link(&[&other], &[&other], b"picture");
        group.keep[0].path = folder.join("gone.jpg").to_string_lossy().to_string();
        let outcomes = link(&group);
        assert!(outcomes[0].error.is_some());
        assert_eq!(fs::read(&other).unwrap(), b"picture");
        assert_eq!(
            fs::read_dir(&folder).unwrap().count(),
            1,
            "no temporary name is left"
        );
        let _ = fs::remove_dir_all(folder);
    }

    /// F10 of the audit of 2026-12-09. Two copies are kept, and the first of
    /// them changed after the scan. The group passed its check, because the
    /// second was still good, and the copy to replace was then linked to the
    /// first: it took the changed bytes under its own name.
    #[test]
    fn a_copy_is_linked_to_a_kept_copy_that_is_still_as_the_scan_found_it() {
        let folder = folder("two-kept");
        let (first, second, other) = (
            folder.join("first.jpg"),
            folder.join("second.jpg"),
            folder.join("other.jpg"),
        );
        for path in [&first, &second, &other] {
            fs::write(path, b"picture").unwrap();
        }
        let group = to_link(&[&first, &second], &[&other], b"picture");
        // Edited after the scan, to the same length.
        fs::write(&first, b"PICTURE").unwrap();

        let outcomes = link(&group);

        assert_eq!(outcomes[0].error, None);
        assert_eq!(fs::read(&other).unwrap(), b"picture");
        assert_eq!(
            sumafile_transfer::staging::file_identity(&second).unwrap(),
            sumafile_transfer::staging::file_identity(&other).unwrap(),
            "linked to the copy that is still good"
        );
        assert_eq!(
            fs::read(&first).unwrap(),
            b"PICTURE",
            "the edited file is left alone"
        );
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn nothing_is_linked_when_no_kept_copy_or_the_copy_itself_is_as_the_scan_found_it() {
        let folder = folder("none-good");
        let (keep, changed, good) = (
            folder.join("keep.jpg"),
            folder.join("changed.jpg"),
            folder.join("good.jpg"),
        );
        for path in [&keep, &changed, &good] {
            fs::write(path, b"picture").unwrap();
        }
        let group = to_link(&[&keep], &[&changed, &good], b"picture");

        // A copy to replace that changed keeps its own bytes; the other is linked.
        fs::write(&changed, b"my edit").unwrap();
        let outcomes = link(&group);
        // By its time, or by its bytes where the time is the same to the millisecond.
        assert!(
            outcomes[0].error.is_some(),
            "a copy that changed is not linked"
        );
        assert_eq!(outcomes[1].error, None);
        assert_eq!(fs::read(&changed).unwrap(), b"my edit");

        // The only kept copy changed: nothing more is linked.
        let again = folder.join("again.jpg");
        fs::write(&again, b"picture").unwrap();
        let group = to_link(&[&keep], &[&again], b"picture");
        fs::write(&keep, b"PICTURE").unwrap();
        let outcomes = link(&group);
        assert!(outcomes[0]
            .error
            .as_deref()
            .unwrap()
            .contains("No copy that is kept"));
        assert_eq!(fs::read(&again).unwrap(), b"picture");
        assert_ne!(
            sumafile_transfer::staging::file_identity(&keep).unwrap(),
            sumafile_transfer::staging::file_identity(&again).unwrap()
        );

        // A group matched by name, and one with the same file kept and replaced.
        let by_name = DuplicateGroupToCheck {
            hash: String::new(),
            ..to_link(&[&good], &[&again], b"picture")
        };
        assert!(link(&by_name)[0].error.is_some());
        let both = to_link(&[&again], &[&again], b"picture");
        assert!(link(&both)[0]
            .error
            .as_deref()
            .unwrap()
            .contains("both kept and selected"));
        let _ = fs::remove_dir_all(folder);
    }
}
