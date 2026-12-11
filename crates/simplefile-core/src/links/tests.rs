use super::*;
use std::path::{Path, PathBuf};

#[test]
fn every_tag_and_target_gives_its_kind() {
    let folder = Path::new(r"C:\data");
    let volume = Path::new(r"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\");
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_SYMLINK, false, Some(folder)),
        Some(LinkKind::SymbolicFile)
    );
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_SYMLINK, true, Some(folder)),
        Some(LinkKind::SymbolicFolder)
    );
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_SYMLINK, true, None),
        Some(LinkKind::SymbolicFolder)
    );
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_MOUNT_POINT, true, Some(folder)),
        Some(LinkKind::Junction)
    );
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_MOUNT_POINT, true, Some(volume)),
        Some(LinkKind::MountPoint)
    );
    assert_eq!(
        link_kind_from(
            IO_REPARSE_TAG_MOUNT_POINT,
            true,
            Some(Path::new(
                r"\??\Volume{0b1c2d3e-0000-0000-0000-100000000000}\"
            ))
        ),
        Some(LinkKind::MountPoint)
    );
    assert_eq!(
        link_kind_from(IO_REPARSE_TAG_MOUNT_POINT, true, None),
        Some(LinkKind::Junction)
    );
    // A cloud placeholder or a dedup stub is a reparse point, not a link.
    assert_eq!(link_kind_from(0x9000_001A, false, None), None);
    assert_eq!(link_kind_from(0x8000_0013, false, Some(folder)), None);
}

#[test]
fn wire_names_are_the_specs() {
    let kinds = [
        (LinkKind::SymbolicFile, "symbolic-file"),
        (LinkKind::SymbolicFolder, "symbolic-folder"),
        (LinkKind::Junction, "junction"),
        (LinkKind::MountPoint, "mount-point"),
    ];
    for (kind, wire) in kinds {
        assert_eq!(kind.as_wire(), wire);
        assert_eq!(LinkKind::from_wire(wire), Some(kind));
    }
    assert_eq!(LinkKind::from_wire("hard"), None);
    assert_eq!(LinkState::Ok.as_wire(), "ok");
    assert_eq!(LinkState::Broken.as_wire(), "broken");
    assert_eq!(LinkState::NotChecked.as_wire(), "not-checked");
}

#[test]
fn plain_target_drops_the_verbatim_prefix_but_keeps_unc() {
    let cases = [
        (r"\\?\C:\x", r"C:\x"),
        (r"\??\C:\x", r"C:\x"),
        (r"\\?\UNC\srv\s\x", r"\\srv\s\x"),
        (r"\??\UNC\srv\s\x", r"\\srv\s\x"),
        (r"C:\x", r"C:\x"),
        (r"..\data", r"..\data"),
        (
            r"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\",
            r"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\",
        ),
        (
            r"\??\Volume{0b1c2d3e-0000-0000-0000-100000000000}\",
            r"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\",
        ),
    ];
    for (written, plain) in cases {
        assert_eq!(
            plain_target(Path::new(written)),
            PathBuf::from(plain),
            "{written}"
        );
    }
}

#[test]
fn relative_targets_resolve_from_the_link_folder() {
    let cases = [
        (r"C:\a\link", r"..\data", r"C:\data"),
        (r"C:\a\link", r"data", r"C:\a\data"),
        (r"C:\a\link", r".\b\..\data", r"C:\a\data"),
        (r"C:\a\b\link", r"..\..\..\data", r"C:\data"),
        (r"C:\a\link", r"D:\elsewhere", r"D:\elsewhere"),
        (r"C:\a\link", r"\\?\C:\x", r"C:\x"),
        (r"\\srv\share\a\link", r"..\data", r"\\srv\share\data"),
        (r"\\srv\share\link", r"..\..\data", r"\\srv\share\data"),
    ];
    for (link, target, resolved) in cases {
        assert_eq!(
            resolve_target(Path::new(link), Path::new(target)),
            PathBuf::from(resolved),
            "{link} + {target}"
        );
    }
}

#[test]
fn a_link_in_a_network_folder_is_not_checked() {
    let mut drives = DriveLooks::assuming(true);
    assert_eq!(
        link_state_of(
            Path::new(r"\\srv\share\link"),
            Path::new(r"C:\Windows"),
            true,
            &mut drives
        ),
        LinkState::NotChecked
    );
    assert_eq!(drives.looks(), 0, "no drive is asked about");
}

#[test]
fn a_target_off_the_local_fixed_drives_is_not_checked() {
    let mut drives = DriveLooks::assuming(false);
    assert_eq!(
        link_state_of(
            Path::new(r"C:\a\link"),
            Path::new(r"E:\data"),
            false,
            &mut drives
        ),
        LinkState::NotChecked
    );
}

#[test]
fn a_local_target_that_exists_is_ok_and_one_that_does_not_is_broken() {
    let root = std::env::temp_dir().join(format!(
        "sumafile-links-state-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(root.join("data")).unwrap();
    let link = root.join("link");
    let mut drives = DriveLooks::assuming(true);
    assert_eq!(
        link_state_of(&link, &root.join("data"), false, &mut drives),
        LinkState::Ok
    );
    assert_eq!(
        link_state_of(&link, &root.join("gone"), false, &mut drives),
        LinkState::Broken
    );
    let _ = std::fs::remove_dir_all(&root);
}

#[test]
fn one_look_per_drive_in_a_listing() {
    let mut drives = DriveLooks::assuming(true);
    for name in ["a", "b", "c"] {
        drives.local_fixed(&Path::new(r"C:\x").join(name));
    }
    drives.local_fixed(Path::new(r"d:\y"));
    drives.local_fixed(Path::new(r"\\?\D:\z"));
    assert_eq!(drives.looks(), 2);
    assert!(!drives.local_fixed(Path::new(r"\\srv\share\x")));
    assert!(!drives.local_fixed(Path::new(
        r"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\x"
    )));
    assert_eq!(
        drives.looks(),
        2,
        "a share or a volume name is never looked up"
    );
}

/// A link in a network folder that points to `C:\...` points to the
/// server's drive: Properties does not look it up on this PC (review).
#[test]
fn properties_do_not_look_at_this_pcs_drive_for_a_link_in_a_network_folder() {
    let looked = std::cell::Cell::new(false);
    let exists = |_: &Path| {
        looked.set(true);
        true
    };
    assert_eq!(
        properties_state(Path::new(r"C:\Windows"), true, exists),
        LinkState::NotChecked
    );
    assert!(!looked.get(), "nothing on this PC is looked at");
    // A share target from a network folder, and any target from a local
    // folder, is looked at: Properties asks about one item.
    assert_eq!(
        properties_state(Path::new(r"\\srv\share\data"), true, |_| true),
        LinkState::Ok
    );
    assert_eq!(
        properties_state(Path::new(r"C:\Windows"), false, |_| false),
        LinkState::Broken
    );
}

#[test]
fn link_info_of_a_plain_file_has_no_link_fields() {
    let root = std::env::temp_dir().join(format!(
        "sumafile-links-info-plain-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("plain.txt"), b"x").unwrap();
    let info = link_info(&root.join("plain.txt"));
    let folder = link_info(&root);
    let missing = link_info(&root.join("missing.txt"));
    let _ = std::fs::remove_dir_all(&root);
    assert_eq!(
        (info.kind, info.target, info.resolved_target, info.state),
        (None, None, None, None)
    );
    assert_eq!(
        folder,
        crate::models::LinkInfo::default(),
        "a folder has nothing to say"
    );
    assert_eq!(missing, crate::models::LinkInfo::default());
    let json = serde_json::to_string(&crate::models::LinkInfo::default()).unwrap();
    assert_eq!(json, "{}", "nothing known, nothing sent");
}

#[cfg(windows)]
mod on_windows {
    use super::super::*;
    use std::path::{Path, PathBuf};

    fn scratch(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-links-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn mklink_junction(link: &Path, target: &Path) {
        let out = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .output()
            .expect("run mklink");
        assert!(
            out.status.success(),
            "{}",
            String::from_utf8_lossy(&out.stderr)
        );
    }

    fn symlink_unavailable(error: &std::io::Error) -> bool {
        error.kind() == std::io::ErrorKind::PermissionDenied || error.raw_os_error() == Some(1314)
    }

    #[test]
    fn a_junction_is_seen_as_a_junction_with_its_folder_flag() {
        let dir = scratch("junction-kind");
        std::fs::create_dir_all(dir.join("target")).unwrap();
        mklink_junction(&dir.join("link"), &dir.join("target"));
        assert_eq!(
            reparse_tag_of(&dir.join("link")),
            Some((IO_REPARSE_TAG_MOUNT_POINT, true))
        );
        assert_eq!(link_kind_of(&dir.join("link")), Some(LinkKind::Junction));
        assert_eq!(reparse_tag_of(&dir.join("target")), None);
        assert_eq!(link_kind_of(&dir.join("target")), None);
        std::fs::remove_dir(dir.join("link")).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_junction_whose_folder_is_gone_is_broken() {
        let dir = scratch("junction-broken");
        std::fs::create_dir_all(dir.join("target")).unwrap();
        let link = dir.join("link");
        mklink_junction(&link, &dir.join("target"));
        let written = std::fs::read_link(&link).unwrap();
        let mut drives = DriveLooks::new();
        assert_eq!(
            link_state_of(&link, &written, false, &mut drives),
            LinkState::Ok
        );
        std::fs::remove_dir(dir.join("target")).unwrap();
        assert_eq!(
            link_state_of(&link, &written, false, &mut drives),
            LinkState::Broken
        );
        std::fs::remove_dir(&link).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_symbolic_file_link_is_seen() {
        let dir = scratch("symbolic-kind");
        std::fs::write(dir.join("file.txt"), b"x").unwrap();
        let link = dir.join("link.txt");
        match std::os::windows::fs::symlink_file(dir.join("file.txt"), &link) {
            Ok(()) => {}
            Err(error) if symlink_unavailable(&error) => {
                let _ = std::fs::remove_dir_all(&dir);
                return;
            }
            Err(error) => panic!("symlink_file: {error}"),
        }
        assert_eq!(link_kind_of(&link), Some(LinkKind::SymbolicFile));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_file_with_two_names_counts_two_and_lists_the_other() {
        let dir = scratch("names");
        std::fs::write(dir.join("a.txt"), b"x").unwrap();
        assert_eq!(link_names(&dir.join("a.txt")).count, Some(1));
        std::fs::hard_link(dir.join("a.txt"), dir.join("b.txt")).unwrap();
        let names = link_names(&dir.join("a.txt"));
        assert_eq!(names.count, Some(2));
        let others = names
            .others
            .expect("names on a local NTFS drive are listed");
        assert_eq!(others.len(), 1, "{others:?}");
        let other = others[0].to_ascii_lowercase();
        assert!(other.ends_with("\\b.txt"), "{other}");
        assert!(Path::new(&others[0]).exists(), "{other} is a full path");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn link_info_names_a_junctions_kind_and_target() {
        let dir = scratch("info-junction");
        std::fs::create_dir_all(dir.join("target")).unwrap();
        let link = dir.join("link");
        mklink_junction(&link, &dir.join("target"));
        let ok = link_info(&link);
        std::fs::remove_dir(dir.join("target")).unwrap();
        let broken = link_info(&link);
        std::fs::remove_dir(&link).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(ok.kind.as_deref(), Some("junction"));
        assert_eq!(ok.state.as_deref(), Some("ok"));
        assert_eq!(
            ok.resolved_target.as_deref().map(PathBuf::from),
            Some(plain_target(&dir.join("target")))
        );
        assert!(ok.target.is_some());
        assert_eq!(ok.name_count, None, "a link's own names are not counted");
        assert_eq!(broken.state.as_deref(), Some("broken"));
    }

    #[test]
    fn link_info_lists_the_other_name_of_a_file() {
        let dir = scratch("info-names");
        std::fs::write(dir.join("a.txt"), b"x").unwrap();
        std::fs::hard_link(dir.join("a.txt"), dir.join("b.txt")).unwrap();
        let info = link_info(&dir.join("a.txt"));
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(info.kind, None);
        assert_eq!(info.name_count, Some(2));
        let others = info.other_names.expect("listed on a local NTFS drive");
        assert_eq!(others.len(), 1);
        assert!(
            others[0].to_ascii_lowercase().ends_with("\\b.txt"),
            "{others:?}"
        );
    }
}
