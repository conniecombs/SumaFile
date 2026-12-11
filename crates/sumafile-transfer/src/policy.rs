//! The transfer policy model: user tuning, its normalization and the buffer
//! sizing derived from it. Loading the stored policy stays with each engine.

use serde::{Deserialize, Serialize};
use std::time::Duration;

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum Mode {
    Conservative,
    Maximum,
    Manual,
    #[default]
    #[serde(other)]
    Automatic,
}

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum OrderBy {
    SizeAsc,
    SizeDesc,
    Name,
    #[default]
    #[serde(other)]
    Default,
}

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum CheckMode {
    SizeOnly,
    Checksum,
    IgnoreTimes,
    #[default]
    #[serde(other)]
    SizeAndModTime,
}

#[derive(Clone, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(default, rename_all = "camelCase")]
pub struct Policy {
    pub policy_version: u32,
    pub mode: Mode,
    pub max_concurrency: usize,
    pub manual_concurrency: usize,
    pub checkers: usize,
    /// In Custom, the folders read at once at the source and at the
    /// destination when not 0; 0 is "as `checkers`".
    pub checkers_source: usize,
    pub checkers_destination: usize,
    pub max_backlog: usize,
    pub order_by: OrderBy,
    pub buffer_size_kib: usize,
    pub memory_budget_mb: usize,
    pub multi_thread_cutoff_mib: usize,
    pub multi_thread_streams: usize,
    pub check_mode: CheckMode,
    /// Absent in older journals, where checksum requested comparison and read-back.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub verify_contents: Option<bool>,
    pub inplace: bool,
    pub preallocate: bool,
    pub flush_on_close: bool,
    /// A file that a Replace replaces goes to the Recycle Bin, where its
    /// volume has one, instead of being deleted.
    pub recycle_replaced: bool,
    /// A large file that is copied whole is read and written past the
    /// Windows cache. Off unless the user turns it on: whether it helps
    /// depends on the drives.
    pub direct_io: bool,
    /// Between two folders of one file server, the server is asked to copy
    /// a file's bytes itself, so that they do not pass through this PC. On
    /// unless the user turns it off.
    pub server_side_copy: bool,
    pub bandwidth_mib: usize,
    pub low_level_retries: u32,
    pub high_level_retries: u32,
    pub retry_sleep_ms: u64,
}

/// The most folders read at once at one side of a transfer.
pub const SCANNERS_AT_MOST: usize = 32;

impl Default for Policy {
    fn default() -> Self {
        Self {
            policy_version: 2,
            mode: Mode::Automatic,
            max_concurrency: 16,
            manual_concurrency: 4,
            checkers: 8,
            checkers_source: 0,
            checkers_destination: 0,
            max_backlog: 10_000,
            order_by: OrderBy::Default,
            buffer_size_kib: 4096,
            // Sixteen files x (three 4 MiB pipeline slots + scratch) fits.
            memory_budget_mb: 256,
            multi_thread_cutoff_mib: 64,
            // Opt-in: independent byte ranges help only on local fixed disks
            // that a single stream cannot saturate.
            multi_thread_streams: 0,
            check_mode: CheckMode::SizeAndModTime,
            verify_contents: None,
            inplace: false,
            preallocate: true,
            flush_on_close: true,
            recycle_replaced: true,
            direct_io: false,
            server_side_copy: true,
            bandwidth_mib: 0,
            low_level_retries: 10,
            high_level_retries: 3,
            retry_sleep_ms: 1000,
        }
    }
}

impl Policy {
    pub fn verifies_contents(&self) -> bool {
        self.verify_contents
            .unwrap_or(self.check_mode == CheckMode::Checksum)
    }

    pub fn normalized(mut self) -> Self {
        self.policy_version = 2;
        self.max_concurrency = self.max_concurrency.clamp(1, 32);
        self.manual_concurrency = self.manual_concurrency.clamp(1, 32);
        self.checkers = self.checkers.clamp(1, 64);
        self.checkers_source = self.checkers_source.clamp(0, 64);
        self.checkers_destination = self.checkers_destination.clamp(0, 64);
        self.max_backlog = self.max_backlog.clamp(128, 100_000);
        self.buffer_size_kib = self.buffer_size_kib.clamp(64, 65_536);
        self.memory_budget_mb = self.memory_budget_mb.clamp(16, 512);
        self.multi_thread_cutoff_mib = self.multi_thread_cutoff_mib.clamp(1, 16_384);
        self.multi_thread_streams = self.multi_thread_streams.clamp(0, 16);
        self.bandwidth_mib = self.bandwidth_mib.clamp(0, 1_048_576);
        self.low_level_retries = self.low_level_retries.clamp(1, 50);
        self.high_level_retries = self.high_level_retries.clamp(1, 20);
        self.retry_sleep_ms = self.retry_sleep_ms.clamp(10, 60_000);
        self
    }

    pub fn buffer_bytes(&self, network: bool) -> usize {
        let kib = self.buffer_size_kib.clamp(64, 65_536);
        let requested = if network && kib == 4096 {
            512 * 1024
        } else {
            kib * 1024
        };
        requested
            .min((self.memory_bytes() - 128 * 1024) / self.max_buffer_count())
            .max(4096)
    }

    pub fn memory_bytes(&self) -> usize {
        self.memory_budget_mb.clamp(16, 512) * 1024 * 1024
    }

    /// Buffers charged per file when sizing the concurrency limit: the
    /// three-slot pipeline. Multistream files charge their actual stripe count
    /// at reservation time instead of taxing every file for the largest case.
    pub fn max_buffer_count(&self) -> usize {
        3
    }

    /// Multistream stripes that fit the job's memory budget alongside the
    /// 128 KiB scratch reservation. The configured stream count is an upper
    /// bound: with a small budget and a large buffer, reserving one buffer per
    /// configured stripe would exceed the budget and fail every large file.
    pub fn budgeted_streams(&self, network: bool) -> usize {
        let buffer = self.buffer_bytes(network).max(1);
        let affordable = self.memory_bytes().saturating_sub(128 * 1024) / buffer;
        self.multi_thread_streams_count().min(affordable.max(1))
    }

    /// Whether the settings allow this file to be copied in several streams.
    /// The drives decide the rest: both ends must be local fixed disks.
    pub fn multistream_candidate(&self, network: bool, file_len: u64) -> bool {
        let buffer = self.buffer_bytes(network) as u64;
        cfg!(windows)
            && !network
            && !self.verifies_contents()
            && self.budgeted_streams(network) >= 2
            && file_len >= self.multi_thread_cutoff_bytes()
            && file_len >= buffer * 2
    }

    /// Buffers one file holds while it is copied. `several_streams` says the
    /// file will be copied in several streams (the settings allow it and both
    /// drives are local fixed disks). Only then is a buffer per stream
    /// reserved, and never fewer than the three a single stream uses, which
    /// is what a later try of the same file falls back to. Reserving by the
    /// settings alone charged a file on a removable or cloud drive for
    /// streams it never used, and with two streams charged it one buffer
    /// less than it took.
    pub fn buffer_count(&self, network: bool, file_len: u64, several_streams: bool) -> usize {
        let buffer = self.buffer_bytes(network) as u64;
        if several_streams && self.multistream_candidate(network, file_len) {
            self.budgeted_streams(network).max(3)
        } else if file_len > buffer {
            3
        } else {
            1
        }
    }

    /// Whether to reserve a destination file's size before writing it. A file
    /// that fits in one buffer is written by a single write, so reserving its
    /// size first only adds a round trip (a whole extra request on a network
    /// share) and saves nothing: there is no later write to fragment.
    pub fn preallocates(&self, network: bool, file_len: u64) -> bool {
        self.preallocate && file_len > self.buffer_bytes(network) as u64
    }

    pub fn checkers_limit(&self) -> usize {
        self.checkers.clamp(1, 64)
    }

    /// The folders read at once at the source and at the destination when
    /// nothing tunes them: "Folder scanners" for both, and in Custom a
    /// side's own number where one is set. No side reads more than 32.
    pub fn scan_limits(&self) -> (usize, usize) {
        let both = self.checkers_limit().min(SCANNERS_AT_MOST);
        if self.mode != Mode::Manual {
            return (both, both);
        }
        let side = |own: usize| match own {
            0 => both,
            own => own.min(SCANNERS_AT_MOST),
        };
        (side(self.checkers_source), side(self.checkers_destination))
    }

    pub fn backlog_limit(&self) -> usize {
        self.max_backlog.clamp(128, 100_000)
    }

    pub fn multi_thread_cutoff_bytes(&self) -> u64 {
        (self.multi_thread_cutoff_mib.clamp(1, 16_384) as u64) * 1024 * 1024
    }

    pub fn multi_thread_streams_count(&self) -> usize {
        self.multi_thread_streams.clamp(0, 16)
    }

    pub fn low_level_retry_limit(&self) -> u32 {
        self.low_level_retries.clamp(1, 50)
    }

    pub fn high_level_retry_limit(&self) -> u32 {
        self.high_level_retries.clamp(1, 20)
    }

    pub fn retry_sleep(&self) -> Duration {
        Duration::from_millis(self.retry_sleep_ms.clamp(10, 60_000))
    }

    pub fn limit(&self, buffer_bytes: usize) -> usize {
        let memory_limit = self.memory_bytes()
            / (buffer_bytes.max(1).saturating_mul(self.max_buffer_count()) + 128 * 1024);
        let mode_limit = if self.mode == Mode::Conservative {
            4
        } else {
            32
        };
        self.max_concurrency
            .clamp(1, 32)
            .min(mode_limit)
            .min(memory_limit.max(1))
    }
}

#[cfg(test)]
mod tests {
    use super::{Mode, Policy};

    #[test]
    fn default_policy_is_normalized() {
        assert_eq!(Policy::default().normalized(), Policy::default());
    }

    /// "Folder scanners" is the number for both sides. In Custom a side may
    /// have a number of its own; 0, the default, means "as Folder scanners".
    #[test]
    fn a_side_has_a_number_of_scanners_of_its_own_only_in_custom() {
        assert_eq!(Policy::default().scan_limits(), (8, 8));
        let both = Policy {
            checkers: 4,
            ..Policy::default()
        };
        assert_eq!(both.scan_limits(), (4, 4));
        let custom = Policy {
            mode: Mode::Manual,
            checkers: 4,
            checkers_source: 2,
            checkers_destination: 12,
            ..Policy::default()
        };
        assert_eq!(custom.scan_limits(), (2, 12));
        let one_side = Policy {
            checkers_source: 0,
            ..custom.clone()
        };
        assert_eq!(one_side.scan_limits(), (4, 12));
        // Outside Custom the two fields are not shown, and not used.
        for mode in [Mode::Automatic, Mode::Conservative, Mode::Maximum] {
            let tuned = Policy {
                mode,
                ..custom.clone()
            };
            assert_eq!(tuned.scan_limits(), (4, 4), "{mode:?}");
        }
        // No more than 32 scanners at a side, whatever is stored.
        let many = Policy {
            mode: Mode::Manual,
            checkers: 64,
            checkers_destination: 64,
            ..Policy::default()
        };
        assert_eq!(many.scan_limits(), (32, 32));
    }

    /// A policy stored before the two fields existed has neither, and both
    /// sides then go by "Folder scanners".
    #[test]
    fn the_scanners_of_a_side_are_stored_by_name_and_bounded() {
        let stored: Policy = serde_json::from_str(r#"{"checkers":4}"#).unwrap();
        assert_eq!(
            (stored.checkers_source, stored.checkers_destination),
            (0, 0)
        );
        let asked: Policy =
            serde_json::from_str(r#"{"checkersSource":3,"checkersDestination":999}"#).unwrap();
        let asked = asked.normalized();
        assert_eq!((asked.checkers_source, asked.checkers_destination), (3, 64));
        let text = serde_json::to_string(&asked).unwrap();
        assert!(text.contains(r#""checkersSource":3"#), "{text}");
        assert!(text.contains(r#""checkersDestination":64"#), "{text}");
    }

    /// Large files go past the Windows cache only when the stored policy
    /// says so: a policy stored before the setting existed leaves it off.
    #[test]
    fn the_cache_is_bypassed_only_when_asked() {
        assert!(!Policy::default().direct_io);
        let stored: Policy = serde_json::from_str(r#"{"checkMode":"checksum"}"#).unwrap();
        assert!(!stored.direct_io);
        let asked: Policy = serde_json::from_str(r#"{"directIo":true}"#).unwrap();
        assert!(asked.direct_io);
        assert!(serde_json::to_string(&asked)
            .unwrap()
            .contains(r#""directIo":true"#));
    }

    /// A file server copies between its own folders unless the stored
    /// policy says no: a policy stored before the setting existed has it on.
    #[test]
    fn a_server_copies_for_its_clients_unless_told_otherwise() {
        assert!(Policy::default().server_side_copy);
        let stored: Policy = serde_json::from_str(r#"{"checkMode":"checksum"}"#).unwrap();
        assert!(stored.server_side_copy);
        let off: Policy = serde_json::from_str(r#"{"serverSideCopy":false}"#).unwrap();
        assert!(!off.server_side_copy);
    }
}

#[cfg(test)]
mod preallocation_tests {
    use super::Policy;

    #[test]
    fn a_file_that_fits_in_one_write_is_not_preallocated() {
        let policy = Policy::default();
        // Network copies use 512 KiB buffers, local ones 4 MiB.
        assert_eq!(policy.buffer_bytes(true), 512 * 1024);
        assert!(!policy.preallocates(true, 0));
        assert!(!policy.preallocates(true, 300 * 1024));
        assert!(!policy.preallocates(true, 512 * 1024));
        assert!(policy.preallocates(true, 512 * 1024 + 1));
        assert!(!policy.preallocates(false, 4 << 20));
        assert!(policy.preallocates(false, (4 << 20) + 1));
        assert!(policy.preallocates(false, 1 << 30));
        // A chosen buffer size moves the line with it.
        let small_buffers = Policy {
            buffer_size_kib: 64,
            ..Policy::default()
        };
        assert!(small_buffers.preallocates(true, 300 * 1024));
    }

    #[test]
    fn turning_preallocation_off_turns_it_off_for_every_size() {
        let policy = Policy {
            preallocate: false,
            ..Policy::default()
        };
        assert!(!policy.preallocates(false, 1 << 30));
        assert!(!policy.preallocates(true, 1 << 30));
    }
}

#[cfg(test)]
mod budget_tests {
    use super::Policy;

    fn reservation(policy: &Policy, network: bool, file_len: u64) -> usize {
        policy.buffer_bytes(network) * policy.buffer_count(network, file_len, true) + 128 * 1024
    }

    /// The per-file reservation must always fit the job's memory budget, or
    /// every file above the multistream cutoff fails with a misleading
    /// "budget changed" error.
    #[test]
    fn multistream_reservation_fits_the_memory_budget() {
        let small_budget = Policy {
            buffer_size_kib: 4096,
            multi_thread_streams: 4,
            memory_budget_mb: 16,
            ..Policy::default()
        };
        assert!(reservation(&small_budget, false, 1 << 30) <= small_budget.memory_bytes());

        let many_streams = Policy {
            buffer_size_kib: 65_536,
            multi_thread_streams: 16,
            memory_budget_mb: 64,
            ..Policy::default()
        };
        assert!(reservation(&many_streams, false, 1 << 31) <= many_streams.memory_bytes());
    }

    /// A file that will not be copied in several streams holds the three
    /// buffers of one stream, whatever "Streams per large file" says.
    #[test]
    fn a_single_stream_copy_reserves_three_buffers_whatever_the_stream_setting() {
        for streams in [0, 2, 4, 16] {
            let policy = Policy {
                multi_thread_streams: streams,
                ..Policy::default()
            };
            assert_eq!(policy.buffer_count(false, 1 << 30, false), 3, "{streams}");
            assert_eq!(policy.buffer_count(true, 1 << 30, true), 3, "{streams}");
            assert_eq!(policy.buffer_count(false, 1024, true), 1, "{streams}");
        }
    }

    /// Several streams hold a buffer each, and at least the three a later
    /// single-stream try of the same file takes.
    #[test]
    fn a_multistream_copy_reserves_a_buffer_per_stream_and_at_least_three() {
        for (streams, expected) in [(2, 3), (4, 4), (8, 8)] {
            let policy = Policy {
                multi_thread_streams: streams,
                ..Policy::default()
            };
            let reserved = policy.buffer_count(false, 1 << 30, true);
            if cfg!(windows) {
                assert_eq!(reserved, expected, "{streams} streams");
            } else {
                assert_eq!(reserved, 3, "several streams are Windows-only");
            }
        }
        // The stream count never outgrows the budget.
        let tight = Policy {
            buffer_size_kib: 4096,
            multi_thread_streams: 16,
            memory_budget_mb: 16,
            ..Policy::default()
        };
        let reserved = tight.buffer_count(false, 1 << 30, true);
        assert!(reserved * tight.buffer_bytes(false) + 128 * 1024 <= tight.memory_bytes());
    }
}

#[cfg(test)]
mod verification_tests {
    use super::*;

    #[test]
    fn old_and_independent_settings_round_trip() {
        for (mode, explicit, expected) in [
            (CheckMode::Checksum, None, true),
            (CheckMode::IgnoreTimes, None, false),
            (CheckMode::SizeOnly, Some(true), true),
            (CheckMode::Checksum, Some(false), false),
        ] {
            let policy = Policy {
                check_mode: mode,
                verify_contents: explicit,
                ..Policy::default()
            };
            let json = serde_json::to_string(&policy).unwrap();
            let restored: Policy = serde_json::from_str(&json).unwrap();
            assert_eq!(restored.check_mode, mode);
            assert_eq!(restored.verifies_contents(), expected);
        }
    }
}
