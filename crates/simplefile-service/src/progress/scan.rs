//! How many folders a pass reads at once at each side.
//!
//! A listing of a source folder holds a permit of the source. Making a
//! destination folder ready and listing it are one visit, and hold a permit
//! of the destination. The number of permits of a side can be changed while
//! the pass runs, which is how the automatic modes tune it.

use super::resources::RateLimit;
use crate::transfer_reliability::{Failure, FailureKind, Retry};
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Condvar, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};
use sumafile_transfer::task::Task;

/// The two ends of a transfer.
// Until the tuner reads the sides, only the tests name them.
#[cfg_attr(not(test), expect(dead_code))]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Side {
    Source,
    Destination,
}

/// One side of a pass's scan: how many folders are read there at once, and
/// what the tuner reads of it.
pub(crate) struct SideScan {
    pub(crate) permits: Permits,
    /// Entries listed so far.
    pub(crate) entries: AtomicU64,
    /// Listings tried again so far because the transport failed.
    pub(crate) retries: AtomicU64,
}

impl SideScan {
    fn new(limit: usize) -> Self {
        Self {
            permits: Permits::new(limit),
            entries: AtomicU64::new(0),
            retries: AtomicU64::new(0),
        }
    }
}

/// Both sides of a pass's scan.
pub(crate) struct Sides {
    pub(crate) source: SideScan,
    pub(crate) destination: SideScan,
}

impl Sides {
    /// With the folders read at once at the source and at the destination.
    pub(crate) fn new((source, destination): (usize, usize)) -> Self {
        Self {
            source: SideScan::new(source),
            destination: SideScan::new(destination),
        }
    }
}

/// Tries a listing again as a file's read is tried again: the same errors,
/// the same number of tries, the same waits.
pub(crate) struct Again<'a> {
    retry: Retry,
    side: &'a SideScan,
    task: &'a Task,
    cancel: &'a AtomicBool,
    limiter: &'a RateLimit,
}

impl<'a> Again<'a> {
    /// `tries` is the number of tries and the first wait, as the policy
    /// has them for a file.
    pub(crate) fn new(
        tries: (u32, Duration),
        side: &'a SideScan,
        task: &'a Task,
        cancel: &'a AtomicBool,
        limiter: &'a RateLimit,
    ) -> Self {
        Self {
            retry: Retry::with_limits(tries.0, tries.1),
            side,
            task,
            cancel,
            limiter,
        }
    }

    /// Waits before the next try at a listing that failed with `error`, or
    /// returns the failure that ends the tries: an error that does not
    /// pass, one that has outlasted its tries, a drive that is gone, or a
    /// cancel. `source` and `destination` are the folder's two ends. While
    /// it waits the row says so, as it does for a file.
    pub(crate) fn wait(
        &mut self,
        error: Failure,
        source: &Path,
        destination: &Path,
    ) -> Result<(), Failure> {
        if error.kind.is_retryable() {
            // Another try would fail the same way on a drive that left, and
            // on another drive put in its place it would read the wrong one.
            match super::drives::look(self.task, source, destination) {
                super::drives::Drives::Here => {}
                super::drives::Drives::Lost(_) => return Err(error),
                super::drives::Drives::Another(root) => {
                    return Err(Failure::another_drive(&root));
                }
            }
        }
        let reason = error.to_string();
        // A folder held open elsewhere says nothing about the transport;
        // only transient I/O is told to the tuner.
        let transport = error.kind == FailureKind::Retryable;
        let delay = self.retry.failed_with(error)?;
        if transport {
            self.side.retries.fetch_add(1, Ordering::Relaxed);
        }
        self.limiter.retrying(delay, &reason);
        crate::transfer_reliability::wait(delay, self.cancel).map_err(|_| Failure::cancelled())
    }
}

/// How long a taker waits before it asks again whether the pass has ended.
const ENDED_POLL: Duration = Duration::from_millis(50);

/// The permits of one side.
pub(crate) struct Permits {
    state: Mutex<State>,
    returned: Condvar,
}

struct State {
    limit: usize,
    out: usize,
    /// Since when every permit has been out, while they are.
    all_out_since: Option<Instant>,
    /// For how long every permit was out before `all_out_since`, since it
    /// was last asked.
    all_out_for: Duration,
}

impl State {
    /// Starts or ends the time in which every permit is out.
    fn note(&mut self, now: Instant) {
        let all_out = self.out >= self.limit;
        match (all_out, self.all_out_since) {
            (true, None) => self.all_out_since = Some(now),
            (false, Some(since)) => {
                self.all_out_for += now.saturating_duration_since(since);
                self.all_out_since = None;
            }
            _ => {}
        }
    }
}

impl Permits {
    pub(crate) fn new(limit: usize) -> Self {
        Self {
            state: Mutex::new(State {
                limit: limit.max(1),
                out: 0,
                all_out_since: None,
                all_out_for: Duration::ZERO,
            }),
            returned: Condvar::new(),
        }
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// Waits for a permit. `None` once `ended` says that the pass is over.
    pub(crate) fn take(&self, ended: &dyn Fn() -> bool) -> Option<Permit<'_>> {
        let mut state = self.state();
        loop {
            if ended() {
                return None;
            }
            if state.out < state.limit {
                state.out += 1;
                state.note(Instant::now());
                return Some(Permit(self));
            }
            state = self
                .returned
                .wait_timeout(state, ENDED_POLL)
                .unwrap_or_else(PoisonError::into_inner)
                .0;
        }
    }

    /// Changes the number of permits. More let those who wait in at once;
    /// fewer hold from the next permit that comes back.
    #[cfg_attr(not(test), expect(dead_code))]
    pub(crate) fn resize(&self, limit: usize) {
        let mut state = self.state();
        state.limit = limit.max(1);
        state.note(Instant::now());
        self.returned.notify_all();
    }

    #[cfg_attr(not(test), expect(dead_code))]
    pub(crate) fn limit(&self) -> usize {
        self.state().limit
    }

    /// For how long every permit was out since this was last asked.
    #[cfg_attr(not(test), expect(dead_code))]
    pub(crate) fn all_out(&self) -> Duration {
        let now = Instant::now();
        let mut state = self.state();
        if let Some(since) = state.all_out_since.replace(now) {
            state.all_out_for += now.saturating_duration_since(since);
        } else {
            state.all_out_since = None;
        }
        std::mem::take(&mut state.all_out_for)
    }
}

/// One folder being read at a side. Dropping it gives the permit back.
pub(crate) struct Permit<'a>(&'a Permits);

impl Drop for Permit<'_> {
    fn drop(&mut self) {
        let mut state = self.0.state();
        state.out = state.out.saturating_sub(1);
        state.note(Instant::now());
        self.0.returned.notify_one();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    use std::thread;

    const NEVER: &dyn Fn() -> bool = &|| false;

    #[test]
    fn no_more_permits_are_out_than_the_number() {
        let permits = Permits::new(3);
        let (now, most) = (AtomicUsize::new(0), AtomicUsize::new(0));
        thread::scope(|scope| {
            for _ in 0..12 {
                scope.spawn(|| {
                    let _permit = permits.take(NEVER).unwrap();
                    most.fetch_max(now.fetch_add(1, Ordering::SeqCst) + 1, Ordering::SeqCst);
                    thread::sleep(Duration::from_millis(10));
                    now.fetch_sub(1, Ordering::SeqCst);
                });
            }
        });
        assert_eq!(most.load(Ordering::SeqCst), 3);
    }

    #[test]
    fn more_permits_let_the_one_who_waits_in() {
        let permits = Permits::new(1);
        let held = permits.take(NEVER).unwrap();
        let taken = AtomicBool::new(false);
        thread::scope(|scope| {
            scope.spawn(|| {
                let _second = permits.take(NEVER).unwrap();
                taken.store(true, Ordering::SeqCst);
            });
            thread::sleep(Duration::from_millis(30));
            assert!(!taken.load(Ordering::SeqCst), "taken past the number");
            permits.resize(2);
        });
        assert!(taken.load(Ordering::SeqCst));
        assert_eq!(permits.limit(), 2);
        drop(held);
    }

    #[test]
    fn fewer_permits_hold_from_the_next_that_comes_back() {
        let permits = Permits::new(2);
        let (first, second) = (permits.take(NEVER).unwrap(), permits.take(NEVER).unwrap());
        permits.resize(1);
        let taken = AtomicBool::new(false);
        thread::scope(|scope| {
            scope.spawn(|| {
                let _third = permits.take(NEVER).unwrap();
                taken.store(true, Ordering::SeqCst);
            });
            // One back leaves one out, which is the number now.
            drop(first);
            thread::sleep(Duration::from_millis(30));
            assert!(!taken.load(Ordering::SeqCst), "taken past the number");
            drop(second);
        });
        assert!(taken.load(Ordering::SeqCst));
    }

    #[test]
    fn one_who_waits_gives_up_when_the_pass_ends() {
        let permits = Permits::new(1);
        let _held = permits.take(NEVER).unwrap();
        let ended = AtomicBool::new(false);
        thread::scope(|scope| {
            let waiting = scope.spawn(|| permits.take(&|| ended.load(Ordering::SeqCst)).is_none());
            thread::sleep(Duration::from_millis(20));
            ended.store(true, Ordering::SeqCst);
            assert!(
                waiting.join().unwrap(),
                "a permit was handed out after the end"
            );
        });
    }

    /// What the tuner reads: a side whose permits were all out for most of
    /// a window was kept busy, and only then does its rate say anything.
    #[test]
    fn the_time_with_every_permit_out_is_told_once() {
        let permits = Permits::new(2);
        let first = permits.take(NEVER).unwrap();
        thread::sleep(Duration::from_millis(40));
        assert_eq!(permits.all_out(), Duration::ZERO, "one of two is out");
        let second = permits.take(NEVER).unwrap();
        thread::sleep(Duration::from_millis(60));
        let busy = permits.all_out();
        assert!(busy >= Duration::from_millis(50), "{busy:?}");
        drop((first, second));
        thread::sleep(Duration::from_millis(40));
        let idle = permits.all_out();
        assert!(idle < Duration::from_millis(30), "{idle:?}");
        // Fewer permits than are out: every permit is out.
        let _one = permits.take(NEVER).unwrap();
        permits.resize(1);
        thread::sleep(Duration::from_millis(40));
        assert!(permits.all_out() >= Duration::from_millis(30));
    }
}
