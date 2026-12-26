use super::io::{
    encode_json_payload_with_limit, read_frame, writer_loop, OutboundFrame, OUTBOUND_QUEUE_CAPACITY,
};
use super::*;
use serde_json::{json, Value};
use simplefile_ipc::frame::{decode_length, encode_frame};
use simplefile_ipc::rpc::JsonRpcRequest;
use simplefile_ipc::{
    BINARY_FRAME_MAGIC, BINARY_LIST_DIRECTORY_CHUNK, BINARY_LIST_DIRECTORY_RESULT,
    HANDSHAKE_METHOD, HEALTH_METHOD, LIST_DIRECTORY_CHUNK, PREFIX_RESULT_TOO_LARGE,
    PROTOCOL_VERSION,
};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll};
use tokio::io::{duplex, AsyncWrite, AsyncWriteExt};
use tokio::sync::mpsc;

#[tokio::test]
async fn explorer_browser_drops_framed_transfers_before_reading_their_parts() {
    let frame = encode_frame(transfer_request::MAGIC).unwrap();
    let state = SessionState {
        explorer_browser: true,
        handshake_done: true,
        ..SessionState::default()
    };
    let error = serve_connection(&frame[..], tokio::io::sink(), state)
        .await
        .unwrap_err();
    assert_eq!(error, "The Explorer browser refuses framed transfers");
}

#[tokio::test]
async fn stalled_login_reply_releases_the_writer_at_the_original_deadline() {
    let (mut reader, stream) = duplex(1);
    let writer = spawn_writer(stream);
    let response = JsonRpcResponse::error(None, simplefile_ipc::ERR_PARSE, "bad login".to_string());
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_millis(25);
    let result = write_response(&writer, &response, Some(deadline)).await;
    writer.close();
    assert_eq!(result.unwrap_err(), "Engine handshake expired");
    let mut buffered = Vec::new();
    tokio::time::timeout(
        std::time::Duration::from_secs(2),
        tokio::io::AsyncReadExt::read_to_end(&mut reader, &mut buffered),
    )
    .await
    .expect("writer kept a timed-out connection open")
    .unwrap();
}

#[derive(Clone, Default)]
struct RecordingWriter {
    writes: Arc<Mutex<Vec<Vec<u8>>>>,
}

impl AsyncWrite for RecordingWriter {
    fn poll_write(
        self: Pin<&mut Self>,
        _cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<std::io::Result<usize>> {
        self.writes.lock().unwrap().push(buf.to_vec());
        Poll::Ready(Ok(buf.len()))
    }

    fn poll_flush(self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        Poll::Ready(Ok(()))
    }

    fn poll_shutdown(self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        Poll::Ready(Ok(()))
    }
}

async fn send_request(client: &mut tokio::io::DuplexStream, method: &str, id: u64, params: Value) {
    let request = JsonRpcRequest {
        jsonrpc: "2.0".into(),
        id: Some(json!(id)),
        method: method.into(),
        params: Some(params),
    };
    let payload = serde_json::to_vec(&request).unwrap();
    let frame = encode_frame(&payload).unwrap();
    client.write_all(&frame).await.unwrap();
}

async fn call(client: &mut tokio::io::DuplexStream, method: &str, id: u64, params: Value) -> Value {
    send_request(client, method, id, params).await;
    let response = read_frame(client).await.unwrap();
    serde_json::from_slice(&response).unwrap()
}

#[tokio::test]
async fn writer_loop_batches_ready_frames() {
    let writer = RecordingWriter::default();
    let writes = writer.writes.clone();
    let (sender, receiver) = mpsc::channel(OUTBOUND_QUEUE_CAPACITY);

    sender
        .send(OutboundFrame {
            payload: b"alpha".to_vec(),
            ack: None,
        })
        .await
        .unwrap();
    sender
        .send(OutboundFrame {
            payload: b"bravo".to_vec(),
            ack: None,
        })
        .await
        .unwrap();
    drop(sender);

    writer_loop(writer, receiver).await.unwrap();

    let writes = writes.lock().unwrap();
    assert_eq!(writes.len(), 1);
    let batch = &writes[0];
    let first_len = decode_length(batch[0..4].try_into().unwrap()).unwrap() as usize;
    assert_eq!(&batch[4..4 + first_len], b"alpha");
    let second_start = 4 + first_len;
    let second_len =
        decode_length(batch[second_start..second_start + 4].try_into().unwrap()).unwrap() as usize;
    assert_eq!(
        &batch[second_start + 4..second_start + 4 + second_len],
        b"bravo"
    );
}

#[test]
fn oversized_json_response_preserves_request_id() {
    let response = JsonRpcResponse::result(Some(json!(42)), json!({ "data": "large" }));

    let payload = encode_json_payload_with_limit(&response, 24).expect("encode oversize error");
    let value: Value = serde_json::from_slice(&payload).expect("parse oversize error");

    assert_eq!(value["id"], json!(42));
    assert!(value["error"]["message"]
        .as_str()
        .expect("error message")
        .contains(PREFIX_RESULT_TOO_LARGE));
}

#[tokio::test]
async fn duplex_health_and_home_dir() {
    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let server = tokio::spawn(serve_connection(
        server_read,
        server_write,
        SessionState {
            expected_token: Some("dev".to_string()),
            ..SessionState::default()
        },
    ));

    let handshake = call(
        &mut client,
        HANDSHAKE_METHOD,
        1,
        json!({
            "protocolVersion": PROTOCOL_VERSION,
            "clientName": "test",
            "authToken": "dev"
        }),
    )
    .await;
    assert_eq!(handshake["result"]["protocolVersion"], PROTOCOL_VERSION);

    let health = call(&mut client, HEALTH_METHOD, 2, json!({})).await;
    assert_eq!(health["result"]["ok"], true);

    let home = call(&mut client, "get_home_dir", 3, json!({})).await;
    assert!(home["result"].as_str().unwrap().len() > 1);

    let dir = std::env::temp_dir();
    let listing = call(
        &mut client,
        "list_directory",
        4,
        json!({ "path": dir.to_string_lossy() }),
    )
    .await;
    // One or more chunk notifications may arrive before the result.
    let mut message = listing;
    while message.get("method").and_then(Value::as_str) == Some(LIST_DIRECTORY_CHUNK) {
        message = {
            let response = read_frame(&mut client).await.unwrap();
            serde_json::from_slice(&response).unwrap()
        };
    }
    assert!(message["result"]["path"].as_str().is_some());
    assert!(message["result"]["entries"].is_array());

    let _ = call(&mut client, "ipc.shutdown", 5, json!({})).await;
    let _ = server.await;
}

#[tokio::test]
async fn binary_hot_frames_emit_listing_chunks_and_result() {
    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let server = tokio::spawn(serve_connection(
        server_read,
        server_write,
        SessionState {
            expected_token: Some("dev".to_string()),
            ..SessionState::default()
        },
    ));

    let handshake = call(
        &mut client,
        HANDSHAKE_METHOD,
        1,
        json!({
            "protocolVersion": PROTOCOL_VERSION,
            "clientName": "test",
            "authToken": "dev",
            "binaryHotFrames": true
        }),
    )
    .await;
    assert_eq!(handshake["result"]["binaryHotFrames"], true);

    send_request(
        &mut client,
        "list_directory",
        2,
        json!({ "path": std::env::temp_dir().to_string_lossy() }),
    )
    .await;

    let mut saw_chunk = false;
    let mut saw_result = false;
    for _ in 0..32 {
        let frame = read_frame(&mut client).await.unwrap();
        assert!(frame.starts_with(&BINARY_FRAME_MAGIC));
        match frame.get(5).copied() {
            Some(BINARY_LIST_DIRECTORY_CHUNK) => saw_chunk = true,
            Some(BINARY_LIST_DIRECTORY_RESULT) => {
                saw_result = true;
                break;
            }
            tag => panic!("unexpected binary listing frame tag {tag:?}"),
        }
    }

    assert!(saw_chunk);
    assert!(saw_result);

    let _ = call(&mut client, "ipc.shutdown", 3, json!({})).await;
    let _ = server.await;
}

#[tokio::test]
async fn session_cache_serves_repeated_listings_and_invalidates_on_file_mutation() {
    let temp_root = std::env::temp_dir().join(format!(
        "simplefile-session-cache-e2e-{}",
        crate::progress::generate_transfer_operation_id()
    ));
    std::fs::create_dir_all(&temp_root).unwrap();
    let initial_file = temp_root.join("alpha.txt");
    std::fs::write(&initial_file, b"hello").unwrap();

    let state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    let cache_handle = state.cache.clone();

    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let server = tokio::spawn(serve_connection(server_read, server_write, state));

    let _ = call(
        &mut client,
        HANDSHAKE_METHOD,
        1,
        json!({
            "protocolVersion": PROTOCOL_VERSION,
            "clientName": "test",
            "authToken": "dev"
        }),
    )
    .await;

    async fn read_listing_response(client: &mut tokio::io::DuplexStream) -> Value {
        loop {
            let raw = read_frame(client).await.unwrap();
            let msg: Value = serde_json::from_slice(&raw).unwrap();
            if msg.get("method").and_then(Value::as_str) != Some(LIST_DIRECTORY_CHUNK) {
                return msg;
            }
        }
    }

    // First listing populates the session cache
    send_request(
        &mut client,
        "list_directory",
        2,
        json!({ "path": temp_root.to_string_lossy() }),
    )
    .await;
    let first = read_listing_response(&mut client).await;
    assert_eq!(first["result"]["entries"].as_array().unwrap().len(), 1);
    assert_eq!(cache_handle.directory_listing_stats().count, 1);

    // Second listing hits the session cache
    send_request(
        &mut client,
        "list_directory",
        3,
        json!({ "path": temp_root.to_string_lossy() }),
    )
    .await;
    let second = read_listing_response(&mut client).await;
    assert_eq!(second["result"]["entries"].as_array().unwrap().len(), 1);
    assert!(cache_handle.directory_listing_stats().hits >= 1);

    // Folder metrics caches both metrics and subdirectories
    let metrics = call(
        &mut client,
        "get_folder_metrics",
        4,
        json!({ "path": temp_root.to_string_lossy() }),
    )
    .await;
    assert_eq!(metrics["result"]["size"], 5);
    assert_eq!(cache_handle.folder_metrics_stats().count, 1);

    // Creating a new file via IPC selectively invalidates parent directory listing and folder metrics
    let created = call(
        &mut client,
        "create_file",
        5,
        json!({ "path": temp_root.to_string_lossy(), "name": "bravo.txt" }),
    )
    .await;
    assert!(created.get("error").is_none());
    assert_eq!(cache_handle.directory_listing_stats().count, 0);
    assert_eq!(cache_handle.folder_metrics_stats().count, 0);

    // Subsequent listing reflects the newly created file
    send_request(
        &mut client,
        "list_directory",
        6,
        json!({ "path": temp_root.to_string_lossy() }),
    )
    .await;
    let third = read_listing_response(&mut client).await;
    assert_eq!(third["result"]["entries"].as_array().unwrap().len(), 2);

    let _ = call(&mut client, "ipc.shutdown", 7, json!({})).await;
    let _ = server.await;
    let _ = std::fs::remove_dir_all(&temp_root);
}

async fn serve_test_session() -> (
    tokio::io::DuplexStream,
    tokio::task::JoinHandle<Result<(), String>>,
) {
    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let server = tokio::spawn(serve_connection(
        server_read,
        server_write,
        SessionState {
            expected_token: Some("dev".to_string()),
            ..SessionState::default()
        },
    ));
    let handshake = call(
        &mut client,
        HANDSHAKE_METHOD,
        1,
        json!({
            "protocolVersion": PROTOCOL_VERSION,
            "clientName": "test",
            "authToken": "dev"
        }),
    )
    .await;
    assert_eq!(handshake["result"]["protocolVersion"], PROTOCOL_VERSION);
    (client, server)
}

/// A watch whose folders take their time to open (a share slow to answer)
/// no longer holds the session: the session read no further request until
/// the watcher's thread had opened them.
#[tokio::test]
async fn a_slow_watch_does_not_hold_the_session() {
    let (mut client, _server) = serve_test_session().await;
    let answer = crate::watcher::test_hold::hold_next();

    send_request(
        &mut client,
        "watch_directory",
        2,
        json!({ "paths": ["/slow"] }),
    )
    .await;
    send_request(&mut client, "health", 3, json!({})).await;

    let health = read_response_with_id(&mut client, 3, std::time::Duration::from_secs(5)).await;
    assert!(
        health.is_some(),
        "health was not answered while the watch was opening"
    );
    answer.send(Ok(())).unwrap();
    let watched = read_response_with_id(&mut client, 2, std::time::Duration::from_secs(5))
        .await
        .expect("the watch is answered once its folders are open");
    assert!(watched.get("error").is_none(), "{watched}");
}

/// Reads frames until the response carrying `id` arrives, or the deadline passes.
async fn read_response_with_id(
    client: &mut tokio::io::DuplexStream,
    id: u64,
    timeout: std::time::Duration,
) -> Option<Value> {
    let deadline = tokio::time::Instant::now() + timeout;
    loop {
        match tokio::time::timeout_at(deadline, read_frame(client)).await {
            Ok(Ok(payload)) => {
                let message: Value = serde_json::from_slice(&payload).unwrap();
                if message.get("id") == Some(&json!(id)) {
                    return Some(message);
                }
            }
            _ => return None,
        }
    }
}

fn scratch_dir(label: &str) -> std::path::PathBuf {
    let dir = std::env::temp_dir().join(format!(
        "sumafile_session_{label}_{}_{}",
        std::process::id(),
        simplefile_core::utils::generate_operation_id()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn duplicate_check_responds_through_session_loop() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("dup");
    std::fs::write(dir.join("a.txt"), b"same").unwrap();
    std::fs::write(dir.join("b.txt"), b"same").unwrap();

    send_request(
        &mut client,
        "duplicate_check",
        2,
        json!({ "directory": dir.to_string_lossy(), "operationId": "dup-1", "minSize": 0 }),
    )
    .await;
    let response = read_response_with_id(&mut client, 2, std::time::Duration::from_secs(10)).await;
    let _ = std::fs::remove_dir_all(&dir);
    let response = response.expect("duplicate_check never produced a response");
    assert!(response.get("result").is_some(), "{response}");
}

/// A file of a duplicate group as the scan found it.
fn as_scanned(path: &std::path::Path, check_content: bool) -> Value {
    let about = std::fs::metadata(path).unwrap();
    let modified_ms = about
        .modified()
        .unwrap()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_millis() as u64;
    json!({
        "path": path.to_string_lossy(),
        "size": about.len(),
        "modifiedMs": modified_ms,
        "checkContent": check_content,
    })
}

/// Verifying or acting on duplicates can require reading gigabytes. Each
/// action can be cancelled by its own ID or by cancelling all duplicate work.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_cancel_stops_a_duplicate_verify_and_a_hard_link_replace() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("dup-act");
    let keep = dir.join("a.txt");
    let copy = dir.join("b.txt");
    std::fs::write(&keep, b"same").unwrap();
    std::fs::write(&copy, b"same").unwrap();
    let group = json!({
        "hash": "not read yet",
        "keep": [as_scanned(&keep, true)],
        "actOn": [as_scanned(&copy, false)],
    });

    // The verify waits, as on a large file, and is cancelled by its ID.
    let release = crate::dispatch::duplicate_action_hold::hold_next();
    send_request(
        &mut client,
        "duplicate_verify",
        2,
        json!({ "groups": [group.clone()], "operationId": "verify-1" }),
    )
    .await;
    let cancel = call_skipping_notifications(
        &mut client,
        "cancel_duplicate_check",
        3,
        json!({ "operationId": "verify-1" }),
    )
    .await;
    assert!(cancel.get("error").is_none(), "{cancel}");
    let _ = release.send(());
    let verified = read_response_with_id(&mut client, 2, std::time::Duration::from_secs(10))
        .await
        .expect("duplicate_verify never replied");
    assert!(
        verified["error"]["message"]
            .as_str()
            .is_some_and(|message| message.contains("cancelled")),
        "{verified}"
    );

    // The replace, sent with no ID, stops on a cancel of every check, and
    // the copy stays a file of its own. Both hold the same bytes, so only
    // their identities tell a link from none.
    let group = json!({
        "hash": "found by the scan",
        "keep": [as_scanned(&keep, false)],
        "actOn": [as_scanned(&copy, false)],
    });
    let release = crate::dispatch::duplicate_action_hold::hold_next();
    send_request(
        &mut client,
        "duplicate_hard_link",
        4,
        json!({ "group": group }),
    )
    .await;
    let cancel =
        call_skipping_notifications(&mut client, "cancel_duplicate_check", 5, json!({})).await;
    assert!(cancel.get("error").is_none(), "{cancel}");
    let _ = release.send(());
    let linked = read_response_with_id(&mut client, 4, std::time::Duration::from_secs(10))
        .await
        .expect("duplicate_hard_link never replied");
    let kept = sumafile_transfer::staging::file_identity(&keep).unwrap();
    let left = sumafile_transfer::staging::file_identity(&copy).unwrap();
    assert_eq!(linked["result"][0]["error"], json!("cancelled"), "{linked}");
    assert!(kept != left, "the copy was linked to the kept file");

    let release = crate::dispatch::duplicate_action_hold::hold_next();
    send_request(
        &mut client,
        "duplicate_remove",
        6,
        json!({ "groups": [group], "permanent": true, "operationId": "remove-1" }),
    )
    .await;
    let cancel = call_skipping_notifications(
        &mut client,
        "cancel_duplicate_check",
        7,
        json!({ "operationId": "remove-1" }),
    )
    .await;
    assert!(cancel.get("error").is_none(), "{cancel}");
    let _ = release.send(());
    let removed = read_response_with_id(&mut client, 6, std::time::Duration::from_secs(10))
        .await
        .expect("duplicate_remove never replied");
    assert_eq!(
        removed["result"][0]["error"],
        json!("cancelled"),
        "{removed}"
    );
    assert_eq!(std::fs::read(&copy).unwrap(), b"same");
    let _ = std::fs::remove_dir_all(&dir);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn disk_cleanup_responds_through_session_loop() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("cleanup");
    std::fs::write(dir.join("a.txt"), b"x").unwrap();

    send_request(
        &mut client,
        "disk_cleanup",
        2,
        json!({ "directory": dir.to_string_lossy(), "operationId": "clean-1" }),
    )
    .await;
    let response = read_response_with_id(&mut client, 2, std::time::Duration::from_secs(10)).await;
    let _ = std::fs::remove_dir_all(&dir);
    let response = response.expect("disk_cleanup never produced a response");
    assert!(response.get("result").is_some(), "{response}");
}

#[tokio::test]
async fn malformed_json_frame_gets_parse_error_and_session_continues() {
    let (mut client, server) = serve_test_session().await;

    let frame = encode_frame(b"{ this is not json").unwrap();
    client.write_all(&frame).await.unwrap();
    let response: Value = serde_json::from_slice(&read_frame(&mut client).await.unwrap()).unwrap();
    assert_eq!(response["error"]["code"], simplefile_ipc::ERR_PARSE);
    assert!(response.get("id").is_none() || response["id"].is_null());

    let health = call(&mut client, HEALTH_METHOD, 2, json!({})).await;
    assert_eq!(health["result"]["ok"], true);

    let _ = call(&mut client, "ipc.shutdown", 3, json!({})).await;
    assert_eq!(server.await.unwrap(), Ok(()));
}

/// An unauthenticated client must not be able to make the service allocate
/// an 80 MiB frame; before the handshake only small frames are accepted.
#[tokio::test]
async fn oversized_frame_before_handshake_closes_the_session() {
    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let server = tokio::spawn(serve_connection(
        server_read,
        server_write,
        SessionState {
            expected_token: Some("dev".to_string()),
            ..SessionState::default()
        },
    ));
    let claimed: u32 = 8 * 1024 * 1024;
    client.write_all(&claimed.to_le_bytes()).await.unwrap();
    let outcome = tokio::time::timeout(std::time::Duration::from_secs(5), server)
        .await
        .expect("server exits instead of waiting for 8 MiB")
        .unwrap();
    let error = outcome.expect_err("oversized pre-handshake frame is an error");
    assert!(error.contains("too large"), "{error}");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn extract_archive_with_operation_id_emits_running_then_completed_for_zip() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("zip_progress");
    std::fs::write(dir.join("a.txt"), b"alpha").unwrap();
    let archive = dir.join("pack.zip");
    simplefile_core::archive::create_archive(
        vec![dir.join("a.txt").to_string_lossy().into_owned()],
        archive.to_string_lossy().into_owned(),
        "zip".to_string(),
    )
    .unwrap();
    let destination = dir.join("out");

    send_request(
        &mut client,
        "extract_archive",
        2,
        json!({
            "archivePath": archive.to_string_lossy(),
            "destination": destination.to_string_lossy(),
            "operationId": "zip-op"
        }),
    )
    .await;
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_secs(10);
    let mut events = Vec::new();
    let response = loop {
        let payload = tokio::time::timeout_at(deadline, read_frame(&mut client))
            .await
            .expect("extract_archive never replied")
            .unwrap();
        let message: Value = serde_json::from_slice(&payload).unwrap();
        if message["method"] == "operation-progress" {
            events.push(message["params"].clone());
        } else if message.get("id") == Some(&json!(2)) {
            break message;
        }
    };
    let extracted = std::fs::read(destination.join("a.txt"));
    let _ = std::fs::remove_dir_all(&dir);

    assert_eq!(response["result"], Value::Null, "{response}");
    assert!(response.get("error").is_none(), "{response}");
    assert_eq!(extracted.unwrap(), b"alpha");
    assert!(events.len() >= 2, "{events:?}");
    assert!(events
        .iter()
        .all(|event| event["operation_id"] == "zip-op"
            && event["operation_type"] == "extract-archive"));
    assert_eq!(events[0]["status"], "running");
    assert_eq!(events[0]["current"], 0);
    assert_eq!(events[0]["total"], 0);
    assert!(
        events.iter().any(|event| event["status"] == "running"
            && event["current"] == 5
            && event["total"] == 5),
        "{events:?}"
    );
    assert_eq!(events.last().unwrap()["status"], "completed");
}

/// No service lib test registers `.7z`, so nothing serves it here: a pane
/// listing of the file or of a folder inside it reports the plugin note,
/// with the options `PaneNavigator` sends and without any.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn list_directory_on_an_unserved_7z_reports_the_plugin_note() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("unserved_7z");
    let archive = dir.join("x.7z");
    std::fs::write(&archive, b"not read without an engine").unwrap();
    let archive_path = archive.to_string_lossy().into_owned();
    let pane_options = json!({
        "mode": "light",
        "finalEntries": false,
        "sortBy": "name",
        "sortAscending": true,
        "includeHidden": true
    });

    let mut id = 1;
    let mut errors = Vec::new();
    for path in [archive_path.clone(), format!("{archive_path}\\docs")] {
        for with_options in [true, false] {
            id += 1;
            let mut params = if with_options {
                pane_options.clone()
            } else {
                json!({})
            };
            params["path"] = json!(path);
            send_request(&mut client, "list_directory", id, params).await;
            let response =
                read_response_with_id(&mut client, id, std::time::Duration::from_secs(10))
                    .await
                    .unwrap_or_else(|| panic!("list_directory {path} never replied"));
            errors.push((
                format!("{path} with options {with_options}"),
                response["error"]["message"].clone(),
            ));
        }
    }
    let _ = std::fs::remove_dir_all(&dir);

    for (described, message) in errors {
        assert_eq!(
            message,
            json!("7-Zip support requires the SumaFile 7-Zip plugin."),
            "{described}"
        );
    }
}

/// Reads frames until one satisfies `wanted`, or the deadline passes.
async fn read_message_where(
    client: &mut tokio::io::DuplexStream,
    timeout: std::time::Duration,
    wanted: impl Fn(&Value) -> bool,
) -> Option<Value> {
    let deadline = tokio::time::Instant::now() + timeout;
    loop {
        match tokio::time::timeout_at(deadline, read_frame(client)).await {
            Ok(Ok(payload)) => {
                let message: Value = serde_json::from_slice(&payload).unwrap();
                if wanted(&message) {
                    return Some(message);
                }
            }
            _ => return None,
        }
    }
}

async fn call_skipping_notifications(
    client: &mut tokio::io::DuplexStream,
    method: &str,
    id: u64,
    params: Value,
) -> Value {
    send_request(client, method, id, params).await;
    read_response_with_id(client, id, std::time::Duration::from_secs(20))
        .await
        .unwrap_or_else(|| panic!("{method} never replied"))
}

fn row_names(page: &Value) -> Vec<String> {
    page["entries"]
        .as_array()
        .expect("a page has entries")
        .iter()
        .map(|entry| entry["name"].as_str().unwrap().to_string())
        .collect()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn listing_view_pages_resorts_and_reports_a_refresh_as_a_delta() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("view");
    for name in ["c.txt", "a.txt", "b.txt", ".hidden"] {
        std::fs::write(dir.join(name), b"x").unwrap();
    }
    std::fs::create_dir(dir.join("Zed")).unwrap();
    let path = dir.to_string_lossy().to_string();

    let opened = call_skipping_notifications(
        &mut client,
        "open_listing_view",
        2,
        json!({ "viewId": "primary", "path": path, "includeHidden": false, "pageSize": 2 }),
    )
    .await;
    let first = &opened["result"];
    assert_eq!(
        (4, 0, 1),
        (
            first["total"].as_u64().unwrap(),
            first["offset"].as_u64().unwrap(),
            first["revision"].as_u64().unwrap()
        )
    );
    assert_eq!(vec!["Zed", "a.txt"], row_names(first));
    // An ordinary folder's rows carry names only; the host rebuilds the paths.
    assert_eq!("", first["entries"][1]["path"].as_str().unwrap());

    let rest = call_skipping_notifications(
        &mut client,
        "get_listing_view_range",
        3,
        json!({ "viewId": "primary", "offset": 2, "count": 10 }),
    )
    .await;
    assert_eq!(vec!["b.txt", "c.txt"], row_names(&rest["result"]));

    // The same view and folder with another order: re-sorted, not enumerated again.
    let resorted = call_skipping_notifications(
        &mut client,
        "open_listing_view",
        4,
        json!({ "viewId": "primary", "path": path, "includeHidden": false, "sortAscending": false, "pageSize": 2, "reuse": true }),
    )
    .await;
    assert_eq!(vec!["Zed", "c.txt"], row_names(&resorted["result"]));
    assert_eq!(2, resorted["result"]["revision"].as_u64().unwrap());
    let positions = call_skipping_notifications(
        &mut client,
        "get_listing_positions",
        41,
        json!({ "viewId": "primary", "names": ["a.txt", "Zed", "gone", "b.txt", "A.txt"] }),
    )
    .await;
    assert_eq!(
        positions["result"],
        json!({ "revision": 2, "total": 4, "positions": [3,0,4,2,4] })
    );

    std::fs::write(dir.join("d.txt"), b"new").unwrap();
    let refreshed = call_skipping_notifications(
        &mut client,
        "refresh_listing_view",
        5,
        json!({ "viewId": "primary" }),
    )
    .await;
    let delta = &refreshed["result"];
    assert!(!delta["reset"].as_bool().unwrap());
    assert_eq!(
        (2, 3, 5),
        (
            delta["base_revision"].as_u64().unwrap(),
            delta["revision"].as_u64().unwrap(),
            delta["total"].as_u64().unwrap()
        )
    );
    let changes = delta["changes"].as_array().unwrap();
    assert_eq!(1, changes.len());
    // Descending: Zed, d.txt, c.txt, b.txt, a.txt.
    assert_eq!(
        ("insert", 1, "d.txt"),
        (
            changes[0]["kind"].as_str().unwrap(),
            changes[0]["index"].as_u64().unwrap(),
            changes[0]["entry"]["name"].as_str().unwrap()
        )
    );

    let closed = call_skipping_notifications(
        &mut client,
        "close_listing_view",
        6,
        json!({ "viewId": "primary" }),
    )
    .await;
    assert!(closed.get("error").is_none());
    let gone = call_skipping_notifications(
        &mut client,
        "get_listing_view_range",
        7,
        json!({ "viewId": "primary", "offset": 0, "count": 1 }),
    )
    .await;
    assert!(gone["error"]["message"]
        .as_str()
        .unwrap()
        .contains("not open"));
    let _ = std::fs::remove_dir_all(&dir);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn listing_view_rechecks_a_same_folder_return_after_a_missed_write() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("same_view_return");
    std::fs::write(dir.join("report.txt"), b"before").unwrap();
    let args = json!({ "viewId": "primary", "path": dir, "pageSize": 10 });
    let first =
        call_skipping_notifications(&mut client, "open_listing_view", 2, args.clone()).await;
    assert_eq!(first["result"]["entries"][0]["size"], 6);
    // No watcher is attached between the two navigations.
    std::fs::write(dir.join("report.txt"), b"after changing tabs").unwrap();
    let next = call_skipping_notifications(&mut client, "open_listing_view", 3, args).await;
    assert_eq!(next["result"]["entries"][0]["size"], 6);
    let event = read_message_where(&mut client, std::time::Duration::from_secs(10), |message| {
        message["method"] == "listing-view-changed"
    })
    .await
    .expect("a refreshed row after reusing the same folder");
    assert_eq!(event["params"]["base_revision"], next["result"]["revision"]);
    let page = call_skipping_notifications(
        &mut client,
        "get_listing_view_range",
        4,
        json!({ "viewId": "primary", "offset": 0, "count": 1 }),
    )
    .await;
    assert_eq!(page["result"]["entries"][0]["size"], 19);
    let _ = std::fs::remove_dir_all(&dir);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn listing_view_of_a_watched_folder_reports_new_and_removed_files_as_deltas() {
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("view_watch");
    std::fs::write(dir.join("a.txt"), b"x").unwrap();
    let path = dir.to_string_lossy().to_string();

    let opened = call_skipping_notifications(
        &mut client,
        "open_listing_view",
        2,
        json!({ "viewId": "primary", "path": path }),
    )
    .await;
    assert_eq!(1, opened["result"]["total"].as_u64().unwrap());
    let watching =
        call_skipping_notifications(&mut client, "watch_directory", 3, json!({ "path": path }))
            .await;
    assert!(watching.get("error").is_none());

    let is_delta = |message: &Value| {
        message.get("method").and_then(Value::as_str) == Some("listing-view-changed")
    };
    std::fs::write(dir.join("b.txt"), b"new").unwrap();
    let added = read_message_where(&mut client, std::time::Duration::from_secs(20), is_delta)
        .await
        .expect("a delta for the new file");
    let params = &added["params"];
    assert_eq!("primary", params["view_id"].as_str().unwrap());
    let inserted = params["changes"]
        .as_array()
        .unwrap()
        .iter()
        .find(|change| change["kind"] == "insert")
        .expect("an insert change");
    assert_eq!(
        (1, "b.txt"),
        (
            inserted["index"].as_u64().unwrap(),
            inserted["entry"]["name"].as_str().unwrap()
        )
    );

    std::fs::remove_file(dir.join("a.txt")).unwrap();
    let removed = read_message_where(&mut client, std::time::Duration::from_secs(20), |message| {
        is_delta(message)
            && message["params"]["changes"]
                .as_array()
                .is_some_and(|changes| changes.iter().any(|change| change["kind"] == "remove"))
    })
    .await
    .expect("a delta for the removed file");
    assert_eq!(1, removed["params"]["total"].as_u64().unwrap());

    let page = call_skipping_notifications(
        &mut client,
        "get_listing_view_range",
        4,
        json!({ "viewId": "primary", "offset": 0, "count": 10 }),
    )
    .await;
    assert_eq!(vec!["b.txt"], row_names(&page["result"]));

    // A rename is one delta: the old row leaves, and the row that arrives
    // says which name it had.
    std::fs::rename(dir.join("b.txt"), dir.join("c.txt")).unwrap();
    let renamed = read_message_where(&mut client, std::time::Duration::from_secs(20), is_delta)
        .await
        .expect("a delta for the rename");
    let changes = renamed["params"]["changes"].as_array().unwrap();
    assert_eq!(
        vec!["remove", "insert"],
        changes
            .iter()
            .map(|change| change["kind"].as_str().unwrap())
            .collect::<Vec<_>>()
    );
    assert_eq!("c.txt", changes[1]["entry"]["name"].as_str().unwrap());
    assert_eq!("b.txt", changes[1]["renamed_from"].as_str().unwrap());
    assert!(changes[0].get("renamed_from").is_none());

    // The watched folder itself goes away: the host is told so.
    std::fs::remove_file(dir.join("c.txt")).unwrap();
    std::fs::remove_dir(&dir).unwrap();
    let gone = read_message_where(&mut client, std::time::Duration::from_secs(20), |message| {
        message.get("method").and_then(Value::as_str) == Some("file-change")
            && message["params"]["kind"] == "gone"
    })
    .await
    .expect("the watched folder is reported gone");
    assert_eq!(path, gone["params"]["path"].as_str().unwrap());
    // The view still shows the folder's rows, but the folder is not opened
    // from them: only an enumeration says what is there now, and there is nothing.
    let reopened = call_skipping_notifications(
        &mut client,
        "open_listing_view",
        8,
        json!({ "viewId": "primary", "path": path }),
    )
    .await;
    assert!(reopened["error"]["message"].is_string(), "{reopened}");
    let unwatched =
        call_skipping_notifications(&mut client, "unwatch_directory", 5, json!({})).await;
    assert!(unwatched.get("error").is_none());

    // A folder that cannot be watched is an error of the request.
    let refused =
        call_skipping_notifications(&mut client, "watch_directory", 6, json!({ "path": path }))
            .await;
    assert!(refused["error"]["message"].is_string(), "{refused}");
}

/// A cached listing too old to trust blindly opens the view at once; the
/// folder is then enumerated again and what differs arrives as a delta.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn listing_view_opens_from_an_unverified_cached_listing_and_then_corrects_it() {
    let dir = scratch_dir("view_stale");
    std::fs::write(dir.join("a.txt"), b"x").unwrap();
    std::fs::write(dir.join("b.txt"), b"y").unwrap();
    let path = dir.to_string_lossy().to_string();

    let state = SessionState {
        expected_token: Some("dev".to_string()),
        ..SessionState::default()
    };
    // What the cache remembers of the folder: only a.txt.
    let mut remembered = simplefile_core::dir_list::list_directory_collect(path.clone()).unwrap();
    remembered.entries.retain(|entry| entry.name == "a.txt");
    state
        .cache
        .put_unverified_directory_listing(&path, remembered);

    let (mut client, server) = duplex(64 * 1024);
    let (server_read, server_write) = tokio::io::split(server);
    let _server = tokio::spawn(serve_connection(server_read, server_write, state));
    let _ = call(
        &mut client,
        HANDSHAKE_METHOD,
        1,
        json!({ "protocolVersion": PROTOCOL_VERSION, "clientName": "test", "authToken": "dev" }),
    )
    .await;

    send_request(
        &mut client,
        "open_listing_view",
        2,
        json!({ "viewId": "primary", "path": path }),
    )
    .await;
    let mut opened = None;
    let mut corrected = None;
    while opened.is_none() || corrected.is_none() {
        let message = read_message_where(&mut client, std::time::Duration::from_secs(20), |_| true)
            .await
            .expect("the page and then the correcting delta");
        if message.get("id") == Some(&json!(2)) {
            opened = Some(message);
        } else if message.get("method").and_then(Value::as_str) == Some("listing-view-changed") {
            corrected = Some(message);
        }
    }

    assert_eq!(vec!["a.txt"], row_names(&opened.unwrap()["result"]));
    let delta = &corrected.unwrap()["params"];
    assert_eq!(2, delta["total"].as_u64().unwrap());
    assert_eq!(
        ("insert", "b.txt"),
        (
            delta["changes"][0]["kind"].as_str().unwrap(),
            delta["changes"][0]["entry"]["name"].as_str().unwrap()
        )
    );
    let _ = std::fs::remove_dir_all(&dir);
}

fn facts_scratch_db() -> crate::test_env::EnvVarGuard {
    let path = scratch_dir("facts-db").join("metadata.db");
    crate::test_env::EnvVarGuard::set("SIMPLEFILE_METADATA_DB", &path)
}

fn wav_bytes(seconds: u32) -> Vec<u8> {
    let data_len = 8_000 * seconds;
    let mut bytes = Vec::new();
    bytes.extend_from_slice(b"RIFF");
    bytes.extend_from_slice(&(36 + data_len).to_le_bytes());
    bytes.extend_from_slice(b"WAVEfmt ");
    bytes.extend_from_slice(&16u32.to_le_bytes());
    bytes.extend_from_slice(&1u16.to_le_bytes());
    bytes.extend_from_slice(&1u16.to_le_bytes());
    bytes.extend_from_slice(&8_000u32.to_le_bytes());
    bytes.extend_from_slice(&8_000u32.to_le_bytes());
    bytes.extend_from_slice(&1u16.to_le_bytes());
    bytes.extend_from_slice(&8u16.to_le_bytes());
    bytes.extend_from_slice(b"data");
    bytes.extend_from_slice(&data_len.to_le_bytes());
    bytes.resize(bytes.len() + data_len as usize, 128);
    bytes
}

/// Sends `get_entry_facts` and collects every `entry-facts` fact until the reply with `id` arrives.
async fn entry_facts_round_trip(
    client: &mut tokio::io::DuplexStream,
    id: u64,
    params: Value,
) -> (Vec<Value>, Value) {
    send_request(client, "get_entry_facts", id, params).await;
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_secs(20);
    let mut facts = Vec::new();
    loop {
        let message: Value = match tokio::time::timeout_at(deadline, read_frame(client)).await {
            Ok(Ok(payload)) => serde_json::from_slice(&payload).unwrap(),
            _ => panic!("get_entry_facts never replied; facts so far: {facts:?}"),
        };
        if message["id"] == json!(id) {
            return (facts, message);
        }
        if message["method"] == "entry-facts" {
            facts.extend(
                message["params"]["facts"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .cloned(),
            );
        }
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn entry_facts_stream_for_files_and_folders_and_the_reply_counts_them() {
    let _lock = crate::test_env::METADATA_DB.lock().await;
    let _db = facts_scratch_db();
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("facts");
    let tone = dir.join("tone.wav");
    std::fs::write(&tone, wav_bytes(65)).unwrap();
    let sub = dir.join("sub");
    std::fs::create_dir(&sub).unwrap();
    std::fs::write(sub.join("a.txt"), b"aaaa").unwrap();
    std::fs::write(sub.join("b.txt"), b"bb").unwrap();
    let missing = dir.join("missing.mp3");
    let path = |p: &std::path::Path| p.to_string_lossy().to_string();

    let (facts, reply) = entry_facts_round_trip(
        &mut client,
        2,
        json!({
            "requestId": "primary",
            "paths": [path(&tone), path(&sub), path(&missing)],
            "kinds": ["duration", "folder_size", "item_count", "colour"],
        }),
    )
    .await;

    let find = |p: &std::path::Path, kind: &str| {
        facts
            .iter()
            .find(|fact| fact["path"] == path(p) && fact["kind"] == kind)
            .unwrap_or_else(|| panic!("no {kind} for {}", p.display()))
            .clone()
    };
    assert_eq!(
        ("ready", "1:05", 65.0),
        (
            find(&tone, "duration")["state"].as_str().unwrap(),
            find(&tone, "duration")["text"].as_str().unwrap(),
            find(&tone, "duration")["sort"].as_f64().unwrap()
        )
    );
    assert_eq!("none", find(&tone, "folder_size")["state"]);
    assert_eq!("none", find(&sub, "duration")["state"]);
    assert_eq!(
        ("ready", "6"),
        (
            find(&sub, "folder_size")["state"].as_str().unwrap(),
            find(&sub, "folder_size")["text"].as_str().unwrap()
        )
    );
    assert_eq!(
        ("ready", "2"),
        (
            find(&sub, "item_count")["state"].as_str().unwrap(),
            find(&sub, "item_count")["text"].as_str().unwrap()
        )
    );
    assert_eq!("failed", find(&missing, "duration")["state"]);
    // Three paths, three known kinds (the unknown one is ignored).
    assert_eq!(9, facts.len());
    assert_eq!(
        json!({ "request_id": "primary", "settled": 9 }),
        reply["result"]
    );
}

/// The number of names is read each time: a second name made between two
/// requests is counted at once, though the file's size and time are the same.
#[cfg(windows)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_second_name_is_counted_at_once() {
    let _lock = crate::test_env::METADATA_DB.lock().await;
    let _db = facts_scratch_db();
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("facts-names");
    let file = dir.join("a.txt");
    std::fs::write(&file, b"x").unwrap();
    let file_path = file.to_string_lossy().to_string();

    let (before, _) = entry_facts_round_trip(
        &mut client,
        2,
        json!({ "requestId": "p", "paths": [file_path], "kinds": ["names"] }),
    )
    .await;
    std::fs::hard_link(&file, dir.join("b.txt")).unwrap();
    let (after, _) = entry_facts_round_trip(
        &mut client,
        3,
        json!({ "requestId": "p", "paths": [file_path], "kinds": ["names"] }),
    )
    .await;
    let _ = std::fs::remove_dir_all(&dir);

    assert_eq!(
        ("ready", "1"),
        (
            before[0]["state"].as_str().unwrap(),
            before[0]["text"].as_str().unwrap()
        )
    );
    assert_eq!(
        ("ready", "2"),
        (
            after[0]["state"].as_str().unwrap(),
            after[0]["text"].as_str().unwrap()
        )
    );
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn put_entry_facts_is_served_from_the_cache_next_time() {
    let _lock = crate::test_env::METADATA_DB.lock().await;
    let _db = facts_scratch_db();
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("facts-put");
    let clip = dir.join("old.avi");
    std::fs::write(&clip, b"RIFF\0\0\0\0AVI LIST").unwrap();
    let clip_path = clip.to_string_lossy().to_string();

    // Without the cache the service cannot read an AVI.
    let (before, _) = entry_facts_round_trip(
        &mut client,
        2,
        json!({ "requestId": "p", "paths": [clip_path], "kinds": ["duration"] }),
    )
    .await;
    assert_eq!("unsupported", before[0]["state"]);

    let put = call_skipping_notifications(
        &mut client,
        "put_entry_facts",
        3,
        json!({ "facts": [{ "path": clip_path, "kind": "duration", "state": "ready", "text": "0:42", "sort": 42.0 }] }),
    )
    .await;
    assert_eq!(Value::Null, put["result"]);

    let (after, _) = entry_facts_round_trip(
        &mut client,
        4,
        json!({ "requestId": "p", "paths": [clip_path], "kinds": ["duration"] }),
    )
    .await;
    assert_eq!(
        ("ready", "0:42"),
        (
            after[0]["state"].as_str().unwrap(),
            after[0]["text"].as_str().unwrap()
        )
    );
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn cancel_entry_facts_replies_and_a_cancelled_request_still_settles() {
    let _lock = crate::test_env::METADATA_DB.lock().await;
    let _db = facts_scratch_db();
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("facts-cancel");
    let paths: Vec<String> = (0..40)
        .map(|index| {
            let file = dir.join(format!("f{index}.txt"));
            std::fs::write(&file, b"x").unwrap();
            file.to_string_lossy().to_string()
        })
        .collect();

    send_request(
        &mut client,
        "get_entry_facts",
        2,
        json!({ "requestId": "c", "paths": paths, "kinds": ["dimensions"] }),
    )
    .await;
    send_request(
        &mut client,
        "cancel_entry_facts",
        3,
        json!({ "requestId": "c" }),
    )
    .await;

    // Both reply, in whichever order the work settled.
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_secs(20);
    let mut replies = std::collections::HashMap::new();
    while replies.len() < 2 {
        let message: Value = match tokio::time::timeout_at(deadline, read_frame(&mut client)).await
        {
            Ok(Ok(payload)) => serde_json::from_slice(&payload).unwrap(),
            _ => panic!("replies so far: {replies:?}"),
        };
        if let Some(id) = message.get("id").and_then(Value::as_u64) {
            replies.insert(id, message);
        }
    }
    assert_eq!(Value::Null, replies[&3]["result"]);
    assert!(replies[&2]["result"]["settled"].as_u64().unwrap() <= 40);
}

/// A video's thumbnail is asked of the provider with the position the app
/// sent, and the counts of what was decoded can be read back.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn generate_thumbnail_passes_the_position_to_the_provider() {
    use simplefile_core::media::{
        EncodedImage, MediaProvider, SoftwareReason, VideoDecoder, VideoThumbnail,
    };

    #[derive(Default)]
    struct Fake(std::sync::Mutex<Vec<(u32, u8)>>);
    impl MediaProvider for Fake {
        fn thumbnail(&self, _path: &std::path::Path, _size: u32) -> Result<Vec<u8>, String> {
            Err("not asked for".to_string())
        }

        fn preview(
            &self,
            _path: &std::path::Path,
            _max_dimension: u32,
        ) -> Result<EncodedImage, String> {
            Err("not asked for".to_string())
        }

        fn video_thumbnail(
            &self,
            _path: &std::path::Path,
            size: u32,
            position_percent: u8,
            _hardware: bool,
        ) -> Result<VideoThumbnail, String> {
            self.0.lock().unwrap().push((size, position_percent));
            Ok(VideoThumbnail {
                jpeg: b"frame".to_vec(),
                decoder: VideoDecoder::Software,
                reason: Some(SoftwareReason::NoHardwareDecoder),
            })
        }
    }

    let _turn = crate::media_provider::PROVIDER_TURN.lock().await;
    let fake = std::sync::Arc::new(Fake::default());
    simplefile_core::media::register_media_provider(fake.clone());
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("video-thumbnail");
    let clip = dir.join("clip.mp4");
    let other = dir.join("other.mkv");
    std::fs::write(&clip, b"not really a video").unwrap();
    std::fs::write(&other, b"not really a video").unwrap();

    let picked = call(
        &mut client,
        "generate_thumbnail",
        2,
        json!({ "path": clip.to_string_lossy(), "size": 96, "positionPercent": 40 }),
    )
    .await;
    let default = call(
        &mut client,
        "generate_thumbnail",
        3,
        json!({ "path": other.to_string_lossy(), "size": 96 }),
    )
    .await;
    simplefile_core::media::unregister_media_provider();
    let _ = std::fs::remove_dir_all(&dir);

    assert_eq!(picked["result"], json!("ZnJhbWU="), "{picked}");
    assert_eq!(default["result"], json!("ZnJhbWU="), "{default}");
    assert_eq!(*fake.0.lock().unwrap(), [(96, 40), (96, 25)]);
}

/// Settings reads the counts of what the video process decoded. The answer
/// has the three fields, whatever has or has not been decoded yet.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn get_media_status_answers_the_counts() {
    let (mut client, _server) = serve_test_session().await;

    let status = call(&mut client, "get_media_status", 2, json!({})).await;

    let result = &status["result"];
    assert!(result["videoHardware"].is_u64(), "{status}");
    assert!(result["videoSoftware"].is_u64(), "{status}");
    assert!(
        result["lastSoftwareReason"].is_null() || result["lastSoftwareReason"].is_string(),
        "{status}"
    );
}

/// Before a transfer starts the app asks what is in its way, and gets the
/// sources counted and the destination's volume described.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn preflight_transfer_counts_the_sources_and_describes_the_destination() {
    let (mut client, _server) = serve_test_session().await;
    let root = std::env::temp_dir().join(format!(
        "sumafile_preflight_ipc_{}",
        crate::progress::generate_transfer_operation_id()
    ));
    let source = root.join("album");
    let destination = root.join("out");
    std::fs::create_dir_all(&source).unwrap();
    std::fs::create_dir_all(&destination).unwrap();
    std::fs::write(source.join("a.bin"), vec![0u8; 1234]).unwrap();

    let reply = call_skipping_notifications(
        &mut client,
        "preflight_transfer",
        2,
        json!({
            "sources": [source.to_string_lossy()],
            "destination": destination.to_string_lossy(),
            "operation": "copy",
        }),
    )
    .await;

    let result = &reply["result"];
    assert_eq!(result["files"], 1, "{reply}");
    assert_eq!(result["bytes"], 1234, "{reply}");
    assert_eq!(result["neededBytes"], 1234, "{reply}");
    assert_eq!(result["complete"], true, "{reply}");
    assert!(
        result["findings"].as_array().is_some_and(Vec::is_empty),
        "{reply}"
    );
    assert!(result["fileSystem"].is_string(), "{reply}");
    // A destination is required: without one the request is refused.
    let refused =
        call_skipping_notifications(&mut client, "preflight_transfer", 3, json!({})).await;
    assert!(refused["error"].is_object(), "{refused}");
    std::fs::remove_dir_all(root).unwrap();
}

/// A comparison travels the pipe as a copy does, with its own method: it
/// answers with every selected item's classes and their total, tells how
/// far it is as progress of the type `compare`, and writes nothing.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn compare_with_progress_answers_with_the_classes_of_each_item() {
    let (mut client, _server) = serve_test_session().await;
    let root = std::env::temp_dir().join(format!(
        "sumafile_compare_ipc_{}",
        crate::progress::generate_transfer_operation_id()
    ));
    let album = root.join("src").join("album");
    let there = root.join("out").join("album");
    std::fs::create_dir_all(&album).unwrap();
    std::fs::create_dir_all(&there).unwrap();
    std::fs::write(album.join("new.bin"), vec![0u8; 30]).unwrap();
    std::fs::write(album.join("grown.bin"), vec![0u8; 20]).unwrap();
    std::fs::write(there.join("grown.bin"), vec![0u8; 10]).unwrap();
    std::fs::write(there.join("only.bin"), vec![0u8; 7]).unwrap();
    let id = format!(
        "session-compare-{}",
        crate::progress::generate_transfer_operation_id()
    );

    send_request(
        &mut client,
        "compare_with_progress",
        2,
        json!({
            "sources": [album.to_string_lossy()],
            "destination": root.join("out").to_string_lossy(),
            "operationId": id,
        }),
    )
    .await;
    let told = std::sync::Mutex::new(Vec::new());
    let reply = read_message_where(&mut client, std::time::Duration::from_secs(20), |message| {
        if message["method"] == "operation-progress" {
            told.lock().unwrap().push(message["params"].clone());
        }
        message["id"] == 2
    })
    .await
    .expect("compare_with_progress never replied");
    let progress = told.into_inner().unwrap();

    let result = &reply["result"];
    assert_eq!(result["files"], 2, "{reply}");
    assert_eq!(result["folders"], 1, "{reply}");
    let item = &result["items"][0];
    assert_eq!(item["source"], json!(album.to_string_lossy()), "{reply}");
    assert_eq!(
        item["destination"],
        json!(there.to_string_lossy()),
        "{reply}"
    );
    let counts = &item["counts"];
    assert_eq!(counts["missing"]["files"], 1, "{reply}");
    assert_eq!(counts["missing"]["bytes"], 30, "{reply}");
    assert_eq!(
        counts["missing"]["examples"],
        json!([album.join("new.bin").to_string_lossy()]),
        "{reply}"
    );
    assert_eq!(counts["differentSize"]["files"], 1, "{reply}");
    assert_eq!(counts["otherTime"]["files"], 0, "{reply}");
    assert_eq!(counts["same"]["files"], 0, "{reply}");
    assert_eq!(counts["inTheWay"]["files"], 0, "{reply}");
    assert_eq!(counts["onlyThere"]["bytes"], 7, "{reply}");
    assert_eq!(counts["foldersOnlyThere"], 0, "{reply}");
    assert_eq!(counts["unreadable"]["folders"], 0, "{reply}");
    assert!(counts["unreadable"]["first"].is_null(), "{reply}");
    assert_eq!(result["total"], *counts, "{reply}");
    assert!(!progress.is_empty(), "no progress was told");
    assert!(
        progress
            .iter()
            .all(|update| update["operation_type"] == "compare"
                && update["operation_id"] == json!(id)),
        "{progress:?}"
    );
    assert_eq!(progress.last().unwrap()["status"], "completed");
    // Nothing was written: the file the destination lacks is still missing.
    assert!(!there.join("new.bin").exists());

    // Sources are required, and so is the folder they are compared with.
    let refused =
        call_skipping_notifications(&mut client, "compare_with_progress", 3, json!({})).await;
    assert!(refused["error"].is_object(), "{refused}");
    let nothing = call_skipping_notifications(
        &mut client,
        "compare_with_progress",
        4,
        json!({ "sources": [], "destination": root.join("out").to_string_lossy() }),
    )
    .await;
    assert!(nothing["error"].is_object(), "{nothing}");
    std::fs::remove_dir_all(root).unwrap();
}

/// A copy whose files are flushed saves which folders it finished. The
/// check before the next copy says so, and a copy that asks for it
/// (`savedScan: "use"`) does not read those folders again; one that does
/// not ask reads everything.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_copy_that_asks_for_the_saved_scan_does_not_read_finished_folders() {
    use sumafile_transfer::ops::{Counter, Op};
    let (mut client, _server) = serve_test_session().await;
    let root = std::env::temp_dir().join(format!(
        "sumafile_saved_scan_ipc_{}",
        crate::progress::generate_transfer_operation_id()
    ));
    let album = root.join("src").join("album");
    let out = root.join("out");
    for folder in ["a", "b"] {
        std::fs::create_dir_all(album.join(folder)).unwrap();
        std::fs::write(album.join(folder).join("x.bin"), vec![1u8; 20]).unwrap();
    }
    std::fs::create_dir_all(&out).unwrap();
    crate::progress::keep_saved_scans_under(&out, &root.join("scans"));
    let copy = |id: u64, saved: Option<&str>| {
        // With "Flush to disk before finishing each file" on: a copy that
        // leaves it off saves no scan.
        let operation = format!(
            "session-saved-scan-{}",
            crate::progress::generate_transfer_operation_id()
        );
        crate::progress::give_policy(
            &operation,
            sumafile_transfer::policy::Policy {
                flush_on_close: true,
                ..Default::default()
            },
        );
        let mut params = json!({
            "sources": [album.to_string_lossy()],
            "destination": out.to_string_lossy(),
            "operationId": operation,
            "conflictAction": "skip",
        });
        if let Some(saved) = saved {
            params["savedScan"] = json!(saved);
        }
        (id, params)
    };
    let preflight = json!({
        "sources": [album.to_string_lossy()],
        "destination": out.to_string_lossy(),
        "operation": "copy",
    });

    let before =
        call_skipping_notifications(&mut client, "preflight_transfer", 2, preflight.clone()).await;
    assert_eq!(before["result"]["savedScans"], json!([]), "{before}");

    let (id, params) = copy(3, None);
    let first = call_skipping_notifications(&mut client, "copy_with_progress", id, params).await;
    assert!(first["result"].is_array(), "{first}");

    let after =
        call_skipping_notifications(&mut client, "preflight_transfer", 4, preflight.clone()).await;
    // Made under Skip: told to a copy that skips, and to no other.
    assert_eq!(
        after["result"]["savedScans"].as_array().map(Vec::len),
        Some(1),
        "{after}"
    );
    let saved = &after["result"]["savedScans"][0];
    assert_eq!(saved["answer"], "skip", "{after}");
    assert_eq!(saved["selected"], 1, "{after}");
    assert_eq!(saved["whole"], 1, "{after}");
    assert_eq!(saved["folders"], 3, "{after}");
    assert!(
        saved["since"].as_u64().is_some_and(|since| since > 0),
        "{after}"
    );
    // A move is told of none: it uses none.
    let moving = json!({
        "sources": [album.to_string_lossy()],
        "destination": out.to_string_lossy(),
        "operation": "move",
    });
    let moved = call_skipping_notifications(&mut client, "preflight_transfer", 5, moving).await;
    assert_eq!(moved["result"]["savedScans"], json!([]), "{moved}");

    let source = Counter::under(&album);
    let (id, params) = copy(6, Some("use"));
    let again = call_skipping_notifications(&mut client, "copy_with_progress", id, params).await;
    assert!(again["result"].is_array(), "{again}");
    assert_eq!(source.counts().get(Op::List), 0, "the album is whole");
    drop(source);

    let source = Counter::under(&album);
    let (id, params) = copy(7, Some("ignore"));
    let all = call_skipping_notifications(&mut client, "copy_with_progress", id, params).await;
    assert!(all["result"].is_array(), "{all}");
    assert_eq!(source.counts().get(Op::List), 3, "album, a and b");
    std::fs::remove_dir_all(root).unwrap();
}

/// Pause and Resume travel the pipe like any request: they find a running
/// transfer by its ID and answer whether there was one.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn pause_and_resume_answer_whether_a_transfer_with_that_id_runs() {
    let (mut client, _server) = serve_test_session().await;
    let id = format!(
        "session-pause-{}",
        crate::progress::generate_transfer_operation_id()
    );
    let params = json!({ "operationId": id });

    let nobody =
        call_skipping_notifications(&mut client, "pause_operation", 2, params.clone()).await;
    assert_eq!(nobody["result"], false, "{nobody}");

    let running = sumafile_transfer::task::begin(&id);
    let paused =
        call_skipping_notifications(&mut client, "pause_operation", 3, params.clone()).await;
    assert_eq!(paused["result"], true, "{paused}");
    assert!(running.is_paused());

    let resumed =
        call_skipping_notifications(&mut client, "resume_operation", 4, params.clone()).await;
    assert_eq!(resumed["result"], true, "{resumed}");
    assert!(!running.is_paused());

    drop(running);
    let ended = call_skipping_notifications(&mut client, "resume_operation", 5, params).await;
    assert_eq!(ended["result"], false, "{ended}");
}

/// After its first folder is shown the app asks whether an interrupted
/// transfer left anything, and gets the counts of what was cleaned up.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn recover_interrupted_transfers_answers_the_counts() {
    let (mut client, _server) = serve_test_session().await;

    let reply =
        call_skipping_notifications(&mut client, "recover_interrupted_transfers", 2, json!({}))
            .await;

    let result = &reply["result"];
    for count in [
        "finishedMoves",
        "removed",
        "restored",
        "keptCount",
        "unreachableCount",
        "failedCount",
        "recycledCount",
    ] {
        assert!(result[count].is_u64(), "{count}: {reply}");
    }
    for names in ["kept", "unreachable", "failed", "recycled", "resumable"] {
        assert!(result[names].is_array(), "{names}: {reply}");
    }
}

/// A picture for the preview pane comes from the registered media provider,
/// and its bytes cross as base64 for a client that did not ask for binary
/// frames.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn render_image_preview_answers_through_the_media_provider() {
    use simplefile_core::media::{EncodedImage, MediaProvider};

    struct Fake;
    impl MediaProvider for Fake {
        fn thumbnail(&self, _path: &std::path::Path, _size: u32) -> Result<Vec<u8>, String> {
            Err("not asked for".to_string())
        }

        fn preview(
            &self,
            _path: &std::path::Path,
            max_dimension: u32,
        ) -> Result<EncodedImage, String> {
            Ok(EncodedImage {
                format: "png".to_string(),
                width: max_dimension,
                height: 3,
                data: b"picture".to_vec(),
            })
        }
    }

    let _turn = crate::media_provider::PROVIDER_TURN.lock().await;
    simplefile_core::media::register_media_provider(std::sync::Arc::new(Fake));
    let (mut client, _server) = serve_test_session().await;
    let dir = scratch_dir("image-preview");
    let art = dir.join("art.psd");
    let other = dir.join("photo.heic");
    std::fs::write(&art, b"8BPS").unwrap();
    std::fs::write(&other, b"ftypheic").unwrap();

    let preview = call(
        &mut client,
        "render_image_preview",
        2,
        json!({ "path": art.to_string_lossy(), "maxDimension": 1200 }),
    )
    .await;
    let unsupported = call(
        &mut client,
        "render_image_preview",
        3,
        json!({ "path": other.to_string_lossy() }),
    )
    .await;
    simplefile_core::media::unregister_media_provider();
    let _ = std::fs::remove_dir_all(&dir);

    assert_eq!(
        preview["result"],
        json!({ "format": "png", "width": 1200, "height": 3, "data": "cGljdHVyZQ==" }),
        "{preview}"
    );
    assert_eq!(
        unsupported["error"]["message"], "Unsupported image format: heic",
        "{unsupported}"
    );
}
