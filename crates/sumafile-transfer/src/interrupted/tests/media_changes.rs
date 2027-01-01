//! Startup must establish media identity before consulting any saved path.
use super::*;

#[test]
fn a_changed_volume_blocks_cleanup_and_reuse_until_the_original_returns() {
    let root = root("volume_changed");
    let folder = root.join("output");
    fs::create_dir(&folder).unwrap();
    let task = crate::ids::generate_transfer_operation_id();
    let partial = abandoned_partial(&folder, "payload", &task);
    // The VHD suite deliberately writes via a volume GUID. A GUID alone
    // has no reusable letter to bind, so include a drive-qualified source
    // in that case. Only its drive identity is read. All writes stay in root.
    let path = if cfg!(windows) && root.to_string_lossy().starts_with(r"\\?\Volume{") {
        let source = std::env::current_exe().unwrap();
        dead_list_of(&root, &task, TaskKind::Copy, &root, &[&source], &[&folder])
    } else {
        dead_list(&root, &task, TaskKind::Copy, &[&folder])
    };
    let original = fs::read_to_string(&path).unwrap();
    let (first, body) = original.split_once('\n').unwrap();
    let mut first: serde_json::Value = serde_json::from_str(first).unwrap();
    #[cfg(windows)]
    {
        assert_eq!(first["version"], 3);
        let entries = first["volumes"].as_object_mut().unwrap();
        assert_eq!(entries.len(), 1);
        *entries.values_mut().next().unwrap() = serde_json::json!({"Local": "other"});
    }
    #[cfg(not(windows))]
    {
        first["version"] = 3.into();
        first["volumes"] = serde_json::json!({"X": "Unverified"});
    }
    fs::write(&path, format!("{first}\n{body}")).unwrap();
    let recover = || {
        recover_with(&lists(&root), SystemTime::now(), &|_| {
            panic!("a different volume must never be scanned")
        })
    };
    assert_eq!(
        recover(),
        Report {
            unreachable: vec![root.clone()],
            ..Report::default()
        }
    );
    let saved = fs::read(&path).unwrap();
    assert!(recover().is_empty());
    let result = crate::open_list::try_start_in(
        Some(&lists(&root)),
        &task,
        TaskKind::Copy,
        &root,
        &Origin::default(),
    );
    assert!(result.is_err());
    assert_eq!(fs::read(&path).unwrap(), saved);
    assert_eq!(fs::read(&partial).unwrap(), b"half");

    fs::write(&path, original).unwrap();
    assert_eq!(recover_interrupted(&lists(&root)).removed, [partial]);
    assert!(!path.exists());
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn incomplete_bindings_never_fall_back_to_legacy_path_only_recovery() {
    let mut header = serde_json::json!({
        "version": 3, "kind": "move", "task": "missing",
        "destination": r"Q:\dest", "sources": [r"\\?\X:\source"]
    });
    let check = |value: &serde_json::Value| media::matches(&parse(&value.to_string()).unwrap());
    assert!(!check(&header));
    header["volumes"] = serde_json::json!({"Q": {"Local": "expected"}});
    assert!(!check(&header));
    header["sources"] = serde_json::json!([]);
    header["pairs"] = serde_json::json!([[r"q:\a", "x:/b"]]);
    assert!(!check(&header));
    header["pairs"] = serde_json::json!([]);
    let record = format!(
        "{}\n{}",
        header,
        serde_json::json!({"folder": r"X:\nested"})
    );
    assert!(!media::matches(&parse(&record).unwrap()));
    header["volumes"] = serde_json::Value::Null;
    for version in [1, 2] {
        header["version"] = version.into();
        assert!(check(&header));
    }
}
