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
}
