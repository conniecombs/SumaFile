//! The remote transfer engine, copied from the service's
//! `remote/transfer.rs`. It streams files between the local disk and a
//! [`RemoteProvider`] with the shared staging, journal, retry and rate-limit
//! primitives of `sumafile-transfer`, and reports through a
//! [`TransferObserver`]. Provider calls block; the handler runs the engine on
//! a blocking thread.

use crate::models::FileEntry;
use crate::path::{join_remote_path, normalize_remote_path, parent_remote_path};
use crate::provider::RemoteProvider;
use serde::{Deserialize, Serialize};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};
use sumafile_transfer::policy::{CheckMode, Mode, OrderBy, Policy};
use sumafile_transfer::reliability::{Failure, Retry};
use sumafile_transfer::resources::{Permit, PooledBuffer, RateLimit};
use sumafile_transfer::staging::{
    capture_source_version_from_open_file, verify_source_unchanged, ContentHasher,
};

pub const TRANSFER_BUFFER_SIZE: usize = 128 * 1024;

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemoteTransferRequest {
    pub remote_session_id: String,
    pub direction: String,
    pub sources: Vec<String>,
    pub destination: String,
    pub conflict_action: String,
    pub operation_id: String,
    /// On a retry: the files an earlier try of the same request already
    /// brought. One of them found at its destination is left as it is,
    /// whatever `conflict_action` says, since it is not a conflict.
    #[serde(default)]
    pub finished_sources: Vec<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct RemoteTransferItem {
    pub source: String,
    pub destination: String,
    pub is_dir: bool,
    pub status: String,
    pub bytes: u64,
    pub error: Option<String>,
}

#[derive(Debug, Default, Serialize)]
pub struct RemoteTransferOutcome {
    pub items: Vec<RemoteTransferItem>,
    pub retry_sources: Vec<String>,
    pub cancelled: bool,
}

/// One progress snapshot of a transfer: bytes and files so far and the item
/// in flight. `status` is `running`, then `completed`, `cancelled` or `error`.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct TransferProgress {
    pub operation_id: String,
    pub current: u64,
    pub total: u64,
    pub current_files: u64,
    pub total_files: u64,
    pub current_item: String,
    pub status: String,
}

/// The tuning a transfer runs with, for the manager window's status line.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct TransferTuning {
    pub operation_id: String,
    pub mode: String,
    pub explanation: String,
}

/// Receives a transfer's progress and tuning. Called on the engine's
/// blocking thread, at most about every 100 ms plus once per file and at the
/// end; an implementation must never block.
pub trait TransferObserver: Sync {
    fn progress(&self, update: &TransferProgress);
    fn tuning(&self, update: &TransferTuning);
}

/// The policy mode as the settings and the IPC spell it.
fn mode_name(mode: Mode) -> &'static str {
    match mode {
        Mode::Conservative => "conservative",
        Mode::Maximum => "maximum",
        Mode::Manual => "manual",
        Mode::Automatic => "automatic",
    }
}

pub fn copy_stream(source: &mut dyn Read, destination: &mut dyn Write) -> Result<u64, Failure> {
    let mut buffer = PooledBuffer::acquire(TRANSFER_BUFFER_SIZE);
    let mut count = 0;
    loop {
        // Gives a download destination a chance to apply backpressure before the next network read.
        destination
            .write(&[])
            .map_err(|e| Failure::io("Prepare destination", "stream", e))?;
        let read = source
            .read(&mut buffer)
            .map_err(|e| Failure::io("Read source", "stream", e))?;
        if read == 0 {
            break;
        }
        destination
            .write_all(&buffer[..read])
            .map_err(|e| Failure::io("Write destination", "stream", e))?;
        count += read as u64;
    }
    destination
        .flush()
        .map_err(|e| Failure::io("Flush destination", "stream", e))?;
    Ok(count)
}

fn check_cancel(cancel: &AtomicBool) -> Result<(), String> {
    if cancel.load(Ordering::Relaxed) {
        Err("Transfer cancelled".into())
    } else {
        Ok(())
    }
}

struct Progress<'a> {
    request: &'a RemoteTransferRequest,
    cancel: &'a AtomicBool,
    observer: &'a dyn TransferObserver,
    bytes: u64,
    files: u64,
    current: String,
    last: Instant,
    policy: Policy,
    limiter: std::sync::Arc<RateLimit>,
    policy_checked: Instant,
    read_policy: &'a dyn Fn() -> Policy,
    file_start: u64,
    /// Bytes and files discovered so far (top-level files and directory
    /// listings), so the UI can show a percentage while the walk continues.
    total_bytes: u64,
    total_files: u64,
}

impl Progress<'_> {
    fn discovered(&mut self, bytes: u64, files: u64) {
        self.total_bytes = self.total_bytes.saturating_add(bytes);
        self.total_files = self.total_files.saturating_add(files);
    }

    fn report(&mut self, bytes: u64) -> std::io::Result<()> {
        check_cancel(self.cancel).map_err(std::io::Error::other)?;
        if self.policy_checked.elapsed() >= Duration::from_secs(5) {
            self.policy = (self.read_policy)();
            self.limiter.update(self.policy.bandwidth_mib);
            self.policy_checked = Instant::now();
        }
        self.bytes += bytes;
        if self.last.elapsed() >= Duration::from_millis(100) {
            self.send("running");
        }
        Ok(())
    }

    fn send(&mut self, status: &str) {
        self.last = Instant::now();
        self.observer.progress(&TransferProgress {
            operation_id: self.request.operation_id.clone(),
            current: self.bytes,
            total: self.total_bytes.max(self.bytes),
            current_files: self.files,
            total_files: self.total_files.max(self.files),
            current_item: self.current.clone(),
            status: status.into(),
        });
        self.observer.tuning(&TransferTuning {
            operation_id: self.request.operation_id.clone(),
            mode: mode_name(self.policy.mode).to_string(),
            explanation: self.limiter.explanation().unwrap_or_else(|| {
                "One remote file stream; configured bandwidth limit applies".into()
            }),
        });
    }
}

struct ObservedReader<'a, 'b> {
    source: File,
    progress: &'a mut Progress<'b>,
    bytes_read: u64,
    /// Present only in Checksum mode; hashing every upload otherwise costs CPU
    /// for a digest nothing checks.
    hasher: Option<ContentHasher>,
}
impl Read for ObservedReader<'_, '_> {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        self.progress.report(0)?;
        let read = self.source.read(buffer).map_err(|e| {
            std::io::Error::other(Failure::io("Read local source", &self.progress.current, e))
        })?;
        self.bytes_read = self.bytes_read.saturating_add(read as u64);
        if let Some(hasher) = self.hasher.as_mut() {
            hasher.update(&buffer[..read]);
        }
        // Charge actual bytes, not a full buffer for every small file or EOF.
        // At most one provider buffer is held while waiting for the user limit.
        self.progress
            .limiter
            .wait(read, self.progress.cancel)
            .map_err(std::io::Error::other)?;
        self.progress.report(read as u64)?;
        Ok(read)
    }
}

struct ObservedWriter<'a, 'b> {
    destination: File,
    progress: &'a mut Progress<'b>,
    path: String,
    hasher: Option<ContentHasher>,
}
impl Write for ObservedWriter<'_, '_> {
    fn write(&mut self, buffer: &[u8]) -> std::io::Result<usize> {
        self.progress.report(0)?;
        self.progress
            .limiter
            .wait(buffer.len(), self.progress.cancel)
            .map_err(std::io::Error::other)?;
        match self.destination.write(buffer) {
            Ok(written) => {
                if let Some(hasher) = self.hasher.as_mut() {
                    hasher.update(&buffer[..written]);
                }
                self.progress.limiter.refund(buffer.len() - written);
                self.progress.report(written as u64)?;
                Ok(written)
            }
            Err(error) => {
                self.progress.limiter.refund(buffer.len());
                Err(std::io::Error::other(Failure::io(
                    "Write local temporary destination",
                    &self.path,
                    error,
                )))
            }
        }
    }
    fn flush(&mut self) -> std::io::Result<()> {
        self.destination.flush().map_err(|e| {
            std::io::Error::other(Failure::io(
                "Flush local temporary destination",
                &self.path,
                e,
            ))
        })
    }
}

/// A serial remote session retries only its failing file. Completed files are
/// never replayed when another pass is needed.
struct RetryPasses {
    retry: Retry,
    policy: Policy,
    pass: u32,
    first: Option<String>,
}
impl RetryPasses {
    fn new(policy: &Policy) -> Self {
        Self {
            retry: Retry::from_policy(policy),
            policy: policy.clone(),
            pass: 1,
            first: None,
        }
    }
    fn failed(&mut self, error: Failure) -> Result<Duration, String> {
        let first = self.first.get_or_insert_with(|| error.to_string()).clone();
        let retryable = error.retryable();
        match self.retry.failed(error) {
            Ok(delay) => Ok(delay),
            Err(last) if retryable && self.pass < self.policy.high_level_retry_limit() => {
                self.pass += 1;
                self.retry = Retry::from_policy(&self.policy);
                log::warn!("Remote transfer retry pass {}: {last}", self.pass);
                Ok(self.policy.retry_sleep())
            }
            Err(last) => Err(format!("{first}; after {} pass(es): {last}", self.pass)),
        }
    }
}

struct ChecksumWriter<'a, 'b> {
    progress: &'a mut Progress<'b>,
    hasher: ContentHasher,
    bytes: u64,
}
impl Write for ChecksumWriter<'_, '_> {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        self.progress.report(0)?;
        self.progress
            .limiter
            .wait(bytes.len(), self.progress.cancel)
            .map_err(std::io::Error::other)?;
        self.hasher.update(bytes);
        self.bytes += bytes.len() as u64;
        Ok(bytes.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        self.progress.report(0)
    }
}

fn verify_remote_checksum(
    provider: &mut dyn RemoteProvider,
    path: &str,
    expected_len: u64,
    expected_hash: [u8; 32],
    progress: &mut Progress<'_>,
) -> Result<(), Failure> {
    let mut writer = ChecksumWriter {
        progress,
        hasher: ContentHasher::new(),
        bytes: 0,
    };
    let count = provider.download(path, &mut writer)?;
    if count != expected_len
        || writer.bytes != expected_len
        || writer.hasher.finish() != expected_hash
    {
        return Err(Failure::new(
            format!("Remote checksum verification failed [{path}]"),
            false,
        ));
    }
    Ok(())
}

fn retry_stream(
    provider: &mut dyn RemoteProvider,
    progress: &mut Progress<'_>,
    source: &str,
    target: &str,
    mut transfer: impl FnMut(&mut dyn RemoteProvider, &mut Progress<'_>) -> Result<u64, Failure>,
) -> Result<u64, String> {
    let mut retry = RetryPasses::new(&progress.policy);
    loop {
        check_cancel(progress.cancel)?;
        progress.limiter.wait(0, progress.cancel)?;
        progress.bytes = progress.file_start;
        match transfer(provider, progress) {
            Ok(count) => {
                check_cancel(progress.cancel)?;
                return Ok(count);
            }
            Err(error) => {
                if progress.cancel.load(Ordering::Relaxed) {
                    return Err("Transfer cancelled".into());
                }
                let error = error
                    .context("Transfer source", source)
                    .context("Transfer destination", target);
                let mut reason = error.to_string();
                let mut delay = retry.failed(error)?;
                loop {
                    progress.limiter.retrying(delay, &reason);
                    progress.send("running");
                    sumafile_transfer::reliability::wait(delay, progress.cancel)?;
                    match provider.reconnect() {
                        Ok(()) => break,
                        Err(reconnect) => {
                            if progress.cancel.load(Ordering::Relaxed) {
                                return Err("Transfer cancelled".into());
                            }
                            let reconnect = reconnect
                                .context("Reconnect for source", source)
                                .context("Transfer destination", target);
                            reason = reconnect.to_string();
                            delay = retry.failed(reconnect)?;
                        }
                    }
                }
            }
        }
    }
}

#[derive(Debug, Clone, Copy)]
struct RemoteFinalizationState {
    staging_exists: bool,
    target_exists: bool,
    backup_exists: bool,
}

fn inspect_remote_finalization_state(
    provider: &mut dyn RemoteProvider,
    parent: &str,
    staging: &str,
    target: &str,
    backup: Option<&str>,
) -> Result<RemoteFinalizationState, String> {
    let staging_name = staging.rsplit('/').next().unwrap_or("");
    let target_name = target.rsplit('/').next().unwrap_or("");
    let backup_name = backup.and_then(|b| b.rsplit('/').next());
    let listing = provider.list_directory(parent)?;
    let mut state = RemoteFinalizationState {
        staging_exists: false,
        target_exists: false,
        backup_exists: false,
    };
    for entry in listing.entries {
        if entry.name == staging_name {
            state.staging_exists = true;
        } else if entry.name == target_name {
            state.target_exists = true;
        } else if backup_name.is_some_and(|name| entry.name == name) {
            state.backup_exists = true;
        }
    }
    Ok(state)
}

fn abort_remote_upload_finalization(
    provider: &mut dyn RemoteProvider,
    error: String,
    parent: &str,
    staging: &str,
    target: &str,
    backup: Option<&str>,
    need_restore_fallback: bool,
) -> String {
    let target_name = target.rsplit('/').next().unwrap_or("");
    let state = inspect_remote_finalization_state(provider, parent, staging, target, backup)
        .or_else(|_| {
            let _ = provider.reconnect();
            inspect_remote_finalization_state(provider, parent, staging, target, backup)
        });

    match state {
        Ok(state) => {
            let mut combined = error;
            if let Some(backup_path) = backup {
                if state.backup_exists && !state.target_exists {
                    if let Err(restore_err) = provider.rename_entry(backup_path, target_name) {
                        combined =
                            format!("{combined}; original remains at {backup_path}: {restore_err}");
                    }
                }
            }
            if state.staging_exists {
                cleanup_error(
                    combined,
                    provider.delete_entries(&[staging.to_string()]).map(|_| ()),
                    staging,
                )
            } else {
                combined
            }
        }
        Err(_) => {
            let mut combined = error;
            if need_restore_fallback {
                if let Some(backup_path) = backup {
                    if let Err(restore_err) = provider.rename_entry(backup_path, target_name) {
                        combined =
                            format!("{combined}; original remains at {backup_path}: {restore_err}");
                    }
                }
            }
            cleanup_error(
                combined,
                provider.delete_entries(&[staging.to_string()]).map(|_| ()),
                staging,
            )
        }
    }
}

fn finalize_remote_upload(
    provider: &mut dyn RemoteProvider,
    progress: &mut Progress<'_>,
    parent: &str,
    staging: &str,
    target: &str,
    backup: Option<&str>,
) -> Result<(), String> {
    let mut retry = Retry::from_policy(&progress.policy);
    let mut backed_up = backup.is_none();
    let mut promoted = false;
    let target_name = target.rsplit('/').next().unwrap_or("");

    loop {
        if let Err(cancel_err) = check_cancel(progress.cancel) {
            return Err(abort_remote_upload_finalization(
                provider,
                cancel_err,
                parent,
                staging,
                target,
                backup,
                backed_up && backup.is_some(),
            ));
        }

        let step_result: Result<(), String> = (|| {
            if !backed_up {
                if let Some(backup_path) = backup {
                    let backup_name = backup_path.rsplit('/').next().unwrap_or("");
                    provider.rename_path(target, backup_name)?;
                }
                backed_up = true;
            }
            if !promoted {
                provider.rename_path(staging, target_name)?;
                promoted = true;
            }
            Ok(())
        })();

        match step_result {
            Ok(()) => break,
            Err(step_error) => {
                if progress.cancel.load(Ordering::Relaxed) {
                    return Err(abort_remote_upload_finalization(
                        provider,
                        "Transfer cancelled".into(),
                        parent,
                        staging,
                        target,
                        backup,
                        backed_up && backup.is_some(),
                    ));
                }

                let failure = Failure::new(
                    format!("Finalize remote upload [{target}]: {step_error}"),
                    true,
                );
                let mut reason = failure.to_string();
                let mut delay = match retry.failed(failure) {
                    Ok(delay) => delay,
                    Err(_) => {
                        return Err(abort_remote_upload_finalization(
                            provider,
                            step_error,
                            parent,
                            staging,
                            target,
                            backup,
                            backed_up && backup.is_some(),
                        ));
                    }
                };

                loop {
                    progress.limiter.retrying(delay, &reason);
                    progress.send("running");
                    if let Err(wait_err) =
                        sumafile_transfer::reliability::wait(delay, progress.cancel)
                    {
                        return Err(abort_remote_upload_finalization(
                            provider,
                            wait_err,
                            parent,
                            staging,
                            target,
                            backup,
                            backed_up && backup.is_some(),
                        ));
                    }
                    match provider.reconnect() {
                        Ok(()) => break,
                        Err(reconnect_err) => {
                            if progress.cancel.load(Ordering::Relaxed) {
                                return Err(abort_remote_upload_finalization(
                                    provider,
                                    "Transfer cancelled".into(),
                                    parent,
                                    staging,
                                    target,
                                    backup,
                                    backed_up && backup.is_some(),
                                ));
                            }
                            let reconnect_err =
                                reconnect_err.context("Reconnect for upload finalization", target);
                            reason = reconnect_err.to_string();
                            delay = match retry.failed(reconnect_err) {
                                Ok(next_delay) => next_delay,
                                Err(_) => {
                                    return Err(abort_remote_upload_finalization(
                                        provider,
                                        step_error,
                                        parent,
                                        staging,
                                        target,
                                        backup,
                                        backed_up && backup.is_some(),
                                    ));
                                }
                            };
                        }
                    }
                }

                match inspect_remote_finalization_state(provider, parent, staging, target, backup) {
                    Ok(state) => {
                        if !state.staging_exists && state.target_exists {
                            break;
                        }
                        if state.staging_exists {
                            if backup.is_some() {
                                if state.backup_exists && !state.target_exists {
                                    backed_up = true;
                                } else if state.target_exists && !state.backup_exists {
                                    backed_up = false;
                                }
                            }
                            continue;
                        }
                        return Err(abort_remote_upload_finalization(
                            provider,
                            step_error,
                            parent,
                            staging,
                            target,
                            backup,
                            backed_up && backup.is_some(),
                        ));
                    }
                    Err(inspect_err) => {
                        return Err(abort_remote_upload_finalization(
                            provider,
                            format!("{step_error}; inspect failed: {inspect_err}"),
                            parent,
                            staging,
                            target,
                            backup,
                            backed_up && backup.is_some(),
                        ));
                    }
                }
            }
        }
    }

    if let Some(backup_path) = backup {
        if let Err(first_err) = provider.delete_entries(&[backup_path.to_string()]) {
            let _ = provider.reconnect();
            let still_exists =
                inspect_remote_finalization_state(provider, parent, staging, target, backup)
                    .map(|s| s.backup_exists)
                    .unwrap_or(true);
            if still_exists {
                provider
                    .delete_entries(&[backup_path.to_string()])
                    .map_err(|_| {
                        format!(
                            "Transferred, but original backup remains at {backup_path}: {first_err}"
                        )
                    })?;
            }
        }
    }

    Ok(())
}

pub fn validate_request(request: &RemoteTransferRequest) -> Result<(), String> {
    if !matches!(request.direction.as_str(), "upload" | "download") {
        return Err("Remote transfer direction must be upload or download".into());
    }
    if !matches!(
        request.conflict_action.as_str(),
        "error" | "skip" | "replace" | "keep-both"
    ) {
        return Err("Unknown remote transfer conflict policy".into());
    }
    if request.operation_id.trim().is_empty()
        || request.sources.is_empty()
        || request.destination.trim().is_empty()
    {
        return Err("Remote transfer requires an operation ID, sources, and destination".into());
    }
    Ok(())
}

// Remote names become Windows path components on download. Reject names that
// could escape the chosen directory, alias another file, or address a device/ADS.
fn validate_name(name: &str) -> Result<(), String> {
    let reserved = sumafile_transfer::paths::is_windows_reserved_device_name(name);
    if name.is_empty()
        || name == "."
        || name == ".."
        || name.ends_with(['.', ' '])
        || name
            .chars()
            .any(|c| c.is_control() || "<>:\"/\\|?*".contains(c))
        || reserved
    {
        return Err(format!(
            "Cannot transfer unsafe or unsupported file name: {name}"
        ));
    }
    Ok(())
}

fn remote_entry(
    provider: &mut dyn RemoteProvider,
    path: &str,
) -> Result<Option<FileEntry>, String> {
    provider.stat(path)
}

fn unique_remote_sibling(
    provider: &mut dyn RemoteProvider,
    path: &str,
    suffix: &str,
) -> Result<String, String> {
    let parent = parent_remote_path(path).ok_or("Remote destination has no parent")?;
    let name = path.rsplit('/').next().unwrap_or("");
    for index in 1..10000 {
        let candidate = join_remote_path(&parent, &format!("{name}.{suffix}-{index}"));
        if provider.stat(&candidate)?.is_none() {
            return Ok(candidate);
        }
    }
    Err("Could not allocate a unique remote destination".into())
}

/// `name (n).ext` next to `path` on the remote side, matching local keep-both.
fn unique_remote_keep_both(
    provider: &mut dyn RemoteProvider,
    path: &str,
) -> Result<String, String> {
    let parent = parent_remote_path(path).ok_or("Remote destination has no parent")?;
    let name = path.rsplit('/').next().unwrap_or("");
    let (stem, ext) = match name.rfind('.') {
        Some(index) if index > 0 && index + 1 < name.len() => {
            (&name[..index], Some(&name[index..]))
        }
        _ => (name, None),
    };
    for index in 1..10000 {
        let candidate_name = match ext {
            Some(ext) => format!("{stem} ({index}){ext}"),
            None => format!("{stem} ({index})"),
        };
        let candidate = join_remote_path(&parent, &candidate_name);
        if provider.stat(&candidate)?.is_none() {
            return Ok(candidate);
        }
    }
    Err("Could not allocate a unique remote destination".into())
}

fn cleanup_error(original: String, cleanup: Result<(), String>, temporary: &str) -> String {
    match cleanup {
        Ok(()) => original,
        Err(error) => format!("{original}; temporary file remains at {temporary}: {error}"),
    }
}

fn transfer_file(
    provider: &mut dyn RemoteProvider,
    source: &str,
    destination: &str,
    source_entry: Option<&FileEntry>,
    progress: &mut Progress<'_>,
) -> Result<(String, u64, bool), String> {
    check_cancel(progress.cancel)?;
    progress.current = source.to_string();
    // One process-wide memory budget bounds every transfer of the backend.
    let _permit = Permit::acquire(provider.transfer_buffer_bytes() * 3, progress.cancel)?;
    progress.policy = (progress.read_policy)();
    let check_mode = progress.policy.check_mode;
    progress.file_start = progress.bytes;
    progress.send("running");
    let upload = progress.request.direction == "upload";
    let policy = progress.request.conflict_action.as_str();
    let mut target = destination.to_string();
    let exists = if upload {
        if let Some(entry) = remote_entry(provider, &target)? {
            if entry.is_dir || entry.is_symlink {
                return Err("Destination is a directory or symbolic link".into());
            }
            true
        } else {
            false
        }
    } else {
        match fs::symlink_metadata(&target) {
            Ok(meta) => {
                if !meta.is_file() || meta.file_type().is_symlink() {
                    return Err("Destination is not a regular file".into());
                }
                true
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
            Err(e) => return Err(e.to_string()),
        }
    };
    if exists
        && progress
            .request
            .finished_sources
            .iter()
            .any(|done| done == source)
    {
        // A retry: an earlier try of this request brought this file, so what
        // is there is its own work and not something in the way.
        return Ok((target, 0, true));
    }
    if exists {
        match policy {
            "skip" => return Ok((target, 0, true)),
            "error" => return Err(format!("Destination already exists: {target}")),
            "keep-both" => {
                if upload {
                    target = unique_remote_keep_both(provider, &target)?;
                } else {
                    // Same convention as local copies: "name (1).ext".
                    let planned = Path::new(&target);
                    let parent = planned.parent().ok_or("Local destination has no parent")?;
                    let name = planned
                        .file_name()
                        .ok_or("Local destination has no file name")?;
                    target = sumafile_transfer::paths::unique_destination_path(
                        parent,
                        name,
                        &std::collections::HashSet::new(),
                    )?
                    .to_string_lossy()
                    .into_owned();
                }
            }
            _ => {}
        }
    }
    let replace = exists && policy == "replace";
    if upload {
        // Distinct sessions must never reuse one another's staging or backup files.
        let nonce = format!(
            "{}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos(),
            sumafile_transfer::ids::generate_transfer_operation_id()
        );
        let parent = parent_remote_path(&target).ok_or("Remote destination has no parent")?;
        // `nonce` carries pid + nanosecond clock + 128-bit CSPRNG operation ID, so
        // the staging path is already globally unique without a pre-upload stat RTT.
        let staging = join_remote_path(&parent, &format!(".sumafile-partial.{nonce}"));
        // Allocate before uploading so a failed listing cannot strand a completed temporary file.
        let backup = if replace {
            Some(unique_remote_sibling(
                provider,
                &join_remote_path(&parent, ".sumafile-backup"),
                &nonce,
            )?)
        } else {
            None
        };
        let transferred = retry_stream(
            provider,
            progress,
            source,
            &target,
            |provider, progress| {
                let source_file =
                    File::open(source).map_err(|e| Failure::io("Open local source", source, e))?;
                let initial_meta = source_file
                    .metadata()
                    .map_err(|e| Failure::io("Inspect local source", source, e))?;
                let expected_len = initial_meta.len();
                let mut reader = ObservedReader {
                    source: source_file,
                    progress,
                    bytes_read: 0,
                    hasher: (check_mode == CheckMode::Checksum).then(ContentHasher::new),
                };
                let count = provider.upload(&staging, &mut reader)?;
                if count != expected_len || reader.bytes_read != expected_len {
                    return Err(Failure::new(
                        format!(
                            "Local source size changed during upload [{source}]: expected {expected_len} bytes, uploaded {count}"
                        ),
                        false,
                    ));
                }
                let expected_hash = reader.hasher.take().map(ContentHasher::finish);
                let expected_version = capture_source_version_from_open_file(
                    &reader.source,
                    &initial_meta,
                    expected_hash,
                );
                drop(reader);
                if let Some(expected_hash) = expected_hash {
                    verify_remote_checksum(
                        provider,
                        &staging,
                        expected_len,
                        expected_hash,
                        progress,
                    )?;
                }
                // Size, timestamps and identity; the content is re-read only
                // when a checksum was recorded.
                verify_source_unchanged(Path::new(source), &expected_version).map_err(|err| {
                    Failure::new(
                        format!("Local source changed during upload [{source}]: {err}"),
                        false,
                    )
                })?;
                Ok(count)
            },
        );
        let count = match transferred {
            Ok(count) => count,
            Err(error) => {
                return Err(cleanup_error(
                    error,
                    provider
                        .delete_entries(std::slice::from_ref(&staging))
                        .map(|_| ()),
                    &staging,
                ))
            }
        };
        finalize_remote_upload(
            provider,
            progress,
            &parent,
            &staging,
            &target,
            backup.as_deref(),
        )?;
        Ok((target, count, false))
    } else {
        let expected_entry = match source_entry {
            Some(entry) if provider.list_matches_stat_precision() => entry.clone(),
            _ => remote_entry(provider, source)?
                .ok_or_else(|| format!("Remote source does not exist: {source}"))?,
        };
        let expected_size = expected_entry.size;
        let expected_modified = expected_entry.modified.clone();

        // Writing directly is for new files: an existing local file would be
        // emptied before the first byte arrived, and a failed download would
        // leave neither the old file nor the new one.
        let use_inplace = progress.policy.inplace
            && !sumafile_transfer::path_conflict::path_exists_no_follow(Path::new(&target));
        let staging = if use_inplace {
            Path::new(&target).to_path_buf()
        } else {
            sumafile_transfer::staging::staging_path_for(
                Path::new(&target),
                &progress.request.operation_id,
            )?
        };
        let mut lease = sumafile_transfer::journal::StagingLease::begin(
            source,
            Path::new(&target),
            &staging,
            false,
        )?;
        let result = retry_stream(provider, progress, source, &target, |provider, progress| {
            if !lease.owns_staged() {
                return Err(Failure::new("Transfer staging identity changed", false));
            }
            // The first try writes through the handle the partial file was
            // created with. A later try opens it again and empties it itself
            // rather than through an open that truncates, which Windows file
            // systems treat differently for a file with the Hidden attribute.
            let file = match lease.take_staged_file() {
                Some(file) => file,
                None => {
                    let file = OpenOptions::new().write(true).open(&staging).map_err(|e| {
                        Failure::io("Open local temporary destination", &staging, e)
                    })?;
                    file.set_len(0).map_err(|e| {
                        Failure::io("Empty local temporary destination", &staging, e)
                    })?;
                    file
                }
            };
            if progress.policy.preallocate {
                sumafile_transfer::staging::preallocate_file(&file, expected_size);
            }
            let flush_on_close = progress.policy.flush_on_close;
            let mut writer = ObservedWriter {
                destination: file,
                progress,
                path: staging.to_string_lossy().into_owned(),
                hasher: (check_mode == CheckMode::Checksum).then(ContentHasher::new),
            };
            let count = provider.download(source, &mut writer)?;
            if count != expected_size {
                return Err(Failure::new(format!(
                    "Remote source size mismatch for {source}: expected {expected_size} bytes, received {count}"
                ), false));
            }
            if flush_on_close {
                writer.destination.sync_all().map_err(|e| {
                    Failure::io("Finalize local temporary destination", &staging, e)
                })?;
            }
            let expected_hash = writer.hasher.take().map(ContentHasher::finish);
            // The handle is kept for the Hidden attribute, cleared once the
            // file has passed its checks.
            let ObservedWriter { destination, .. } = writer;
            if let Some(expected_hash) = expected_hash {
                // Compare the bytes persisted locally and a fresh remote read.
                let mut local_file = File::open(&staging)
                    .map_err(|e| Failure::io("Verify downloaded content", &staging, e))?;
                let local = sumafile_transfer::staging::hash_file_contents(&mut local_file)
                    .map_err(Failure::from)?;
                if local != expected_hash {
                    return Err(Failure::new(
                        "Downloaded content failed checksum verification",
                        false,
                    ));
                }
                verify_remote_checksum(provider, source, expected_size, expected_hash, progress)?;
            }
            // Failure to stat is a failure to verify, never evidence of success.
            let after = remote_entry(provider, source)
                .map_err(Failure::from)?
                .ok_or_else(|| {
                    Failure::new(
                        format!("Remote source disappeared during download: {source}"),
                        false,
                    )
                })?;
            if after.is_dir
                || after.is_symlink
                || after.size != expected_size
                || (check_mode == CheckMode::SizeAndModTime && after.modified != expected_modified)
            {
                return Err(Failure::new(
                    format!("Remote source changed during download: {source}"),
                    false,
                ));
            }
            // Every byte is in and checked: the file loses the Hidden
            // attribute of a partial file before it gets its name. A drive
            // that refuses is no reason to fail the download, as for a local
            // copy; the file is then published hidden, and the log says so.
            if let Err(error) = sumafile_transfer::staging::clear_hidden(&destination) {
                log::warn!(
                    "{} keeps the Hidden attribute of its temporary file: {error}",
                    target
                );
            }
            drop(destination);
            Ok(count)
        });
        let result = result.and_then(|count| {
            check_cancel(progress.cancel)?;
            if !use_inplace {
                let policy_snapshot = progress.policy.clone();
                sumafile_transfer::staging::promote_leased_with_policy(
                    &staging,
                    Path::new(&target),
                    replace,
                    progress.cancel,
                    &policy_snapshot,
                    &mut lease,
                    // A download that replaces a local file deletes it, as
                    // before: the plugin has no Recycle Bin of its own.
                    None,
                    None,
                    |delay, reason| {
                        progress.limiter.retrying(delay, reason);
                        progress.send("running");
                    },
                )?;
            }
            Ok(count)
        });
        match result {
            Ok(count) => {
                lease.finish()?;
                Ok((target, count, false))
            }
            Err(error) => Err(cleanup_error(
                error,
                lease.abort(),
                &staging.to_string_lossy(),
            )),
        }
    }
}

fn transfer_entry(
    provider: &mut dyn RemoteProvider,
    source: &str,
    destination: &str,
    depth: usize,
    source_entry: Option<&FileEntry>,
    progress: &mut Progress<'_>,
    outcome: &mut RemoteTransferOutcome,
) -> Result<(), String> {
    check_cancel(progress.cancel)?;
    if depth > 256 {
        return Err("Folder nesting exceeds 256 levels".into());
    }
    let upload = progress.request.direction == "upload";
    let fetched;
    let resolved_entry = if upload {
        None
    } else if let Some(entry) = source_entry {
        Some(entry)
    } else {
        fetched = remote_entry(provider, source)?
            .ok_or_else(|| format!("Remote source does not exist: {source}"))?;
        Some(&fetched)
    };
    let (is_dir, is_link) = if upload {
        let meta = fs::symlink_metadata(source).map_err(|e| e.to_string())?;
        if !meta.is_dir() && !meta.is_file() && !meta.file_type().is_symlink() {
            return Err("Source is not a regular file or folder".into());
        }
        (meta.is_dir(), meta.file_type().is_symlink())
    } else {
        let entry = resolved_entry.expect("resolved remote entry");
        (entry.is_dir, entry.is_symlink)
    };
    if is_link {
        return Err("Symbolic links are not followed during folder transfers".into());
    }
    if !is_dir {
        let size = if upload {
            fs::symlink_metadata(source).map(|m| m.len()).unwrap_or(0)
        } else {
            resolved_entry.map(|entry| entry.size).unwrap_or(0)
        };
        if depth == 0 {
            progress.discovered(size, 1);
        }
        let (destination, bytes, skipped) =
            transfer_file(provider, source, destination, resolved_entry, progress)?;
        if skipped {
            progress.bytes = progress.bytes.saturating_add(size);
        }
        progress.files += 1;
        if skipped && progress.last.elapsed() >= Duration::from_millis(100) {
            progress.send("running");
        }
        outcome.items.push(RemoteTransferItem {
            source: source.into(),
            destination,
            is_dir: false,
            status: if skipped { "skipped" } else { "completed" }.into(),
            bytes,
            error: None,
        });
        return Ok(());
    }
    if upload {
        match remote_entry(provider, destination)? {
            Some(entry) if entry.is_dir && !entry.is_symlink => {}
            Some(_) => return Err("Destination folder is a file or symbolic link".into()),
            None => {
                let parent =
                    parent_remote_path(destination).ok_or("Remote destination has no parent")?;
                provider.create_directory(&parent, destination.rsplit('/').next().unwrap_or(""))?;
            }
        }
    } else {
        match fs::symlink_metadata(destination) {
            Ok(meta) if meta.is_dir() && !meta.file_type().is_symlink() => {}
            Ok(_) => return Err("Destination folder is a file or symbolic link".into()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                fs::create_dir(destination).map_err(|e| e.to_string())?;
            }
            Err(e) => return Err(e.to_string()),
        }
    }
    if !upload {
        sumafile_transfer::journal::recover_directory(Path::new(destination))?;
    }
    // Name, path, size, the remote entry of a download, and whether it is a
    // folder. A folder is not a file to send and has no bytes of its own:
    // counted as one, a tree that went up whole ended short of its total.
    let children: Vec<(String, String, u64, Option<FileEntry>, bool)> = if upload {
        fs::read_dir(source)
            .map_err(|e| e.to_string())?
            .map(|entry| {
                let entry = entry.map_err(|e| e.to_string())?;
                let metadata = entry.metadata().ok();
                let is_dir = metadata.as_ref().is_some_and(fs::Metadata::is_dir);
                let size = metadata.filter(|_| !is_dir).map_or(0, |m| m.len());
                Ok((
                    entry.file_name().to_string_lossy().into_owned(),
                    entry.path().to_string_lossy().into_owned(),
                    size,
                    None,
                    is_dir,
                ))
            })
            .collect::<Result<_, String>>()?
    } else {
        provider
            .list_directory(source)?
            .entries
            .into_iter()
            .filter(|entry| entry.name != "." && entry.name != "..")
            .map(|entry| {
                let size = entry.size;
                let is_dir = entry.is_dir;
                (
                    entry.name.clone(),
                    join_remote_path(source, &entry.name),
                    size,
                    Some(entry),
                    is_dir,
                )
            })
            .collect()
    };
    let mut children = children;
    progress.discovered(
        children
            .iter()
            .filter(|child| !child.4)
            .map(|child| child.2)
            .sum(),
        children.iter().filter(|child| !child.4).count() as u64,
    );
    match progress.policy.order_by {
        OrderBy::Default => {}
        OrderBy::SizeAsc => children.sort_by(|a, b| a.2.cmp(&b.2).then_with(|| a.0.cmp(&b.0))),
        OrderBy::SizeDesc => children.sort_by(|a, b| b.2.cmp(&a.2).then_with(|| a.0.cmp(&b.0))),
        OrderBy::Name => children.sort_by(|a, b| a.0.cmp(&b.0)),
    }
    let mut failed = false;
    for (name, child, _size, entry, _is_dir) in children {
        check_cancel(progress.cancel)?;
        let result = validate_name(&name).and_then(|()| {
            let target = if upload {
                join_remote_path(destination, &name)
            } else {
                Path::new(destination)
                    .join(&name)
                    .to_string_lossy()
                    .into_owned()
            };
            transfer_entry(
                provider,
                &child,
                &target,
                depth + 1,
                entry.as_ref(),
                progress,
                outcome,
            )
        });
        if let Err(error) = result {
            failed = true;
            outcome.items.push(RemoteTransferItem {
                source: child,
                destination: destination.into(),
                is_dir: false,
                status: if progress.cancel.load(Ordering::Relaxed) {
                    "cancelled"
                } else {
                    "failed"
                }
                .into(),
                bytes: 0,
                error: Some(error),
            });
        }
    }
    if failed {
        return Err("One or more items in this folder could not be transferred".into());
    }
    outcome.items.push(RemoteTransferItem {
        source: source.into(),
        destination: destination.into(),
        is_dir: true,
        status: "completed".into(),
        bytes: 0,
        error: None,
    });
    Ok(())
}

/// Transfers every source of `request`. A source that fails goes to
/// `retry_sources`; a cancel stops the transfer with `cancelled` set, which is
/// an outcome, not an error. `read_policy` is read at the start, before each
/// file and every 5 s while bytes flow.
pub fn transfer_entries(
    provider: &mut dyn RemoteProvider,
    request: &RemoteTransferRequest,
    cancel: &AtomicBool,
    observer: &dyn TransferObserver,
    read_policy: &dyn Fn() -> Policy,
) -> Result<RemoteTransferOutcome, String> {
    validate_request(request)?;
    let destination = if request.direction == "download" {
        fs::canonicalize(&request.destination)
            .map_err(|e| e.to_string())?
            .to_string_lossy()
            .into_owned()
    } else {
        normalize_remote_path(&request.destination)
    };
    if request.direction == "download" {
        sumafile_transfer::journal::recover_directory(Path::new(&destination))?;
    }
    let policy = read_policy();
    let mut progress = Progress {
        request,
        cancel,
        observer,
        bytes: 0,
        files: 0,
        current: "Preparing transfer".into(),
        last: Instant::now(),
        // Transfers running at once share the plugin's limit.
        limiter: RateLimit::in_group(
            policy.bandwidth_mib,
            sumafile_transfer::resources::RateGroup::process(),
        ),
        policy,
        policy_checked: Instant::now(),
        read_policy,
        file_start: 0,
        total_bytes: 0,
        total_files: 0,
    };
    progress.send("running");
    let mut outcome = RemoteTransferOutcome::default();
    for source in &request.sources {
        let name = if request.direction == "upload" {
            Path::new(source)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("")
        } else {
            source
                .trim_end_matches('/')
                .rsplit('/')
                .next()
                .unwrap_or("")
        };
        let target = if request.direction == "upload" {
            join_remote_path(&destination, name)
        } else {
            Path::new(&destination)
                .join(name)
                .to_string_lossy()
                .into_owned()
        };
        if let Err(error) = validate_name(name).and_then(|()| {
            transfer_entry(
                provider,
                source,
                &target,
                0,
                None,
                &mut progress,
                &mut outcome,
            )
        }) {
            outcome.retry_sources.push(source.clone());
            outcome.items.push(RemoteTransferItem {
                source: source.clone(),
                destination: target,
                is_dir: false,
                status: if cancel.load(Ordering::Relaxed) {
                    "cancelled"
                } else {
                    "failed"
                }
                .into(),
                bytes: 0,
                error: Some(error),
            });
        }
    }
    outcome.cancelled = cancel.load(Ordering::Relaxed);
    progress.send(if outcome.cancelled {
        "cancelled"
    } else if outcome.retry_sources.is_empty() {
        "completed"
    } else {
        "error"
    });
    Ok(outcome)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::DirectoryListing;
    use std::path::PathBuf;
    use std::sync::Arc;

    /// Ignores progress and tuning.
    struct Quiet;
    impl TransferObserver for Quiet {
        fn progress(&self, _: &TransferProgress) {}
        fn tuning(&self, _: &TransferTuning) {}
    }

    /// Hands every tuning update to a closure.
    struct OnTuning<F: Fn(&TransferTuning) + Sync>(F);
    impl<F: Fn(&TransferTuning) + Sync> TransferObserver for OnTuning<F> {
        fn progress(&self, _: &TransferProgress) {}
        fn tuning(&self, update: &TransferTuning) {
            (self.0)(update)
        }
    }

    pub(super) struct Fixture {
        pub(super) root: PathBuf,
    }
    impl Fixture {
        pub(super) fn new() -> Self {
            let root = std::env::temp_dir().join(format!(
                "sumafile-remote-test-{}",
                sumafile_transfer::ids::generate_transfer_operation_id()
            ));
            fs::create_dir_all(root.join("local")).unwrap();
            fs::create_dir(root.join("remote")).unwrap();
            Self { root }
        }
        fn local(&self) -> String {
            self.root.join("local").to_string_lossy().into_owned()
        }
        pub(super) fn provider(&self) -> DiskProvider {
            DiskProvider {
                root: self.root.join("remote"),
                fail_upload: false,
                fail_promote: false,
                transient_promote_failures: 0,
                commit_before_promote_error: false,
                truncate_download_bytes: None,
                mutate_local_during_upload: None,
                snapshot_local_during_download: None,
                transient_reconnect_failures: 0,
                permanent_reconnect_failure: false,
                cancel: None,
                latency: false,
                transient_failures: 0,
                attempts: 0,
                reconnects: 0,
                fail_stat_after_read: false,
                remove_after_read: false,
                corrupt_upload: false,
                listings: 0,
                stats: 0,
            }
        }
        fn request(&self, direction: &str, sources: Vec<String>) -> RemoteTransferRequest {
            RemoteTransferRequest {
                remote_session_id: "test".into(),
                direction: direction.into(),
                sources,
                destination: if direction == "upload" {
                    "/".into()
                } else {
                    self.local()
                },
                conflict_action: "replace".into(),
                operation_id: sumafile_transfer::ids::generate_transfer_operation_id(),
                finished_sources: Vec::new(),
            }
        }
    }
    impl Drop for Fixture {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
        }
    }

    pub(super) struct DiskProvider {
        root: PathBuf,
        fail_upload: bool,
        fail_promote: bool,
        transient_promote_failures: usize,
        commit_before_promote_error: bool,
        truncate_download_bytes: Option<usize>,
        mutate_local_during_upload: Option<(PathBuf, Vec<u8>)>,
        snapshot_local_during_download: Option<(PathBuf, Arc<std::sync::Mutex<Vec<String>>>)>,
        transient_reconnect_failures: usize,
        permanent_reconnect_failure: bool,
        cancel: Option<Arc<AtomicBool>>,
        latency: bool,
        transient_failures: usize,
        attempts: usize,
        reconnects: usize,
        fail_stat_after_read: bool,
        remove_after_read: bool,
        corrupt_upload: bool,
        listings: usize,
        stats: usize,
    }
    impl DiskProvider {
        fn path(&self, path: &str) -> PathBuf {
            self.root.join(path.trim_start_matches('/'))
        }
        fn entry(&self, path: &str) -> FileEntry {
            let meta = fs::symlink_metadata(self.path(path)).unwrap();
            FileEntry {
                name: path.rsplit('/').next().unwrap().into(),
                path: path.into(),
                is_dir: meta.is_dir(),
                is_symlink: meta.file_type().is_symlink(),
                is_hidden: false,
                is_system: false,
                size: meta.len(),
                modified: "".into(),
                extension: "".into(),
                permissions: None,
                symlink_target: None,
                git_status: None,
            }
        }
    }
    impl RemoteProvider for DiskProvider {
        fn stat(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
            self.stats += 1;
            if self.fail_stat_after_read && self.attempts > 0 {
                return Err("injected revalidation failure".into());
            }
            Ok(self.path(path).exists().then(|| self.entry(path)))
        }

        fn reconnect(&mut self) -> Result<(), crate::provider::RemoteTransferError> {
            self.reconnects += 1;
            if self.permanent_reconnect_failure {
                return Err(Failure::new("authentication rejected on reconnect", false));
            }
            if self.transient_reconnect_failures > 0 {
                self.transient_reconnect_failures -= 1;
                return Err(Failure::io(
                    "Reconnect remote",
                    "test-host",
                    std::io::Error::from(std::io::ErrorKind::TimedOut),
                ));
            }
            Ok(())
        }
        fn list_directory(&mut self, path: &str) -> Result<DirectoryListing, String> {
            self.listings += 1;
            let entries = fs::read_dir(self.path(path))
                .map_err(|e| e.to_string())?
                .map(|entry| {
                    entry
                        .map(|entry| {
                            self.entry(&join_remote_path(
                                path,
                                &entry.file_name().to_string_lossy(),
                            ))
                        })
                        .map_err(|e| e.to_string())
                })
                .collect::<Result<_, _>>()?;
            Ok(DirectoryListing {
                path: path.into(),
                parent: parent_remote_path(path),
                entries,
                is_network: true,
            })
        }
        fn create_directory(&mut self, path: &str, name: &str) -> Result<FileEntry, String> {
            let target = join_remote_path(path, name);
            fs::create_dir(self.path(&target)).map_err(|e| e.to_string())?;
            Ok(self.entry(&target))
        }
        fn rename_entry(&mut self, path: &str, name: &str) -> Result<FileEntry, String> {
            let target = join_remote_path(&parent_remote_path(path).unwrap(), name);
            if path.contains("sumafile-partial") {
                if self.fail_promote {
                    return Err("injected promotion failure".into());
                }
                if self.transient_promote_failures > 0 {
                    self.transient_promote_failures -= 1;
                    if self.commit_before_promote_error {
                        fs::rename(self.path(path), self.path(&target))
                            .map_err(|e| e.to_string())?;
                    }
                    return Err("transient promotion connection lost".into());
                }
            }
            fs::rename(self.path(path), self.path(&target)).map_err(|e| e.to_string())?;
            Ok(self.entry(&target))
        }
        fn delete_entries(&mut self, paths: &[String]) -> Result<Vec<String>, String> {
            for path in paths {
                fs::remove_file(self.path(path)).map_err(|e| e.to_string())?;
            }
            Ok(paths.to_vec())
        }
        fn download(
            &mut self,
            path: &str,
            destination: &mut dyn Write,
        ) -> Result<u64, crate::provider::RemoteTransferError> {
            self.attempts += 1;
            if let Some((dir, names)) = &self.snapshot_local_during_download {
                names.lock().unwrap().extend(
                    fs::read_dir(dir)
                        .unwrap()
                        .flatten()
                        .map(|entry| entry.file_name().to_string_lossy().into_owned()),
                );
            }
            if self.transient_failures > 0 {
                self.transient_failures -= 1;
                destination.write_all(b"bad partial").unwrap();
                return Err(Failure::io(
                    "Read remote",
                    path,
                    std::io::Error::from(std::io::ErrorKind::TimedOut),
                ));
            }
            if let Some(limit) = self.truncate_download_bytes {
                let bytes = fs::read(self.path(path)).map_err(|e| e.to_string())?;
                let slice = &bytes[..limit.min(bytes.len())];
                destination.write_all(slice).map_err(|e| e.to_string())?;
                destination.flush().map_err(|e| e.to_string())?;
                return Ok(slice.len() as u64);
            }
            let mut source = sumafile_transfer::test_io::DelayedIo::new(
                File::open(self.path(path)).map_err(|e| e.to_string())?,
                self.latency,
            );
            if let Some(cancel) = &self.cancel {
                let mut buffer = vec![0; TRANSFER_BUFFER_SIZE];
                let read = source.read(&mut buffer).unwrap();
                destination
                    .write_all(&buffer[..read])
                    .map_err(|e| e.to_string())?;
                cancel.store(true, Ordering::Relaxed);
            }
            let result = copy_stream(&mut source, destination);
            drop(source);
            if self.remove_after_read {
                fs::remove_file(self.path(path)).unwrap();
            }
            result
        }
        fn upload(
            &mut self,
            path: &str,
            source: &mut dyn Read,
        ) -> Result<u64, crate::provider::RemoteTransferError> {
            self.attempts += 1;
            let mut file = sumafile_transfer::test_io::DelayedIo::new(
                File::create(self.path(path)).map_err(|e| e.to_string())?,
                self.latency,
            );
            if self.transient_failures > 0 {
                self.transient_failures -= 1;
                file.write_all(b"bad partial").unwrap();
                return Err(Failure::io(
                    "Write remote",
                    path,
                    std::io::Error::from(std::io::ErrorKind::TimedOut),
                ));
            }
            if self.fail_upload {
                file.write_all(b"partial").unwrap();
                return Err("injected network failure".into());
            }
            let copied = copy_stream(source, &mut file)?;
            drop(file);
            if self.corrupt_upload {
                fs::write(self.path(path), vec![0u8; copied as usize]).unwrap();
            }
            if let Some((local_path, replacement)) = &self.mutate_local_during_upload {
                let before = fs::metadata(local_path).unwrap().modified().unwrap();
                fs::write(local_path, replacement).unwrap();
                // Windows stamps write times from a clock that can tick as coarsely as ~15 ms, so a rewrite right
                // after the copy may keep the old time and look unchanged to a metadata check (CI run
                // 42733344464). A real later edit has a later time: give the rewrite one deterministically.
                OpenOptions::new()
                    .write(true)
                    .open(local_path)
                    .unwrap()
                    .set_modified(before + Duration::from_secs(2))
                    .unwrap();
            }
            Ok(copied)
        }
    }

    /// Retry sends the whole folder again after one of its files failed.
    /// The files the earlier try brought are at the destination, and they
    /// are that try's own work, not a conflict: under "error" they kept the
    /// folder failing for ever, and under "keep-both" each got a second copy.
    #[test]
    fn a_retried_folder_leaves_alone_the_files_the_earlier_try_brought() {
        for action in ["error", "keep-both", "replace"] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            fs::create_dir(provider.path("/album")).unwrap();
            fs::write(provider.path("/album/a.txt"), b"a from the server").unwrap();
            fs::write(provider.path("/album/b.txt"), b"b from the server").unwrap();
            let local = Path::new(&fixture.local()).join("album");
            fs::create_dir(&local).unwrap();
            fs::write(local.join("a.txt"), b"a as the earlier try left it").unwrap();

            let mut request = fixture.request("download", vec!["/album".into()]);
            request.conflict_action = action.into();
            request.finished_sources = vec!["/album/a.txt".into()];
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &Policy::default,
            )
            .unwrap();

            assert!(
                outcome.retry_sources.is_empty(),
                "{action}: {:?}",
                outcome.items
            );
            assert_eq!(
                fs::read(local.join("a.txt")).unwrap(),
                b"a as the earlier try left it",
                "{action}"
            );
            assert_eq!(fs::read(local.join("b.txt")).unwrap(), b"b from the server");
            assert_eq!(fs::read_dir(&local).unwrap().count(), 2, "{action}");
            let earlier = outcome
                .items
                .iter()
                .find(|item| item.source == "/album/a.txt")
                .unwrap();
            assert_eq!(earlier.status, "skipped", "{action}");
        }
    }

    /// Only a file that is still there counts as brought: one removed since
    /// is fetched again. And a file the earlier try did not bring is a
    /// conflict as before.
    #[test]
    fn a_retry_still_brings_a_file_removed_since_and_still_refuses_a_real_conflict() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        fs::create_dir(provider.path("/album")).unwrap();
        fs::write(provider.path("/album/a.txt"), b"a from the server").unwrap();
        fs::write(provider.path("/album/b.txt"), b"b from the server").unwrap();
        let local = Path::new(&fixture.local()).join("album");
        fs::create_dir(&local).unwrap();
        fs::write(local.join("b.txt"), b"someone else's b").unwrap();

        let mut request = fixture.request("download", vec!["/album".into()]);
        request.conflict_action = "error".into();
        request.finished_sources = vec!["/album/a.txt".into()];
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();

        assert_eq!(fs::read(local.join("a.txt")).unwrap(), b"a from the server");
        assert_eq!(fs::read(local.join("b.txt")).unwrap(), b"someone else's b");
        assert_eq!(outcome.retry_sources, vec!["/album"]);
    }

    #[test]
    fn download_revalidation_failure_or_disappearance_preserves_original() {
        for missing in [false, true] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            fs::write(provider.path("/source"), b"new").unwrap();
            let local = Path::new(&fixture.local()).join("source");
            fs::write(&local, b"original").unwrap();
            provider.remove_after_read = missing;
            provider.fail_stat_after_read = !missing;
            let request = fixture.request("download", vec!["/source".into()]);
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &Policy::default,
            )
            .unwrap();
            assert_eq!(outcome.retry_sources, vec!["/source"]);
            assert_eq!(fs::read(&local).unwrap(), b"original");
            assert_eq!(fs::read_dir(fixture.local()).unwrap().count(), 1);
        }
    }

    /// A download is written under a hidden partial name, which has to lose
    /// the Hidden attribute before it gets its final name. Nothing cleared
    /// it: whether a downloaded file ended up hidden depended on what the
    /// drive did when the partial file was opened again to empty it.
    #[cfg(windows)]
    #[test]
    fn a_downloaded_file_is_not_hidden_on_the_first_try_or_after_a_retry() {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_HIDDEN: u32 = 0x2;
        for transient_failures in [0, 1] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            provider.transient_failures = transient_failures;
            fs::write(provider.path("/source"), b"downloaded").unwrap();
            let request = fixture.request("download", vec!["/source".into()]);
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &|| Policy {
                    retry_sleep_ms: 10,
                    ..Policy::default()
                },
            )
            .unwrap();
            assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
            let local = Path::new(&fixture.local()).join("source");
            assert_eq!(fs::read(&local).unwrap(), b"downloaded");
            assert_eq!(
                fs::metadata(&local).unwrap().file_attributes() & FILE_ATTRIBUTE_HIDDEN,
                0,
                "the download is hidden after {transient_failures} failed tries"
            );
        }
    }

    /// Downloads `/source` (holding "new") with "write directly" on and returns
    /// the names seen in the local folder while it ran.
    fn inplace_download_names(fixture: &Fixture) -> Vec<String> {
        let mut provider = fixture.provider();
        fs::write(provider.path("/source"), b"new").unwrap();
        let names = Arc::new(std::sync::Mutex::new(Vec::new()));
        provider.snapshot_local_during_download =
            Some((PathBuf::from(fixture.local()), names.clone()));
        let request = fixture.request("download", vec!["/source".into()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &|| Policy {
                inplace: true,
                ..Policy::default()
            },
        )
        .unwrap();
        assert!(outcome.retry_sources.is_empty());
        let names = names.lock().unwrap().clone();
        assert!(!names.is_empty(), "download never started");
        names
    }

    #[test]
    fn inplace_download_of_a_new_file_uses_no_temporary_name() {
        let fixture = Fixture::new();
        let local = Path::new(&fixture.local()).join("source");

        let names = inplace_download_names(&fixture);

        assert!(
            names.iter().all(|name| !name.ends_with(".sumafile-partial")
                && !name.ends_with(".sumafile-replace-backup")),
            "download used staging artifacts: {names:?}"
        );
        assert_eq!(fs::read(&local).unwrap(), b"new");
        assert_eq!(fs::read_dir(fixture.local()).unwrap().count(), 1);
    }

    /// Writing directly over an existing file empties it before the first
    /// byte arrives, so a failed download left neither file. A download that
    /// replaces a file goes through a temporary name whatever the setting.
    #[test]
    fn inplace_download_replaces_an_existing_file_through_a_temporary_name() {
        let fixture = Fixture::new();
        let local = Path::new(&fixture.local()).join("source");
        fs::write(&local, b"original").unwrap();

        let names = inplace_download_names(&fixture);

        assert!(
            names.iter().any(|name| name.ends_with(".sumafile-partial")),
            "the existing file was written over in place: {names:?}"
        );
        assert!(
            names.iter().any(|name| name == "source"),
            "the existing file was not there during the download: {names:?}"
        );
        assert_eq!(fs::read(&local).unwrap(), b"new");
        assert_eq!(fs::read_dir(fixture.local()).unwrap().count(), 1);
    }

    #[test]
    fn checksum_upload_detects_same_length_remote_corruption() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let local = Path::new(&fixture.local()).join("source");
        fs::write(&local, b"correct content").unwrap();
        fs::write(provider.path("/source"), b"original").unwrap();
        provider.corrupt_upload = true;
        let request = fixture.request("upload", vec![local.to_string_lossy().into_owned()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &|| Policy {
                check_mode: CheckMode::Checksum,
                ..Policy::default()
            },
        )
        .unwrap();
        assert_eq!(outcome.retry_sources.len(), 1);
        assert!(outcome
            .items
            .iter()
            .any(|item| item.error.as_ref().is_some_and(|e| e.contains("checksum"))));
        assert_eq!(fs::read(provider.path("/source")).unwrap(), b"original");
    }

    #[test]
    fn remote_retry_passes_are_bounded_and_stat_avoids_parent_listings() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        fs::write(provider.path("/source"), b"data").unwrap();
        provider.transient_failures = 3;
        let request = fixture.request("download", vec!["/source".into()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &|| Policy {
                low_level_retries: 2,
                high_level_retries: 2,
                retry_sleep_ms: 10,
                ..Policy::default()
            },
        )
        .unwrap();
        assert!(outcome.retry_sources.is_empty());
        assert_eq!(provider.attempts, 4);
        assert_eq!(provider.listings, 0);
        assert!(provider.stats >= 2);
        let mut retry = RetryPasses::new(&Policy {
            low_level_retries: 2,
            high_level_retries: 2,
            ..Policy::default()
        });
        for _ in 0..3 {
            assert!(retry.failed(Failure::new("first failure", true)).is_ok());
        }
        assert!(retry
            .failed(Failure::new("last failure", true))
            .unwrap_err()
            .contains("first failure"));
    }

    fn delayed_remote_transfer(upload: bool) {
        for mode in [
            Mode::Automatic,
            Mode::Conservative,
            Mode::Maximum,
            Mode::Manual,
        ] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            provider.latency = true;
            let bytes: Vec<u8> = (0..256 * 1024).map(|n| (n % 251) as u8).collect();
            let mut sources = Vec::new();
            for index in 0..3 {
                let name = format!("image-{index}.bin");
                let source = if upload {
                    fixture.root.join("local").join(&name)
                } else {
                    provider.path(&name)
                };
                fs::write(&source, &bytes).unwrap();
                sources.push(if upload {
                    source.to_string_lossy().into_owned()
                } else {
                    format!("/{name}")
                });
            }
            let request = fixture.request(if upload { "upload" } else { "download" }, sources);
            let policy = || Policy {
                mode,
                manual_concurrency: 16,
                bandwidth_mib: 0,
                ..Policy::default()
            };
            let snapshots = std::sync::Mutex::new(Vec::new());
            let started = Instant::now();
            let result = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &OnTuning(|update: &TransferTuning| snapshots.lock().unwrap().push(update.clone())),
                &policy,
            )
            .unwrap();
            assert!(result.retry_sources.is_empty());
            assert_eq!(provider.attempts, 3);
            assert_eq!(provider.reconnects, 0);
            assert!(snapshots
                .lock()
                .unwrap()
                .iter()
                .all(|s| !s.explanation.contains("safety limit")
                    && !s.explanation.contains("Retrying")));
            for index in 0..3 {
                let name = format!("image-{index}.bin");
                let output = if upload {
                    provider.path(&name)
                } else {
                    fixture.root.join("local").join(&name)
                };
                assert_eq!(fs::read(output).unwrap(), bytes);
            }
            eprintln!("latency remote upload={upload} mode={mode:?}: 3 files, exact contents, no hidden cap, {:.2}s", started.elapsed().as_secs_f64());
        }
    }

    #[test]
    fn native_upload_with_repeated_nas_write_and_flush_latency() {
        delayed_remote_transfer(true);
    }
    #[test]
    fn native_download_with_repeated_cold_cloud_read_latency() {
        delayed_remote_transfer(false);
    }

    #[test]
    fn native_custom_bandwidth_is_enforced_for_both_directions() {
        for upload in [true, false] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            let bytes = vec![19; 1024 * 1024];
            let local = fixture.root.join("local/limited.bin");
            let source = if upload {
                fs::write(&local, &bytes).unwrap();
                local.to_string_lossy().into_owned()
            } else {
                fs::write(provider.path("/limited.bin"), &bytes).unwrap();
                "/limited.bin".into()
            };
            let request = fixture.request(if upload { "upload" } else { "download" }, vec![source]);
            let policy = || Policy {
                mode: Mode::Manual,
                bandwidth_mib: 1,
                ..Policy::default()
            };
            let started = Instant::now();
            let result = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &policy,
            )
            .unwrap();
            assert!(result.retry_sources.is_empty());
            assert!(
                started.elapsed() >= Duration::from_millis(900),
                "Custom bandwidth was ignored"
            );
            assert!(
                started.elapsed() < Duration::from_secs(3),
                "Unexpected additional throttling"
            );
            let output = if upload {
                provider.path("/limited.bin")
            } else {
                local
            };
            assert_eq!(fs::read(output).unwrap(), bytes);
        }
    }

    #[test]
    fn remote_upload_and_download_restart_owned_partial_and_report_waiting() {
        for upload in [false, true] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            let bytes: Vec<u8> = (0..TRANSFER_BUFFER_SIZE + 17)
                .map(|n| (n % 253) as u8)
                .collect();
            let source = if upload {
                let local = fixture.root.join("local/photo.bin");
                fs::write(&local, &bytes).unwrap();
                local.to_string_lossy().into_owned()
            } else {
                fs::write(provider.path("/photo.bin"), &bytes).unwrap();
                "/photo.bin".into()
            };
            provider.transient_failures = 1;
            let request = fixture.request(if upload { "upload" } else { "download" }, vec![source]);
            let waiting = AtomicBool::new(false);
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &OnTuning(|update: &TransferTuning| {
                    if update.explanation.starts_with("Retrying failed I/O") {
                        waiting.store(true, Ordering::Relaxed);
                    }
                }),
                &Policy::default,
            )
            .unwrap();
            assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
            assert!(waiting.load(Ordering::Relaxed));
            assert_eq!(provider.attempts, 2);
            assert_eq!(provider.reconnects, 1);
            let output = if upload {
                provider.path("/photo.bin")
            } else {
                fixture.root.join("local/photo.bin")
            };
            assert_eq!(fs::read(output).unwrap(), bytes);
            assert!(fs::read_dir(&provider.root).unwrap().all(|e| !e
                .unwrap()
                .file_name()
                .to_string_lossy()
                .contains("partial")));
        }
    }

    #[test]
    fn remote_retry_wait_can_be_cancelled_without_promotion_or_reconnect() {
        for upload in [false, true] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            let local = fixture.root.join("local/photo.bin");
            fs::write(&local, b"original local").unwrap();
            fs::write(provider.path("/photo.bin"), b"original remote").unwrap();
            provider.transient_failures = 1;
            let mut request = fixture.request(
                if upload { "upload" } else { "download" },
                vec![if upload {
                    local.to_string_lossy().into_owned()
                } else {
                    "/photo.bin".into()
                }],
            );
            request.conflict_action = "replace".into();
            let cancel = AtomicBool::new(false);
            let result = transfer_entries(
                &mut provider,
                &request,
                &cancel,
                &OnTuning(|update: &TransferTuning| {
                    if update.explanation.starts_with("Retrying failed I/O") {
                        cancel.store(true, Ordering::Relaxed);
                    }
                }),
                &Policy::default,
            )
            .unwrap();
            assert!(result.cancelled);
            assert_eq!(provider.attempts, 1);
            assert_eq!(provider.reconnects, 0);
            assert_eq!(fs::read(&local).unwrap(), b"original local");
            assert_eq!(
                fs::read(provider.path("/photo.bin")).unwrap(),
                b"original remote"
            );
        }
    }

    #[test]
    fn folders_round_trip_including_empty_folders_and_large_files() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let local = fixture.root.join("local/site");
        fs::create_dir_all(local.join("empty")).unwrap();
        let bytes = vec![42; TRANSFER_BUFFER_SIZE * 17 + 3];
        fs::write(local.join("large.bin"), &bytes).unwrap();
        let request = fixture.request("upload", vec![local.to_string_lossy().into_owned()]);
        let uploaded = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();
        assert!(uploaded.retry_sources.is_empty());
        assert_eq!(uploaded.items.iter().filter(|i| !i.is_dir).count(), 1);
        assert_eq!(fs::read(provider.path("/site/large.bin")).unwrap(), bytes);
        fs::remove_file(local.join("large.bin")).unwrap();
        let downloaded = transfer_entries(
            &mut provider,
            &fixture.request("download", vec!["/site".into()]),
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();
        assert!(downloaded.retry_sources.is_empty());
        assert!(local.join("empty").is_dir());
        assert_eq!(fs::read(local.join("large.bin")).unwrap(), bytes);
    }

    #[test]
    fn interrupted_upload_and_failed_promotion_preserve_original_and_clean_staging() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let source = fixture.root.join("local/app.txt");
        fs::write(&source, b"new").unwrap();
        fs::write(provider.path("/app.txt"), b"original").unwrap();
        let request = fixture.request("upload", vec![source.to_string_lossy().into_owned()]);
        for fail_upload in [true, false] {
            provider.fail_upload = fail_upload;
            provider.fail_promote = !fail_upload;
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &|| Policy {
                    retry_sleep_ms: 10,
                    ..Policy::default()
                },
            )
            .unwrap();
            assert_eq!(outcome.retry_sources, request.sources);
            assert_eq!(fs::read(provider.path("/app.txt")).unwrap(), b"original");
            assert_eq!(fs::read_dir(&provider.root).unwrap().count(), 1);
        }
        provider.fail_promote = false;
        assert!(transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default
        )
        .unwrap()
        .retry_sources
        .is_empty());
        assert_eq!(fs::read(provider.path("/app.txt")).unwrap(), b"new");
    }

    #[test]
    fn cancelled_download_preserves_destination_and_reports_retry_sources() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let cancel = Arc::new(AtomicBool::new(false));
        provider.cancel = Some(cancel.clone());
        fs::write(
            provider.path("/large.bin"),
            vec![1; TRANSFER_BUFFER_SIZE * 3],
        )
        .unwrap();
        fs::write(fixture.root.join("local/large.bin"), b"original").unwrap();
        let request = fixture.request("download", vec!["/large.bin".into()]);
        let outcome =
            transfer_entries(&mut provider, &request, &cancel, &Quiet, &Policy::default).unwrap();
        assert!(outcome.cancelled);
        assert_eq!(outcome.retry_sources, request.sources);
        assert_eq!(
            fs::read(fixture.root.join("local/large.bin")).unwrap(),
            b"original"
        );
        assert_eq!(fs::read_dir(fixture.root.join("local")).unwrap().count(), 1);
    }

    #[test]
    fn conflict_policies_preserve_or_replace_only_the_selected_file() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        fs::write(provider.path("/a.txt"), b"new").unwrap();
        fs::write(fixture.root.join("local/a.txt"), b"old").unwrap();
        let mut request = fixture.request("download", vec!["/a.txt".into()]);
        for (policy, status) in [
            ("error", "failed"),
            ("skip", "skipped"),
            ("keep-both", "completed"),
        ] {
            request.conflict_action = policy.into();
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &Policy::default,
            )
            .unwrap();
            assert_eq!(outcome.items[0].status, status);
            assert_eq!(fs::read(fixture.root.join("local/a.txt")).unwrap(), b"old");
        }
        assert_eq!(
            fs::read(fixture.root.join("local/a (1).txt")).unwrap(),
            b"new"
        );
    }

    #[test]
    fn unsafe_names_cannot_escape_download_destination() {
        for name in [
            "..",
            "../escape",
            "a\\b",
            "C:stream",
            "NUL.txt",
            "COM1",
            "name.",
        ] {
            assert!(validate_name(name).is_err(), "{name}");
        }
        assert!(validate_name("photos 2026.jpg").is_ok());
    }

    #[test]
    fn stream_copy_never_requests_a_whole_file_buffer() {
        struct Generated {
            remaining: usize,
            largest_request: usize,
        }
        impl Read for Generated {
            fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
                self.largest_request = self.largest_request.max(buffer.len());
                let read = self.remaining.min(buffer.len());
                buffer[..read].fill(7);
                self.remaining -= read;
                Ok(read)
            }
        }
        let mut source = Generated {
            remaining: 128 * 1024 * 1024,
            largest_request: 0,
        };
        assert_eq!(
            copy_stream(&mut source, &mut std::io::sink()).unwrap(),
            128 * 1024 * 1024
        );
        assert!(source.largest_request <= TRANSFER_BUFFER_SIZE);
    }

    #[test]
    fn download_returning_eof_before_expected_remote_size_rejects_promotion() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        fs::write(provider.path("/truncated.bin"), b"0123456789abcdef").unwrap();
        let local_target = fixture.root.join("local/truncated.bin");
        fs::write(&local_target, b"existing-valid-destination").unwrap();

        // Provider returns Ok(5) (premature EOF) instead of expected 16 bytes
        provider.truncate_download_bytes = Some(5);

        let request = fixture.request("download", vec!["/truncated.bin".into()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();

        assert_eq!(outcome.retry_sources, vec!["/truncated.bin".to_string()]);
        assert_eq!(outcome.items[0].status, "failed");
        assert!(outcome.items[0]
            .error
            .as_deref()
            .unwrap_or("")
            .contains("Remote source size mismatch"));
        assert_eq!(
            fs::read(&local_target).unwrap(),
            b"existing-valid-destination"
        );
        assert_eq!(fs::read_dir(fixture.root.join("local")).unwrap().count(), 1);
    }

    #[test]
    fn upload_source_modified_during_transfer_rejects_promotion() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let local_source = fixture.root.join("local/mutable.txt");
        fs::write(&local_source, b"version-one").unwrap();
        fs::write(provider.path("/mutable.txt"), b"original-remote").unwrap();

        // Same-length modification during upload to ensure content/metadata check catches it
        provider.mutate_local_during_upload = Some((local_source.clone(), b"version-two".to_vec()));

        let request = fixture.request("upload", vec![local_source.to_string_lossy().into_owned()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();

        assert_eq!(outcome.retry_sources.len(), 1);
        assert_eq!(outcome.items[0].status, "failed");
        assert_eq!(
            fs::read(provider.path("/mutable.txt")).unwrap(),
            b"original-remote"
        );
        assert_eq!(fs::read_dir(&provider.root).unwrap().count(), 1);
    }

    #[test]
    fn temporary_reconnect_failure_continues_bounded_recovery() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let local_source = fixture.root.join("local/recover.bin");
        fs::write(&local_source, b"recoverable-payload").unwrap();

        // First upload attempt fails transiently, AND the first reconnect attempt also fails transiently!
        provider.transient_failures = 1;
        provider.transient_reconnect_failures = 1;

        let request = fixture.request("upload", vec![local_source.to_string_lossy().into_owned()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .unwrap();

        assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
        assert_eq!(provider.attempts, 2);
        assert_eq!(provider.reconnects, 2);
        assert_eq!(
            fs::read(provider.path("/recover.bin")).unwrap(),
            b"recoverable-payload"
        );
    }

    #[test]
    fn upload_finalization_recovers_from_transient_and_already_committed_rename_failures() {
        for committed_on_server in [false, true] {
            let fixture = Fixture::new();
            let mut provider = fixture.provider();
            let local_source = fixture.root.join("local/final.txt");
            fs::write(&local_source, b"new-remote-payload").unwrap();
            fs::write(provider.path("/final.txt"), b"old-remote-payload").unwrap();

            provider.transient_promote_failures = 1;
            provider.commit_before_promote_error = committed_on_server;

            let request =
                fixture.request("upload", vec![local_source.to_string_lossy().into_owned()]);
            let outcome = transfer_entries(
                &mut provider,
                &request,
                &AtomicBool::new(false),
                &Quiet,
                &Policy::default,
            )
            .unwrap();

            assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
            assert_eq!(provider.attempts, 1, "upload itself should not be repeated");
            assert_eq!(provider.reconnects, 1);
            assert_eq!(
                fs::read(provider.path("/final.txt")).unwrap(),
                b"new-remote-payload"
            );
            assert_eq!(fs::read_dir(&provider.root).unwrap().count(), 1);
        }
    }

    #[test]
    fn remote_transfer_honors_order_by_inplace_and_custom_retry_policy() {
        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let remote_dir = provider.path("/ordered");
        fs::create_dir_all(&remote_dir).unwrap();
        fs::write(remote_dir.join("z_large.bin"), vec![1u8; 4096]).unwrap();
        fs::write(remote_dir.join("a_small.bin"), vec![2u8; 256]).unwrap();
        fs::write(remote_dir.join("m_medium.bin"), vec![3u8; 1024]).unwrap();

        let request = fixture.request("download", vec!["/ordered".into()]);
        let policy = || Policy {
            order_by: OrderBy::SizeAsc,
            inplace: true,
            preallocate: false,
            flush_on_close: false,
            low_level_retries: 4,
            retry_sleep_ms: 25,
            ..Policy::default()
        };
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &policy,
        )
        .unwrap();
        assert!(outcome.retry_sources.is_empty());
        let file_sizes: Vec<u64> = outcome
            .items
            .iter()
            .filter(|i| !i.is_dir)
            .map(|i| i.bytes)
            .collect();
        assert_eq!(file_sizes, vec![256, 1024, 4096]);
    }

    /// Recovery scans the folder a download lands in. Passing the file path
    /// itself failed with "directory name is invalid" whenever it existed.
    /// (Ported from the service's single-file path, which the plugin does
    /// not keep: one source with `replace` over an existing file.)
    #[test]
    fn single_download_over_an_existing_file_succeeds() {
        let fixture = Fixture::new();
        fs::write(fixture.root.join("remote").join("file.txt"), b"remote").unwrap();
        let destination = fixture.root.join("local").join("file.txt");
        fs::write(&destination, b"stale").unwrap();

        let mut provider = fixture.provider();
        let request = fixture.request("download", vec!["/file.txt".into()]);
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &Quiet,
            &Policy::default,
        )
        .expect("download over an existing file");
        assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
        assert_eq!(fs::read(&destination).unwrap(), b"remote");
    }

    #[test]
    fn skipped_files_count_as_completed_in_transfer_progress() {
        struct Capture(std::sync::Mutex<Vec<TransferProgress>>);
        impl TransferObserver for Capture {
            fn progress(&self, update: &TransferProgress) {
                self.0.lock().unwrap().push(update.clone());
            }
            fn tuning(&self, _: &TransferTuning) {}
        }

        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let existing_payload = vec![b'a'; 1000];
        let fresh_payload = vec![b'b'; 500];
        fs::write(provider.path("/existing.bin"), &existing_payload).unwrap();
        fs::write(provider.path("/fresh.bin"), &fresh_payload).unwrap();
        fs::write(fixture.root.join("local/existing.bin"), b"keep").unwrap();

        let mut request = fixture.request(
            "download",
            vec!["/existing.bin".into(), "/fresh.bin".into()],
        );
        request.conflict_action = "skip".into();

        let capture = Capture(std::sync::Mutex::new(Vec::new()));
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &capture,
            &Policy::default,
        )
        .expect("download with skip should succeed");

        assert_eq!(outcome.items.len(), 2);
        assert_eq!(outcome.items[0].status, "skipped");
        assert_eq!(outcome.items[0].bytes, 0);
        assert_eq!(outcome.items[1].status, "completed");
        assert_eq!(outcome.items[1].bytes, 500);

        let updates = capture.0.into_inner().unwrap();
        let starting_fresh = updates
            .iter()
            .find(|u| u.status == "running" && u.current_item == "/fresh.bin")
            .expect("expected running update when starting second file");
        assert_eq!(starting_fresh.current, 1000);
        assert_eq!(starting_fresh.total, 1500);
        assert_eq!(starting_fresh.current_files, 1);
        assert_eq!(starting_fresh.total_files, 2);

        let completed = updates
            .iter()
            .find(|u| u.status == "completed")
            .expect("expected completed update");
        assert_eq!(completed.current, 1500);
        assert_eq!(completed.total, 1500);
        assert_eq!(completed.current_files, 2);
        assert_eq!(completed.total_files, 2);
    }

    /// An upload of a folder with folders in it counted each subfolder as a
    /// file and its directory entry's size as bytes to send, so a tree that
    /// went up whole ended at fewer files than its total.
    #[test]
    fn an_uploaded_tree_ends_with_every_file_counted_and_no_folder() {
        struct Capture(std::sync::Mutex<Vec<TransferProgress>>);
        impl TransferObserver for Capture {
            fn progress(&self, update: &TransferProgress) {
                self.0.lock().unwrap().push(update.clone());
            }
            fn tuning(&self, _: &TransferTuning) {}
        }

        let fixture = Fixture::new();
        let mut provider = fixture.provider();
        let local = Path::new(&fixture.local()).join("site");
        fs::create_dir_all(local.join("css").join("deep")).unwrap();
        fs::create_dir(local.join("empty")).unwrap();
        fs::write(local.join("index.html"), vec![1u8; 100]).unwrap();
        fs::write(local.join("css").join("a.css"), vec![2u8; 200]).unwrap();
        fs::write(local.join("css").join("deep").join("b.css"), vec![3u8; 300]).unwrap();
        let request = fixture.request("upload", vec![local.to_string_lossy().into_owned()]);

        let capture = Capture(std::sync::Mutex::new(Vec::new()));
        let outcome = transfer_entries(
            &mut provider,
            &request,
            &AtomicBool::new(false),
            &capture,
            &Policy::default,
        )
        .expect("the upload succeeds");

        assert!(outcome.retry_sources.is_empty(), "{:?}", outcome.items);
        let updates = capture.0.into_inner().unwrap();
        let completed = updates
            .iter()
            .find(|update| update.status == "completed")
            .expect("a completed update");
        assert_eq!(completed.current_files, 3);
        assert_eq!(completed.total_files, 3);
        assert_eq!(completed.current, 600);
        assert_eq!(completed.total, 600);
    }
}
