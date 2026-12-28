//! Whole transfers, for what protects the user's files: the read-back of a
//! verified copy, the limits of the destination's file system, a full
//! destination, and where a replaced file goes.

use super::tuning::{CheckMode, Mode, Policy};
use std::fs;
use std::path::{Path, PathBuf};

fn unique_root(name: &str) -> PathBuf {
    let root = std::env::temp_dir().join(format!(
        "sumafile_safety_{name}_{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir_all(&root).unwrap();
    root
}

fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        ..Policy::default()
    }
}

/// With Checksum mode, a copy's named streams are read back from the drive
/// too, like its bytes: a read through the handle that wrote them is answered
/// from memory.
#[cfg(windows)]
#[test]
fn a_verified_copy_reads_its_named_streams_back_from_the_drive() {
    let root = unique_root("stream_read_back");
    let source = root.join("album");
    let destination = root.join("out");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    fs::write(source.join("setup.exe"), b"MZ").unwrap();
    let mark = b"[ZoneTransfer]\r\nZoneId=3\r\n";
    fs::write(source.join("setup.exe:Zone.Identifier"), mark).unwrap();

    let verified = Policy {
        check_mode: CheckMode::Checksum,
        ..one_at_a_time()
    };
    super::bench::transfer(
        "copy",
        vec![source.clone()],
        &destination,
        "error",
        verified,
    )
    .unwrap();

    let copied = destination.join("album");
    let read_back = crate::transfer_staging::read_back_log();
    assert!(
        read_back
            .iter()
            .any(|path| path.parent() == Some(copied.as_path())
                && path
                    .file_name()
                    .is_some_and(|name| name.to_string_lossy().ends_with(":Zone.Identifier"))),
        "the stream was not read back from the drive: {read_back:?}"
    );
    assert_eq!(
        fs::read(copied.join("setup.exe:Zone.Identifier")).unwrap(),
        mark
    );
    let _ = fs::remove_dir_all(&root);
}

/// Checksum mode reads each copy back to see that it arrived. The read-back
/// is the one that bypasses the Windows cache: a read through the cache is
/// answered from memory, whatever the drive took.
#[test]
fn a_verified_copy_is_read_back_from_the_drive() {
    let root = unique_root("read_back");
    let source = root.join("album");
    let destination = root.join("out");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    fs::write(source.join("a.bin"), vec![7u8; 300_000]).unwrap();
    fs::write(source.join("b.bin"), b"short").unwrap();

    let verified = Policy {
        check_mode: CheckMode::Checksum,
        ..one_at_a_time()
    };
    super::bench::transfer(
        "copy",
        vec![source.clone()],
        &destination,
        "error",
        verified,
    )
    .unwrap();

    let read_back = crate::transfer_staging::read_back_log();
    for name in ["a.bin", "b.bin"] {
        let copy = destination.join("album").join(name);
        assert_eq!(
            fs::read(&copy).unwrap(),
            fs::read(source.join(name)).unwrap()
        );
        // Read back under its partial name, before it gets its own.
        let partial = crate::transfer_staging::staging_path_for(&copy, "any-task").unwrap();
        let partial_end = partial.extension().unwrap().to_owned();
        assert!(
            read_back.iter().any(|path| path.parent() == copy.parent()
                && path.extension() == Some(&partial_end)
                && path
                    .file_name()
                    .is_some_and(|file| file.to_string_lossy().contains(name))),
            "{name} was not read back from the drive: {read_back:?}"
        );
    }

    // Without verification nothing is read back.
    let plain = root.join("plain");
    fs::create_dir_all(&plain).unwrap();
    super::bench::transfer("copy", vec![source], &plain, "error", one_at_a_time()).unwrap();
    assert!(!crate::transfer_staging::read_back_log()
        .iter()
        .any(|path| path.starts_with(&plain)));
    fs::remove_dir_all(root).unwrap();
}

fn names_in(folder: &std::path::Path) -> Vec<String> {
    let mut names: Vec<String> = fs::read_dir(folder)
        .map(|entries| {
            entries
                .flatten()
                .map(|entry| entry.file_name().to_string_lossy().into_owned())
                .collect()
        })
        .unwrap_or_default();
    names.sort();
    names
}

#[test]
fn a_whole_folder_rename_cannot_relocate_a_nested_recovery_sibling() {
    let root = unique_root("recovery_whole_folder");
    let source = root.join("album");
    let destination = root.join("out");
    let kept = source.join("nested/.sumafile-0123456789abcdef0123456789ABCDEF.original");
    fs::create_dir_all(kept.parent().unwrap()).unwrap();
    fs::create_dir_all(&destination).unwrap();
    fs::write(&kept, b"retained").unwrap();
    fs::write(source.join("picture.ready"), b"ordinary").unwrap();
    let result = super::bench::transfer(
        "move",
        vec![source.clone()],
        &destination,
        "error",
        one_at_a_time(),
    );
    assert!(result.is_err());
    assert_eq!(fs::read(kept).unwrap(), b"retained");
    assert_eq!(fs::read(source.join("picture.ready")).unwrap(), b"ordinary");
    assert!(!destination.join("album").exists());
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn recovery_names_are_left_in_place_during_folder_copy_and_merge_move() {
    let root = unique_root("recovery_names");
    let source = root.join("album");
    let destination = root.join("out");
    let album = destination.join("album");
    let name = ".sumafile-0123456789abcdef0123456789ABCDEF.original";
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&album).unwrap();
    fs::write(source.join(name), b"left").unwrap();
    fs::write(album.join(name), b"right").unwrap();
    fs::write(source.join("picture.ready"), b"photo").unwrap();
    let run = |op| {
        super::bench::transfer(
            op,
            vec![source.clone()],
            &destination,
            "replace",
            one_at_a_time(),
        )
    };
    run("copy").unwrap();
    assert_eq!(fs::read(album.join("picture.ready")).unwrap(), b"photo");
    assert_eq!(fs::read(album.join(name)).unwrap(), b"right");
    // The presence of a retained file must not be reported as a complete move.
    assert!(run("move").is_err());
    assert_eq!(fs::read(source.join(name)).unwrap(), b"left");
    assert_eq!(fs::read(album.join(name)).unwrap(), b"right");
    fs::remove_dir_all(root).unwrap();
}

#[test]
#[cfg(windows)]
fn recovery_names_also_reserve_win32_aliases_and_streams() {
    use std::ffi::OsString;
    use std::os::windows::ffi::OsStringExt;

    let base = ".sumafile-0123456789abcdef0123456789ABCDEF.undo";
    for suffix in [".", ". ", " ", "::$DATA", ":metadata"] {
        let alias = PathBuf::from(format!("{base}{suffix}"));
        assert!(super::plan::require_ordinary_name(&alias).is_err());
    }
    let mut stream: Vec<_> = format!("{base}:stream").encode_utf16().collect();
    stream.push(0xd800);
    let alias = PathBuf::from(OsString::from_wide(&stream));
    assert!(super::plan::require_ordinary_name(&alias).is_err());
    assert!(super::plan::require_ordinary_name(Path::new("photo.undo")).is_ok());
}

#[test]
fn create_only_retry_cannot_claim_a_vacant_replacement_stage() {
    let root = unique_root("recovery_vacant");
    let source = root.join("photo.jpg");
    let target = root.join(".sumafile-0123456789abcdef0123456789abcdef.ready");
    fs::create_dir_all(&root).unwrap();
    fs::write(&source, b"photo").unwrap();
    let result = super::transfer_items_with_tuning_blocking(
        "copy",
        vec![super::TransferItem {
            source: source.to_string_lossy().into_owned(),
            destination: target.to_string_lossy().into_owned(),
            action: "create-only".into(),
            allow_stream_loss: false,
        }],
        root.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Default::default(),
        &|_| {},
        &|_| {},
    );
    assert!(result.is_err());
    assert!(!target.exists());
    assert_eq!(fs::read(&source).unwrap(), b"photo");
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn recovery_names_cannot_be_adopted_by_ordinary_requests_or_targeted_retries() {
    let root = unique_root("recovery_retry");
    let destination = root.join("out");
    let source = root.join("photo.jpg");
    let name = ".SUMAFILE-0123456789abcdef0123456789abcdef.READY";
    let kept = destination.join(name);
    fs::create_dir_all(&destination).unwrap();
    fs::write(&source, b"photo").unwrap();
    fs::write(&kept, b"staged").unwrap();
    let retry = super::transfer_items_with_tuning_blocking(
        "move",
        vec![super::TransferItem {
            source: source.to_string_lossy().into_owned(),
            destination: kept.to_string_lossy().into_owned(),
            action: "replace".into(),
            allow_stream_loss: false,
        }],
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Default::default(),
        &|_| {},
        &|_| {},
    );
    assert!(retry.is_err());
    assert!(
        super::bench::transfer("copy", vec![kept.clone()], &root, "error", one_at_a_time())
            .is_err()
    );
    assert_eq!(fs::read(&kept).unwrap(), b"staged");
    assert_eq!(fs::read(&source).unwrap(), b"photo");
    assert!(!root.join(name).exists());
    fs::remove_dir_all(root).unwrap();
}

/// A FAT32 stick holds no file of 4 GiB or more. Such a file used to be
/// copied until the drive refused the byte past the limit; it is refused
/// before its first byte, with the reason, and the other files are copied.
#[test]
fn a_file_the_destination_cannot_hold_is_refused_before_it_is_copied() {
    let root = unique_root("too_large");
    let source = root.join("films");
    let destination = root.join("stick");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    fs::write(source.join("large.bin"), vec![1u8; 2000]).unwrap();
    fs::write(source.join("small.bin"), vec![2u8; 500]).unwrap();
    // The stick's file system, with a limit a test can reach.
    super::execute::test_faults::limit_file_size_under(&destination, "FAT32", 1000);

    let error = super::bench::transfer(
        "copy",
        vec![source.clone()],
        &destination,
        "error",
        one_at_a_time(),
    )
    .unwrap_err();

    let failed = &error.outcome.failed;
    assert_eq!(failed.len(), 1, "{failed:?}");
    assert!(failed[0].source.ends_with("large.bin"), "{failed:?}");
    assert!(
        failed[0].error.contains("too large") && failed[0].error.contains("FAT32"),
        "{}",
        failed[0].error
    );
    // Nothing of it was written: no file, and no partial file either.
    assert_eq!(names_in(&destination.join("films")), ["small.bin"]);
    assert_eq!(
        fs::read(destination.join("films").join("small.bin")).unwrap(),
        vec![2u8; 500]
    );
    fs::remove_dir_all(root).unwrap();
}

/// A full destination used to fail every file that was left, one by one:
/// ten thousand failures to read, none of them news. The task stops at the
/// first; what it had not started is reported as pending, and a retry after
/// space was made goes on from there.
#[test]
fn a_full_destination_stops_the_task_and_a_retry_goes_on() {
    let root = unique_root("full");
    let source = root.join("album");
    let destination = root.join("stick");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    for index in 0..6 {
        fs::write(
            source.join(format!("track-{index}.bin")),
            vec![index as u8; 700],
        )
        .unwrap();
    }
    // Room for two files; the third write is refused as a full drive is.
    super::execute::test_faults::fill_destination_under(&destination, 2);

    let error = super::bench::transfer(
        "copy",
        vec![source.clone()],
        &destination,
        "error",
        one_at_a_time(),
    )
    .unwrap_err();

    let outcome = &error.outcome;
    assert_eq!(outcome.status, "failed");
    assert_eq!(
        outcome.failed.len(),
        1,
        "one file met the full drive: {:?}",
        outcome.failed
    );
    assert!(
        crate::transfer_reliability::Failure::new(outcome.failed[0].error.clone(), false)
            .storage_full(),
        "{}",
        outcome.failed[0].error
    );
    assert_eq!(outcome.pending, [source.to_string_lossy().into_owned()]);
    // Two files arrived whole; nothing is left of the third.
    assert_eq!(names_in(&destination.join("album")).len(), 2);

    // The user made room and chose Retry: what is pending goes on as items,
    // which merge into the folder and leave the files that arrived alone.
    super::execute::test_faults::make_room_under(&destination);
    let policy = one_at_a_time();
    super::transfer_with_policy_blocking(
        "copy",
        super::Request::Items(vec![super::TransferItem {
            allow_stream_loss: false,
            source: source.to_string_lossy().into_owned(),
            destination: destination.join("album").to_string_lossy().into_owned(),
            action: "error".into(),
        }]),
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
    .unwrap();
    assert_eq!(names_in(&destination.join("album")).len(), 6);
    for index in 0..6 {
        assert_eq!(
            fs::read(destination.join("album").join(format!("track-{index}.bin"))).unwrap(),
            vec![index as u8; 700]
        );
    }
    fs::remove_dir_all(root).unwrap();
}

/// An item refused while the transfer was planned (here a source that is
/// gone) did not meet the stop: nothing of it was started, and Retry would
/// only be refused again. It is not pending, and it is listed after the
/// failure that says why the pass stopped, which the app shows as the reason.
#[test]
fn an_item_refused_while_planning_is_not_why_a_full_destination_stopped() {
    let root = unique_root("full_refused");
    let gone = root.join("gone.bin");
    let source = root.join("album");
    let destination = root.join("stick");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    for index in 0..4 {
        fs::write(
            source.join(format!("track-{index}.bin")),
            vec![index as u8; 700],
        )
        .unwrap();
    }
    super::execute::test_faults::fill_destination_under(&destination, 2);

    let error = super::bench::transfer(
        "copy",
        vec![gone.clone(), source.clone()],
        &destination,
        "error",
        one_at_a_time(),
    )
    .unwrap_err();

    let outcome = &error.outcome;
    assert_eq!(outcome.status, "failed");
    assert_eq!(outcome.failed.len(), 2, "{:?}", outcome.failed);
    assert!(
        crate::transfer_reliability::Failure::new(outcome.failed[0].error.clone(), false)
            .storage_full(),
        "the first failure is the full drive: {:?}",
        outcome.failed
    );
    assert_eq!(outcome.failed[1].source, gone.to_string_lossy());
    assert_eq!(outcome.failed[1].kind, "error");
    assert_eq!(outcome.pending, [source.to_string_lossy().into_owned()]);
    fs::remove_dir_all(root).unwrap();
}

/// What a test has done in the moment after the bin took a file, with the
/// path the file had.
type AfterTaking = Box<dyn Fn(&std::path::Path) + Send>;

/// A folder that stands in for the Recycle Bin: a file sent there is moved
/// into it, with a note of where it was, and can be put back.
pub(super) struct FolderBin {
    folder: PathBuf,
    serves: PathBuf,
    refuses: std::sync::atomic::AtomicBool,
    /// How many files it took.
    taken: std::sync::atomic::AtomicUsize,
    /// Run after a file was taken, with the path it had: what another
    /// program does in the moment before the new file gets the name.
    then: std::sync::Mutex<Option<AfterTaking>>,
}

impl FolderBin {
    /// A bin in `folder` for the files under `serves`.
    pub(super) fn serving(
        serves: &std::path::Path,
        folder: &std::path::Path,
    ) -> std::sync::Arc<Self> {
        std::sync::Arc::new(Self {
            folder: folder.to_path_buf(),
            serves: serves.to_path_buf(),
            refuses: std::sync::atomic::AtomicBool::new(false),
            taken: std::sync::atomic::AtomicUsize::new(0),
            then: std::sync::Mutex::new(None),
        })
    }

    fn entries(&self) -> Vec<(PathBuf, PathBuf)> {
        let mut notes: Vec<PathBuf> = fs::read_dir(&self.folder)
            .map(|entries| {
                entries
                    .flatten()
                    .map(|entry| entry.path())
                    .filter(|path| path.extension().is_some_and(|end| end == "origin"))
                    .collect()
            })
            .unwrap_or_default();
        notes.sort();
        notes
            .into_iter()
            .filter_map(|note| {
                let origin = PathBuf::from(fs::read_to_string(&note).ok()?);
                Some((origin, note.with_extension("data")))
            })
            .collect()
    }

    /// How many files it took, the ones it gave back included.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub(super) fn taken(&self) -> usize {
        self.taken.load(std::sync::atomic::Ordering::Relaxed)
    }

    /// What the bin holds of the files sent from `original`, oldest first.
    pub(super) fn held(&self, original: &std::path::Path) -> Vec<Vec<u8>> {
        self.entries()
            .into_iter()
            .filter(|(origin, _)| origin == original)
            .filter_map(|(_, data)| fs::read(data).ok())
            .collect()
    }
}

impl sumafile_transfer::task::Recycler for FolderBin {
    fn takes(&self, path: &std::path::Path) -> bool {
        path.starts_with(&self.serves)
    }

    fn recycle(&self, path: &std::path::Path) -> Result<(), String> {
        if self.refuses.load(std::sync::atomic::Ordering::Relaxed) {
            return Err("the bin refuses the file".into());
        }
        fs::create_dir_all(&self.folder).map_err(|error| error.to_string())?;
        let number = self.entries().len();
        let note = self.folder.join(format!("{number:04}.origin"));
        fs::write(&note, path.to_string_lossy().as_bytes()).map_err(|error| error.to_string())?;
        fs::rename(path, note.with_extension("data")).map_err(|error| error.to_string())?;
        self.taken
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        if let Some(then) = self.then.lock().unwrap().as_ref() {
            then(path);
        }
        Ok(())
    }

    fn restore(&self, path: &std::path::Path) -> Result<(), String> {
        let (_, data) = self
            .entries()
            .into_iter()
            .rev()
            .find(|(origin, data)| origin == path && data.exists())
            .ok_or_else(|| "the bin does not hold the file".to_string())?;
        fs::rename(&data, path).map_err(|error| error.to_string())?;
        let _ = fs::remove_file(data.with_extension("origin"));
        Ok(())
    }
}

/// A report that is replaced: the old one at the destination, the new one
/// at the source, and a bin for the destination's folder.
struct Replacing {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
    bin: std::sync::Arc<FolderBin>,
}

impl Replacing {
    fn new(name: &str) -> Self {
        let root = unique_root(name);
        let source = root.join("in").join("report.txt");
        let destination = root.join("out").join("report.txt");
        fs::create_dir_all(source.parent().unwrap()).unwrap();
        fs::create_dir_all(destination.parent().unwrap()).unwrap();
        fs::write(&source, b"the new report").unwrap();
        fs::write(&destination, b"the old report").unwrap();
        let bin = FolderBin::serving(&root.join("out"), &root.join("bin"));
        super::execute::test_faults::recycle_under(&root.join("out"), bin.clone());
        Self {
            root,
            source,
            destination,
            bin,
        }
    }

    fn transfer(
        &self,
        operation: &'static str,
        policy: Policy,
    ) -> Result<Vec<super::TransferResult>, super::TransferBatchError> {
        super::bench::transfer(
            operation,
            vec![self.source.clone()],
            self.destination.parent().unwrap(),
            "replace",
            policy,
        )
    }

    fn at_destination(&self) -> Option<Vec<u8>> {
        fs::read(&self.destination).ok()
    }

    fn in_the_bin(&self) -> Vec<Vec<u8>> {
        self.bin.held(&self.destination)
    }

    /// Nothing but the report is in the destination's folder: no backup, no
    /// partial file, no record.
    fn nothing_else_is_left(&self) {
        assert_eq!(names_in(self.destination.parent().unwrap()), ["report.txt"]);
    }
}

impl Drop for Replacing {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

fn set_read_only(path: &Path, read_only: bool) {
    let mut permissions = fs::metadata(path).unwrap().permissions();
    #[allow(clippy::permissions_set_readonly_false)]
    permissions.set_readonly(read_only);
    fs::set_permissions(path, permissions).unwrap();
}

/// A read-only file moved to another drive with Replace: the old copy goes
/// to the bin and the new one is published by its path, whose last flush
/// opens it past its attribute. The move used to fail after the old copy had
/// gone to the bin, and each retry sent the copy before it there too.
#[test]
fn a_read_only_file_moved_to_another_volume_replaces_its_old_copy_once() {
    let case = Replacing::new("read-only-move-replace");
    super::crash::declare_other_volume(case.destination.parent().unwrap());
    sumafile_transfer::staging::read_only_rule::applies_under(&case.root);
    set_read_only(&case.source, true);

    let result = case.transfer("move", one_at_a_time());

    sumafile_transfer::staging::read_only_rule::lifted(&case.root);
    let read_only = fs::metadata(&case.destination).map(|m| m.permissions().readonly());
    if case.destination.exists() {
        set_read_only(&case.destination, false);
    }
    result.map_err(|e| e.message).expect("the move finishes");
    assert_eq!(case.at_destination().unwrap(), b"the new report");
    assert!(read_only.unwrap(), "the copy is read-only like its source");
    assert!(!case.source.exists());
    assert_eq!(case.in_the_bin(), vec![b"the old report".to_vec()]);
    case.nothing_else_is_left();
}

/// A Replace through the bin first writes down where the old file goes.
/// While another pass holds that record, the Replace waits for it: it used
/// to fail at once, although nothing had been changed.
#[test]
fn a_replace_whose_record_another_pass_holds_waits_for_it() {
    let case = Replacing::new("record-held");
    let held = std::sync::Mutex::new(Some(
        crate::transfer_journal::SwapRecord::begin_recycling(&case.source, &case.destination)
            .unwrap(),
    ));
    let result = super::transfer_with_policy_blocking(
        "move",
        super::Request::Selection {
            sources: vec![case.source.to_string_lossy().into_owned()],
            conflict_action: "replace".into(),
        },
        case.destination
            .parent()
            .unwrap()
            .to_string_lossy()
            .into_owned(),
        super::generate_transfer_operation_id(),
        std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
        &|_| {},
        &|update| {
            if update.explanation.contains("Retrying failed I/O") {
                if let Some(record) = held.lock().unwrap().take() {
                    record.finish();
                }
            }
        },
        &|| Policy {
            low_level_retries: 3,
            high_level_retries: 1,
            retry_sleep_ms: 200,
            ..one_at_a_time()
        },
    );
    let released = held.lock().unwrap().is_none();
    if let Some(record) = held.into_inner().unwrap() {
        record.finish();
    }
    result
        .map_err(|e| e.message)
        .expect("the Replace waits for the record");
    assert!(released, "the record was released by the retry");
    assert_eq!(case.at_destination().unwrap(), b"the new report");
    assert_eq!(case.in_the_bin(), vec![b"the old report".to_vec()]);
    assert!(!case.source.exists());
    case.nothing_else_is_left();
}

/// A move on one drive with Replace whose source another program holds: the
/// check before the bin looks at both files the swap renames, and waits for
/// the source without sending the existing file to the bin. It used to be
/// sent there and back on every try.
#[cfg(windows)]
#[test]
fn a_held_source_does_not_send_the_replaced_file_through_the_bin_and_back() {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
    let case = Replacing::new("held-source");
    let held = std::sync::Mutex::new(Some(
        fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(&case.source)
            .unwrap(),
    ));
    let result = super::transfer_with_policy_blocking(
        "move",
        super::Request::Selection {
            sources: vec![case.source.to_string_lossy().into_owned()],
            conflict_action: "replace".into(),
        },
        case.destination
            .parent()
            .unwrap()
            .to_string_lossy()
            .into_owned(),
        super::generate_transfer_operation_id(),
        std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
        &|_| {},
        &|update| {
            if update.explanation.contains("Retrying failed I/O") {
                held.lock().unwrap().take();
            }
        },
        &|| Policy {
            low_level_retries: 3,
            high_level_retries: 1,
            retry_sleep_ms: 200,
            ..one_at_a_time()
        },
    );
    held.lock().unwrap().take();
    result
        .map_err(|e| e.message)
        .expect("the move waits for its source");
    assert_eq!(
        case.bin.taken(),
        1,
        "the existing file went to the bin once"
    );
    assert_eq!(case.in_the_bin(), vec![b"the old report".to_vec()]);
    assert_eq!(case.at_destination().unwrap(), b"the new report");
    assert!(!case.source.exists());
}

#[cfg(windows)]
fn set_attributes(path: &Path, attributes: u32) {
    use std::os::windows::ffi::OsStrExt;
    let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    assert_ne!(
        unsafe {
            windows_sys::Win32::Storage::FileSystem::SetFileAttributesW(wide.as_ptr(), attributes)
        },
        0,
        "{}",
        std::io::Error::last_os_error()
    );
}

/// Sets `attributes` on `path` a few clock ticks after its last change, and
/// tells whether its change time moved. NTFS moves it once per tick (about
/// 16 ms): two changes within one tick leave it as it was, and a test that
/// relies on it moving would pass or fail on timing alone.
#[cfg(windows)]
fn change_attributes_later(path: &Path, attributes: u32) -> bool {
    use std::os::windows::fs::OpenOptionsExt;
    // Attribute access only: no sharing clash with the transfer's handle.
    const FILE_READ_ATTRIBUTES: u32 = 0x0080;
    let change_time = || {
        fs::OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES)
            .open(path)
            .ok()
            .and_then(|file| sumafile_transfer::staging::file_change_time(&file))
    };
    let before = change_time();
    std::thread::sleep(std::time::Duration::from_millis(50));
    set_attributes(path, attributes);
    before.is_some() && change_time() != before
}

/// A file whose data is brought in as it is read (offline, or online only in
/// a cloud folder) changes its state, and its change time, while it is read:
/// its move is not refused for that. Here bringing it in is played by taking
/// the Offline attribute off before the first byte is read.
#[cfg(windows)]
#[test]
fn a_move_of_a_file_brought_in_as_it_is_read_is_not_refused_for_its_change_time() {
    use windows_sys::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_NORMAL, FILE_ATTRIBUTE_OFFLINE};
    let root = unique_root("brought_in");
    let source = root.join("in");
    let destination = root.join("out");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    let file = source.join("cloud.bin");
    let bytes: Vec<u8> = (0..64 * 1024u32).map(|at| (at % 251) as u8).collect();
    fs::write(&file, &bytes).unwrap();
    set_attributes(&file, FILE_ATTRIBUTE_OFFLINE);
    super::crash::declare_other_volume(&destination);
    let brought_in = file.clone();
    let moved = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let change_moved = moved.clone();
    super::execute::test_faults::at_offset(
        "cloud.bin",
        0,
        1,
        super::execute::test_faults::At::then(move || {
            let moved = change_attributes_later(&brought_in, FILE_ATTRIBUTE_NORMAL);
            change_moved.store(moved, std::sync::atomic::Ordering::SeqCst);
        }),
    );

    let result = super::bench::transfer(
        "move",
        vec![file.clone()],
        &destination,
        "error",
        Policy {
            low_level_retries: 1,
            high_level_retries: 1,
            ..one_at_a_time()
        },
    );

    assert!(
        moved.load(std::sync::atomic::Ordering::SeqCst),
        "bringing the file in moved its change time"
    );
    result.map_err(|e| e.message).expect("the move is made");
    assert_eq!(fs::read(destination.join("cloud.bin")).unwrap(), bytes);
    assert!(!file.exists());
    let _ = fs::remove_dir_all(&root);
}

/// An ordinary file whose attributes change while it is read is still
/// refused for its change time: the guard stays for every file whose data is
/// on the drive.
#[cfg(windows)]
#[test]
fn a_move_whose_source_attributes_change_while_it_is_read_keeps_its_source() {
    use windows_sys::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_ARCHIVE, FILE_ATTRIBUTE_NORMAL};
    let root = unique_root("attributes_changed");
    let source = root.join("in");
    let destination = root.join("out");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    let file = source.join("plain-changed.bin");
    let bytes: Vec<u8> = (0..64 * 1024u32).map(|at| (at % 241) as u8).collect();
    fs::write(&file, &bytes).unwrap();
    set_attributes(&file, FILE_ATTRIBUTE_ARCHIVE);
    super::crash::declare_other_volume(&destination);
    let changed = file.clone();
    let moved = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let change_moved = moved.clone();
    super::execute::test_faults::at_offset(
        "plain-changed.bin",
        0,
        1,
        super::execute::test_faults::At::then(move || {
            let moved = change_attributes_later(&changed, FILE_ATTRIBUTE_NORMAL);
            change_moved.store(moved, std::sync::atomic::Ordering::SeqCst);
        }),
    );

    let result = super::bench::transfer(
        "move",
        vec![file.clone()],
        &destination,
        "error",
        Policy {
            low_level_retries: 1,
            high_level_retries: 1,
            ..one_at_a_time()
        },
    );

    assert!(
        moved.load(std::sync::atomic::Ordering::SeqCst),
        "the attribute change moved the change time"
    );
    let error = result.expect_err("the move is refused");
    assert!(
        error.message.contains("Source changed"),
        "{}",
        error.message
    );
    assert_eq!(fs::read(&file).unwrap(), bytes, "the source is kept");
    assert!(!destination.join("plain-changed.bin").exists());
    let _ = fs::remove_dir_all(&root);
}

/// A replaced file that another program holds open cannot go to the bin
/// yet: the try fails as Busy, the original stays, and the retry replaces it
/// once the file is let go.
#[cfg(windows)]
#[test]
fn a_locked_recycle_is_retryable_and_keeps_the_original() {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
    let case = Replacing::new("locked-recycle");
    let held = fs::OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(&case.destination)
        .unwrap();
    let result = crate::transfer_staging::recycle_replacement(
        case.bin.as_ref(),
        &case.destination,
        &case.source,
    );
    assert_eq!(
        result.unwrap_err().kind,
        crate::transfer_reliability::FailureKind::Busy
    );
    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"the old report"[..])
    );
    assert!(case.in_the_bin().is_empty());
    let lock = std::sync::Mutex::new(Some(held));
    super::transfer_with_policy_blocking(
        "copy",
        super::Request::Selection {
            sources: vec![case.source.to_string_lossy().into_owned()],
            conflict_action: "replace".into(),
        },
        case.destination
            .parent()
            .unwrap()
            .to_string_lossy()
            .into_owned(),
        super::generate_transfer_operation_id(),
        std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
        &|_| {},
        &|update| {
            if update.explanation.contains("Retrying failed I/O") {
                lock.lock().unwrap().take();
            }
        },
        &|| Policy {
            low_level_retries: 3,
            high_level_retries: 1,
            retry_sleep_ms: 200,
            ..one_at_a_time()
        },
    )
    .unwrap();
    assert!(
        lock.into_inner().unwrap().is_none(),
        "the transfer reported the retry before the file was released"
    );
    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"the new report"[..])
    );
    assert_eq!(case.in_the_bin(), [b"the old report".to_vec()]);
}

/// Replace used to delete the file it replaced. It goes to the Recycle Bin
/// under its own name, where the user can get it back.
#[test]
fn a_replaced_file_goes_to_the_bin() {
    let case = Replacing::new("bin_copy");

    case.transfer("copy", one_at_a_time()).unwrap();

    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"the new report"[..])
    );
    assert_eq!(case.in_the_bin(), [b"the old report".to_vec()]);
    assert_eq!(fs::read(&case.source).unwrap(), b"the new report");
    case.nothing_else_is_left();
}

/// A move within one volume renames the file over the other. The other goes
/// to the bin there too.
#[test]
fn a_file_replaced_by_a_move_on_its_own_volume_goes_to_the_bin() {
    let case = Replacing::new("bin_move");

    case.transfer("move", one_at_a_time()).unwrap();

    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"the new report"[..])
    );
    assert_eq!(case.in_the_bin(), [b"the old report".to_vec()]);
    assert!(!case.source.exists(), "a moved file leaves its source");
    case.nothing_else_is_left();
}

/// The setting can be turned off, and a volume without a bin (a share, a
/// USB stick) has none to send to: the file is replaced as it always was.
#[test]
fn without_the_setting_or_without_a_bin_the_replaced_file_is_deleted() {
    let off = Replacing::new("bin_off");
    off.transfer(
        "copy",
        Policy {
            recycle_replaced: false,
            ..one_at_a_time()
        },
    )
    .unwrap();
    assert_eq!(
        off.at_destination().as_deref(),
        Some(&b"the new report"[..])
    );
    assert!(off.in_the_bin().is_empty());
    off.nothing_else_is_left();

    // A bin for another volume.
    let elsewhere = Replacing::new("bin_elsewhere");
    let other = FolderBin::serving(
        &elsewhere.root.join("another volume"),
        &elsewhere.root.join("bin 2"),
    );
    super::execute::test_faults::recycle_under(&elsewhere.root.join("out"), other.clone());
    elsewhere.transfer("copy", one_at_a_time()).unwrap();
    assert_eq!(
        elsewhere.at_destination().as_deref(),
        Some(&b"the new report"[..])
    );
    assert!(other.held(&elsewhere.destination).is_empty());
    elsewhere.nothing_else_is_left();
}

/// A bin that will not take the file (full, switched off for the drive)
/// stops replacement before the old file is removed.
#[test]
fn a_refused_recycle_retains_both_originals() {
    for operation in ["copy", "move"] {
        let case = Replacing::new("bin_refuses");
        case.bin
            .refuses
            .store(true, std::sync::atomic::Ordering::Relaxed);

        let error = case.transfer(operation, one_at_a_time()).unwrap_err();
        // The very text the app's summary goes by, to name the setting.
        assert!(
            error
                .message
                .contains("Could not send the existing file to the Recycle Bin"),
            "{}",
            error.message
        );
        assert_eq!(
            fs::read(&case.source).unwrap(),
            b"the new report",
            "{operation}"
        );

        assert_eq!(
            case.at_destination().as_deref(),
            Some(&b"the old report"[..]),
            "{operation}"
        );
        assert!(case.in_the_bin().is_empty());
        // No partial file, backup or record is left beside it.
        case.nothing_else_is_left();
    }
}

/// The original is in the bin and the new file cannot be given the name:
/// the original is put back, and the failure says what happened.
#[test]
fn a_replace_that_cannot_finish_puts_the_original_back() {
    let case = Replacing::new("bin_back");
    // In the moment between the two steps the partial file goes missing.
    *case.bin.then.lock().unwrap() = Some(Box::new(|taken: &std::path::Path| {
        for entry in fs::read_dir(taken.parent().unwrap()).unwrap().flatten() {
            if entry
                .file_name()
                .to_string_lossy()
                .ends_with(".sumafile-partial")
            {
                fs::remove_file(entry.path()).unwrap();
            }
        }
    }));

    let error = case.transfer("copy", one_at_a_time()).unwrap_err();

    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"the old report"[..])
    );
    assert!(
        case.in_the_bin().is_empty(),
        "it was taken out of the bin again"
    );
    assert!(
        error.outcome.failed[0]
            .error
            .contains("original destination was restored"),
        "{}",
        error.outcome.failed[0].error
    );
    case.nothing_else_is_left();
}

/// Another program took the name in that moment. Its file is not touched,
/// the original stays in the bin, and the failure says where it is.
#[test]
fn a_name_taken_meanwhile_leaves_the_original_in_the_bin_and_says_so() {
    let case = Replacing::new("bin_taken");
    *case.bin.then.lock().unwrap() = Some(Box::new(|taken: &std::path::Path| {
        fs::write(taken, b"a stranger's file").unwrap();
    }));

    let error = case.transfer("copy", one_at_a_time()).unwrap_err();

    assert_eq!(
        case.at_destination().as_deref(),
        Some(&b"a stranger's file"[..])
    );
    assert_eq!(case.in_the_bin(), [b"the old report".to_vec()]);
    assert!(
        error.outcome.failed[0].error.contains("Recycle Bin"),
        "{}",
        error.outcome.failed[0].error
    );
}

/// Windows may merge streams from the overwritten file. Keep this behavior visible when
/// evaluating whether native replacement can implement an exact-content transfer.
#[cfg(windows)]
#[test]
fn native_replacement_preserves_backup_and_inherits_unmatched_streams() {
    use std::os::windows::ffi::OsStrExt;
    use std::path::Path;
    use windows_sys::Win32::Storage::FileSystem::ReplaceFileW;
    let root = super::bench::unique_root("replacefile_trial");
    fs::create_dir(&root).unwrap();
    let old = root.join("target");
    let incoming = root.join("incoming");
    let backup = root.join("backup");
    fs::write(&old, b"old").unwrap();
    fs::write(root.join("target:prior"), b"old stream").unwrap();
    fs::write(&incoming, b"new").unwrap();
    let wide = |p: &Path| {
        p.as_os_str()
            .encode_wide()
            .chain(Some(0))
            .collect::<Vec<_>>()
    };
    let result = unsafe {
        ReplaceFileW(
            wide(&old).as_ptr(),
            wide(&incoming).as_ptr(),
            wide(&backup).as_ptr(),
            0,
            std::ptr::null(),
            std::ptr::null(),
        )
    };
    assert_ne!(result, 0, "{}", std::io::Error::last_os_error());
    assert_eq!(fs::read(&old).unwrap(), b"new");
    assert_eq!(fs::read(&backup).unwrap(), b"old");
    assert_eq!(fs::read(root.join("target:prior")).unwrap(), b"old stream");
    fs::remove_dir_all(root).unwrap();
}
