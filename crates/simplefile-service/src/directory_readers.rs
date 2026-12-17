//! Isolate directory enumeration per volume. A provider may block inside a
//! synchronous Windows call even after the pane is gone. Never let such calls
//! occupy the service's shared blocking pool or delay process shutdown.
use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, Weak};
use std::time::{Duration, Instant};
use tokio::sync::{oneshot, Semaphore};

const IDLE: Duration = Duration::from_secs(12);
const SHARE_IDLE: Duration = Duration::from_secs(8);
const RETRY_DELAY: Duration = Duration::from_secs(2);
const BUSY: &str = "This drive is still busy. Try the folder again in a moment.";
const DRIVES: usize = 26;
const UNC: usize = DRIVES;
const OTHER: usize = UNC + 1;

/// Select a bounded lane without probing the provider or resolving a path.
fn lane(path: &str) -> usize {
    let path = path.trim_start();
    let plain = path
        .strip_prefix(r"\\?\")
        .or_else(|| path.strip_prefix(r"\\.\"))
        .unwrap_or(path);
    match plain.as_bytes() {
        [letter, b':', ..] if letter.is_ascii_alphabetic() => {
            (letter.to_ascii_uppercase() - b'A') as usize
        }
        _ if path.starts_with(r"\\") || path.starts_with("//") => UNC,
        _ => OTHER,
    }
}

/// Group normal, forward-slash and extended UNC spelling without calling a redirector.
fn share_key(path: &str) -> String {
    let normalized = path.trim_start().replace('/', "\\").to_lowercase();
    let unc = normalized.trim_start_matches('\\');
    let unc = unc
        .strip_prefix(r"?\unc\")
        .or_else(|| unc.strip_prefix(r".\unc\"))
        .unwrap_or(unc);
    unc.split('\\')
        .filter(|part| !part.is_empty())
        .take(2)
        .collect::<Vec<_>>()
        .join("\\")
}

struct StalledRead {
    path: String,
    expired: Instant,
    worker: Weak<Pulse>,
}

pub(crate) struct DirectoryReaders {
    lanes: [Arc<Semaphore>; OTHER + 1],
    shares: Mutex<HashMap<String, Weak<Semaphore>>>,
    stalled: Mutex<VecDeque<StalledRead>>,
}

impl Default for DirectoryReaders {
    fn default() -> Self {
        Self {
            lanes: std::array::from_fn(|i| Arc::new(Semaphore::new(if i == UNC { 8 } else { 2 }))),
            shares: Mutex::default(),
            stalled: Mutex::default(),
        }
    }
}

pub(crate) struct Pulse {
    start: Instant,
    last_ns: AtomicU64,
    expired: AtomicBool,
}

impl Pulse {
    fn new() -> Self {
        Self {
            start: Instant::now(),
            last_ns: AtomicU64::new(0),
            expired: AtomicBool::new(false),
        }
    }

    pub(crate) fn progress(&self) -> Result<(), String> {
        if self.expired.load(Ordering::Acquire) {
            return Err("Stopped reading the unresponsive folder".into());
        }
        self.last_ns
            .store(self.start.elapsed().as_nanos() as u64, Ordering::Release);
        Ok(())
    }

    fn remaining(&self, idle: Duration, elapsed: Duration) -> Duration {
        let last = Duration::from_nanos(self.last_ns.load(Ordering::Acquire));
        idle.saturating_sub(elapsed.saturating_sub(last))
    }
}

// Dropping the waiting future must also stop enumeration after the next OS
// call returns. The worker keeps ownership of its permits until then.
struct StopOnDrop(Arc<Pulse>);

impl Drop for StopOnDrop {
    fn drop(&mut self) {
        self.0.expired.store(true, Ordering::Release);
    }
}

impl DirectoryReaders {
    pub(crate) async fn read<F, R>(&self, path: String, task: F) -> Result<R, String>
    where
        F: FnOnce(String, &Pulse) -> R + Send + 'static,
        R: Send + 'static,
    {
        let idle = if lane(&path) == UNC { SHARE_IDLE } else { IDLE };
        self.read_with_idle_budget(path, idle, task).await
    }

    fn share_slot(&self, path: &str) -> Result<Arc<Semaphore>, String> {
        let key = share_key(path);
        let mut shares = self.shares.lock().map_err(|_| BUSY.to_owned())?;
        if let Some(slot) = shares.get(&key).and_then(Weak::upgrade) {
            return Ok(slot);
        }
        shares.retain(|_, slot| slot.strong_count() > 0);
        if shares.len() >= 64 {
            return Err(BUSY.into());
        }
        let slot = Arc::new(Semaphore::new(2));
        shares.insert(key, Arc::downgrade(&slot));
        Ok(slot)
    }

    async fn read_with_idle_budget<F, R>(
        &self,
        path: String,
        idle: Duration,
        task: F,
    ) -> Result<R, String>
    where
        F: FnOnce(String, &Pulse) -> R + Send + 'static,
        R: Send + 'static,
    {
        let index = lane(&path);
        let requested = path
            .replace('/', "\\")
            .trim_end_matches('\\')
            .to_lowercase();
        if let Ok(mut stalled) = self.stalled.lock() {
            stalled.retain(|r| r.expired.elapsed() < RETRY_DELAY && r.worker.strong_count() > 0);
            if stalled.iter().any(|r| r.path == requested) {
                return Err(BUSY.into());
            }
        }
        // One stalled NAS must not consume every UNC worker. Wait for its
        // private permit before touching the shared ceiling.
        let admission = async {
            let share = if index == UNC {
                Some(
                    self.share_slot(&path)?
                        .acquire_owned()
                        .await
                        .map_err(|e| e.to_string())?,
                )
            } else {
                None
            };
            let slot = self.lanes[index]
                .clone()
                .acquire_owned()
                .await
                .map_err(|e| e.to_string())?;
            Ok::<_, String>((slot, share))
        };
        let permit = tokio::time::timeout(idle.min(RETRY_DELAY), admission)
            .await
            .map_err(|_| BUSY.to_owned())??;
        let pulse = Arc::new(Pulse::new());
        let _stop = StopOnDrop(pulse.clone());
        let worker = pulse.clone();
        let (send, mut receive) = oneshot::channel();
        std::thread::Builder::new()
            .name("sumafile-read-directory".into())
            .spawn(move || {
                // A timed out read keeps its own slot until the OS call actually
                // returns. Repeated attempts cannot create unbounded threads.
                let _permit = permit;
                let _ = send.send(task(path, &worker));
            })
            .map_err(|e| e.to_string())?;
        // A check before the first provider call is not a fresh idle interval.
        // Charge only the time since the last actual progress, even when it
        // landed a millisecond after an earlier timer started.
        let mut remaining = idle;
        loop {
            if let Ok(reply) = tokio::time::timeout(remaining, &mut receive).await {
                return reply.map_err(|_| "The directory reader stopped unexpectedly".into());
            }
            remaining = pulse.remaining(idle, pulse.start.elapsed());
            if remaining.is_zero() {
                if let Ok(mut stalled) = self.stalled.lock() {
                    if stalled.len() >= 64 {
                        stalled.pop_front();
                    }
                    stalled.push_back(StalledRead {
                        path: requested,
                        expired: Instant::now(),
                        worker: Arc::downgrade(&pulse),
                    });
                }
                return Err(
                    "The drive stopped responding. Check its connection and refresh this folder."
                        .into(),
                );
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn progress_near_the_beginning_does_not_double_the_idle_budget() {
        let pulse = Pulse::new();
        let idle = Duration::from_secs(8);
        pulse.last_ns.store(5_000_000, Ordering::Release);
        assert_eq!(pulse.remaining(idle, idle), Duration::from_millis(5));
        assert!(pulse.remaining(idle, Duration::from_millis(8005)).is_zero());
        pulse.last_ns.store(7_500_000_000, Ordering::Release);
        assert_eq!(pulse.remaining(idle, idle), Duration::from_millis(7500));
    }

    #[tokio::test]
    async fn dropping_a_waiter_stops_the_reader_without_giving_away_its_slot() {
        let readers = Arc::new(DirectoryReaders::default());
        let owner = readers.clone();
        let (started, wait) = oneshot::channel();
        let (release, held) = std::sync::mpsc::channel();
        let (done, stopped) = oneshot::channel();
        let path = r"Q:\slow";
        let request = tokio::spawn(async move {
            owner
                .read(path.into(), move |_, pulse| {
                    let _ = started.send(());
                    let _ = held.recv_timeout(Duration::from_secs(5));
                    let _ = done.send(pulse.progress().is_err());
                })
                .await
        });
        wait.await.unwrap();
        request.abort();
        assert!(request.await.unwrap_err().is_cancelled());
        assert_eq!(readers.lanes[lane(path)].available_permits(), 1);
        release.send(()).unwrap();
        assert!(stopped.await.unwrap());
        let _both = readers.lanes[lane(path)].acquire_many(2).await.unwrap();
    }

    #[test]
    fn roots_are_classified_without_opening_a_device() {
        assert_eq!(lane(r"z:\one"), lane(r"\\?\Z:\two"));
        assert_eq!(lane(r"\\server\share"), UNC);
        assert_eq!(lane(r"\\?\UNC\server\share"), UNC);
        assert_ne!(lane(r"S:\"), lane(r"D:\"));
    }

    #[tokio::test]
    async fn an_unresponsive_share_cannot_use_the_other_shares_workers() {
        let readers = DirectoryReaders::default();
        let slow = readers.share_slot(r"\\nas\photos\work").unwrap();
        let _hold = slow.acquire_many(2).await.unwrap();
        for path in [r"\\?\UNC\NAS\photos\2026", "//nas/Photos/backups"] {
            assert_eq!(
                readers
                    .read_with_idle_budget(path.into(), Duration::from_millis(10), |_, _| 42)
                    .await
                    .unwrap_err(),
                BUSY
            );
        }
        assert_eq!(
            readers
                .read(r"\\nas\documents".into(), |_, _| 1)
                .await
                .unwrap(),
            1
        );
        assert_eq!(
            readers
                .read(r"\\other\photos".into(), |_, _| 2)
                .await
                .unwrap(),
            2
        );
    }

    #[tokio::test]
    async fn immediate_retries_wait_only_while_the_timed_out_call_is_stuck() {
        let readers = DirectoryReaders::default();
        let (release, held) = std::sync::mpsc::channel();
        let path = r"Z:\folder";
        let error = readers
            .read_with_idle_budget(path.into(), Duration::from_millis(25), move |_, _| {
                let _ = held.recv_timeout(Duration::from_secs(5));
            })
            .await
            .unwrap_err();
        assert!(error.contains("stopped responding"));
        assert_eq!(
            readers
                .read("z:/FOLDER/".into(), |_, _| 1)
                .await
                .unwrap_err(),
            BUSY
        );
        assert_eq!(
            readers.read(r"Z:\another".into(), |_, _| 2).await.unwrap(),
            2
        );
        release.send(()).unwrap();
        let _all = readers.lanes[lane(path)].acquire_many(2).await.unwrap();
        drop(_all);
        assert_eq!(readers.read(path.into(), |_, _| 3).await.unwrap(), 3);
    }

    #[tokio::test]
    async fn stalled_reads_are_bounded_and_do_not_hold_up_another_drive() {
        let readers = DirectoryReaders::default();
        let block = |_: String, pulse: &Pulse| {
            std::thread::sleep(Duration::from_millis(600));
            pulse.progress()
        };
        let budget = Duration::from_millis(40);
        let (one, two, other) = tokio::join!(
            readers.read_with_idle_budget(r"S:\a".into(), budget, block),
            readers.read_with_idle_budget(r"S:\b".into(), budget, block),
            readers.read(r"D:\local".into(), |_, _| 42),
        );
        assert!(one.unwrap_err().contains("stopped responding"));
        assert!(two.unwrap_err().contains("stopped responding"));
        assert_eq!(other.unwrap(), 42);
        assert!(readers
            .read_with_idle_budget(r"S:\c".into(), budget, |_, _| 42)
            .await
            .unwrap_err()
            .contains("still busy"));
    }
}
