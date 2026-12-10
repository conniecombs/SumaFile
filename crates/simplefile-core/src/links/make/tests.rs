use super::*;
use std::path::{Path, PathBuf};

fn utf16_bytes(text: &str) -> Vec<u8> {
    text.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

#[test]
fn the_reparse_buffer_has_the_layout_windows_reads() {
    let substitute = r"\??\C:\data";
    let print = r"C:\data";
    let mut expected = Vec::new();
    expected.extend_from_slice(&0xA000_0003u32.to_le_bytes());
    let data_length = 8 + (substitute.len() + 1) * 2 + (print.len() + 1) * 2;
    expected.extend_from_slice(&(data_length as u16).to_le_bytes());
    expected.extend_from_slice(&[0, 0]);
    expected.extend_from_slice(&0u16.to_le_bytes());
    expected.extend_from_slice(&((substitute.len() * 2) as u16).to_le_bytes());
    expected.extend_from_slice(&(((substitute.len() + 1) * 2) as u16).to_le_bytes());
    expected.extend_from_slice(&((print.len() * 2) as u16).to_le_bytes());
    expected.extend_from_slice(&utf16_bytes(substitute));
    expected.extend_from_slice(&[0, 0]);
    expected.extend_from_slice(&utf16_bytes(print));
    expected.extend_from_slice(&[0, 0]);
    assert_eq!(expected.len(), 8 + data_length);

    assert_eq!(
        mount_point_reparse_buffer(Path::new(r"C:\data")).unwrap(),
        expected
    );
    assert_eq!(
        mount_point_reparse_buffer(Path::new(r"\\?\C:\data")).unwrap(),
        expected,
        "a verbatim target gives the same junction"
    );
    assert_eq!(
        mount_point_reparse_buffer(Path::new(r"\??\C:\data")).unwrap(),
        expected
    );
}

#[test]
fn a_relative_junction_target_is_refused() {
    for target in [r"..\data", r"data", r"\data"] {
        let error = mount_point_reparse_buffer(Path::new(target)).unwrap_err();
        assert!(error.contains("full path"), "{target}: {error}");
    }
}

#[test]
fn a_target_too_long_for_a_junction_is_refused() {
    let long = format!(r"C:\{}", "a".repeat(9000));
    let error = mount_point_reparse_buffer(Path::new(&long)).unwrap_err();
    assert!(error.contains("too long"), "{error}");
}

#[test]
fn junctions_are_refused_on_unc_paths() {
    for destination in [r"\\srv\share\x", r"\\?\UNC\srv\share\x", "//srv/share/x"] {
        assert_eq!(
            junction_refusal(Path::new(destination)),
            Some(JUNCTION_ON_A_SHARE),
            "{destination}"
        );
    }
    assert_eq!(junction_refusal(&std::env::temp_dir()), None);
}

#[test]
fn only_1314_asks_for_elevation() {
    let missing_right = std::io::Error::from_raw_os_error(1314);
    let message = symlink_error_message(&missing_right);
    assert_eq!(message, format!("NEEDS_ELEVATION: {DEVELOPER_MODE_HINT}"));
    for other in [
        std::io::Error::from_raw_os_error(5),
        std::io::Error::from(std::io::ErrorKind::PermissionDenied),
        std::io::Error::other("disk full"),
    ] {
        let message = symlink_error_message(&other);
        assert!(!message.starts_with("NEEDS_ELEVATION"), "{message}");
        assert!(
            message.starts_with("The symbolic link could not be made"),
            "{message}"
        );
    }
}

#[test]
fn wire_kinds_round_trip() {
    for (kind, wire) in [
        (NewLink::Hard, "hard"),
        (NewLink::Symbolic, "symbolic"),
        (NewLink::Junction, "junction"),
    ] {
        assert_eq!(NewLink::from_wire(wire), Some(kind));
    }
    assert_eq!(NewLink::from_wire("mount-point"), None);
}

/// A folder with a file `a.txt` and a folder `data`, for create_link.
fn workbench(label: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!(
        "sumafile-links-create-{label}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(dir.join("data")).unwrap();
    std::fs::write(dir.join("a.txt"), b"contents").unwrap();
    dir
}

fn text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

#[test]
fn a_hard_link_is_another_name_of_the_file() {
    let dir = workbench("hard");
    let link = dir.join("b.txt");
    let made = create_link(NewLink::Hard, &text(&dir.join("a.txt")), &text(&link)).unwrap();
    assert_eq!(made, link);
    std::fs::write(&link, b"changed").unwrap();
    let first = std::fs::read(dir.join("a.txt")).unwrap();
    let _ = std::fs::remove_dir_all(&dir);
    assert_eq!(first, b"changed", "both names are the same file");
}

/// An archive file is a file: a link to it, or a link named like one, is
/// not "inside an archive" (review).
#[test]
fn a_link_to_an_archive_file_is_made() {
    let dir = workbench("archive");
    std::fs::write(dir.join("photos.zip"), b"PK\x05\x06").unwrap();
    let hard = create_link(
        NewLink::Hard,
        &text(&dir.join("photos.zip")),
        &text(&dir.join("copy.zip")),
    );
    let symbolic = create_link(
        NewLink::Symbolic,
        &text(&dir.join("photos.zip")),
        &text(&dir.join("link.zip")),
    );
    let _ = std::fs::remove_dir_all(&dir);
    assert!(hard.is_ok(), "{hard:?}");
    assert!(
        symbolic.is_ok()
            || symbolic
                .as_ref()
                .is_err_and(|error| error.starts_with("NEEDS_ELEVATION:")),
        "{symbolic:?}"
    );
}

#[test]
fn a_hard_link_to_a_folder_is_refused() {
    let dir = workbench("hard-folder");
    let error = create_link(
        NewLink::Hard,
        &text(&dir.join("data")),
        &text(&dir.join("x")),
    )
    .unwrap_err();
    let made = std::fs::symlink_metadata(dir.join("x")).is_ok();
    let _ = std::fs::remove_dir_all(&dir);
    assert_eq!(error, "Hard links are for files.");
    assert!(!made);
}

#[test]
fn a_taken_name_is_a_conflict_and_changes_nothing() {
    let dir = workbench("taken");
    std::fs::write(dir.join("b.txt"), b"other").unwrap();
    let error = create_link(
        NewLink::Hard,
        &text(&dir.join("a.txt")),
        &text(&dir.join("b.txt")),
    )
    .unwrap_err();
    let kept = std::fs::read(dir.join("b.txt")).unwrap();
    let _ = std::fs::remove_dir_all(&dir);
    assert!(
        error.starts_with("CONFLICT: destination already exists: "),
        "{error}"
    );
    assert_eq!(kept, b"other");
}

#[test]
fn a_missing_target_is_refused() {
    let dir = workbench("missing");
    let error = create_link(
        NewLink::Symbolic,
        &text(&dir.join("gone.txt")),
        &text(&dir.join("x")),
    )
    .unwrap_err();
    let made = std::fs::symlink_metadata(dir.join("x")).is_ok();
    let _ = std::fs::remove_dir_all(&dir);
    assert!(error.starts_with("The target does not exist: "), "{error}");
    assert!(!made);
}

#[test]
fn a_link_in_a_folder_that_is_not_there_is_refused() {
    let dir = workbench("no-folder");
    let error = create_link(
        NewLink::Hard,
        &text(&dir.join("a.txt")),
        &text(&dir.join("nope").join("b.txt")),
    )
    .unwrap_err();
    let _ = std::fs::remove_dir_all(&dir);
    assert!(error.starts_with("The folder does not exist: "), "{error}");
}

#[test]
fn a_symbolic_link_keeps_its_relative_target() {
    let dir = workbench("symbolic");
    std::fs::create_dir_all(dir.join("sub")).unwrap();
    let link = dir.join("sub").join("to-a.txt");
    let relative = Path::new("..").join("a.txt");
    match create_link(NewLink::Symbolic, &text(&relative), &text(&link)) {
        Ok(_) => {}
        Err(error) if error.starts_with("NEEDS_ELEVATION:") => {
            // No right to make symbolic links here: nothing to check.
            let _ = std::fs::remove_dir_all(&dir);
            return;
        }
        Err(error) => panic!("{error}"),
    }
    let written = std::fs::read_link(&link).unwrap();
    let through = std::fs::read(&link).unwrap();
    let _ = std::fs::remove_file(&link);
    let _ = std::fs::remove_dir_all(&dir);
    assert_eq!(written, relative);
    assert_eq!(through, b"contents");
}

#[cfg(windows)]
mod on_windows {
    use super::super::super::{link_kind_of, plain_target, LinkKind};
    use super::*;

    fn scratch(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-links-make-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(dir.join("data")).unwrap();
        std::fs::write(dir.join("data").join("inside.txt"), b"x").unwrap();
        dir
    }

    #[test]
    fn a_junction_is_made_and_reads_back_its_target() {
        let dir = scratch("made");
        let link = dir.join("link");
        make_junction(&link, &dir.join("data")).unwrap();
        assert_eq!(link_kind_of(&link), Some(LinkKind::Junction));
        assert_eq!(
            plain_target(&std::fs::read_link(&link).unwrap()),
            plain_target(&dir.join("data"))
        );
        assert!(link.join("inside.txt").exists(), "the folder shows through");
        std::fs::remove_dir(&link).unwrap();
        assert!(dir.join("data").join("inside.txt").exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_junction_is_made_from_a_verbatim_target() {
        let dir = scratch("verbatim");
        let link = dir.join("link");
        let verbatim = PathBuf::from(format!(r"\\?\{}", dir.join("data").display()));
        make_junction(&link, &verbatim).unwrap();
        assert_eq!(
            plain_target(&std::fs::read_link(&link).unwrap()),
            plain_target(&dir.join("data"))
        );
        std::fs::remove_dir(&link).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_failed_junction_leaves_no_folder() {
        let dir = scratch("failed");
        let link = dir.join("link");
        fail_next_set();
        assert!(make_junction(&link, &dir.join("data")).is_err());
        assert!(
            std::fs::symlink_metadata(&link).is_err(),
            "the empty folder made for the junction is gone"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_junction_points_to_its_folder() {
        let dir = scratch("create-junction");
        let link = dir.join("link");
        let made = create_link(
            NewLink::Junction,
            &dir.join("data").to_string_lossy(),
            &link.to_string_lossy(),
        )
        .unwrap();
        assert_eq!(made, link);
        assert_eq!(link_kind_of(&link), Some(LinkKind::Junction));
        assert!(link.join("inside.txt").exists());
        std::fs::remove_dir(&link).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_junction_to_a_file_is_refused() {
        let dir = scratch("create-junction-file");
        let error = create_link(
            NewLink::Junction,
            &dir.join("data").join("inside.txt").to_string_lossy(),
            &dir.join("link").to_string_lossy(),
        )
        .unwrap_err();
        let made = std::fs::symlink_metadata(dir.join("link")).is_ok();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(error, "Junctions are for folders.");
        assert!(!made);
    }

    #[test]
    fn a_relative_junction_target_is_refused_by_create_link() {
        let dir = scratch("create-junction-relative");
        let error = create_link(
            NewLink::Junction,
            "data",
            &dir.join("link").to_string_lossy(),
        )
        .unwrap_err();
        let made = std::fs::symlink_metadata(dir.join("link")).is_ok();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(error, "A junction needs the full path of its folder.");
        assert!(!made);
    }
}
