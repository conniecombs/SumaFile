//! What is checked before the duplicate checker removes or replaces a copy,
//! and replacing copies with hard links.
//!
//! A scan's result is a picture of the files when they were read. Between
//! then and the moment the user acts on it a file can be changed, moved or
//! deleted, and a copy that was to be kept can be the one that changed. So
//! before an action every file of a group is looked at again: the ones that
//! are to go and at least one that stays. Metadata is a cheap first screen.
//! Removal and hard-link replacement always verify content in the service,
//! even for a fresh scan and even when the caller skipped content preflight.

use super::read;
use super::Ctx;
use crate::models::PathOutcome;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::time::UNIX_EPOCH;
use sumafile_transfer::staging::{self, FileIdentity, SourceVersion};

/// A file of a group as the scan found it.
#[derive(Clone, Debug, Default, Deserialize, Serialize)]
pub struct DuplicateFileAsScanned {
    pub path: String,
    pub size: u64,
    #[serde(rename = "modifiedMs")]
    pub modified_ms: u64,
    /// Also hash during preflight. Final destructive actions always hash.
    #[serde(rename = "checkContent", default)]
    pub check_content: bool,
}

/// A group of copies, with the ones that stay and the ones an action is for.
#[derive(Clone, Debug, Default, Deserialize, Serialize)]
pub struct DuplicateGroupToCheck {
    /// The hash the scan found the group's files to have. Empty for a group
    /// matched by name, which no action is taken on. Disk cleanup labels
    /// its SHA-256 values with "sha256:". Unprefixed hashes are BLAKE3.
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
    verify_with(groups, &Ctx::new(cancel))
}

fn verify_with(
    groups: &[DuplicateGroupToCheck],
    ctx: &Ctx,
) -> Result<Vec<DuplicateGroupCheck>, String> {
    let mut checks = Vec::with_capacity(groups.len());
    for group in groups {
        if ctx.cancelled() {
            return Err("cancelled".to_string());
        }
        checks.push(verify_group(group, ctx));
    }
    // A cancel while the last group's files were read again left that group
    // refused, as a file that cannot be read: it is a cancel all the same.
    if ctx.cancelled() {
        return Err("cancelled".to_string());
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
    if !matches_scan(file, &about) {
        return Some(format!("{} has changed since the scan", file.path));
    }
    if file.check_content {
        match read::matches(path, hash, ctx) {
            Ok(true) => {}
            Ok(false) => {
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

fn matches_scan(file: &DuplicateFileAsScanned, about: &fs::Metadata) -> bool {
    let modified_ms = about
        .modified()
        .ok()
        .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
        .map_or(0, |since| {
            u64::try_from(since.as_millis()).unwrap_or(u64::MAX)
        });
    about.is_file() && about.len() == file.size && modified_ms == file.modified_ms
}

/// Exclude writers throughout the action. Windows removal also pins the
/// keeper's name. Hard-link publication needs DELETE access to the new
/// link, which is the same underlying file as the keeper.
struct Verified<'a> {
    path: &'a Path,
    _handle: fs::File,
    #[cfg(windows)]
    extra: super::extra_data::ExtraData,
    identity: FileIdentity,
    version: SourceVersion,
}

impl<'a> Verified<'a> {
    fn open(
        scanned: &'a DuplicateFileAsScanned,
        hash: &str,
        pin_name: bool,
        ctx: &Ctx,
    ) -> Result<Self, String> {
        if ctx.cancelled() {
            return Err("cancelled".into());
        }
        let path = Path::new(&scanned.path);
        let mut options = fs::OpenOptions::new();
        options.read(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE, FILE_SHARE_READ,
            };
            options
                .share_mode(if pin_name {
                    FILE_SHARE_READ
                } else {
                    FILE_SHARE_READ | FILE_SHARE_DELETE
                })
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
        }
        #[cfg(not(windows))]
        let _ = pin_name;
        let mut handle = options
            .open(path)
            .map_err(|e| format!("{} cannot be opened: {e}", scanned.path))?;
        let meta = handle.metadata().map_err(|e| e.to_string())?;
        if !matches_scan(scanned, &meta) || meta.file_type().is_symlink() {
            return Err(format!("{} has changed since the scan", scanned.path));
        }
        let identity = staging::open_file_identity(&handle)
            .ok_or_else(|| format!("Cannot verify the identity of {}", scanned.path))?;
        let version = staging::capture_source_version_from_open_file(&handle, &meta, None);
        if !read::matches_open(&mut handle, hash, ctx).map_err(|e| e.to_string())? {
            return Err(format!(
                "{} no longer has the contents of its copies",
                scanned.path
            ));
        }
        let checked = Self {
            path,
            #[cfg(windows)]
            extra: super::extra_data::ExtraData::read(&handle, path, &meta, identity, ctx)?,
            _handle: handle,
            identity,
            version,
        };
        checked.require_current(ctx)?;
        Ok(checked)
    }

    fn require_current(&self, ctx: &Ctx) -> Result<(), String> {
        if ctx.cancelled() {
            return Err("cancelled".into());
        }
        #[cfg(windows)]
        self.extra.require_current(&self._handle, self.path)?;
        if staging::file_identity(self.path)? != self.identity {
            return Err(format!("{} was replaced", self.path.display()));
        }
        Ok(())
    }
}

fn verified_keeper<'a>(
    group: &'a DuplicateGroupToCheck,
    pin_name: bool,
    ctx: &Ctx,
) -> Result<Verified<'a>, String> {
    if let Some(reason) = refused_outright(group) {
        return Err(reason);
    }
    for file in &group.keep {
        if let Ok(verified) = Verified::open(file, &group.hash, pin_name, ctx) {
            return Ok(verified);
        }
        if ctx.cancelled() {
            return Err("cancelled".into());
        }
    }
    Err(NO_KEPT_COPY.into())
}

/// Verify a complete group before removing anything. Only this group holds
/// handles. A failed group does not stop a later, independent group.
pub fn remove_copies(
    groups: &[DuplicateGroupToCheck],
    permanent: bool,
    cancel: &AtomicBool,
) -> Vec<PathOutcome> {
    let ctx = Ctx::new(cancel);
    let mut trash = None;
    let mut outcomes = Vec::new();
    for group in groups {
        let checked = verified_keeper(group, true, &ctx).and_then(|keeper| {
            let targets = group
                .act_on
                .iter()
                .map(|file| Verified::open(file, &group.hash, false, &ctx))
                .collect::<Result<Vec<_>, _>>()?;
            if targets
                .iter()
                .any(|target| target.identity == keeper.identity)
            {
                return Err("A selected path already names the kept file".into());
            }
            #[cfg(windows)]
            for target in &targets {
                target.extra.require_same(&keeper.extra, target.path)?;
            }
            Ok((keeper, targets))
        });
        let (keeper, targets) = match checked {
            Ok(pair) => pair,
            Err(reason) => {
                outcomes.extend(
                    group
                        .act_on
                        .iter()
                        .map(|item| PathOutcome::failed(&item.path, reason.clone())),
                );
                continue;
            }
        };
        if !permanent {
            trash.get_or_insert_with(crate::file_ops::TrashBatch::new);
        }
        for (item, target) in group.act_on.iter().zip(targets) {
            let current = keeper
                .require_current(&ctx)
                .and_then(|()| target.require_current(&ctx));
            let outcome = if let Err(reason) = current {
                PathOutcome::failed(&item.path, reason)
            } else if let Some(batch) = &mut trash {
                batch.recycle(outcomes.len(), &item.path)
            } else {
                // The service compares file IDs again and deletes by the checked handle.
                match staging::delete_verified_source(target.path, &target.version) {
                    Ok(()) => PathOutcome::done(&item.path, None),
                    Err(reason) => PathOutcome::failed(&item.path, reason),
                }
            };
            outcomes.push(outcome);
        }
    }
    if let Some(batch) = trash {
        batch.record_results(&mut outcomes);
    }
    outcomes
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
    // A parked copy can disappear with the next Undo or Redo. It cannot
    // justify deleting an ordinary file, even if their contents match.
    for file in group.keep.iter().chain(&group.act_on) {
        if let Err(reason) = crate::file_ops::recovery::require_ordinary(Path::new(&file.path)) {
            return Some(reason);
        }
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
    let keeper = match verified_keeper(group, false, &ctx) {
        Ok(file) => file,
        Err(reason) => return all(&reason),
    };
    group
        .act_on
        .iter()
        .map(|target| HardLinkOutcome {
            path: target.path.clone(),
            error: link_over(&keeper, target, &group.hash, &ctx).err(),
        })
        .collect()
}

fn link_over(
    keeper: &Verified<'_>,
    scanned: &DuplicateFileAsScanned,
    hash: &str,
    ctx: &Ctx,
) -> Result<(), String> {
    let target = Path::new(&scanned.path);
    keeper.require_current(ctx)?;
    // An earlier link already made this the kept file, with its modification time.
    if staging::file_identity(target)? == keeper.identity {
        return Ok(());
    }
    let checked = Verified::open(scanned, hash, false, ctx)?;
    #[cfg(windows)]
    checked.extra.require_same(&keeper.extra, target)?;
    let keep = keeper.path;
    let temporary = beside(target)?;
    fs::hard_link(keep, &temporary).map_err(|error| {
        format!(
            "A hard link could not be made: {error}. Hard links need both files on one NTFS drive"
        )
    })?;
    let result = publish_link(&temporary, keeper, &checked, ctx);
    if result.is_err() && staging::file_identity(&temporary).ok() == Some(keeper.identity) {
        let _ = fs::remove_file(&temporary);
    }
    result
}

fn publish_link(
    temporary: &Path,
    keeper: &Verified<'_>,
    target: &Verified<'_>,
    ctx: &Ctx,
) -> Result<(), String> {
    #[cfg(windows)]
    let link = {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE,
            FILE_SHARE_READ,
        };
        fs::OpenOptions::new()
            .access_mode(DELETE | FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(temporary)
            .map_err(|e| e.to_string())?
    };
    #[cfg(windows)]
    let link_id = staging::open_file_identity(&link);
    #[cfg(not(windows))]
    let link_id = staging::file_identity(temporary).ok();
    if link_id != Some(keeper.identity) {
        return Err("The hard link no longer refers to the kept file".into());
    }
    keeper.require_current(ctx)?;
    target.require_current(ctx)?;
    #[cfg(windows)]
    let result = staging::replace_open_by_handle(&link, target.path);
    #[cfg(not(windows))]
    let result = fs::rename(temporary, target.path);
    result.map_err(|error| format!("The file could not be replaced: {error}"))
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
        // The first target is valid. A change to the second still blocks
        // the entire group for either removal mode.
        for permanent in [true, false] {
            let refused = remove_copies(
                std::slice::from_ref(&group),
                permanent,
                &AtomicBool::new(false),
            );
            assert_eq!(refused.len(), 2);
            assert!(refused.iter().all(|item| item.error.is_some()));
            assert_eq!(fs::read(&b).unwrap(), b"same");
            assert_eq!(fs::read(&c).unwrap(), b"longer now");
        }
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

    #[test]
    fn final_actions_rehash_both_sides_even_when_metadata_preflight_passed() {
        for check_content in [true, false] {
            for keeper_changed in [true, false] {
                let folder = folder("same-time");
                let (a, b, c, d) = (
                    folder.join("a"),
                    folder.join("b"),
                    folder.join("c"),
                    folder.join("d"),
                );
                for path in [&a, &b, &c, &d] {
                    fs::write(path, b"same").unwrap();
                }
                let group = DuplicateGroupToCheck {
                    hash: hash_of(b"same"),
                    keep: vec![as_scanned(&a, check_content)],
                    act_on: vec![as_scanned(&b, check_content)],
                };
                let changed = if keeper_changed { &a } else { &b };
                let time = fs::metadata(changed).unwrap().modified().unwrap();
                fs::write(changed, b"diff").unwrap();
                crate::file_ops::set_path_times(changed, fs::FileTimes::new().set_modified(time))
                    .unwrap();
                assert_eq!(check(&group).ok, !check_content);
                assert!(link(&group)[0].error.is_some());
                let independent = to_link(&[&c], &[&d], b"same");
                let result = remove_copies(&[group, independent], true, &AtomicBool::new(false));
                assert!(result[0].error.is_some());
                assert_eq!(result[1].error, None);
                assert!(a.exists() && b.exists() && c.exists() && !d.exists());
                assert_eq!(fs::read(changed).unwrap(), b"diff");
                let _ = fs::remove_dir_all(folder);
            }
        }
    }

    #[test]
    fn a_cancel_or_missing_keeper_preserves_the_entire_group() {
        let folder = folder("remove-cancel");
        let (a, b, c) = (folder.join("a"), folder.join("b"), folder.join("c"));
        for path in [&a, &b, &c] {
            fs::write(path, b"same").unwrap();
        }
        let group = to_link(&[&a], &[&b, &c], b"same");
        assert!(
            remove_copies(std::slice::from_ref(&group), true, &AtomicBool::new(true))
                .iter()
                .all(|item| item.error.as_deref() == Some("cancelled"))
        );
        fs::remove_file(&a).unwrap();
        assert!(remove_copies(&[group], true, &AtomicBool::new(false))
            .iter()
            .all(|item| item.error.is_some()));
        assert!(b.exists() && c.exists());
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

    /// A cancel that came while the last group's file was read again left
    /// that group refused, as a file that "cannot be read: cancelled", and
    /// the verify answered as if it had finished. A cancel answers cancelled
    /// wherever it comes.
    #[test]
    fn a_cancel_while_the_last_group_is_read_answers_cancelled() {
        let folder = folder("cancel-last");
        let (a, b) = (folder.join("a"), folder.join("b"));
        fs::write(&a, b"same").unwrap();
        fs::write(&b, b"same").unwrap();
        let group = DuplicateGroupToCheck {
            hash: hash_of(b"same"),
            keep: vec![as_scanned(&a, false)],
            act_on: vec![as_scanned(&b, true)],
        };
        let cancel = AtomicBool::new(false);
        // The file is opened slowly, as on a share; the cancel comes while it waits.
        let ctx = Ctx {
            wait: std::time::Duration::from_secs(1),
            ..Ctx::new(&cancel)
        };
        let answer = std::thread::scope(|scope| {
            scope.spawn(|| {
                std::thread::sleep(std::time::Duration::from_millis(100));
                cancel.store(true, std::sync::atomic::Ordering::Relaxed);
            });
            verify_with(std::slice::from_ref(&group), &ctx)
        });
        assert_eq!(answer, Err("cancelled".to_string()));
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

    #[cfg(windows)]
    #[test]
    fn differing_streams_block_removal_even_if_the_main_data_is_identical() {
        let root = folder("remove-streams");
        let keep = root.join("original.bin");
        let other = root.join("copy.bin");
        let plain = root.join("plain.bin");
        for path in [&keep, &other, &plain] {
            fs::write(path, b"same bytes").unwrap();
        }
        let notes = other.with_file_name("copy.bin:notes");
        fs::write(&notes, b"do not lose this attachment").unwrap();
        let group = to_link(&[&keep], &[&plain, &other], b"same bytes");
        let result = remove_copies(&[group], true, &AtomicBool::new(false));
        let preserved = plain.exists()
            && fs::read(&notes).ok().as_deref() == Some(&b"do not lose this attachment"[..]);
        fs::remove_dir_all(root).unwrap();
        assert!(
            preserved,
            "name, size and main-stream equality were insufficient"
        );
        assert_eq!(result.len(), 2);
        assert!(result.iter().all(|item| item
            .error
            .as_deref()
            .is_some_and(|why| why.contains("data stream"))));
    }

    #[cfg(windows)]
    #[test]
    fn differing_streams_block_link_replacement_even_with_equal_stream_names_and_sizes() {
        let root = folder("link-streams");
        let keep = root.join("original.bin");
        let other = root.join("copy.bin");
        for path in [&keep, &other] {
            fs::write(path, b"same bytes").unwrap();
        }
        fs::write(keep.with_file_name("original.bin:notes"), b"left").unwrap();
        let notes = other.with_file_name("copy.bin:notes");
        fs::write(&notes, b"mine").unwrap();
        let result = link(&to_link(&[&keep], &[&other], b"same bytes"));
        let found = fs::read(&notes).unwrap();
        fs::remove_dir_all(root).unwrap();
        assert_eq!(found, b"mine");
        assert!(result[0]
            .error
            .as_deref()
            .is_some_and(|why| why.contains("data stream")));
    }

    #[cfg(windows)]
    #[test]
    fn a_user_attribute_must_also_be_present_on_the_keeper() {
        let root = folder("user-ea");
        let keep = root.join("original");
        let other = root.join("annotated");
        for path in [&keep, &other] {
            fs::write(path, b"same bytes").unwrap();
        }
        let annotate = |path: &Path| {
            let file = fs::OpenOptions::new()
                .read(true)
                .write(true)
                .open(path)
                .unwrap();
            crate::file_ops::give_an_extended_attribute(&file, path);
        };
        annotate(&other);
        let group = to_link(&[&keep], &[&other], b"same bytes");
        let linked = link(&group);
        let removed = remove_copies(&[group], true, &AtomicBool::new(false));
        for error in [&linked[0].error, &removed[0].error] {
            assert!(
                error
                    .as_deref()
                    .is_some_and(|s| s.contains("extended attributes")),
                "{error:?}"
            );
        }
        assert!(other.exists());
        annotate(&keep);
        let linked = link(&to_link(&[&keep], &[&other], b"same bytes"));
        fs::remove_dir_all(root).unwrap();
        assert!(linked[0].error.is_none(), "{:?}", linked[0].error);
    }

    #[cfg(windows)]
    #[test]
    fn an_active_stream_writer_blocks_both_actions() {
        let root = folder("open-stream");
        let keep = root.join("original");
        let other = root.join("annotated");
        for path in [&keep, &other] {
            fs::write(path, b"same bytes").unwrap();
            fs::write(format!("{}:notes", path.display()), b"same notes").unwrap();
        }
        let notes = other.with_file_name("annotated:notes");
        let writer = fs::OpenOptions::new().write(true).open(&notes).unwrap();
        let group = to_link(&[&keep], &[&other], b"same bytes");
        let linked = link(&group);
        let removed = remove_copies(&[group], true, &AtomicBool::new(false));
        drop(writer);
        let unchanged = fs::read(&notes).unwrap();
        let separate =
            staging::file_identity(&keep).unwrap() != staging::file_identity(&other).unwrap();
        fs::remove_dir_all(root).unwrap();
        assert!(separate);
        assert_eq!(unchanged, b"same notes");
        assert!(linked[0].error.is_some() && removed[0].error.is_some());
    }

    #[cfg(windows)]
    #[test]
    fn matching_streams_allow_hard_links_and_removal() {
        let root = folder("equal-streams");
        let keep = root.join("original.bin");
        let other = root.join("copy.bin");
        let redundant = root.join("redundant.bin");
        for path in [&keep, &other, &redundant] {
            fs::write(path, b"same bytes").unwrap();
            fs::write(format!("{}:notes", path.display()), b"kept value").unwrap();
            fs::write(format!("{}:more", path.display()), b"also kept").unwrap();
        }
        let linked = link(&to_link(&[&keep], &[&other], b"same bytes"));
        let removed = remove_copies(
            &[to_link(&[&keep], &[&redundant], b"same bytes")],
            true,
            &AtomicBool::new(false),
        );
        let preserved = fs::read(other.with_file_name("copy.bin:notes")).unwrap();
        let same =
            staging::file_identity(&keep).unwrap() == staging::file_identity(&other).unwrap();
        let gone = !redundant.exists();
        fs::remove_dir_all(root).unwrap();
        assert!(linked[0].error.is_none(), "{:?}", linked[0].error);
        assert!(removed[0].error.is_none(), "{:?}", removed[0].error);
        assert!(same && gone);
        assert_eq!(preserved, b"kept value");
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
