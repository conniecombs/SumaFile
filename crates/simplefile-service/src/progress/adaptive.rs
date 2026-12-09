use super::parallel::{ActiveFile, TuningUpdate};
use super::resources::{MemoryBudget, RateGroup, RateLimit};
use super::scan::{Side, Sides};
use super::tuning::{self, Policy};
use std::path::Path;
use std::sync::Arc;
use std::time::{Duration, Instant};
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
fn volume_root(path: &str) -> String {
    let root = normalized_volume_path(path);
    if root.starts_with("\\\\") {
        root.split('\\').take(4).collect::<Vec<_>>().join("\\")
    } else {
        root.chars().take(3).collect::<String>()
    }
}

impl<'a> Session<'a> {
    pub fn new(
        operation_id: &'a str,
        operation: &str,
        sources: &[String],
        destination: &str,
        policy: &'a dyn Fn() -> Policy,
        emit: &'a dyn Fn(TuningUpdate),
    ) -> Self {
        let drives = simplefile_core::drives::list_drives_light().unwrap_or_default();
        let mut cache = std::collections::HashMap::new();
        let mut volume = |path: &str| {
            cache
                .entry(volume_root(path))
                .or_insert_with(|| (endpoint(path, &drives), drive_kind(path, &drives)))
                .clone()
        };
        let (destination, destination_kind) = volume(destination);
        let mut route_kind = destination_kind;
        let mut endpoints = Vec::with_capacity(sources.len());
        for source in sources {
            let (identity, kind) = volume(source);
            endpoints.push(identity);
            route_kind = route_kind.slower(kind);
        }
        endpoints.sort();
        endpoints.dedup();
        let initial = policy();
        let now = Instant::now();
        let scanners = [
            SideTuning::new(&initial, Side::Source, &endpoints.join("|"), now),
            SideTuning::new(&initial, Side::Destination, &destination, now),
        ];
        Self {
            scan: Arc::new(Sides::new((
                scanners[0].tuner.folders(),
                scanners[1].tuner.folders(),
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
            endpoints: format!("{operation}:{}", endpoints.join("|")),
            destination,
            policy_at: now,
            displayed_at: now,
            paused_at: None,
        }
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
            .map(|side| side.tuner.most())
            .sum::<usize>()
            .clamp(1, sumafile_transfer::policy::SCANNERS_AT_MOST)
    }

    /// A scheduler run starts. Whether small and large files get a lane each
    /// is fixed here for the run, like the queue order.
    pub fn begin(&mut self) {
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
        self.lanes.concurrency(lane)
    }

    /// Files the whole job may run at once, whatever the lanes plan.
    pub fn total_limit(&self) -> usize {
        self.lanes.total_limit()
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
        self.save_lane(lane);
        // The small lane of a two-lane run counts files per second; every
        // other lane reads bytes per second.
        let controller = self.lanes.controller_for(
            lane,
            (self.policy)(),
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
            let policy = (self.policy)();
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
        for (side, scan) in self
            .scanners
            .iter_mut()
            .zip([&self.scan.source, &self.scan.destination])
        {
            let report = scan.report(&mut side.retries_told);
            scan.permits.resize(side.tuner.observe(now, report));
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
            concurrency: self.lanes.planned(),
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
            self.limiter
                .explanation()
                .unwrap_or_else(|| self.lanes.explanation()),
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
            || self.routes[lane].is_empty()
            || self.policy().bandwidth_mib != 0
        {
            return;
        }
        if let Some(concurrency) = self.lanes.controller(lane).learned_concurrency() {
            if let Err(error) = tuning::remember(&self.routes[lane], concurrency) {
                log::warn!("Could not save transfer tuning: {error}");
            }
        }
    }

    pub fn save(&self) {
        for lane in Lane::ALL {
            self.save_lane(lane.index());
        }
        // What each side measured best, for the next task on its drive.
        // Not from Custom, and not what only errors forced: the tuner
        // offers neither.
        for side in &self.scanners {
            if let Some(folders) = side.tuner.learned() {
                if let Err(error) = tuning::remember_scan(&side.key, folders) {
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
    let mut drives = simplefile_core::drives::list_drives_light().unwrap_or_default();
    with_shares(
        &mut drives,
        paths,
        &simplefile_core::drives::network_letter_leads_to,
    );
    transfer_drives_among(paths, &drives)
}

/// Fills in where the network letters lead that `paths` are on. The light
/// drive list leaves it out, and without it a mapped letter and the path of
/// its share would be two drives to the queue.
fn with_shares(
    drives: &mut [simplefile_core::models::DriveInfo],
    paths: &[String],
    leads_to: &dyn Fn(&str) -> Option<String>,
) {
    let on: Vec<String> = paths
        .iter()
        .map(|path| normalized_volume_path(path))
        .collect();
    for drive in drives
        .iter_mut()
        .filter(|drive| drive.drive_type == "Network" && drive.remote_path.is_none())
    {
        let letter = drive.path.to_lowercase();
        if on.iter().any(|path| path.starts_with(&letter)) {
            drive.remote_path = leads_to(&drive.path);
        }
    }
}

fn transfer_drives_among(
    paths: &[String],
    drives: &[simplefile_core::models::DriveInfo],
) -> Vec<TransferDrive> {
    let mut touched: Vec<TransferDrive> = Vec::new();
    // A selection of thousands of files is on a handful of drives: a drive
    // is asked about once, not once for each file on it.
    let mut seen = std::collections::HashSet::new();
    for path in paths {
        if !seen.insert(volume_root(path)) {
            continue;
        }
        let id = drive_id(&endpoint(path, drives));
        if id.is_empty() || touched.iter().any(|drive| drive.id == id) {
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
            kind: kind_word(drive_kind(path, drives)),
            name,
        });
    }
    touched
}

/// What the queue tells a drive by. A share is told by its server and its
/// name, however the path that reached it was written: `\\NAS\Media\Deep\`,
/// which a letter can be mapped to, is the drive of `\\nas\media\b`.
fn drive_id(endpoint: &str) -> String {
    let endpoint = endpoint.to_lowercase();
    if !endpoint.starts_with(r"\\") {
        return endpoint.trim_matches('\\').to_string();
    }
    endpoint
        .split('\\')
        .filter(|part| !part.is_empty())
        .take(2)
        .collect::<Vec<_>>()
        .join("\\")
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

fn endpoint(path: &str, drives: &[simplefile_core::models::DriveInfo]) -> String {
    let normalized = normalized_volume_path(path);
    if normalized.starts_with("\\\\") {
        return normalized
            .split('\\')
            .filter(|s| !s.is_empty())
            .take(2)
            .collect::<Vec<_>>()
            .join("\\");
    }
    if let Some(drive) = drives
        .iter()
        .find(|d| normalized.starts_with(&d.path.to_lowercase()))
    {
        if let Some(remote) = &drive.remote_path {
            return remote.to_lowercase();
        }
        let serial = volume_serial(Path::new(&drive.path));
        return format!("{}:{}:{serial}", drive.path.to_lowercase(), drive.name);
    }
    // Unknown virtual mounts are kept separate rather than classified as SSDs.
    Path::new(path)
        .components()
        .next()
        .map(|p| p.as_os_str().to_string_lossy().into_owned())
        .unwrap_or_default()
}

#[cfg(windows)]
fn volume_serial(path: &Path) -> u32 {
    use std::os::windows::ffi::OsStrExt;
    let wide: Vec<_> = path.as_os_str().encode_wide().chain(Some(0)).collect();
    let mut serial = 0;
    unsafe {
        windows_sys::Win32::Storage::FileSystem::GetVolumeInformationW(
            wide.as_ptr(),
            std::ptr::null_mut(),
            0,
            &mut serial,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            0,
        );
    }
    serial
}

#[cfg(not(windows))]
fn volume_serial(_: &Path) -> u32 {
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use simplefile_core::models::DriveInfo;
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

    fn drive(path: &str, kind: &str, name: &str, remote: Option<&str>) -> DriveInfo {
        DriveInfo {
            name: name.into(),
            path: path.into(),
            drive_type: kind.into(),
            file_system: None,
            total_space: 0,
            free_space: 0,
            remote_path: remote.map(str::to_string),
            drive_status: "available".into(),
            status_detail: None,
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
        let drives = [
            drive(r"E:\", "Removable", "STICK", None),
            drive(r"F:\", "CD-ROM", "", None),
            drive(r"Z:\", "Network", "media", Some(r"\\nas\media")),
        ];
        let paths: Vec<String> = [
            r"E:\Photos\2025",
            r"e:\Photos\2024\a.jpg",
            r"\\?\E:\Music",
            r"F:\disc",
            r"Z:\Films",
            r"\\NAS\media\Series",
            r"\\other\share\x",
        ]
        .iter()
        .map(|path| path.to_string())
        .collect();

        let touched = transfer_drives_among(&paths, &drives);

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
        let reversed: Vec<String> = paths.iter().rev().cloned().collect();
        let again: std::collections::HashSet<String> = transfer_drives_among(&reversed, &drives)
            .into_iter()
            .map(|drive| drive.id)
            .collect();
        assert_eq!(again, ids.iter().map(|id| id.to_string()).collect());

        // A letter mapped to a folder inside a share is that share's drive.
        let mapped_deep = [drive(r"Y:\", "Network", "deep", Some(r"\\NAS\Media\Deep\"))];
        let both = [r"Y:\a".to_string(), r"\\nas\media\b".to_string()];
        assert_eq!(transfer_drives_among(&both, &mapped_deep).len(), 1);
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

    /// The drive list the queue is answered from leaves out where a network
    /// letter leads, because asking for every letter can wait for the
    /// network. The letters a transfer touches are asked, and only those: a
    /// mapped letter and the path of its share are then one drive.
    #[test]
    fn a_network_letter_a_transfer_touches_is_asked_where_it_leads() {
        let mut drives = vec![
            drive(r"C:\", "Fixed", "System", None),
            drive(r"Y:\", "Network", "", None),
            drive(r"Z:\", "Network", "", None),
        ];
        let paths = [
            r"z:\Films\a.mkv".to_string(),
            r"\\NAS\media\Series".to_string(),
        ];
        let asked = std::cell::RefCell::new(Vec::new());

        with_shares(&mut drives, &paths, &|letter| {
            asked.borrow_mut().push(letter.to_string());
            (letter == r"Z:\").then(|| r"\\nas\media".to_string())
        });

        assert_eq!(
            *asked.borrow(),
            [r"Z:\"],
            "a letter the transfer does not touch was asked"
        );
        assert_eq!(drives[2].remote_path.as_deref(), Some(r"\\nas\media"));
        let touched = transfer_drives_among(&paths, &drives);
        assert_eq!(touched.len(), 1, "{touched:?}");
        assert_eq!(
            (touched[0].name.as_str(), touched[0].kind),
            (r"Z:\", "network")
        );
    }

    /// A selection of thousands of files is on a handful of drives: each
    /// drive is named once, and asked about once.
    #[test]
    fn many_paths_on_one_drive_are_one_drive() {
        let drives = [drive(r"E:\", "Removable", "STICK", None)];
        let paths: Vec<String> = (0..5_000).map(|n| format!(r"E:\Photos\{n}.jpg")).collect();

        let touched = transfer_drives_among(&paths, &drives);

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
        let nowhere = transfer_drives_among(&[r"Q:\x".to_string()], &[]);
        assert_eq!(nowhere.len(), 1);
        assert_eq!(nowhere[0].kind, "unknown");
        assert_eq!(nowhere[0].name, r"Q:\");
        assert!(transfer_drives_among(&[String::new()], &[]).is_empty());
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
