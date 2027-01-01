//! The source uses the NTFS temporary directory. The destination can be
//! shared with other tests, so cleanup must never walk or remove a directory.
use super::super::{
    copy_alternate_streams_checked, volume_flags, StreamsNotCopied, FILE_NAMED_STREAMS,
    FILE_SUPPORTS_EXTENDED_ATTRIBUTES,
};
use super::{
    download_with_an_extended_attribute, folder, give_an_extended_attribute, open_new, remove,
};
use std::fs;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_HIDDEN, FILE_FLAG_DELETE_ON_CLOSE};

fn select_volume(expected: Option<&str>, actual: Option<&str>) -> Result<bool, &'static str> {
    if expected.is_some_and(|name| actual.is_none_or(|fs| !name.eq_ignore_ascii_case(fs))) {
        return Err("Missing test volume or unexpected file system");
    }
    Ok(actual
        .is_some_and(|fs| fs.eq_ignore_ascii_case("fat32") || fs.eq_ignore_ascii_case("exfat")))
}

// CREATE_NEW rejects any existing entry. Delete-on-close only retires
// this handle's file, including when an assertion fails.
fn temporary_partial(path: &Path) -> std::io::Result<fs::File> {
    fs::OpenOptions::new()
        .read(true)
        .write(true)
        .create_new(true)
        .share_mode(0)
        .attributes(FILE_ATTRIBUTE_HIDDEN)
        .custom_flags(FILE_FLAG_DELETE_ON_CLOSE)
        .open(path)
}

#[test]
fn an_ea_and_a_stream_copied_to_a_drive_without_streams_or_eas() {
    let target = std::env::var_os("SUMAFILE_TEST_ROOT").map(PathBuf::from);
    let expected = std::env::var_os("SUMAFILE_TEST_FILESYSTEM").map(|s| s.into_string().unwrap());
    let actual = target
        .as_deref()
        .filter(|path| path.is_absolute() && path.is_dir())
        .and_then(|path| crate::utils::volume_facts(path).file_system);
    if !select_volume(expected.as_deref(), actual.as_deref()).unwrap() {
        eprintln!("No FAT32 or exFAT destination selected");
        return;
    }
    let target = target.unwrap();
    let check = |source: &Path, opened: &fs::File| {
        let id = sumafile_transfer::ids::generate_transfer_operation_id();
        let copy = target.join(format!("simplefile-ea-{id}.tmp"));
        let written = temporary_partial(&copy).unwrap();
        let flags = volume_flags(&written).expect("Could not identify the test file's volume");
        assert_eq!(
            flags & (FILE_NAMED_STREAMS | FILE_SUPPORTS_EXTENDED_ATTRIBUTES),
            0
        );
        assert_eq!(
            copy_alternate_streams_checked(opened, source, &written, &copy, true, false),
            Err(StreamsNotCopied::Unsupported)
        );
    };

    let root = folder("ea-to-fat");
    let (source, opened, _, written) = download_with_an_extended_attribute(&root);
    drop(written);
    check(&source, &opened);
    let plain = root.join("plain.exe");
    let only_ea = open_new(&plain);
    give_an_extended_attribute(&only_ea, &plain);
    check(&plain, &only_ea);
    drop((opened, only_ea));
    remove(&root);
}

#[test]
fn requested_volume_cannot_pass_by_skipping_the_fixture() {
    assert_eq!(select_volume(None, None), Ok(false));
    assert_eq!(select_volume(None, Some("NTFS")), Ok(false));
    assert_eq!(select_volume(Some("fat32"), Some("FAT32")), Ok(true));
    assert_eq!(select_volume(Some("exfat"), Some("exFAT")), Ok(true));
    assert!(select_volume(Some("fat32"), None).is_err());
    assert!(select_volume(Some("exfat"), Some("NTFS")).is_err());
    assert!(select_volume(Some("fat32"), Some("exFAT")).is_err());
}

#[test]
fn fixture_cleanup_only_removes_the_file_it_created() {
    let root = folder("fat-ownership");
    let existing = root.join("existing.tmp");
    fs::write(&existing, b"keep").unwrap();
    assert!(temporary_partial(&existing).is_err());
    let owned = root.join("owned.tmp");
    drop(temporary_partial(&owned).unwrap());
    assert!(!owned.try_exists().unwrap());
    assert_eq!(fs::read(&existing).unwrap(), b"keep");
    fs::remove_file(existing).unwrap();
    fs::remove_dir(root).unwrap();
}
