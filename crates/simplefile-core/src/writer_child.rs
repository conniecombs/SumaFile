//! Process lifetime for the service and its directly launched Windows writers.
//! The service installs the mode gate before opening its profile. Embedded
//! callers without a gate cannot launch a writer on Windows.
#[cfg(not(windows))]
use std::path::Path;

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub(crate) use windows::{spawn_installer, spawn_terminal, spawn_viewer, wait, Writer};

#[cfg(not(windows))]
pub(crate) type Writer = std::process::Child;

#[cfg(not(windows))]
pub(crate) fn spawn_viewer(application: &Path, file: &Path) -> Result<Writer, String> {
    std::process::Command::new(application)
        .arg(file)
        .spawn()
        .map_err(|error| format!("Failed to launch {}: {error}", application.display()))
}

#[cfg(not(windows))]
pub(crate) fn wait(mut child: Writer) -> bool {
    child.wait().is_ok()
}

#[cfg(not(windows))]
pub(crate) fn spawn_terminal(args: &[String]) -> Result<(), String> {
    std::process::Command::new("powershell")
        .args(args)
        .spawn()
        .map(|_| ())
        .map_err(|error| format!("Failed to launch terminal: {error}"))
}

#[cfg(windows)]
use std::os::windows::io::OwnedHandle;

#[cfg(windows)]
struct Mode {
    gate: OwnedHandle,
    installation: OwnedHandle,
    engine: bool,
}

#[cfg(windows)]
static PROCESS: std::sync::OnceLock<Mode> = std::sync::OnceLock::new();

/// Consume the non-inheritable gate once. Closing a service connection cannot
/// release it while a worker is still running. Windows closes it on exit.
#[cfg(windows)]
pub fn protect(gate: OwnedHandle, installation: OwnedHandle, engine: bool) -> Result<(), String> {
    PROCESS
        .set(Mode {
            gate,
            installation,
            engine,
        })
        .map_err(|_| "SumaFile writer mode was already selected".to_owned())
}

#[cfg(windows)]
fn ordinary_gate(mode: Option<&Mode>) -> Result<&Mode, String> {
    match mode {
        Some(mode) if !mode.engine => Ok(mode),
        _ => Err("Only an ordinary SumaFile service can launch another writer.".into()),
    }
}
