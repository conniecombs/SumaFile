use super::parallel::{ActiveFile, TuningUpdate};
use super::resources::{MemoryBudget, RateGroup, RateLimit};
use super::route::{Governor, Topology};
use super::scan::{Side, Sides};
use super::tuning::{self, Policy};
use std::path::Path;
use std::sync::Arc;
use std::time::{Duration, Instant};
use sumafile_transfer::coordination::Reservation;
use sumafile_transfer::tuning::{
    lanes_enabled, DriveKind, Lane, LaneReport, Lanes, LatencyHistogram, ScanTuner,
};

/// How often the stored policy is re-read while a transfer runs.
const POLICY_REFRESH: Duration = Duration::from_secs(5);

/// Lives for the whole transfer, including short batches of small files.
///
/// The decisions themselves (starting point, sampling, probing, lane shares)
/// are `sumafile_transfer::tuning`; this owns what they need from the machine:
/// the drive kinds, the remembered routes, the live policy and the clock.
pub(crate) struct Session<'a> {
    governor: Option<Governor>,
    /// Fixed across source switches and policy refreshes for this job.
    mounted_cloud: bool,
    pub memory: Arc<MemoryBudget>,
    pub limiter: Arc<RateLimit>,
    lanes: Lanes,
    latency: [Arc<LatencyHistogram>; 2],
    routes: [String; 2],
    buffers: [usize; 2],
    /// The slower of the source and destination drive kinds.
    route_kind: DriveKind,
    emit: &'a dyn Fn(TuningUpdate),
    policy: &'a dyn Fn() -> Policy,
    operation_id: &'a str,
    operation: String,
    endpoints: String,
    destination: String,
    policy_at: Instant,
    displayed_at: Instant,
    /// Since when the task has been paused, while it is.
    paused_at: Option<Instant>,
    /// The two sides of the scan: what the threads that read folders are
    /// limited by and count into.
    scan: Arc<Sides>,
    /// What tunes the folders read at once at the source and at the
    /// destination, with the key each is remembered by and the retried
    /// listings it has heard of.
    scanners: [SideTuning; 2],
    /// What the last update said, apart from the files in flight.
    said: Option<(usize, usize, String, u64)>,
}

/// One side of the scan, as the session tunes and remembers it.
struct SideTuning {
    tuner: ScanTuner,
    key: String,
    retries_told: u64,
}

impl SideTuning {
    fn new(policy: &Policy, side: Side, drive: &str, now: Instant) -> Self {
        let role = match side {
            Side::Source => "source",
            Side::Destination => "destination",
        };
        let key = tuning::scan_key(role, drive);
        Self {
            tuner: ScanTuner::new(policy.clone(), side, tuning::recall_scan(&key), now),
            key,
            retries_told: 0,
        }
    }
}

/// Set by the benchmark, which is built like a test and measures what the
/// app does on the drives it runs on.
static MEASURING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub(super) fn detect_route(
    sources: &[String],
    destination: &str,
    others: &[String],
) -> Option<Topology> {
    (!cfg!(test) || MEASURING.load(std::sync::atomic::Ordering::Relaxed))
        .then(|| Topology::detect_many(sources, destination, others))
}

/// From now on sessions schedule by the drives of this machine, also in a
/// test build: the benchmark calls this before it copies.
#[cfg(test)]
pub(super) fn schedule_by_the_drives_of_this_machine() {
    MEASURING.store(true, std::sync::atomic::Ordering::Relaxed);
}

/// The kind of drive a session schedules for. Tests exercise scheduling, not
/// the disks of the machine they run on: in a test build the drives count as
/// unknown, unless the benchmark asked for them as they are.
fn scheduled_kind(test_build: bool, measuring: bool, measured: DriveKind) -> DriveKind {
    if test_build && !measuring {
        DriveKind::Unknown
    } else {
        measured
    }
}

/// Drive root (`c:\`) or UNC share that a path's volume facts are cached by.
pub(super) fn volume_root(path: &str) -> String {
    let root = normalized_volume_path(path);
    if root.starts_with("\\\\") {
        root.split('\\').take(4).collect::<Vec<_>>().join("\\")
    } else {
        root.chars().take(3).collect::<String>()
    }
}

impl<'a> Session<'a> {
    #[cfg(test)]
    pub fn new(
        operation_id: &'a str,
        operation: &str,
        sources: &[String],
        destination: &str,
        policy: &'a dyn Fn() -> Policy,
        emit: &'a dyn Fn(TuningUpdate),
    ) -> Self {
        Self::on_route(
            operation_id,
            operation,
            sources,
            destination,
            policy,
            emit,
            detect_route(sources, destination, &[]),
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn on_route(
        operation_id: &'a str,
        operation: &str,
        sources: &[String],
        destination: &str,
        policy: &'a dyn Fn() -> Policy,
        emit: &'a dyn Fn(TuningUpdate),
        route: Option<Topology>,
        reservation: Option<Reservation>,
    ) -> Self {
        let mut initial = policy();
        initial.bind_mounted_cloud_aliases(
            std::iter::once(Path::new(destination)).chain(sources.iter().map(Path::new)),
        );
        Self::on_route_with_targets(
            operation_id,
            operation,
            sources,
            destination,
            policy,
            emit,
            route,
            reservation,
            initial,
            &[],
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn on_route_with_targets(
        operation_id: &'a str,
        operation: &str,
        sources: &[String],
        destination: &str,
        policy: &'a dyn Fn() -> Policy,
        emit: &'a dyn Fn(TuningUpdate),
        route: Option<Topology>,
        reservation: Option<Reservation>,
        mut initial: Policy,
        plans: &[super::plan::TransferPlan],
    ) -> Self {
        // A single SMB share may contain ordinary folders and a mount.
        // Check the actual paths before grouping them by storage endpoint.
        let mounted_cloud = !initial.mounted_cloud_folders.is_empty()
            && (initial.is_mounted_cloud(Path::new(destination))
                || sources
                    .iter()
                    .any(|s| initial.touches_mounted_cloud(Path::new(s)))
                || plans
                    .iter()
                    .any(|p| initial.touches_mounted_cloud(&p.final_dest)));
        let route_kind = route
            .as_ref()
            .map_or(DriveKind::Unknown, Topology::drive_kind);
        let (mut endpoints, destination) = route.as_ref().map_or_else(
            || {
                let mut endpoints = sources.iter().map(|s| volume_root(s)).collect::<Vec<_>>();
                endpoints.sort();
                endpoints.dedup();
                (endpoints.join("|"), volume_root(destination))
            },
            Topology::history,
        );
        let now = Instant::now();
        let same_server = route.as_ref().is_some_and(Topology::same_server);
        let governor = route.map(|r| {
            let caps = reservation
                .as_ref()
                .map(|held| held.caps)
                .unwrap_or_default();
            let mut governor = Governor::new(r, caps, now);
            governor.retain(reservation);
            governor
        });
        if let Some(g) = &governor {
            initial = g.policy(initial);
        }
        if mounted_cloud {
            initial = initial.for_mounted_cloud();
        }
        if same_server && initial.server_side_copy && !initial.verifies_contents() {
            endpoints.push_str("#offload-eligible");
        }
        if initial.verifies_contents() {
            endpoints.push_str("#verified");
        }
        let scan_limit = governor
            .as_ref()
            .map_or(usize::MAX, |g| g.scanners(initial.mode));
        let scanners = [
            SideTuning::new(&initial, Side::Source, &endpoints, now),
            SideTuning::new(&initial, Side::Destination, &destination, now),
        ];
        Self {
            governor,
            mounted_cloud,
            scan: Arc::new(Sides::new((
                scanners[0].tuner.folders().min(scan_limit),
                scanners[1].tuner.folders().min(scan_limit),
            ))),
            scanners,
            said: None,
            memory: MemoryBudget::new(initial.memory_bytes()),
            // Every task's limit shares one budget with the others running.
            limiter: RateLimit::in_group(initial.bandwidth_mib, RateGroup::process()),
            lanes: Lanes::new(initial, 4 << 20, now),
            latency: [
                Arc::new(LatencyHistogram::default()),
                Arc::new(LatencyHistogram::default()),
            ],
            routes: [String::new(), String::new()],
            buffers: [4 << 20; 2],
            route_kind: scheduled_kind(
                cfg!(test),
                MEASURING.load(std::sync::atomic::Ordering::Relaxed),
                route_kind,
            ),
            emit,
            policy,
            operation_id,
            operation: operation.to_string(),
            endpoints: format!("{operation}:{endpoints}"),
            destination,
            policy_at: now,
            displayed_at: now,
            paused_at: None,
        }
    }

    pub fn current_source(&self, path: &Path) -> bool {
        self.governor
            .as_ref()
            .is_none_or(|g| g.current_source(path))
    }

    pub fn switch_source(&mut self, path: &Path, task: &sumafile_transfer::task::Task) {
        let Some(governor) = &mut self.governor else {
            return;
        };
        let Some((kind, source, same_server)) = governor.switch_source(path) else {
            return;
        };
        governor.offload |= task.take_io_sample().offloaded;
        self.route_kind = kind;
        self.endpoints = format!("{}:{source}", self.operation);
        let policy = self.current_policy();
        if same_server && policy.server_side_copy && !policy.verifies_contents() {
            self.endpoints.push_str("#offload-eligible");
        }
        if policy.verifies_contents() {
            self.endpoints.push_str("#verified");
        }
        self.routes = Default::default();
        self.latency = Default::default();
    }

    pub(super) fn mounted_cloud(&self) -> bool {
        self.mounted_cloud
    }

    /// The policy new files are dispatched with.
    pub fn policy(&self) -> &Policy {
        self.lanes.policy()
    }

    /// The two sides of the scan, for the threads that read folders.
    pub fn scan(&self) -> Arc<Sides> {
        self.scan.clone()
    }

    /// The most folders both sides may come to read at once under the
    /// settings the task started with: a thread reads one folder at one
    /// side at a time.
    pub fn scanners_at_most(&self) -> usize {
        self.scanners
            .iter()
            .map(|side| side.tuner.most().min(self.scan_limit()))
            .sum::<usize>()
            .clamp(1, sumafile_transfer::policy::SCANNERS_AT_MOST)
    }

    /// A scheduler run starts. Whether small and large files get a lane each
    /// is fixed here for the run, like the queue order.
    pub fn begin(&mut self) {
        if let Some(g) = &mut self.governor {
            g.reset_window();
        }
        let two = lanes_enabled(self.policy());
        self.lanes.begin(two, Instant::now());
    }

    /// Whether this run schedules small and large files in a lane each.
    /// Files map to lanes with `sumafile_transfer::tuning::lane_index`.
    pub fn two_lanes(&self) -> bool {
        self.lanes.two()
    }

    #[cfg(test)]
    pub fn lane_started(&self, lane: usize) -> bool {
        self.lanes.started(lane)
    }

    /// Files this lane may run at once.
    pub fn concurrency(&self, lane: usize) -> usize {
        self.lanes.concurrency(lane).min(self.total_limit())
    }

    /// Files the whole job may run at once, whatever the lanes plan.
    pub fn total_limit(&self) -> usize {
        self.governor
            .as_ref()
            .map_or(self.lanes.total_limit(), |g| {
                self.lanes.total_limit().min(g.files(self.policy().mode))
            })
    }

    fn scan_limit(&self) -> usize {
        self.governor
            .as_ref()
            .map_or(usize::MAX, |g| g.scanners(self.policy().mode))
    }

    fn current_policy(&self) -> Policy {
        let mut fresh = (self.policy)();
        // Remapping the destination in the middle of a job could weaken
        // verification between scanning a folder and dispatching its files.
        fresh
            .mounted_cloud_folders
            .clone_from(&self.policy().mounted_cloud_folders);
        if let Some(g) = &self.governor {
            fresh = g.policy(fresh);
        }
        if self.mounted_cloud() {
            fresh = fresh.for_mounted_cloud();
        }
        fresh
    }

    pub fn observe_route(
        &mut self,
        task: &sumafile_transfer::task::Task,
        reports: [LaneReport; 2],
    ) -> Result<(), sumafile_transfer::reliability::Failure> {
        if let Some(governor) = &mut self.governor {
            governor.observe(Instant::now(), task, reports)?;
        }
        Ok(())
    }

    /// Where workers record this lane's write latency.
    pub fn latency(&self, lane: usize) -> Arc<LatencyHistogram> {
        self.latency[lane].clone()
    }

    /// Classify the work waiting in `lane` and pick its starting point.
    /// `moved` and `finished` are the bytes and files the lane has already
    /// copied in this scheduler run.
    pub fn workload(
        &mut self,
        lane: usize,
        bytes: u64,
        files: usize,
        buffer_size: usize,
        moved: u64,
        finished: u64,
    ) {
        let route = if self.lanes.two() && lane == Lane::Small.index() {
            // Settings this lane learns are files-per-second optima. They are
            // kept apart from what the bytes-per-second tuner stored for the
            // same route, which was often lower than this lane now wants.
            let endpoints = format!("{}#files", self.endpoints);
            tuning::route_key(&endpoints, &self.destination, bytes, files as u64)
        } else {
            tuning::route_key(&self.endpoints, &self.destination, bytes, files as u64)
        };
        if self.lanes.started(lane)
            && self.routes[lane] == route
            && self.buffers[lane] == buffer_size
        {
            return;
        }
        // Commit route history only when the whole job succeeds. Later
        // cancellation or an uncertain finalization invalidates the sample.
        if self.governor.is_none() {
            self.save_lane(lane);
        }
        // The small lane of a two-lane run counts files per second; every
        // other lane reads bytes per second.
        let controller = self.lanes.controller_for(
            lane,
            self.current_policy(),
            buffer_size,
            tuning::recall(&route),
            bytes,
            files,
            self.route_kind,
        );
        self.limiter.update(controller.policy.bandwidth_mib);
        self.memory.update(controller.policy.memory_bytes());
        self.lanes
            .start(lane, controller, Instant::now(), moved, finished);
        self.routes[lane] = route;
        self.buffers[lane] = buffer_size;
    }

    /// The task is paused from now on. Until [`Self::resumed`] it moves
    /// nothing, and nothing it does not move is measured.
    pub fn paused(&mut self) {
        self.paused_at.get_or_insert_with(Instant::now);
    }

    /// The task goes on. The time it was paused is taken out of the lanes'
    /// measuring windows: a pause is not a slow drive.
    pub fn resumed(&mut self) {
        if let Some(since) = self.paused_at.take() {
            if let Some(g) = &mut self.governor {
                g.reset_window();
            }
            self.lanes.skip(since.elapsed());
            for side in &mut self.scanners {
                side.tuner.skip(since.elapsed());
            }
        }
    }

    pub fn observe(&mut self, reports: [LaneReport; 2]) {
        self.observe_at(Instant::now(), reports);
    }

    pub fn observe_at(&mut self, now: Instant, reports: [LaneReport; 2]) {
        let retried = reports.iter().any(|report| report.retries > 0);
        if retried || now.saturating_duration_since(self.policy_at) >= POLICY_REFRESH {
            let policy = self.current_policy();
            for side in &mut self.scanners {
                side.tuner.update_policy(policy.clone());
            }
            self.lanes.update_policy(policy, self.buffers);
            self.limiter.update(self.policy().bandwidth_mib);
            self.memory.update(self.policy().memory_bytes());
            self.policy_at = now;
        }
        self.lanes
            .observe(now, reports, [&self.latency[0], &self.latency[1]]);
        // Each side by itself: a slow or failing source lowers the number
        // of folders read at the source only.
        let scan_limit = self.scan_limit();
        for (side, scan) in self
            .scanners
            .iter_mut()
            .zip([&self.scan.source, &self.scan.destination])
        {
            let report = scan.report(&mut side.retries_told);
            scan.permits
                .resize(side.tuner.observe(now, report).min(scan_limit));
        }
    }

    pub fn display(&mut self, files: Vec<ActiveFile>, force: bool) {
        if !force && self.displayed_at.elapsed() < Duration::from_millis(200) {
            return;
        }
        let said = self.says();
        (self.emit)(TuningUpdate {
            operation_id: self.operation_id.into(),
            mode: self.policy().mode,
            concurrency: self.lanes.planned().min(self.total_limit()),
            explanation: said.2.clone(),
            active_files: files,
            scan_source: said.0,
            scan_destination: said.1,
            scan_skipped: said.3,
        });
        self.said = Some(said);
        self.displayed_at = Instant::now();
    }

    /// What an update would say now, apart from the files in flight: the
    /// folders read at once at the source and at the destination while
    /// folders are read (0 otherwise), the explanation, and the folders
    /// not read because an earlier pass finished them.
    fn says(&self) -> (usize, usize, String, u64) {
        let folders = |side: &super::scan::SideScan| {
            if self.scan.running() {
                side.permits.limit()
            } else {
                0
            }
        };
        (
            folders(&self.scan.source),
            folders(&self.scan.destination),
            self.limiter.explanation().unwrap_or_else(|| {
                if self.mounted_cloud() {
                    "Mounted cloud folder · one file at a time with verification".into()
                } else if let Some(reason) = self
                    .governor
                    .as_ref()
                    .and_then(|g| g.explanation(self.policy().mode))
                {
                    format!("{reason} · up to {} files", self.total_limit())
                } else {
                    self.lanes.explanation()
                }
            }),
            self.scan
                .not_read
                .load(std::sync::atomic::Ordering::Relaxed),
        )
    }

    /// For the time no file is in flight and none is listed in Details:
    /// sends an update without files when what it says of the scan has
    /// changed since the last one. A pass that only reads folders, or waits
    /// to try a listing again, then says so.
    pub fn display_scan(&mut self) {
        if self.said.as_ref() != Some(&self.says()) {
            self.display(Vec::new(), false);
        }
    }

    fn save_lane(&self, lane: usize) {
        if !self.lanes.started(lane)
            || self
                .governor
                .as_ref()
                .is_some_and(|g| !g.learn || g.offload)
            || self.routes[lane].is_empty()
            || self.policy().bandwidth_mib != 0
        {
            return;
        }
        if let Some(concurrency) = self.lanes.controller(lane).learned_concurrency() {
            if let Err(error) =
                tuning::remember(&self.routes[lane], concurrency.min(self.total_limit()))
            {
                log::warn!("Could not save transfer tuning: {error}");
            }
        }
    }

    pub fn finish_successfully(&mut self, task: &sumafile_transfer::task::Task) {
        if let Some(g) = &mut self.governor {
            g.offload |= task.take_io_sample().offloaded;
        }
        self.save();
    }

    pub fn save(&self) {
        if self.governor.as_ref().is_some_and(|g| !g.learn) {
            return;
        }
        for lane in Lane::ALL {
            self.save_lane(lane.index());
        }
        // What each side measured best, for the next task on its drive.
        // Not from Custom, and not what only errors forced: the tuner
        // offers neither.
        for side in &self.scanners {
            if let Some(folders) = side.tuner.learned() {
                if let Err(error) = tuning::remember_scan(&side.key, folders.min(self.scan_limit()))
                {
                    log::warn!("Could not save transfer tuning: {error}");
                }
            }
        }
    }
}

/// One drive a transfer touches, as the app's queue is told
/// (`transfer_drives`): the queue starts tasks by these.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize)]
pub struct TransferDrive {
    /// What tells the drive from every other. Two paths on one volume have
    /// the same, and so have a mapped letter and the path of its share.
    pub id: String,
    /// "ssd", "hdd", "removable", "optical", "network" or "unknown".
    pub kind: &'static str,
    /// The drive as the user names it: `E:\`, `\\nas\media`.
    pub name: String,
}

/// The drives of `paths`, each once, in the order they are first met.
pub fn transfer_drives(paths: &[String]) -> Vec<TransferDrive> {
    let endpoints = simplefile_core::transfer_route::resolve(paths);
    queue_drives(
        paths
            .iter()
            .zip(endpoints)
            .map(|(path, e)| (path.as_str(), e.id, e.kind)),
    )
}

fn queue_drives<'a>(
    paths: impl Iterator<Item = (&'a str, String, DriveKind)>,
) -> Vec<TransferDrive> {
    let mut touched: Vec<TransferDrive> = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for (path, id, kind) in paths {
        if path.is_empty() || id.is_empty() || !seen.insert(id.clone()) {
            continue;
        }
        let name = super::drives::root_of(Path::new(path)).map_or_else(
            || volume_root(path),
            |root| {
                let root = root.to_string_lossy().into_owned();
                // A share is named without the separator that ends its root.
                match root.strip_prefix(r"\\") {
                    Some(_) => root.trim_end_matches('\\').to_string(),
                    None => root,
                }
            },
        );
        touched.push(TransferDrive {
            id,
            kind: kind_word(kind),
            name,
        });
    }
    touched
}

/// A drive's kind in the words the app's queue reads.
fn kind_word(kind: DriveKind) -> &'static str {
    match kind {
        DriveKind::SolidState => "ssd",
        DriveKind::Rotational => "hdd",
        DriveKind::Removable => "removable",
        DriveKind::Optical => "optical",
        DriveKind::Network => "network",
        DriveKind::Unknown => "unknown",
    }
}

/// `\\server\share\...` in lower case for UNC paths, the path otherwise.
fn normalized_volume_path(path: &str) -> String {
    let normalized = path
        .replace('/', "\\")
        .trim_start_matches("\\\\?\\")
        .to_lowercase();
    normalized
        .strip_prefix("unc\\")
        .map(|s| format!("\\\\{s}"))
        .unwrap_or(normalized)
}

/// How many files the duplicate checker reads at once on the drive `path` is
/// on. One on a hard disk, an optical disc or a removable drive, whose head
/// would travel between them; eight on a solid-state disk, which reads them
/// side by side, and on a network share, whose reads each wait on the
/// server; four on a drive Windows does not describe.
pub(crate) fn duplicate_reads_at_once(path: &str) -> usize {
    let drives = simplefile_core::drives::list_drives_light().unwrap_or_default();
    reads_at_once_on(drive_kind(path, &drives))
}

fn reads_at_once_on(kind: DriveKind) -> usize {
    match kind {
        DriveKind::Rotational | DriveKind::Optical | DriveKind::Removable => 1,
        DriveKind::SolidState | DriveKind::Network => 8,
        DriveKind::Unknown => 4,
    }
}

/// What kind of storage a path is on, from the drive list and, for fixed
/// disks, the storage driver's seek-penalty answer (hard disk or not).
fn drive_kind(path: &str, drives: &[simplefile_core::models::DriveInfo]) -> DriveKind {
    let normalized = normalized_volume_path(path);
    if normalized.starts_with("\\\\") {
        return DriveKind::Network;
    }
    let Some(drive) = drives
        .iter()
        .find(|d| normalized.starts_with(&d.path.to_lowercase()))
    else {
        return DriveKind::Unknown;
    };
    let fixed = drive.drive_type == "Fixed";
    // Cloud and FUSE mounts report themselves as fixed disks.
    let virtual_file_system =
        fixed && simplefile_core::utils::is_network_path(Path::new(&drive.path));
    let seek = if fixed && !virtual_file_system {
        seek_penalty(&drive.path)
    } else {
        None
    };
    DriveKind::classify(false, &drive.drive_type, virtual_file_system, seek)
}

/// Whether the disk behind a drive letter reports a seek penalty (a hard
/// disk) or none (solid state). `None` when the driver will not say: some
/// RAID, virtual and USB bridges do not answer.
///
/// The volume is opened with no access rights, which needs no elevation,
/// takes no lock and reads nothing from the disk.
#[cfg(windows)]
fn seek_penalty(drive_root: &str) -> Option<bool> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        CreateFileW, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
    };
    use windows_sys::Win32::System::Ioctl::{
        PropertyStandardQuery, StorageDeviceSeekPenaltyProperty, DEVICE_SEEK_PENALTY_DESCRIPTOR,
        IOCTL_STORAGE_QUERY_PROPERTY, STORAGE_PROPERTY_QUERY,
    };
    use windows_sys::Win32::System::IO::DeviceIoControl;

    let bytes = drive_root.as_bytes();
    if bytes.len() < 2 || !bytes[0].is_ascii_alphabetic() || bytes[1] != b':' {
        return None;
    }
    let device = format!("\\\\.\\{}:", bytes[0] as char);
    let wide: Vec<u16> = std::ffi::OsStr::new(&device)
        .encode_wide()
        .chain(Some(0))
        .collect();
    let handle = unsafe {
        CreateFileW(
            wide.as_ptr(),
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            std::ptr::null(),
            OPEN_EXISTING,
            0,
            std::ptr::null_mut(),
        )
    };
    if handle == INVALID_HANDLE_VALUE || handle.is_null() {
        return None;
    }
    let query = STORAGE_PROPERTY_QUERY {
        PropertyId: StorageDeviceSeekPenaltyProperty,
        QueryType: PropertyStandardQuery,
        AdditionalParameters: [0],
    };
    // Read as plain words: the answer's last field is a byte the driver
    // fills, which is only looked at once the call has succeeded.
    const ANSWER_BYTES: usize = std::mem::size_of::<DEVICE_SEEK_PENALTY_DESCRIPTOR>();
    let mut answer = [0u32; ANSWER_BYTES.div_ceil(4)];
    let mut returned = 0u32;
    // crash-point: read-only query of the device's seek penalty.
    let ok = unsafe {
        DeviceIoControl(
            handle,
            IOCTL_STORAGE_QUERY_PROPERTY,
            (&query as *const STORAGE_PROPERTY_QUERY).cast(),
            std::mem::size_of::<STORAGE_PROPERTY_QUERY>() as u32,
            answer.as_mut_ptr().cast(),
            ANSWER_BYTES as u32,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    unsafe {
        CloseHandle(handle);
    }
    let flag_offset = std::mem::offset_of!(DEVICE_SEEK_PENALTY_DESCRIPTOR, IncursSeekPenalty);
    if ok == 0 || (returned as usize) <= flag_offset {
        return None;
    }
    let word = answer[flag_offset / 4].to_ne_bytes();
    Some(word[flag_offset % 4] != 0)
}

#[cfg(not(windows))]
fn seek_penalty(_: &str) -> Option<bool> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;
    use std::time::{SystemTime, UNIX_EPOCH};

    /// A destination no other test (and no earlier run) has a remembered
    /// setting for. A UNC name is identified without touching the network.
    fn unique_destination() -> String {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        format!(r"\\sumafile-adaptive-test-{nanos}\share\folder")
    }

    fn report(saturated: bool, retries: u64) -> LaneReport {
        LaneReport {
            bytes: 0,
            saturated,
            demand: true,
            retries,
            retrying_files: retries,
            files: 0,
        }
    }

    #[test]
    fn mounted_cloud_survives_route_and_live_policy_updates() {
        use sumafile_transfer::policy::{CheckMode, Mode};
        let settings = std::cell::RefCell::new(Policy {
            mode: Mode::Maximum,
            mounted_cloud_folders: r"\\nas\media\sync".into(),
            check_mode: CheckMode::SizeOnly,
            verify_contents: Some(false),
            direct_io: true,
            multi_thread_streams: 8,
            inplace: true,
            ..Policy::default()
        });
        let policy = || settings.borrow().clone();
        let sources = [r"\\nas\media\photos".to_string()];
        let out = r"\\nas\media\ordinary";
        // Retry and Sync can have a second target on the primary share.
        let targets = [super::super::plan::TransferPlan {
            source_path: sources[0].clone().into(),
            final_dest: r"\\nas\media\SYNC\photos".into(),
            conflict: super::super::parallel::ConflictAction::Error,
            network: true,
            file_count: 0,
            is_dir: true,
            is_symlink: false,
            byte_size: 0,
        }];
        let mut session = Session::on_route_with_targets(
            "mounted",
            "copy",
            &sources,
            out,
            &policy,
            &|_| {},
            None,
            None,
            policy(),
            &targets,
        );
        assert!(session.mounted_cloud());
        assert_eq!(session.total_limit(), 1);
        assert_eq!(folders(&session.scan()), (1, 1));
        assert_eq!(session.policy().check_mode, CheckMode::Checksum);
        assert_eq!(settings.borrow().check_mode, CheckMode::SizeOnly);

        *settings.borrow_mut() = Policy {
            bandwidth_mib: 3,
            ..Policy::default()
        };
        session.begin();
        session.workload(0, 1024, 1, 512 << 10, 0, 0);
        session.observe_at(Instant::now() + POLICY_REFRESH, [LaneReport::default(); 2]);
        let current = session.policy();
        assert!(!session.two_lanes());
        assert_eq!(session.total_limit(), 1);
        assert_eq!(folders(&session.scan()), (1, 1));
        assert_eq!(current.bandwidth_mib, 3);
        assert!(current.is_mounted_cloud(Path::new(r"\\nas\media\sync\new")));
        assert!(!current.is_mounted_cloud(Path::new(out)));
        assert!(!current.inplace && !current.preallocate && !current.direct_io);
        assert!(!current.server_side_copy && current.verifies_contents());
        assert_eq!(current.multi_thread_streams, 0);
        assert_eq!(current.check_mode, CheckMode::Checksum);
    }

    #[test]
    fn mounted_cloud_in_either_direction_protects_a_mixed_selection_but_not_its_siblings() {
        let policy = || Policy {
            mounted_cloud_folders: r"\\nas\media\sync".to_string(),
            ..Policy::default()
        };
        let ordinary = r"\\nas\media\photos";
        let mounted = r"\\nas\media\sync\pics";
        let sibling = r"\\nas\media\sync-old\pics";
        for (source, destination, guarded) in [
            (mounted, ordinary, true),
            (ordinary, mounted, true),
            (ordinary, sibling, false),
            (sibling, ordinary, false),
        ] {
            let sources = [ordinary.to_owned(), source.to_owned()];
            let s = Session::new("mixed", "copy", &sources, destination, &policy, &|_| {});
            assert_eq!(s.mounted_cloud(), guarded);
            if guarded {
                assert_eq!(s.total_limit(), 1);
                assert_eq!(s.scanners_at_most(), 2);
                assert!(s.policy().verifies_contents());
            } else {
                assert_eq!(s.policy(), &policy());
            }
        }
    }

    // ----- the folders read at once at each side ----------------------------

    use super::super::scan::{Permit, SideScan, Sides};
    use std::sync::atomic::Ordering;

    fn unique_source() -> String {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        format!(r"\\sumafile-adaptive-source-{nanos}\share\folder")
    }

    /// Keeps a side full: every folder it may read at once is being read.
    fn fill<'a>(side: &'a SideScan, reading: &mut Vec<Permit<'a>>) {
        reading.truncate(side.permits.limit());
        while reading.len() < side.permits.limit() {
            reading.push(side.permits.take(&|| false).unwrap());
        }
    }

    /// `seconds` of a scan whose source is kept full and lists more entries
    /// the more folders it reads at once, up to `knee` of them. The
    /// destination is not kept busy.
    fn scan_for(
        session: &mut Session<'_>,
        sides: &Sides,
        from: Instant,
        seconds: u64,
        knee: usize,
    ) -> Instant {
        let mut reading = Vec::new();
        let mut now = from;
        for _ in 0..seconds * 20 {
            fill(&sides.source, &mut reading);
            now += Duration::from_millis(50);
            let listed = 1000 * sides.source.permits.limit().min(knee) as u64 / 20;
            sides.source.entries.fetch_add(listed, Ordering::Relaxed);
            session.observe_at(now, [LaneReport::default(); 2]);
        }
        now
    }

    fn folders(sides: &Sides) -> (usize, usize) {
        (
            sides.source.permits.limit(),
            sides.destination.permits.limit(),
        )
    }

    /// In the automatic modes each side reads as many folders at once as
    /// list the most entries, and the number that measured best is where
    /// the next task on that drive starts.
    #[test]
    fn a_side_that_lists_more_with_more_folders_is_given_more_and_remembers_it() {
        let (source, destination) = (unique_source(), unique_destination());
        let policy = Policy::default;
        let mut session = Session::new(
            "scan-test",
            "copy",
            std::slice::from_ref(&source),
            &destination,
            &policy,
            &|_| {},
        );
        let sides = session.scan();
        assert_eq!(folders(&sides), (8, 8));
        assert_eq!(session.scanners_at_most(), 32);

        scan_for(&mut session, &sides, Instant::now(), 120, 18);

        assert!(sides.source.permits.limit() > 8, "{:?}", folders(&sides));
        assert_eq!(
            sides.destination.permits.limit(),
            8,
            "it was never kept busy"
        );
        session.save();

        let next = Session::new(
            "scan-test-2",
            "copy",
            std::slice::from_ref(&source),
            &destination,
            &policy,
            &|_| {},
        );
        assert_eq!(folders(&next.scan()), (18, 8));
        // The same drive as a destination is another matter: it is
        // remembered by its role.
        let other_way = Session::new(
            "scan-test-3",
            "copy",
            &[destination],
            &source,
            &policy,
            &|_| {},
        );
        assert_eq!(folders(&other_way.scan()), (8, 8));
    }

    /// A listing that had to be tried again halves its own side at once,
    /// and leaves the other where it is.
    #[test]
    fn a_listing_tried_again_halves_its_own_side() {
        let policy = Policy::default;
        let mut session = Session::new(
            "scan-retry",
            "copy",
            &[unique_source()],
            &unique_destination(),
            &policy,
            &|_| {},
        );
        let sides = session.scan();
        sides.destination.retries.fetch_add(1, Ordering::Relaxed);

        session.observe([LaneReport::default(); 2]);

        assert_eq!(folders(&sides), (8, 4));
    }

    /// In Custom each side keeps the number set for it, and nothing is
    /// remembered for its drive.
    #[test]
    fn in_custom_the_sides_keep_their_numbers() {
        let (source, destination) = (unique_source(), unique_destination());
        let custom = || Policy {
            mode: tuning::Mode::Manual,
            checkers_source: 2,
            checkers_destination: 12,
            ..Policy::default()
        };
        let mut session = Session::new(
            "scan-custom",
            "copy",
            std::slice::from_ref(&source),
            &destination,
            &custom,
            &|_| {},
        );
        let sides = session.scan();
        assert_eq!(folders(&sides), (2, 12));
        assert_eq!(session.scanners_at_most(), 14);

        scan_for(&mut session, &sides, Instant::now(), 60, 18);
        session.save();

        assert_eq!(folders(&sides), (2, 12));
        let automatic = Policy::default;
        let next = Session::new(
            "scan-next",
            "copy",
            &[source],
            &destination,
            &automatic,
            &|_| {},
        );
        assert_eq!(folders(&next.scan()), (8, 8));
    }

    /// Listings that wait for the copy to take their files say nothing
    /// about how fast the source lists: the side is not tuned by them.
    #[test]
    fn a_source_that_waits_for_the_copy_is_not_tuned() {
        let (source, destination) = (unique_source(), unique_destination());
        let policy = Policy::default;
        let mut session = Session::new(
            "scan-held-up",
            "copy",
            std::slice::from_ref(&source),
            &destination,
            &policy,
            &|_| {},
        );
        let sides = session.scan();
        sides.source.held_up.store(3, Ordering::Relaxed);

        scan_for(&mut session, &sides, Instant::now(), 60, 2);
        session.save();

        assert_eq!(folders(&sides), (8, 8));
        let next = Session::new(
            "scan-next",
            "copy",
            &[source],
            &destination,
            &policy,
            &|_| {},
        );
        assert_eq!(folders(&next.scan()), (8, 8), "nothing was learned");
    }

    /// While folders are read, the row is told how many at each side.
    #[test]
    fn the_row_is_told_the_folders_read_at_each_side_while_the_scan_runs() {
        let told = Mutex::new(Vec::new());
        let emit = |update: TuningUpdate| {
            told.lock()
                .unwrap()
                .push((update.scan_source, update.scan_destination));
        };
        let policy = Policy::default;
        let mut session = Session::new(
            "scan-told",
            "copy",
            &[unique_source()],
            &unique_destination(),
            &policy,
            &emit,
        );
        let sides = session.scan();

        session.display(Vec::new(), true);
        {
            let _scanning = sides.scanning();
            session.display(Vec::new(), true);
        }
        session.display(Vec::new(), true);

        assert_eq!(*told.lock().unwrap(), [(0, 0), (8, 8), (0, 0)]);
    }

    /// While no file is in flight, what is said of the scan is sent again
    /// when it changes: the folders read at a side, or a listing that waits
    /// to be tried again. It used to be sent with the files in flight only,
    /// so a pass that was reading folders said nothing.
    #[test]
    fn what_is_said_of_the_scan_is_sent_when_it_changes() {
        let told = Mutex::new(Vec::new());
        let emit = |update: TuningUpdate| {
            told.lock().unwrap().push((
                update.scan_source,
                update.scan_destination,
                update.explanation,
            ));
        };
        let policy = Policy::default;
        let mut session = Session::new(
            "scan-said",
            "copy",
            &[unique_source()],
            &unique_destination(),
            &policy,
            &emit,
        );
        let sides = session.scan();
        let _scanning = sides.scanning();
        let wait = || std::thread::sleep(Duration::from_millis(220));

        wait();
        session.display_scan();
        wait();
        session.display_scan();
        assert_eq!(told.lock().unwrap().len(), 1, "nothing changed");

        sides.destination.retries.fetch_add(1, Ordering::Relaxed);
        session.observe([LaneReport::default(); 2]);
        session
            .limiter
            .retrying(Duration::from_secs(30), "Read directory [x]: timed out");
        wait();
        session.display_scan();

        let told = told.lock().unwrap();
        assert_eq!(told.len(), 2, "{told:?}");
        assert_eq!((told[0].0, told[0].1), (8, 8));
        assert_eq!((told[1].0, told[1].1), (8, 4));
        assert_eq!(
            told[1].2,
            "Retrying failed I/O · Read directory [x]: timed out"
        );
    }

    /// The app's queue starts tasks by the drives they touch: each drive of
    /// a transfer is named once, with what tells it from the others and
    /// with its kind.
    #[test]
    fn the_drives_a_transfer_touches_are_each_named_once() {
        // The shared resolver tests cover mapping semantics. Exercise the
        // queue with the opaque identities supplied by that resolver.
        let paths = [
            (r"E:\Photos\2025", "stick", DriveKind::Removable),
            (r"e:\Photos\2024\a.jpg", "stick", DriveKind::Removable),
            (r"\\?\E:\Music", "stick", DriveKind::Removable),
            (r"F:\disc", "disc", DriveKind::Optical),
            (r"Z:\Films", "first", DriveKind::Network),
            (r"\\NAS\media\Series", "first", DriveKind::Network),
            (r"\\other\share\x", "second", DriveKind::Network),
        ];
        let entries = || {
            paths
                .iter()
                .map(|&(path, id, kind)| (path, id.to_string(), kind))
        };
        let touched = queue_drives(entries());
        let told: Vec<(&str, &str)> = touched
            .iter()
            .map(|drive| (drive.name.as_str(), drive.kind))
            .collect();
        assert_eq!(
            told,
            vec![
                (r"E:\", "removable"),
                (r"F:\", "optical"),
                // A mapped letter and the path of its share are one drive,
                // named as the task that came first named it.
                (r"Z:\", "network"),
                (r"\\other\share", "network"),
            ]
        );
        let ids: std::collections::HashSet<&str> =
            touched.iter().map(|drive| drive.id.as_str()).collect();
        assert_eq!(ids.len(), 4, "each drive has an ID of its own");
        assert!(ids.iter().all(|id| !id.is_empty()));
        // The same paths the other way round: the same drives, the same IDs.
        let again: std::collections::HashSet<String> = queue_drives(entries().rev())
            .into_iter()
            .map(|drive| drive.id)
            .collect();
        assert_eq!(again, ids.iter().map(|id| id.to_string()).collect());
    }

    /// The engine's tests schedule files, and must not depend on the disks
    /// of the machine they run on: a session there takes its drives for
    /// "unknown". The benchmark is built like a test and measures what the
    /// app does on those very disks: it asks for the drives as they are.
    #[test]
    fn only_the_benchmark_schedules_by_the_drives_of_the_machine_in_a_test_build() {
        use DriveKind::{Rotational, Unknown};
        assert_eq!(scheduled_kind(true, false, Rotational), Unknown);
        assert_eq!(scheduled_kind(true, true, Rotational), Rotational);
        // The app is no test build, whatever was asked.
        assert_eq!(scheduled_kind(false, false, Rotational), Rotational);
        assert_eq!(scheduled_kind(false, true, Rotational), Rotational);
    }

    #[test]
    fn different_mounts_below_a_single_drive_letter_are_kept_separate() {
        let touched = queue_drives(
            [
                (r"E:\folder", "first".into(), DriveKind::SolidState),
                (r"E:\mounted\folder", "second".into(), DriveKind::Rotational),
            ]
            .into_iter(),
        );
        assert_eq!(touched.len(), 2);
        assert_eq!(touched[0].kind, "ssd");
        assert_eq!(touched[1].kind, "hdd");
    }

    /// A selection of thousands of files is on a handful of drives: each
    /// drive is named once, and asked about once.
    #[test]
    fn many_paths_on_one_drive_are_one_drive() {
        let paths: Vec<String> = (0..5_000).map(|n| format!(r"E:\Photos\{n}.jpg")).collect();

        let touched = queue_drives(
            paths
                .iter()
                .map(|path| (path.as_str(), "stick".into(), DriveKind::Removable)),
        );

        assert_eq!(touched.len(), 1);
        assert_eq!(
            (touched[0].name.as_str(), touched[0].kind),
            (r"E:\", "removable")
        );
    }

    /// The kinds are the app's words, and a drive nobody can describe is
    /// "unknown", which the queue gives two tasks.
    #[test]
    fn a_drive_kind_is_told_in_the_apps_words() {
        for (kind, word) in [
            (DriveKind::SolidState, "ssd"),
            (DriveKind::Rotational, "hdd"),
            (DriveKind::Removable, "removable"),
            (DriveKind::Optical, "optical"),
            (DriveKind::Network, "network"),
            (DriveKind::Unknown, "unknown"),
        ] {
            assert_eq!(kind_word(kind), word);
        }
        // A path on no listed drive is told, as a drive of its own.
        let nowhere = queue_drives(std::iter::once((
            r"Q:\x",
            "unknown".into(),
            DriveKind::Unknown,
        )));
        assert_eq!(nowhere.len(), 1);
        assert_eq!(nowhere[0].kind, "unknown");
        assert_eq!(nowhere[0].name, r"Q:\");
        assert!(
            queue_drives(std::iter::once(("", "unknown".into(), DriveKind::Unknown))).is_empty()
        );
    }

    #[test]
    fn mixed_work_gets_a_lane_per_size_class_within_the_limit() {
        let updates = Mutex::new(Vec::new());
        let emit = |update: TuningUpdate| updates.lock().unwrap().push(update);
        let policy = Policy::default;
        let destination = unique_destination();
        let mut session = Session::new("lanes-test", "copy", &[], &destination, &policy, &emit);
        session.begin();
        assert!(session.two_lanes());
        assert!(!session.lane_started(0) && !session.lane_started(1));

        session.workload(0, 8 << 30, 4, 4 << 20, 0, 0);
        assert_eq!(session.concurrency(0), 4);
        assert_eq!(session.total_limit(), 16);
        // Tests run with an unidentified route, where small files wait on
        // round trips: the small lane starts at 16 and may reach 32.
        session.workload(1, 64 * 4096, 64, 4 << 20, 0, 0);
        assert_eq!([session.concurrency(0), session.concurrency(1)], [4, 16]);
        assert_eq!(session.total_limit(), 32);

        session.display(Vec::new(), true);
        {
            let updates = updates.lock().unwrap();
            let shown = updates.last().unwrap();
            assert_eq!(shown.concurrency, 20);
            assert_eq!(
                shown.explanation,
                "4 large + 16 small \u{b7} Measuring files per second"
            );
        }

        // An I/O retry in the small lane halves that lane only, at once.
        session.observe_at(Instant::now(), [report(true, 0), report(true, 2)]);
        assert_eq!([session.concurrency(0), session.concurrency(1)], [4, 8]);
        session.display(Vec::new(), true);
        let updates = updates.lock().unwrap();
        let shown = updates.last().unwrap();
        assert_eq!(shown.concurrency, 12);
        assert_eq!(
            shown.explanation,
            "4 large + 8 small \u{b7} Reduced concurrency after an I/O retry"
        );
    }

    #[test]
    fn a_custom_limit_or_a_chosen_order_keeps_one_pool() {
        for policy in [
            Policy {
                mode: tuning::Mode::Manual,
                manual_concurrency: 5,
                ..Policy::default()
            },
            Policy {
                order_by: tuning::OrderBy::SizeDesc,
                ..Policy::default()
            },
        ] {
            let source = || policy.clone();
            let destination = unique_destination();
            let mut session =
                Session::new("one-pool-test", "copy", &[], &destination, &source, &|_| {});
            session.begin();
            assert!(!session.two_lanes());
            session.workload(0, 8 << 30, 4, 4 << 20, 0, 0);
            let expected = if policy.mode == tuning::Mode::Manual {
                5
            } else {
                4
            };
            assert_eq!(session.concurrency(0), expected);
            assert!(!session.lane_started(1));
        }
    }

    /// The drive-kind probe must be harmless wherever the tests run; what it
    /// answers depends on the machine and is not asserted.
    #[test]
    fn probing_the_temp_drive_is_harmless_and_unc_paths_are_network() {
        let drives = simplefile_core::drives::list_drives_light().unwrap_or_default();
        let temp = std::env::temp_dir().to_string_lossy().into_owned();
        let first = drive_kind(&temp, &drives);
        // The duplicate checker reads one file at a time where a head travels.
        for (kind, reads) in [
            (DriveKind::Rotational, 1),
            (DriveKind::Optical, 1),
            (DriveKind::Removable, 1),
            (DriveKind::SolidState, 8),
            (DriveKind::Network, 8),
            (DriveKind::Unknown, 4),
        ] {
            assert_eq!(reads_at_once_on(kind), reads, "{kind:?}");
        }
        assert!(duplicate_reads_at_once(r"\\server\share\photos") == 8);
        assert_eq!(drive_kind(&temp, &drives), first, "the answer is stable");
        assert_eq!(
            drive_kind(r"\\server\share\file.bin", &drives),
            DriveKind::Network
        );
        assert_eq!(
            drive_kind(r"\\?\UNC\server\share\file.bin", &drives),
            DriveKind::Network
        );
        assert_eq!(seek_penalty("not a drive"), None);
        assert_eq!(seek_penalty(""), None);
    }
}
