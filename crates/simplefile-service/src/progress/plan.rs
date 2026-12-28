//! Transfer destination planning and preflight sizing.

use super::parallel::ConflictAction;
use super::reporting::check_cancelled;
use crate::transfer_staging::conflict_for_existing_destination;
use simplefile_core::path_conflict::{path_collision_key, paths_refer_to_same_entry};
use simplefile_core::utils::{
    is_network_path, path_with_metadata_no_follow, validate_existing_path_no_resolve,
};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

#[derive(Clone, Debug)]
pub(crate) struct TransferPlan {
    pub(crate) source_path: PathBuf,
    pub(crate) final_dest: PathBuf,
    /// How an existing destination is handled for this item and, for a
    /// directory merged into an existing one, for each of its children.
    pub(crate) conflict: ConflictAction,
    pub(crate) network: bool,
    pub(crate) file_count: u64,
    pub(crate) is_dir: bool,
    pub(crate) is_symlink: bool,
    pub(crate) byte_size: u64,
}

#[derive(Default)]
pub(crate) struct TransferEstimate {
    pub(crate) bytes: u64,
    pub(crate) files: u64,
}

/// `is_network_path` queries the volume for every call; a selection of
/// thousands of items on one drive needs the answer once per drive root.
#[derive(Default)]
pub(crate) struct VolumeKindCache {
    network: HashMap<String, bool>,
}

impl VolumeKindCache {
    pub(crate) fn is_network(&mut self, path: &Path) -> bool {
        let key = volume_key(path);
        if let Some(known) = self.network.get(&key) {
            return *known;
        }
        let value = is_network_path(path);
        self.network.insert(key, value);
        value
    }
}

/// Drive root (`C:`) or UNC share (`\\server\share`) that identifies a volume.
pub(crate) fn volume_key(path: &Path) -> String {
    let raw = path.to_string_lossy().replace('/', "\\");
    let trimmed = raw.trim_start_matches("\\\\?\\");
    let trimmed = trimmed
        .strip_prefix("UNC\\")
        .map_or_else(|| trimmed.to_string(), |rest| format!("\\\\{rest}"));
    if let Some(rest) = trimmed.strip_prefix("\\\\") {
        let parts: Vec<&str> = rest.split('\\').filter(|s| !s.is_empty()).take(2).collect();
        return format!("\\\\{}", parts.join("\\")).to_lowercase();
    }
    let bytes = trimmed.as_bytes();
    if bytes.len() >= 2 && bytes[1] == b':' {
        return trimmed[..2].to_ascii_lowercase();
    }
    trimmed.to_lowercase()
}

/// A rename acts on two directory entries. Inspect the volumes of their
/// parents, not the targets of any links being moved. The actual rename still
/// decides (a mount can change after any check).
pub(crate) fn same_volume(source: &Path, destination: &Path) -> bool {
    same_volume_into(source, destination.parent().unwrap_or(destination))
}

/// Preflight receives the destination directory itself. In particular, a
/// mount at D:\Archive belongs to the mounted volume, not the D:\ root.
pub(crate) fn same_volume_into(source: &Path, destination_folder: &Path) -> bool {
    #[cfg(test)]
    if super::crash::on_separate_volumes(source, destination_folder) {
        return false;
    }
    let source_folder = source.parent().unwrap_or(source);
    if source_folder == destination_folder {
        return true;
    }
    #[cfg(windows)]
    {
        mounted::same(source_folder, destination_folder)
    }
    #[cfg(not(windows))]
    {
        source.components().next() == destination_folder.components().next()
    }
}

#[cfg(windows)]
mod mounted {
    use std::cell::RefCell;
    use std::collections::HashMap;
    use std::os::windows::ffi::OsStrExt;
    use std::path::{Path, PathBuf};
    use std::time::{Duration, Instant};
    use windows_sys::Win32::Storage::FileSystem::{
        GetVolumeNameForVolumeMountPointW, GetVolumePathNameW,
    };

    /// Only rename planning uses this short-lived, per-worker cache. A batch
    /// of siblings incurs one metadata lookup per parent, never one per file.
    pub(super) struct Folders {
        refreshed: Instant,
        known: HashMap<PathBuf, Option<String>>,
    }

    impl Folders {
        pub(super) fn new() -> Self {
            Self {
                refreshed: Instant::now(),
                known: HashMap::new(),
            }
        }

        fn lookup(
            &mut self,
            folder: &Path,
            resolve: impl FnOnce(&Path) -> Option<String>,
        ) -> Option<String> {
            if self.refreshed.elapsed() >= Duration::from_secs(2) || self.known.len() >= 256 {
                self.known.clear();
                self.refreshed = Instant::now();
            }
            if let Some(id) = self.known.get(folder) {
                return id.clone();
            }
            let id = resolve(folder);
            self.known.insert(folder.to_path_buf(), id.clone());
            id
        }

        pub(super) fn same_with(
            &mut self,
            from: &Path,
            into: &Path,
            resolve: impl Fn(&Path) -> Option<String>,
        ) -> bool {
            match (self.lookup(from, &resolve), self.lookup(into, &resolve)) {
                (Some(a), Some(b)) => a == b,
                // Without a positive answer keep the prior behavior only for
                // a shared prefix. An unsupported rename falls back to copy.
                (None, None) => from.components().next() == into.components().next(),
                _ => false,
            }
        }
    }

    thread_local! {
        static FOLDERS: RefCell<Folders> = RefCell::new(Folders::new());
    }

    pub(super) fn same(from: &Path, into: &Path) -> bool {
        FOLDERS.with_borrow_mut(|cache| cache.same_with(from, into, identity))
    }

    fn identity(folder: &Path) -> Option<String> {
        let base = simplefile_core::utils::volume_identity(folder)?;
        // UNC and mapped drives already identify their share. Do not inspect
        // remote folders, enumerate a server, or consult the network provider
        // for every entry. Only a local volume GUID merits a mount lookup.
        if !base.starts_with(r"\\?\volume{") {
            return Some(base);
        }
        // A SUBST drive can refuse the mount query or return the substituted
        // path itself. Retry on the underlying directory in that case.
        volume_at(folder).or_else(|| {
            let real = folder.canonicalize().ok()?;
            let resolved = simplefile_core::utils::volume_identity(&real)?;
            if resolved.starts_with(r"\\?\volume{") {
                volume_at(&real)
            } else {
                Some(resolved)
            }
        })
    }

    fn volume_at(folder: &Path) -> Option<String> {
        let path: Vec<u16> = folder.as_os_str().encode_wide().chain([0]).collect();
        let mut mount = vec![0; path.len().max(260) + 2];
        // SAFETY: terminated input, owned output buffers and lengths in
        // UTF-16 code units. GetVolumePathName returns the deepest mount.
        if unsafe { GetVolumePathNameW(path.as_ptr(), mount.as_mut_ptr(), mount.len() as u32) } == 0
        {
            return None;
        }
        let mut name = [0u16; 64];
        if unsafe {
            GetVolumeNameForVolumeMountPointW(mount.as_ptr(), name.as_mut_ptr(), name.len() as u32)
        } == 0
        {
            return None;
        }
        let end = name.iter().position(|&u| u == 0)?;
        String::from_utf16(&name[..end])
            .ok()
            .map(|id| id.to_ascii_lowercase())
    }
}

pub(super) fn ensure_dir_not_inside_itself(
    source_path: &Path,
    final_dest: &Path,
    cancel: &Arc<AtomicBool>,
) -> Result<(), String> {
    check_cancelled(cancel)?;
    let canonical_source = source_path.canonicalize().map_err(|error| {
        format!(
            "Inspect source directory {}: {error}",
            source_path.display()
        )
    })?;
    // Exact retries can target a parent that has disappeared. Check its nearest
    // existing ancestor before any missing directories are created.
    let mut ancestor = final_dest.parent();
    while let Some(parent) = ancestor {
        check_cancelled(cancel)?;
        match parent.canonicalize() {
            Ok(resolved) => {
                if resolved.starts_with(&canonical_source)
                    || paths_refer_to_same_entry(source_path, final_dest)
                {
                    return Err(
                        "Cannot copy or move a directory into itself or one of its subdirectories"
                            .into(),
                    );
                }
                break;
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                ancestor = parent.parent()
            }
            Err(error) => {
                return Err(format!(
                    "Inspect destination directory {}: {error}",
                    parent.display()
                ))
            }
        }
    }
    Ok(())
}

pub(crate) use sumafile_transfer::paths::unique_destination_path;
use sumafile_transfer::paths::unique_destination_path_checked;

#[cfg(test)]
thread_local! {
    // The planner runs on the calling thread. Tests on other threads are independent.
    pub(super) static VOLUME_PROBES: std::cell::Cell<usize> = const { std::cell::Cell::new(0) };
    pub(super) static SOURCE_PROBES: std::cell::Cell<(usize, usize)> = const { std::cell::Cell::new((0, 0)) };
}

pub(super) fn require_exact_target(item: &super::TransferItem, _pass: &str) -> Result<(), String> {
    let path = Path::new(item.destination.trim());
    let result = require_ordinary_name(path);
    #[cfg(all(windows, feature = "durable-transfers"))]
    if result.is_err()
        && item.action == "create-only"
        && crate::local_copy::owns_ready(_pass, &item.source, path)
    {
        return Ok(());
    }
    result
}

pub(super) fn require_ordinary_name(path: &Path) -> Result<(), String> {
    let Some(name) = path.file_name() else {
        return Ok(());
    };
    // Win32 can address the same file through a trailing dot, whitespace
    // or a named data stream. Directory enumeration already returns its leaf.
    #[cfg(windows)]
    let name = name.to_str().map_or(name, |part| {
        let base = part.split_once(':').map_or(part, |(base, _)| base);
        std::ffi::OsStr::new(base.trim_end_matches(['.', ' ']))
    });
    if sumafile_transfer::paths::is_recovery_name(name) {
        return Err(format!(
            "File name reserved for transfer recovery: {}",
            path.display()
        ));
    }
    Ok(())
}

/// Shared by ordinary and exact-item planning. Later opened-handle checks
/// still use the version actually read by the worker.
pub(super) fn source_details(
    path: &str,
    cancel: &Arc<AtomicBool>,
) -> Result<(PathBuf, fs::Metadata), String> {
    check_cancelled(cancel)?;
    let result = path_with_metadata_no_follow(path);
    #[cfg(test)]
    SOURCE_PROBES.with(|probes| {
        let (count, stop_at) = probes.get();
        probes.set((count + 1, stop_at));
        if count + 1 == stop_at {
            cancel.store(true, std::sync::atomic::Ordering::Relaxed);
        }
    });
    check_cancelled(cancel)?;
    let (source, metadata) = result.map_err(|error| format!("Failed to stat {path}: {error}"))?;
    require_ordinary_name(&source)?;
    Ok((source, metadata))
}

/// Decide where a top-level item goes. Directories merge into an existing
/// destination directory and carry the action down to their children; files
/// resolve against the existing entry here.
pub(crate) fn resolve_destination(
    source_path: &Path,
    source_is_dir: bool,
    dest_dir: &Path,
    conflict_action: &str,
    planned_destinations: &HashSet<String>,
    cancel: &Arc<AtomicBool>,
    cloud_copy: Option<&super::tuning::Policy>,
) -> Result<Option<(PathBuf, ConflictAction)>, String> {
    let action = ConflictAction::parse(conflict_action);
    // A rule ("replace if newer") is planned as Replace is: folders merge,
    // and a file keeps the rule, which it settles when it is copied.
    let planned = action.for_folders();
    let file_name = source_path
        .file_name()
        .ok_or_else(|| "Cannot get file name".to_string())?;
    let final_dest = dest_dir.join(file_name);
    let final_key = path_collision_key(&final_dest);
    let existing = fs::symlink_metadata(&final_dest).ok();
    check_cancelled(cancel)?;
    let planned_conflict = planned_destinations.contains(&final_key);

    if existing.is_none() && !planned_conflict {
        return Ok(Some((final_dest, action)));
    }
    let existing_is_dir = existing
        .as_ref()
        .is_some_and(|meta| meta.file_type().is_dir() && !meta.file_type().is_symlink());

    if planned_conflict {
        return match planned {
            ConflictAction::KeepBoth => Ok(Some((
                unique_destination_path_checked(dest_dir, file_name, planned_destinations, || {
                    check_cancelled(cancel)
                })?,
                action,
            ))),
            ConflictAction::Skip => Ok(None),
            _ => Err(format!(
                "CONFLICT: multiple sources would replace the same destination: {}",
                final_dest.to_string_lossy()
            )),
        };
    }

    if source_is_dir
        && existing_is_dir
        && !matches!(
            planned,
            ConflictAction::KeepBoth | ConflictAction::CreateOnly
        )
    {
        // Merge; each child resolves its own conflict with the same action.
        return Ok(Some((final_dest, action)));
    }
    if source_is_dir != existing_is_dir
        && matches!(planned, ConflictAction::Replace | ConflictAction::Error)
    {
        return Err(format!(
            "CONFLICT: destination exists with a different type: {}",
            final_dest.to_string_lossy()
        ));
    }

    match planned {
        ConflictAction::Skip => Ok(None),
        ConflictAction::Replace
        | ConflictAction::ReplaceOlder
        | ConflictAction::ReplaceDifferent => {
            if paths_refer_to_same_entry(source_path, &final_dest) {
                return Ok(None);
            }
            Ok(Some((final_dest, action)))
        }
        ConflictAction::KeepBoth => Ok(Some((
            unique_destination_path_checked(dest_dir, file_name, planned_destinations, || {
                check_cancelled(cancel)
            })?,
            action,
        ))),
        // Give an existing regular file on a mount to the worker so
        // it can compare contents under the same limits as folder copies.
        ConflictAction::Error
            if !source_is_dir
                && existing.as_ref().is_some_and(fs::Metadata::is_file)
                && cloud_copy.is_some_and(|policy| {
                    super::cloud::matches(policy, source_path, &final_dest)
                })
                && !paths_refer_to_same_entry(source_path, &final_dest) =>
        {
            Ok(Some((final_dest, action)))
        }
        ConflictAction::Error | ConflictAction::CreateOnly => {
            Err(conflict_for_existing_destination(&final_dest))
        }
    }
}

/// A top-level item that cannot be planned: `(source, destination, message)`.
/// A name taken at the destination has a message that starts with
/// `CONFLICT:`; anything else (a bad path, a source that cannot be read, a
/// folder into itself) is a refusal that no conflict action changes.
pub(crate) type PlanFailure = (PathBuf, PathBuf, String);

/// A top-level item the user's conflict action left in place. Reported so a
/// skip never silently vanishes from the outcome, and sized so progress counts
/// the file as already complete at the destination.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct PlanSkip {
    pub(crate) source: PathBuf,
    pub(crate) destination: PathBuf,
    pub(crate) byte_size: u64,
    pub(crate) file_count: u64,
}

/// Plans, resolved destination root, per-item failures, per-item skips.
pub(crate) type PlannedInputs = (Vec<TransferPlan>, PathBuf, Vec<PlanFailure>, Vec<PlanSkip>);

#[cfg(test)]
pub(crate) fn prepare_transfer_inputs(
    sources: Vec<String>,
    destination: String,
    conflict_action: &str,
) -> Result<(Vec<TransferPlan>, PathBuf), String> {
    let mut volumes = VolumeKindCache::default();
    let (plans, dest_path, failures, _skipped) = prepare_transfer_inputs_cached(
        sources,
        destination,
        conflict_action,
        &mut volumes,
        &Arc::default(),
        None,
    )?;
    if let Some((_, _, message)) = failures.into_iter().next() {
        return Err(message);
    }
    Ok((plans, dest_path))
}

/// Plans every source that can be planned; failures are returned per item so
/// the rest of the selection proceeds and the user resolves them individually.
pub(crate) fn prepare_transfer_inputs_cached(
    sources: Vec<String>,
    destination: String,
    conflict_action: &str,
    volumes: &mut VolumeKindCache,
    cancel: &Arc<AtomicBool>,
    cloud_copy: Option<&super::tuning::Policy>,
) -> Result<PlannedInputs, String> {
    if sources.is_empty() {
        return Err("No sources specified".to_string());
    }

    check_cancelled(cancel)?;
    let dest_path = validate_existing_path_no_resolve(&destination)?;
    check_cancelled(cancel)?;
    if !dest_path.is_dir() {
        return Err(format!("Destination is not a directory: {destination}"));
    }

    check_cancelled(cancel)?;
    super::recover_transfer_folder(&dest_path)?;
    check_cancelled(cancel)?;
    let dest_network = volumes.is_network(&dest_path);
    let mut plans = Vec::with_capacity(sources.len());
    let mut planned_destinations = HashSet::new();
    let mut failures = Vec::new();
    let mut skipped = Vec::new();

    for source in sources {
        // A source that cannot be inspected is reported for that item alone;
        // the rest of the selection still transfers.
        let (source_path, meta) = match source_details(&source, cancel) {
            Ok(details) => details,
            Err(message) if message == crate::transfer_reliability::CANCELLED_MESSAGE => {
                return Err(message)
            }
            Err(message) => {
                let fallback = PathBuf::from(source.trim());
                let name = fallback.file_name().unwrap_or_default();
                failures.push((fallback.clone(), dest_path.join(name), message));
                continue;
            }
        };
        let file_type = meta.file_type();
        let is_symlink = file_type.is_symlink();
        let is_dir = file_type.is_dir() && !is_symlink;
        let is_regular_file = file_type.is_file() && !is_symlink;
        let resolved = match resolve_destination(
            &source_path,
            is_dir,
            &dest_path,
            conflict_action,
            &planned_destinations,
            cancel,
            cloud_copy.filter(|_| is_regular_file),
        ) {
            Ok(resolved) => resolved,
            Err(message) if message.starts_with("CONFLICT:") => {
                let name = source_path.file_name().unwrap_or_default();
                failures.push((source_path.clone(), dest_path.join(name), message));
                continue;
            }
            Err(error) => return Err(error),
        };
        let Some((final_dest, conflict)) = resolved else {
            let name = source_path.file_name().unwrap_or_default();
            skipped.push(PlanSkip {
                source: source_path.clone(),
                destination: dest_path.join(name),
                byte_size: if is_regular_file { meta.len() } else { 0 },
                file_count: u64::from(!is_dir),
            });
            continue;
        };

        if is_dir {
            if let Err(message) = ensure_dir_not_inside_itself(&source_path, &final_dest, cancel) {
                failures.push((source_path.clone(), final_dest, message));
                continue;
            }
        }
        check_cancelled(cancel)?;
        let network = dest_network || volumes.is_network(&source_path);
        planned_destinations.insert(path_collision_key(&final_dest));
        plans.push(TransferPlan {
            source_path,
            final_dest,
            conflict,
            network,
            file_count: if is_dir { 0 } else { 1 },
            is_dir,
            is_symlink,
            byte_size: if is_regular_file { meta.len() } else { 0 },
        });
    }

    Ok((plans, dest_path, failures, skipped))
}

/// Sizes were captured while planning; this only sums them (and honours cancel).
pub(crate) fn prime_transfer(
    plans: &mut [TransferPlan],
    cancel: &Arc<AtomicBool>,
) -> Result<TransferEstimate, String> {
    let mut total = TransferEstimate::default();
    for plan in plans {
        check_cancelled(cancel)?;
        total.bytes = total.bytes.saturating_add(plan.byte_size);
        total.files = total.files.saturating_add(plan.file_count);
    }
    Ok(total)
}

#[cfg(all(test, windows))]
mod volume_tests {
    use super::super::fidelity::Substituted;
    use super::same_volume;
    use std::path::Path;

    #[test]
    fn a_plain_and_a_verbatim_path_share_the_volume() {
        assert!(same_volume(Path::new(r"\\?\C:\a"), Path::new(r"C:\a")));
    }

    #[test]
    fn folders_below_a_nested_mount_have_the_mounted_volumes_identity() {
        let mut cache = super::mounted::Folders::new();
        let calls = std::cell::Cell::new(0);
        let lookup = |folder: &Path| {
            calls.set(calls.get() + 1);
            Some(
                if folder.starts_with(r"D:\archive") || folder.starts_with(r"E:\") {
                    "mounted".to_string()
                } else {
                    "host".to_string()
                },
            )
        };
        let local = Path::new(r"D:\download");
        let mount = Path::new(r"D:\archive");
        for _ in 0..9_914 {
            assert!(!cache.same_with(local, mount, lookup));
        }
        assert_eq!(calls.get(), 2);
        assert!(cache.same_with(Path::new(r"E:\data"), mount, lookup));
        assert!(cache.same_with(Path::new(r"D:\archive\deep"), mount, lookup));
        assert!(!cache.same_with(Path::new(r"D:\archive\deep"), local, lookup));
    }

    #[test]
    fn unc_shares_are_compared_without_opening_the_server() {
        let source = Path::new(r"\\fixture.invalid\data\in\a.txt");
        assert!(super::same_volume_into(
            source,
            Path::new(r"\\?\UNC\FIXTURE.INVALID\data\out")
        ));
        assert!(!super::same_volume_into(
            source,
            Path::new(r"\\fixture.invalid\elsewhere")
        ));
    }

    /// A `subst` letter is the folder it was given: a move from it into that
    /// folder's drive is a rename. Its first path component differs, so the
    /// move used to copy every file and delete the source.
    #[test]
    fn a_substituted_drive_is_the_volume_of_its_folder() {
        let folder = std::env::temp_dir();
        let Some(letter) = Substituted::new(&folder) else {
            eprintln!("skipped: no free drive letter for subst");
            return;
        };
        assert!(same_volume(&letter.path("a.txt"), &folder.join("b.txt")));
        assert!(!same_volume(
            &letter.path("a.txt"),
            Path::new(r"\\server\share\b.txt")
        ));
    }
}

#[cfg(test)]
mod batch_tests {
    use super::{prepare_transfer_inputs_cached, PlanSkip, VolumeKindCache};
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_path(name: &str) -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile_service_plan_test_{name}_{nanos}"))
    }

    #[test]
    fn planning_reads_the_link_itself_even_when_its_target_is_missing() {
        let root = unique_temp_path("dangling_source");
        let destination = root.join("out");
        fs::create_dir_all(&destination).unwrap();
        let link = root.join("link.txt");
        let missing = root.join("missing.txt");
        let error = simplefile_core::utils::path_with_metadata_no_follow(missing.to_str().unwrap())
            .unwrap_err();
        assert_eq!(error.kind(), std::io::ErrorKind::NotFound);
        #[cfg(windows)]
        if let Err(error) = std::os::windows::fs::symlink_file(&missing, &link) {
            if error.raw_os_error() == Some(1314) {
                // Creating a symlink needs Developer Mode or the symlink privilege.
                fs::remove_dir_all(&root).unwrap();
                return;
            }
            panic!("create dangling link: {error}");
        }
        #[cfg(unix)]
        std::os::unix::fs::symlink(&missing, &link).unwrap();
        super::SOURCE_PROBES.set((0, 0));
        let (plans, _, failures, _) = prepare_transfer_inputs_cached(
            vec![link.to_string_lossy().into_owned()],
            destination.to_string_lossy().into_owned(),
            "error",
            &mut VolumeKindCache::default(),
            &std::sync::Arc::default(),
            None,
        )
        .unwrap();
        assert!(failures.is_empty());
        assert_eq!(plans[0].source_path, link);
        assert!(plans[0].is_symlink);
        assert_eq!(super::SOURCE_PROBES.replace((0, 0)).0, 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// One source that vanished between selection and transfer is reported
    /// for that item; the rest of the selection still gets planned.
    #[test]
    fn missing_source_is_reported_per_item_not_as_a_batch_failure() {
        let src_dir = unique_temp_path("missing_src");
        let dst_dir = unique_temp_path("missing_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let present = src_dir.join("present.txt");
        let missing = src_dir.join("missing.txt");
        fs::write(&present, b"here").unwrap();

        let mut volumes = VolumeKindCache::default();
        let (plans, _, failures, _) = prepare_transfer_inputs_cached(
            vec![
                missing.to_string_lossy().to_string(),
                present.to_string_lossy().to_string(),
            ],
            dst_dir.to_string_lossy().to_string(),
            "error",
            &mut volumes,
            &std::sync::Arc::default(),
            None,
        )
        .expect("one missing source must not abort the batch");

        assert_eq!(plans.len(), 1);
        assert_eq!(plans[0].source_path, present);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].0, missing);
        assert!(
            !failures[0].2.starts_with("CONFLICT:"),
            "a missing source is an error, not a conflict: {}",
            failures[0].2
        );

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }

    /// A planning-time skip (destination exists, action "skip") is part of the
    /// outcome, not silently dropped.
    #[test]
    fn planning_time_skips_are_reported() {
        let src_dir = unique_temp_path("skip_src");
        let dst_dir = unique_temp_path("skip_dst");
        fs::create_dir_all(&src_dir).unwrap();
        fs::create_dir_all(&dst_dir).unwrap();
        let fresh = src_dir.join("fresh.txt");
        let clash = src_dir.join("clash.txt");
        fs::write(&fresh, b"fresh").unwrap();
        fs::write(&clash, b"source").unwrap();
        fs::write(dst_dir.join("clash.txt"), b"destination").unwrap();

        let mut volumes = VolumeKindCache::default();
        let (plans, _, conflicts, skipped) = prepare_transfer_inputs_cached(
            vec![
                fresh.to_string_lossy().to_string(),
                clash.to_string_lossy().to_string(),
            ],
            dst_dir.to_string_lossy().to_string(),
            "skip",
            &mut volumes,
            &std::sync::Arc::default(),
            None,
        )
        .unwrap();

        assert_eq!(plans.len(), 1);
        assert!(conflicts.is_empty());
        assert_eq!(
            skipped,
            vec![PlanSkip {
                source: clash.clone(),
                destination: dst_dir.join("clash.txt"),
                byte_size: b"source".len() as u64,
                file_count: 1,
            }]
        );

        let _ = fs::remove_dir_all(&src_dir);
        let _ = fs::remove_dir_all(&dst_dir);
    }
}
