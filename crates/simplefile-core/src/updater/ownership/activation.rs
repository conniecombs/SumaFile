//! The private Setup service is the only launcher for a checked handoff.
//! Registration has just replaced the generated uninstaller. The signed
//! contents, component choices and physical installation must still match.
use super::{
    bind_selection, configured_public_key, inventory, rollback::Previous, Admission, Registration,
};
use crate::updater::{checkpoint, files::invalid, validate_sha256};
use crate::utils::hex_encode;
use std::io;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::Path;
use std::process::{Command, Stdio};
use windows_sys::Win32::Foundation::{ERROR_ALREADY_EXISTS, WAIT_OBJECT_0, WAIT_TIMEOUT};
use windows_sys::Win32::System::Threading::{
    CreateEventW, WaitForMultipleObjects, WaitForSingleObject,
};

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

pub(super) struct Generation<'a> {
    installed: inventory::Installation<'a>,
    previous: Option<Previous<'a>>,
}

impl Generation<'_> {
    pub(super) fn verify_membership(&self) -> io::Result<()> {
        self.installed.verify_membership()?;
        if let Some(previous) = &self.previous {
            previous.files.verify_retained()?;
        }
        Ok(())
    }
}

impl Registration {
    pub(super) fn generation<'a>(
        &'a self,
        trial: &'a inventory::Trial<'_>,
        key: &str,
        check: Check<'_>,
    ) -> Option<Generation<'a>> {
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
        let previous = if let Some(expected) = proof {
            let previous = Previous::open(&trial.previous, self, key)?;
            if bind_selection(
                &installed.activation_proof().ok()?,
                &previous.files.source_proof().ok()?,
            ) != expected
            {
                return None;
            }
            Some(previous)
        } else {
            None
        };
        Some(Generation {
            installed,
            previous,
        })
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
pub fn activate_setup(checkpoint: &str, proof: &str) -> Result<Activation, String> {
    validate_sha256(proof).map_err(|_| INVALID)?;
    let key = configured_public_key().ok_or(INVALID)?;
    let service = std::env::current_exe().map_err(|_| INVALID)?;
    let trial =
        inventory::Trial::open(service.parent().ok_or(INVALID)?, key).map_err(|_| INVALID)?;
    let owner = Registration::read().ok_or(INVALID)?;
    let generation = owner
        .generation(&trial, key, Check::Activation(proof))
        .ok_or(INVALID)?;
    let root = Path::new(&owner.location);
    let desktop = root.join("SumaFile.exe");
    let database = checkpoint::verify_installed_readers(&desktop, checkpoint)?;
    let mut app = Command::new(desktop);
    app.current_dir(root)
        .env_remove("SIMPLEFILE_SERVICE_PATH")
        .env("SIMPLEFILE_METADATA_DB", &database);
    trial.verify_membership().map_err(|_| INVALID)?;
    generation.verify_membership().map_err(|_| INVALID)?;
    let result = checked_startup(&owner, &generation.installed, Registration::read, || {
        await_startup(&mut app, checkpoint, 150_000)
    })?;
    trial.verify_membership().map_err(|_| INVALID)?;
    generation.verify_membership().map_err(|_| INVALID)?;
    match result {
        Startup::Ready => Ok(Activation::Started),
        Startup::FailedExit => {
            generation.previous.ok_or(INVALID)?.select(
                &owner,
                generation.installed,
                key,
                &database,
            )?;
            Ok(Activation::Restored)
        }
    }
}

pub enum Activation {
    Started,
    Restored,
}

#[derive(Debug, PartialEq, Eq)]
enum Startup {
    Ready,
    FailedExit,
}

// The first writable session can change the workspace legitimately. Recheck
// only the pinned installation and registration once the UI is ready.
pub(super) fn checked_startup<T>(
    owner: &Registration,
    installed: &inventory::Installation<'_>,
    read: impl Fn() -> Option<Registration>,
    start: impl FnOnce() -> io::Result<T>,
) -> Result<T, String> {
    let confirm = || {
        installed.verify_membership().map_err(|_| INVALID)?;
        (read().as_ref() == Some(owner))
            .then_some(())
            .ok_or(INVALID)
    };
    confirm()?;
    let result = start().map_err(|e| format!("SumaFile startup was not confirmed: {e}"))?;
    confirm()?;
    Ok(result)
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

fn await_startup(app: &mut Command, checkpoint: &str, timeout_ms: u32) -> io::Result<Startup> {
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
    if result == WAIT_TIMEOUT {
        return Err(io::ErrorKind::TimedOut.into());
    }
    if result == WAIT_OBJECT_0 + 2 && child.try_wait()?.is_none() {
        return Ok(Startup::Ready);
    }
    // A Failed signal can mean a live error window or an ordinary close.
    // Wait briefly for this exact child. A concurrently signalled Ready
    // can be hidden by the process handle's lower index, so test it again.
    if (result == WAIT_OBJECT_0 || result == WAIT_OBJECT_0 + 1)
        // SAFETY: both handles are owned through the end of this function.
        && unsafe { WaitForSingleObject(child.as_raw_handle(), 2_000) } == WAIT_OBJECT_0
        && !child.wait()?.success()
        && unsafe { WaitForSingleObject(ready.as_raw_handle(), 0) } == WAIT_TIMEOUT
    {
        return Ok(Startup::FailedExit);
    }
    Err(io::Error::other("Desktop startup was not confirmed"))
}
