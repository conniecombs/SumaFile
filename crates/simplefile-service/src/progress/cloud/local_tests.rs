//! A local directory stands in for the mounted destination. These exercises
//! cover the files visible to a sync client, not provider upload completion.
use super::*;
use crate::progress::{bench, execute::test_faults, kept::Copying};
use std::path::PathBuf;
use std::sync::{atomic::AtomicUsize, Arc};
use sumafile_transfer::interrupted::recover_interrupted;

fn policy(out: &Path) -> Policy {
    Policy {
        mounted_cloud_folders: out.to_string_lossy().into_owned(),
        // The configured route must override both of these preferences.
        inplace: true,
        verify_contents: Some(false),
        ..Copying::policy()
    }
}

fn contents(directory: &Path) -> Vec<PathBuf> {
    fs::read_dir(directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .collect()
}

fn receipt_folder(lists: &Path) -> PathBuf {
    let mut folders = contents(lists).into_iter().filter(|p| p.is_dir());
    let folder = folders.next().unwrap();
    assert_eq!(folder.extension().unwrap(), "cloud");
    assert!(folders.next().is_none());
    folder
}

#[test]
fn a_batch_of_small_cloud_copies_keeps_only_verified_data_on_the_mount() {
    let job = Copying::new("cloud_batch");
    let lists = job.root.join("lists");
    test_faults::lists_under(&job.out(), &lists);
    let verified = Arc::new(AtomicUsize::new(0));
    let sources: Vec<_> = (0..100)
        .map(|n| {
            let path = job.source(&format!("photo-{n}.jpg"), 90_000 + n);
            let checks = verified.clone();
            let local = lists.clone();
            test_faults::before_verifying_under(&job.out(), move |staged| {
                assert_eq!(staged.extension().unwrap(), "sumafile-partial");
                let remote = contents(staged.parent().unwrap());
                assert!(remote
                    .iter()
                    .all(|file| file == staged || file.extension().unwrap() == "jpg"));
                let receipts = contents(&receipt_folder(&local));
                assert_eq!(receipts.len(), 1);
                assert_eq!(receipts[0].extension().unwrap(), "jsonl");
                checks.fetch_add(1, Ordering::Relaxed);
            });
            path
        })
        .collect();
    let result = bench::transfer(
        "copy",
        sources.clone(),
        &job.out(),
        "error",
        policy(&job.out()),
    )
    .unwrap();
    assert_eq!(result.len(), sources.len());
    assert_eq!(verified.load(Ordering::Relaxed), sources.len());
    assert!(contents(&lists).is_empty());
    assert_eq!(contents(&job.out()).len(), sources.len());
    for source in &sources {
        assert_eq!(
            fs::read(source).unwrap(),
            fs::read(job.out().join(source.file_name().unwrap())).unwrap()
        );
    }
}

#[test]
fn copying_a_photo_tree_to_a_mount_leaves_no_recovery_files_in_any_folder() {
    let job = Copying::new("cloud_tree");
    let from = job.root.join("Pics");
    let to = job.root.join("sync/Sync");
    let lists = job.root.join("lists");
    let files = ["one.jpg", "nested/two.jpg", "nested/sub/three.jpg"];
    fs::create_dir_all(from.join("nested/sub")).unwrap();
    fs::create_dir_all(&to).unwrap();
    for name in files {
        fs::write(from.join(name), name).unwrap();
    }
    test_faults::lists_under(&to, &lists);
    bench::transfer("copy", vec![from.clone()], &to, "error", policy(&to)).unwrap();
    let copied = to.join("Pics");
    assert_eq!(contents(&to), std::slice::from_ref(&copied));
    assert_eq!(contents(&copied).len(), 2);
    assert_eq!(contents(&copied.join("nested")).len(), 2);
    assert_eq!(contents(&copied.join("nested/sub")).len(), 1);
    for name in files {
        assert_eq!(fs::read_to_string(copied.join(name)).unwrap(), name);
        assert_eq!(fs::read_to_string(from.join(name)).unwrap(), name);
    }
    assert!(contents(&lists).is_empty());
}

#[test]
fn a_cloud_target_created_during_verification_is_never_overwritten() {
    let job = Copying::new("cloud_competing_name");
    let lists = job.root.join("lists");
    test_faults::lists_under(&job.out(), &lists);
    let source = job.source("photo.jpg", 90_000);
    test_faults::before_naming_under(&job.out(), |target| {
        fs::write(target, b"another user's file").unwrap();
    });
    let result = job.copy(&[&source], policy(&job.out())).0.unwrap_err();
    assert!(result.outcome.failed[0].is_conflict(), "{result:?}");
    assert_eq!(
        fs::read(job.there("photo.jpg")).unwrap(),
        b"another user's file"
    );
    assert_eq!(fs::metadata(source).unwrap().len(), 90_000);
    assert!(job.left().is_empty());
    assert!(contents(&lists).is_empty());
}

#[test]
fn cancelling_verification_retires_only_the_current_cloud_copy() {
    let job = Copying::new("cloud_cancel");
    let lists = job.root.join("lists");
    test_faults::lists_under(&job.out(), &lists);
    let source = job.source("photo.jpg", 90_000);
    let other = job.there(".unrelated.sumafile-partial");
    fs::write(&other, b"untouched").unwrap();
    let cancel = job.cancel.clone();
    test_faults::before_verifying_under(&job.out(), move |_| {
        cancel.store(true, Ordering::Relaxed);
    });
    let error = job.copy(&[&source], policy(&job.out())).0.unwrap_err();
    assert_eq!(error.outcome.status, "cancelled");
    assert_eq!(contents(&job.out()), std::slice::from_ref(&other));
    assert_eq!(fs::read(other).unwrap(), b"untouched");
    assert_eq!(fs::metadata(source).unwrap().len(), 90_000);
    assert!(contents(&lists).is_empty());
}

#[test]
fn inaccessible_local_records_never_fall_back_to_the_mount() {
    let job = Copying::new("cloud_no_profile");
    let source = job.source("photo.jpg", 90_000);
    let blocked = job.root.join("blocked");
    fs::write(&blocked, b"unrelated").unwrap();
    test_faults::lists_under(&job.out(), &blocked);
    let result = job.copy(&[&source], policy(&job.out())).0.unwrap_err();
    assert!(result.message.contains("local transfer list"), "{result:?}");
    assert_eq!(fs::read(&blocked).unwrap(), b"unrelated");
    assert!(contents(&job.out()).is_empty());
    assert_eq!(fs::metadata(source).unwrap().len(), 90_000);
}

#[test]
fn interrupted_cloud_copy_keeps_local_evidence_without_replaying_or_cleaning_by_name() {
    const ROOT: &str = "SUMAFILE_TEST_CLOUD_INTERRUPTION";
    if let Some(root) = std::env::var_os(ROOT) {
        let root = PathBuf::from(root);
        assert_eq!(root.parent(), Some(std::env::temp_dir().as_path()));
        assert!(root
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("sumafile_kept_cloud_stop_"));
        let out = root.join("out");
        test_faults::lists_under(&out, &root.join("lists"));
        test_faults::before_naming_under(&out, |_| std::process::exit(73));
        let _ = bench::transfer(
            "copy",
            vec![root.join("src/photo.jpg")],
            &out,
            "error",
            policy(&out),
        );
        panic!("The worker never reached publication");
    }
    let job = Copying::new("cloud_stop");
    let source = job.source("photo.jpg", 90_000);
    let child = std::process::Command::new(std::env::current_exe().unwrap())
        .args(["--exact", "progress::cloud::local_tests::interrupted_cloud_copy_keeps_local_evidence_without_replaying_or_cleaning_by_name", "--nocapture"])
        .env(ROOT, &job.root)
        .output().unwrap();
    assert_eq!(
        child.status.code(),
        Some(73),
        "{}",
        String::from_utf8_lossy(&child.stderr)
    );
    let lists = job.root.join("lists");
    let local = receipt_folder(&lists);
    let evidence = contents(&local);
    assert_eq!(evidence.len(), 1);
    let receipt = fs::read(&evidence[0]).unwrap();
    let artifacts = contents(&job.out());
    assert_eq!(artifacts.len(), 1);
    assert_eq!(artifacts[0].extension().unwrap(), "sumafile-partial");
    assert_eq!(fs::read(&artifacts[0]).unwrap(), fs::read(&source).unwrap());
    let original = fs::read(&source).unwrap();
    fs::write(&artifacts[0], b"another file behind the same mount").unwrap();
    let report = recover_interrupted(&lists);
    assert_eq!(report.review_required, 1, "{report:?}");
    assert_eq!(report.kept, [local]);
    assert!(report.resumable.is_empty() && report.removed.is_empty());
    assert!(recover_interrupted(&lists).is_empty());
    assert_eq!(fs::read(&evidence[0]).unwrap(), receipt);
    assert_eq!(fs::read(source).unwrap(), original);
    assert_eq!(
        fs::read(&artifacts[0]).unwrap(),
        b"another file behind the same mount"
    );
    assert!(!job.there("photo.jpg").exists());
}
