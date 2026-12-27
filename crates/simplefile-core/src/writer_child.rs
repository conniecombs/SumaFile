//! Process lifetime for the service and its directly launched Windows writers.
//! The service installs the mode gate before opening its profile. Embedded
//! callers without a gate cannot launch a writer on Windows.
use std::process::{Child, Command};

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

// Keep successful starts distinct from registration errors. The caller must
// still retain a running installer's payload and clean up an archive handoff.
pub(crate) struct Launch {
    pub child: Child,
    pub registration: Result<(), String>,
}

#[cfg(windows)]
fn ordinary_gate(mode: Option<&Mode>) -> Result<&Mode, String> {
    match mode {
        Some(mode) if !mode.engine => Ok(mode),
        _ => Err("Only an ordinary SumaFile service can launch another writer.".into()),
    }
}

pub(crate) fn spawn(command: &mut Command, label: &str) -> Result<Launch, String> {
    launch(command, label, true)
}

/// Setup must retain the account writer lease but take the exclusive
/// installation gate itself after the requesting process shuts down.
#[cfg(windows)]
pub(crate) fn spawn_installer(command: &mut Command) -> Result<Launch, String> {
    launch(command, "verified SumaFile installer", false)
}

fn launch(command: &mut Command, label: &str, _uses_installation: bool) -> Result<Launch, String> {
    #[cfg(windows)]
    let mode = ordinary_gate(PROCESS.get())?;
    let child = command
        .spawn()
        .map_err(|error| format!("Failed to launch {label}: {error}"))?;
    #[cfg(windows)]
    let registration = attach(&mode.gate, &child).and_then(|()| {
        if _uses_installation { attach(&mode.installation, &child) } else { Ok(()) }
    }).map_err(|error| {
        format!("Started {label} but could not register it as a writer. Close it before switching transfer modes. {error}")
    });
    #[cfg(not(windows))]
    let registration = Ok(());
    Ok(Launch {
        child,
        registration,
    })
}

#[cfg(windows)]
fn attach(gate: &OwnedHandle, child: &Child) -> std::io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::{DuplicateHandle, WAIT_OBJECT_0};
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, WaitForSingleObject};

    let process = child.as_raw_handle();
    let mut remote = std::ptr::null_mut();
    const SYNCHRONIZE: u32 = 0x0010_0000;
    // SAFETY: the gate and exact child process handles stay live. Only the
    // child owns the resulting handle, with no inheritance or signal rights.
    let copied = unsafe {
        DuplicateHandle(
            GetCurrentProcess(),
            gate.as_raw_handle(),
            process,
            &mut remote,
            SYNCHRONIZE,
            0,
            0,
        )
    };
    if copied != 0 {
        return Ok(());
    }
    let error = std::io::Error::last_os_error();
    // SAFETY: still the handle returned by spawn. A short-lived launcher
    // can have finished during the handoff.
    if unsafe { WaitForSingleObject(process, 250) } == WAIT_OBJECT_0 {
        return Ok(());
    }
    Err(error)
}

#[cfg(all(windows, test))]
mod tests {
    use super::*;
    use std::os::windows::io::FromRawHandle;
    use std::os::windows::process::CommandExt;
    use std::process::Stdio;
    use std::time::{Duration, Instant};
    use windows_sys::Win32::System::Threading::{CreateEventExW, OpenEventW, CREATE_NO_WINDOW};

    #[test]
    fn only_an_ordinary_child_retains_the_named_gate_after_handoff() {
        let name: Vec<_> = format!("SumaFile.WriterChild.Test.{}", std::process::id())
            .encode_utf16()
            .chain([0])
            .collect();
        let access = 0x0010_0000;
        // SAFETY: terminated name and default, non-inheritable attributes.
        let raw = unsafe { CreateEventExW(std::ptr::null(), name.as_ptr(), 0, access) };
        assert!(!raw.is_null());
        // SAFETY: CreateEventExW returned one owned, valid handle.
        let gate = unsafe { OwnedHandle::from_raw_handle(raw) };
        let mut mode = Mode {
            installation: gate.try_clone().unwrap(),
            gate,
            engine: true,
        };
        assert!(ordinary_gate(None).is_err());
        assert!(ordinary_gate(Some(&mode)).is_err());
        mode.engine = false;
        let gate = ordinary_gate(Some(&mode)).unwrap();
        let live = || {
            // SAFETY: the name is still live and each reference is closed
            // before checking the next transition.
            let raw = unsafe { OpenEventW(access, 0, name.as_ptr()) };
            if raw.is_null() {
                return false;
            }
            // SAFETY: the open succeeded and returned one owned handle.
            drop(unsafe { OwnedHandle::from_raw_handle(raw) });
            true
        };
        // Wait on an empty input pipe. No commands are sent to this child.
        let mut child = Command::new("cmd.exe")
            .args(["/d", "/q"])
            .creation_flags(CREATE_NO_WINDOW)
            .stdin(Stdio::piped())
            .stdout(Stdio::null())
            .spawn()
            .unwrap();
        attach(&gate.gate, &child).unwrap();
        drop(mode);
        assert!(live());
        drop(child.stdin.take());
        child.wait().unwrap();
        let end = Instant::now() + Duration::from_secs(3);
        while live() {
            assert!(Instant::now() < end, "writer lease survived child exit");
            std::thread::sleep(Duration::from_millis(10));
        }
    }
}
