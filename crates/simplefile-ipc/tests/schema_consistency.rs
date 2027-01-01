use serde_json::{Map, Value};
use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

fn schema_dir() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../ipc/schema/v1")
}

fn read_json(name: &str) -> Value {
    let path = schema_dir().join(name);
    let text = fs::read_to_string(&path).unwrap_or_else(|error| {
        panic!("failed to read {}: {error}", path.display());
    });
    serde_json::from_str(&text).unwrap_or_else(|error| {
        panic!("invalid JSON {}: {error}", path.display());
    })
}

fn object<'a>(value: &'a Value, label: &str) -> &'a Map<String, Value> {
    value
        .as_object()
        .unwrap_or_else(|| panic!("{label} must be an object"))
}

#[test]
fn protocol_constants_match_schema() {
    let protocol = read_json("protocol.json");
    assert_eq!(
        protocol["protocolVersion"],
        simplefile_ipc::PROTOCOL_VERSION
    );
    assert_eq!(protocol["jsonrpc"], simplefile_ipc::JSONRPC_VERSION);
    assert_eq!(
        protocol["transport"]["maxFrameBytes"],
        simplefile_ipc::MAX_FRAME_BYTES
    );
    assert_eq!(
        protocol["errors"]["application"]["code"],
        simplefile_ipc::ERR_APPLICATION
    );
    assert_eq!(
        protocol["errors"]["hostOwned"]["code"],
        simplefile_ipc::ERR_HOST_OWNED
    );
    assert_eq!(
        protocol["handshake"]["method"],
        simplefile_ipc::HANDSHAKE_METHOD
    );
    assert!(!protocol["cancellation"]["jsonrpcCancel"].as_bool().unwrap());
}

#[test]
fn pilot_methods_have_a_separate_handshake_count_and_dispatch_set() {
    let commands = read_json("commands.json");
    let pilot = object(&commands["pilotMethods"], "pilotMethods");
    assert_eq!(pilot.len(), simplefile_ipc::PILOT_DOMAIN_METHOD_COUNT);
    assert_eq!(pilot.len(), simplefile_ipc::PILOT_DOMAIN_METHODS.len());
    for name in pilot.keys() {
        assert!(simplefile_ipc::is_pilot_method(name));
        assert!(!simplefile_ipc::is_domain_method(name));
        assert!(!simplefile_ipc::is_control_method(name));
        assert!(commands["methods"].get(name).is_none());
    }
    let moved = read_json("goldens/local-move.json");
    assert_eq!(
        moved["submit"]["method"],
        simplefile_ipc::METHOD_SUBMIT_LOCAL_MOVE
    );
    assert_eq!(moved["completed"]["result"]["reason"], "moved");
    let folder = read_json("goldens/local-folder.json");
    assert_eq!(
        folder["submit"]["method"],
        simplefile_ipc::METHOD_SUBMIT_LOCAL_FOLDER
    );
    assert_eq!(folder["completed"]["result"]["reason"], "folderCreated");
    assert_eq!(folder["completed"]["result"]["undoEligible"], false);
    let replaced = read_json("goldens/local-replace.json");
    assert_eq!(
        replaced["submit"]["method"],
        simplefile_ipc::METHOD_SUBMIT_LOCAL_REPLACE
    );
    let reviewed = &replaced["submit"]["params"];
    assert_ne!(reviewed["sourceRevision"], reviewed["existingRevision"]);
    assert_eq!(replaced["completed"]["result"]["reason"], "published");
    let examples = read_json("goldens/local-copy-receipt.json");
    for request in ["submit", "lookup", "acknowledge"] {
        assert!(simplefile_ipc::is_pilot_method(
            examples[request]["method"].as_str().unwrap()
        ));
    }
    let snapshot = read_json("goldens/local-copy-snapshot.json");
    assert_eq!(
        snapshot["request"]["method"],
        simplefile_ipc::METHOD_GET_LOCAL_COPY_SNAPSHOT
    );
    assert!(simplefile_ipc::is_pilot_method(
        simplefile_ipc::METHOD_GET_LOCAL_COPY_SNAPSHOT
    ));
    for phase in ["proposed", "accepted"] {
        assert_eq!(snapshot[phase]["result"].get("receipt"), Some(&Value::Null));
    }
    for phase in ["terminal", "projected"] {
        assert_eq!(
            snapshot[phase]["result"]["receipt"],
            examples["completed"]["result"]
        );
    }
}

#[test]
fn commands_cover_domain_methods_plus_handshake() {
    let commands = read_json("commands.json");
    assert_eq!(
        commands["domainMethodCount"],
        simplefile_ipc::DOMAIN_METHOD_COUNT
    );
    let methods = object(&commands["methods"], "methods");
    assert!(methods.contains_key(simplefile_ipc::HANDSHAKE_METHOD));
    let domain: Vec<_> = methods
        .keys()
        .filter(|name| !name.starts_with("ipc."))
        .collect();
    assert_eq!(domain.len(), simplefile_ipc::DOMAIN_METHOD_COUNT);
    let schema_domain: HashSet<&str> = domain.iter().map(|name| name.as_str()).collect();
    let generated_domain: HashSet<&str> = simplefile_ipc::DOMAIN_METHODS.iter().copied().collect();
    assert_eq!(schema_domain, generated_domain);
    assert!(simplefile_ipc::is_domain_method("get_home_dir"));
    assert!(!simplefile_ipc::is_domain_method(
        simplefile_ipc::HANDSHAKE_METHOD
    ));
    assert!(methods["list_directory"]["params"]
        .as_object()
        .unwrap()
        .contains_key("path"));
    assert!(methods["list_directory"]["params"]
        .as_object()
        .unwrap()
        .contains_key("finalEntries"));
    assert!(!methods["list_directory"]["params"]
        .as_object()
        .unwrap()
        .contains_key("onChunk"));
    assert_eq!(
        methods["select_directory"]["hostOwned"].as_bool(),
        Some(true)
    );
    for name in [
        "copy_entry",
        "move_entry",
        "cancel_count_items",
        "show_main_window",
    ] {
        assert_eq!(
            methods[name]["compatOnly"].as_bool(),
            Some(true),
            "{name} should be marked compatOnly"
        );
    }
    assert_eq!(methods["copy_entry"]["legacy"].as_bool(), Some(true));
    assert_eq!(methods["move_entry"]["legacy"].as_bool(), Some(true));
    assert_eq!(
        methods["show_main_window"]["hostOwned"].as_bool(),
        Some(true)
    );
}

#[test]
fn events_include_progress_search_and_listing_chunks() {
    let events = read_json("events.json");
    let emitted = object(&events["emitted"], "emitted");
    for name in [
        simplefile_ipc::FILE_CHANGE,
        simplefile_ipc::OPERATION_PROGRESS,
        simplefile_ipc::SEARCH_RESULTS_BATCH,
        simplefile_ipc::SEARCH_COMPLETE,
        simplefile_ipc::UPDATE_CHUNK,
        simplefile_ipc::LIST_DIRECTORY_CHUNK,
    ] {
        assert!(emitted.contains_key(name), "missing emitted event {name}");
    }
    // Only what the service emits: the retired app's event names and
    // app.restart-required, which nothing sends, are gone.
    let mut sections: Vec<&str> = object(&events, "events.json")
        .keys()
        .map(String::as_str)
        .collect();
    sections.sort_unstable();
    assert_eq!(sections, ["emitted", "protocolVersion"]);
}

#[test]
fn nested_request_goldens_use_snake_case() {
    let search = read_json("goldens/search_files.request.json");
    let options = object(&search["params"]["options"], "search options");
    assert!(options.contains_key("search_path"));
    assert!(options.contains_key("search_id"));
    assert!(!options.contains_key("searchPath"));

    let batch = read_json("goldens/batch_rename.request.json");
    let entry = object(&batch["params"]["entries"][0], "rename entry");
    assert!(entry.contains_key("new_name"));
    assert!(!entry.contains_key("newName"));

    let folder = read_json("goldens/save_smart_folder.request.json");
    let search_options = object(
        &folder["params"]["folder"]["search_options"],
        "smart folder search_options",
    );
    assert!(search_options.contains_key("search_path"));
}

#[test]
fn error_and_progress_goldens_preserve_ids_and_prefixes() {
    let conflict = read_json("goldens/conflict.error.json");
    assert_eq!(conflict["error"]["code"], simplefile_ipc::ERR_APPLICATION);
    assert!(conflict["error"]["message"]
        .as_str()
        .unwrap()
        .starts_with(simplefile_ipc::PREFIX_CONFLICT));

    let trash = read_json("goldens/trash_unavailable.error.json");
    assert!(trash["error"]["message"]
        .as_str()
        .unwrap()
        .starts_with(simplefile_ipc::PREFIX_TRASH_UNAVAILABLE));

    let elevation = read_json("goldens/needs_elevation.error.json");
    assert_eq!(elevation["error"]["code"], simplefile_ipc::ERR_APPLICATION);
    assert!(elevation["error"]["message"]
        .as_str()
        .unwrap()
        .starts_with(simplefile_ipc::PREFIX_NEEDS_ELEVATION));

    let host_owned = read_json("goldens/host_owned.error.json");
    assert_eq!(host_owned["error"]["code"], simplefile_ipc::ERR_HOST_OWNED);

    let progress = read_json("goldens/operation-progress.event.json");
    assert!(progress.get("id").is_none());
    assert_eq!(progress["method"], simplefile_ipc::OPERATION_PROGRESS);
    assert!(progress["params"]["operation_id"].as_str().is_some());

    let chunk = read_json("goldens/update-chunk.event.json");
    assert!(chunk["params"].as_array().unwrap().len() == 2);

    let listing = read_json("goldens/list_directory.chunk.event.json");
    assert_eq!(listing["method"], simplefile_ipc::LIST_DIRECTORY_CHUNK);
    assert!(listing["params"]["requestId"].is_number());
    assert!(listing["params"]["chunk_index"].is_number());

    let entry = read_json("goldens/file-entry.result.json");
    assert!(entry.get("itemCount").is_none());
}

#[test]
fn golden_directory_is_present() {
    let dir = schema_dir().join("goldens");
    assert!(Path::new(&dir).is_dir());
    let count = fs::read_dir(&dir).unwrap().count();
    assert!(count >= 12, "expected at least 12 goldens, found {count}");
}
