//! Per-window elapsed times for the actual file system operations. These
//! counters complement the write-size-normalized tuning histogram. No file
//! names, per-file allocations, I/O or locks are needed on the worker path.

use super::Task;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum IoPhase {
    Read,
    Write,
    Create,
    Flush,
    Publish,
    Cleanup,
    ServerCopy,
    // Diagnostic only. A refused request is not a successful server copy,
    // and a verification pass is not a single read for the route governor.
    ServerKey,
    ServerUnconfirmed,
    Verify,
    CloudRename,
    Reconcile,
    DestinationScan,
    SourceOpen,
    RouteProbe,
}

const PHASES: [IoPhase; IoPhase::RouteProbe as usize + 1] = [
    IoPhase::Read,
    IoPhase::Write,
    IoPhase::Create,
    IoPhase::Flush,
    IoPhase::Publish,
    IoPhase::Cleanup,
    IoPhase::ServerCopy,
    IoPhase::ServerKey,
    IoPhase::ServerUnconfirmed,
    IoPhase::Verify,
    IoPhase::CloudRename,
    IoPhase::Reconcile,
    IoPhase::DestinationScan,
    IoPhase::SourceOpen,
    IoPhase::RouteProbe,
];

/// A bounded summary of unusually long calls, retained across tuning windows.
/// The times can overlap. They are not additive, nor do they prove a timeout.
#[derive(Default)]
struct SlowCalls {
    count: AtomicU64,
    longest_ms: AtomicU64,
}

pub const SLOW_CALL: Duration = Duration::from_secs(2);

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct IoSample {
    pub read_ms: u64,
    pub write_ms: u64,
    /// Highest p95 across create, flush, rename and cleanup. Combining the
    /// counts would let fast opens mask a smaller number of stalled flushes.
    pub metadata_ms: u64,
    /// Number of observations, including unsuccessful calls.
    pub operations: u64,
    /// A server confirmed at least one offloaded range in this window.
    pub offloaded: bool,
}

// Upper bounds in milliseconds. Sub-millisecond operations count as 0, a
// stall beyond the final bucket saturates. Accuracy is finer near zero.
const BOUNDS: [u64; 32] = [
    0, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 384, 512, 768, 1024, 1536,
    2048, 3072, 4096, 6144, 8192, 12288, 16384, 24576, 32768, 65535,
];

#[derive(Default)]
struct Histogram([AtomicU64; BOUNDS.len()]);

impl Histogram {
    fn record(&self, elapsed: Duration) {
        let ms = elapsed.as_millis();
        let bucket = if ms == 0 {
            0
        } else {
            BOUNDS
                .partition_point(|n| u128::from(*n) < ms)
                .min(BOUNDS.len() - 1)
        };
        self.0[bucket].fetch_add(1, Ordering::Relaxed);
    }

    fn take(&self) -> (u64, u64) {
        let counts: [u64; BOUNDS.len()] =
            std::array::from_fn(|i| self.0[i].swap(0, Ordering::Relaxed));
        let total = counts.iter().sum::<u64>();
        let mut target = total - total / 20;
        for (amount, limit) in counts.into_iter().zip(BOUNDS) {
            if amount >= target {
                return (total, limit);
            }
            target -= amount;
        }
        (total, 0)
    }
}

#[derive(Default)]
pub(super) struct Timings {
    windows: [Histogram; IoPhase::ServerCopy as usize + 1],
    slow: [SlowCalls; PHASES.len()],
}

#[must_use = "hold the timer through the I/O being measured"]
pub struct IoTimer<'a> {
    task: &'a Task,
    phase: IoPhase,
    started: Instant,
}

impl Drop for IoTimer<'_> {
    fn drop(&mut self) {
        self.task.record_io(self.phase, self.started.elapsed());
    }
}

impl Task {
    /// Times an operation until drop, including early returns after an I/O error.
    pub fn time_io(&self, phase: IoPhase) -> IoTimer<'_> {
        IoTimer {
            task: self,
            phase,
            started: Instant::now(),
        }
    }

    pub fn measure_io<T>(&self, phase: IoPhase, work: impl FnOnce() -> T) -> T {
        let _timer = self.time_io(phase);
        work()
    }

    /// For paths which already track their own start times.
    pub fn record_io(&self, phase: IoPhase, duration: Duration) {
        if let Some(window) = self.io.windows.get(phase as usize) {
            window.record(duration);
        }
        if duration >= SLOW_CALL {
            let calls = &self.io.slow[phase as usize];
            let millis = u64::try_from(duration.as_millis()).unwrap_or(u64::MAX);
            calls.longest_ms.fetch_max(millis, Ordering::Relaxed);
            calls.count.fetch_add(1, Ordering::Relaxed);
        }
    }

    /// Read after the workers join. Each row gives the phase, the number
    /// of calls lasting at least SLOW_CALL and the longest in milliseconds.
    pub fn slow_io(&self) -> impl Iterator<Item = (IoPhase, u64, u64)> + '_ {
        PHASES.iter().filter_map(|&phase| {
            let calls = &self.io.slow[phase as usize];
            let count = calls.count.load(Ordering::Relaxed);
            (count > 0).then(|| (phase, count, calls.longest_ms.load(Ordering::Relaxed)))
        })
    }

    /// Called by the task's coordinator. A concurrent observation belongs to
    /// this or the following window and is never counted twice.
    pub fn take_io_sample(&self) -> IoSample {
        let take = |phase: IoPhase| self.io.windows[phase as usize].take();
        let (reads, read_ms) = take(IoPhase::Read);
        let (writes, write_ms) = take(IoPhase::Write);
        let (offloads, _) = take(IoPhase::ServerCopy);
        let mut operations = reads + writes + offloads;
        let mut metadata_ms = 0;
        for phase in [
            IoPhase::Create,
            IoPhase::Flush,
            IoPhase::Publish,
            IoPhase::Cleanup,
        ] {
            let (count, p95) = take(phase);
            operations += count;
            metadata_ms = metadata_ms.max(p95);
        }
        IoSample {
            read_ms,
            write_ms,
            metadata_ms,
            operations,
            offloaded: offloads > 0,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn slow_calls_survive_sampling_without_changing_route_feedback() {
        let task = Task::default();
        for (index, &phase) in PHASES.iter().enumerate() {
            assert_eq!(phase as usize, index);
            task.record_io(phase, SLOW_CALL - Duration::from_millis(1));
        }
        assert_eq!(task.slow_io().count(), 0);
        task.take_io_sample();
        task.record_io(IoPhase::ServerUnconfirmed, SLOW_CALL);
        task.record_io(IoPhase::Verify, Duration::from_secs(3));
        assert_eq!(task.take_io_sample(), IoSample::default());
        task.record_io(IoPhase::Publish, Duration::from_millis(4801));
        assert_eq!(task.take_io_sample().operations, 1);
        task.record_io(IoPhase::Publish, SLOW_CALL);
        task.record_io(IoPhase::Reconcile, Duration::MAX);
        assert_eq!(task.take_io_sample().operations, 1);
        assert_eq!(
            task.slow_io().collect::<Vec<_>>(),
            [
                (IoPhase::Publish, 2, 4801),
                (IoPhase::ServerUnconfirmed, 1, 2000),
                (IoPhase::Verify, 1, 3000),
                (IoPhase::Reconcile, 1, u64::MAX),
            ]
        );
    }

    #[test]
    fn one_window_keeps_the_slowest_metadata_phase_separate_from_bulk_io() {
        let task = Task::default();
        for _ in 0..19 {
            task.record_io(IoPhase::Read, Duration::from_millis(7));
        }
        task.record_io(IoPhase::Read, Duration::from_secs(5));
        task.record_io(IoPhase::Write, Duration::from_millis(11));
        for _ in 0..100 {
            task.record_io(IoPhase::Create, Duration::from_micros(400));
        }
        task.record_io(IoPhase::Cleanup, Duration::from_millis(175));
        task.record_io(IoPhase::ServerCopy, Duration::from_secs(3));
        assert_eq!(
            task.take_io_sample(),
            IoSample {
                read_ms: 8,
                write_ms: 12,
                metadata_ms: 192,
                operations: 123,
                offloaded: true,
            }
        );
        assert_eq!(task.take_io_sample(), IoSample::default());
        task.record_io(IoPhase::Publish, Duration::MAX);
        assert_eq!(task.take_io_sample().metadata_ms, 65535);
    }

    #[test]
    fn concurrent_io_is_counted_exactly_once_including_failed_attempts() {
        let task = Task::default();
        let mut count = 0;
        std::thread::scope(|threads| {
            for _ in 0..4 {
                threads.spawn(|| {
                    for _ in 0..2500 {
                        let _ = task.measure_io(IoPhase::Flush, || Err::<(), _>("test failure"));
                    }
                });
            }
            for _ in 0..20 {
                count += task.take_io_sample().operations;
                std::thread::yield_now();
            }
        });
        count += task.take_io_sample().operations;
        assert_eq!(count, 10_000);
    }
}
