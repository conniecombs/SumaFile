//! Per-pass progress for copy, move and compare. A slow client can hold up
//! the async reply, but must never hold a transfer worker or its drive permits.

use super::{encode_json_payload, EventSink, JsonRpcNotification, ProgressUpdate};
use serde::Serialize;
use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use tokio::sync::mpsc;
use tokio::task::JoinHandle;

enum Update<T> {
    Progress(ProgressUpdate),
    Tuning(T),
    Terminal(ProgressUpdate),
}

pub(super) struct Publisher<T> {
    pending: Arc<Mutex<VecDeque<Update<T>>>>,
    wake: mpsc::Sender<()>,
}

impl<T> Publisher<T> {
    pub(super) fn progress(&self, update: ProgressUpdate) {
        self.publish(match update.status.as_str() {
            "completed" | "cancelled" | "error" => Update::Terminal(update),
            _ => Update::Progress(update),
        });
    }

    pub(super) fn tuning(&self, update: T) {
        self.publish(Update::Tuning(update));
    }

    fn publish(&self, update: Update<T>) {
        // At most one value per kind, in the order those values arrived.
        // A full wake channel already guarantees another look at the queue.
        let mut pending = self.pending.lock().unwrap();
        if matches!(pending.back(), Some(Update::Terminal(_))) {
            return;
        }
        pending.retain(|old| std::mem::discriminant(old) != std::mem::discriminant(&update));
        pending.push_back(update);
        drop(pending);
        let _ = self.wake.try_send(());
    }
}

/// Move the publisher into the blocking job. Dropping it closes the wake
/// channel. Await the drain before sending the first receipt or reply.
pub(super) fn start<T: Serialize + Send + 'static>(
    events: EventSink,
) -> (Publisher<T>, JoinHandle<()>) {
    let (wake, mut ready) = mpsc::channel(1);
    let pending = Arc::new(Mutex::new(VecDeque::with_capacity(3)));
    let publisher = Publisher {
        pending: pending.clone(),
        wake,
    };
    let drain = tokio::spawn(async move {
        while ready.recv().await.is_some() {
            loop {
                let next = pending.lock().unwrap().pop_front();
                let Some(update) = next else { break };
                let terminal = matches!(update, Update::Terminal(_));
                let payload = match update {
                    Update::Progress(update) | Update::Terminal(update) => {
                        events.progress_payload(&update)
                    }
                    Update::Tuning(update) => {
                        serde_json::to_value(update).ok().and_then(|params| {
                            encode_json_payload(&JsonRpcNotification::new(
                                "transfer-tuning",
                                params,
                            ))
                            .ok()
                        })
                    }
                };
                // Wait for the actual write so even an unread pipe can have
                // only one of this pass's samples in the reliable FIFO.
                if let Some(payload) = payload {
                    if events.outbound.write_payload(payload).await.is_err() {
                        return;
                    }
                }
                if terminal {
                    return;
                }
            }
        }
    });
    (publisher, drain)
}

#[cfg(test)]
mod tests {
    use super::super::{stream_transfer_changes, transfer_result_response};
    use super::*;
    use crate::progress::{TransferChanges, TransferResult};
    use crate::scheduler::BlockingScheduler;
    use crate::session::io::{read_frame, spawn_writer, write_json, OUTBOUND_QUEUE_CAPACITY};
    use serde_json::{json, Value};
    use simplefile_ipc::frame::FrameError;
    use std::sync::atomic::AtomicBool;
    use std::time::Duration;
    use tokio::io::{duplex, AsyncReadExt, DuplexStream};
    use tokio::time::timeout;

    const TOTAL: u64 = 4 * OUTBOUND_QUEUE_CAPACITY as u64;

    fn progress(current: u64, status: &str) -> ProgressUpdate {
        ProgressUpdate {
            operation_id: "pass".into(),
            operation_type: "copy".into(),
            current,
            total: TOTAL,
            current_files: 0,
            total_files: 1,
            current_item: "photo.jpg".into(),
            status: status.into(),
            error: None,
            transferred: current,
        }
    }

    async fn read_json(reader: &mut DuplexStream) -> Value {
        serde_json::from_slice(&read_frame(reader).await.unwrap()).unwrap()
    }

    async fn stalled_reader(binary: bool) {
        let (mut reader, sink) = duplex(32);
        let writer = spawn_writer(sink);
        let events = EventSink::new(writer.clone(), Arc::new(AtomicBool::new(binary)));
        let expected = |current, status: &str| {
            let update = progress(current, status);
            if binary {
                crate::binary::encode_progress_update(&update).unwrap()
            } else {
                encode_json_payload(&JsonRpcNotification::new(
                    "operation-progress",
                    json!(update),
                ))
                .unwrap()
            }
        };
        let (updates, drain) = start(events);

        // Read only the header. The remaining bytes cannot fit in the pipe,
        // so this sample is in flight until the test resumes reading.
        updates.progress(progress(0, "running"));
        let length = reader.read_u32_le().await.unwrap() as usize;
        assert!(length > 32);
        let scheduler = BlockingScheduler::new(1, 1);
        scheduler
            .run_transfer(move || {
                for n in 1..TOTAL {
                    updates.progress(progress(n, "running"));
                    updates.tuning(json!({"operation_id": "pass", "concurrency": n}));
                }
                updates.progress(progress(TOTAL, "completed"));
            })
            .await
            .unwrap();
        // Even the next transfer can use the only permit. A control reply
        // can enter the writer immediately, ahead of the pending samples.
        scheduler.run_transfer(|| ()).await.unwrap();
        assert_eq!(writer.sender.capacity(), OUTBOUND_QUEUE_CAPACITY);
        writer
            .enqueue_payload(br#"{"id":4,"result":true}"#.to_vec())
            .await
            .unwrap();
        let send = async move {
            drain.await.unwrap();
            let mut results = vec![TransferResult {
                source: "in".into(),
                destination: "out".into(),
                revision: None,
                streams_omitted: false,
                changes: Some(TransferChanges {
                    files: vec!["photo.jpg".into()],
                    ..TransferChanges::default()
                }),
            }];
            stream_transfer_changes(&writer, "pass", &mut results, 1)
                .await
                .unwrap();
            let reply =
                transfer_result_response(&writer, "pass", Some(json!(5)), Ok(Ok(results)), 1).await;
            write_json(&writer, &reply).await.unwrap();
        };
        let read = async {
            let mut first = vec![0; length];
            reader.read_exact(&mut first).await.unwrap();
            assert_eq!(first, expected(0, "running"));
            assert_eq!(read_json(&mut reader).await["id"], 4);
            assert_eq!(
                read_frame(&mut reader).await.unwrap(),
                expected(TOTAL - 1, "running")
            );
            let tuning = read_json(&mut reader).await;
            assert_eq!(tuning["method"], "transfer-tuning");
            assert_eq!(tuning["params"]["concurrency"], TOTAL - 1);
            assert_eq!(
                read_frame(&mut reader).await.unwrap(),
                expected(TOTAL, "completed")
            );
            let changes = read_json(&mut reader).await;
            assert_eq!(changes["method"], simplefile_ipc::TRANSFER_CHANGES);
            assert_eq!(changes["params"]["paths"], json!(["photo.jpg"]));
            let results = read_json(&mut reader).await;
            assert_eq!(results["method"], simplefile_ipc::TRANSFER_RESULTS);
            assert_eq!(
                results["params"]["results"][0]["changes"]["streamed_paths"],
                1
            );
            let reply = read_json(&mut reader).await;
            assert_eq!(reply["id"], 5);
            assert_eq!(reply["result"], json!([]));
            assert_eq!(
                read_frame(&mut reader).await,
                Err(FrameError::UnexpectedEof)
            );
        };
        tokio::join!(send, read);
    }

    #[tokio::test]
    async fn unread_pipe_coalesces_samples_but_preserves_controls_receipts_and_reply() {
        for binary in [false, true] {
            timeout(Duration::from_secs(10), stalled_reader(binary))
                .await
                .unwrap();
        }
    }

    #[tokio::test]
    async fn disconnect_releases_an_in_flight_update_while_worker_is_still_running() {
        let (mut reader, sink) = duplex(32);
        let writer = spawn_writer(sink);
        let events = EventSink::new(writer.clone(), Arc::new(AtomicBool::new(false)));
        let (updates, drain) = start::<Value>(events);
        updates.progress(progress(0, "running"));
        assert!(reader.read_u32_le().await.unwrap() > 32);
        writer.close();
        timeout(Duration::from_secs(5), drain)
            .await
            .unwrap()
            .unwrap();
        updates.progress(progress(1, "cancelled"));
    }
}
