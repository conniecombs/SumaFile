//! Recovery siblings can be in an ordinary folder long after the engine exits.
//! Test the public commands with real files, including stale cleanup selections.

use simplefile_core::cleanup::scan_disk_cleanup;
use simplefile_core::duplicates::act::{
    remove_copies, replace_with_hard_links, verify_groups, DuplicateFileAsScanned,
    DuplicateGroupToCheck,
};
use simplefile_core::duplicates::{scan_duplicates, DuplicateScanOptions};
use simplefile_core::file_ops::{
    batch_rename, check_ordinary_tree, create_directory, create_file, delete_entry, rename_entry,
    RenameRequest,
};
use simplefile_core::links::{create_link, NewLink};
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::AtomicBool;
use std::time::UNIX_EPOCH;

const ORIGINAL: &str = ".SUMAFILE-0123456789abcdef0123456789ABCDEF.Original";
const READY: &str = ".sumafile-0123456789abcdef0123456789abcdef.ready";
const UNDO: &str = ".Sumafile-0123456789abcdef0123456789abcdef.UNDO";
const ORDINARY: &str = ".sumafile-0123456789abcdef0123456789abcdef.ready.txt";

struct Folder(PathBuf);

impl Folder {
    fn new() -> Self {
        let mut nonce = [0; 16];
        getrandom::fill(&mut nonce).unwrap();
        let path =
            std::env::temp_dir().join(format!("sumafile-recovery-{}", u128::from_le_bytes(nonce)));
        fs::create_dir(&path).unwrap();
        Self(path)
    }

    fn path(&self, name: &str) -> String {
        self.0.join(name).to_str().unwrap().to_owned()
    }

    fn file(&self, name: &str) -> String {
        let path = self.path(name);
        fs::write(&path, b"retained").unwrap();
        path
    }
}

impl Drop for Folder {
    fn drop(&mut self) {
        fs::remove_dir_all(&self.0).unwrap();
    }
}

#[test]
fn recovery_siblings_cannot_be_created_or_claimed_by_renaming() {
    let dir = Folder::new();
    let file = create_file(&dir.path(""), ORDINARY).unwrap();
    assert!(create_file(&dir.path(""), READY).is_err());
    assert!(create_directory(&dir.path(""), ORIGINAL).is_err());
    assert!(rename_entry(&file, UNDO).is_err());
    let renamed = rename_entry(&file, "photo.ready").unwrap();
    delete_entry(&renamed).unwrap();
}

#[test]
fn permanent_delete_preserves_a_retained_original() {
    let dir = Folder::new();
    let path = dir.file(ORIGINAL);
    assert!(delete_entry(&path).is_err());
    assert_eq!(fs::read(path).unwrap(), b"retained");
}

#[test]
fn deleting_a_tree_checks_for_recovery_files_before_deleting_anything() {
    let dir = Folder::new();
    fs::create_dir_all(dir.0.join("tree/sub")).unwrap();
    let ordinary = dir.file("tree/a");
    let parked = dir.file(&format!("tree/sub/{UNDO}"));
    assert!(delete_entry(&dir.path("tree")).is_err());
    assert_eq!(fs::read(ordinary).unwrap(), b"retained");
    assert_eq!(fs::read(parked).unwrap(), b"retained");
}

fn request(path: &str, name: &str) -> RenameRequest {
    RenameRequest {
        path: path.to_owned(),
        new_name: name.to_owned(),
        reviewed_revision: None,
    }
}

#[test]
fn an_ancestor_rename_preserves_the_parked_file_and_the_rest_of_the_batch() {
    let dir = Folder::new();
    fs::create_dir_all(dir.0.join("album/sub")).unwrap();
    let parked = dir.file(&format!("album/sub/{ORIGINAL}"));
    let ordinary = dir.file("other.txt");
    let album = dir.path("album");
    assert!(rename_entry(&album, "changed").is_err());
    assert!(batch_rename(vec![
        request(&ordinary, "first.txt"),
        request(&album, "changed"),
        request(&dir.path("album/sub"), "nested"),
    ])
    .is_err());
    assert_eq!(fs::read(ordinary).unwrap(), b"retained");
    assert_eq!(fs::read(parked).unwrap(), b"retained");
    assert!(!dir.0.join("changed").exists());
}

#[test]
fn a_clean_folder_can_be_renamed_after_cancelling_the_walk() {
    let dir = Folder::new();
    let album = dir.0.join("album");
    fs::create_dir_all(album.join("sub")).unwrap();
    dir.file("album/sub/photo.ready");
    let visits = std::cell::Cell::new(0);
    let result = check_ordinary_tree(&album, || {
        visits.set(visits.get() + 1);
        if visits.get() == 3 {
            return Err("cancelled".to_string());
        }
        Ok(())
    });
    assert_eq!(result.unwrap_err(), "cancelled");
    let renamed = rename_entry(&dir.path("album"), "changed").unwrap();
    assert_eq!(renamed, dir.path("changed"));
    assert_eq!(
        fs::read(dir.path("changed/sub/photo.ready")).unwrap(),
        b"retained"
    );
}

#[test]
fn rename_preflights_the_whole_batch_in_both_directions() {
    let dir = Folder::new();
    let parked = dir.file(UNDO);
    let ordinary = dir.file(ORDINARY);
    let other = dir.file("other");
    assert!(rename_entry(&parked, "exposed").is_err());
    for invalid in [request(&parked, "exposed"), request(&other, READY)] {
        assert!(batch_rename(vec![request(&ordinary, "first"), invalid]).is_err());
        assert_eq!(fs::read(&ordinary).unwrap(), b"retained");
        assert_eq!(fs::read(&parked).unwrap(), b"retained");
        assert_eq!(fs::read_dir(&dir.0).unwrap().count(), 3);
    }
}

#[test]
fn hard_links_cannot_alias_recovery_files_or_claim_recovery_names() {
    let dir = Folder::new();
    let parked = dir.file(ORIGINAL);
    let ordinary = dir.file(ORDINARY);
    assert!(create_link(NewLink::Hard, &parked, &dir.path("alias")).is_err());
    assert!(create_link(NewLink::Hard, &ordinary, &dir.path(UNDO)).is_err());
    assert_eq!(fs::read_dir(&dir.0).unwrap().count(), 2);
}

#[test]
fn both_cleanup_scans_ignore_only_reserved_names() {
    let dir = Folder::new();
    for name in [READY, ORIGINAL, UNDO, ORDINARY, "photo.ready"] {
        dir.file(name);
    }
    let cancel = AtomicBool::new(false);
    let cleanup = scan_disk_cleanup(&dir.path(""), Some(1), &cancel, |_, _, _| {}).unwrap();
    assert_eq!(cleanup.scanned_files, 2);
    assert_eq!(cleanup.large_files.len(), 2);
    assert_eq!(cleanup.duplicates[0].files.len(), 2);
    let options = DuplicateScanOptions {
        roots: vec![dir.path("")],
        ..Default::default()
    };
    let duplicates = scan_duplicates(options, &cancel, |_, _, _| {}).unwrap();
    assert_eq!(duplicates.scanned_files, 2);
    assert_eq!(duplicates.groups[0].files.len(), 2);
}

#[cfg(windows)]
#[test]
fn cleanup_rechecks_the_name_even_with_a_matching_revision() {
    let dir = Folder::new();
    let path = dir.file(READY);
    let file = simplefile_core::models::CleanupFile {
        revision: sumafile_transfer::staging::undo_revision(std::path::Path::new(&path), None),
        path,
        size: 8,
    };
    assert!(file.revision.is_some());
    assert!(simplefile_core::cleanup::remove_reviewed_file(&file, true)
        .error
        .is_some());
    assert_eq!(fs::read(file.path).unwrap(), b"retained");
}

fn scanned(path: String) -> DuplicateFileAsScanned {
    let meta = fs::metadata(&path).unwrap();
    let time = meta.modified().unwrap().duration_since(UNIX_EPOCH).unwrap();
    DuplicateFileAsScanned {
        path,
        size: meta.len(),
        modified_ms: time.as_millis() as u64,
        check_content: true,
    }
}

#[test]
fn a_parked_file_is_neither_a_duplicate_target_nor_a_safe_kept_copy() {
    let dir = Folder::new();
    let cancel = AtomicBool::new(false);
    let ordinary = scanned(dir.file(ORDINARY));
    let other = dir.file("other");
    let mut cleanup = scan_disk_cleanup(&dir.path(""), Some(1), &cancel, |_, _, _| {}).unwrap();
    let hash = format!("sha256:{}", cleanup.duplicates.remove(0).hash);
    let valid = DuplicateGroupToCheck {
        hash: hash.clone(),
        keep: vec![ordinary.clone()],
        act_on: vec![scanned(other.clone())],
    };
    assert!(verify_groups(&[valid], &cancel).unwrap()[0].ok);
    fs::rename(other, dir.path(ORIGINAL)).unwrap();
    let parked = scanned(dir.path(ORIGINAL));
    for (keeper, target) in [(&parked, &ordinary), (&ordinary, &parked)] {
        let group = DuplicateGroupToCheck {
            hash: hash.clone(),
            keep: vec![keeper.clone()],
            act_on: vec![target.clone()],
        };
        let groups = std::slice::from_ref(&group);
        assert!(!verify_groups(groups, &cancel).unwrap()[0].ok);
        assert!(remove_copies(groups, true, &cancel)[0].error.is_some());
        assert!(replace_with_hard_links(&group, &cancel)[0].error.is_some());
        assert_eq!(fs::read(&keeper.path).unwrap(), b"retained");
        assert_eq!(fs::read(&target.path).unwrap(), b"retained");
    }
}
