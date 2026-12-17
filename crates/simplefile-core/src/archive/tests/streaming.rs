use super::*;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;

#[test]
fn cancelled_stream_never_publishes_a_partial_member() {
    for ext in ["zip", "tar", "tar.gz"] {
        let root = unique_temp_dir(&format!("cancel-stream-{ext}"));
        let archive = root.join(format!("x.{ext}"));
        let out = root.join("out");
        fs::create_dir(&out).unwrap();
        fs::write(out.join("big.bin"), b"keep").unwrap();
        let bytes = vec![19; 2 * 1024 * 1024];
        let entries = [("big.bin", bytes.as_slice())];
        match ext {
            "zip" => write_test_zip(&archive, &entries),
            "tar" => write_test_tar(&archive, &entries),
            _ => write_test_tar_gz(&archive, &entries),
        }
        let flag = AtomicBool::new(false);
        let seen = Mutex::new(vec![]);
        let ctx = EngineContext {
            operation_id: Some("cancel-stream"),
            cancel: &flag,
            progress: &|p| {
                seen.lock().unwrap().push(p);
                flag.store(true, Ordering::SeqCst);
            },
        };
        let error = extract_archive_with(
            archive.to_string_lossy().into_owned(),
            out.to_string_lossy().into_owned(),
            &ctx,
        )
        .expect_err("cancel during first entry");
        assert_eq!(error, CANCELLED_MESSAGE, "{ext}");
        let seen = seen.into_inner().unwrap();
        assert_eq!(seen.len(), 1);
        assert!(seen[0].current > 0 && seen[0].current < bytes.len() as u64);
        assert_eq!(seen[0].total, bytes.len() as u64);
        assert_eq!(entry_names(&out), ["big.bin"]);
        assert_eq!(fs::read(out.join("big.bin")).unwrap(), b"keep");
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn competing_file_at_publish_time_is_preserved_without_fallback() {
    let root = unique_temp_dir("competing-output");
    let archive = root.join("x.zip");
    write_test_zip(&archive, &[("new.txt", b"archive")]);
    let out = root.join("out");
    let flag = AtomicBool::new(false);
    let ctx = EngineContext {
        operation_id: Some("collision"),
        cancel: &flag,
        progress: &|_| {
            let mut file = fs::File::create_new(out.join("new.txt")).unwrap();
            file.write_all(b"mine").unwrap();
        },
    };
    extract_archive_with(
        archive.to_string_lossy().into_owned(),
        out.to_string_lossy().into_owned(),
        &ctx,
    )
    .expect_err("the final name was taken");
    assert_eq!(fs::read(out.join("new.txt")).unwrap(), b"mine");
    assert_eq!(entry_names(&out), ["new.txt"]);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn crc_failure_removes_the_staged_member_and_keeps_previous_members() {
    let root = unique_temp_dir("stream-crc");
    let archive = root.join("x.zip");
    let out = root.join("out");
    let bad = b"abcdefg123456";
    write_test_zip(&archive, &[("good.txt", b"one"), ("bad.txt", bad)]);
    let mut zip = fs::read(&archive).unwrap();
    let i = zip.windows(bad.len()).position(|w| w == bad).unwrap();
    zip[i] ^= 1;
    fs::write(&archive, zip).unwrap();
    extract_archive_with(
        archive.to_string_lossy().into_owned(),
        out.to_string_lossy().into_owned(),
        &EngineContext::untracked(),
    )
    .expect_err("a corrupt entry must be detected");
    assert_eq!(fs::read(out.join("good.txt")).unwrap(), b"one");
    assert_eq!(entry_names(&out), ["good.txt"]);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn clock_separators_map_without_admitting_a_drive_stream_or_traversal() {
    assert_eq!(
        planned(
            &[("sub/12:30:57.txt", false), ("sub/12_30_57.txt", false)],
            EntryNames::WindowsSafe
        )
        .unwrap(),
        ["sub/12_30_57 (1).txt", "sub/12_30_57.txt"]
    );
    for bad in [
        "C:12.txt",
        "c:/clock",
        "a.txt:Zone.Identifier",
        "segment:12",
        "12:notes",
        "12:34:ads",
        "../12:34",
    ] {
        assert!(
            planned(&[(bad, false)], EntryNames::WindowsSafe).is_err(),
            "{bad}"
        );
    }
    assert!(planned(&[("12:30", false)], EntryNames::Exact).is_err());
}

#[test]
fn review_and_written_names_match_across_zip_tar_and_rar() {
    for ext in ["zip", "tar", "tar.gz", "rar"] {
        let root = unique_temp_dir(&format!("review-{ext}"));
        let archive = root.join(format!("x.{ext}"));
        let out = root.join("out");
        let entries = [
            ("logs/12:30.txt", &b"clock"[..]),
            ("logs/12_30.txt", &b"original"[..]),
        ];
        match ext {
            "zip" => write_test_zip(&archive, &entries),
            "tar" => write_test_tar(&archive, &entries),
            "tar.gz" => write_test_tar_gz(&archive, &entries),
            _ => write_test_rar(
                &archive,
                &[
                    ("logs/12?30.txt", Some(b"clock")),
                    ("logs/12_30.txt", Some(b"original")),
                ],
            ),
        }
        let info = list_archive(archive.to_string_lossy().into_owned()).unwrap();
        assert!(info.blocked_reason.is_none(), "{info:?}");
        assert_eq!(info.total_size, 13);
        assert_eq!(info.entries.len(), 1, "{ext} {info:?}");
        assert_eq!(info.unsafe_entries.len(), 1);
        assert_eq!(
            info.unsafe_entries[0].replace('\\', "/"),
            if ext == "rar" {
                "logs/12?30.txt"
            } else {
                "logs/12:30.txt"
            }
        );
        assert_eq!(info.renamed_entries.len(), 1);
        let mapped = &info.renamed_entries[0];
        assert_eq!(mapped.output, "logs/12_30 (1).txt");
        assert_eq!(mapped.size, 5);
        extract_archive_with(
            info.path,
            out.to_string_lossy().into_owned(),
            &EngineContext::untracked(),
        )
        .unwrap();
        assert_eq!(fs::read(out.join(&mapped.output)).unwrap(), b"clock");
        assert_eq!(fs::read(out.join("logs/12_30.txt")).unwrap(), b"original");
        fs::remove_dir_all(root).unwrap();
    }
}

#[test]
fn gnu_tar_root_marker_is_harmless_but_links_are_explicitly_skipped() {
    let root = unique_temp_dir("tar-dot-root");
    let archive = root.join("x.tar");
    let out = root.join("out");
    let file = fs::File::create(&archive).unwrap();
    let mut builder = tar::Builder::new(file);
    for (name, kind, data) in [
        ("./", tar::EntryType::Directory, &b""[..]),
        ("./example.txt", tar::EntryType::Regular, &b"text"[..]),
        ("./link.txt", tar::EntryType::Symlink, &b""[..]),
    ] {
        let mut h = tar::Header::new_gnu();
        h.set_entry_type(kind);
        h.set_mode(0o755);
        h.set_size(data.len() as u64);
        if kind.is_symlink() {
            h.set_link_name("example.txt").unwrap();
        }
        h.as_mut_bytes()[..name.len()].copy_from_slice(name.as_bytes());
        h.set_cksum();
        builder.append(&h, data).unwrap();
    }
    builder.finish().unwrap();
    drop(builder);
    let info = list_archive(archive.to_string_lossy().into_owned()).unwrap();
    assert_eq!(info.entries.len(), 1);
    assert!(info.unsafe_entries.is_empty());
    assert!(info.blocked_reason.is_none());
    assert_eq!(info.skipped_entries.len(), 1);
    assert!(info.skipped_entries[0].ends_with("link.txt"));
    extract_archive_with(
        info.path,
        out.to_string_lossy().into_owned(),
        &EngineContext::untracked(),
    )
    .unwrap();
    assert_eq!(entry_names(&out), ["example.txt"]);
    for name in [".", "./", ".\\", "././/"] {
        assert!(super::super::path::tar_root_marker(name, true));
        assert!(!super::super::path::tar_root_marker(name, false));
    }
    for name in ["..", "./..", "/.", "c:", ""] {
        assert!(!super::super::path::tar_root_marker(name, true));
    }
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn refusal_is_visible_in_the_review_even_with_safe_siblings() {
    let root = unique_temp_dir("review-blocked");
    for (name, unsafe_member, reason) in [
        ("invalid.zip", "foo:bar.txt", "unsafe"),
        ("encrypted.zip", "private.txt", "password"),
    ] {
        let path = root.join(name);
        write_test_zip(&path, &[("ok.txt", b"ok"), (unsafe_member, b"not ok")]);
        if name == "encrypted.zip" {
            mark_zip_entry_encrypted(&path, unsafe_member);
        }
        let info = list_archive(path.to_string_lossy().into_owned()).unwrap();
        assert!(
            info.blocked_reason
                .as_deref()
                .is_some_and(|r| r.contains(reason)),
            "{info:?}"
        );
        assert!(info.renamed_entries.is_empty());
        assert_eq!(info.entries[0].path, "ok.txt");
    }
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn create_can_stop_mid_file_and_leaves_no_temporary_archive() {
    let root = unique_temp_dir("cancel-pack");
    let input = root.join("notes");
    fs::create_dir(&input).unwrap();
    fs::write(input.join("big.bin"), vec![19; 2 * 1024 * 1024]).unwrap();
    for ext in ["zip", "tar", "tar.gz"] {
        let cancel = AtomicBool::new(false);
        let ctx = EngineContext {
            operation_id: Some("cancel-pack"),
            cancel: &cancel,
            progress: &|p| {
                assert_eq!(p.total, 2 * 1024 * 1024);
                if p.current > 0 {
                    assert!(p.current < p.total);
                    assert!(p.current_item.as_deref().unwrap().ends_with("big.bin"));
                    cancel.store(true, Ordering::SeqCst);
                }
            },
        };
        let error = create_archive_with(
            vec![text(&input)],
            text(&root.join(format!("x.{ext}"))),
            ext.to_string(),
            &ctx,
        )
        .expect_err("cancel during compression");
        assert_eq!(error, CANCELLED_MESSAGE, "{ext}");
        assert_eq!(entry_names(&root), ["notes"]);
    }
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn create_presets_round_trip_and_progress_is_monotone() {
    let root = unique_temp_dir("pack-presets");
    let input = root.join("notes");
    fs::create_dir_all(input.join("nested")).unwrap();
    let payload = vec![37u8; 514 * 1024];
    fs::write(input.join("nested/one.bin"), &payload).unwrap();
    fs::write(input.join("two.txt"), b"ok").unwrap();
    fs::write(input.join("empty.txt"), b"").unwrap();
    for (ext, mode) in [
        ("zip", "store"),
        ("zip", "fast"),
        ("zip", "balanced"),
        ("zip", "small"),
        ("tar", "balanced"),
        ("tar.gz", "fast"),
        ("tar.gz", "small"),
    ] {
        let archive = root.join(format!("{mode}.{ext}"));
        let out = root.join(format!("out-{mode}-{ext}"));
        let cancel = AtomicBool::new(false);
        let events = Mutex::new(Vec::new());
        let ctx = EngineContext {
            operation_id: Some("pack"),
            cancel: &cancel,
            progress: &|p| events.lock().unwrap().push(p),
        };
        create_archive_with_options(
            vec![text(&input)],
            text(&archive),
            ext.into(),
            Some(mode),
            &ctx,
        )
        .unwrap();
        let seen = events.into_inner().unwrap();
        let expected = payload.len() as u64 + 2;
        assert!(seen.windows(2).all(|w| w[0].current <= w[1].current));
        assert!(seen.iter().all(|p| p.total == expected));
        assert_eq!(seen.last().unwrap().current, expected);
        if mode == "store" {
            assert!(fs::metadata(&archive).unwrap().len() > expected);
        } else if ext != "tar" {
            assert!(fs::metadata(&archive).unwrap().len() < expected / 10);
        }
        extract_archive_with(text(&archive), text(&out), &EngineContext::untracked()).unwrap();
        assert_eq!(fs::read(out.join("notes/nested/one.bin")).unwrap(), payload);
        assert_eq!(fs::read(out.join("notes/two.txt")).unwrap(), b"ok");
        assert_eq!(fs::metadata(out.join("notes/empty.txt")).unwrap().len(), 0);
    }
    for (ext, mode) in [("tar.gz", "store"), ("zip", "typo"), ("tar", "small")] {
        let path = root.join(format!("bad.{ext}"));
        assert!(create_archive_with_options(
            vec![text(&input)],
            text(&path),
            ext.into(),
            Some(mode),
            &EngineContext::untracked()
        )
        .is_err());
        assert!(!path.exists());
    }
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn packing_a_selected_junction_never_silently_copies_its_target() {
    let root = unique_temp_dir("pack-junction");
    let target = root.join("target");
    let link = root.join("shortcut");
    fs::create_dir(&target).unwrap();
    fs::write(target.join("private.txt"), b"data").unwrap();
    folder_link(&link, &target);
    for ext in ["zip", "tar", "tar.gz"] {
        let output = root.join(format!("new.{ext}"));
        let error = create_archive(vec![text(&link)], text(&output), ext.to_string())
            .expect_err("refuse a link");
        assert!(error.contains("link"), "{error}");
        assert!(!output.exists());
    }
    fs::remove_dir_all(root).unwrap();
}
