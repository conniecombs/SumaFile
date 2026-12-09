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
    if group.hash.is_empty() {
        return DuplicateGroupCheck::refused(
            "These files were matched by their names, not their contents: scan by content to act on them".to_string(),
        );
    }
    if group.keep.is_empty() {
        return DuplicateGroupCheck::refused(
            "Every copy is selected: one copy is always kept".to_string(),
        );
    }
    let keep_paths: Vec<String> = group.keep.iter().map(|file| key(&file.path)).collect();
    if let Some(file) = group
        .act_on
        .iter()
        .find(|file| keep_paths.contains(&key(&file.path)))
    {
        return DuplicateGroupCheck::refused(format!("{} is both kept and selected", file.path));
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
        return DuplicateGroupCheck::refused(
            "No copy that is kept is still as the scan found it: nothing in this group was touched"
                .to_string(),
        );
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

/// Replaces each of `replace` with a hard link to `keep`: one file on the
/// drive with several names, which takes the space of one. Each name is
/// replaced in two steps that never leave it empty: a link to `keep` is made
/// beside it under a hidden temporary name, and is then renamed over it. A
/// file whose link cannot be made (another drive, a drive without hard links)
/// or whose name cannot be taken (it is open, or read-only) is left as it was.
///
/// After this, a change made to one name is seen under all of them.
pub fn replace_with_hard_links(keep: &str, replace: &[String]) -> Vec<HardLinkOutcome> {
    let keep_path = Path::new(keep);
    let kept = sumafile_transfer::staging::file_identity(keep_path).ok();
    replace
        .iter()
        .map(|target| HardLinkOutcome {
            path: target.clone(),
            error: link_over(keep_path, Path::new(target), kept.as_ref()).err(),
        })
        .collect()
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
    if kept.is_some()
        && sumafile_transfer::staging::file_identity(target)
            .ok()
            .as_ref()
            == kept
    {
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
        filetime::set_file_mtime(&b, filetime::FileTime::from_system_time(time)).unwrap();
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
        let outcomes = replace_with_hard_links(
            &keep.to_string_lossy(),
            &[other.to_string_lossy().to_string()],
        );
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
        assert_eq!(
            replace_with_hard_links(
                &keep.to_string_lossy(),
                &[other.to_string_lossy().to_string()]
            )[0]
            .error,
            None
        );
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_copy_that_cannot_be_linked_is_left_as_it_was() {
        let folder = folder("no-link");
        let other = folder.join("other.jpg");
        fs::write(&other, b"picture").unwrap();
        // The file to keep is not there: no link can be made to it.
        let outcomes = replace_with_hard_links(
            &folder.join("gone.jpg").to_string_lossy(),
            &[other.to_string_lossy().to_string()],
        );
        assert!(outcomes[0]
            .error
            .as_deref()
            .unwrap()
            .contains("hard link could not be made"));
        assert_eq!(fs::read(&other).unwrap(), b"picture");
        assert_eq!(
            fs::read_dir(&folder).unwrap().count(),
            1,
            "no temporary name is left"
        );
        let gone = replace_with_hard_links(
            &other.to_string_lossy(),
            &[folder.join("missing").to_string_lossy().to_string()],
        );
        assert!(gone[0].error.is_some());
        let _ = fs::remove_dir_all(folder);
    }
}
