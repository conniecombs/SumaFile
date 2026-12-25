//! Disposable live state. Only the catalog and ticket establish a durable fact.
//! One counter per admitted copy, no subscriber queues and no IPC in the worker.
use super::{catalog, shared_session};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};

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

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SetPause {
    epoch: String,
    pub(super) operation_id: String,
    pub(super) command_id: String,
    pub(super) expected_version: i64,
    pub(super) paused: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyPause {
    epoch: String,
    operation_id: String,
    version: i64,
    active: bool,
    requested: bool,
    paused: bool,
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

#[derive(Default)]
struct Gate {
    sealed: bool,
    version: i64,
    parked: bool,
}

impl Gate {
    fn requested(&self) -> bool {
        self.version % 2 == 1
    }
}

pub(super) struct Worker {
    total: u64,
    // (sample number, monotonic bytes). Always released before returning to
    // the dispatcher or touching storage.
    latest: Mutex<(u64, u64)>,
    pub(super) cancelled: Arc<AtomicBool>,
    // The worker releases this per-job gate while parked. No registry lock,
    // database transaction or connection to a particular client is required.
    gate: Mutex<Gate>,
    wake: Condvar,
}

impl Worker {
    pub(super) fn new(total: u64) -> Self {
        Self {
            total,
            latest: Mutex::new((1, 0)),
            cancelled: Arc::default(),
            gate: Mutex::new(Gate::default()),
            wake: Condvar::new(),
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

    // Only the worker can report a real pause, before any writes or after
    // verification. The last check and sealing publication share one lock.
    pub(super) fn checkpoint(&self, publishing: bool) -> Result<bool, String> {
        if publishing {
            self.report(self.total);
        }
        let mut gate = self.gate.lock().map_err(|_| "Copy control unavailable")?;
        while gate.requested() && !self.cancelled.load(Ordering::Acquire) {
            gate.parked = true;
            gate = self
                .wake
                .wait(gate)
                .map_err(|_| "Copy control unavailable")?;
        }
        gate.parked = false;
        if publishing {
            gate.sealed = true;
        }
        Ok(!self.cancelled.load(Ordering::Acquire))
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

pub(crate) fn pause_state(request: ProgressRequest) -> Result<LocalCopyPause, String> {
    pause_control(&request.epoch, &request.operation_id, None)
}

pub(crate) fn set_pause(request: SetPause) -> Result<LocalCopyPause, String> {
    if !catalog::valid_id(&request.command_id) {
        return Err("Invalid pause command ID".into());
    }
    pause_control(&request.epoch, &request.operation_id, Some(&request))
}

fn pause_control(
    caller: &str,
    id: &str,
    change: Option<&SetPause>,
) -> Result<LocalCopyPause, String> {
    let (shared, epoch) = shared_session()?;
    if caller != epoch || !catalog::valid_id(id) {
        return Err("Stale service epoch or invalid operation".into());
    }
    // The adapter has just one pipe. A parked blocking task would prevent
    // runtime shutdown if that pipe closed, with no way to reconnect.
    #[cfg(feature = "engine-pilot")]
    let engine = super::handoff::active();
    #[cfg(not(feature = "engine-pilot"))]
    let engine = false;
    if change.is_some() && !engine {
        return Err("Pause controls require the reconnectable copy engine".into());
    }
    let (version, active, parked) = if let Some(worker) = shared.live.lookup(id)? {
        let mut gate = worker.gate.lock().map_err(|_| "Copy control unavailable")?;
        let active = engine && !gate.sealed && !worker.cancelled.load(Ordering::Acquire);
        if let Some(request) = change {
            // Publish a new request to the worker only after its durable commit.
            let version = shared.pause(request, active.then_some(gate.version))?;
            if active && version != gate.version {
                gate.version = version;
                worker.wake.notify_all();
            }
        }
        (gate.version, active, gate.parked)
    } else {
        // Retain the version for lost replies. Never revive a worker or
        // authorize a fresh resume after a crash or terminal receipt.
        let version = match change {
            Some(request) => shared.pause(request, None)?,
            None => shared.pause_version(id)?,
        };
        (version, false, false)
    };
    let requested = active && version % 2 == 1;
    Ok(LocalCopyPause {
        epoch: epoch.to_owned(),
        operation_id: id.to_owned(),
        version,
        active,
        requested,
        paused: requested && parked,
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
        let gate = worker.gate.lock().map_err(|_| "Copy control unavailable")?;
        shared.cancel(&request, !gate.sealed)?;
        worker.cancelled.store(true, Ordering::Release);
        worker.wake.notify_all();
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
    fn publication_parks_after_verification_and_cancellation_wins_before_sealing() {
        use std::time::{Duration, Instant};

        for cancel in [false, true] {
            let worker = Arc::new(Worker::new(65536));
            assert!(worker.checkpoint(false).unwrap());
            // The request arrived after the first safe point, during staging.
            worker.gate.lock().unwrap().version = 1;
            let publisher = worker.clone();
            let pending = std::thread::spawn(move || publisher.checkpoint(true));
            let deadline = Instant::now() + Duration::from_secs(5);
            while !worker.gate.lock().unwrap().parked {
                assert!(!pending.is_finished() && Instant::now() < deadline);
                std::thread::sleep(Duration::from_millis(1));
            }
            assert_eq!(worker.latest.lock().unwrap().1, worker.total);
            {
                let mut gate = worker.gate.lock().unwrap();
                assert!(!gate.sealed);
                if cancel {
                    worker.cancelled.store(true, Ordering::Release);
                } else {
                    gate.version = 2;
                }
                worker.wake.notify_all();
            }
            assert_eq!(pending.join().unwrap().unwrap(), !cancel);
            let gate = worker.gate.lock().unwrap();
            assert!(gate.sealed && !gate.parked);
        }
    }

    #[test]
    fn pause_requests_and_worker_states_match_the_shared_goldens() {
        let examples: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-pause.json"
        ))
        .unwrap();
        let _: ProgressRequest = serde_json::from_value(examples["get"]["params"].clone()).unwrap();
        for key in ["pause", "resume"] {
            let _: SetPause = serde_json::from_value(examples[key]["params"].clone()).unwrap();
        }
        for key in ["requested", "parked", "resumed", "inactive"] {
            let expected = &examples[key]["result"];
            let state: LocalCopyPause = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(serde_json::to_value(state).unwrap(), *expected);
        }
    }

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
