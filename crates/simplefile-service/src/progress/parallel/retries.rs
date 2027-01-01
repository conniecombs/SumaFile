//! High-level retry policy. The coordinator alone mutates the work queues.
use super::{Failure, ReadyQueue};
use std::collections::{BTreeMap, VecDeque};

#[derive(Debug, PartialEq, Eq)]
pub(super) enum AfterFailure {
    Cancel,
    StopDrive,
    Retry,
    Report,
}

#[derive(Default)]
pub(super) struct Retries {
    // Only indexes are needed for the next round. The original tasks stay
    // in the bounded task map, and any kept-file receipts live in CopyResult.
    pub(super) waiting: VecDeque<usize>,
    previous: BTreeMap<usize, usize>,
}

impl Retries {
    pub(super) fn decide(
        &self,
        index: usize,
        failure: &Failure,
        limit: usize,
        stopping: bool,
    ) -> AfterFailure {
        if failure.is_cancelled() {
            AfterFailure::Cancel
        } else if failure.storage_full() || failure.is_another_drive() {
            AfterFailure::StopDrive
        } else if !stopping
            && failure.kind.is_retryable()
            && self.previous.get(&index).copied().unwrap_or(0) + 1 < limit
        {
            AfterFailure::Retry
        } else {
            // An ambiguous publication always needs explicit review.
            AfterFailure::Report
        }
    }

    pub(super) fn defer(&mut self, index: usize) {
        *self.previous.entry(index).or_default() += 1;
        self.waiting.push_back(index);
    }

    pub(super) fn finish(&mut self, index: usize) {
        self.previous.remove(&index);
    }

    /// Fresh work goes first. A backlog entirely made up of retries must drain
    /// even while the producer is still waiting for room to send the next file.
    pub(super) fn round_ready(
        &self,
        producer_done: bool,
        backlog_limit: usize,
        ready: &[ReadyQueue; 2],
        idle: bool,
        stopping: bool,
    ) -> bool {
        !stopping
            && idle
            && !self.waiting.is_empty()
            && (producer_done || self.waiting.len() >= backlog_limit)
            && ready.iter().all(ReadyQueue::is_empty)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::transfer_reliability::FailureKind;
    use std::path::Path;

    #[test]
    fn failures_are_classified_before_mutating_the_queue() {
        use AfterFailure::*;
        let retries = Retries::default();
        let full = if cfg!(windows) { 112 } else { 28 };
        for (failure, decision) in [
            (Failure::cancelled(), Cancel),
            (
                Failure::new(format!("full (os error {full})"), true),
                StopDrive,
            ),
            (Failure::another_drive(Path::new("disk")), StopDrive),
            (Failure::with_kind("busy", FailureKind::Busy), Retry),
            (Failure::new("temporary", true), Retry),
            (Failure::new("permanent", false), Report),
            (Failure::conflict("exists"), Report),
            (
                Failure::with_kind("unverified", FailureKind::UncertainDestination),
                Report,
            ),
            (
                Failure::with_kind("streams", FailureKind::StreamsUnsupported),
                Report,
            ),
        ] {
            assert_eq!(retries.decide(0, &failure, 2, false), decision);
            assert_ne!(retries.decide(0, &failure, 2, true), Retry);
            assert_ne!(retries.decide(0, &failure, 1, false), Retry);
        }
        assert!(retries.waiting.is_empty() && retries.previous.is_empty());
    }

    #[test]
    fn retry_pressure_does_not_starve_the_producer_or_exceed_a_files_budget() {
        let mut retries = Retries::default();
        let mut ready = [ReadyQueue::default(), ReadyQueue::default()];
        let transient = Failure::new("temporary", true);
        retries.defer(4);
        assert_eq!(
            retries.decide(4, &transient, 2, false),
            AfterFailure::Report
        );
        assert_eq!(retries.decide(7, &transient, 2, false), AfterFailure::Retry);
        assert!(!retries.round_ready(false, 2, &ready, true, false));
        assert!(retries.round_ready(true, 2, &ready, true, false));
        retries.defer(7);
        assert!(!retries.round_ready(false, 2, &ready, false, false));
        assert!(!retries.round_ready(true, 2, &ready, true, true));
        assert!(retries.round_ready(false, 2, &ready, true, false));
        ready[1].sequence.push_back(8);
        assert!(!retries.round_ready(true, 2, &ready, true, false));
        assert_eq!(retries.waiting.drain(..).collect::<Vec<_>>(), [4, 7]);
        retries.finish(7);
        retries.finish(4);
        assert!(retries.previous.is_empty());
    }
}
