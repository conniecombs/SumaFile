//! Whole transfers, for what protects the user's files: the read-back of a
//! verified copy, the limits of the destination's file system, a full
//! destination, and where a replaced file goes.

use super::tuning::{CheckMode, Mode, Policy};
use std::fs;
use std::path::PathBuf;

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
