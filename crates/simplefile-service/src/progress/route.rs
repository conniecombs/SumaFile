//! Scheduling evidence, never evidence of file ownership. A path that
//! cannot be resolved inherits conservative limits. The same resource keys
//! are used for admission across instances, scanner limits and overrides.
use simplefile_core::transfer_route::{self, Endpoint, Link};
use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::{Duration, Instant};
use sumafile_transfer::coordination::{self, Caps, Reservation};
use sumafile_transfer::policy::{Mode, Policy};
use sumafile_transfer::reliability::Failure;
use sumafile_transfer::tuning::{DriveKind, LaneReport};

pub(super) struct Topology {
    pub destination: Endpoint,
    pub sources: Vec<Endpoint>,
    paths: Vec<String>,
    // Retry/Sync can direct individual items to additional volumes.
    additional_destinations: usize,
    // Only mixed selections need a lookup at dispatch. The longest selected
    // ancestor supplies the route for a file discovered by the scanner.
    groups: Arc<HashMap<PathBuf, usize>>,
}

impl Topology {
    pub fn detect_many(sources: &[String], destination: &str, others: &[String]) -> Self {
        // Feed the resolver every selected path. Two folders on one drive
        // letter can hide different mount points.
        let mut paths = Vec::with_capacity(sources.len() + 1);
        paths.push(destination.to_owned());
        paths.extend_from_slice(others);
        paths.extend_from_slice(sources);
        let mut resolved = transfer_route::resolve(&paths).into_iter();
        let destination = resolved.next().expect("one endpoint per path");
        let mut seen = HashMap::new();
        let mut group_ids = Vec::with_capacity(sources.len());
        let mut unique = Vec::new();
        let mut samples = vec![paths[0].clone()];
        let mut additional_destinations = 0;
        for (i, (endpoint, path)) in resolved.zip(paths.into_iter().skip(1)).enumerate() {
            let target = i < others.len();
            // A second drive letter can be remapped independently even
            // when the two currently point to the same share.
            let key = (
                target,
                endpoint.learning_key(),
                super::adaptive::volume_root(&path),
            );
            let index = *seen.entry(key).or_insert_with(|| {
                additional_destinations += usize::from(target);
                unique.push(endpoint);
                samples.push(path);
                unique.len() - 1
            });
            if !target {
                group_ids.push(index);
            }
        }
        let groups = if unique.len() > additional_destinations + 1 {
            sources.iter().map(PathBuf::from).zip(group_ids).collect()
        } else {
            HashMap::new()
        };
        Self {
            destination,
            sources: unique,
            paths: samples,
            additional_destinations,
            groups: Arc::new(groups),
        }
    }

    pub fn review_scopes(&self) -> Vec<String> {
        self.ends()
            .zip(&self.paths)
            .take(1 + self.additional_destinations)
            .flat_map(|(e, path)| super::destination_scope(path, Some(e)))
            .collect()
    }

    fn ends(&self) -> impl Iterator<Item = &Endpoint> + Clone {
        std::iter::once(&self.destination).chain(&self.sources)
    }

    pub fn resources(&self) -> BTreeMap<String, usize> {
        coordination::resources(self.ends())
    }

    pub fn reserve(
        &self,
        cancel: &AtomicBool,
        mut waiting: impl FnMut(),
    ) -> Result<Option<Reservation>, Failure> {
        let Some(profile) = coordination::profile() else {
            return Ok(None);
        };
        let mut waited = false;
        let reservation = coordination::reserve(&profile, &self.resources(), cancel, || {
            waited = true;
            waiting();
        })?;
        if waited {
            let current = transfer_route::resolve(&self.paths);
            self.check_devices(&current)?;
            if coordination::resources(&current) != self.resources() {
                return Err(Failure::from(
                    "Storage or connection changed while waiting. Check the route and start again.",
                ));
            }
        }
        Ok(Some(reservation))
    }

    fn check_devices(&self, current: &[Endpoint]) -> Result<(), Failure> {
        for ((then, now), path) in self.ends().zip(current).zip(&self.paths) {
            if then.confirmed && now.confirmed && (then.id != now.id || then.binding != now.binding)
            {
                return Err(Failure::another_drive(std::path::Path::new(path)));
            }
        }
        Ok(())
    }

    pub fn drive_kind(&self) -> DriveKind {
        self.ends()
            .fold(self.destination.kind, |kind, end| kind.slower(end.kind))
    }

    pub fn history(&self) -> (String, String) {
        let keys = |targets: bool| {
            let mut keys: Vec<_> = self
                .ends()
                .enumerate()
                .filter(|(i, _)| (*i <= self.additional_destinations) == targets)
                .map(|(_, e)| e.learning_key())
                .collect();
            keys.sort_unstable();
            keys.dedup();
            keys.join("|")
        };
        (keys(false), keys(true))
    }

    pub fn same_server(&self) -> bool {
        self.ends()
            .take(self.additional_destinations + 1)
            .any(|to| {
                to.server.is_some()
                    && self.sources[self.additional_destinations..]
                        .iter()
                        .any(|s| s.server == to.server)
            })
    }

    fn group(&self, path: &Path) -> Option<usize> {
        if self.groups.is_empty() {
            return None;
        }
        path.ancestors().find_map(|p| self.groups.get(p).copied())
    }

    fn selection(&self, index: usize) -> Self {
        let mut sources = self.sources[..self.additional_destinations].to_vec();
        sources.push(self.sources[index].clone());
        Self {
            destination: self.destination.clone(),
            sources,
            paths: Vec::new(),
            additional_destinations: self.additional_destinations,
            groups: Default::default(),
        }
    }

    fn initial(&self) -> Limits {
        let inputs = &self.sources[self.additional_destinations..];
        let targets = self.ends().take(self.additional_destinations + 1);
        let same_server = self.same_server();
        let shared = targets
            .clone()
            .any(|to| inputs.iter().any(|s| s.id == to.id || s.shares_disk(to)));
        let spindle = self
            .ends()
            .any(|e| matches!(e.kind, DriveKind::Rotational | DriveKind::Optical));
        let metered = self
            .ends()
            .any(|e| e.metered == Some(true) || e.link == Link::Cellular);
        let slow_link = self
            .ends()
            .any(|e| matches!(e.link, Link::Tunnel | Link::Wifi));
        let network = self.ends().any(|e| e.kind == DriveKind::Network);
        let cloud = self.ends().any(|e| e.cloud);
        let unknown = self
            .ends()
            .any(|e| !e.confirmed || e.kind == DriveKind::Unknown);
        let (start, files, scans, reason) = if spindle && shared {
            (1, 1, 1, "One physical disk for reads and writes")
        } else if metered {
            (1, 2, 1, "Metered or cellular connection")
        } else if same_server {
            (1, 2, 1, "Same server for reads and writes")
        } else if cloud {
            (1, 2, 1, "Cloud files may need to download first")
        } else if spindle {
            (1, 2, 1, "Limiting seeks on rotating storage")
        } else if self.ends().all(|e| {
            e.confirmed
                && e.server.is_none()
                && (e.ram
                    || e.bus == transfer_route::Bus::Virtual
                    || e.kind == DriveKind::SolidState)
        }) && self
            .ends()
            .any(|e| e.ram || e.bus == transfer_route::Bus::Virtual)
        {
            (6, 8, 6, "Local virtual storage")
        } else if unknown {
            (1, 2, 1, "Storage or connection not identified")
        } else if slow_link {
            (1, 4, 2, "Wireless or tunnel connection")
        } else if network
            && self
                .ends()
                .any(|e| e.kind == DriveKind::Network && e.constrained())
        {
            (1, 3, 1, "Network capacity not established")
        } else if network {
            (2, 8, 3, "Wired network transfer")
        } else if self.ends().any(Endpoint::constrained) {
            (1, 4, 2, "External, virtual or removable storage")
        } else if shared {
            (2, 8, 3, "Source and destination share local storage")
        } else {
            (8, 32, 32, "Independent solid-state storage")
        };
        Limits {
            start,
            files,
            scans,
            reason,
        }
    }
}

#[derive(Clone, Copy, Debug)]
struct Limits {
    start: usize,
    files: usize,
    scans: usize,
    reason: &'static str,
}

/// Counters are cumulative per scheduler run. Never compare throughput
/// across different units or over a pause, retry, scan or route change.
#[derive(Clone, Copy)]
struct Window {
    small: bool,
    rate: f64,
    latency: u64,
}

#[derive(Default)]
struct Feedback {
    counts: [u64; 2],
    probe: Option<Window>,
    cooldown: u8,
}

impl Feedback {
    fn measure(
        &mut self,
        reports: [LaneReport; 2],
        elapsed: Duration,
        latency: u64,
    ) -> Option<Window> {
        let bytes = reports[0].bytes.saturating_add(reports[1].bytes);
        let files = reports[0].files.saturating_add(reports[1].files);
        let previous = std::mem::replace(&mut self.counts, [bytes, files]);
        let bytes = bytes.checked_sub(previous[0])?;
        let files = files.checked_sub(previous[1])?;
        if (bytes == 0 && files == 0)
            || elapsed.is_zero()
            || !reports.iter().any(|r| r.demand && r.saturated)
        {
            return None;
        }
        let small = files != 0 && bytes / files <= 1024 * 1024;
        let rate = (if small { files } else { bytes }) as f64 / elapsed.as_secs_f64();
        Some(Window {
            small,
            rate,
            latency,
        })
    }
}

/// The existing lane controller still explores throughput. This second
/// ceiling applies across *both* lanes, including when one is idle. It
/// never raises a configured cap.
pub(super) struct Governor {
    reservation: Option<Reservation>,
    topology: Topology,
    selected: Option<usize>,
    limits: Limits,
    caps: Caps,
    allowed: usize,
    stable: u8,
    feedback: Feedback,
    stalled: bool,
    low_memory: bool,
    degraded: bool,
    reason: &'static str,
    sample_at: Instant,
    refresh_at: Instant,
    pub learn: bool,
    pub offload: bool,
}

impl Governor {
    pub fn new(topology: Topology, caps: Caps, now: Instant) -> Self {
        let limits = topology.initial();
        let learn = topology.ends().all(|e| e.confirmed);
        let mut this = Self {
            topology,
            selected: None,
            limits,
            caps,
            reservation: None,
            allowed: limits.start,
            stable: 0,
            feedback: Feedback::default(),
            stalled: false,
            low_memory: false,
            degraded: false,
            reason: limits.reason,
            sample_at: now,
            refresh_at: now,
            learn,
            offload: false,
        };
        this.memory(transfer_route::commit_headroom_bytes());
        this
    }

    pub fn current_source(&self, path: &Path) -> bool {
        self.topology.group(path) == self.selected
    }

    /// Called only after the preceding group has drained. Keep every
    /// reservation while scanner and device guards still cover the full job.
    pub fn switch_source(&mut self, path: &Path) -> Option<(DriveKind, String, bool)> {
        let index = self.topology.group(path);
        if index == self.selected {
            return None;
        }
        self.selected = index;
        self.reset_window();
        let single = index.map(|i| self.topology.selection(i));
        let route = single.as_ref().unwrap_or(&self.topology);
        let mut limits = route.initial();
        limits.scans = limits.scans.min(self.topology.initial().scans);
        self.limits = limits;
        self.allowed = if self.stalled || self.degraded {
            1
        } else {
            limits.start
        };
        self.reason = limits.reason;
        Some((route.drive_kind(), route.history().0, route.same_server()))
    }

    pub fn retain(&mut self, reservation: Option<Reservation>) {
        self.reservation = reservation;
    }

    fn memory(&mut self, available: Option<u64>) {
        // Hysteresis avoids oscillation near the threshold. System commit
        // and free bytes on a RAM drive are independent limits.
        let ram = self.topology.ends().any(|e| e.ram);
        let floor = if ram { 1024 } else { 512 };
        if let Some(bytes) = available {
            self.low_memory = bytes < ((if self.low_memory { floor * 2 } else { floor }) << 20);
        }
        if self.low_memory {
            self.reduce("Low system memory");
        }
    }

    pub fn policy(&self, mut p: Policy) -> Policy {
        p.bandwidth_mib = self.caps.bandwidth(p.bandwidth_mib);
        if self.low_memory {
            p.memory_budget_mb = p.memory_budget_mb.min(32);
            p.buffer_size_kib = p.buffer_size_kib.min(512);
        } else if p.mode != Mode::Manual && self.limits.files <= 2 {
            p.buffer_size_kib = p.buffer_size_kib.min(512);
        }
        p
    }

    pub fn files(&self, mode: Mode) -> usize {
        let allowed = if self.low_memory || self.degraded {
            1
        } else if mode == Mode::Manual {
            32
        } else {
            self.allowed
        };
        allowed.min(self.caps.files.unwrap_or(32))
    }

    pub fn scanners(&self, mode: Mode) -> usize {
        let limit = if self.low_memory || self.stalled || self.degraded {
            1
        } else if mode == Mode::Manual {
            32
        } else {
            self.limits.scans
        };
        limit.min(self.caps.scanners.unwrap_or(32))
    }

    pub fn explanation(&self, mode: Mode) -> Option<&'static str> {
        if self.low_memory {
            Some("Low system memory")
        } else if self.caps.files.is_some_and(|f| f <= self.allowed) {
            Some("Saved route limit")
        } else if mode == Mode::Manual {
            None
        } else {
            Some(self.reason)
        }
    }

    fn reduce(&mut self, reason: &'static str) {
        self.allowed = (self.allowed / 2).max(1);
        self.stable = 0;
        self.stalled = true;
        self.feedback.probe = None;
        self.learn = false;
        self.reason = reason;
    }

    fn sample(
        &mut self,
        read_ms: u64,
        write_ms: u64,
        metadata_ms: u64,
        operations: u64,
        retried: bool,
    ) {
        if retried {
            self.reduce("Retrying a slow or interrupted transfer");
        } else if metadata_ms >= 250 {
            self.reduce("Slow file creation, rename, flush or cleanup");
        } else if read_ms >= 500 {
            self.reduce("Source reads are slow");
        } else if write_ms >= 500 {
            self.reduce("Destination writes are slow");
        } else if operations > 0 && !self.low_memory && !self.degraded {
            self.stable += 1;
            if self.stable >= 2 {
                self.stable = 0;
                self.allowed = (self.allowed + 1).min(self.limits.files);
                self.stalled = false;
                self.reason = self.limits.reason;
            }
        }
    }

    pub fn reset_window(&mut self) {
        if self.feedback.probe.is_some() {
            self.allowed = self.allowed.saturating_sub(1).max(1);
        }
        self.feedback = Feedback::default();
        self.stable = 0;
        self.sample_at = Instant::now();
    }

    fn check_gain(&mut self, before: usize, window: Option<Window>) {
        if self.allowed < before || self.stalled {
            return;
        }
        if let Some(baseline) = self.feedback.probe.take() {
            // Only keep an extra worker for a measurable improvement at
            // comparable latency. An underfilled queue cannot prove a gain.
            if !window.is_some_and(|w| {
                w.small == baseline.small
                    && w.rate > baseline.rate * 1.03
                    && w.latency <= baseline.latency.saturating_mul(2).max(32)
            }) {
                self.allowed = before.saturating_sub(1).max(1);
                self.reason = "An extra worker did not improve performance";
                self.feedback.cooldown = 6;
            }
            self.stable = 0;
        } else if self.feedback.cooldown > 0
            || window.is_none()
            || before >= self.caps.files.unwrap_or(32)
        {
            self.feedback.cooldown = self.feedback.cooldown.saturating_sub(1);
            self.allowed = before;
            self.stable = 0;
        } else if self.allowed > before {
            self.feedback.probe = window;
        }
    }

    pub fn observe(
        &mut self,
        now: Instant,
        task: &sumafile_transfer::task::Task,
        reports: [LaneReport; 2],
    ) -> Result<(), Failure> {
        let retried = reports.iter().any(|r| r.retries > 0);
        if !retried && now.saturating_duration_since(self.sample_at) < Duration::from_secs(1) {
            return Ok(());
        }
        let elapsed = now.saturating_duration_since(self.sample_at);
        self.sample_at = now;
        let io = task.take_io_sample();
        let window = self.feedback.measure(
            reports,
            elapsed,
            io.metadata_ms.max(io.read_ms).max(io.write_ms),
        );
        self.offload |= io.offloaded;
        self.memory(transfer_route::commit_headroom_bytes());
        let before = self.allowed;
        self.sample(
            io.read_ms,
            io.write_ms,
            io.metadata_ms,
            io.operations,
            retried,
        );
        self.check_gain(before, window);
        if now.saturating_duration_since(self.refresh_at) >= Duration::from_secs(5) {
            self.refresh_at = now;
            let current = transfer_route::resolve(&self.topology.paths);
            self.topology.check_devices(&current)?;
            let mut refreshed = current.into_iter();
            let destination = refreshed.next().expect("one endpoint per path");
            let refreshed = Topology {
                destination,
                sources: refreshed.collect(),
                paths: self.topology.paths.clone(),
                additional_destinations: self.topology.additional_destinations,
                groups: Arc::clone(&self.topology.groups),
            };
            self.degraded = self
                .topology
                .ends()
                .zip(refreshed.ends())
                .any(|(old, new)| old.confirmed && !new.confirmed);
            if self.degraded {
                // Keep the last confirmed IDs as a guard against remounts.
                self.allowed = 1;
                self.reduce("Waiting for reliable storage information");
                return Ok(());
            }
            if refreshed.history() != self.topology.history()
                || refreshed.resources() != self.topology.resources()
            {
                if let Some(reservation) = &mut self.reservation {
                    reservation.extend(&refreshed.resources())?;
                    self.caps.tighten(reservation.caps);
                }
                self.topology = refreshed;
                let aggregate = self.topology.initial();
                self.limits = self
                    .selected
                    .map_or(aggregate, |i| self.topology.selection(i).initial());
                self.limits.scans = self.limits.scans.min(aggregate.scans);
                self.allowed = 1;
                self.reduce("Connection changed, checking performance again");
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use simplefile_core::transfer_route::Bus;

    fn disk(id: &str, number: u32) -> Endpoint {
        Endpoint {
            id: id.into(),
            binding: None,
            kind: DriveKind::SolidState,
            confirmed: true,
            server: None,
            disks: vec![number],
            bus: Bus::Nvme,
            file_system: Some("NTFS".into()),
            cloud: false,
            ram: false,
            link: Link::Unknown,
            metered: None,
            interfaces: vec![],
            smb: false,
        }
    }

    fn nas(id: &str) -> Endpoint {
        Endpoint {
            id: id.into(),
            kind: DriveKind::Network,
            server: Some("server:one".into()),
            disks: vec![],
            bus: Bus::Network,
            link: Link::Ethernet,
            metered: Some(false),
            interfaces: vec![8, 9],
            smb: true,
            file_system: None,
            ..disk(id, 0)
        }
    }

    fn route(from: Endpoint, to: Endpoint) -> Topology {
        Topology {
            sources: vec![from],
            destination: to,
            paths: vec!["out".into(), "in".into()],
            additional_destinations: 0,
            groups: Default::default(),
        }
    }

    fn governor(topology: Topology, caps: Caps) -> Governor {
        let mut g = Governor::new(topology, caps, Instant::now());
        g.memory(Some(10u64 << 30));
        g
    }

    #[test]
    fn fast_local_files_do_not_set_the_pace_for_a_network_group() {
        let mut topology = route(disk("ssd", 1), disk("local", 2));
        topology.sources.push(nas("share"));
        topology.paths.push("other".into());
        topology.groups = Arc::new(HashMap::from([
            (PathBuf::from("in"), 0),
            (PathBuf::from("other"), 1),
        ]));
        let mut g = governor(topology, Caps::default());
        let (_, local, _) = g.switch_source(Path::new("in/child/file")).unwrap();
        assert_eq!(g.files(Mode::Automatic), 8);
        assert!(g.current_source(Path::new("in/second")));
        assert!(!g.current_source(Path::new("other")));
        let (_, network, _) = g.switch_source(Path::new("other/file")).unwrap();
        assert_ne!(local, network);
        assert_eq!(g.files(Mode::Automatic), 2);
        assert_eq!(g.scanners(Mode::Automatic), 3);
        assert!(g.switch_source(Path::new("other/next")).is_none());
    }

    #[test]
    fn confirmed_local_virtual_media_remains_bounded_and_cloud_has_priority() {
        let mut v = disk("virtual", 3);
        v.bus = Bus::Virtual;
        v.kind = DriveKind::Unknown;
        assert_eq!(route(v.clone(), v.clone()).initial().start, 6);
        v.cloud = true;
        assert_eq!(route(v.clone(), v).initial().start, 1);
    }

    #[test]
    fn the_real_session_clamps_both_lanes_and_scanners_on_one_server() {
        let topology = route(nas("share:1"), nas("share:2"));
        let mut session = super::super::adaptive::Session::on_route(
            "two-lane-test",
            "copy",
            &[],
            "out",
            &Policy::default,
            &|_| {},
            Some(topology),
            None,
        );
        session.begin();
        session.workload(0, 60 << 20, 8, 4 << 20, 0, 0);
        session.workload(1, 64 << 10, 16, 4 << 20, 0, 0);
        assert_eq!(session.total_limit(), 1);
        assert_eq!(session.concurrency(0), 1);
        assert_eq!(session.concurrency(1), 1);
        assert_eq!(session.scanners_at_most(), 2);
    }

    #[test]
    fn secondary_targets_contribute_to_contention_and_remap_guards() {
        let mut topology = route(nas("share:1"), disk("local", 4));
        topology.sources.insert(0, nas("share:2"));
        topology.paths.insert(1, "x:\\".to_string());
        topology.additional_destinations = 1;
        assert_eq!(topology.initial().files, 2);
        assert!(topology.review_scopes().contains(&"share:2".to_string()));
        let mut current = topology.ends().cloned().collect::<Vec<_>>();
        topology.check_devices(&current).unwrap();
        current[1].binding = Some([1; 32]);
        assert!(topology.check_devices(&current).is_err());
        current[1] = nas("share:3");
        assert!(topology.check_devices(&current).is_err());
    }

    #[test]
    fn another_worker_must_improve_completed_work_without_a_latency_spike() {
        use sumafile_transfer::task::{begin, IoPhase};
        for (new_files, latency, expected) in [(90, 3, 1), (100, 3, 1), (125, 80, 1), (125, 3, 2)] {
            let task = begin(&sumafile_transfer::ids::generate_transfer_operation_id());
            let mut g = governor(route(nas("share:1"), nas("share:2")), Caps::default());
            let start = g.sample_at;
            for (i, count) in [100, 200, 200 + new_files].into_iter().enumerate() {
                task.record_io(
                    IoPhase::Publish,
                    Duration::from_millis(if i == 2 { latency } else { 3 }),
                );
                let reports = [
                    LaneReport {
                        demand: true,
                        saturated: true,
                        files: count,
                        bytes: count * 4096,
                        ..Default::default()
                    },
                    LaneReport::default(),
                ];
                g.observe(start + Duration::from_secs(i as u64 + 1), &task, reports)
                    .unwrap();
                if i == 1 {
                    assert_eq!(g.files(Mode::Automatic), 2);
                }
            }
            assert_eq!(g.files(Mode::Automatic), expected);
        }
    }

    #[test]
    fn one_server_is_limited_across_both_lanes_and_different_shares() {
        let t = route(nas("volume:a"), nas("volume:b"));
        assert_eq!(t.resources()["server:one"], 1);
        assert_eq!(t.resources()["interface:8"], 2);
        let mut g = governor(t, Caps::default());
        assert_eq!(g.files(Mode::Automatic), 1);
        assert_eq!(g.scanners(Mode::Automatic), 1);
        for _ in 0..15 {
            g.sample(4, 5, 6, 72, false);
        }
        assert_eq!(g.files(Mode::Automatic), 2);
        g.sample(1, 1, 500, 32, false);
        assert_eq!(g.files(Mode::Automatic), 1);
        assert!(!g.learn);
        g.sample(1, 1, 1, 40, false);
        assert_eq!(g.files(Mode::Automatic), 1);
        g.sample(1, 1, 1, 40, false);
        assert_eq!(g.files(Mode::Automatic), 2);
        g.sample(1, 1, 1, 1, true);
        assert_eq!(g.files(Mode::Automatic), 1);
    }

    #[test]
    fn history_separates_direction_cost_and_adapters() {
        let local = disk("local", 1);
        let lan = nas("share");
        let up = route(local.clone(), lan.clone());
        let down = route(lan.clone(), local.clone());
        assert_ne!(up.history(), down.history());
        assert_eq!(up.initial().files, 8);
        let mut wifi = lan.clone();
        wifi.link = Link::Wifi;
        let wireless = route(local.clone(), wifi.clone());
        assert_ne!(up.history(), wireless.history());
        assert_eq!(wireless.initial().files, 4);
        wifi.metered = Some(true);
        assert_eq!(route(local.clone(), wifi).initial().files, 2);
        let tunnel = Endpoint {
            link: Link::Tunnel,
            interfaces: vec![22],
            ..lan
        };
        assert_ne!(route(local, tunnel).history(), up.history());
    }

    #[test]
    fn safety_limits_and_manual_caps_are_never_increased() {
        let caps = Caps {
            files: Some(2),
            scanners: Some(1),
            bandwidth_mib: Some(10),
            ..Default::default()
        };
        let mut g = governor(route(disk("a", 0), disk("b", 1)), caps);
        assert_eq!(g.files(Mode::Manual), 2);
        assert_eq!(g.scanners(Mode::Manual), 1);
        let policy = Policy {
            bandwidth_mib: 6,
            memory_budget_mb: 24,
            ..Default::default()
        };
        g.memory(Some(120 << 20));
        assert_eq!(g.files(Mode::Manual), 1);
        let reduced = g.policy(policy.clone());
        assert_eq!(reduced.memory_budget_mb, 24);
        assert!(reduced.buffer_size_kib <= 512);
        assert_eq!(reduced.bandwidth_mib, 6);
        assert_eq!(reduced.check_mode, policy.check_mode);
        g.memory(Some(720 << 20));
        assert_eq!(g.files(Mode::Manual), 1);
        g.memory(Some(2 << 30));
        assert_eq!(g.files(Mode::Manual), 2);
    }

    #[test]
    fn same_spindle_unknown_media_and_cloud_mounts_are_cautious() {
        let spindle = Endpoint {
            kind: DriveKind::Rotational,
            bus: Bus::Sata,
            ..disk("a", 0)
        };
        let another = Endpoint {
            id: "b".into(),
            ..spindle.clone()
        };
        let t = route(spindle, another);
        assert_eq!(t.initial().files, 1);
        assert_eq!(t.resources()["disk:0"], 1);
        let opaque = Endpoint {
            confirmed: false,
            kind: DriveKind::Unknown,
            bus: Bus::Usb,
            ..disk("usb", 2)
        };
        let g = governor(route(disk("ssd", 1), opaque), Caps::default());
        assert!(!g.learn);
        assert_eq!(g.files(Mode::Automatic), 1);
        assert_eq!(g.limits.files, 2);
        let cloud = Endpoint {
            cloud: true,
            ..disk("cloud", 2)
        };
        assert_eq!(route(disk("local", 0), cloud).initial().scans, 1);
    }
}
