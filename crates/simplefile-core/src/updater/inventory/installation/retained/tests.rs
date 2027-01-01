//! Exercise the gap between read admission and exclusive write access.
use super::*;

fn with_folder(run: impl FnOnce(&Path)) {
    let mut nonce = [0; 16];
    getrandom::fill(&mut nonce).unwrap();
    let root = std::env::temp_dir().join(format!("sf-retain-{}", crate::utils::hex_encode(nonce)));
    fs::create_dir(&root).unwrap();
    run(&root);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn rollback_clears_only_the_verified_empty_marker() {
    with_folder(|root| {
        let marker = root.join(PENDING);
        fs::create_dir(&marker).unwrap();
        let complete = |pin: &Path| {
            Installation {
                ancestors: files::hold_root(root).unwrap(),
                pins: crate::updater::inventory::Pinned {
                    root,
                    dirs: [(marker.clone(), files::hold_folder(pin).unwrap())].into(),
                    files: Default::default(),
                },
                manifest: Vec::new(),
                choices: [false; 6],
                uninstaller: [0; 32],
            }
            .complete_rollback()
        };

        // An empty directory at the right path must still have the pinned ID.
        assert!(complete(root).is_err());
        assert!(marker.is_dir());
        let blocker = files::hold_folder(&marker).unwrap();
        assert!(complete(&marker).is_err());
        drop(blocker);
        let child = marker.join("unexpected");
        fs::write(&child, b"keep").unwrap();
        assert!(complete(&marker).is_err());
        assert_eq!(fs::read(&child).unwrap(), b"keep");
        fs::remove_file(child).unwrap();
        complete(&marker).unwrap();
        assert!(!marker.exists());
    });
}

#[test]
fn acquiring_a_writer_requires_both_identity_and_content() {
    with_folder(|root| {
        let path = root.join("installed.dll");
        let other = root.join("replacement.dll");
        fs::write(&path, b"candidate").unwrap();
        fs::write(&other, b"candidate").unwrap();
        let pin = files::open_plain(&path).unwrap();
        let expected = digest(&pin).unwrap();
        assert!(open_writer(&other, pin, expected).is_err());

        // Overwrite in place, leaving the file identity intact.
        fs::write(&path, b"tampering").unwrap();
        let pin = files::open_plain(&path).unwrap();
        assert!(open_writer(&path, pin, expected).is_err());
        assert_eq!(fs::read(&path).unwrap(), b"tampering");
        assert_eq!(fs::read(&other).unwrap(), b"candidate");
    });
}

#[test]
fn a_locked_or_linked_target_is_never_truncated() {
    with_folder(|root| {
        let path = root.join("installed.dll");
        fs::write(&path, b"candidate").unwrap();
        let lock = files::open_plain(&path).unwrap();
        let expected = digest(&lock).unwrap();
        let pin = files::open_plain(&path).unwrap();
        assert!(open_writer(&path, pin, expected).is_err());
        drop(lock);

        // A new hard link must disqualify the same, byte-identical file.
        let other = root.join("user-file");
        fs::hard_link(&path, &other).unwrap();
        let pin = File::open(&path).unwrap();
        assert!(open_writer(&path, pin, expected).is_err());
        assert_eq!(fs::read(&other).unwrap(), b"candidate");
    });
}

#[test]
fn copying_from_a_verified_pin_rewinds_both_handles_and_sets_exact_length() {
    with_folder(|root| {
        let path = root.join("installed.dll");
        let old = root.join("previous.dll");
        fs::write(&path, b"candidate").unwrap();
        fs::write(&old, b"old").unwrap();
        let source = files::open_plain(&old).unwrap();
        let pin = files::open_plain(&path).unwrap();
        let expected = digest(&pin).unwrap();
        let mut writer = open_writer(&path, pin, expected).unwrap();
        assert_eq!(writer.metadata().unwrap().len(), 9);
        digest(&source).unwrap();
        copy_contents(&source, &mut writer).unwrap();
        drop(writer);
        assert_eq!(fs::read(&path).unwrap(), b"old");
    });
}
