//! A scoped service session for staged copies, replacements and file moves.
//! The engine and the isolated service adapter share one implementation.
//! An ordinary service session cannot enter this mode through IPC.
mod admission;
mod catalog;
mod conflict;
mod folder;
#[cfg(feature = "engine")]
pub(crate) mod handoff;
mod history;
mod live;
mod membership;
mod migration;
mod move_file;
mod replacement;
mod retention;
mod review;
mod scope;
mod store;
mod transaction;
mod verified_move;
pub(crate) use catalog::Waiter;
pub(crate) use conflict::{inspect_conflict, resolve_conflict, ConflictRequest, ResolveConflict};
pub(crate) use folder::{submit_folder, SubmitFolder};
pub(crate) use history::{apply_history, history_status, HistoryCommand, HistoryRequest};
pub(crate) use live::{
    cancel, pause_state, progress, set_pause, CancelRequest, ProgressRequest, SetPause,
};
pub(crate) use move_file::{submit_move, SubmitMove};
pub(crate) use replacement::{owns_ready, submit_replace, SubmitReplace};
pub(crate) use review::{preserve, reviews, ReviewCommand, ReviewRequest};
use scope::validate_scope;

use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};
use sumafile_transfer::{staging, volume};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_SHARE_READ, FILE_SHARE_WRITE,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Submit {
    operation_id: String,
    source: String,
    destination: String,
}

#[derive(Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Lookup {
    operation_id: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct WaitRequest {
    epoch: String,
    after_sequence: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct PageRequest {
    epoch: String,
    after_sequence: i64,
    through_sequence: i64,
    limit: i64,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyChange {
    sequence: i64,
    operation_id: String,
    state: String,
    receipt: Option<LocalCopyReceipt>,
}

#[derive(Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyPage {
    epoch: String,
    high_water: i64,
    next_sequence: i64,
    has_more: bool,
    entries: Vec<LocalCopyChange>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    active_operations: Option<Vec<String>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct SetAdmission {
    epoch: String,
    command_id: String,
    expected_version: i64,
    frozen: bool,
}

#[derive(Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyAdmission {
    epoch: String,
    version: i64,
    frozen: bool,
    drained: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    capacity_block: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Acknowledge {
    operation_id: String,
    receipt_id: String,
    intent_digest: String,
    sequence: i64,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopyReceipt {
    operation_id: String,
    attempt_id: String,
    receipt_id: String,
    intent_digest: String,
    sequence: i64,
    source_revision: String,
    undo_eligible: bool,
    reason: String,
    status: String,
    source: String,
    destination: String,
    revision: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct LocalCopySnapshot {
    operation_id: String,
    epoch: String,
    high_water: i64,
    state: String,
    receipt_count: u8,
    receipt: Option<LocalCopyReceipt>,
    acknowledged: bool,
}

struct Fixture {
    // One process owns the fixture profile, even across different queue GUIDs.
    _owner: File,
    profile: PathBuf,
    binding: String,
    shared: Option<catalog::Shared>,
    epoch: String,
    stop: Option<String>,
    stop_id: Option<String>,
    executing: Mutex<HashMap<String, Arc<Mutex<Execution>>>>,
    // Keep the selected directory entries from being renamed during this session.
    _directories: Vec<File>,
}

// The transfer worker needs the existing claimed ticket at the publication
// boundary. The lock is never held across the transfer or a transport wait.
struct Execution {
    operation_id: String,
    source: File,
    source_revision: String,
    worker: Arc<live::Worker>,
    job: store::Job,
    conflict: Option<store::PinnedConflict>,
    staged: Option<staging::FileIdentity>,
    published: Option<String>,
}

static FIXTURE: OnceLock<Fixture> = OnceLock::new();

// A fixture-enabled binary can only be used by the isolated pilot, even
// when Cargo features have been unified by an all-features workspace build.
pub(crate) const BACKGROUND: bool =
    cfg!(all(feature = "engine", not(feature = "local-copy-pilot")));

pub fn active() -> bool {
    FIXTURE.get().is_some()
}

fn directory(path: &Path) -> Result<File, String> {
    let handle = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot open the fixture directory: {e}"))?;
    let meta = handle.metadata().map_err(|e| e.to_string())?;
    if !meta.is_dir() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err("Expected a plain fixture directory".into());
    }
    Ok(handle)
}

fn open_profile() -> Result<(PathBuf, Vec<File>, File), String> {
    let profile = PathBuf::from(
        std::env::var_os("SIMPLEFILE_APP_DATA_DIR").ok_or("Missing isolated profile")?,
    );
    let root = profile.parent().ok_or("Missing transfer root")?;
    let drive = profile.ancestors().last().ok_or("Missing transfer drive")?;
    let wide: Vec<_> = drive.to_string_lossy().encode_utf16().chain([0]).collect();
    if !profile.is_absolute()
        || !matches!(profile.components().next(), Some(std::path::Component::Prefix(p))
            if matches!(p.kind(), std::path::Prefix::Disk(_)))
        || profile.file_name() != Some("profile".as_ref())
        || BACKGROUND != scope::background(root)
        || !volume::is_local_fixed_volume(&profile)
        || volume::windows_volume_file_system(&wide).as_deref() != Some("NTFS")
        || std::env::var_os("SIMPLEFILE_METADATA_DB").as_deref()
            != Some(profile.join("metadata.db").as_os_str())
    {
        return Err("The transfer engine requires a dedicated fixed NTFS profile".into());
    }
    let mut directories = Vec::new();
    for path in root.ancestors().filter(|p| *p != drive) {
        directories.push(directory(path)?);
    }
    directories.push(directory(&profile)?);
    directories.push(directory(&profile.join("transfer-queue"))?);
    if !BACKGROUND {
        directories.push(directory(&root.join("input"))?);
        directories.push(directory(&root.join("output"))?);
    }
    // The client created this binding before it wrote the proposal. Never
    // initialize or repair it on launch, including after an interrupted copy.
    let owner = OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(profile.join("local-copy.owner"))
        .map_err(|e| format!("Cannot claim local copy profile: {e}"))?;
    migration::ordinary(&owner)?;
    Ok((profile, directories, owner))
}

pub fn configure() -> Result<(), String> {
    if !cfg!(feature = "local-copy-pilot") {
        return Err("The service fixture is disabled".into());
    }
    let operation_id = std::env::var_os("SUMAFILE_COPY_PILOT_ID").ok_or("Missing copy ID")?;
    let operation_id = operation_id.into_string().map_err(|_| "Invalid copy ID")?;
    let (profile, directories, mut owner) = open_profile()?;
    migration::prepare(&profile, &mut owner, &operation_id)?;
    let meta = owner.metadata().map_err(|e| e.to_string())?;
    let shared = operation_id == "shared-v1";
    let mut bound = [0; 32];
    let bound = &mut bound[..if shared { 9 } else { 32 }];
    if !meta.is_file()
        || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
        || meta.len() != bound.len() as u64
        || owner.read_exact(bound).is_err()
        || operation_id.as_bytes() != bound
    {
        return Err("Mismatched local copy profile".into());
    }
    let shared = shared
        .then(|| catalog::Shared::open(&profile))
        .transpose()?;
    register(
        profile,
        directories,
        owner,
        shared,
        operation_id,
        std::env::var("SUMAFILE_COPY_PILOT_CUT").ok(),
        std::env::var("SUMAFILE_COPY_PILOT_CUT_ID").ok(),
    )
}

fn register(
    profile: PathBuf,
    directories: Vec<File>,
    owner: File,
    shared: Option<catalog::Shared>,
    binding: String,
    stop: Option<String>,
    stop_id: Option<String>,
) -> Result<(), String> {
    simplefile_core::settings_store::disable_desktop_metadata();
    let pass = crate::progress::generate_transfer_operation_id();
    let started = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(|e| e.to_string())?;
    let fixture = Fixture {
        _owner: owner,
        shared,
        profile,
        binding,
        epoch: format!("{pass}_{}", started.as_nanos()),
        stop,
        stop_id,
        executing: Mutex::new(HashMap::new()),
        _directories: directories,
    };
    FIXTURE
        .set(fixture)
        .map_err(|_| "Copy fixture already set".into())
}

// The parent observes successful promotions over redirected stdout even if
// this process exits before the queue can record a receipt.
fn boundary(fixture: &Fixture, id: &str, point: &str) {
    if !cfg!(feature = "local-copy-pilot") {
        return;
    }
    if std::env::var_os("SUMAFILE_COPY_TEST_TRACE").is_some() {
        let mut output = std::io::stdout().lock();
        let _ = writeln!(output, "{id} {point}");
        let _ = output.flush();
    }
    if fixture.stop.as_deref() == Some(point)
        && fixture.stop_id.as_deref().is_none_or(|want| want == id)
    {
        std::process::exit(86);
    }
}

// Startup precedes registration, so there is no operation fixture yet.
// Like the operation boundaries this is inert in a production engine.
fn startup_boundary(point: &str) {
    if cfg!(feature = "local-copy-pilot")
        && std::env::var("SUMAFILE_COPY_PILOT_CUT").as_deref() == Ok(point)
        && std::env::var_os("SUMAFILE_COPY_PILOT_CUT_ID").is_none()
    {
        eprintln!("Stopped at pilot startup boundary: {point}");
        std::process::exit(86);
    }
}

impl Fixture {
    fn execution(&self, pass: &str) -> Result<Arc<Mutex<Execution>>, String> {
        self.executing
            .lock()
            .map_err(|_| "Copy registry failed")?
            .get(pass)
            .cloned()
            .ok_or_else(|| "No claimed copy".into())
    }
}

// Only look up a job when the fault-injection harness selected this cut.
// A normal sparse transfer must not lock the registry for each block.
pub(crate) fn sparse_boundary(pass: &str, point: &str) {
    let Some(fixture) = FIXTURE.get().filter(|f| f.stop.as_deref() == Some(point)) else {
        return;
    };
    if let Ok(claim) = fixture.execution(pass) {
        if let Ok(copy) = claim.lock() {
            boundary(fixture, &copy.operation_id, point);
        }
    }
}

pub(crate) fn before_promotion(
    pass: &str,
    path: &Path,
    handle: Option<&File>,
) -> Result<(), String> {
    let Some(fixture) = FIXTURE.get() else {
        return Ok(());
    };
    let handle = handle.ok_or("Missing staging handle")?;
    let id = staging::file_id_from_handle(handle).ok_or("Unknown staging file")?;
    let revision = staging::published_revision(handle).ok_or("Unknown staging revision")?;
    let (operation_id, worker) = {
        let claim = fixture.execution(pass)?;
        let mut copy = claim.lock().map_err(|_| "Copy worker failed")?;
        if let Some(shared) = &fixture.shared {
            if copy.job.replacing() {
                shared.admission.bind_stage(&copy.operation_id, id, true)?;
            } else {
                shared.admission.bind_publication(&copy.operation_id, id)?;
            }
        }
        copy.job
            .record_stage(path, &format!("{:x}.{:x}", id.0, id.1))?;
        copy.staged = Some(id);
        (copy.operation_id.clone(), copy.worker.clone())
    };
    // Preserve staging evidence and release the execution lock before parking.
    if !worker.checkpoint(true)? {
        return Err("Copy cancelled before publication".into());
    }
    boundary(fixture, &operation_id, "before-promotion");
    // Optimistic preflight cannot decide create-only safety. At this test
    // barrier a second process can claim the final name before the rename.
    hold_for_test(
        fixture,
        &operation_id,
        "hold-before-promotion",
        "promotion.ready",
    )?;
    // The staging file now occupies the destination folder. Verify the
    // selected identities again after any pause, immediately before rename.
    let claim = fixture.execution(pass)?;
    let copy = claim.lock().map_err(|_| "Copy worker failed")?;
    copy.job.require_publication()?;
    copy.job.revalidate_selection()?;
    if let Some(conflict) = &copy.conflict {
        copy.job
            .recheck_conflict(&copy.source, &copy.source_revision, conflict)?;
    }
    if staging::published_revision(handle).as_ref() != Some(&revision)
        || staging::published_revision(&copy.source).as_ref() != Some(&copy.source_revision)
    {
        return Err("The copy source or verified staging file changed".into());
    }
    scope::check_fidelity(&copy.source, handle)
}

fn hold_for_test(
    fixture: &Fixture,
    operation_id: &str,
    point: &str,
    name: &str,
) -> Result<(), String> {
    if cfg!(feature = "local-copy-pilot")
        && fixture.stop.as_deref() == Some(point)
        && fixture
            .stop_id
            .as_deref()
            .is_none_or(|want| want == operation_id)
    {
        let marker = fixture.profile.join(name);
        // crash-point: This is the test barrier itself, never a transfer file.
        drop(File::create_new(&marker).map_err(|e| e.to_string())?);
        let start = std::time::Instant::now();
        while marker.try_exists().map_err(|e| e.to_string())? {
            if start.elapsed() >= std::time::Duration::from_secs(15) {
                return Err("Timed out at copy test barrier".into());
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }
    Ok(())
}

pub(crate) fn after_promotion(pass: &str, handle: Option<&File>) {
    let Some(fixture) = FIXTURE.get() else {
        return;
    };
    if let Ok(claim) = fixture.execution(pass) {
        if let Ok(mut copy) = claim.lock() {
            boundary(fixture, &copy.operation_id, "after-promotion");
            let Some(file) = handle else { return };
            if copy.staged.is_some() && copy.staged == staging::file_id_from_handle(file) {
                copy.published = staging::published_revision(file);
            }
        }
    }
}

fn session(operation_id: &str) -> Result<&'static Fixture, String> {
    FIXTURE
        .get()
        .filter(|f| f.shared.is_some() || f.binding == operation_id)
        .ok_or_else(|| "Unexpected copy ticket".into())
}

fn claim(operation_id: &str) -> Result<(&'static Fixture, store::Job), String> {
    let fixture = session(operation_id)?;
    let mut job = store::Job::claim(&fixture.profile, operation_id)?;
    if let Some(shared) = &fixture.shared {
        job.attach(shared)?;
    }
    Ok((fixture, job))
}

fn shared_session() -> Result<(&'static catalog::Shared, &'static str), String> {
    let fixture = FIXTURE.get().ok_or("Missing copy profile")?;
    Ok((
        fixture
            .shared
            .as_ref()
            .ok_or("A shared copy profile is required")?,
        &fixture.epoch,
    ))
}

pub(crate) fn page(request: PageRequest) -> Result<LocalCopyPage, String> {
    let (shared, epoch) = shared_session()?;
    shared.page(epoch, request)
}

pub(crate) fn subscribe(request: WaitRequest) -> Result<Waiter, String> {
    let (shared, epoch) = shared_session()?;
    if request.epoch != epoch {
        return Err("Stale service epoch".into());
    }
    shared.subscribe(request.after_sequence)
}

pub(crate) fn admission_state() -> Result<LocalCopyAdmission, String> {
    let (shared, epoch) = shared_session()?;
    shared.control(epoch, None)
}

pub(crate) fn set_admission(request: SetAdmission) -> Result<LocalCopyAdmission, String> {
    let (shared, epoch) = shared_session()?;
    shared.control(epoch, Some(request))
}

pub(crate) fn snapshot(request: Lookup) -> Result<LocalCopySnapshot, String> {
    let fixture = session(&request.operation_id)?;
    if let Some(shared) = &fixture.shared {
        return store::Job::snapshot_shared(
            &fixture.profile,
            &request.operation_id,
            &fixture.epoch,
            shared,
        );
    }
    store::Job::snapshot(&fixture.profile, &request.operation_id, &fixture.epoch)
}

pub(crate) fn lookup(request: Lookup) -> Result<LocalCopyReceipt, String> {
    let (_, mut job) = claim(&request.operation_id)?;
    job.recover()?
        .ok_or_else(|| "Copy has not been accepted".into())
}

pub(crate) fn acknowledge(request: Acknowledge) -> Result<bool, String> {
    let fixture = session(&request.operation_id)?;
    store::Job::acknowledge_ticket(&fixture.profile, fixture.shared.as_ref(), &request)?;
    boundary(fixture, &request.operation_id, "after-ack");
    Ok(true)
}

fn open_input(path: &str) -> Result<File, String> {
    // A read-only sharing mode pins the accepted source against writes and
    // replacement until the worker has settled and committed its outcome.
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot hold the copy source: {e}"))?;
    let meta = file.metadata().map_err(|e| e.to_string())?;
    if !meta.is_file() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err("Expected an ordinary local file".into());
    }
    if simplefile_core::file_ops::has_alternate_streams(&file).map_err(|e| e.to_string())? {
        return Err("The copy pilot does not accept alternate data streams".into());
    }
    Ok(file)
}

pub(crate) fn submit(request: Submit) -> Result<LocalCopyReceipt, String> {
    let (fixture, job) = claim(&request.operation_id)?;
    job.matches(&request.source, &request.destination)?;
    run_copy(fixture, &request, job)
}

fn run_copy(
    fixture: &'static Fixture,
    request: &Submit,
    mut job: store::Job,
) -> Result<LocalCopyReceipt, String> {
    if let Some(receipt) = job.recover()? {
        return Ok(receipt);
    }
    let id = &request.operation_id;
    let existing = job.keep_both().then(|| job.existing_path()).transpose()?;
    let verified = job.verified_move().then(|| {
        verified_move::Paths::new(
            &fixture.profile,
            id,
            Path::new(&request.source),
            Path::new(&request.destination),
        )
    });
    let mut reads = Vec::new();
    if verified.is_none() {
        reads.push(Path::new(&request.source));
    }
    if let Some(original) = existing.as_deref() {
        reads.push(original);
    }
    let replacement = job
        .replacing()
        .then(|| replacement::Paths::new(fixture, request));
    let mut writes = vec![Path::new(&request.destination)];
    if let Some(paths) = &verified {
        writes.insert(0, Path::new(&request.source));
        writes.extend([paths.retained.as_path(), paths.undo.as_path()]);
    }
    if let Some(names) = &replacement {
        writes.extend([names.ready.as_path(), names.original.as_path()]);
    }
    let reservation = fixture
        .shared
        .as_ref()
        .map(|shared| shared.admission.try_reserve(id, &reads, &writes))
        .transpose()?;
    if let Some(reservation) = &reservation {
        job.check_parents(reservation)?;
    } else if job.nested() {
        return Err("Nested copies require shared admission".into());
    }
    let source = open_input(&request.source)?;
    let stamp = staging::published_revision(&source).ok_or("Cannot identify the copy source")?;
    let worker = Arc::new(live::Worker::new(
        source.metadata().map_err(|e| e.to_string())?.len(),
    ));
    boundary(fixture, id, "before-acceptance");
    let conflict = if verified.is_some() {
        job.accept_verified_move(
            &source,
            &stamp,
            reservation
                .as_ref()
                .ok_or("Missing verified move reservation")?,
        )?;
        None
    } else if replacement.is_some() {
        let held = reservation
            .as_ref()
            .ok_or("Missing replacement reservation")?;
        Some(job.accept_replace(&source, &stamp, held)?)
    } else if existing.is_some() {
        let held = reservation
            .as_ref()
            .ok_or("Missing Keep both reservation")?;
        Some(job.accept_keep_both(&source, &stamp, held)?)
    } else {
        job.accept(&stamp)?;
        None
    };
    let _live = fixture
        .shared
        .as_ref()
        .map(|shared| shared.live.start(id, worker.clone()))
        .transpose()?;
    boundary(fixture, id, "after-acceptance");
    hold_for_test(fixture, id, "hold-after-acceptance", "acceptance.ready")?;
    if !worker.checkpoint(false)? {
        return job.finish("failed", "cancelledBeforeStart", None);
    }
    let target = match &replacement {
        Some(paths) => paths.ready.to_str().ok_or("Invalid replacement path")?,
        None => &request.destination,
    };
    match fs::symlink_metadata(target) {
        Ok(_) if replacement.is_some() => {
            return job.finish("needsReview", "ownershipUncertain", None)
        }
        Ok(_) => return job.finish("failed", "destinationExists", None),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(_) => return job.finish("needsReview", "inspectionFailed", None),
    }
    let folder = Path::new(&request.destination)
        .parent()
        .ok_or("Missing output folder")?;
    let folder = folder.to_str().ok_or("Invalid output path")?.to_owned();
    let pass = crate::progress::generate_transfer_operation_id();
    let execution = Arc::new(Mutex::new(Execution {
        operation_id: id.clone(),
        source,
        source_revision: stamp,
        worker: worker.clone(),
        job,
        conflict,
        staged: None,
        published: None,
    }));
    fixture
        .executing
        .lock()
        .map_err(|_| "Copy registry failed")?
        .insert(pass.clone(), execution.clone());
    let report = |bytes| worker.report(bytes);
    let result = if existing.is_some() || replacement.is_some() {
        crate::progress::copy_staged_alternate(
            request.source.clone(),
            target.to_owned(),
            folder,
            pass.clone(),
            worker.cancelled.clone(),
            &report,
        )
    } else {
        crate::progress::copy_staged_file(
            request.source.clone(),
            folder,
            pass.clone(),
            worker.cancelled.clone(),
            &report,
        )
    };
    fixture
        .executing
        .lock()
        .map_err(|_| "Copy registry failed")?
        .remove(&pass);
    // The worker has returned and the pass is no longer discoverable. A
    // verified move must release its read handle before upgrading to DELETE.
    let mut execution = Arc::try_unwrap(execution)
        .map_err(|_| "Copy worker still active")?
        .into_inner()
        .map_err(|_| "Copy worker failed")?;
    // Only the existing worker's owned publication stamp can confer Undo.
    // Recovery never manufactures this stamp by reopening a target by name.
    let receipt = match result.as_deref() {
        Ok([item])
            if item.source == request.source
                && item.destination == target
                && !item.streams_omitted
                && item.changes.is_none()
                && item.revision == execution.published
                && item.revision.as_ref().is_some_and(|r| !r.is_empty()) =>
        {
            if let Some(paths) = verified {
                verified_move::finish(fixture, request, execution, paths)?
            } else if let Some(paths) = replacement {
                replacement::publish(fixture, &mut execution, paths)?
            } else {
                execution
                    .job
                    .finish("completed", "published", item.revision.clone())?
            }
        }
        _ => execution
            .job
            .finish("needsReview", "ownershipUncertain", None)?,
    };
    boundary(fixture, id, "after-receipt");
    Ok(receipt)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_copy_goldens_match_both_sides_of_the_wire() {
        let pages: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-page.json"
        ))
        .unwrap();
        let controls: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-admission.json"
        ))
        .unwrap();
        for key in ["active", "first", "last", "empty"] {
            let expected = &pages[key]["result"];
            let page: LocalCopyPage = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(
                page.active_operations.is_some(),
                matches!(key, "first" | "active")
            );
            assert_eq!(serde_json::to_value(page).unwrap(), *expected);
        }
        for key in ["open", "freezing", "drained", "catalogFull", "pendingFull"] {
            let expected = &controls[key]["result"];
            let state: LocalCopyAdmission = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(
                state.capacity_block.as_deref(),
                matches!(key, "catalogFull" | "pendingFull").then_some(key)
            );
            assert_eq!(serde_json::to_value(state).unwrap(), *expected);
        }
        let _: WaitRequest = serde_json::from_value(pages["wait"]["params"].clone()).unwrap();
        let _: PageRequest = serde_json::from_value(pages["request"]["params"].clone()).unwrap();
        let _: SetAdmission = serde_json::from_value(controls["set"]["params"].clone()).unwrap();
    }

    #[test]
    fn snapshot_includes_the_complete_receipt_or_explicit_null() {
        let examples: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-snapshot.json"
        ))
        .unwrap();
        for (sequence, key) in ["proposed", "accepted", "terminal", "projected"]
            .iter()
            .enumerate()
        {
            let expected = &examples[*key]["result"];
            let snapshot: LocalCopySnapshot = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(snapshot.high_water, sequence as i64);
            assert_eq!(snapshot.receipt.is_some(), sequence >= 2);
            assert_eq!(serde_json::to_value(snapshot).unwrap(), *expected);
        }
    }

    #[test]
    fn receipt_wire_format_matches_the_client_golden() {
        let examples: serde_json::Value = serde_json::from_str(include_str!(
            "../../../../ipc/schema/v1/goldens/local-copy-receipt.json"
        ))
        .unwrap();
        for status in ["completed", "needsReview", "failed", "cancelledBeforeStart"] {
            let mut expected = examples[status]["result"].clone();
            let receipt: LocalCopyReceipt = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(
                receipt.status,
                if status == "cancelledBeforeStart" {
                    "failed"
                } else {
                    status
                }
            );
            if expected.get("revision").is_none() {
                expected["revision"] = serde_json::Value::Null;
            }
            assert_eq!(serde_json::to_value(receipt).unwrap(), expected);
        }
    }
}
