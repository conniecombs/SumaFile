use super::*;

const ID: &str = "1234567890abcdef1234567890abcdef";

fn with_data(run: impl FnOnce(&Path)) {
    let mut nonce = [0; 12];
    getrandom::fill(&mut nonce).unwrap();
    let data = std::env::temp_dir().join(format!("SumaFile queue {}", hex_encode(nonce)));
    fs::create_dir(&data).unwrap();
    run(&data);
    fs::remove_dir_all(data).unwrap();
}

#[test]
fn matches_the_desktop_with_and_without_an_archive_and_rejects_drift() {
    with_data(|data| {
        assert_eq!(
            digest(data).unwrap(),
            "f5fc769ef4e86928a472f65adcb8539e89fe2963be6c7b3eca32a909d1ba57ba"
        );
        let profile = data.join("background-v1/profile");
        let background = profile.join("transfer-queue");
        let queue = data.join("transfer-queue");
        fs::create_dir_all(&background).unwrap();
        fs::create_dir(&queue).unwrap();
        for path in [
            queue.join(format!("{ID}.queue")),
            background.join("copy-index.db"),
            background.join(format!("{ID}.queue")),
            profile.join(format!("legacy-{ID}.saved")),
            profile.join("copy-history.db"),
        ] {
            fs::write(path, b"fixture").unwrap();
        }
        let snapshot = CheckedTransfers {
            root: data.to_owned(),
            expected: "804c24729f7d4dea556b6a99d7a3591eb5b4705b8f4c5b565d1e7f96e6a79d5c",
        };
        snapshot.recheck().unwrap();
        fs::write(profile.join("unrelated"), b"ignored").unwrap();
        snapshot.recheck().unwrap();
        fs::write(profile.join("copy-history.db"), b"changed").unwrap();
        assert_eq!(snapshot.recheck().unwrap_err(), CHANGED);
        fs::write(profile.join("copy-history.db-journal"), b"").unwrap();
        assert_eq!(snapshot.recheck().unwrap_err(), UNAVAILABLE);
    });
}

#[test]
fn missing_or_malformed_inventory_is_not_an_empty_queue() {
    for invalid in [None, Some(""), Some(&"A".repeat(64)), Some(&"a".repeat(63))] {
        assert!(CheckedTransfers::confirm(invalid).is_err());
    }
    with_data(|data| {
        let queue = data.join("transfer-queue");
        fs::create_dir(&queue).unwrap();
        fs::write(queue.join("unfinished.queue-journal"), b"").unwrap();
        assert!(digest(data).is_err());
    });
}

#[cfg(windows)]
#[test]
fn cannot_substitute_a_link_or_read_through_a_writer() {
    with_data(|data| {
        let queue = data.join("transfer-queue");
        fs::create_dir(&queue).unwrap();
        let path = queue.join(format!("{ID}.queue"));
        let file = fs::File::create_new(&path).unwrap();
        assert!(digest(data).is_err());
        drop(file);
        assert!(digest(data).is_ok());
        fs::hard_link(&path, data.join("alias")).unwrap();
        assert!(digest(data).is_err());
    });
}
