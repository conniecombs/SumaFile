//! Replay the same interrupted replacement on the test volume and with
//! simulated ID changes, including ID reuse on an otherwise stable drive.
use super::*;

fn substitute(path: &Path, bytes: &[u8]) {
    let mut file = OpenOptions::new().write(true).open(path).unwrap();
    let metadata = file.metadata().unwrap();
    assert_eq!(metadata.len(), bytes.len() as u64);
    file.write_all(bytes).unwrap();
    file.set_modified(metadata.modified().unwrap()).unwrap();
}

// Stop just after both renames, before the original backup is removed.
// Keep a real checkpoint after the state line for the resumable layout.
fn placed(root: &Path, layout: u32) -> (PathBuf, PathBuf, PathBuf) {
    let destination = root.join("file");
    let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
    let backup = crate::staging::unique_backup_path(&destination).unwrap();
    fs::write(&destination, b"old").unwrap();
    let records = FolderRecords::new("pass");
    let mut lease = match layout {
        OWN_RECORD => StagingLease::begin("source", &destination, &stage, false),
        FOLDER_RECORD => records.begin("source", &destination, &stage, None),
        RESUME_RECORD => StagingLease::begin_resumable(
            "source",
            &destination,
            &stage,
            None,
            crate::resume::Header {
                pass: "pass".into(),
                source_len: 3,
                source_modified: 0,
                source_id: None,
                source_change: None,
            },
        ),
        _ => unreachable!(),
    }
    .unwrap();
    let mut writer = lease.take_staged_file().unwrap();
    writer.write_all(b"new").unwrap();
    writer.sync_all().unwrap();
    drop(writer);
    lease.backup_intent(&backup, &destination).unwrap();
    if layout == RESUME_RECORD {
        lease.checkpoint(3, None, &[]).unwrap();
    }
    fs::rename(&destination, &backup).unwrap();
    fs::rename(&stage, &destination).unwrap();
    drop(lease);
    drop(records);
    let records = record_files(root).unwrap();
    assert_eq!(records.len(), 1);
    (destination, backup, records.into_iter().next().unwrap())
}

#[cfg(windows)]
#[test]
fn replacement_records_use_the_test_volumes_native_layout() {
    use std::os::windows::ffi::OsStrExt;
    let folder = std::path::absolute(crate::test_folder()).unwrap();
    let drive = folder.ancestors().last().unwrap();
    let wide: Vec<_> = drive.as_os_str().encode_wide().chain([0]).collect();
    let filesystem = crate::volume::windows_volume_file_system(&wide).unwrap();
    let renumbered = matches!(
        filesystem.to_ascii_uppercase().as_str(),
        "FAT" | "FAT32" | "EXFAT"
    );
    for (layout, verified) in [(OWN_RECORD, 5), (FOLDER_RECORD, 6), (RESUME_RECORD, 7)] {
        let root = root();
        let (destination, backup, path) = placed(&root, layout);
        let lines = fs::read_to_string(&path).unwrap();
        let record = lines
            .lines()
            .rev()
            .find_map(|line| serde_json::from_str::<Record>(line).ok())
            .unwrap();
        assert_eq!(record.version, if renumbered { verified } else { layout });
        assert_eq!(record.look.is_some(), renumbered);
        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();
        assert_eq!(report.review_required, 0);
        assert_eq!(fs::read(destination).unwrap(), b"new");
        assert!(!backup.exists() && !path.exists());
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn all_replacement_layouts_report_an_unverified_publication_without_a_partial() {
    let _volume = IdsChange::pretend();
    for layout in [OWN_RECORD, FOLDER_RECORD, RESUME_RECORD] {
        let root = root();
        let (destination, backup, path) = placed(&root, layout);
        substitute(&destination, b"bad");
        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();
        assert_eq!(report.review_required, 1);
        assert!(report.kept.contains(&backup) && report.kept.contains(&path));
        assert_eq!(fs::read(&backup).unwrap(), b"old");
        assert_eq!(fs::read(&destination).unwrap(), b"bad");
        assert!(path.exists());
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn a_later_checkpoint_cannot_hide_an_unproven_replacement() {
    let _volume = IdsChange::pretend();
    let root = root();
    let (destination, backup, path) = placed(&root, RESUME_RECORD);
    let mut lines = fs::read_to_string(&path)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    let state = lines.iter_mut().find(|line| line["version"] == 7).unwrap();
    state["look"]["contents"] = serde_json::Value::Null;
    assert_eq!(lines.last().unwrap()["at"], 3);
    let mut file = OpenOptions::new()
        .write(true)
        .truncate(true)
        .open(&path)
        .unwrap();
    for line in lines {
        writeln!(file, "{line}").unwrap();
    }
    drop(file);

    let mut report = Report::default();
    recover_directory_into(&root, &mut report).unwrap();

    assert_eq!(report.review_required, 1);
    assert!(report.kept.contains(&backup) && report.kept.contains(&path));
    assert!(kept_files(&root, SystemTime::now()).is_empty());
    assert_eq!(fs::read(backup).unwrap(), b"old");
    assert_eq!(fs::read(destination).unwrap(), b"new");
    assert!(path.exists());
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_same_size_stranger_at_the_destination_never_costs_the_original() {
    let _volume = IdsChange::pretend();
    for swap in [false, true] {
        let (root, destination, backup) = if swap {
            let (root, _, destination, backup) = stopped_swap_by(2, rename_to_a_new_id);
            (root, destination, backup)
        } else {
            let (root, destination, _, backup) = stopped_replace(true);
            (root, destination, backup)
        };
        let folder = destination.parent().unwrap();
        let original = fs::read(&backup).unwrap();
        substitute(&destination, b"bad");

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&backup).unwrap(), original);
        assert_eq!(fs::read(&destination).unwrap(), b"bad");
        assert_eq!(record_count(folder), 1);
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn a_backup_with_reused_id_length_and_time_is_neither_restored_nor_removed() {
    let _volume = IdsChange::pretend();
    for placed in [false, true] {
        // Renaming normally on the host gives the backup the old ID, just
        // like a new occupant reusing the FAT directory entry.
        let (root, _, destination, backup) = stopped_swap(if placed { 2 } else { 1 });
        substitute(&backup, b"bad");
        let folder = destination.parent().unwrap();

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&backup).unwrap(), b"bad");
        assert_eq!(record_count(folder), 1);
        assert_eq!(destination.exists(), placed);
        if placed {
            assert_eq!(fs::read(&destination).unwrap(), b"new");
        }
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn an_interrupted_move_cannot_publish_a_same_size_substitute() {
    let _volume = IdsChange::pretend();
    let root = root();
    let records = FolderRecords::new("pass");
    let (mut lease, stage, destination) =
        begin_moved(&records, &root, &root.join("absent"), 3, b"new");
    fs::write(&destination, b"old").unwrap();
    let backup = root.join(".file.original.sumafile-replace-backup");
    lease.backup_intent(&backup, &destination).unwrap();
    rename_to_a_new_id(&destination, &backup);
    drop(lease);
    drop(records);
    substitute(&stage, b"bad");

    recover_directory(&root).unwrap();

    assert!(!destination.exists());
    assert_eq!(fs::read(&stage).unwrap(), b"bad");
    assert_eq!(fs::read(&backup).unwrap(), b"old");
    assert_eq!(record_count(&root), 1);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn missing_or_damaged_digests_require_review_even_for_a_matching_size() {
    let _volume = IdsChange::pretend();
    for fault in [
        "missing",
        "legacy",
        "truncated digest",
        "missing metadata",
        "invalid size",
    ] {
        let (root, destination, stage, backup) = stopped_replace(true);
        let path = record_path(&stage).unwrap();
        let lines = fs::read_to_string(&path).unwrap();
        let mut last: serde_json::Value =
            serde_json::from_str(lines.lines().last().unwrap()).unwrap();
        assert_eq!(last["version"], 5);
        if fault == "missing metadata" {
            last["look"] = serde_json::json!({});
        } else if fault == "invalid size" {
            last["look"]["backup_size"] = serde_json::json!("unknown");
        } else if fault == "truncated digest" {
            last["look"]["contents"]["placed"] = serde_json::json!([0]);
        } else {
            assert!(last["look"]
                .as_object_mut()
                .unwrap()
                .remove("contents")
                .is_some());
        }
        if fault == "legacy" {
            last["version"] = OWN_RECORD.into();
        }
        fs::write(
            &path,
            format!("{}\n{last}\n", lines.lines().next().unwrap()),
        )
        .unwrap();
        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();

        assert_eq!(report.review_required, 1);
        assert_eq!(fs::read(&backup).unwrap(), b"the old file");
        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert!(path.exists());
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
#[cfg(windows)]
fn verified_backup_holds_both_objects_until_handle_disposition() {
    let _volume = IdsChange::pretend();
    let root = root();
    let source = root.join("incoming");
    let destination = root.join("file");
    let backup = crate::staging::unique_backup_path(&destination).unwrap();
    fs::write(&source, b"new").unwrap();
    fs::write(&destination, b"old").unwrap();
    let record = SwapRecord::begin(&source, &destination, &backup).unwrap();
    rename_to_a_new_id(&destination, &backup);
    rename_to_a_new_id(&source, &destination);
    let guard = record.verified_replacement().unwrap();
    for path in [&destination, &backup] {
        assert!(fs::rename(path, root.join("other")).is_err());
        assert!(fs::write(path, b"bad").is_err());
    }
    guard.remove().unwrap();
    assert!(!backup.exists());
    assert_eq!(fs::read(&destination).unwrap(), b"new");
    record.finish();
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_live_swap_checks_both_contents_before_allowing_cleanup() {
    let _volume = IdsChange::pretend();
    for change_original in [false, true] {
        let root = root();
        let source = root.join("incoming");
        let destination = root.join("file");
        let backup = crate::staging::unique_backup_path(&destination).unwrap();
        fs::write(&source, b"new").unwrap();
        fs::write(&destination, b"old").unwrap();
        let record = SwapRecord::begin(&source, &destination, &backup).unwrap();
        rename_to_a_new_id(&destination, &backup);
        rename_to_a_new_id(&source, &destination);
        assert!(record.verified_replacement().is_ok());
        substitute(
            if change_original {
                &backup
            } else {
                &destination
            },
            b"bad",
        );
        assert!(record.verified_replacement().is_err());
        drop(record);
        fs::remove_dir_all(root).unwrap();
    }
}
