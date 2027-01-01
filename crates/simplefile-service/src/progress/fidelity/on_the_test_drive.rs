//! Exercise the service on the requested Windows volume. An ordinary test run
//! uses the temporary directory. Qualification must name an existing root and
//! its actual filesystem, including on hosts where the temp drive is NTFS.

use super::efs::{efs_tested, encrypt, encrypted};
use super::windows::{set_attributes, shown, HIDDEN, SYSTEM};
use super::{transfer_with, unique_root, without_retries};
use crate::progress::{crash, execute::test_faults};
use std::fs;
use std::path::{Path, PathBuf};
use sumafile_transfer::staging::{file_identity, FileIdentity, VERIFY_CHUNK};

const FILE_SUPPORTS_ENCRYPTION: u32 = 0x0002_0000;
const FILE_NAMED_STREAMS: u32 = 0x0004_0000;

struct Volume {
    name: String,
    flags: u32,
}

impl Volume {
    fn is_fat_family(&self) -> bool {
        let name = self.name.to_ascii_uppercase();
        name == "EXFAT" || name.starts_with("FAT")
    }

    fn holds_streams(&self) -> bool {
        self.flags & FILE_NAMED_STREAMS != 0
    }
}

/// Read both facts from the same open directory, including for volume mounts.
fn volume(folder: &Path) -> Volume {
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        GetVolumeInformationByHandleW, FILE_FLAG_BACKUP_SEMANTICS,
    };
    let handle = fs::OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(folder)
        .unwrap();
    let mut name = [0u16; 32];
    let mut flags = 0u32;
    // SAFETY: the directory handle and both output buffers outlive the call.
    let answered = unsafe {
        GetVolumeInformationByHandleW(
            handle.as_raw_handle() as _,
            std::ptr::null_mut(),
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut flags,
            name.as_mut_ptr(),
            name.len() as u32,
        )
    } != 0;
    assert!(answered, "{}", std::io::Error::last_os_error());
    let length = name.iter().position(|&unit| unit == 0).unwrap();
    assert!(length > 0);
    Volume {
        name: String::from_utf16(&name[..length]).unwrap(),
        flags,
    }
}

fn test_folder(name: &str) -> (PathBuf, Volume) {
    let drive = crash::test_root(name);
    let parent = drive.parent().unwrap();
    assert!(
        parent.is_absolute() && parent.is_dir(),
        "{}",
        parent.display()
    );
    let actual = volume(parent);
    if let Some(expected) = std::env::var_os("SUMAFILE_TEST_FILESYSTEM") {
        assert!(
            std::env::var_os("SUMAFILE_TEST_ROOT").is_some(),
            "SUMAFILE_TEST_FILESYSTEM requires SUMAFILE_TEST_ROOT"
        );
        let expected = expected.to_str().unwrap();
        assert!(
            actual.name.eq_ignore_ascii_case(expected),
            "expected {expected} at {}, found {}",
            parent.display(),
            actual.name
        );
    }
    fs::create_dir(&drive).unwrap();
    (drive, actual)
}

pub(super) fn fat_destination() -> Option<PathBuf> {
    if std::env::var_os("SUMAFILE_TEST_ROOT").is_none() {
        assert!(std::env::var_os("SUMAFILE_TEST_FILESYSTEM").is_none());
        return None;
    }
    let (drive, actual) = test_folder("download_to_fat");
    if !actual.is_fat_family() {
        fs::remove_dir(drive).unwrap();
        return None;
    }
    assert!(!actual.holds_streams());
    Some(drive)
}

fn tag(entry: &Path) -> PathBuf {
    let mut path = entry.as_os_str().to_os_string();
    path.push(":tag");
    path.into()
}

/// Confirm the service recorded the published identity, including all high
/// bits on ReFS. FAT-family media can renumber the file at publication.
fn published_id(path: &Path, revision: Option<&str>) -> FileIdentity {
    let id = file_identity(path).unwrap();
    let prefix = format!("{:x}.{:x}.", id.0, id.1);
    assert!(
        revision.unwrap().starts_with(&prefix),
        "{revision:?} != {id:?}"
    );
    id
}

#[test]
fn verified_copy_replace_and_move_keep_bytes_and_attributes() {
    let (drive, actual) = test_folder("verified_drive");
    let root = unique_root("verified_source");
    fs::create_dir(&root).unwrap();
    let source = root.join("payload.bin");
    let copy = drive.join("payload.bin");
    let mut policy = without_retries();
    policy.verify_contents = Some(true);
    // Equal lengths, different bytes beyond the first read-back chunk.
    let mut bytes: Vec<_> = (0..VERIFY_CHUNK + 13).map(|i| (i % 251) as u8).collect();
    for conflict in ["error", "replace"] {
        bytes[VERIFY_CHUNK] ^= 1;
        fs::write(&source, &bytes).unwrap();
        if actual.holds_streams() {
            fs::write(tag(&source), conflict).unwrap();
        }
        let attributes = if conflict == "replace" {
            HIDDEN | SYSTEM
        } else {
            0
        };
        if attributes != 0 {
            set_attributes(&source, attributes);
        }
        let (signal, observed) = std::sync::mpsc::channel();
        test_faults::before_verifying_under(&drive, move |_| signal.send(()).unwrap());
        let result = transfer_with("copy", &source, &drive, conflict, policy.clone())
            .unwrap_or_else(|e| panic!("{}", e.message));
        observed.try_recv().expect("verification was bypassed");
        assert_eq!(result.len(), 1);
        assert!(!result[0].streams_omitted);
        if conflict == "error" {
            published_id(&copy, result[0].revision.as_deref());
        }
        assert_eq!(fs::read(&source).unwrap(), bytes);
        assert_eq!(fs::read(&copy).unwrap(), bytes);
        assert_eq!(shown(&copy), attributes);
        if actual.holds_streams() {
            assert_eq!(fs::read(tag(&copy)).unwrap(), conflict.as_bytes());
        }
    }

    let before = file_identity(&copy).unwrap();
    let destination = drive.join("moved");
    fs::create_dir(&destination).unwrap();
    let moved = destination.join("payload.bin");
    let result = transfer_with("move", &copy, &destination, "error", policy)
        .unwrap_or_else(|e| panic!("{}", e.message));
    assert_eq!(result.len(), 1);
    assert!(!copy.try_exists().unwrap());
    assert_eq!(fs::read(&moved).unwrap(), bytes);
    assert_eq!(shown(&moved), HIDDEN | SYSTEM);
    if actual.holds_streams() {
        assert_eq!(fs::read(tag(&moved)).unwrap(), b"replace");
    }
    let after = published_id(&moved, result[0].revision.as_deref());
    if !actual.is_fat_family() {
        assert_eq!(before, after);
    }
    fs::remove_file(moved).unwrap();
    fs::remove_dir(destination).unwrap();
    fs::remove_dir(drive).unwrap();
    fs::remove_file(source).unwrap();
    fs::remove_dir(root).unwrap();
}

/// A same-volume rename cannot prove a move verified the copy before
/// deleting the source. Require two actual volumes and observe both steps
/// in order, including when the selected drive is the source.
#[test]
fn verified_moves_round_trip_across_volumes() {
    if std::env::var_os("SUMAFILE_TEST_FILESYSTEM").is_none() {
        return;
    }
    let (drive, _) = test_folder("move_round_trip");
    let local = unique_root("move_round_trip");
    fs::create_dir(&local).unwrap();
    assert_ne!(
        file_identity(&local).unwrap().0,
        file_identity(&drive).unwrap().0,
        "the selected drive must be on a different volume from TEMP"
    );

    let name = "round-trip.bin";
    let bytes: Vec<_> = (0..VERIFY_CHUNK + 37).map(|i| (i % 239) as u8).collect();
    fs::write(local.join(name), &bytes).unwrap();
    let mut policy = without_retries();
    policy.verify_contents = Some(true);
    for (from, to) in [(&local, &drive), (&drive, &local)] {
        let source = from.join(name);
        let target = to.join(name);
        let original = file_identity(&source).unwrap();
        let (signal, events) = std::sync::mpsc::channel();
        let verifying = signal.clone();
        test_faults::before_verifying_under(to, move |_| verifying.send("verify").unwrap());
        let published = target.clone();
        test_faults::before_retiring_under(from, move |path| {
            assert_eq!(file_identity(path).unwrap(), original);
            assert!(published.try_exists().unwrap());
            signal.send("retire").unwrap();
        });

        let result = transfer_with("move", &source, to, "error", policy.clone())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert_eq!(events.try_iter().collect::<Vec<_>>(), ["verify", "retire"]);
        assert_eq!(result.len(), 1);
        assert!(!source.try_exists().unwrap());
        assert_eq!(fs::read(&target).unwrap(), bytes);
        let id = published_id(&target, result[0].revision.as_deref());
        assert_ne!(id.0, original.0);
    }
    fs::remove_file(local.join(name)).unwrap();
    fs::remove_dir(local).unwrap();
    fs::remove_dir(drive).unwrap();
}

#[test]
fn a_folder_with_a_stream_goes_whole_to_the_drive() {
    let root = unique_root("folder_to_drive");
    let album = root.join("album");
    fs::create_dir_all(&album).unwrap();
    fs::write(tag(&album), b"folder stream").unwrap();
    fs::write(album.join("a.txt"), b"a file").unwrap();
    let (drive, actual) = test_folder("folder_to_drive");
    let holds_streams = actual.holds_streams();

    for operation in ["copy", "move"] {
        let folder = drive.join(operation);
        let target = folder.join("album");
        fs::create_dir_all(&folder).unwrap();
        if std::env::var_os("SUMAFILE_TEST_FILESYSTEM").is_none() {
            crash::declare_other_volume(&folder);
        }
        let result = transfer_with(operation, &album, &folder, "error", without_retries());
        if holds_streams {
            result.unwrap_or_else(|e| panic!("{}", e.message));
        } else {
            let issue = result.unwrap_err();
            assert_eq!(issue.outcome.failed[0].kind, "streams_unsupported");
            assert!(
                !target.exists(),
                "the metadata decision precedes folder creation"
            );
            assert_eq!(fs::read(tag(&album)).unwrap(), b"folder stream");
            let approved = super::super::transfer_with_policy_blocking(
                operation,
                super::super::Request::Items(vec![super::super::TransferItem {
                    source: album.to_string_lossy().into_owned(),
                    destination: target.to_string_lossy().into_owned(),
                    action: "error".into(),
                    allow_stream_loss: true,
                }]),
                folder.to_string_lossy().into_owned(),
                super::super::generate_transfer_operation_id(),
                std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
                &|_| {},
                &|_| {},
                &without_retries,
            )
            .unwrap_or_else(|e| panic!("{}", e.message));
            assert!(approved[0].streams_omitted);
        }
        assert_eq!(fs::read(target.join("a.txt")).unwrap(), b"a file");
        if holds_streams {
            assert_eq!(fs::read(tag(&target)).unwrap(), b"folder stream");
        } else {
            assert!(fs::read(tag(&target)).is_err());
        }
        assert_eq!(album.exists(), operation == "copy");
    }
    fs::remove_dir_all(&root).unwrap();
    fs::remove_dir_all(&drive).unwrap();
}

/// Where the drive cannot encrypt, each encrypted file fails, and only it:
/// its folder and the plain files go.
#[test]
fn encrypted_files_go_encrypted_or_fail_one_by_one() {
    let root = unique_root("efs_to_drive");
    if !efs_tested(&root.join("probe")) {
        assert!(
            std::env::var_os("SUMAFILE_TEST_FILESYSTEM").is_none(),
            "filesystem qualification requires SUMAFILE_EFS=required"
        );
        return;
    }
    let mixed = root.join("mixed");
    let vault = mixed.join("vault");
    fs::create_dir_all(&vault).unwrap();
    fs::write(mixed.join("plain.txt"), b"plain").unwrap();
    fs::write(mixed.join("secret.txt"), b"secret").unwrap();
    assert!(encrypt(&mixed.join("secret.txt")));
    assert!(encrypt(&vault));
    fs::write(vault.join("inner.txt"), b"inner").unwrap();
    assert!(encrypted(&vault.join("inner.txt")));
    let (drive, actual) = test_folder("efs_to_drive");
    if std::env::var_os("SUMAFILE_TEST_FILESYSTEM").is_none() {
        crash::declare_other_volume(&drive);
    }
    // Windows encrypts on FAT32 and exFAT too, but gives the file a new
    // ID as it does: a transfer counts those drives as unable to encrypt.
    let can_encrypt = actual.flags & FILE_SUPPORTS_ENCRYPTION != 0 && !actual.is_fat_family();

    let result = transfer_with("move", &mixed, &drive, "error", without_retries());

    let moved = drive.join("mixed");
    if can_encrypt {
        result.unwrap_or_else(|e| panic!("{}", e.message));
        assert!(encrypted(&moved.join("secret.txt")));
        assert!(encrypted(&moved.join("vault").join("inner.txt")));
    } else {
        // A drive that cannot encrypt a file once it is made never gets
        // one in plaintext. The loose encrypted file fails and keeps its
        // source. A file made in a folder that Windows encrypted there (it
        // does on FAT32 and exFAT) is encrypted from its first byte: it
        // arrives encrypted, or fails like the other.
        let error = result.expect_err("the loose encrypted file fails");
        let failed: Vec<String> = error
            .outcome
            .failed
            .iter()
            .map(|failure| {
                assert!(
                    failure
                        .error
                        .contains("would store an encrypted file as plaintext"),
                    "{}",
                    failure.error
                );
                assert!(
                    !failure.error.contains("folder's encryption"),
                    "{}",
                    failure.error
                );
                Path::new(&failure.source)
                    .file_name()
                    .unwrap()
                    .to_string_lossy()
                    .into_owned()
            })
            .collect();
        assert!(
            failed
                .iter()
                .all(|name| name == "secret.txt" || name == "inner.txt"),
            "{failed:?}"
        );
        assert!(failed.iter().any(|name| name == "secret.txt"), "{failed:?}");
        assert_eq!(fs::read(mixed.join("secret.txt")).unwrap(), b"secret");
        assert!(!moved.join("secret.txt").exists());
        let inner = moved.join("vault").join("inner.txt");
        if failed.iter().any(|name| name == "inner.txt") {
            assert_eq!(fs::read(vault.join("inner.txt")).unwrap(), b"inner");
            assert!(!inner.exists());
        } else {
            assert!(encrypted(&inner), "it arrived, so encrypted");
            assert_eq!(fs::read(&inner).unwrap(), b"inner");
        }
        assert_eq!(fs::read(moved.join("plain.txt")).unwrap(), b"plain");
        assert!(moved.join("vault").is_dir());
    }
    fs::remove_dir_all(&root).unwrap();
    fs::remove_dir_all(&drive).unwrap();
}
