//! The transfer policy model: user tuning, its normalization and the buffer
//! sizing derived from it. Loading the stored policy stays with each engine.

use serde::{Deserialize, Serialize};
use std::time::Duration;

mod mounted_cloud;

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

/// The version a policy record is written with.
pub const POLICY_VERSION: u32 = 3;

/// From this version on, a stored record's `flushOnClose` is the user's
/// choice. Every save wrote the whole record, so an older one holds `true`
/// for everyone who never touched the setting, which was the default then:
/// such a record cannot say that the user asked for the flush, and is read
/// with the flush off, the default now.
const FLUSH_CHOICE_SINCE: u32 = 3;

/// The version of a stored record that names none: older than every
/// version. The app wrote its records without a version before it wrote
/// version 2, each with the whole policy of that time in it.
fn unversioned() -> u32 {
    0
}

// `remote = "Self"` makes the derived `serialize` and `deserialize`
// functions of `Policy` itself in place of the two traits, which are
// implemented below: reading a stored record goes through `read_from_store`,
// whoever reads it.
#[derive(Clone, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(remote = "Self")]
#[serde(default, rename_all = "camelCase")]
pub struct Policy {
    /// [`POLICY_VERSION`] when the record was written. A record that names
    /// no version is older than every version that has a number.
    #[serde(default = "unversioned")]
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
    /// One absolute drive or UNC folder per line, as entered by the user.
    pub mounted_cloud_folders: String,
    pub bandwidth_mib: usize,
    pub low_level_retries: u32,
    pub high_level_retries: u32,
    pub retry_sleep_ms: u64,
}

impl Serialize for Policy {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        Policy::serialize(self, serializer)
    }
}

impl<'de> Deserialize<'de> for Policy {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        Policy::deserialize(deserializer).map(Policy::read_from_store)
    }
}

/// The most folders read at once at one side of a transfer.
pub const SCANNERS_AT_MOST: usize = 32;

impl Default for Policy {
    fn default() -> Self {
        Self {
            policy_version: POLICY_VERSION,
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
            // Off unless the user turns it on: a copy's file gets its name
            // without waiting for the drive. A move and a verified copy
            // flush whatever this says.
            flush_on_close: false,
            recycle_replaced: true,
            direct_io: false,
            server_side_copy: true,
            mounted_cloud_folders: String::new(),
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

    /// A record as it was just read from where it is stored: one older
    /// than [`FLUSH_CHOICE_SINCE`], or without a version, has the flush
    /// off, whatever it stored, and is of that version from here on, so
    /// that reading it, writing it and reading it again changes nothing
    /// more. A policy made in code does not come through here.
    fn read_from_store(mut self) -> Self {
        if self.policy_version < FLUSH_CHOICE_SINCE {
            self.flush_on_close = false;
            self.policy_version = FLUSH_CHOICE_SINCE;
        }
        self
    }

    pub fn normalized(mut self) -> Self {
        self.policy_version = POLICY_VERSION;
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
    use super::{Mode, Policy, POLICY_VERSION};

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
        for (json, expected) in [
            (r#"{"checkMode":"checksum"}"#, false),
            (r#"{"directIo":false}"#, false),
            (r#"{"directIo":true}"#, true),
        ] {
            let policy: Policy = serde_json::from_str(json).unwrap();
            assert_eq!(policy.direct_io, expected);
            assert!(!policy.inplace);
            let wire = serde_json::to_value(&policy).unwrap();
            assert_eq!(wire["directIo"].as_bool(), Some(expected));
            let restored: Policy = serde_json::from_value(wire).unwrap();
            assert_eq!(restored, policy);
        }
    }

    /// The flush before a file gets its name is off unless the stored
    /// policy says otherwise, and only a record of version 3 or later can
    /// say so: before that every record held `true`, the default then.
    #[test]
    fn the_flush_is_off_unless_a_record_of_this_version_asks_for_it() {
        assert!(!Policy::default().flush_on_close);
        assert_eq!(Policy::default().policy_version, POLICY_VERSION);
        assert_eq!(POLICY_VERSION, 3);

        let read = |text: &str| serde_json::from_str::<Policy>(text).unwrap();
        // What every record written before version 3 holds.
        for old in [
            r#"{"policyVersion":2,"flushOnClose":true}"#,
            r#"{"policyVersion":2,"flushOnClose":false}"#,
            r#"{"policyVersion":2}"#,
            r#"{"policyVersion":1,"flushOnClose":true}"#,
            r#"{"policyVersion":0,"flushOnClose":true}"#,
        ] {
            let policy = read(old);
            assert!(!policy.flush_on_close, "{old}");
            assert_eq!(policy.policy_version, 3, "{old}");
        }
        // A record of this version keeps what it stored.
        assert!(read(r#"{"policyVersion":3,"flushOnClose":true}"#).flush_on_close);
        assert!(!read(r#"{"policyVersion":3,"flushOnClose":false}"#).flush_on_close);
        assert!(!read(r#"{"policyVersion":3}"#).flush_on_close);
        // So does one of a later version, which this version reads as far
        // as it knows the fields.
        assert!(read(r#"{"policyVersion":4,"flushOnClose":true}"#).flush_on_close);
        // The rest of an old record is read as it always was.
        let old = read(r#"{"policyVersion":2,"flushOnClose":true,"checkers":4,"directIo":true}"#);
        assert_eq!((old.checkers, old.direct_io), (4, true));
    }

    /// The app wrote its records without a version before it wrote
    /// version 2, and each of them holds `true` for the flush, the default
    /// of that time. A record without a version is read as older than
    /// version 3: the flush is off whatever it says, the rest of it is
    /// kept, and it is a record of this version from there on.
    #[test]
    fn a_record_without_a_version_is_read_with_the_flush_off() {
        let read = |text: &str| serde_json::from_str::<Policy>(text).unwrap();
        for old in [
            r#"{"flushOnClose":true}"#,
            r#"{"flushOnClose":false}"#,
            r#"{"checkers":4}"#,
        ] {
            let policy = read(old);
            assert!(!policy.flush_on_close, "{old}");
            assert_eq!(policy.policy_version, POLICY_VERSION, "{old}");
        }
        // What the app stored before its records had a version.
        let stored = read(
            r#"{"mode":"manual","manualConcurrency":9,"preallocate":false,"flushOnClose":true,"bandwidthMib":5}"#,
        );
        assert!(!stored.flush_on_close);
        assert_eq!(
            (stored.mode, stored.manual_concurrency, stored.preallocate),
            (Mode::Manual, 9, false)
        );
        assert_eq!(stored.bandwidth_mib, 5);
        // Written back it has a version, and the flush it is read with.
        let written = serde_json::to_string(&stored).unwrap();
        assert!(written.contains(r#""policyVersion":3"#), "{written}");
        assert!(written.contains(r#""flushOnClose":false"#), "{written}");
        assert_eq!(read(&written), stored);
        // A record with nothing in it is the default.
        assert_eq!(read("{}"), Policy::default());
        // A policy made in code has this version, not none.
        assert_eq!(Policy::default().policy_version, POLICY_VERSION);
    }

    /// An old record is brought to this version once: written back and read
    /// again it is the same, and so is one that was normalized between.
    #[test]
    fn reading_an_old_record_twice_changes_nothing_more() {
        let old = r#"{"policyVersion":2,"flushOnClose":true,"bandwidthMib":5}"#;
        let once: Policy = serde_json::from_str(old).unwrap();
        let written = serde_json::to_string(&once).unwrap();
        assert!(written.contains(r#""policyVersion":3"#), "{written}");
        assert!(written.contains(r#""flushOnClose":false"#), "{written}");
        let twice: Policy = serde_json::from_str(&written).unwrap();
        assert_eq!(twice, once);
        let normalized: Policy =
            serde_json::from_str(&serde_json::to_string(&once.clone().normalized()).unwrap())
                .unwrap();
        assert_eq!(normalized, once.normalized());

        // A choice made in a record of this version survives the same trip.
        let chosen: Policy =
            serde_json::from_str(r#"{"policyVersion":3,"flushOnClose":true}"#).unwrap();
        let again: Policy =
            serde_json::from_str(&serde_json::to_string(&chosen.clone().normalized()).unwrap())
                .unwrap();
        assert!(again.flush_on_close);
        assert_eq!(again, chosen.normalized());
    }

    /// Only a record that is read is brought to this version. A policy made
    /// in code keeps what it was given, also through `normalized`, which
    /// stamps the version and leaves the flush alone.
    #[test]
    fn a_policy_made_in_code_keeps_its_flush() {
        let on = Policy {
            flush_on_close: true,
            ..Policy::default()
        };
        assert!(on.clone().normalized().flush_on_close);
        let stale = Policy {
            policy_version: 2,
            flush_on_close: true,
            ..Policy::default()
        };
        let normalized = stale.normalized();
        assert!(normalized.flush_on_close);
        assert_eq!(normalized.policy_version, POLICY_VERSION);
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
