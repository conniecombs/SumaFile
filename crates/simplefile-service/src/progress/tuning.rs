//! The stored transfer policy and expiring route history. No transfer data or
//! credentials are stored. The concurrency feedback itself (`Controller`) is
//! pure logic in `sumafile_transfer::tuning`; measurements are supplied by the
//! copy coordinator.

use serde::{Deserialize, Serialize};
use simplefile_core::settings_store::get_db_setting;
use std::collections::BTreeMap;
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

pub(crate) const POLICY_KEY: &str = "transfer.policy";
#[cfg(not(test))]
const HISTORY_KEY: &str = "transfer.learning.v1";
const MAX_HISTORY: usize = 64;
const MAX_AGE: u64 = 30 * 24 * 60 * 60;
static HISTORY_LOCK: Mutex<()> = Mutex::new(());

pub(crate) use sumafile_transfer::policy::{CheckMode, Mode, OrderBy, Policy};

/// The stored transfer policy, normalized; the default when none is stored.
pub(crate) fn load_policy() -> Policy {
    stored_policy(get_db_setting(POLICY_KEY.into()).ok().flatten().as_deref())
}

/// The policy the stored `record` gives, normalized; the default when there
/// is none, or none that can be read. A record written before the policy's
/// version 3 is read with "Flush to disk before finishing each file" off,
/// whatever it stored (`sumafile_transfer::policy`).
fn stored_policy(record: Option<&str>) -> Policy {
    let mut policy = record
        .and_then(|s| serde_json::from_str::<Policy>(s).ok())
        .unwrap_or_default()
        .normalized();
    // Compatibility writes require an explicit choice for the current job.
    policy.inplace = false;
    policy
}

/// The policies tests gave operations, in place of what is stored for them.
#[cfg(test)]
static GIVEN: Mutex<BTreeMap<String, Policy>> = Mutex::new(BTreeMap::new());

/// The operation with this ID runs under `policy`, whatever is stored: for
/// a test that starts a transfer through a session, which takes its policy
/// from the settings every test of the process shares.
#[cfg(test)]
pub(crate) fn give_policy(operation_id: &str, policy: Policy) {
    GIVEN
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .insert(operation_id.to_string(), policy);
}

/// The per-operation override the Transfers window saved, or the stored policy.
pub(crate) fn policy_for_operation(operation_id: &str) -> Policy {
    #[cfg(test)]
    if let Some(policy) = GIVEN
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .get(operation_id)
    {
        return policy.clone();
    }
    let document = get_db_setting("transfer.overrides.v1".into())
        .ok()
        .flatten();
    override_for(document.as_deref(), operation_id).unwrap_or_else(load_policy)
}

/// The override saved for `operation_id` in the overrides document, if any.
///
/// Its age is no reason to pass it over: an override is asked for only by the
/// operation it was saved for, while that operation runs, so a task that has
/// been queued or running for a day keeps its own settings. The app removes
/// an override when its task ends, and prunes the ones of tasks that ended
/// without that clean-up; the document is bounded there, not here.
fn override_for(document: Option<&str>, operation_id: &str) -> Option<Policy> {
    #[derive(Deserialize)]
    struct Override {
        policy: Policy,
    }
    let mut overrides: BTreeMap<String, Override> = serde_json::from_str(document?).ok()?;
    overrides
        .remove(operation_id)
        .map(|value| value.policy.normalized())
}

#[derive(Clone, Debug, Deserialize, Serialize)]
struct Learned {
    concurrency: usize,
    updated: u64,
}

#[derive(Default, Deserialize, Serialize)]
struct History {
    routes: BTreeMap<String, Learned>,
    /// The folders read at once at one side of a transfer, by the side's
    /// role and drive (`scan_key`). A record written before sides were
    /// tuned has none, and one without any is written as it was then.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    scans: BTreeMap<String, Learned>,
}

impl History {
    fn prune(&mut self, now: u64) {
        for records in [&mut self.routes, &mut self.scans] {
            records.retain(|_, v| {
                v.concurrency > 0
                    && v.concurrency <= 32
                    && v.updated <= now
                    && now - v.updated <= MAX_AGE
            });
            while records.len() > MAX_HISTORY {
                let oldest = records
                    .iter()
                    .min_by_key(|(_, v)| v.updated)
                    .map(|(k, _)| k.clone());
                if let Some(key) = oldest {
                    records.remove(&key);
                }
            }
        }
    }
}

fn now_seconds() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

// Unit tests and crash fixtures can be run without a launcher or a
// profile override. Never write a synthetic route to a desktop profile.
#[cfg(test)]
static FIXTURE_HISTORY: Mutex<Option<String>> = Mutex::new(None);

#[cfg(test)]
fn read_history() -> History {
    FIXTURE_HISTORY
        .lock()
        .unwrap()
        .as_deref()
        .and_then(|s| serde_json::from_str(s).ok())
        .unwrap_or_default()
}

#[cfg(not(test))]
fn read_history() -> History {
    if !simplefile_core::settings_store::desktop_metadata_enabled() {
        return History::default();
    }
    get_db_setting(HISTORY_KEY.into())
        .ok()
        .flatten()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

fn save_history(history: &History) -> Result<(), String> {
    if !simplefile_core::settings_store::desktop_metadata_enabled() {
        return Ok(());
    }
    let json = serde_json::to_string(history).map_err(|e| e.to_string())?;
    #[cfg(test)]
    {
        *FIXTURE_HISTORY.lock().unwrap() = Some(json);
        Ok(())
    }
    #[cfg(not(test))]
    simplefile_core::settings_store::set_db_setting(HISTORY_KEY.into(), json)
}

/// Forgets every learned starting point, so that each run of the benchmark
/// starts from none.
#[cfg(test)]
pub(crate) fn forget_learning() -> Result<(), String> {
    let _guard = HISTORY_LOCK.lock().map_err(|e| e.to_string())?;
    save_history(&History::default())
}

pub(crate) fn recall(key: &str) -> Option<usize> {
    let _guard = HISTORY_LOCK.lock().ok()?;
    let mut history = read_history();
    history.prune(now_seconds());
    history.routes.get(key).map(|v| v.concurrency)
}

pub(crate) fn remember(key: &str, concurrency: usize) -> Result<(), String> {
    let _guard = HISTORY_LOCK.lock().map_err(|e| e.to_string())?;
    let mut history = read_history();
    let now = now_seconds();
    history.routes.insert(
        key.into(),
        Learned {
            concurrency: concurrency.clamp(1, 32),
            updated: now,
        },
    );
    history.prune(now);
    save_history(&history)
}

/// The folders read at once that measured best for the side `key` names.
pub(crate) fn recall_scan(key: &str) -> Option<usize> {
    let _guard = HISTORY_LOCK.lock().ok()?;
    let mut history = read_history();
    history.prune(now_seconds());
    history.scans.get(key).map(|v| v.concurrency)
}

pub(crate) fn remember_scan(key: &str, folders: usize) -> Result<(), String> {
    let _guard = HISTORY_LOCK.lock().map_err(|e| e.to_string())?;
    let mut history = read_history();
    let now = now_seconds();
    history.scans.insert(
        key.into(),
        Learned {
            concurrency: folders.clamp(1, 32),
            updated: now,
        },
    );
    history.prune(now);
    save_history(&history)
}

/// The key a side of a transfer is remembered by: its `role` ("source" or
/// "destination") and the identity of its drive, as the route record makes
/// it. A hash, so that no share or volume name is stored.
pub(crate) fn scan_key(role: &str, drive: &str) -> String {
    let input = format!("scan-v1\0{role}\0{drive}");
    let hash = input.bytes().fold(0xcbf29ce484222325u64, |h, b| {
        (h ^ u64::from(b)).wrapping_mul(0x100000001b3)
    });
    format!("{hash:016x}")
}

/// Ordered endpoints preserve direction. The endpoint identity should include
/// the actual mapped share / volume identity, not just its mutable drive letter.
pub(crate) fn route_key(source: &str, destination: &str, bytes: u64, files: u64) -> String {
    let average = bytes / files.max(1);
    let workload = if average < 1024 * 1024 {
        "small"
    } else if average < 16 * 1024 * 1024 {
        "medium"
    } else {
        "large"
    };
    let input = format!("copy-v2\0{source}\0{destination}\0{workload}");
    // Stable hash rather than storing account/share names or filesystem paths.
    let hash = input.bytes().fold(0xcbf29ce484222325u64, |h, b| {
        (h ^ u64::from(b)).wrapping_mul(0x100000001b3)
    });
    format!("{hash:016x}")
}

#[cfg(test)]
mod tests {
    use super::*;
    use sumafile_transfer::tuning::Controller;

    /// A task's own settings apply for as long as it runs. They used to lapse
    /// 24 hours after they were saved, also for a task still queued or running.
    #[test]
    fn an_operations_override_applies_however_long_ago_it_was_saved() {
        let document = concat!(
            r#"{"old":{"policy":{"mode":"manual","manualConcurrency":2},"updated":1},"#,
            r#""other":{"policy":{"mode":"manual","manualConcurrency":3},"updated":1}}"#
        );
        let policy = override_for(Some(document), "old").expect("the override applies");
        assert_eq!(policy.mode, Mode::Manual);
        assert_eq!(policy.manual_concurrency, 2);
        assert_eq!(
            override_for(Some(document), "other").map(|p| p.manual_concurrency),
            Some(3)
        );
        assert!(override_for(Some(document), "unknown").is_none());
        assert!(override_for(None, "old").is_none());
        assert!(override_for(Some("not json"), "old").is_none());
    }

    /// Every record written before version 3 holds the flush as the default
    /// of its time had it, on, since every save wrote the whole record: it
    /// says nothing of what the user chose, and is read with the flush off.
    /// A record of version 3 says what the user chose. The same holds for a
    /// task's own settings.
    #[test]
    fn a_record_older_than_version_three_is_read_with_the_flush_off() {
        let old =
            r#"{"policyVersion":2,"mode":"manual","manualConcurrency":2,"flushOnClose":true}"#;
        let policy = stored_policy(Some(old));
        assert!(!policy.flush_on_close);
        assert_eq!(policy.policy_version, 3);
        assert_eq!(policy.mode, Mode::Manual, "the rest of the record is kept");
        assert_eq!(policy.manual_concurrency, 2);

        let on = r#"{"policyVersion":3,"flushOnClose":true}"#;
        assert!(stored_policy(Some(on)).flush_on_close);
        let off = r#"{"policyVersion":3,"flushOnClose":false}"#;
        assert!(!stored_policy(Some(off)).flush_on_close);
        assert!(!stored_policy(None).flush_on_close, "nothing is stored");
        assert!(!stored_policy(Some("not json")).flush_on_close);
        // A record without a version was stored before records had one.
        let unversioned = stored_policy(Some(r#"{"flushOnClose":true,"checkers":4}"#));
        assert!(!unversioned.flush_on_close);
        assert_eq!((unversioned.policy_version, unversioned.checkers), (3, 4));
        // What is read is written as a record of this version, and read
        // again as it is.
        let again = serde_json::to_string(&stored_policy(Some(old))).unwrap();
        assert_eq!(stored_policy(Some(&again)), stored_policy(Some(old)));

        let document = concat!(
            r#"{"old":{"policy":{"policyVersion":2,"flushOnClose":true},"updated":1},"#,
            r#""new":{"policy":{"policyVersion":3,"flushOnClose":true},"updated":1}}"#
        );
        let flush = |id: &str| override_for(Some(document), id).map(|p| p.flush_on_close);
        assert_eq!(flush("old"), Some(false));
        assert_eq!(flush("new"), Some(true));
    }

    #[test]
    fn history_is_bounded_expires_and_rejects_future_records() {
        let now = MAX_AGE + 100;
        let mut h = History::default();
        for i in 0..80 {
            h.routes.insert(
                i.to_string(),
                Learned {
                    concurrency: 4,
                    updated: now - i,
                },
            );
        }
        h.routes.insert(
            "stale".into(),
            Learned {
                concurrency: 4,
                updated: 1,
            },
        );
        h.routes.insert(
            "future".into(),
            Learned {
                concurrency: 4,
                updated: now + 1,
            },
        );
        h.prune(now);
        assert_eq!(h.routes.len(), MAX_HISTORY);
        assert!(!h.routes.contains_key("stale"));
        assert!(!h.routes.contains_key("future"));
        let roundtrip: History = serde_json::from_str(&serde_json::to_string(&h).unwrap()).unwrap();
        assert_eq!(roundtrip.routes.len(), MAX_HISTORY);
    }

    /// The record an earlier release wrote must keep loading, and what is
    /// written now must still be that record.
    #[test]
    fn history_written_by_earlier_releases_still_loads() {
        let stored = r#"{"routes":{"00c0ffee00c0ffee":{"concurrency":6,"updated":1700000000}}}"#;
        let history: History = serde_json::from_str(stored).unwrap();
        assert_eq!(history.routes["00c0ffee00c0ffee"].concurrency, 6);
        assert_eq!(history.routes["00c0ffee00c0ffee"].updated, 1_700_000_000);
        assert_eq!(serde_json::to_string(&history).unwrap(), stored);
    }

    /// What a side learned is kept beside the routes, bounded and expiring
    /// as they are.
    #[test]
    fn the_folders_a_side_reads_are_kept_as_the_routes_are() {
        let now = MAX_AGE + 100;
        let mut h = History::default();
        let learned = |concurrency, updated| Learned {
            concurrency,
            updated,
        };
        for i in 0..80 {
            h.scans.insert(i.to_string(), learned(12, now - i));
        }
        h.scans.insert("stale".into(), learned(12, 1));
        h.scans.insert("future".into(), learned(12, now + 1));
        h.scans.insert("too many".into(), learned(33, now));
        h.routes.insert("a route".into(), learned(4, now));
        h.prune(now);
        assert_eq!(h.scans.len(), MAX_HISTORY);
        for gone in ["stale", "future", "too many", "79"] {
            assert!(!h.scans.contains_key(gone), "{gone}");
        }
        assert_eq!(h.routes.len(), 1, "the routes are counted by themselves");
        let roundtrip: History = serde_json::from_str(&serde_json::to_string(&h).unwrap()).unwrap();
        assert_eq!(roundtrip.scans.len(), MAX_HISTORY);
        assert_eq!(roundtrip.scans["0"].concurrency, 12);
    }

    /// A side is remembered by its role and its drive: the same share may
    /// be read faster as a source than it can be made ready as a
    /// destination.
    #[test]
    fn a_side_is_remembered_by_its_role_and_its_drive() {
        assert_ne!(
            scan_key("source", "nas\\media"),
            scan_key("destination", "nas\\media")
        );
        assert_ne!(
            scan_key("source", "nas\\media"),
            scan_key("source", "nas\\photos")
        );
        assert_eq!(
            scan_key("source", "nas\\media"),
            scan_key("source", "nas\\media")
        );
        assert_eq!(scan_key("source", "nas\\media").len(), 16);
    }

    #[test]
    fn what_a_side_learned_is_recalled_and_forgotten_with_the_rest() {
        let key = scan_key("source", &format!("recall-test-{}", now_seconds()));
        assert_eq!(recall_scan(&key), None);
        remember_scan(&key, 20).unwrap();
        assert_eq!(recall_scan(&key), Some(20));
        remember_scan(&key, 99).unwrap();
        assert_eq!(recall_scan(&key), Some(32), "no more than a side reads");
    }

    #[test]
    fn learning_is_direction_and_workload_specific() {
        assert_ne!(
            route_key("cloud", "nas", 100, 1),
            route_key("nas", "cloud", 100, 1)
        );
        assert_ne!(
            route_key("cloud", "nas", 100, 1),
            route_key("cloud", "nas", 32 << 20, 1)
        );
        assert_ne!(
            route_key("share1", "nas", 100, 1),
            route_key("share2", "nas", 100, 1)
        );
    }

    /// The controller's own tests live with it in `sumafile_transfer::tuning`;
    /// this only proves the service reaches the same type and defaults.
    #[test]
    fn the_service_uses_the_shared_controller() {
        let mut c = Controller::new(Policy::default(), 4 << 20, None);
        assert_eq!(c.concurrency, 4);
        assert_eq!(c.explanation, "Measuring transfer speed");
        c.sample(0, std::time::Duration::from_millis(1), false, 1);
        assert_eq!(c.concurrency, 2);
        assert_eq!(c.learned_concurrency(), None);
    }
}
