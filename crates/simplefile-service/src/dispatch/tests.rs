use super::handlers::{auth_token_matches, constant_time_eq};
use super::*;
use crate::test_env::{EnvVarGuard, METADATA_DB};
use serde_json::{json, Value};
use simplefile_ipc::rpc::JsonRpcRequest;
use simplefile_ipc::{
    ERR_HOST_OWNED, ERR_INVALID_PARAMS, ERR_INVALID_REQUEST, ERR_METHOD_NOT_FOUND,
    HANDSHAKE_METHOD, PREFIX_HOST_OWNED,
};
use std::fs;
use std::time::{SystemTime, UNIX_EPOCH};

fn request(method: &str, id: u64, params: Value) -> JsonRpcRequest {
    JsonRpcRequest {
        jsonrpc: "2.0".into(),
        id: Some(json!(id)),
        method: method.into(),
        params: Some(params),
    }
}

fn temp_file(name: &str, content: &[u8]) -> std::path::PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("time")
        .as_nanos();
    let path = std::env::temp_dir().join(format!("simplefile-service-dispatch-{name}-{nanos}.txt"));
    fs::write(&path, content).expect("write temp file");
    path
}

/// The app asks for facts under a new request ID each time (a view, then a
/// sequence number). A walk still running when the map of cancel flags
/// filled up lost its flag: neither a cancel nor the end of the session could
/// stop it. Flags of finished requests are let go instead, and a live one
/// that must go is stopped first.
#[test]
fn a_running_facts_request_stays_cancellable_after_many_others() {
    let mut state = SessionState::default();
    let facts = |id: u64, request_id: &str| {
        request(
            "get_entry_facts",
            id,
            json!({ "requestId": request_id, "paths": ["/x"], "kinds": ["size"] }),
        )
    };
    let Dispatch::GetEntryFacts {
        cancel: running, ..
    } = async_ops::get_entry_facts(&mut state, &facts(1, "view:facts:0"))
    else {
        panic!("not a facts job");
    };
    for seq in 1..=200u64 {
        // Each of these finishes at once: its job lets go of its flag.
        let job =
            async_ops::get_entry_facts(&mut state, &facts(seq + 1, &format!("view:facts:{seq}")));
        drop(job);
    }

    let _ = async_ops::cancel_entry_facts(
        &mut state,
        &request(
            "cancel_entry_facts",
            999,
            json!({ "requestId": "view:facts:0" }),
        ),
    );

    assert!(
        running.load(std::sync::atomic::Ordering::Relaxed),
        "the running walk can no longer be stopped"
    );
    assert!(
        state.entry_facts_cancel.len() <= 64,
        "{}",
        state.entry_facts_cancel.len()
    );
}

#[test]
fn rejects_methods_before_handshake() {
    let mut state = SessionState::default();
    let outcome = dispatch(&mut state, &request("get_home_dir", 1, json!({})));
    let response = reply(outcome);
    assert_eq!(response.error.unwrap().code, ERR_INVALID_REQUEST);
}

#[test]
fn wrong_protocol_reports_handshake_error_before_startup() {
    let mut state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let params = json!({
        "protocolVersion": simplefile_ipc::PROTOCOL_VERSION + 1,
        "clientName": "test",
        "authToken": "dev"
    });
    let response = reply(dispatch(&mut state, &request(HANDSHAKE_METHOD, 1, params)));
    assert_eq!(response.error.unwrap().code, simplefile_ipc::ERR_HANDSHAKE);
    assert!(!state.handshake_done);
}

#[test]
fn explorer_browser_enforces_its_advertised_methods_before_parsing_params() {
    let mut state = SessionState {
        explorer_browser: true,
        expected_token: Some("dev".into()),
        ..SessionState::default()
    };
    let hello = request(
        HANDSHAKE_METHOD,
        1,
        json!({"protocolVersion": 1, "clientName": "test", "authToken": "dev"}),
    );
    let result = reply(dispatch(&mut state, &hello)).result.unwrap();
    assert_eq!(result["transferRequestFrames"], false);
    let listed = result["explorerBrowserMethods"].as_array().unwrap();
    let names: std::collections::HashSet<_> = listed.iter().map(|m| m.as_str().unwrap()).collect();
    assert_eq!(result["methodCount"], names.len());
    assert_eq!(listed.len(), names.len());
    assert!(names.iter().all(|m| simplefile_ipc::is_domain_method(m)));
    assert!(names.contains("list_directory"));
    assert!(names.contains("get_app_version"));
    let version = reply(dispatch(
        &mut state,
        &request("get_app_version", 2, json!({})),
    ));
    assert!(version.error.is_none());
    for method in [
        "copy_with_progress",
        "move_entry",
        "delete_entry",
        "recover_interrupted_transfers",
        "open_terminal",
        "register_archive_engine",
        "create_archive",
        "install_update",
        "install_checked_update",
        "submit_local_copy",
        "submit_local_move",
        "submit_local_folder",
        "submit_local_replace",
        "plugin:action",
        "LIST_DIRECTORY",
    ] {
        assert!(!names.contains(method));
        let result = reply(dispatch(&mut state, &request(method, 3, json!({}))));
        assert_eq!(result.error.unwrap().code, ERR_METHOD_NOT_FOUND, "{method}");
    }
}

#[test]
fn handshake_then_home_dir() {
    let mut state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let handshake = dispatch(
        &mut state,
        &request(
            HANDSHAKE_METHOD,
            1,
            json!({
                "protocolVersion": 1,
                "clientName": "test",
                "authToken": "dev"
            }),
        ),
    );
    let ready = reply(handshake);
    assert!(ready.error.is_none());
    assert!(state.handshake_done);
    let result = ready.result.unwrap();
    assert_eq!(result["methodCount"], simplefile_ipc::DOMAIN_METHOD_COUNT);
    assert_eq!(result["transferRequestFrames"], true);
    for method in simplefile_ipc::PILOT_DOMAIN_METHODS {
        let response = reply(dispatch(&mut state, &request(method, 3, json!({}))));
        assert_eq!(response.error.unwrap().code, ERR_METHOD_NOT_FOUND);
    }

    let home = dispatch(&mut state, &request("get_home_dir", 2, json!({})));
    let response = reply(home);
    let path = response.result.unwrap().as_str().unwrap().to_string();
    assert!(!path.is_empty());
}

#[test]
fn move_to_trash_empty_selection_returns_tracked_paths_array() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let outcome = dispatch(
        &mut state,
        &request("move_to_trash", 30, json!({ "paths": [] })),
    );

    let response = reply(outcome);
    assert_eq!(response.result.unwrap(), json!([]));
}

#[test]
fn trash_and_restore_each_answer_one_outcome_per_path() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    for (id, method) in [(31, "move_to_trash_each"), (32, "restore_recycle_bin_each")] {
        let empty = reply(dispatch(
            &mut state,
            &request(method, id, json!({ "paths": [] })),
        ));
        assert_eq!(empty.result.unwrap(), json!([]), "{method}");

        let missing = std::env::temp_dir()
            .join(format!("sumafile-each-missing-{}-{id}", std::process::id()))
            .to_string_lossy()
            .to_string();
        let response = reply(dispatch(
            &mut state,
            &request(method, id, json!({ "paths": [missing.clone()] })),
        ));
        // The call itself succeeds; the path that could not be done says why.
        let outcomes = response.result.unwrap();
        assert_eq!(outcomes.as_array().map(Vec::len), Some(1), "{method}");
        assert_eq!(outcomes[0]["path"], json!(missing), "{method}");
        assert_eq!(outcomes[0]["result"], Value::Null, "{method}");
        assert!(outcomes[0]["error"].is_string(), "{method}");
    }
}

#[test]
fn handshake_requires_configured_token() {
    let mut state = SessionState::default();
    let handshake = dispatch(
        &mut state,
        &request(
            HANDSHAKE_METHOD,
            1,
            json!({
                "protocolVersion": 1,
                "clientName": "test",
                "authToken": "dev"
            }),
        ),
    );
    let ready = reply(handshake);
    assert!(ready.error.is_some());
    assert!(!state.handshake_done);
}

#[test]
fn handshake_rejects_wrong_token() {
    let mut state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let handshake = dispatch(
        &mut state,
        &request(
            HANDSHAKE_METHOD,
            1,
            json!({
                "protocolVersion": 1,
                "clientName": "test",
                "authToken": "nope"
            }),
        ),
    );
    let ready = reply(handshake);
    assert!(ready.error.is_some());
    assert!(!state.handshake_done);
}

#[test]
fn constant_time_eq_distinguishes_tokens() {
    assert!(constant_time_eq(b"abcd", b"abcd"));
    assert!(!constant_time_eq(b"abcd", b"abce"));
    assert!(!constant_time_eq(b"abc", b"abcd"));
    assert!(!auth_token_matches("secret", None));
    assert!(auth_token_matches("secret", Some("secret")));
}

#[test]
fn duplicate_check_and_cleanup_are_dispatched() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let duplicate = dispatch(
        &mut state,
        &request(
            "duplicate_check",
            4,
            json!({
                "directory": "C:\\",
                "minSize": 1,
                "partialHashBytes": 262144,
                "maxDepth": 4,
                "excludePatterns": ["@eaDir", "#recycle"],
                "networkMode": true,
                "operationId": "dup-1"
            }),
        ),
    );
    match duplicate {
        Dispatch::DuplicateCheck {
            options,
            use_cache,
            operation_id,
            ..
        } => {
            assert_eq!(options.roots, vec!["C:\\".to_string()]);
            assert_eq!(options.min_size, Some(1));
            assert_eq!(options.quick_check_bytes, Some(262144));
            assert_eq!(options.max_depth, Some(4));
            assert_eq!(
                options.exclude_patterns,
                vec!["@eaDir".to_string(), "#recycle".to_string()]
            );
            assert_eq!(options.network_mode, Some(true));
            // What a request from before the options does not say is as it was.
            assert_eq!(
                options.match_by,
                simplefile_core::duplicates::MatchBy::Content
            );
            assert!(!options.skip_hidden && !options.follow_links && !options.across_roots_only);
            assert!(options.include_extensions.is_empty() && options.max_size.is_none());
            assert!(use_cache);
            assert_eq!(operation_id.as_deref(), Some("dup-1"));
        }
        other => panic!("expected DuplicateCheck, got {other:?}"),
    }

    // Every option the window sends.
    let every = dispatch(
        &mut state,
        &request(
            "duplicate_check",
            6,
            json!({
                "directory": "C:\\Photos",
                "directories": ["C:\\Photos", "D:\\Backup"],
                "maxSize": 1000,
                "includeExtensions": ["jpg"],
                "excludeExtensions": ["tmp"],
                "skipHidden": true,
                "followLinks": true,
                "matchBy": "size_and_name",
                "acrossFoldersOnly": true,
                "useCache": false
            }),
        ),
    );
    match every {
        Dispatch::DuplicateCheck {
            options, use_cache, ..
        } => {
            assert_eq!(
                options.roots,
                vec!["C:\\Photos".to_string(), "D:\\Backup".to_string()]
            );
            assert_eq!(options.max_size, Some(1000));
            assert_eq!(options.include_extensions, vec!["jpg".to_string()]);
            assert_eq!(options.exclude_extensions, vec!["tmp".to_string()]);
            assert!(options.skip_hidden && options.follow_links && options.across_roots_only);
            assert_eq!(
                options.match_by,
                simplefile_core::duplicates::MatchBy::SizeAndName
            );
            assert!(!use_cache);
        }
        other => panic!("expected DuplicateCheck, got {other:?}"),
    }

    let cancel = dispatch(
        &mut state,
        &request(
            "cancel_duplicate_check",
            5,
            json!({ "operationId": "dup-1" }),
        ),
    );
    assert!(matches!(
        cancel,
        Dispatch::CancelDuplicateCheck {
            operation_id: Some(id),
            ..
        } if id == "dup-1"
    ));

    let cleanup = dispatch(
        &mut state,
        &request(
            "disk_cleanup",
            6,
            json!({
                "directory": "C:\\",
                "sizeThreshold": 100,
                "operationId": "clean-1"
            }),
        ),
    );
    assert!(matches!(cleanup, Dispatch::DiskCleanup { .. }));
}

#[test]
fn select_directory_is_host_owned() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let outcome = dispatch(&mut state, &request("select_directory", 3, json!({})));
    let response = reply(outcome);
    let error = response.error.unwrap();
    assert_eq!(error.code, ERR_HOST_OWNED);
    assert!(error.message.starts_with(PREFIX_HOST_OWNED));
}

#[test]
fn unknown_method_is_not_found() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let outcome = dispatch(&mut state, &request("not_a_real_method", 4, json!({})));
    let response = reply(outcome);
    assert_eq!(response.error.unwrap().code, ERR_METHOD_NOT_FOUND);
}

#[test]
fn removed_git_methods_return_method_not_found() {
    // Git moved to the com.sumafile.git plugin in phase 4; the service no
    // longer answers any of its eleven methods.
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let path = std::env::temp_dir().to_string_lossy().into_owned();
    for (id, method) in [
        (300u64, "get_git_status"),
        (301, "get_git_repository_status"),
        (302, "get_git_file_statuses"),
        (303, "git_stage_paths"),
        (304, "git_unstage_paths"),
        (305, "git_discard_paths"),
        (306, "git_diff_path"),
        (307, "git_commit"),
        (308, "git_fetch"),
        (309, "git_pull"),
        (310, "git_push"),
    ] {
        let outcome = dispatch(
            &mut state,
            &request(
                method,
                id,
                json!({ "path": path, "paths": [], "filePath": path, "message": "m" }),
            ),
        );
        let response = reply(outcome);
        let error = response
            .error
            .unwrap_or_else(|| panic!("{method} should be gone from the service"));
        assert_eq!(error.code, ERR_METHOD_NOT_FOUND, "{method}");
    }
}

fn register_archive_engine_request(id: u64, pipe_name: &str, extension: &str) -> JsonRpcRequest {
    request(
        "register_archive_engine",
        id,
        json!({
            "pluginId": "com.test.validation",
            "pipeName": pipe_name,
            "formats": [{
                "extension": extension,
                "canList": true,
                "canExtract": true,
                "canCreate": false,
                "canModify": false,
                "engineName": "Validation"
            }]
        }),
    )
}

#[test]
fn register_archive_engine_rejects_unsafe_pipe_names_before_connecting() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let too_long = "a".repeat(300);
    for (id, pipe_name) in [
        (6u64, r"..\evil"),
        (7, too_long.as_str()),
        (8, r"\\.\pipe\other"),
        (9, ""),
    ] {
        // A direct reply (not a deferred job) proves no pipe was opened.
        let outcome = dispatch(
            &mut state,
            &register_archive_engine_request(id, pipe_name, ".validation"),
        );
        let Dispatch::Reply(response) = outcome else {
            panic!("{pipe_name:?} must be rejected without touching the pipe");
        };
        let error = response.error.expect("invalid pipe name is an error");
        assert_eq!(
            error.code, ERR_INVALID_PARAMS,
            "{pipe_name:?}: {}",
            error.message
        );
    }
}

#[test]
fn register_archive_engine_with_only_built_in_formats_is_an_error() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let response = reply(dispatch(
        &mut state,
        &register_archive_engine_request(10, "simplefile-test-unused-pipe", ".zip"),
    ));
    let error = response.error.expect("only built-in formats is an error");
    assert!(
        error.message.contains("no registrable formats"),
        "{}",
        error.message
    );
}

#[test]
fn unregister_archive_engine_for_unknown_plugin_is_ok_null() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let outcome = dispatch(
        &mut state,
        &request(
            "unregister_archive_engine",
            5,
            json!({ "pluginId": "com.test.never-registered" }),
        ),
    );
    let response = reply(outcome);
    assert!(response.error.is_none(), "{:?}", response.error);
    assert_eq!(response.result, Some(Value::Null));
}

#[test]
fn settings_methods_round_trip_through_metadata_db() {
    let _lock = METADATA_DB.blocking_lock();
    let db_path = temp_file("settings-db", b"");
    fs::remove_file(&db_path).expect("remove seed temp file");
    let _env = EnvVarGuard::set("SIMPLEFILE_METADATA_DB", &db_path);
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let set = dispatch(
        &mut state,
        &request(
            "set_db_setting",
            5,
            json!({ "key": "winui.layout", "value": "{\"dualPane\":true}" }),
        ),
    );
    let set_response = reply(set);
    assert!(set_response.error.is_none());

    let get = dispatch(
        &mut state,
        &request("get_db_setting", 6, json!({ "key": "winui.layout" })),
    );
    let get_response = reply(get);
    assert_eq!(
        get_response.result.unwrap().as_str(),
        Some("{\"dualPane\":true}")
    );

    let missing = dispatch(
        &mut state,
        &request("get_db_setting", 7, json!({ "key": "missing" })),
    );
    let missing_response = reply(missing);
    assert!(missing_response.result.unwrap().is_null());

    let batch = dispatch(
        &mut state,
        &request(
            "get_db_settings",
            8,
            json!({ "keys": ["winui.layout", "missing"] }),
        ),
    );
    let batch_response = reply(batch);
    let batch_result = batch_response.result.unwrap();
    assert_eq!(
        batch_result["winui.layout"].as_str(),
        Some("{\"dualPane\":true}")
    );
    assert!(batch_result["missing"].is_null());

    let update = json!({
        "expected": { "winui.layout": "{\"dualPane\":true}", "missing": null },
        "changes": { "winui.layout": null, "missing": "added" }
    });
    for (id, applied) in [(9, true), (10, false)] {
        let response = reply(dispatch(
            &mut state,
            &request("update_db_settings", id, update.clone()),
        ));
        assert_eq!(response.result, Some(json!(applied)));
    }
    let result = reply(dispatch(
        &mut state,
        &request(
            "get_db_settings",
            11,
            json!({ "keys": ["winui.layout", "missing"] }),
        ),
    ));
    assert_eq!(
        result.result,
        Some(json!({"winui.layout": null, "missing": "added"}))
    );

    let _ = fs::remove_file(db_path);
}

#[test]
fn inspection_methods_use_core_logic() {
    let left = temp_file("left", b"alpha\nbravo\n");
    let right = temp_file("right", b"alpha\ncharlie\n");
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let preview = dispatch(
        &mut state,
        &request(
            "read_file_preview",
            10,
            json!({ "path": left.to_string_lossy(), "maxSize": 1024 }),
        ),
    );
    let preview_response = reply(preview);
    let preview_value = preview_response.result.unwrap();
    assert_eq!(preview_value["file_type"], "text");
    assert_eq!(preview_value["content"], "alpha\nbravo\n");

    let checksum = dispatch(
        &mut state,
        &request(
            "compute_checksum",
            11,
            json!({ "path": left.to_string_lossy() }),
        ),
    );
    let checksum_response = reply(checksum);
    assert!(
        checksum_response.result.unwrap()["sha256"]
            .as_str()
            .unwrap()
            .len()
            >= 64
    );

    let compare = dispatch(
        &mut state,
        &request(
            "compare_files",
            12,
            json!({
                "pathA": left.to_string_lossy(),
                "pathB": right.to_string_lossy(),
            }),
        ),
    );
    let compare_response = reply(compare);
    let compare_value = compare_response.result.unwrap();
    assert_eq!(compare_value["identical"], false);
    assert_eq!(compare_value["comparison_type"], "text");
    assert!(compare_value["changed"].as_u64().unwrap() >= 1);

    let binary_left = temp_file("binary-left", &[0, 1, 2, 3]);
    let binary_right = temp_file("binary-right", &[0, 1, 9, 3]);
    let binary_compare = dispatch(
        &mut state,
        &request(
            "compare_files",
            13,
            json!({
                "pathA": binary_left.to_string_lossy(),
                "pathB": binary_right.to_string_lossy(),
            }),
        ),
    );
    let binary_compare_response = reply(binary_compare);
    let binary_compare_value = binary_compare_response.result.unwrap();
    assert_eq!(binary_compare_value["comparison_type"], "binary");
    assert_eq!(binary_compare_value["first_difference"], 2);
    assert_eq!(binary_compare_value["different_bytes"], 1);
    assert_eq!(binary_compare_value["binary_rows"][0]["offset"], 0);

    let archive_path = left.with_file_name(format!(
        "simplefile-service-dispatch-archive-{}.zip",
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos()
    ));
    let create_archive = dispatch(
        &mut state,
        &request(
            "create_archive",
            14,
            json!({
                "paths": [left.to_string_lossy()],
                "archivePath": archive_path.to_string_lossy(),
                "format": "zip",
            }),
        ),
    );
    let create_archive_response = reply(create_archive);
    assert!(create_archive_response.error.is_none());
    assert!(archive_path.exists());

    let list_archive = dispatch(
        &mut state,
        &request(
            "list_archive",
            15,
            json!({ "path": archive_path.to_string_lossy() }),
        ),
    );
    let list_archive_response = reply(list_archive);
    let archive_value = list_archive_response.result.unwrap();
    assert_eq!(archive_value["format"], "zip");
    assert_eq!(
        archive_value["entries"][0]["name"].as_str().unwrap(),
        left.file_name().unwrap().to_string_lossy()
    );

    let extract_dir = archive_path.with_file_name(format!(
        "simplefile-service-dispatch-extract-{}",
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos()
    ));
    let extract_archive = dispatch(
        &mut state,
        &request(
            "extract_archive",
            16,
            json!({
                "archivePath": archive_path.to_string_lossy(),
                "destination": extract_dir.to_string_lossy(),
            }),
        ),
    );
    let extract_archive_response = reply(extract_archive);
    assert!(extract_archive_response.error.is_none());
    assert!(extract_dir.join(left.file_name().unwrap()).exists());

    let _ = fs::remove_file(left);
    let _ = fs::remove_file(right);
    let _ = fs::remove_file(binary_left);
    let _ = fs::remove_file(binary_right);
    let _ = fs::remove_file(archive_path);
    let _ = fs::remove_dir_all(extract_dir);
}

/// Resolve a dispatch outcome to its JSON-RPC reply, running a deferred
/// blocking job inline the way the session loop's scheduler would.
/// Settings are a database, and the database can make its caller wait for
/// another writer. The session loop that dispatches must not be that caller:
/// while it waits, no cancel and no health check is read. So the
/// settings methods are handed to the lane that runs them one after another.
#[test]
fn settings_are_read_and_written_off_the_session_loop_and_in_order() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    for (method, params) in [
        ("get_db_setting", json!({ "key": "winui.layout" })),
        ("get_db_settings", json!({ "keys": ["winui.layout"] })),
        (
            "update_db_settings",
            json!({ "expected": {}, "changes": { "winui.layout": "dual" } }),
        ),
        (
            "set_db_setting",
            json!({ "key": "winui.layout", "value": "x" }),
        ),
    ] {
        match dispatch(&mut state, &request(method, 1, params)) {
            Dispatch::Blocking { job, .. } => {
                assert_eq!(job.lane(), BlockingLane::InOrder, "{method}");
            }
            other => panic!("{method} ran on the session loop: {other:?}"),
        }
    }
}

/// Labels and smart folders are the database and a file. The database's
/// writer is held for a whole batch of cached facts, and while a label call
/// waited for it on the session loop, no cancel and no health check was
/// read. They run on the lane of the settings, in the order they were sent:
/// a read sent after a write sees it.
#[test]
fn labels_and_smart_folders_are_read_and_written_off_the_session_loop_and_in_order() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    for (method, params) in [
        ("get_all_tags", json!({})),
        (
            "create_tag",
            json!({ "name": "Review", "color": "#123456" }),
        ),
        (
            "update_tag",
            json!({ "id": 1, "name": "Review", "color": "#123456" }),
        ),
        ("delete_tag", json!({ "id": 1 })),
        ("get_tags_for_path", json!({ "path": "C:\\file.txt" })),
        (
            "set_tags_for_path",
            json!({ "path": "C:\\file.txt", "tagIds": [1] }),
        ),
        (
            "set_tags_for_paths",
            json!({ "paths": ["C:\\file.txt"], "tagIds": [1], "mode": "add" }),
        ),
        ("apply_label_changes", json!({ "changes": [] })),
        (
            "get_label_page",
            json!({ "after": 0, "known": -1, "definitions": true }),
        ),
        ("get_file_annotations", json!({ "after": 0, "known": -1 })),
        ("set_file_annotations", json!({ "changes": [] })),
        ("get_all_file_tags", json!({})),
        ("get_files_with_tag", json!({ "tagId": 1 })),
        ("load_smart_folders", json!({})),
        (
            "save_smart_folder",
            json!({
                "folder": {
                    "id": "sf-review",
                    "name": "Review",
                    "icon": null,
                    "search_options": {
                        "query": "review",
                        "search_path": "C:\\",
                        "case_sensitive": false,
                        "include_hidden": false,
                        "file_types": [],
                        "max_results": 200,
                        "max_depth": 6,
                        "search_id": null,
                        "content_search": false,
                        "min_size": null,
                        "max_size": null,
                        "date_after": null,
                        "date_before": null
                    }
                }
            }),
        ),
        ("delete_smart_folder", json!({ "id": "sf-review" })),
    ] {
        match dispatch(&mut state, &request(method, 1, params)) {
            Dispatch::Blocking { job, .. } => {
                assert_eq!(job.lane(), BlockingLane::InOrder, "{method}");
            }
            other => panic!("{method} ran on the session loop: {other:?}"),
        }
    }
}

fn reply(outcome: Dispatch) -> simplefile_ipc::rpc::JsonRpcResponse {
    match outcome {
        Dispatch::Reply(response) => response,
        Dispatch::Blocking { id, job } => match job.run() {
            Ok(value) => simplefile_ipc::rpc::JsonRpcResponse::result(id, value),
            Err(message) => simplefile_ipc::rpc::JsonRpcResponse::application_error(id, message),
        },
        other => panic!("expected a reply, got {other:?}"),
    }
}

fn assert_domain_method_is_wired(state: &mut SessionState, method: &str, id: u64, params: Value) {
    match dispatch(state, &request(method, id, params)) {
        // A deferred job is wired by construction; running it here would hit
        // the real disk, network or recycle bin.
        Dispatch::Blocking { .. } => {}
        Dispatch::Reply(response) => {
            if let Some(error) = response.error {
                assert_ne!(
                    error.code, ERR_METHOD_NOT_FOUND,
                    "{method} must be implemented, got {}",
                    error.message
                );
                assert!(
                    !error.message.contains("IPC MVP"),
                    "{method} still uses the leftover MVP stub: {}",
                    error.message
                );
            }
        }
        Dispatch::InstallUpdate { .. }
        | Dispatch::DiskCleanup { .. }
        | Dispatch::CancelDiskCleanup { .. }
        | Dispatch::DuplicateCheck { .. }
        | Dispatch::CancelDuplicateCheck { .. } => {}
        other => panic!("{method} produced unexpected dispatch {other:?}"),
    }
}

#[test]
fn installation_requires_the_checked_offer_and_refuses_the_old_command() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    for (method, code) in [
        ("install_update", ERR_METHOD_NOT_FOUND),
        ("install_checked_update", ERR_INVALID_PARAMS),
    ] {
        let response = reply(dispatch(&mut state, &request(method, 1, json!({}))));
        assert_eq!(response.error.unwrap().code, code);
    }
    let offer = json!({
        "version": "0.9.9", "channel": null, "url": "https://example.invalid/setup.exe",
        "sha256": "a".repeat(64), "size": 123
    });
    assert!(matches!(
        dispatch(&mut state, &request("install_checked_update", 2, offer)),
        Dispatch::InstallUpdate { .. }
    ));
}

#[test]
fn leftover_domain_methods_are_wired() {
    let _lock = METADATA_DB.blocking_lock();
    let db_path = temp_file("leftover-domain-db", b"");
    fs::remove_file(&db_path).expect("remove seed temp file");
    let _env = EnvVarGuard::set("SIMPLEFILE_METADATA_DB", &db_path);
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    // Methods with no required params. Skip check_for_update (hits the network
    // unless a manifest is injected).
    for (id, method) in [
        (20u64, "get_all_tags"),
        (21, "get_all_file_tags"),
        (22, "load_smart_folders"),
        (23, "get_archive_capabilities"),
        (123, "get_media_status"),
        (124, "recover_interrupted_transfers"),
        (125, "preflight_transfer"),
        (127, "compare_with_progress"),
        (126, "discard_kept_files"),
        (24, "get_app_version"),
        (25, "get_app_about_info"),
        (26, "cancel_disk_cleanup"),
        (27, "cancel_duplicate_check"),
    ] {
        assert_domain_method_is_wired(&mut state, method, id, json!({}));
    }

    for (id, method) in [
        (40u64, "create_tag"),
        (41, "update_tag"),
        (42, "delete_tag"),
        (43, "get_tags_for_path"),
        (44, "set_tags_for_path"),
        (45, "get_files_with_tag"),
        (46, "save_smart_folder"),
        (47, "delete_smart_folder"),
        (59, "disk_cleanup"),
        (110, "remove_cleanup_file"),
        (60, "duplicate_check"),
        (63, "open_terminal"),
        (64, "open_powershell_admin"),
    ] {
        assert_domain_method_is_wired(&mut state, method, id, json!({}));
    }

    assert_domain_method_is_wired(
        &mut state,
        "restore_recycle_bin",
        65,
        json!({ "paths": [] }),
    );

    let _ = fs::remove_file(db_path);
}

/// The app's queue asks which drives a transfer touches. The request runs
/// off the session loop, beside the transfers, and answers a list.
#[test]
fn transfer_drives_answers_the_drives_of_the_paths() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let outcome = dispatch(
        &mut state,
        &request(
            "transfer_drives",
            1,
            json!({ "sources": [r"\\nas\media\Films", r"\\nas\media\Series"], "destination": r"\\backup\share\out" }),
        ),
    );
    assert!(
        matches!(outcome, Dispatch::Blocking { .. }),
        "the drives are asked off the session loop"
    );
    let answer = reply(outcome).result.unwrap();
    let drives = answer.as_array().unwrap();
    assert_eq!(drives.len(), 2, "{answer}");
    assert_eq!(drives[0]["kind"], "network");
    assert_eq!(drives[0]["name"], r"\\nas\media");
    assert_eq!(drives[1]["name"], r"\\backup\share");
    assert!(drives[0]["id"].as_str().is_some_and(|id| !id.is_empty()));

    let refused = reply(dispatch(
        &mut state,
        &request("transfer_drives", 2, json!({})),
    ));
    assert!(refused.error.is_some(), "a destination is required");
}

/// The app deletes what a transfer kept to be continued by naming the
/// destinations: when its row is removed, when the task is cancelled, or
/// from the message at start. The answer counts what was deleted. A
/// destination nothing is kept for is passed over.
#[test]
fn discard_kept_files_deletes_what_is_kept_for_the_destinations() {
    use sumafile_transfer::journal::{kept_files, StagingLease};
    use sumafile_transfer::resume::{modified_nanos, Header};
    let root = std::env::temp_dir().join(format!(
        "sumafile_discard_kept_{}",
        crate::progress::generate_transfer_operation_id()
    ));
    fs::create_dir_all(root.join("out")).unwrap();
    let keep = |name: &str, bytes: usize| {
        let source = root.join(name);
        fs::write(&source, vec![7u8; 2 * bytes]).unwrap();
        let destination = root.join("out").join(name);
        let staged =
            sumafile_transfer::staging::staging_path_for(&destination, "op_1700000000_1").unwrap();
        let meta = fs::metadata(&source).unwrap();
        let mut lease = StagingLease::begin_resumable(
            &source.to_string_lossy(),
            &destination,
            &staged,
            None,
            Header {
                pass: "op_1700000000_1".into(),
                source_len: meta.len(),
                source_id: None,
                source_change: None,
                source_modified: modified_nanos(meta.modified().unwrap()),
            },
        )
        .unwrap();
        fs::write(&staged, vec![7u8; bytes]).unwrap();
        lease.checkpoint(bytes as u64, None, &[]).unwrap();
        let kept = lease.keep();
        json!({ "source": source, "destination": destination, "bytes": bytes,
            "recordId": kept.record_id(), "generation": kept.generation })
    };
    let (first, second, stays) = (
        keep("a.mkv", 3 * 1024),
        keep("b.mkv", 5 * 1024),
        keep("c.mkv", 1024),
    );
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let outcome = dispatch(
        &mut state,
        &request(
            "discard_kept_files",
            1,
            json!({ "checkpoints": [first, second, first] }),
        ),
    );
    assert!(
        matches!(outcome, Dispatch::Blocking { .. }),
        "files are deleted off the session loop"
    );
    assert_eq!(
        reply(outcome).result,
        Some(json!({ "files": 2, "bytes": 8 * 1024, "busy": 0, "stale": 1, "failed": 0 }))
    );
    let left = kept_files(&root.join("out"), SystemTime::now());
    assert_eq!(left.len(), 1);
    assert_eq!(json!(left[0].destination), stays["destination"]);
    assert_eq!(fs::read_dir(root.join("out")).unwrap().count(), 2);

    let nothing = reply(dispatch(
        &mut state,
        &request(
            "discard_kept_files",
            2,
            json!({"destinations": [stays["destination"]]}),
        ),
    ));
    assert_eq!(
        nothing.result,
        Some(json!({ "files": 0, "bytes": 0, "busy": 0, "stale": 0, "failed": 0 }))
    );
    assert_eq!(kept_files(&root.join("out"), SystemTime::now()).len(), 1);
    fs::remove_dir_all(root).unwrap();
}

/// Pause and Resume reach a running transfer by its ID, and say whether
/// there was one. A task that is not there (its pass has not begun, or has
/// ended) is not an error: the app then leaves its row as it is.
#[test]
fn pause_and_resume_reach_the_running_task_with_that_id() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let id = format!(
        "dispatch-pause-{}",
        crate::progress::generate_transfer_operation_id()
    );
    let mut ask = |method: &str, number: u64, params: Value| {
        reply(dispatch(&mut state, &request(method, number, params)))
    };

    let unknown = ask("pause_operation", 1, json!({ "operationId": id }));
    assert_eq!(unknown.result, Some(json!(false)));
    let unknown = ask("resume_operation", 2, json!({ "operationId": id }));
    assert_eq!(unknown.result, Some(json!(false)));

    let running = sumafile_transfer::task::begin(&id);
    let paused = ask("pause_operation", 3, json!({ "operationId": id }));
    assert_eq!(paused.result, Some(json!(true)));
    assert!(running.is_paused());

    let resumed = ask("resume_operation", 4, json!({ "operationId": id }));
    assert_eq!(resumed.result, Some(json!(true)));
    assert!(!running.is_paused());

    // The ID is required.
    assert!(ask("pause_operation", 5, json!({})).error.is_some());
    assert!(ask("resume_operation", 6, json!({})).error.is_some());
}

#[test]
fn tags_and_smart_folders_round_trip_through_core() {
    let _lock = METADATA_DB.blocking_lock();
    let db_path = temp_file("tags-smart-folders-db", b"");
    fs::remove_file(&db_path).expect("remove seed temp file");
    let app_data = db_path.with_file_name(format!(
        "simplefile-app-data-{}",
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos()
    ));
    fs::create_dir_all(&app_data).expect("app data dir");
    let _db_env = EnvVarGuard::set("SIMPLEFILE_METADATA_DB", &db_path);
    let _app_env = EnvVarGuard::set("SIMPLEFILE_APP_DATA_DIR", &app_data);
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };

    let seeded = dispatch(&mut state, &request("get_all_tags", 60, json!({})));
    let seeded_response = reply(seeded);
    let seeded_tags = seeded_response.result.unwrap();
    assert!(
        seeded_tags.as_array().map(|tags| tags.len()).unwrap_or(0) >= 5,
        "backend should seed default tags"
    );

    let created = dispatch(
        &mut state,
        &request(
            "create_tag",
            61,
            json!({ "name": "Review", "color": "#123456" }),
        ),
    );
    let created_response = reply(created);
    let created_tag = created_response.result.unwrap();
    let tag_id = created_tag["id"].as_i64().expect("tag id");
    assert_eq!(created_tag["name"], "Review");

    let set_tags = dispatch(
        &mut state,
        &request(
            "set_tags_for_path",
            62,
            json!({ "path": "C:\\file.txt", "tagIds": [tag_id] }),
        ),
    );
    let set_tags_response = reply(set_tags);
    assert!(set_tags_response.error.is_none());

    let path_tags = dispatch(
        &mut state,
        &request("get_tags_for_path", 63, json!({ "path": "C:\\file.txt" })),
    );
    let path_tags_response = reply(path_tags);
    assert_eq!(
        path_tags_response.result.unwrap()[0]["id"].as_i64(),
        Some(tag_id)
    );

    let save = dispatch(
        &mut state,
        &request(
            "save_smart_folder",
            64,
            json!({
                "folder": {
                    "id": "sf-review",
                    "name": "Review",
                    "icon": null,
                    "search_options": {
                        "query": "review",
                        "search_path": "C:\\",
                        "case_sensitive": false,
                        "include_hidden": false,
                        "file_types": [],
                        "max_results": 200,
                        "max_depth": 6,
                        "search_id": null,
                        "content_search": false,
                        "min_size": null,
                        "max_size": null,
                        "date_after": null,
                        "date_before": null
                    }
                }
            }),
        ),
    );
    let save_response = reply(save);
    assert!(save_response.error.is_none());

    let loaded = dispatch(&mut state, &request("load_smart_folders", 65, json!({})));
    let loaded_response = reply(loaded);
    assert_eq!(loaded_response.result.unwrap()[0]["id"], "sf-review");

    let capabilities = dispatch(
        &mut state,
        &request("get_archive_capabilities", 67, json!({})),
    );
    let capabilities_response = reply(capabilities);
    let formats = capabilities_response.result.unwrap()["formats"]
        .as_array()
        .expect("formats array")
        .clone();
    assert!(formats.iter().any(|format| {
        format["format"] == "rar" && format["can_create"] == false && format["can_extract"] == true
    }));

    let _ = fs::remove_file(db_path);
    let _ = fs::remove_dir_all(app_data);
}

#[test]
fn handshake_cannot_be_repeated_once_it_succeeded() {
    let mut state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let params = json!({ "protocolVersion": simplefile_ipc::PROTOCOL_VERSION, "clientName": "t", "authToken": "dev" });
    let first = reply(dispatch(
        &mut state,
        &request("ipc.handshake", 1, params.clone()),
    ));
    assert!(first.error.is_none());
    let second = reply(dispatch(&mut state, &request("ipc.handshake", 2, params)));
    assert_eq!(
        second.error.expect("repeat refused").code,
        ERR_INVALID_REQUEST
    );
}

#[test]
fn repeated_bad_tokens_close_the_session() {
    let mut state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let bad = json!({ "protocolVersion": simplefile_ipc::PROTOCOL_VERSION, "clientName": "t", "authToken": "nope" });
    for attempt in 1..5u64 {
        let outcome = dispatch(&mut state, &request("ipc.handshake", attempt, bad.clone()));
        assert!(matches!(outcome, Dispatch::Reply(_)), "attempt {attempt}");
    }
    let last = dispatch(&mut state, &request("ipc.handshake", 5, bad));
    assert!(
        matches!(last, Dispatch::Shutdown(_)),
        "fifth failure closes: {last:?}"
    );
}

#[test]
fn register_archive_engine_rejects_invalid_plugin_ids() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    for (id, plugin_id) in [(30u64, "Bad.Id"), (31, "a"), (32, "x/y")] {
        let outcome = dispatch(
            &mut state,
            &request(
                "register_archive_engine",
                id,
                json!({
                    "pluginId": plugin_id,
                    "pipeName": "simplefile-test-unused-pipe",
                    "formats": [{
                        "extension": ".validation",
                        "canList": true,
                        "canExtract": true,
                        "canCreate": false,
                        "canModify": false,
                        "engineName": "Validation"
                    }]
                }),
            ),
        );
        let Dispatch::Reply(response) = outcome else {
            panic!("{plugin_id:?} must be rejected without touching the pipe");
        };
        let error = response.error.expect("invalid plugin id is an error");
        assert_eq!(error.code, ERR_INVALID_PARAMS, "{plugin_id:?}");
        assert_eq!(
            error.message,
            "invalid params: pluginId must match ^[a-z0-9][a-z0-9.-]{1,63}$"
        );
    }
}

#[test]
fn archive_entry_shell_calls_and_mutations_run_on_the_general_lane() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let root = std::env::temp_dir().join(format!(
        "simplefile-service-dispatch-lanes-{}",
        simplefile_core::utils::generate_operation_id()
    ));
    fs::create_dir_all(&root).unwrap();
    let archive = root.join("x.zip");
    fs::write(&archive, b"not opened").unwrap();
    let entry = format!(r"{}\docs\a.txt", archive.display());
    let folder = format!(r"{}\docs", archive.display());

    let cases = [
        ("open_file", json!({ "path": entry })),
        ("reveal_in_folder", json!({ "path": entry })),
        (
            "open_file_with",
            json!({ "path": entry, "application": "notepad.exe" }),
        ),
        ("create_directory", json!({ "path": folder, "name": "new" })),
        ("create_file", json!({ "path": folder, "name": "n.txt" })),
        ("rename_entry", json!({ "path": entry, "newName": "b.txt" })),
    ];
    for (index, (method, params)) in cases.into_iter().enumerate() {
        // The job is dropped unrun, so nothing is launched or changed.
        match dispatch(&mut state, &request(method, 40 + index as u64, params)) {
            Dispatch::Blocking { job, .. } => {
                assert_eq!(job.lane(), BlockingLane::General, "{method}");
            }
            other => panic!("{method} on an archive entry must leave the session loop: {other:?}"),
        }
    }

    let _ = fs::remove_dir_all(root);
}

/// A call that touches the disk runs off the session loop, local paths too:
/// a path on a share that stopped answering, or a drive that sleeps, held
/// the loop, and with it every other request of the session, Cancel
/// included.
#[test]
fn filesystem_and_shell_calls_leave_the_session_loop() {
    let mut state = SessionState {
        handshake_done: true,
        ..SessionState::default()
    };
    let root = std::env::temp_dir().join(format!(
        "simplefile-service-dispatch-local-lanes-{}",
        simplefile_core::utils::generate_operation_id()
    ));
    fs::create_dir_all(&root).unwrap();
    let file = root.join("a.txt");
    fs::write(&file, b"a").unwrap();
    let folder = root.to_string_lossy().into_owned();
    let file = file.to_string_lossy().into_owned();

    let cases = [
        ("open_file", json!({ "path": file })),
        ("reveal_in_folder", json!({ "path": file })),
        (
            "open_file_with",
            json!({ "path": file, "application": "notepad.exe" }),
        ),
        (
            "open_external_url",
            json!({ "url": "https://example.com/" }),
        ),
        ("open_terminal", json!({ "path": folder })),
        ("open_powershell_admin", json!({ "path": folder })),
        ("create_directory", json!({ "path": folder, "name": "new" })),
        ("create_file", json!({ "path": folder, "name": "n.txt" })),
        ("get_link_info", json!({ "path": file })),
        (
            "create_link",
            json!({ "kind": "hard", "target": file, "linkPath": format!("{folder}/b.txt") }),
        ),
        (
            "create_shortcut",
            json!({ "path": folder, "name": "s.lnk", "targetPath": file }),
        ),
        ("rename_entry", json!({ "path": file, "newName": "b.txt" })),
        (
            "batch_rename",
            json!({ "entries": [{ "path": file, "new_name": "c.txt" }] }),
        ),
        ("get_entry_info", json!({ "path": file })),
        ("list_subdirectories", json!({ "path": folder })),
    ];
    for (index, (method, params)) in cases.into_iter().enumerate() {
        // The job is dropped unrun, so nothing is launched or changed.
        match dispatch(&mut state, &request(method, 60 + index as u64, params)) {
            Dispatch::Blocking { job, .. } => {
                assert_eq!(job.lane(), BlockingLane::General, "{method}");
            }
            other => panic!("{method} must leave the session loop: {other:?}"),
        }
    }
    assert!(std::path::Path::new(&file).exists(), "a job ran");
    let _ = fs::remove_dir_all(root);
}

/// The core crate names the data folder and the protocol crate names the
/// service to its clients. They are one identifier defined in two crates,
/// because the published protocol crate cannot depend on the core.
#[test]
fn core_and_protocol_agree_on_the_app_identifier() {
    assert_eq!(
        simplefile_core::APP_IDENTIFIER,
        simplefile_ipc::APP_IDENTIFIER
    );
}

/// The flag of a dispatched folder metrics request.
fn folder_metrics_flag(
    state: &mut SessionState,
    id: u64,
    path: &str,
) -> std::sync::Arc<std::sync::atomic::AtomicBool> {
    match dispatch(
        state,
        &request("get_folder_metrics", id, json!({ "path": path })),
    ) {
        Dispatch::GetFolderMetrics { cancel, .. } => cancel,
        _ => panic!("get_folder_metrics dispatches a folder metrics job"),
    }
}

fn authenticated_state() -> SessionState {
    SessionState {
        handshake_done: true,
        ..SessionState::default()
    }
}

#[test]
fn cancelling_folder_metrics_for_one_folder_leaves_another_folders_request_running() {
    use std::sync::atomic::Ordering;
    let mut state = authenticated_state();
    let photos = folder_metrics_flag(&mut state, 1, r"C:\Photos");
    let music = folder_metrics_flag(&mut state, 2, r"C:\Music");

    // The older request is the one the client gave up on.
    let reply = dispatch(
        &mut state,
        &request("cancel_folder_metrics", 3, json!({ "path": r"C:\Photos" })),
    );

    assert!(matches!(reply, Dispatch::Reply(_)));
    assert!(photos.load(Ordering::Relaxed));
    assert!(!music.load(Ordering::Relaxed));
}

#[test]
fn cancelling_folder_metrics_without_a_folder_stops_every_request() {
    use std::sync::atomic::Ordering;
    let mut state = authenticated_state();
    let photos = folder_metrics_flag(&mut state, 1, r"C:\Photos");
    let music = folder_metrics_flag(&mut state, 2, r"C:\Music");

    // A client of an earlier version sends no parameters at all.
    for (id, params) in [(3, Value::Null), (4, json!({}))] {
        let reply = dispatch(&mut state, &request("cancel_folder_metrics", id, params));
        assert!(matches!(reply, Dispatch::Reply(_)));
    }

    assert!(photos.load(Ordering::Relaxed));
    assert!(music.load(Ordering::Relaxed));
}

fn label_ids(path: &std::path::Path) -> Vec<i64> {
    simplefile_core::tags::get_tags_for_path(path.to_string_lossy().into_owned())
        .expect("labels of a path")
        .into_iter()
        .map(|tag| tag.id)
        .collect()
}

/// Labels are stored by path. A renamed file used to lose its labels, which
/// stayed behind under the old name.
#[test]
fn a_rename_carries_the_labels_and_a_permanent_delete_removes_them() {
    let _lock = METADATA_DB.blocking_lock();
    let db_path = temp_file("labels-db", b"");
    fs::remove_file(&db_path).expect("remove seed temp file");
    let _env = EnvVarGuard::set("SIMPLEFILE_METADATA_DB", &db_path);
    let mut state = authenticated_state();

    let folder = db_path.with_extension("labels");
    fs::create_dir_all(folder.join("album")).expect("create a folder");
    let report = folder.join("report.txt");
    let photo = folder.join("album").join("photo.jpg");
    fs::write(&report, b"report").expect("write a file");
    fs::write(&photo, b"photo").expect("write a file in the folder");
    let label = simplefile_core::tags::create_tag("Red".into(), "#ff0000".into())
        .expect("create a label")
        .id;
    for path in [&report, &photo] {
        simplefile_core::tags::set_tags_for_path(path.to_string_lossy().into_owned(), vec![label])
            .expect("label a file");
    }

    // A file, renamed.
    let renamed = reply(dispatch(
        &mut state,
        &request(
            "rename_entry",
            1,
            json!({ "path": report, "newName": "final.txt" }),
        ),
    ));
    assert!(renamed.error.is_none(), "{:?}", renamed.error);
    assert_eq!(label_ids(&folder.join("final.txt")), vec![label]);
    assert!(label_ids(&report).is_empty());

    // A folder, renamed: the labelled file inside it follows.
    let renamed = reply(dispatch(
        &mut state,
        &request(
            "rename_entry",
            2,
            json!({ "path": folder.join("album"), "newName": "pictures" }),
        ),
    ));
    assert!(renamed.error.is_none(), "{:?}", renamed.error);
    let moved_photo = folder.join("pictures").join("photo.jpg");
    assert_eq!(label_ids(&moved_photo), vec![label]);
    assert!(label_ids(&photo).is_empty());

    // Deleted for good: nothing is left for a later file of that name.
    let deleted = reply(dispatch(
        &mut state,
        &request(
            "delete_entry",
            3,
            json!({ "path": folder.join("pictures") }),
        ),
    ));
    assert!(deleted.error.is_none(), "{:?}", deleted.error);
    assert!(label_ids(&moved_photo).is_empty());
    assert_eq!(label_ids(&folder.join("final.txt")), vec![label]);

    let _ = fs::remove_dir_all(folder);
    let _ = fs::remove_file(db_path);
}

#[test]
fn a_move_result_names_the_paths_it_moved() {
    use crate::progress::{TransferChanges, TransferResult};
    let whole = TransferResult {
        revision: None,
        streams_omitted: false,
        source: "/from/album".into(),
        destination: "/to/album".into(),
        changes: None,
    };
    assert_eq!(
        whole.moved_paths(),
        vec![("/from/album".to_string(), "/to/album".to_string())]
    );

    // A merge moved the files it lists and nothing else.
    let merged = TransferResult {
        revision: None,
        streams_omitted: false,
        source: "/from/album".into(),
        destination: "/to/album".into(),
        changes: Some(TransferChanges {
            files: vec!["a.jpg".into(), "2025/b.jpg".into()],
            ..TransferChanges::default()
        }),
    };
    let moved = merged.moved_paths();
    assert_eq!(moved.len(), 2);
    assert_eq!(
        std::path::Path::new(&moved[1].0),
        std::path::Path::new("/from/album").join("2025/b.jpg")
    );
    assert_eq!(
        std::path::Path::new(&moved[1].1),
        std::path::Path::new("/to/album").join("2025/b.jpg")
    );
}
