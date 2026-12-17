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
    // Even where the copy cannot be opened again, the ID of another
    // file with the same name and contents cannot certify completion.
    let wrong_id = sumafile_transfer::staging::file_identity(&source.join("report.txt")).unwrap();
    let wrong =
        sumafile_transfer::staging::check_direct_copy(&drop_box.join("report.txt"), wrong_id);

    icacls(&[
        drop_box.as_os_str(),
        OsStr::new("/reset"),
        OsStr::new("/T"),
        OsStr::new("/Q"),
    ]);
    result.unwrap_or_else(|error| panic!("the copy succeeds: {}", error.message));
    assert!(wrong.unwrap_err().contains("identity changed"));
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

/// If the download mark is locked, the file must not appear without it.
#[cfg(windows)]
#[test]
fn a_copy_with_an_unreadable_stream_keeps_the_existing_file_and_can_retry() {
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

    let target = destination.join("setup.exe");
    let failed = transfer_with("copy", &file, &destination, "error", without_retries())
        .expect_err("no file should be published while a stream is locked");
    assert!(
        failed.message.contains("alternate data streams"),
        "{}",
        failed.message
    );
    assert!(!target.exists());
    fs::write(&target, b"older").unwrap();
    let failed = transfer_with("copy", &file, &destination, "replace", without_retries())
        .expect_err("an earlier copy must survive a failed replacement");
    assert!(
        failed.message.contains("alternate data streams"),
        "{}",
        failed.message
    );
    assert_eq!(fs::read(&target).unwrap(), b"older");
    drop(holder);
    transfer_with("copy", &file, &destination, "replace", without_retries())
        .unwrap_or_else(|error| panic!("{}", error.message));
    assert_eq!(fs::read(&target).unwrap(), b"MZ");
    assert_eq!(fs::read(&file).unwrap(), b"MZ", "the source is untouched");
    assert_eq!(
        fs::read(&mark).unwrap(),
        fs::read(destination.join("setup.exe:Zone.Identifier")).unwrap()
    );
    let _ = fs::remove_dir_all(&root);
}

/// Exercise the real FAT-family disks in CI where provided.
#[cfg(windows)]
#[test]
fn a_download_needs_consent_on_a_drive_without_streams_or_eas() {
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
    exercise_unsupported_downloads(&target, false);
    let _ = fs::remove_dir_all(&target);
}

#[cfg(windows)]
#[test]
fn a_copy_and_move_wait_for_approval_for_an_unsupported_download_mark() {
    let target = unique_root("no_streams");
    fs::create_dir_all(&target).unwrap();
    super::crash::declare_other_volume(&target);
    exercise_unsupported_downloads(&target, true);
    let _ = fs::remove_dir_all(&target);
}

#[cfg(windows)]
fn exercise_unsupported_downloads(target: &Path, simulated: bool) {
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

        fs::write(source.join("setup.exe:notes"), b"important").unwrap();
        if simulated {
            super::execute::test_faults::reject_streams(destination.join("setup.exe"));
        }
        let first = transfer_with(operation, &file, &destination, "error", without_retries());
        {
            let error = first.unwrap_err();
            assert_eq!(error.outcome.failed[0].kind, "streams_unsupported");
            assert_eq!(
                fs::read(source.join("setup.exe:notes")).unwrap(),
                b"important"
            );
            assert!(!destination.join("setup.exe").exists());
            let plain = source.join("plain.txt");
            fs::write(&plain, b"plain").unwrap();
            let results = super::transfer_with_policy_blocking(
                operation,
                super::Request::Items(vec![
                    super::TransferItem {
                        source: file.to_string_lossy().into_owned(),
                        destination: destination.join("setup.exe").to_string_lossy().into_owned(),
                        action: "error".into(),
                        allow_stream_loss: true,
                    },
                    super::TransferItem {
                        source: plain.to_string_lossy().into_owned(),
                        destination: destination.join("plain.txt").to_string_lossy().into_owned(),
                        action: "error".into(),
                        allow_stream_loss: false,
                    },
                ]),
                destination.to_string_lossy().into_owned(),
                super::generate_transfer_operation_id(),
                Arc::new(AtomicBool::new(false)),
                &|_| {},
                &|_| {},
                &without_retries,
            )
            .unwrap_or_else(|error| panic!("{}", error.message));
            assert_eq!(results.len(), 2);
            assert_eq!(
                results
                    .iter()
                    .filter(|r| r.streams_omitted)
                    .map(|r| Path::new(&r.source))
                    .collect::<Vec<_>>(),
                vec![file.as_path()]
            );
            assert_eq!(plain.exists(), operation == "copy");
            assert!(!destination.join("setup.exe:Zone.Identifier").exists());
        }

        assert_eq!(fs::read(destination.join("setup.exe")).unwrap(), b"MZ");
        assert_eq!(file.exists(), operation == "copy", "{operation}");
    }
    let _ = fs::remove_dir_all(&root);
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

    /// Windows' compatibility junctions deny everyone their listing. A
    /// profile or AppData folder copied or moved keeps such a junction as a
    /// junction: its record and version are read with attributes access.
    #[test]
    fn a_copied_folder_keeps_a_junction_that_denies_listing() {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        };
        let icacls = |link: &Path, args: &[&str]| {
            std::process::Command::new("icacls")
                .arg(link)
                .args(args)
                .output()
                .is_ok_and(|output| output.status.success())
        };
        for operation in ["copy", "move"] {
            let root = unique_root(&format!("junction_denied_{operation}"));
            let source = root.join("source");
            fs::create_dir_all(source.join("data")).unwrap();
            fs::write(source.join("data").join("a.txt"), b"a").unwrap();
            let link = source.join("link");
            junction(&link, &source.join("data"));
            let refused = icacls(&link, &["/L", "/deny", "*S-1-1-0:(RD)"])
                && fs::OpenOptions::new()
                    .read(true)
                    .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
                    .open(&link)
                    .is_err_and(|e| e.kind() == std::io::ErrorKind::PermissionDenied);
            if !refused {
                icacls(&link, &["/L", "/remove:d", "*S-1-1-0"]);
                let _ = fs::remove_dir(&link);
                let _ = fs::remove_dir_all(&root);
                eprintln!("icacls cannot deny the listing of a junction here");
                return;
            }
            let first_target = target_of(&link);
            let destination = root.join("destination");
            fs::create_dir_all(&destination).unwrap();
            if operation == "move" {
                super::super::crash::declare_other_volume(&destination);
            }

            let result =
                transfer_with(operation, &source, &destination, "error", without_retries());

            let copied = destination.join("source").join("link");
            let kind = link_kind_of(&copied);
            let copied_target = (kind.is_some()).then(|| target_of(&copied));
            let data_copied = destination
                .join("source")
                .join("data")
                .join("a.txt")
                .is_file();
            let source_left = fs::symlink_metadata(&link).is_ok();
            if source_left {
                icacls(&link, &["/L", "/remove:d", "*S-1-1-0"]);
                let _ = fs::remove_dir(&link);
            }
            let _ = fs::remove_dir(&copied);
            let _ = fs::remove_dir_all(&root);
            result.unwrap_or_else(|e| panic!("{operation}: {}", e.message));
            assert_eq!(kind, Some(LinkKind::Junction), "{operation}");
            assert_eq!(copied_target, Some(first_target), "{operation}");
            assert!(data_copied, "{operation}");
            assert_eq!(source_left, operation == "copy", "{operation}");
        }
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

/// EFS: an encrypted file is copied encrypted, and only it fails where the
/// destination cannot encrypt it.
#[cfg(windows)]
mod efs {
    use super::{transfer_with, unique_root, without_retries};
    use std::fs;
    use std::path::Path;

    pub(super) fn encrypt(path: &Path) -> bool {
        use std::os::windows::ffi::OsStrExt;
        let name: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
        unsafe { windows_sys::Win32::Storage::FileSystem::EncryptFileW(name.as_ptr()) != 0 }
    }

    pub(super) fn encrypted(path: &Path) -> bool {
        use std::os::windows::fs::MetadataExt;
        fs::metadata(path).unwrap().file_attributes()
            & windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED
            != 0
    }

    /// Whether to run an EFS test. The first encryption makes a certificate
    /// for the user and Windows offers to back up its key, so a developer's
    /// `cargo test` leaves EFS alone; CI asks for the tests with
    /// SUMAFILE_EFS=required, and a host that cannot encrypt then fails them
    /// rather than letting them pass untested.
    pub(super) fn efs_tested(probe: &Path) -> bool {
        if std::env::var("SUMAFILE_EFS").as_deref() != Ok("required") {
            println!(
                "EFS not tested: SUMAFILE_EFS=required runs the EFS tests; it makes an EFS certificate for this user"
            );
            return false;
        }
        fs::create_dir_all(probe).unwrap();
        assert!(
            encrypt(probe),
            "SUMAFILE_EFS=required, and this host cannot encrypt {}: {}",
            probe.display(),
            std::io::Error::last_os_error()
        );
        true
    }

    /// An encrypted source in `root/src`: `secret.txt` itself encrypted.
    fn encrypted_file(root: &Path) -> std::path::PathBuf {
        let source = root.join("src");
        fs::create_dir_all(&source).unwrap();
        let secret = source.join("secret.txt");
        fs::write(&secret, b"secret bytes").unwrap();
        assert!(encrypt(&secret), "{}", std::io::Error::last_os_error());
        assert!(encrypted(&secret));
        secret
    }

    #[test]
    fn an_encrypted_file_copied_into_a_plain_folder_is_encrypted_there() {
        let root = unique_root("efs_copy");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let secret = encrypted_file(&root);
        let plain = root.join("plain");
        fs::create_dir_all(&plain).unwrap();
        transfer_with("copy", &secret, &plain, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert!(encrypted(&plain.join("secret.txt")));
        assert_eq!(fs::read(plain.join("secret.txt")).unwrap(), b"secret bytes");
        assert_eq!(fs::read(&secret).unwrap(), b"secret bytes");
        let _ = fs::remove_dir_all(&root);
    }

    /// A try whose new copy another program held while it was to be
    /// encrypted leaves that copy there, empty and unencrypted. The next try
    /// finds it, under its partial name or, written directly, under its final
    /// name: it is the file this copy's record claimed and it holds nothing in
    /// plaintext, so it is encrypted and used. A file that holds bytes, or that
    /// is not the one the record claimed, is never encrypted after the fact.
    #[test]
    fn an_empty_copy_an_earlier_try_left_is_encrypted_and_used() {
        use sumafile_transfer::staging::file_identity;
        let root = unique_root("efs_partial_left");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let secret = encrypted_file(&root);
        let source = fs::metadata(&secret).unwrap();
        let plain = root.join("plain");
        fs::create_dir_all(&plain).unwrap();
        let open_new = |path: &Path| {
            fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(path)
        };
        let keep = |path: &Path, ours| {
            super::super::execute::keep_encrypted(&secret, path, &source, open_new(path), ours)
        };

        for name in ["secret.txt.sumafile-partial", "direct.txt"] {
            let empty = plain.join(name);
            fs::write(&empty, b"").unwrap();
            let ours = Some(file_identity(&empty).unwrap());
            let opened = keep(&empty, ours)
                .unwrap_or_else(|e| panic!("{name}: {}", e.message))
                .expect("the empty copy is opened");
            drop(opened);
            assert!(encrypted(&empty), "{name}");
        }

        let not_ours = plain.join("not-ours.txt.sumafile-partial");
        fs::write(&not_ours, b"").unwrap();
        let other = Some(file_identity(&secret).unwrap());
        assert!(keep(&not_ours, other).is_err(), "another file is refused");
        assert!(keep(&not_ours, None).is_err(), "so is one with no record");
        assert!(!encrypted(&not_ours));

        let written = plain.join("other.txt.sumafile-partial");
        fs::write(&written, b"plain bytes").unwrap();
        let ours = Some(file_identity(&written).unwrap());
        let failure = keep(&written, ours).expect_err("a copy with bytes in it is refused");
        assert!(failure.message.contains("plaintext"), "{}", failure.message);
        assert!(!encrypted(&written));
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn an_encrypted_file_moved_to_another_volume_is_encrypted_there() {
        let root = unique_root("efs_move");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let secret = encrypted_file(&root);
        let plain = root.join("plain");
        fs::create_dir_all(&plain).unwrap();
        super::super::crash::declare_other_volume(&plain);
        transfer_with("move", &secret, &plain, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert!(encrypted(&plain.join("secret.txt")));
        assert_eq!(fs::read(plain.join("secret.txt")).unwrap(), b"secret bytes");
        assert!(!secret.exists());
        let _ = fs::remove_dir_all(&root);
    }

    /// `root/protected`, an encrypted folder whose `payload` is encrypted
    /// with it, and `root/target`, a plain folder on "another volume".
    fn encrypted_folder(root: &Path) -> (std::path::PathBuf, std::path::PathBuf) {
        let source = root.join("protected");
        fs::create_dir_all(&source).unwrap();
        assert!(encrypt(&source), "{}", std::io::Error::last_os_error());
        fs::write(source.join("payload"), b"protected payload").unwrap();
        assert!(encrypted(&source.join("payload")));
        let target = root.join("target");
        fs::create_dir_all(&target).unwrap();
        super::super::crash::declare_other_volume(&target);
        (source, target)
    }

    #[test]
    fn an_encrypted_folder_moved_into_a_new_folder_is_encrypted_there() {
        let root = unique_root("efs_folder_new");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let (source, target) = encrypted_folder(&root);
        transfer_with("move", &source, &target, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        let moved = target.join("protected");
        assert!(encrypted(&moved));
        assert!(encrypted(&moved.join("payload")));
        assert_eq!(
            fs::read(moved.join("payload")).unwrap(),
            b"protected payload"
        );
        assert!(!source.exists());
        let _ = fs::remove_dir_all(&root);
    }

    /// A folder that was there keeps its own: here, no encryption. The files
    /// moved into it are encrypted one by one.
    #[test]
    fn an_encrypted_folder_merged_into_a_plain_folder_moves_with_each_file_encrypted() {
        let root = unique_root("efs_folder_plain");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let (source, target) = encrypted_folder(&root);
        let there = target.join("protected");
        fs::create_dir(&there).unwrap();
        transfer_with("move", &source, &target, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert!(encrypted(&there.join("payload")));
        assert_eq!(
            fs::read(there.join("payload")).unwrap(),
            b"protected payload"
        );
        assert!(
            !encrypted(&there),
            "the folder that was there keeps its own"
        );
        assert!(!source.exists());
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn an_encrypted_folder_merged_into_an_encrypted_folder_moves_whole() {
        let root = unique_root("efs_folder_encrypted");
        if !efs_tested(&root.join("probe")) {
            return;
        }
        let (source, target) = encrypted_folder(&root);
        let there = target.join("protected");
        fs::create_dir(&there).unwrap();
        assert!(encrypt(&there));
        transfer_with("move", &source, &target, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert!(encrypted(&there.join("payload")));
        assert!(!source.exists());
        let _ = fs::remove_dir_all(&root);
    }
}

/// A folder's own named streams: given to a folder the transfer makes, as far
/// as the destination holds them; a folder that was there keeps its own.
#[cfg(windows)]
mod folder_metadata {
    use super::{transfer_with, unique_root, without_retries};
    use std::fs;
    use std::path::{Path, PathBuf};

    fn tag(folder: &Path) -> PathBuf {
        let mut path = folder.as_os_str().to_os_string();
        path.push(":tag");
        path.into()
    }

    /// `root/source/album`, with its own stream and a file in it.
    fn album(root: &Path, stream: &[u8]) -> PathBuf {
        let album = root.join("source").join("album");
        fs::create_dir_all(&album).unwrap();
        fs::write(tag(&album), stream).unwrap();
        fs::write(album.join("a.txt"), b"a file").unwrap();
        album
    }

    #[test]
    fn a_folder_without_a_metadata_decision_is_not_started_or_retired() {
        for operation in ["copy", "move"] {
            let root = unique_root("folder_decision");
            let album = album(&root, b"only copy");
            let out = root.join("out");
            fs::create_dir_all(&out).unwrap();
            let target = out.join("album");
            super::super::crash::declare_other_volume(&out);
            super::super::execute::test_faults::reject_streams(target.clone());
            let issue =
                transfer_with(operation, &album, &out, "error", without_retries()).unwrap_err();
            assert_eq!(issue.outcome.failed[0].kind, "streams_unsupported");
            assert!(!target.exists());
            assert_eq!(fs::read(album.join("a.txt")).unwrap(), b"a file");
            assert_eq!(fs::read(tag(&album)).unwrap(), b"only copy");
            let _ = fs::remove_dir_all(&root);
        }
    }

    #[test]
    fn a_copy_into_a_folder_that_was_there_copies_everything_and_leaves_its_stream() {
        let root = unique_root("folder_there_copy");
        let album = album(&root, b"new");
        let there = root.join("out").join("album");
        fs::create_dir_all(&there).unwrap();
        fs::write(tag(&there), b"old").unwrap();
        transfer_with(
            "copy",
            &album,
            &root.join("out"),
            "error",
            without_retries(),
        )
        .unwrap_or_else(|e| panic!("{}", e.message));
        assert_eq!(fs::read(there.join("a.txt")).unwrap(), b"a file");
        assert_eq!(fs::read(tag(&there)).unwrap(), b"old");
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn a_move_into_a_folder_that_was_there_moves_everything_and_retires_the_source_folder() {
        let root = unique_root("folder_there_move");
        let album = album(&root, b"new");
        let out = root.join("out");
        let there = out.join("album");
        fs::create_dir_all(&there).unwrap();
        super::super::crash::declare_other_volume(&out);
        transfer_with("move", &album, &out, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        assert_eq!(fs::read(there.join("a.txt")).unwrap(), b"a file");
        assert_eq!(
            fs::read(tag(&there)).unwrap(),
            b"new",
            "its stream went with it"
        );
        assert!(!album.exists(), "the source folder is retired");
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn a_move_into_a_folder_with_its_own_stream_keeps_the_source_folder_with_its_stream() {
        let root = unique_root("folder_there_own_move");
        let album = album(&root, b"new");
        let out = root.join("out");
        let there = out.join("album");
        fs::create_dir_all(&there).unwrap();
        fs::write(tag(&there), b"old").unwrap();
        super::super::crash::declare_other_volume(&out);
        let error = transfer_with("move", &album, &out, "error", without_retries())
            .expect_err("the source folder is kept");
        let failed = &error.outcome.failed;
        assert!(
            failed.len() == 1 && failed[0].error.contains("already there"),
            "{failed:?}"
        );
        assert_eq!(fs::read(there.join("a.txt")).unwrap(), b"a file");
        assert!(!album.join("a.txt").exists(), "its files were moved");
        assert_eq!(fs::read(tag(&there)).unwrap(), b"old");
        assert_eq!(fs::read(tag(&album)).unwrap(), b"new");
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn a_moved_folder_takes_its_stream_to_the_folder_it_makes() {
        let root = unique_root("folder_new_move");
        let album = album(&root, b"folder stream");
        let out = root.join("out");
        fs::create_dir_all(&out).unwrap();
        super::super::crash::declare_other_volume(&out);
        transfer_with("move", &album, &out, "error", without_retries())
            .unwrap_or_else(|e| panic!("{}", e.message));
        let moved = out.join("album");
        assert_eq!(fs::read(tag(&moved)).unwrap(), b"folder stream");
        assert_eq!(fs::read(moved.join("a.txt")).unwrap(), b"a file");
        assert!(!album.exists());
        let _ = fs::remove_dir_all(&root);
    }
}

/// On the FAT32 and exFAT disks CI makes (SUMAFILE_TEST_ROOT), or else on
/// this PC's temporary folder: the source is always on NTFS, the destination
/// on the disk under test.
#[cfg(windows)]
mod on_the_test_drive {
    use super::efs::{efs_tested, encrypt, encrypted};
    use super::{transfer_with, unique_root, without_retries};
    use std::fs;
    use std::path::{Path, PathBuf};

    const FILE_SUPPORTS_ENCRYPTION: u32 = 0x0002_0000;
    const FILE_NAMED_STREAMS: u32 = 0x0004_0000;

    fn volume_flags(folder: &Path) -> u32 {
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
        let mut flags = 0u32;
        let answered = unsafe {
            GetVolumeInformationByHandleW(
                handle.as_raw_handle() as _,
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut flags,
                std::ptr::null_mut(),
                0,
            )
        } != 0;
        assert!(answered, "{}", std::io::Error::last_os_error());
        flags
    }

    /// The name Windows gives the file system of `folder`'s volume.
    fn file_system(folder: &Path) -> String {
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
        let answered = unsafe {
            GetVolumeInformationByHandleW(
                handle.as_raw_handle() as _,
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                name.as_mut_ptr(),
                name.len() as u32,
            )
        } != 0;
        assert!(answered, "{}", std::io::Error::last_os_error());
        let length = name
            .iter()
            .position(|&unit| unit == 0)
            .unwrap_or(name.len());
        String::from_utf16_lossy(&name[..length])
    }

    fn is_fat_family(file_system: &str) -> bool {
        let name = file_system.to_ascii_uppercase();
        name == "EXFAT" || name.starts_with("FAT")
    }

    fn tag(folder: &Path) -> PathBuf {
        let mut path = folder.as_os_str().to_os_string();
        path.push(":tag");
        path.into()
    }

    #[test]
    fn a_folder_with_a_stream_goes_whole_to_the_drive() {
        let root = unique_root("folder_to_drive");
        let album = root.join("album");
        fs::create_dir_all(&album).unwrap();
        fs::write(tag(&album), b"folder stream").unwrap();
        fs::write(album.join("a.txt"), b"a file").unwrap();
        let drive = super::super::crash::test_root("folder_to_drive");
        fs::create_dir_all(&drive).unwrap();
        let holds_streams = volume_flags(&drive) & FILE_NAMED_STREAMS != 0;

        for operation in ["copy", "move"] {
            let folder = drive.join(operation);
            let target = folder.join("album");
            fs::create_dir_all(&folder).unwrap();
            super::super::crash::declare_other_volume(&folder);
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
            assert_eq!(fs::read(tag(&target)).is_ok(), holds_streams);
            assert_eq!(album.exists(), operation == "copy");
        }
        let _ = fs::remove_dir_all(&root);
        let _ = fs::remove_dir_all(&drive);
    }

    /// Where the drive cannot encrypt, each encrypted file fails, and only it:
    /// its folder and the plain files go.
    #[test]
    fn encrypted_files_go_encrypted_or_fail_one_by_one() {
        let root = unique_root("efs_to_drive");
        if !efs_tested(&root.join("probe")) {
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
        let drive = super::super::crash::test_root("efs_to_drive");
        fs::create_dir_all(&drive).unwrap();
        super::super::crash::declare_other_volume(&drive);
        // Windows encrypts on FAT32 and exFAT too, but gives the file a new
        // ID as it does: a transfer counts those drives as unable to encrypt.
        let can_encrypt = volume_flags(&drive) & FILE_SUPPORTS_ENCRYPTION != 0
            && !is_fat_family(&file_system(&drive));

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
        let _ = fs::remove_dir_all(&root);
        let _ = fs::remove_dir_all(&drive);
    }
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

/// Only the exact approved pair can omit unsupported metadata, never a
/// changed destination, a child's file, a verification failure or an I/O error.
#[test]
fn what_a_copy_and_a_move_do_with_streams_the_destination_did_not_take() {
    use simplefile_core::file_ops::StreamsNotCopied;
    use sumafile_transfer::reliability::FailureKind;
    let src = Path::new("C:/d/setup.exe");
    let dst = Path::new("D:/out/setup.exe");
    let task = sumafile_transfer::task::Task::default();
    let decide = |source: &Path, destination: &Path, reason| {
        super::execute::metadata_not_copied(source, destination, reason, &task)
    };
    let denied = decide(src, dst, StreamsNotCopied::Unsupported).unwrap_err();
    assert_eq!(denied.kind, FailureKind::StreamsUnsupported);
    task.allow_stream_loss(std::iter::once((src.to_owned(), dst.to_owned())));
    assert!(!task.streams_omitted(src, dst));
    for (source, target) in [
        (src, Path::new("E:/out/setup.exe")),
        (Path::new("C:/d/Setup.exe"), dst),
        (Path::new("C:/d/setup.exe/child"), dst),
    ] {
        assert_eq!(
            decide(source, target, StreamsNotCopied::Unsupported)
                .unwrap_err()
                .kind,
            FailureKind::StreamsUnsupported
        );
    }
    let warning = decide(src, dst, StreamsNotCopied::Unsupported).unwrap();
    assert!(warning.contains("Approved omission"));
    assert!(task.streams_omitted(src, dst));
    assert!(!task.streams_omitted(src, Path::new("E:/out/setup.exe")));
    for reason in [
        StreamsNotCopied::Failed("x".into()),
        StreamsNotCopied::Differs("y".into()),
    ] {
        let failure = decide(src, dst, reason).unwrap_err();
        assert_eq!(failure.kind, FailureKind::Retryable);
        assert!(failure.message.contains("alternate data streams"));
    }
    task.streams_preserved(src, dst);
    assert!(!task.streams_omitted(src, dst));
}
