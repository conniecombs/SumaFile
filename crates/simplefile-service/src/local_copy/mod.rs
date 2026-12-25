//! A scoped service session for one disposable, staged, create-only copy.
//! Only the pilot build understands the launch options. An ordinary session
//! cannot enter this mode through IPC.
mod store;

use serde::{Deserialize, Serialize};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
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

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Lookup {
    operation_id: String,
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
    operation_id: String,
    pass: String,
    epoch: String,
    stop: Option<String>,
    executing: Mutex<Option<Execution>>,
    // Keep the selected directory entries from being renamed during this session.
    _directories: Vec<File>,
}

// The transfer worker needs the existing claimed ticket at the publication
// boundary. The lock is never held across the transfer or a transport wait.
struct Execution {
    job: store::Job,
    staged: Option<staging::FileIdentity>,
    published: Option<String>,
}

static FIXTURE: OnceLock<Fixture> = OnceLock::new();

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

pub fn configure() -> Result<(), String> {
    let operation_id = std::env::var_os("SUMAFILE_COPY_PILOT_ID").ok_or("Missing copy ID")?;
    let operation_id = operation_id.into_string().map_err(|_| "Invalid copy ID")?;
    let profile = PathBuf::from(
        std::env::var_os("SIMPLEFILE_APP_DATA_DIR").ok_or("Missing isolated profile")?,
    );
    let root = profile.parent().ok_or("Missing fixture root")?;
    let drive = profile.ancestors().last().ok_or("Missing fixture drive")?;
    let wide: Vec<_> = drive.to_string_lossy().encode_utf16().chain([0]).collect();
    if !profile.is_absolute()
        || !matches!(profile.components().next(), Some(std::path::Component::Prefix(p))
            if matches!(p.kind(), std::path::Prefix::Disk(_)))
        || profile.file_name() != Some("profile".as_ref())
        || !volume::is_local_fixed_volume(&profile)
        || volume::windows_volume_file_system(&wide).as_deref() != Some("NTFS")
        || std::env::var_os("SIMPLEFILE_METADATA_DB").as_deref()
            != Some(profile.join("metadata.db").as_os_str())
    {
        return Err("The pilot requires an isolated fixed NTFS profile".into());
    }
    let mut directories = Vec::new();
    for path in root.ancestors().filter(|p| *p != drive) {
        directories.push(directory(path)?);
    }
    for path in [
        &profile,
        &profile.join("transfer-queue"),
        &root.join("input"),
        &root.join("output"),
    ] {
        directories.push(directory(path)?);
    }
    // The client created this binding before it wrote the proposal. Never
    // initialize or repair it on launch, including after an interrupted copy.
    let mut owner = OpenOptions::new()
        .read(true)
        .share_mode(0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(profile.join("local-copy.owner"))
        .map_err(|e| format!("Cannot claim local copy profile: {e}"))?;
    let meta = owner.metadata().map_err(|e| e.to_string())?;
    let mut bound = [0; 32];
    if !meta.is_file()
        || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
        || meta.len() != 32
        || owner.read_exact(&mut bound).is_err()
        || operation_id.as_bytes() != bound
    {
        return Err("Mismatched local copy profile".into());
    }
    let pass = crate::progress::generate_transfer_operation_id();
    let started = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(|e| e.to_string())?;
    let fixture = Fixture {
        _owner: owner,
        profile,
        operation_id,
        epoch: format!("{pass}_{}", started.as_nanos()),
        pass,
        stop: std::env::var("SUMAFILE_COPY_PILOT_CUT").ok(),
        executing: Mutex::new(None),
        _directories: directories,
    };
    FIXTURE
        .set(fixture)
        .map_err(|_| "Copy fixture already set".into())
}

// The parent observes successful promotions over redirected stdout even if
// this process exits before the queue can record a receipt.
fn boundary(pass: &str, point: &str) {
    let Some(fixture) = FIXTURE.get().filter(|f| f.pass == pass) else {
        return;
    };
    let mut output = std::io::stdout().lock();
    let _ = writeln!(output, "{} {point}", fixture.operation_id);
    let _ = output.flush();
    if fixture.stop.as_deref() == Some(point) {
        std::process::exit(86);
    }
}

pub(crate) fn before_promotion(
    pass: &str,
    path: &Path,
    handle: Option<&File>,
) -> Result<(), String> {
    let Some(fixture) = FIXTURE.get().filter(|f| f.pass == pass) else {
        return Ok(());
    };
    let id = handle
        .and_then(staging::file_id_from_handle)
        .ok_or("Unknown staging file")?;
    {
        let mut claim = fixture.executing.lock().map_err(|_| "Copy worker failed")?;
        let copy = claim.as_mut().ok_or("No claimed copy")?;
        copy.job
            .record_stage(path, &format!("{:x}.{:x}", id.0, id.1))?;
        copy.staged = Some(id);
    }
    boundary(pass, "before-promotion");
    // Optimistic preflight cannot decide create-only safety. At this test
    // barrier a second process can claim the final name before the rename.
    if fixture.stop.as_deref() == Some("hold-before-promotion") {
        let marker = fixture.profile.join("promotion.ready");
        drop(File::create_new(&marker).map_err(|e| e.to_string())?);
        let start = std::time::Instant::now();
        while marker.try_exists().map_err(|e| e.to_string())? {
            if start.elapsed() >= std::time::Duration::from_secs(15) {
                return Err("Timed out at publication test barrier".into());
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }
    Ok(())
}

pub(crate) fn after_promotion(pass: &str, handle: Option<&File>) {
    let Some(fixture) = FIXTURE.get().filter(|f| f.pass == pass) else {
        return;
    };
    boundary(pass, "after-promotion");
    if let (Some(file), Ok(mut claim)) = (handle, fixture.executing.lock()) {
        if let Some(copy) = claim.as_mut() {
            if copy.staged.is_some() && copy.staged == staging::file_id_from_handle(file) {
                copy.published = staging::published_revision(file);
            }
        }
    }
}

fn session(operation_id: &str) -> Result<&'static Fixture, String> {
    FIXTURE
        .get()
        .filter(|f| f.operation_id == operation_id)
        .ok_or_else(|| "Unexpected copy ticket".into())
}

fn claim(operation_id: &str) -> Result<(&'static Fixture, store::Job), String> {
    let fixture = session(operation_id)?;
    Ok((fixture, store::Job::claim(&fixture.profile, operation_id)?))
}

pub(crate) fn snapshot(request: Lookup) -> Result<LocalCopySnapshot, String> {
    let fixture = session(&request.operation_id)?;
    store::Job::snapshot(&fixture.profile, &request.operation_id, &fixture.epoch)
}

pub(crate) fn lookup(request: Lookup) -> Result<LocalCopyReceipt, String> {
    let (_, mut job) = claim(&request.operation_id)?;
    job.recover()?
        .ok_or_else(|| "Copy has not been accepted".into())
}

pub(crate) fn acknowledge(request: Acknowledge) -> Result<bool, String> {
    let (fixture, job) = claim(&request.operation_id)?;
    job.acknowledge(&request)?;
    boundary(&fixture.pass, "after-ack");
    Ok(true)
}

fn open_source(root: &Path, request: &Submit) -> Result<File, String> {
    let name = Path::new(&request.source)
        .file_name()
        .and_then(|part| part.to_str())
        .ok_or("Invalid copy source")?;
    if name.contains(':')
        || name.ends_with(['.', ' '])
        || root.join("input").join(name).to_str() != Some(request.source.as_str())
        || root.join("output").join(name).to_str() != Some(request.destination.as_str())
    {
        return Err("Expected a single file in the isolated input and output folders".into());
    }
    // A read-only sharing mode pins the accepted source against writes and
    // replacement until the worker has settled and committed its outcome.
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(&request.source)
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
    let (fixture, mut job) = claim(&request.operation_id)?;
    job.matches(&request.source, &request.destination)?;
    if let Some(receipt) = job.recover()? {
        return Ok(receipt);
    }
    let root = fixture.profile.parent().ok_or("Missing fixture root")?;
    let source = open_source(root, &request)?;
    let stamp = staging::published_revision(&source).ok_or("Cannot identify the copy source")?;
    boundary(&fixture.pass, "before-acceptance");
    job.accept(&stamp)?;
    boundary(&fixture.pass, "after-acceptance");
    match fs::symlink_metadata(&request.destination) {
        Ok(_) => return job.finish("failed", "destinationExists", None),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(_) => return job.finish("needsReview", "inspectionFailed", None),
    }
    let folder = root.join("output");
    let folder = folder.to_str().ok_or("Invalid output path")?.to_owned();
    *fixture.executing.lock().map_err(|_| "Copy worker failed")? = Some(Execution {
        job,
        staged: None,
        published: None,
    });
    let result =
        crate::progress::copy_staged_file(request.source.clone(), folder, fixture.pass.clone());
    let Execution {
        mut job, published, ..
    } = fixture
        .executing
        .lock()
        .map_err(|_| "Copy worker failed")?
        .take()
        .ok_or("Lost copy claim")?;
    // Only the existing worker's owned publication stamp can confer Undo.
    // Recovery never manufactures this stamp by reopening a target by name.
    let receipt = match result.as_deref() {
        Ok([item])
            if item.source == request.source
                && item.destination == request.destination
                && !item.streams_omitted
                && item.changes.is_none()
                && item.revision == published
                && item.revision.as_ref().is_some_and(|r| !r.is_empty()) =>
        {
            job.finish("completed", "published", item.revision.clone())?
        }
        _ => job.finish("needsReview", "ownershipUncertain", None)?,
    };
    boundary(&fixture.pass, "after-receipt");
    Ok(receipt)
}

#[cfg(test)]
mod tests {
    use super::*;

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
        for status in ["completed", "needsReview", "failed"] {
            let mut expected = examples[status]["result"].clone();
            let receipt: LocalCopyReceipt = serde_json::from_value(expected.clone()).unwrap();
            assert_eq!(receipt.status, status);
            if expected.get("revision").is_none() {
                expected["revision"] = serde_json::Value::Null;
            }
            assert_eq!(serde_json::to_value(receipt).unwrap(), expected);
        }
    }
}
