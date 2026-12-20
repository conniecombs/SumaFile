//! Wire examples shared with WinUI's TransferReceiptIpcTests. Only chunk
//! thresholds are smaller here, so streamed cases fit in a readable fixture.

use super::{stream_transfer_changes, transfer_result_response, RECEIPT_CHUNK_BYTES};
use crate::progress::{
    TransferBatchError, TransferBatchOutcome, TransferChanges, TransferFailure, TransferKept,
    TransferResult,
};
use crate::session::io::{read_frame, spawn_writer, write_json};
use serde_json::{json, Value};
use simplefile_ipc::frame::FrameError;
use sumafile_transfer::reliability::{CANCELLED_MESSAGE, UNCERTAIN_DESTINATION_PREFIX};

const OPERATION: &str = "transfer-op";
const EXAMPLES: &str = include_str!(concat!(
    env!("CARGO_MANIFEST_DIR"),
    "/../../ipc/schema/v1/goldens/transfer-receipts.sequences.json"
));

fn item(name: &str) -> TransferResult {
    TransferResult {
        source: format!(r"D:\in\{name}"),
        destination: format!(r"E:\out\{name}"),
        revision: None,
        streams_omitted: false,
        changes: None,
    }
}

fn cancelled(committed: Vec<TransferResult>) -> TransferBatchError {
    TransferBatchError {
        message: CANCELLED_MESSAGE.into(),
        outcome: Box::new(TransferBatchOutcome {
            operation_id: OPERATION.into(),
            status: "cancelled".into(),
            committed,
            skipped: vec![],
            failed: vec![],
            pending: vec![],
            kept_files: vec![],
        }),
    }
}

async fn check(
    name: &str,
    mut result: Result<Vec<TransferResult>, TransferBatchError>,
    limit: usize,
) {
    let examples: Value = serde_json::from_str(EXAMPLES).unwrap();
    let expected = examples[name].as_array().expect("missing receipt sequence");
    let (mut reader, sink) = tokio::io::duplex(4096);
    let send = async move {
        let writer = spawn_writer(sink);
        let committed = match &mut result {
            Ok(items) => items,
            Err(error) => &mut error.outcome.committed,
        };
        stream_transfer_changes(&writer, OPERATION, committed, 1)
            .await
            .unwrap();
        let terminal =
            transfer_result_response(&writer, OPERATION, Some(json!(7)), Ok(result), limit).await;
        write_json(&writer, &terminal).await.unwrap();
    };
    let read = async {
        for (index, frame) in expected.iter().enumerate() {
            let bytes = read_frame(&mut reader).await.unwrap();
            let actual: Value = serde_json::from_slice(&bytes).unwrap();
            assert_eq!(&actual, frame, "{name} frame {index}");
        }
        assert_eq!(
            read_frame(&mut reader).await,
            Err(FrameError::UnexpectedEof),
            "{name}"
        );
    };
    tokio::join!(send, read);
}

#[tokio::test]
async fn inline_and_streamed_ownership_survive_an_uncertain_cancellation() {
    let mut matched = item("matched.jpg");
    matched.changes = Some(TransferChanges::default());
    let mut owned = item("owned.jpg");
    owned.revision = Some("owned-version".into());
    let receipts = vec![matched, owned];
    check("inline", Ok(receipts.clone()), RECEIPT_CHUNK_BYTES).await;
    check("streamed", Ok(receipts.clone()), 240).await;

    let mut error = cancelled(receipts);
    let other = item("other.jpg");
    error.outcome.failed.push(TransferFailure {
        source: other.source,
        destination: other.destination,
        kind: "uncertain".into(),
        error: format!("{UNCERTAIN_DESTINATION_PREFIX} Lost reply"),
    });
    check("uncertain-inline", Err(error.clone()), RECEIPT_CHUNK_BYTES).await;
    check("uncertain-streamed", Err(error), 384).await;
}

#[tokio::test]
async fn cancelled_merge_streams_owned_additions_before_the_pending_root() {
    let mut album = item("album from the spring trip");
    album.changes = Some(TransferChanges {
        files: vec!["added.jpg".into(), r"new\bird.jpg".into()],
        revisions: vec!["first".into(), "second".into()],
        created_dirs: vec!["new".into()],
        directory_revisions: vec!["folder".into()],
        // A replacement follows labels but must never leak into Undo.
        replaced: vec!["old.jpg".into()],
        ..TransferChanges::default()
    });
    let root = album.source.clone();
    let mut error = cancelled(vec![album]);
    error.outcome.pending.push(root);
    check("cancelled-merge", Err(error), 320).await;
}

#[tokio::test]
async fn stopped_copy_retains_the_exact_keep_both_checkpoint() {
    let source = r"D:\in\clip.mov";
    let destination = r"E:\out\clip (2).mov";
    let error = TransferBatchError {
        message: "Drive full".into(),
        outcome: Box::new(TransferBatchOutcome {
            operation_id: OPERATION.into(),
            status: "failed".into(),
            committed: vec![],
            skipped: vec![],
            failed: vec![TransferFailure {
                source: source.into(),
                destination: r"E:\out\clip.mov".into(),
                kind: "error".into(),
                error: "Drive full".into(),
            }],
            pending: vec![source.into()],
            kept_files: vec![TransferKept {
                source: source.into(),
                destination: destination.into(),
                bytes: 64 * 1024 * 1024,
                record_id: "lease-42".into(),
                generation: 42,
            }],
        }),
    };
    check("retained-partial", Err(error), 300).await;
}
