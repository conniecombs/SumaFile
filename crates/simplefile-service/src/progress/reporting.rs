//! Progress emission and cancellation helpers for transfers.

use simplefile_core::models::ProgressUpdate;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex as StdMutex};
use std::time::{Duration, Instant};

/// The I/O retries of one lane, for the scheduler.
#[derive(Default)]
pub(crate) struct RetryCounts {
    /// Every retry.
    pub(crate) all: AtomicU64,
    /// Files whose first retry it was: a file retried again and again counts
    /// once.
    pub(crate) files: AtomicU64,
}

/// A file's bytes are reported every this many bytes, and at least every
/// [`PROGRESS_TIME_STEP`] while they change, so that a slow file's line moves.
pub(crate) const PROGRESS_BYTE_STEP: u64 = 4 * 1024 * 1024;
pub(crate) const PROGRESS_TIME_STEP: Duration = Duration::from_millis(500);
pub(crate) const PROGRESS_MIN_INTERVAL: Duration = Duration::from_millis(80);

pub(crate) fn check_cancelled(cancel: &Arc<AtomicBool>) -> Result<(), String> {
    if cancel.load(Ordering::Relaxed) {
        Err("Operation cancelled".to_string())
    } else {
        Ok(())
    }
}

pub(crate) struct ProgressContext<'a> {
    pub(crate) emit: &'a dyn Fn(ProgressUpdate),
    pub(crate) operation_id: &'a str,
    pub(crate) operation_type: &'a str,
    pub(crate) cancel: &'a Arc<AtomicBool>,
    pub(crate) total_bytes: &'a Arc<AtomicU64>,
    pub(crate) total_files: &'a Arc<AtomicU64>,
    pub(crate) completed_files: &'a Arc<AtomicU64>,
    pub(crate) last_running_emit: StdMutex<Instant>,
    pub(crate) retry_count: Option<&'a RetryCounts>,
    pub(crate) rate_limit: Option<&'a super::resources::RateLimit>,
    /// Where the adaptive scheduler collects write latency, when it is tuning.
    pub(crate) write_latency: Option<&'a sumafile_transfer::tuning::LatencyHistogram>,
    /// The bytes written to destinations in the pass; see
    /// `ProgressUpdate::transferred`.
    pub(crate) transferred: Option<&'a AtomicU64>,
    /// Set while this file waits for a flush ([`Self::saving`]), for the
    /// coordinator of the pass, which says so in the list of the files in
    /// flight. `None` where nothing lists them.
    pub(crate) saving: Option<&'a AtomicBool>,
    /// What every thread of the task shares: what its destination can
    /// hold, and whether it is paused.
    pub(crate) task: &'a sumafile_transfer::task::Task,
}

impl ProgressContext<'_> {
    pub(crate) fn check_cancelled(&self) -> Result<(), String> {
        check_cancelled(self.cancel)
    }

    /// Call before a destination write of `bytes`; pass the result to
    /// [`Self::write_finished`]. Reads the clock only when the scheduler is
    /// listening and the write is large enough to say something about the
    /// device, so small files and untuned copies pay nothing.
    pub(crate) fn write_started(&self, bytes: usize) -> Option<Instant> {
        (self.write_latency.is_some() && sumafile_transfer::tuning::LatencyHistogram::times(bytes))
            .then(Instant::now)
    }

    /// Count a successful write of `bytes` toward the bytes transferred, and
    /// record how long it took: relaxed counter increments.
    pub(crate) fn write_finished(&self, started: Option<Instant>, bytes: usize) {
        self.wrote(bytes as u64);
        if let (Some(histogram), Some(started)) = (self.write_latency, started) {
            histogram.record(started.elapsed(), bytes);
        }
    }

    /// The file is about to be flushed: it is said to be saving until what
    /// this returns is dropped. Only a flag is set, so the flush waits for
    /// nobody, and the coordinator reads it at its own pace.
    pub(crate) fn saving(&self) -> Saving<'_> {
        Saving::begin(self.saving)
    }

    /// `bytes` were written to a destination.
    pub(crate) fn wrote(&self, bytes: u64) {
        if let Some(transferred) = self.transferred {
            transferred.fetch_add(bytes, Ordering::Relaxed);
        }
    }

    pub(crate) fn emit(
        &self,
        current: u64,
        current_item: String,
        status: &str,
        error: Option<String>,
    ) {
        self.emit_with_total(
            current,
            self.total_bytes.load(Ordering::Relaxed),
            current_item,
            status,
            error,
        );
    }

    pub(crate) fn emit_with_total(
        &self,
        current: u64,
        total: u64,
        current_item: String,
        status: &str,
        error: Option<String>,
    ) {
        if status == "running" && !self.should_emit_running() {
            return;
        }
        self.emit_now(current, total, current_item, status, error);
    }

    pub(crate) fn emit_now(
        &self,
        current: u64,
        total: u64,
        current_item: String,
        status: &str,
        error: Option<String>,
    ) {
        (self.emit)(ProgressUpdate {
            operation_id: self.operation_id.to_string(),
            operation_type: self.operation_type.to_string(),
            current,
            total,
            current_files: self.completed_files.load(Ordering::Relaxed),
            total_files: self.total_files.load(Ordering::Relaxed),
            current_item,
            status: status.to_string(),
            error,
            transferred: self
                .transferred
                .map_or(0, |transferred| transferred.load(Ordering::Relaxed)),
        });
    }

    pub(crate) fn finalizing(&self, current: u64, current_item: String) {
        let total = self.total_bytes.load(Ordering::Relaxed).max(current);
        self.emit_with_total(current, total, current_item, "finalizing", None);
    }

    pub(crate) fn should_emit_running(&self) -> bool {
        let now = Instant::now();
        let Ok(mut last) = self.last_running_emit.lock() else {
            return true;
        };
        if now.duration_since(*last) < PROGRESS_MIN_INTERVAL {
            return false;
        }
        *last = now;
        true
    }

    pub(crate) fn complete_file(&self, current: u64, current_item: String) {
        self.complete_files(1, current, current_item);
    }

    pub(crate) fn complete_files(&self, count: u64, current: u64, current_item: String) {
        if count > 0 {
            let completed = self
                .completed_files
                .fetch_add(count, Ordering::Relaxed)
                .saturating_add(count);
            let known = self.total_files.load(Ordering::Relaxed);
            if completed > known {
                self.total_files.store(completed, Ordering::Relaxed);
            }
        }

        let total = self.total_bytes.load(Ordering::Relaxed).max(current);
        self.emit_with_total(current, total, current_item, "running", None);
    }
}

/// A file that is being flushed, for as long as this lives.
pub(crate) struct Saving<'a>(Option<&'a AtomicBool>);

impl<'a> Saving<'a> {
    pub(crate) fn begin(flag: Option<&'a AtomicBool>) -> Self {
        if let Some(flag) = flag {
            flag.store(true, Ordering::Relaxed);
        }
        Self(flag)
    }
}

impl Drop for Saving<'_> {
    fn drop(&mut self) {
        if let Some(flag) = self.0 {
            flag.store(false, Ordering::Relaxed);
        }
    }
}

/// The log line of a flush of `path` that took `took`, with the `bytes`
/// written since the flush before it; `what` names the flush. A flush that
/// took [`sumafile_transfer::resume::FLUSH_TARGET`] or longer is an info
/// record, any other a debug record: a transfer of many small files flushes
/// each of them, and their lines are written only when the log is set to
/// everything. A long flush is no problem to report, so neither is in a
/// log that keeps problems only.
pub(crate) fn log_flush(what: &str, path: &std::path::Path, bytes: u64, took: Duration) {
    let level = if took >= sumafile_transfer::resume::FLUSH_TARGET {
        log::Level::Info
    } else {
        log::Level::Debug
    };
    log::log!(
        level,
        "{what} took {} ms for {bytes} bytes since the last flush [{}]",
        took.as_millis(),
        path.display()
    );
}

pub(crate) struct CopyContext<'a> {
    pub(crate) progress: &'a ProgressContext<'a>,
    pub(crate) operation_id: &'a str,
    /// The ownership records of the folders this pass writes into.
    pub(crate) records: &'a crate::transfer_journal::FolderRecords,
    pub(crate) network: bool,
    pub(crate) policy: super::tuning::Policy,
}

impl CopyContext<'_> {
    pub(crate) fn buffer_size(&self) -> usize {
        self.policy.buffer_bytes(self.network)
    }
}

/// One path-free line per affected pass. In particular, do not log from the
/// worker or emit one warning per file on a slow provider.
pub(super) fn report_slow_io(progress: &ProgressContext<'_>, mounted_cloud: bool) {
    if let Some(line) = slow_io_summary(progress.task, progress.operation_id, mounted_cloud) {
        log::warn!("{line}");
    }
}

fn slow_io_summary(
    task: &sumafile_transfer::task::Task,
    operation_id: &str,
    mounted_cloud: bool,
) -> Option<String> {
    use std::fmt::Write;
    let mut waits = task.slow_io().peekable();
    waits.peek()?;
    // Only echo the desktop's numeric operation IDs. Other IPC clients can
    // choose arbitrary identifiers, including paths and control characters.
    let id = match operation_id
        .strip_prefix("op_")
        .and_then(|s| s.split_once('_'))
    {
        Some((time, counter))
            if [time, counter]
                .iter()
                .all(|s| (1..=20).contains(&s.len()) && s.bytes().all(|b| b.is_ascii_digit())) =>
        {
            operation_id
        }
        _ => "-",
    };
    let threshold = sumafile_transfer::task::SLOW_CALL.as_millis();
    let mut line = format!(
        "Slow transfer calls id={id} mounted_cloud={mounted_cloud} threshold_ms={threshold}"
    );
    for (phase, count, longest_ms) in waits {
        let _ = write!(line, " {phase:?}(count={count},max_ms={longest_ms})");
    }
    Some(line)
}

#[cfg(test)]
mod slow_io_tests {
    use super::*;
    use sumafile_transfer::task::{IoPhase, Task, SLOW_CALL};

    #[test]
    fn report_only_slow_phases_and_omit_untrusted_ids() {
        let task = Task::default();
        assert_eq!(slow_io_summary(&task, "op_1_2", false), None);
        task.record_io(IoPhase::Read, Duration::from_millis(8));
        task.record_io(IoPhase::Publish, SLOW_CALL);
        task.record_io(IoPhase::Publish, Duration::from_secs(17));
        task.take_io_sample();
        let line = slow_io_summary(&task, "op_123_456", true).unwrap();
        assert!(line.contains("id=op_123_456 mounted_cloud=true"));
        assert!(line.ends_with("Publish(count=2,max_ms=17000)"));
        assert!(!line.contains("Read"));
        for id in ["op_123_456\nother", "op_1_2_3", "op_12_", r"V:\private"] {
            let line = slow_io_summary(&task, id, false).unwrap();
            assert!(line.contains("id=- mounted_cloud=false"));
            assert!(!line.contains(id));
        }
    }
}
