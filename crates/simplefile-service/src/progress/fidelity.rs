//! What a copy keeps of a file besides its bytes: attributes, alternate data
//! streams, a long name.

use super::transfer_with_progress_blocking;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

fn unique_root(name: &str) -> PathBuf {
    std::env::temp_dir().join(format!(
        "sumafile_fidelity_{name}_{}",
        super::generate_transfer_operation_id()
    ))
}

/// Transfers `source` into `destination` with the conflict answer and the
/// settings given, and returns what the service answered.
#[cfg(windows)]
fn transfer_with(
    operation: &'static str,
    source: &Path,
    destination: &Path,
    conflict: &str,
    policy: super::tuning::Policy,
) -> Result<Vec<super::TransferResult>, super::TransferBatchError> {
    super::transfer_with_policy_blocking(
        operation,
        super::Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: conflict.to_string(),
        },
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
}

/// Settings that give up on a failing file at once.
#[cfg(windows)]
fn without_retries() -> super::tuning::Policy {
    super::tuning::Policy {
        low_level_retries: 1,
        high_level_retries: 1,
        retry_sleep_ms: 10,
        ..super::tuning::Policy::default()
    }
}

fn copy(operation: &'static str, source: &Path, destination: &Path) {
    transfer_with_progress_blocking(
        operation,
        vec![source.to_string_lossy().into_owned()],
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        "error".to_string(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
    )
    .unwrap_or_else(|error| panic!("the {operation} succeeds: {}", error.message));
}

#[cfg(windows)]
mod windows {
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::fs::MetadataExt;
    use std::path::Path;
    pub use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_HIDDEN as HIDDEN, FILE_ATTRIBUTE_READONLY as READONLY,
        FILE_ATTRIBUTE_SYSTEM as SYSTEM,
    };

    pub fn set_attributes(path: &Path, attributes: u32) {
        use windows_sys::Win32::Storage::FileSystem::SetFileAttributesW;
        let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
        assert_ne!(
            unsafe { SetFileAttributesW(wide.as_ptr(), attributes) },
            0,
            "{}",
            path.display()
        );
    }

    /// The read-only, hidden and system attributes of `path`.
    pub fn shown(path: &Path) -> u32 {
        std::fs::symlink_metadata(path).unwrap().file_attributes() & (READONLY | HIDDEN | SYSTEM)
    }
}

/// A copied file or folder keeps its Hidden and System attributes, as in
/// Explorer. Only the read-only attribute used to be kept, so a copied
/// `desktop.ini` showed up in every folder it was copied into.
#[cfg(windows)]
#[test]
fn a_copied_tree_keeps_hidden_and_system_on_its_files_and_folders() {
    use windows::{set_attributes, shown, HIDDEN, SYSTEM};

    let root = unique_root("attributes");
    let source = root.join("source").join("tree");
    let hidden_folder = source.join("hidden");
    fs::create_dir_all(&hidden_folder).unwrap();
    fs::write(source.join("desktop.ini"), b"[.ShellClassInfo]").unwrap();
    fs::write(source.join("plain.txt"), b"plain").unwrap();
    fs::write(hidden_folder.join("inside.txt"), b"inside").unwrap();
    set_attributes(&source.join("desktop.ini"), HIDDEN | SYSTEM);
    set_attributes(&hidden_folder.join("inside.txt"), HIDDEN);
    set_attributes(&hidden_folder, HIDDEN);
    let destination = root.join("destination");
    fs::create_dir_all(&destination).unwrap();

    copy("copy", &source, &destination);

    let copied = destination.join("tree");
    assert_eq!(shown(&copied.join("desktop.ini")), HIDDEN | SYSTEM);
    assert_eq!(shown(&copied.join("plain.txt")), 0);
    assert_eq!(shown(&copied.join("hidden")), HIDDEN);
    assert_eq!(shown(&copied.join("hidden").join("inside.txt")), HIDDEN);
    assert_eq!(
        fs::read(copied.join("hidden").join("inside.txt")).unwrap(),
        b"inside"
    );
    let _ = fs::remove_dir_all(&root);
}

/// A copied download keeps the mark that makes Windows ask before it is run,
/// in a copy and in a cross-volume move. The mark is an
/// alternate data stream, and the copy used to carry only the file's bytes.
#[cfg(windows)]
#[test]
fn a_copied_or_moved_download_keeps_its_mark_and_its_other_streams() {
    let mark = b"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/\r\n".to_vec();
    for operation in ["copy", "move"] {
        let root = unique_root(&format!("streams_{operation}"));
        let source = root.join("source");
        fs::create_dir_all(source.join("folder")).unwrap();
        let file = source.join("folder").join("setup.exe");
        fs::write(&file, b"MZ").unwrap();
        fs::write(
            source.join("folder").join("setup.exe:Zone.Identifier"),
            &mark,
        )
        .unwrap();
        fs::write(source.join("folder").join("setup.exe:notes"), b"kept").unwrap();
        let destination = root.join("destination");
        fs::create_dir_all(&destination).unwrap();
        super::crash::declare_other_volume(&destination);

        copy(operation, &source.join("folder"), &destination);

        let copied = destination.join("folder");
        assert_eq!(fs::read(copied.join("setup.exe")).unwrap(), b"MZ");
        assert_eq!(
            fs::read(copied.join("setup.exe:Zone.Identifier")).unwrap(),
            mark,
            "{operation}"
        );
        assert_eq!(fs::read(copied.join("setup.exe:notes")).unwrap(), b"kept");
        assert_eq!(file.exists(), operation == "copy");
        let _ = fs::remove_dir_all(&root);
    }
}

/// A file whose name is as long as a name can be is copied, and replaced.
/// The partial file's name added 35 characters to the file's own, more than
/// a name can hold, so any name longer than about 220 characters failed.
#[test]
fn a_file_with_a_name_as_long_as_a_name_can_be_is_copied_and_replaced() {
    let root = unique_root("long_name");
    let name = "n".repeat(251) + ".txt";
    let source = root.join("source");
    fs::create_dir_all(&source).unwrap();
    fs::write(source.join(&name), b"first").unwrap();
    let destination = root.join("destination");
    fs::create_dir_all(&destination).unwrap();

    copy("copy", &source.join(&name), &destination);
    assert_eq!(fs::read(destination.join(&name)).unwrap(), b"first");

    fs::write(source.join(&name), b"second").unwrap();
    transfer_with_progress_blocking(
        "copy",
        vec![source.join(&name).to_string_lossy().into_owned()],
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        "replace".to_string(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
    )
    .unwrap_or_else(|error| panic!("the Replace succeeds: {}", error.message));

    assert_eq!(fs::read(destination.join(&name)).unwrap(), b"second");
    let left: Vec<String> = fs::read_dir(&destination)
        .unwrap()
        .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
        .collect();
    assert_eq!(left, vec![name], "only the file is left");
    let _ = fs::remove_dir_all(&root);
}

/// A letter given to a folder with `subst`, removed again when dropped.
#[cfg(windows)]
pub(crate) struct Substituted(char);

#[cfg(windows)]
impl Substituted {
    pub(crate) fn new(folder: &Path) -> Option<Self> {
        let letter = ('M'..='Z')
            .rev()
            .find(|letter| !Path::new(&format!("{letter}:\\")).exists())?;
        let made = std::process::Command::new("subst")
            .arg(format!("{letter}:"))
            .arg(folder)
            .status()
            .ok()?
            .success();
        made.then_some(Self(letter))
    }
    pub(crate) fn path(&self, rest: &str) -> PathBuf {
        PathBuf::from(format!("{}:\\{rest}", self.0))
    }
}

#[cfg(windows)]
impl Drop for Substituted {
    fn drop(&mut self) {
        let _ = std::process::Command::new("subst")
            .arg(format!("{}:", self.0))
            .arg("/D")
            .status();
    }
}

/// A move from a `subst` letter into the folder's own drive renames each
/// file: nothing is written. It used to copy every file and delete its
/// source, because the two paths begin with different letters.
#[cfg(windows)]
#[test]
fn a_move_from_a_substituted_drive_into_its_own_volume_renames_the_file() {
    use sumafile_transfer::ops::{Counter, Op};

    let root = unique_root("subst_move");
    fs::create_dir_all(root.join("source")).unwrap();
    fs::create_dir_all(root.join("destination")).unwrap();
    fs::write(root.join("source").join("file.bin"), b"moved").unwrap();
    let Some(letter) = Substituted::new(&root) else {
        eprintln!("skipped: no free drive letter for subst");
        let _ = fs::remove_dir_all(&root);
        return;
    };
    let counter = Counter::under(&root);

    copy(
        "move",
        &letter.path(r"source\file.bin"),
        &root.join("destination"),
    );

    let counts = counter.counts();
    assert_eq!(
        fs::read(root.join("destination").join("file.bin")).unwrap(),
        b"moved"
    );
    assert!(!root.join("source").join("file.bin").exists());
    assert_eq!(counts.get(Op::Write), 0, "{}", counts.describe());
    drop(letter);
    let _ = fs::remove_dir_all(&root);
}

/// Runs `icacls` with `arguments`; false when it is missing or refuses.
#[cfg(windows)]
fn icacls(arguments: &[&std::ffi::OsStr]) -> bool {
    std::process::Command::new("icacls")
        .args(arguments)
        .stdout(std::process::Stdio::null())
        .status()
        .is_ok_and(|status| status.success())
}

/// "Write directly" asked for delete access on the file it creates, which it
/// never uses: only a partial file is renamed through its handle. A folder
/// where users may create files but not delete them, a drop box, refused
/// every file, and "Write directly" was the one setting that worked there.
#[cfg(windows)]
#[test]
fn write_directly_copies_into_a_folder_where_files_cannot_be_deleted() {
    use std::ffi::OsStr;

    let root = unique_root("no_delete");
    let source = root.join("source");
    fs::create_dir_all(&source).unwrap();
    fs::write(source.join("report.txt"), b"report").unwrap();
    let drop_box = root.join("drop box");
    fs::create_dir_all(&drop_box).unwrap();
    let user = std::env::var("USERNAME").unwrap_or_default();
    let denied = !user.is_empty()
        && icacls(&[
            drop_box.as_os_str(),
            OsStr::new("/deny"),
            OsStr::new(&format!("{user}:(DC)")),
        ])
        && icacls(&[
            drop_box.as_os_str(),
            OsStr::new("/deny"),
            OsStr::new(&format!("{user}:(OI)(IO)(D)")),
        ]);
    if !denied {
        eprintln!("skipped: icacls could not deny deleting in the folder");
        let _ = fs::remove_dir_all(&root);
        return;
    }

    let result = transfer_with(
        "copy",
        &source.join("report.txt"),
        &drop_box,
        "error",
        super::tuning::Policy {
            inplace: true,
            ..super::tuning::Policy::default()
        },
    );

    icacls(&[
        drop_box.as_os_str(),
        OsStr::new("/reset"),
        OsStr::new("/T"),
        OsStr::new("/Q"),
    ]);
    result.unwrap_or_else(|error| panic!("the copy succeeds: {}", error.message));
    assert_eq!(fs::read(drop_box.join("report.txt")).unwrap(), b"report");
    let _ = fs::remove_dir_all(&root);
}

/// A move whose source's streams could not be copied keeps its source. The
/// failure was only logged; the file got its name and the source was deleted
/// with the streams, among them the mark that makes Windows ask before a
/// downloaded file is run.
#[cfg(windows)]
#[test]
fn a_move_whose_streams_cannot_be_copied_fails_and_keeps_its_source() {
    use std::os::windows::fs::OpenOptionsExt;

    let root = unique_root("held_stream_move");
    let source = root.join("source");
    fs::create_dir_all(&source).unwrap();
    let file = source.join("setup.exe");
    fs::write(&file, b"MZ").unwrap();
    let mark = source.join("setup.exe:Zone.Identifier");
    fs::write(&mark, b"[ZoneTransfer]\r\nZoneId=3\r\n").unwrap();
    let destination = root.join("destination");
    fs::create_dir_all(&destination).unwrap();
    super::crash::declare_other_volume(&destination);
    // Nobody else may read the stream, as while an antivirus scans it.
    let holder = fs::OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&mark)
        .unwrap();

    let result = transfer_with("move", &file, &destination, "error", without_retries());

    drop(holder);
    let error = result.expect_err("the move fails");
    assert!(
        error.message.contains("alternate data streams"),
        "{}",
        error.message
    );
    assert_eq!(fs::read(&file).unwrap(), b"MZ", "the source is kept");
    assert!(fs::read(&mark).unwrap().starts_with(b"[ZoneTransfer]"));
    assert!(!destination.join("setup.exe").exists());
    let _ = fs::remove_dir_all(&root);
}

/// A copy whose download mark another program holds is made without it, as
/// before the rebuild: the copy keeps its source, so only the log says so.
#[cfg(windows)]
#[test]
fn a_copy_whose_stream_cannot_be_read_is_made_without_it() {
    use std::os::windows::fs::OpenOptionsExt;

    let root = unique_root("held_stream_copy");
    let source = root.join("source");
    fs::create_dir_all(&source).unwrap();
    let file = source.join("setup.exe");
    fs::write(&file, b"MZ").unwrap();
    let mark = source.join("setup.exe:Zone.Identifier");
    fs::write(&mark, b"[ZoneTransfer]\r\nZoneId=3\r\n").unwrap();
    let destination = root.join("destination");
    fs::create_dir_all(&destination).unwrap();
    super::crash::declare_other_volume(&destination);
    let holder = fs::OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&mark)
        .unwrap();

    let result = transfer_with("copy", &file, &destination, "error", without_retries());

    drop(holder);
    result.expect("the copy is made");
    assert_eq!(fs::read(destination.join("setup.exe")).unwrap(), b"MZ");
    assert_eq!(fs::read(&file).unwrap(), b"MZ", "the source is untouched");
    assert!(fs::read(&mark).unwrap().starts_with(b"[ZoneTransfer]"));
    let _ = fs::remove_dir_all(&root);
}

/// On the FAT32 and exFAT disks CI makes (SUMAFILE_TEST_ROOT), a downloaded
/// file copied or moved from this PC's NTFS temporary folder arrives without
/// its mark, as Explorer would bring it: the drive cannot hold it.
#[cfg(windows)]
#[test]
fn a_download_copied_or_moved_to_a_drive_without_streams_or_eas_arrives_without_them() {
    let Some(test_root) = std::env::var_os("SUMAFILE_TEST_ROOT").map(PathBuf::from) else {
        eprintln!("SUMAFILE_TEST_ROOT is not set: no FAT32 or exFAT disk to copy to");
        return;
    };
    let target = test_root.join(format!(
        "sumafile_fidelity_to_fat_{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir_all(&target).unwrap();
    if fs::write(target.join("probe.txt:probe"), b"x").is_ok() {
        eprintln!("{} holds named streams: nothing to test", target.display());
        let _ = fs::remove_dir_all(&target);
        return;
    }
    let root = unique_root("download_to_fat");
    for operation in ["copy", "move"] {
        let source = root.join(operation);
        fs::create_dir_all(&source).unwrap();
        let file = source.join("setup.exe");
        fs::write(&file, b"MZ").unwrap();
        fs::write(
            source.join("setup.exe:Zone.Identifier"),
            b"[ZoneTransfer]\r\nZoneId=3\r\n",
        )
        .unwrap();
        let destination = target.join(operation);
        fs::create_dir_all(&destination).unwrap();

        transfer_with(operation, &file, &destination, "error", without_retries())
            .unwrap_or_else(|e| panic!("the {operation} fails: {}", e.message));

        assert_eq!(fs::read(destination.join("setup.exe")).unwrap(), b"MZ");
        assert_eq!(file.exists(), operation == "copy", "{operation}");
    }
    let _ = fs::remove_dir_all(&root);
    let _ = fs::remove_dir_all(&target);
}

/// A move that takes two paths for one volume when they are not (a folder
/// where another volume is mounted) has its rename refused, and copies the
/// item instead. With Replace and a destination that existed, the refusal
/// went into the swap with the existing file, which was refused the same way,
/// and the item failed. Here `/dev/shm` is the other volume.
#[cfg(target_os = "linux")]
#[test]
fn a_replace_move_onto_a_volume_taken_for_the_same_one_is_copied() {
    use std::os::unix::fs::MetadataExt;

    let other = Path::new("/dev/shm");
    let root = unique_root("cross_volume_replace");
    fs::create_dir_all(&root).unwrap();
    let separate =
        fs::metadata(other).is_ok_and(|meta| meta.dev() != fs::metadata(&root).unwrap().dev());
    if !separate {
        eprintln!("skipped: /dev/shm is not a volume of its own");
        let _ = fs::remove_dir_all(&root);
        return;
    }
    let destination = other.join(format!(
        "sumafile_fidelity_cross_{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir_all(&destination).unwrap();
    fs::write(destination.join("a.txt"), b"old").unwrap();
    fs::write(root.join("a.txt"), b"new").unwrap();

    let result = transfer_with_progress_blocking(
        "move",
        vec![root.join("a.txt").to_string_lossy().into_owned()],
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        "replace".to_string(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
    );

    let outcome = result.map(|_| ()).map_err(|error| error.message);
    let copied = fs::read(destination.join("a.txt"));
    let _ = fs::remove_dir_all(&destination);
    let _ = fs::remove_dir_all(&root);
    outcome.unwrap();
    assert_eq!(copied.unwrap(), b"new");
}

/// Links in a copied folder.
#[cfg(windows)]
mod links {
    use super::{copy, transfer_with, unique_root, without_retries};
    use simplefile_core::links::{link_kind_of, plain_target, LinkKind, JUNCTION_ON_A_SHARE};
    use std::fs;
    use std::path::Path;

    fn junction(link: &Path, target: &Path) {
        let made = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .output()
            .expect("run mklink");
        assert!(
            made.status.success(),
            "{}",
            String::from_utf8_lossy(&made.stderr)
        );
    }

    fn target_of(link: &Path) -> std::path::PathBuf {
        plain_target(&fs::read_link(link).unwrap())
    }

    #[test]
    fn a_copied_folder_keeps_its_junction_as_a_junction() {
        let root = unique_root("junction_copied");
        let source = root.join("source");
        fs::create_dir_all(source.join("data")).unwrap();
        fs::write(source.join("data").join("a.txt"), b"a").unwrap();
        junction(&source.join("link"), &source.join("data"));
        let destination = root.join("destination");
        fs::create_dir_all(&destination).unwrap();

        copy("copy", &source, &destination);

        let copied = destination.join("source").join("link");
        let kind = link_kind_of(&copied);
        let copied_target = target_of(&copied);
        let first_target = target_of(&source.join("link"));
        let _ = fs::remove_dir(&copied);
        let _ = fs::remove_dir(source.join("link"));
        let data_copied = destination
            .join("source")
            .join("data")
            .join("a.txt")
            .is_file();
        let _ = fs::remove_dir_all(&root);
        assert_eq!(kind, Some(LinkKind::Junction));
        assert_eq!(
            copied_target, first_target,
            "it points where the first one points"
        );
        assert!(data_copied);
    }

    #[test]
    fn a_dangling_junction_is_copied_as_a_dangling_junction() {
        let root = unique_root("junction_dangling");
        let source = root.join("source");
        fs::create_dir_all(source.join("gone")).unwrap();
        fs::write(source.join("b.txt"), b"b").unwrap();
        junction(&source.join("link"), &source.join("gone"));
        fs::remove_dir(source.join("gone")).unwrap();
        let destination = root.join("destination");
        fs::create_dir_all(&destination).unwrap();

        copy("copy", &source, &destination);

        let copied = destination.join("source").join("link");
        let kind = link_kind_of(&copied);
        let copied_target = target_of(&copied);
        let _ = fs::remove_dir(&copied);
        let _ = fs::remove_dir(source.join("link"));
        let file_copied = destination.join("source").join("b.txt").is_file();
        let _ = fs::remove_dir_all(&root);
        assert_eq!(kind, Some(LinkKind::Junction));
        assert_eq!(copied_target, plain_target(&source.join("gone")));
        assert!(file_copied);
    }

    /// A junction on a share would be read by the server on its own drives:
    /// that item fails, and the rest of the folder is copied. Run where
    /// `SUMAFILE_SMB_SHARE` names a share.
    #[test]
    fn on_a_real_share_a_junction_fails_its_item_and_the_rest_is_copied() {
        let Some(share) = sumafile_transfer::server_copy::seam::share() else {
            return;
        };
        let root = unique_root("junction_on_share");
        let source = root.join("source");
        fs::create_dir_all(source.join("data")).unwrap();
        fs::write(source.join("c.txt"), b"c").unwrap();
        junction(&source.join("link"), &source.join("data"));
        let destination = share.join(format!(
            "junction-{}",
            super::super::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&destination).unwrap();

        let result = transfer_with("copy", &source, &destination, "error", without_retries());

        let file_copied = destination.join("source").join("c.txt").is_file();
        let link_made = fs::symlink_metadata(destination.join("source").join("link")).is_ok();
        let _ = fs::remove_dir(source.join("link"));
        let _ = fs::remove_dir_all(&root);
        let _ = fs::remove_dir_all(&destination);
        let error = result.expect_err("the junction's item fails");
        let failures: Vec<_> = error
            .outcome
            .failed
            .iter()
            .map(|f| f.error.clone())
            .collect();
        assert_eq!(failures.len(), 1, "{failures:?}");
        assert!(failures[0].contains(JUNCTION_ON_A_SHARE), "{failures:?}");
        assert!(file_copied, "the rest of the folder is copied");
        assert!(!link_made);
    }
}

/// EFS is optional on the runner. When it can create a genuine encrypted
/// source, the entire cross-volume move must preserve protection through commit.
#[cfg(windows)]
#[test]
fn efs_move_preserves_encryption_or_retains_the_only_protected_copy() {
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::{EncryptFileW, FILE_ATTRIBUTE_ENCRYPTED};
    let encrypt = |p: &Path| {
        let name: Vec<u16> = p.as_os_str().encode_wide().chain(Some(0)).collect();
        unsafe { EncryptFileW(name.as_ptr()) != 0 }
    };
    let encrypted =
        |p: &Path| fs::metadata(p).unwrap().file_attributes() & FILE_ATTRIBUTE_ENCRYPTED != 0;
    let root = unique_root("efs");
    let source = root.join("protected");
    let target = root.join("destination");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&target).unwrap();
    if !encrypt(&source) {
        println!(
            "EFS fixture unavailable on this host: {}",
            std::io::Error::last_os_error()
        );
        fs::remove_dir_all(&root).unwrap();
        return;
    }
    let file = source.join("payload");
    fs::write(&file, b"protected payload").unwrap();
    assert!(encrypted(&file));
    super::crash::declare_other_volume(&target);

    // A merge cannot change the protection of an unrelated existing folder.
    let final_dir = target.join("protected");
    fs::create_dir(&final_dir).unwrap();
    if !encrypted(&final_dir) {
        assert!(transfer_with("move", &source, &target, "replace", Default::default()).is_err());
        assert_eq!(fs::read(&file).unwrap(), b"protected payload");
        assert!(!final_dir.join("payload").exists());
    }
    // The same job can finish when the destination actually supports EFS.
    assert!(encrypt(&final_dir));
    transfer_with("move", &source, &target, "replace", Default::default()).unwrap();
    assert!(!source.exists());
    assert!(encrypted(&final_dir));
    assert!(encrypted(&final_dir.join("payload")));
    assert_eq!(
        fs::read(final_dir.join("payload")).unwrap(),
        b"protected payload"
    );
    println!("EFS cross-volume move verified on this host");
    fs::remove_dir_all(&root).unwrap();
}

#[cfg(windows)]
#[test]
fn a_new_copy_inherits_destination_permissions_and_a_rename_keeps_explicit_permissions() {
    let root = unique_root("acl");
    let source = root.join("payload");
    let copy_dir = root.join("copies");
    let move_dir = root.join("moves");
    fs::create_dir_all(&copy_dir).unwrap();
    fs::create_dir(&move_dir).unwrap();
    fs::write(&source, b"protected access").unwrap();
    let acl = |script: &str| {
        let result = std::process::Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", script])
            .env("SUMAFILE_ACL_FIXTURE", &root)
            .output()
            .unwrap();
        assert!(
            result.status.success(),
            "{}",
            String::from_utf8_lossy(&result.stderr)
        );
    };
    acl(r#"
        $ErrorActionPreference = 'Stop'
        $sid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-546')
        $src = Join-Path $env:SUMAFILE_ACL_FIXTURE 'payload'
        $dst = Join-Path $env:SUMAFILE_ACL_FIXTURE 'copies'
        $source = [IO.File]::GetAccessControl($src)
        $source.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'ReadAttributes', 'Allow'))
        [IO.File]::SetAccessControl($src, $source)
        $folder = [IO.Directory]::GetAccessControl($dst)
        $folder.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'ReadExtendedAttributes', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
        [IO.Directory]::SetAccessControl($dst, $folder)
    "#);
    transfer_with("copy", &source, &copy_dir, "error", Default::default()).unwrap();
    transfer_with("move", &source, &move_dir, "error", Default::default()).unwrap();
    acl(r#"
        $ErrorActionPreference = 'Stop'
        $sid = 'S-1-5-32-546'
        function Rules($folder) {
            ([IO.File]::GetAccessControl((Join-Path $env:SUMAFILE_ACL_FIXTURE "$folder/payload"))).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
                Where-Object { $_.IdentityReference.Value -eq $sid }
        }
        $copy = @(Rules 'copies')
        if (!($copy | Where-Object { $_.IsInherited -and ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadExtendedAttributes) })) { throw 'The copy did not inherit the destination rule' }
        if ($copy | Where-Object { !$_.IsInherited -and ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadAttributes) }) { throw 'The copy carried the source ACL' }
        if (!(Rules 'moves' | Where-Object { !$_.IsInherited -and ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadAttributes) })) { throw 'The rename lost the explicit source rule' }
    "#);
    fs::remove_dir_all(root).unwrap();
}

/// Streams or extended attributes a destination did not take: a drive
/// without them gets the file without them, in a copy and in a move (the log
/// says so); any other failure fails only a move, whose source would be
/// deleted with them; a stream read back different fails either.
#[test]
fn what_a_copy_and_a_move_do_with_streams_the_destination_did_not_take() {
    use simplefile_core::file_ops::StreamsNotCopied;
    use sumafile_transfer::reliability::FailureKind;
    let src = Path::new("C:/d/setup.exe");
    for moving in [false, true] {
        let warning =
            super::execute::metadata_not_copied(src, StreamsNotCopied::Unsupported, moving)
                .unwrap();
        assert!(
            warning.contains(
                "was copied without its alternate data streams: the destination cannot hold them"
            ),
            "{warning}"
        );
        let differs = super::execute::metadata_not_copied(
            src,
            StreamsNotCopied::Differs("y".to_string()),
            moving,
        )
        .unwrap_err();
        assert_eq!(differs.kind, FailureKind::Retryable);
        assert!(
            differs
                .message
                .contains("Verify the alternate data streams of"),
            "{}",
            differs.message
        );
    }
    let copied =
        super::execute::metadata_not_copied(src, StreamsNotCopied::Failed("x".to_string()), false)
            .unwrap();
    assert!(
        copied.contains("without some of its alternate data streams: x"),
        "{copied}"
    );
    let moved =
        super::execute::metadata_not_copied(src, StreamsNotCopied::Failed("x".to_string()), true)
            .unwrap_err();
    assert_eq!(moved.kind, FailureKind::Retryable);
    assert!(
        moved
            .message
            .starts_with("Copy the alternate data streams of ["),
        "{}",
        moved.message
    );
}
