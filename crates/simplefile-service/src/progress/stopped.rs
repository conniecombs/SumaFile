use super::{TransferFailure, TransferResult};
use std::collections::HashSet;

pub(super) enum StopReason {
    Cancelled,
    Drive(String),
}

pub(super) struct StoppedBatch {
    pub failed: Vec<TransferFailure>,
    pub pending: Vec<String>,
}

impl StopReason {
    /// Partition the original request without adding individual children or reordering receipts.
    pub(super) fn classify(
        &self,
        requested: Vec<String>,
        committed: &[TransferResult],
        skipped: &[TransferResult],
        mut failed: Vec<TransferFailure>,
        refused_while_planning: usize,
        partial_roots: &HashSet<String>,
    ) -> StoppedBatch {
        // On drive loss, the first failure in the pass explains the stop. Planning
        // refusals stay settled and follow those failures. Cancellation keeps their order.
        let refused = match self {
            Self::Cancelled => Vec::new(),
            Self::Drive(_) => failed.drain(..refused_while_planning).collect(),
        };
        failed.retain(|item| item.kind != "cancelled");
        let settled: HashSet<&str> = committed
            .iter()
            .chain(skipped)
            .map(|item| item.source.as_str())
            .chain(
                failed
                    .iter()
                    .filter(|item| match self {
                        Self::Cancelled => true,
                        // These entries still need an explicit decision, even after a drive stop.
                        Self::Drive(_) => item.is_conflict() || item.kind == "uncertain",
                    })
                    .chain(&refused)
                    .map(|item| item.source.as_str()),
            )
            .collect();
        // A partially merged root has a receipt for its additions and work left to do.
        let pending = requested
            .into_iter()
            .filter(|source| !settled.contains(source.as_str()) || partial_roots.contains(source))
            .collect();
        failed.extend(refused);
        StoppedBatch { failed, pending }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn file(name: &str) -> TransferResult {
        TransferResult {
            source: name.into(),
            destination: format!("out/{name}"),
            revision: None,
            streams_omitted: false,
            changes: None,
        }
    }

    fn failure(name: &str, kind: &str) -> TransferFailure {
        TransferFailure {
            source: name.into(),
            destination: format!("out/{name}"),
            kind: kind.into(),
            error: format!("failure of {name}"),
        }
    }

    #[test]
    fn stop_preserves_order_and_never_reoffers_refusals_conflicts_or_uncertain_writes() {
        for (stop, expected_failures, expected_pending) in [
            (
                StopReason::Cancelled,
                ["refused", "gone", "io", "exists", "unverified", "streams"],
                vec!["last", "interrupted", "partial", "first"],
            ),
            (
                StopReason::Drive("offline".into()),
                ["io", "exists", "unverified", "streams", "refused", "gone"],
                vec!["last", "streams", "interrupted", "io", "partial", "first"],
            ),
        ] {
            let requested = [
                "last",
                "done",
                "unverified",
                "streams",
                "refused",
                "left",
                "interrupted",
                "gone",
                "io",
                "partial",
                "exists",
                "first",
            ]
            .map(String::from)
            .to_vec();
            let report = stop.classify(
                requested,
                &[file("done"), file("partial")],
                &[file("left")],
                vec![
                    failure("refused", "error"),
                    failure("gone", "error"),
                    failure("interrupted", "cancelled"),
                    failure("io", "error"),
                    failure("exists", "conflict"),
                    failure("unverified", "uncertain"),
                    failure("streams", "streams_unsupported"),
                ],
                2,
                &HashSet::from(["partial".into()]),
            );
            assert_eq!(report.pending, expected_pending);
            assert_eq!(
                report
                    .failed
                    .iter()
                    .map(|f| f.source.as_str())
                    .collect::<Vec<_>>(),
                expected_failures
            );
            assert_eq!(
                report.failed[0].error,
                format!("failure of {}", expected_failures[0])
            );
        }
    }

    #[test]
    fn an_interrupted_child_never_expands_the_requested_roots() {
        for stop in [StopReason::Cancelled, StopReason::Drive("offline".into())] {
            let report = stop.classify(
                vec!["root".into(), "later".into(), "later".into()],
                &[file("root")],
                &[],
                vec![failure("root/child", "cancelled")],
                0,
                &HashSet::from(["root".into(), "other".into()]),
            );
            assert_eq!(report.pending, ["root", "later", "later"]);
            assert!(report.failed.is_empty());
        }
    }
}
