//! Progress as seen by the coordinator. No channel reads, control decisions or UI emission.
use super::{lane_index, lane_load, ActiveFile, CopyResult, LaneReport, ReadyQueue, RetryCounts};
use std::collections::BTreeMap;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

pub(super) struct Pressure {
    saturated: bool,
    demand: bool,
}

#[derive(Default)]
pub(super) struct WorkerProgress {
    pub active: BTreeMap<usize, ActiveFile>,
    // Finished bytes and files used by the two lane controllers. Skipped,
    // resumed and renamed bytes can still count toward the task's readout.
    pub lane_done: [u64; 2],
    pub lane_files: [u64; 2],
    pub last_item: String,
    pub finishing: bool,
    carried: BTreeMap<usize, u64>,
    last_retries: [(u64, u64); 2],
    offset: u64,
    two_lanes: bool,
}

impl WorkerProgress {
    pub(super) fn new(offset: u64, two_lanes: bool) -> Self {
        Self {
            offset,
            two_lanes,
            ..Self::default()
        }
    }

    pub(super) fn begin(&mut self, index: usize, path: &Path, size: u64) -> Arc<AtomicBool> {
        self.finishing = false;
        self.last_item = path.to_string_lossy().into_owned();
        let carried = self.carried.remove(&index).unwrap_or(0);
        let file = ActiveFile::begun(self.last_item.clone(), carried, size);
        let flag = Arc::clone(&file.flag);
        self.active.insert(index, file);
        flag
    }

    pub(super) fn advance(&mut self, index: usize, current: u64) {
        if let Some(file) = self.active.get_mut(&index) {
            file.current = file.current.max(current);
        }
    }

    /// The completed file stays on the row between dispatches, including
    /// when a skip or rename finished without a single progress message.
    pub(super) fn finish(&mut self, index: usize) -> (Option<usize>, u64) {
        let Some(file) = self.active.remove(&index) else {
            return (None, 0);
        };
        self.last_item = file.path;
        (Some(lane_index(self.two_lanes, file.total)), file.current)
    }

    pub(super) fn copied(&mut self, lane: usize, written: u64, bytes: u64) {
        self.lane_done[lane] = self.lane_done[lane].saturating_add(written.min(bytes));
        self.lane_files[lane] += 1;
    }

    pub(super) fn defer(&mut self, index: usize, written: u64) {
        self.carried.insert(index, written);
        self.finishing = false;
    }

    /// Running, paused and finalizing updates must all count the same bytes.
    /// A retry moves between carried and active without dropping or duplicating bytes.
    pub(super) fn current(&self, result: &CopyResult, settled: u64) -> u64 {
        self.offset
            .saturating_add(result.bytes)
            .saturating_add(result.skipped_bytes)
            .saturating_add(settled)
            .saturating_add(result.failed_bytes)
            .saturating_add(self.carried.values().sum::<u64>())
            .saturating_add(self.active.values().map(|f| f.current).sum::<u64>())
    }

    /// Sample demand before taking completions off the channel. A drained
    /// queue is not evidence that a lower concurrency setting is faster.
    pub(super) fn pressure(&self, ready: &[ReadyQueue; 2], limits: [usize; 2]) -> [Pressure; 2] {
        let (active, _) = lane_load(&self.active, self.two_lanes);
        [0, 1].map(|lane| Pressure {
            saturated: active[lane] >= limits[lane],
            demand: active[lane] > 0 || !ready[lane].is_empty(),
        })
    }

    /// Sample actual throughput after taking completions off the channel.
    /// Report only new low-level retries, including across pauses.
    pub(super) fn reports(
        &mut self,
        pressure: [Pressure; 2],
        counts: &[RetryCounts; 2],
    ) -> [LaneReport; 2] {
        let (_, in_flight) = lane_load(&self.active, self.two_lanes);
        [0, 1].map(|lane| {
            let all = counts[lane].all.load(Ordering::Relaxed);
            let files = counts[lane].files.load(Ordering::Relaxed);
            let previous = std::mem::replace(&mut self.last_retries[lane], (all, files));
            LaneReport {
                bytes: self.lane_done[lane].saturating_add(in_flight[lane]),
                files: self.lane_files[lane],
                saturated: pressure[lane].saturated,
                demand: pressure[lane].demand,
                retries: all - previous.0,
                retrying_files: files - previous.1,
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn out_of_order_completions_and_a_retry_keep_written_bytes_exact() {
        let mut progress = WorkerProgress::new(10, false);
        let mut result = CopyResult::new();
        result.skipped_bytes = 2;
        result.failed_bytes = 3;
        let settled = 5;
        progress.begin(0, Path::new("first"), 80);
        progress.begin(1, Path::new("second"), 40);
        progress.advance(0, 50);
        progress.advance(1, 40);
        progress.advance(0, 20);
        assert_eq!(progress.current(&result, settled), 110);

        let (lane, written) = progress.finish(1);
        result.bytes += 40;
        progress.copied(lane.unwrap(), written, 40);
        assert_eq!(progress.last_item, "second");
        assert_eq!(progress.current(&result, settled), 110);

        let (_, written) = progress.finish(0);
        progress.defer(0, written);
        assert!(progress.active.is_empty());
        assert_eq!(progress.current(&result, settled), 110);
        progress.begin(0, Path::new("first"), 80);
        progress.advance(0, 5);
        assert_eq!(progress.current(&result, settled), 110);
        progress.advance(0, 80);
        let (lane, written) = progress.finish(0);
        result.bytes += 80;
        progress.copied(lane.unwrap(), written, 80);
        assert_eq!(progress.current(&result, settled), 140);
        assert_eq!(progress.lane_done, [120, 0]);
        assert_eq!(progress.lane_files, [2, 0]);
        assert!(progress.active.is_empty() && progress.carried.is_empty());
    }

    #[test]
    fn demand_precedes_completions_but_lane_bytes_and_retries_include_them() {
        let mut progress = WorkerProgress::new(0, true);
        let ready = [ReadyQueue::default(), ReadyQueue::default()];
        let counts = [RetryCounts::default(), RetryCounts::default()];
        progress.begin(0, Path::new("large"), 4 * 1024 * 1024);
        progress.begin(1, Path::new("small"), 40);
        progress.advance(0, 75);
        let pressure = progress.pressure(&ready, [2, 1]);
        progress.advance(1, 40);
        let (lane, written) = progress.finish(1);
        progress.copied(lane.unwrap(), written, 40);
        counts[1].all.store(3, Ordering::Relaxed);
        counts[1].files.store(1, Ordering::Relaxed);
        let [large, small] = progress.reports(pressure, &counts);
        assert!(large.demand && !large.saturated);
        assert_eq!((large.bytes, large.files), (75, 0));
        assert!(small.demand && small.saturated);
        assert_eq!((small.bytes, small.files), (40, 1));
        assert_eq!((small.retries, small.retrying_files), (3, 1));

        let pressure = progress.pressure(&ready, [2, 1]);
        let [_, idle] = progress.reports(pressure, &counts);
        assert!(!idle.demand && !idle.saturated);
        assert_eq!((idle.retries, idle.retrying_files), (0, 0));
        assert_eq!((idle.bytes, idle.files), (40, 1));
    }
}
