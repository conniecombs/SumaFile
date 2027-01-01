//! Bound one client's outstanding ticket work, including unread replies.
//! Snapshot requests waiting for the same operation can share one read.
//! No result survives its batch, even for a completed or acknowledged job.
use super::io::{write_json, OutboundSink};
use crate::local_copy::{snapshot, Lookup};
use crate::scheduler::BlockingScheduler;
use serde_json::Value;
use simplefile_ipc::rpc::JsonRpcResponse;
use std::sync::Arc;
use tokio::sync::{mpsc, OwnedSemaphorePermit, Semaphore};

const MAX_PENDING: usize = 32;
type Reply = (Option<Value>, OwnedSemaphorePermit);
type Observation = (Lookup, Reply);

pub(super) struct CopyReplies {
    slots: Arc<Semaphore>,
    snapshots: Option<mpsc::Sender<Observation>>,
}

impl CopyReplies {
    pub(super) fn new() -> Self {
        Self {
            slots: Arc::new(Semaphore::new(MAX_PENDING)),
            snapshots: None,
        }
    }

    pub(super) async fn reserve(&self) -> Result<OwnedSemaphorePermit, String> {
        self.slots
            .clone()
            .acquire_owned()
            .await
            .map_err(|e| e.to_string())
    }

    pub(super) async fn observe(
        &mut self,
        id: Option<Value>,
        lookup: Lookup,
        writer: &OutboundSink,
        scheduler: &BlockingScheduler,
    ) -> Result<(), String> {
        let slot = self.reserve().await?;
        let sender = self.snapshots.get_or_insert_with(|| {
            let (send, receive) = mpsc::channel(MAX_PENDING);
            tokio::spawn(read_snapshots(receive, writer.clone(), scheduler.clone()));
            send
        });
        sender
            .send((lookup, (id, slot)))
            .await
            .map_err(|_| "Snapshot reader stopped".to_string())
    }
}

// Take the entire batch BEFORE opening SQLite, so a request made after a
// transition can never join an earlier read. At most MAX_PENDING entries.
async fn next_batch(queue: &mut mpsc::Receiver<Observation>) -> Vec<(Lookup, Vec<Reply>)> {
    let mut waiting = Vec::new();
    queue.recv_many(&mut waiting, MAX_PENDING).await;
    let mut groups: Vec<(Lookup, Vec<Reply>)> = Vec::new();
    for (lookup, reply) in waiting {
        if let Some((_, replies)) = groups.iter_mut().find(|(other, _)| *other == lookup) {
            replies.push(reply);
        } else {
            groups.push((lookup, vec![reply]));
        }
    }
    groups
}

async fn read_snapshots(
    mut queue: mpsc::Receiver<Observation>,
    writer: OutboundSink,
    scheduler: BlockingScheduler,
) {
    loop {
        let groups = next_batch(&mut queue).await;
        if groups.is_empty() {
            return;
        }
        for (lookup, replies) in groups {
            if writer.sender.is_closed() {
                return;
            }
            let result = scheduler
                .run_general(move || {
                    serde_json::to_value(snapshot(lookup)?).map_err(|e| e.to_string())
                })
                .await
                .and_then(|value| value);
            for (id, _slot) in replies {
                let response = match &result {
                    Ok(value) => JsonRpcResponse::result(id, value.clone()),
                    Err(message) => JsonRpcResponse::application_error(id, message.clone()),
                };
                if write_json(&writer, &response).await.is_err() {
                    return;
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    async fn request(replies: &CopyReplies, ticket: &str, id: u32) -> Observation {
        let lookup = serde_json::from_value(json!({"operationId": ticket})).unwrap();
        (lookup, (Some(json!(id)), replies.reserve().await.unwrap()))
    }

    #[tokio::test]
    async fn only_already_waiting_observers_of_the_same_ticket_share_a_read() {
        let replies = CopyReplies::new();
        let (send, mut queue) = mpsc::channel(MAX_PENDING);
        for (ticket, id) in [("first", 1), ("second", 2), ("first", 3)] {
            send.send(request(&replies, ticket, id).await)
                .await
                .unwrap();
        }
        let pending = next_batch(&mut queue).await;
        send.send(request(&replies, "first", 4).await)
            .await
            .unwrap();
        assert_eq!(pending.len(), 2);
        let ids = |group: &Vec<Reply>| group.iter().map(|(id, _)| id.clone()).collect::<Vec<_>>();
        assert_eq!(ids(&pending[0].1), [Some(json!(1)), Some(json!(3))]);
        assert_eq!(ids(&pending[1].1), [Some(json!(2))]);
        assert_eq!(replies.slots.available_permits(), MAX_PENDING - 4);
        drop(pending);
        assert_eq!(replies.slots.available_permits(), MAX_PENDING - 1);
        drop(send);
        assert_eq!(ids(&next_batch(&mut queue).await[0].1), [Some(json!(4))]);
        assert!(next_batch(&mut queue).await.is_empty());
        assert_eq!(replies.slots.available_permits(), MAX_PENDING);
    }
}
