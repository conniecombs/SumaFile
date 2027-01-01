//! Admission for transfers in different desktop windows and remote backends.
//! Every resource is a slot on the user's PC, including for SMB. Handles
//! (not timestamps or a process list) own the slots. A crashed process
//! releases them automatically. No source or destination stores these locks.
use crate::reliability::Failure;
use serde::Deserialize;
use std::collections::BTreeMap;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

/// One resource counts once even for same-server and same-disk copies.
/// Multiple views of one device take the most restrictive answer.
pub fn resources<'a>(
    ends: impl IntoIterator<Item = &'a crate::transfer_route::Endpoint>,
) -> BTreeMap<String, usize> {
    let mut limits = BTreeMap::<String, usize>::new();
    for endpoint in ends {
        for key in endpoint.resources() {
            let slots = if key.starts_with("interface:") {
                if endpoint.metered == Some(true) {
                    1
                } else {
                    2
                }
            } else if endpoint.server.is_some() || endpoint.constrained() {
                1
            } else {
                2
            };
            limits
                .entry(key)
                .and_modify(|count| *count = (*count).min(slots))
                .or_insert(slots);
        }
    }
    limits
}

/// Matches the desktop's SumaFilePaths.DataDirectory. A relative environment
/// override must never place the lock directory into the working folder.
pub fn profile() -> Option<PathBuf> {
    let absolute = |variable: &str| {
        std::env::var_os(variable)
            .map(PathBuf::from)
            .filter(|p| p.is_absolute())
    };
    absolute("SIMPLEFILE_APP_DATA_DIR")
        .or_else(|| absolute("LOCALAPPDATA").map(|p| p.join("SumaFile")))
        .or_else(|| absolute("XDG_CONFIG_HOME").map(|p| p.join("SumaFile")))
        .or_else(|| absolute("HOME").map(|p| p.join(".config/SumaFile")))
}

#[derive(Clone, Copy, Debug, Default, Deserialize, PartialEq, Eq)]
#[serde(default, deny_unknown_fields)]
pub struct Caps {
    pub files: Option<usize>,
    pub scanners: Option<usize>,
    pub jobs: Option<usize>,
    pub bandwidth_mib: Option<usize>,
}

impl Caps {
    pub fn tighten(&mut self, other: Self) {
        fn minimum(a: Option<usize>, b: Option<usize>) -> Option<usize> {
            a.into_iter().chain(b).min()
        }
        self.files = minimum(self.files, other.files);
        self.scanners = minimum(self.scanners, other.scanners);
        self.jobs = minimum(self.jobs, other.jobs);
        self.bandwidth_mib = minimum(self.bandwidth_mib, other.bandwidth_mib);
    }

    pub fn bandwidth(&self, policy: usize) -> usize {
        match (policy, self.bandwidth_mib) {
            (_, None) => policy,
            (0, Some(n)) => n,
            (_, Some(n)) => policy.min(n),
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Overrides {
    version: u32,
    limits: BTreeMap<String, Caps>,
}

/// Optional, versioned caps. Invalid settings never grant extra concurrency.
pub fn limits(profile: &Path, resources: &BTreeMap<String, usize>) -> Result<Caps, String> {
    let path = profile.join("transfer-routes.json");
    let file = match File::open(path) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(Caps::default()),
        result => result.map_err(|e| format!("Cannot read transfer-routes.json: {e}"))?,
    };
    let mut bytes = Vec::new();
    file.take(65537)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    if bytes.len() > 65536 {
        return Err("transfer-routes.json exceeds 64 KiB".into());
    }
    let settings: Overrides =
        serde_json::from_slice(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes))
            .map_err(|e| format!("Invalid transfer-routes.json: {e}"))?;
    if settings.version != 1 {
        return Err("Unsupported transfer-routes.json version".into());
    }
    let mut caps = Caps::default();
    for (key, cap) in settings.limits {
        if key != "*" && !resources.contains_key(&key) {
            continue;
        }
        if cap.jobs.is_some_and(|n| !(1..=2).contains(&n))
            || cap.files.is_some_and(|n| !(1..=32).contains(&n))
            || cap.scanners.is_some_and(|n| !(1..=32).contains(&n))
            || cap
                .bandwidth_mib
                .is_some_and(|n| !(1..=1_048_576).contains(&n))
        {
            return Err("Out-of-range transfer-routes.json cap".into());
        }
        caps.tighten(cap);
    }
    Ok(caps)
}

#[derive(Debug)]
pub struct Reservation {
    _held: Vec<File>,
    profile: PathBuf,
    resources: BTreeMap<String, usize>,
    pub caps: Caps,
}

impl Reservation {
    /// Route changes can introduce another interface. Never wait while
    /// holding a different resource set. Keep the previous locks through
    /// drain since issued I/O may still be using the old connection.
    pub fn extend(&mut self, resources: &BTreeMap<String, usize>) -> Result<(), Failure> {
        let mut next = self.caps;
        next.tighten(limits(&self.profile, resources)?);
        let root = self.profile.join("transfer-locks");
        let mut keys = Vec::new();
        let mut upgrades = Vec::new();
        let mut active = self.resources.clone();
        for (key, &jobs) in resources {
            active
                .entry(key.clone())
                .and_modify(|n| *n = (*n).min(jobs))
                .or_insert(jobs);
        }
        for (key, jobs) in &mut active {
            *jobs = (*jobs).min(next.jobs.unwrap_or(2));
            let id = blake3::hash(key.as_bytes()).to_hex().to_string();
            match self.resources.get(key) {
                None => keys.push((id, *jobs >= 2)),
                Some(2) if *jobs == 1 => upgrades.push(id),
                _ => {}
            }
        }
        let error = |e| Failure::from(format!("Cannot reserve the new connection: {e}"));
        let busy =
            || Failure::from("The new connection is busy. Resume after other transfers finish.");
        let mut held = attempt(&root, &keys).map_err(error)?.ok_or_else(busy)?;
        // A paired admission already holds one exclusive slot. Acquire its
        // sibling without releasing our own when a route becomes metered.
        for id in upgrades {
            held.push(pair_slot(&root, &id).map_err(error)?.ok_or_else(busy)?);
        }
        self._held.extend(held);
        self.resources = active;
        self.caps = next;
        Ok(())
    }
}

fn try_slot(path: &Path, shared: bool) -> io::Result<Option<File>> {
    // crash-point: profile lock file. Process exit releases its reservation.
    let file = OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(path)?;
    let result = if shared {
        file.try_lock_shared()
    } else {
        file.try_lock()
    };
    match result {
        Ok(()) => Ok(Some(file)),
        Err(fs::TryLockError::WouldBlock) => Ok(None),
        Err(fs::TryLockError::Error(e)) => Err(e),
    }
}

fn pair_slot(root: &Path, key: &str) -> io::Result<Option<File>> {
    if let Some(slot) = try_slot(&root.join(format!("{key}.1")), false)? {
        Ok(Some(slot))
    } else {
        try_slot(&root.join(format!("{key}.2")), false)
    }
}

fn attempt(root: &Path, keys: &[(String, bool)]) -> io::Result<Option<Vec<File>>> {
    let mut held = Vec::new();
    for (key, paired) in keys {
        // A low-impact job may share a device with one other job. A
        // single-job request must also exclude an existing paired job.
        let Some(gate) = try_slot(&root.join(key), *paired)? else {
            return Ok(None);
        };
        held.push(gate);
        if *paired {
            let Some(slot) = pair_slot(root, key)? else {
                return Ok(None);
            };
            held.push(slot);
        }
    }
    Ok(Some(held))
}

pub fn reserve(
    profile: &Path,
    resources: &BTreeMap<String, usize>,
    cancel: &AtomicBool,
    mut waiting: impl FnMut(),
) -> Result<Reservation, Failure> {
    let caps = limits(profile, resources)?;
    let root = profile.join("transfer-locks");
    let problem = |e| Failure::from(format!("Cannot reserve local transfer resources: {e}"));
    // crash-point: profile directory for process locks, outside the transfer tree.
    fs::create_dir_all(&root).map_err(problem)?;
    let keys: Vec<_> = resources
        .iter()
        .map(|(key, &jobs)| {
            let name = blake3::hash(key.as_bytes()).to_hex().to_string();
            (name, jobs.min(caps.jobs.unwrap_or(2)) >= 2)
        })
        .collect();
    let mut announced = false;
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err(Failure::cancelled());
        }
        if let Some(held) = attempt(&root, &keys).map_err(problem)? {
            return Ok(Reservation {
                _held: held,
                caps,
                profile: profile.to_path_buf(),
                resources: resources
                    .iter()
                    .map(|(key, &jobs)| (key.clone(), jobs.min(caps.jobs.unwrap_or(2))))
                    .collect(),
            });
        }
        // A failed attempt dropped every lock before sleeping, so opposite
        // directions, A to B and B to A, cannot deadlock.
        if !announced {
            waiting();
            announced = true;
        }
        crate::reliability::wait(Duration::from_millis(100), cancel)?;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_metered_link_acquires_the_remaining_slot_or_stops() {
        let profile = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let run = AtomicBool::new(false);
        let paired = BTreeMap::from([("interface:1".into(), 2)]);
        let single = BTreeMap::from([("interface:1".into(), 1)]);
        let mut a = reserve(&profile, &paired, &run, || panic!()).unwrap();
        let b = reserve(&profile, &paired, &run, || panic!()).unwrap();
        assert!(a.extend(&single).is_err());
        drop(b);
        a.extend(&single).unwrap();
        a.extend(&paired).unwrap();
        a.extend(&single).unwrap();
        assert!(reserve(&profile, &paired, &run, || run
            .store(true, Ordering::Release))
        .is_err());
        drop(a);
        fs::remove_dir_all(profile).unwrap();
    }

    #[test]
    fn an_interface_change_never_waits_while_holding_the_old_reservations() {
        let profile = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let run = AtomicBool::new(false);
        let lan = BTreeMap::from([("interface:1".into(), 1)]);
        let wifi = BTreeMap::from([("interface:2".into(), 1)]);
        let mut a = reserve(&profile, &lan, &run, || panic!()).unwrap();
        let b = reserve(&profile, &wifi, &run, || panic!()).unwrap();
        assert!(a.extend(&wifi).is_err());
        drop(b);
        a.extend(&wifi).unwrap();
        a.extend(&lan).unwrap();
        drop(a);
        fs::remove_dir_all(profile).unwrap();
    }

    #[test]
    fn process_exit_releases_server_admission() {
        const ROOT: &str = "SUMAFILE_ADMISSION_TEST_PARENT";
        let server = BTreeMap::from([(crate::tuning::server_key("Case.Example."), 1)]);
        let run = AtomicBool::new(false);
        if let Some(profile) = std::env::var_os(ROOT) {
            let profile = PathBuf::from(profile);
            let _guard = reserve(&profile, &server, &run, || panic!()).unwrap();
            fs::write(profile.join("ready"), b"").unwrap();
            std::thread::sleep(Duration::from_secs(30));
            return;
        }
        let profile = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let mut child = std::process::Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "coordination::tests::process_exit_releases_server_admission",
            ])
            .env(ROOT, &profile)
            .stdout(std::process::Stdio::null())
            .spawn()
            .unwrap();
        let deadline = std::time::Instant::now() + Duration::from_secs(15);
        while !profile.join("ready").exists() && std::time::Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(10));
        }
        let ready = profile.join("ready").exists();
        let alias = BTreeMap::from([(crate::tuning::server_key("case.example"), 1)]);
        let waiting = reserve(&profile, &alias, &run, || {
            run.store(true, Ordering::Release)
        });
        let _ = child.kill();
        child.wait().unwrap();
        assert!(ready);
        assert!(waiting.unwrap_err().is_cancelled());
        run.store(false, Ordering::Release);
        drop(reserve(&profile, &server, &run, || panic!()).unwrap());
        fs::remove_dir_all(profile).unwrap();
    }

    #[test]
    fn two_jobs_or_one_exclusive_and_no_partial_acquisition() {
        let root = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let pair = BTreeMap::from([("server".into(), 2)]);
        let exclusive = BTreeMap::from([("first".into(), 1), ("server".into(), 1)]);
        let run = AtomicBool::new(false);
        let first = reserve(&root, &pair, &run, || panic!()).unwrap();
        let next = reserve(&root, &pair, &run, || panic!()).unwrap();
        for resources in [&exclusive, &pair] {
            let stop = AtomicBool::new(false);
            let result = reserve(&root, resources, &stop, || {
                stop.store(true, Ordering::Release)
            });
            assert!(result.unwrap_err().is_cancelled());
        }
        let _other = reserve(
            &root,
            &BTreeMap::from([("first".into(), 1)]),
            &run,
            || panic!(),
        )
        .unwrap();
        drop((_other, first, next));
        drop(reserve(&root, &exclusive, &run, || panic!()).unwrap());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn caps_never_raise_an_existing_limit() {
        let root = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        let file = root.join("transfer-routes.json");
        let resources = BTreeMap::from([("server".into(), 1)]);
        fs::write(&file, r#"{"version":1,"limits":{"*":{"files":3,"bandwidth_mib":12},"server":{"files":2,"scanners":1},"other":{"files":1}}}"#).unwrap();
        let caps = limits(&root, &resources).unwrap();
        assert_eq!(caps.files, Some(2));
        assert_eq!(caps.scanners, Some(1));
        assert_eq!(caps.bandwidth(0), 12);
        assert_eq!(caps.bandwidth(8), 8);
        fs::write(file, r#"{"version":1,"limits":{"*":{"files":0}}}"#).unwrap();
        assert!(limits(&root, &resources).is_err());
        fs::remove_dir_all(root).unwrap();
    }
}
