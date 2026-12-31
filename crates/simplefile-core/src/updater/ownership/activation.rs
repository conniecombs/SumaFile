//! The private Setup service is the only launcher for a checked handoff.
//! Registration has just replaced the generated uninstaller. The signed
//! contents, component choices and physical installation must still match.
use super::{configured_public_key, inventory, Admission, Registration};
use crate::updater::{checkpoint, files::invalid, validate_sha256};
use crate::utils::hex_encode;
use std::io;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::Path;
use std::process::{Command, Stdio};
use windows_sys::Win32::Foundation::{ERROR_ALREADY_EXISTS, WAIT_OBJECT_0, WAIT_TIMEOUT};
use windows_sys::Win32::System::Threading::{CreateEventW, WaitForMultipleObjects};

#[cfg(test)]
mod tests;

pub(in crate::updater) const ACTIVATION_ENV: &str = "SUMAFILE_SETUP_ACTIVATION";
const INVALID: &str = "Could not confirm the registered SumaFile installation.";

// Repair is an explicit manual install. It can only attest to a pending
// installation and never supplies proof for a desktop launch.
pub(super) enum Check<'a> {
    Registration(&'a str),
    Repair,
    Activation(&'a str),
}

impl Registration {
    pub(super) fn generation(
        &self,
        trial: &inventory::Trial<'_>,
        key: &str,
        check: Check<'_>,
    ) -> Option<inventory::Installation<'_>> {
        let root = self.checked_folder(Some(Path::new(&self.location)))?;
        let (admission, proof) = match check {
            Check::Registration(proof) => (Admission::Pending, Some(proof)),
            Check::Repair => (Admission::Pending, None),
            Check::Activation(proof) => (Admission::Current, Some(proof)),
        };
        let installed =
            inventory::Installation::open(root, &self.version, self.choices, key, admission)
                .ok()?;
        if !installed.matches_trial(trial) {
            return None;
        }
        if let Some(expected) = proof {
            if installed.activation_proof().ok()? != expected {
                return None;
            }
        }
        Some(installed)
    }
}

/// Still under exclusive maintenance. A successful result authorizes
/// Setup to remove only the empty pending directory.
pub fn verify_setup_registration(checkpoint: &str, proof: &str) -> Result<(), String> {
    validate_sha256(proof).map_err(|_| INVALID)?;
    let workspace = checkpoint::StoppedWorkspace::open(checkpoint)?;
    confirm_pending(Check::Registration(proof), || workspace.verify())
}

pub fn verify_setup_repair() -> Result<(), String> {
    confirm_pending(Check::Repair, || Ok(()))
}

fn confirm_pending(
    check: Check<'_>,
    verify: impl FnOnce() -> Result<(), String>,
) -> Result<(), String> {
    let key = configured_public_key().ok_or(INVALID)?;
    let service = std::env::current_exe().map_err(|_| INVALID)?;
    let trial =
        inventory::Trial::open(service.parent().ok_or(INVALID)?, key).map_err(|_| INVALID)?;
    let owner = Registration::read().ok_or(INVALID)?;
    let installed = owner.generation(&trial, key, check).ok_or(INVALID)?;
    verify()?;
    trial.verify_membership().map_err(|_| INVALID)?;
    installed.verify_membership().map_err(|_| INVALID)?;
    if Registration::read().as_ref() != Some(&owner) {
        return Err(INVALID.into());
    }
    Ok(())
}

/// Run only after Setup releases exclusive maintenance. No path or command
/// is accepted from the command line. An unsuccessful launch is never retried.
pub fn activate_setup(checkpoint: &str, proof: &str) -> Result<(), String> {
    validate_sha256(proof).map_err(|_| INVALID)?;
    let key = configured_public_key().ok_or(INVALID)?;
    let service = std::env::current_exe().map_err(|_| INVALID)?;
    let trial =
        inventory::Trial::open(service.parent().ok_or(INVALID)?, key).map_err(|_| INVALID)?;
    let owner = Registration::read().ok_or(INVALID)?;
    let installed = owner
        .generation(&trial, key, Check::Activation(proof))
        .ok_or(INVALID)?;
    let root = Path::new(&owner.location);
    let desktop = root.join("SumaFile.exe");
    let database = checkpoint::verify_installed_readers(&desktop, checkpoint)?;
    let mut app = Command::new(desktop);
    app.current_dir(root)
        .env_remove("SIMPLEFILE_SERVICE_PATH")
        .env("SIMPLEFILE_METADATA_DB", database);
    trial.verify_membership().map_err(|_| INVALID)?;
    checked_startup(&owner, &installed, Registration::read, || {
        await_startup(&mut app, checkpoint, 150_000)
    })?;
    trial.verify_membership().map_err(|_| INVALID.into())
}

// The first writable session can change the workspace legitimately. Recheck
// only the pinned installation and registration once the UI is ready.
pub(super) fn checked_startup(
    owner: &Registration,
    installed: &inventory::Installation<'_>,
    read: impl Fn() -> Option<Registration>,
    start: impl FnOnce() -> io::Result<()>,
) -> Result<(), String> {
    let confirm = || {
        installed.verify_membership().map_err(|_| INVALID)?;
        (read().as_ref() == Some(owner))
            .then_some(())
            .ok_or(INVALID)
    };
    confirm()?;
    start().map_err(|e| format!("SumaFile startup was not confirmed: {e}"))?;
    confirm()?;
    Ok(())
}

fn create_signal(token: &str, name: &str) -> io::Result<OwnedHandle> {
    let wide: Vec<_> = format!("Local\\SumaFile.SetupActivation.v1.{token}.{name}\0")
        .encode_utf16()
        .collect();
    // SAFETY: the name is NUL-terminated. The new manual-reset event has
    // default security and cannot be inherited by the child.
    let raw = unsafe { CreateEventW(std::ptr::null(), 1, 0, wide.as_ptr()) };
    let status = io::Error::last_os_error();
    if raw.is_null() {
        return Err(status);
    }
    // SAFETY: the non-null event handle is owned exactly once.
    let event = unsafe { OwnedHandle::from_raw_handle(raw) };
    if status.raw_os_error() == Some(ERROR_ALREADY_EXISTS as i32) {
        return Err(status);
    }
    Ok(event)
}

fn await_startup(app: &mut Command, checkpoint: &str, timeout_ms: u32) -> io::Result<()> {
    let mut bytes = [0; 16];
    getrandom::fill(&mut bytes).map_err(|_| invalid())?;
    if bytes == [0; 16] {
        return Err(invalid());
    }
    let token = hex_encode(bytes);
    let ready = create_signal(&token, "Ready")?;
    let failed = create_signal(&token, "Failed")?;
    // Keep Setup's output handles private. Closing the waiter's process
    // handle never terminates a slow desktop or its file operations.
    let mut child = app
        .env(ACTIVATION_ENV, format!("{token}:{checkpoint}"))
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let handles = [
        child.as_raw_handle(),
        failed.as_raw_handle(),
        ready.as_raw_handle(),
    ];
    // SAFETY: all handles remain open until the wait returns. Exit and
    // failure take precedence over readiness if several are signalled.
    let result =
        unsafe { WaitForMultipleObjects(handles.len() as u32, handles.as_ptr(), 0, timeout_ms) };
    if result == WAIT_OBJECT_0 + 2 && child.try_wait()?.is_none() {
        Ok(())
    } else if result == WAIT_TIMEOUT {
        Err(io::ErrorKind::TimedOut.into())
    } else {
        Err(io::Error::other("Desktop exited or failed during startup"))
    }
}
