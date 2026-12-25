//! Disposable live state. Only the catalog and ticket establish a durable fact.
//! One counter per admitted copy, no subscriber queues and no IPC in the worker.
use super::{catalog, shared_session};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ProgressRequest {
    epoch: String,
    operation_id: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct CancelRequest {
    pub(super) epoch: String,
    pub(super) operation_id: String,
    pub(super) command_id: String,
    pub(super) expected_version: i64,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyProgress {
    epoch: String,
    operation_id: String,
    active: bool,
    sample: u64,
    bytes_transferred: u64,
    total_bytes: u64,
}

#[derive(Default)]
pub(super) struct Registry(Mutex<HashMap<String, Arc<Worker>>>);

impl Registry {
    pub(super) fn start(&self, id: &str, worker: Arc<Worker>) -> Result<Running<'_>, String> {
        let mut jobs = self.0.lock().map_err(|_| "Live copies unavailable")?;
        if jobs.contains_key(id) {
            return Err("Copy is already active".into());
        }
        jobs.insert(id.into(), worker);
        Ok(Running {
            registry: self,
            id: id.into(),
        })
    }

    fn lookup(&self, id: &str) -> Result<Option<Arc<Worker>>, String> {
        Ok(self
            .0
            .lock()
            .map_err(|_| "Live copies unavailable")?
            .get(id)
            .cloned())
    }
}

pub(super) struct Running<'a> {
    registry: &'a Registry,
    id: String,
}

impl Drop for Running<'_> {
    fn drop(&mut self) {
        if let Ok(mut jobs) = self.registry.0.lock() {
            jobs.remove(&self.id);
        }
    }
}

pub(super) struct Worker {
    total: u64,
    // (sample number, monotonic bytes). Always released before returning to
    // the dispatcher or touching storage.
    latest: Mutex<(u64, u64)>,
    pub(super) cancelled: Arc<AtomicBool>,
    // Only the cancellation transaction and the one-way publication boundary
    // take this per-job gate. They do not hold a registry or transport lock.
    sealed: Mutex<bool>,
}

impl Worker {
    pub(super) fn new(total: u64) -> Self {
        Self {
            total,
            latest: Mutex::new((1, 0)),
            cancelled: Arc::default(),
            sealed: Mutex::new(false),
        }
    }

    pub(super) fn report(&self, transferred: u64) {
        if let Ok(mut latest) = self.latest.lock() {
            let bytes = transferred.min(self.total);
            if latest.1 < bytes {
                *latest = (latest.0 + 1, bytes);
            }
        }
    }

    pub(super) fn seal(&self) -> Result<(), String> {
        // The staged file has now been fully written and verified. Even this
        // last sample grants no publication, receipt or Undo authority.
        self.report(self.total);
        *self.sealed.lock().map_err(|_| "Copy control unavailable")? = true;
        if self.cancelled.load(Ordering::Acquire) {
            return Err("Copy cancelled before publication".into());
        }
        Ok(())
    }
}

pub(crate) fn progress(request: ProgressRequest) -> Result<LocalCopyProgress, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch || !catalog::valid_id(&request.operation_id) {
        return Err("Stale service epoch or invalid operation".into());
    }
    let worker = shared.live.lookup(&request.operation_id)?;
    let (sample, bytes_transferred, total_bytes) = match worker.as_ref() {
        None => (0, 0, 0),
        Some(worker) => {
            let (sample, bytes) = *worker.latest.lock().map_err(|_| "Missing progress")?;
            (sample, bytes, worker.total)
        }
    };
    Ok(LocalCopyProgress {
        epoch: request.epoch,
        operation_id: request.operation_id,
        active: worker.is_some(),
        sample,
        bytes_transferred,
        total_bytes,
    })
}

pub(crate) fn cancel(request: CancelRequest) -> Result<bool, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch
        || request.expected_version != 1
        || !catalog::valid_id(&request.operation_id)
        || !catalog::valid_id(&request.command_id)
    {
        return Err("Invalid copy control or stale epoch/version".into());
    }
    if let Some(worker) = shared.live.lookup(&request.operation_id)? {
        let sealed = worker
            .sealed
            .lock()
            .map_err(|_| "Copy control unavailable")?;
        shared.cancel(&request, !*sealed)?;
        worker.cancelled.store(true, Ordering::Release);
    } else {
        // No live claim: only an exact retry of a previously saved request is legal.
        shared.cancel(&request, false)?;
    }
    Ok(true)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn progress_and_control_match_the_shared_goldens() {
        let examples: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-progress.json"
        ))
        .unwrap();
        let _: ProgressRequest =
            serde_json::from_value(examples["request"]["params"].clone()).unwrap();
        let _: CancelRequest =
            serde_json::from_value(examples["cancel"]["params"].clone()).unwrap();
        for key in ["active", "inactive"] {
            let expected = &examples[key]["result"];
            let progress: LocalCopyProgress = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(serde_json::to_value(progress).unwrap(), *expected);
        }
    }

    #[test]
    fn samples_are_bounded_even_if_the_reader_never_polls() {
        let registry = Registry::default();
        let worker = Arc::new(Worker::new(20000));
        let running = registry.start("copy", worker.clone()).unwrap();
        for n in 0..100000 {
            worker.report(n);
        }
        worker.report(1);
        assert_eq!(*worker.latest.lock().unwrap(), (20001, 20000));
        drop(running);
        assert!(registry.lookup("copy").unwrap().is_none());
    }
}
