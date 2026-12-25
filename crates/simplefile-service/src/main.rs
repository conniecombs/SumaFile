use simplefile_service::{pipe_path, serve_connection, SessionState};
use std::time::Instant;

#[tokio::main]
async fn main() {
    if let Err(error) = run().await {
        eprintln!("simplefile-service: {error}");
        std::process::exit(1);
    }
}

async fn run() -> Result<(), String> {
    let startup = Instant::now();
    let pilot = configure_profile()?;
    simplefile_service::logging::install();
    // How much to log is a stored setting. It is read beside the start, not
    // in it: the store may be opening for the first time.
    std::thread::spawn(|| {
        let setting = simplefile_core::settings_store::get_db_setting(
            simplefile_service::logging::LEVEL_SETTING_KEY.to_string(),
        )
        .ok()
        .flatten();
        simplefile_service::logging::apply_setting(setting.as_deref());
    });
    // Copies of archive entries opened more than a day ago, which their
    // programs may still hold. Swept on a thread of its own.
    if !pilot {
        simplefile_core::open_with::sweep_archive_open_temps_in_background();
    }
    // Only registers a provider; the media process starts when a thumbnail
    // or a preview first needs it.
    simplefile_service::media_provider::install();
    if let Some(profile) = sumafile_transfer::coordination::profile() {
        sumafile_transfer::resources::use_shared_budget(profile);
    }
    // Transfers keep, while they run, a list of the folders they write into;
    // one left by a transfer that did not end is what recovery at start
    // goes by. Without an app-data folder no lists are kept.
    sumafile_transfer::open_list::use_directory(
        sumafile_transfer::app_data::app_data_dir()
            .ok()
            .map(|root| root.join("transfers")),
    );
    // A file that a transfer replaces goes to the Recycle Bin, where its
    // drive has one.
    simplefile_service::recycler::install();
    let args = Args::parse(std::env::args().skip(1))?;
    let pipe = pipe_path(&args.pipe_name);
    eprintln!(
        "simplefile-service {} starting for {pipe}",
        simplefile_core::APP_DISPLAY_VERSION
    );

    let auth_token = read_required_auth_token()?;
    eprintln!(
        "simplefile-service startup auth-token-read total_ms={:.1}",
        startup.elapsed().as_secs_f64() * 1000.0
    );

    #[cfg(windows)]
    {
        use std::os::windows::io::RawHandle;

        let raw = create_service_pipe(&pipe)?;
        eprintln!(
            "simplefile-service startup pipe-created total_ms={:.1}",
            startup.elapsed().as_secs_f64() * 1000.0
        );
        let server = unsafe {
            tokio::net::windows::named_pipe::NamedPipeServer::from_raw_handle(raw as RawHandle)
        }
        .map_err(|error| format!("failed to register named pipe with tokio: {error}"))?;

        // Watch the host before waiting for it to connect: a host that dies
        // first must not leave the service parked on the pipe forever. The
        // handle is opened once, so a reused PID cannot pose as the host.
        // Dropped on shutdown, EOF and every error path, including a failed connect.
        let _monitor = args.parent_pid.and_then(|parent_pid| {
            let Some(parent) = open_parent_process(parent_pid) else {
                eprintln!(
                    "simplefile-service: cannot open parent process {parent_pid}; liveness monitor disabled"
                );
                return None;
            };
            ParentMonitor::start(parent)
        });

        eprintln!(
            "simplefile-service startup pipe-ready total_ms={:.1}",
            startup.elapsed().as_secs_f64() * 1000.0
        );

        server
            .connect()
            .await
            .map_err(|error| format!("waiting for client failed: {error}"))?;
        eprintln!(
            "simplefile-service startup client-connected total_ms={:.1}",
            startup.elapsed().as_secs_f64() * 1000.0
        );

        let state = SessionState {
            expected_token: Some(auth_token),
            ..SessionState::default()
        };
        let (reader, writer) = tokio::io::split(server);
        serve_connection(reader, writer, state).await?;
        Ok(())
    }

    #[cfg(not(windows))]
    {
        let _ = pipe;
        Err("simplefile-service requires Windows named pipes".to_string())
    }
}

// Check the explicit fixture root before opening settings or starting helpers.
// A missing pilot feature or a dropped launch flag must not authorize legacy RPCs.
fn configure_profile() -> Result<bool, String> {
    if std::env::var_os("SUMAFILE_COPY_PILOT_ID").is_some() {
        #[cfg(all(windows, feature = "local-copy-pilot"))]
        return simplefile_service::local_copy::configure().map(|()| true);
        #[cfg(not(all(windows, feature = "local-copy-pilot")))]
        return Err("This service build does not support the copy pilot".into());
    }
    if let Some(profile) = std::env::var_os(sumafile_transfer::app_data::APP_DATA_DIR_ENV) {
        let profile = std::path::Path::new(&profile);
        if profile
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case("profile"))
            && !matches!(std::fs::symlink_metadata(profile.join("local-copy.owner")),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound)
        {
            return Err("This profile is reserved for an isolated local copy".into());
        }
    }
    Ok(false)
}

/// A `SYNCHRONIZE` handle to the host process, opened once at startup.
#[cfg(windows)]
struct ParentProcess(windows_sys::Win32::Foundation::HANDLE);

// The handle is only ever waited on; moving it to the blocking pool is safe.
#[cfg(windows)]
unsafe impl Send for ParentProcess {}

#[cfg(windows)]
impl Drop for ParentProcess {
    fn drop(&mut self) {
        unsafe {
            windows_sys::Win32::Foundation::CloseHandle(self.0);
        }
    }
}

#[cfg(windows)]
fn open_parent_process(parent_pid: u32) -> Option<ParentProcess> {
    use windows_sys::Win32::System::Threading::{OpenProcess, PROCESS_SYNCHRONIZE};
    let handle = unsafe { OpenProcess(PROCESS_SYNCHRONIZE, 0, parent_pid) };
    if handle.is_null() {
        None
    } else {
        Some(ParentProcess(handle))
    }
}

/// True once the process behind the handle has exited. Waits at most
/// `timeout_ms`; the handle (not the PID) is what gets signalled, so this
/// cannot be fooled by PID reuse and does not mistake access errors for death.
#[cfg(all(windows, test))]
fn parent_has_exited(parent: &ParentProcess, timeout_ms: u32) -> bool {
    use windows_sys::Win32::Foundation::WAIT_OBJECT_0;
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    unsafe { WaitForSingleObject(parent.0, timeout_ms) == WAIT_OBJECT_0 }
}

/// A blocking task keeps the Tokio runtime alive until its wait completes.
/// Let the session wake that task even when the host is still running.
#[cfg(windows)]
struct ParentMonitor(std::sync::Arc<std::os::windows::io::OwnedHandle>);

#[cfg(windows)]
impl ParentMonitor {
    fn start(parent: ParentProcess) -> Option<Self> {
        use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
        use windows_sys::Win32::Foundation::WAIT_OBJECT_0;
        use windows_sys::Win32::System::Threading::{
            CreateEventW, WaitForMultipleObjects, INFINITE,
        };

        let event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        if event.is_null() {
            eprintln!(
                "simplefile-service: cannot start parent monitor: {}",
                std::io::Error::last_os_error()
            );
            return None;
        }
        // Both the session and the waiting task keep the event open.
        let monitor = Self(std::sync::Arc::new(unsafe {
            OwnedHandle::from_raw_handle(event)
        }));
        let finished = monitor.0.clone();
        tokio::task::spawn_blocking(move || {
            // Keep the parent handle owned by the task for the entire wait.
            let parent = parent;
            let handles = [finished.as_raw_handle(), parent.0];
            let result = unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, INFINITE) };
            if result == WAIT_OBJECT_0 + 1 {
                eprintln!("Parent process is no longer alive, exiting.");
                std::process::exit(0);
            }
            if result != WAIT_OBJECT_0 {
                eprintln!(
                    "simplefile-service: parent monitor failed: {}",
                    std::io::Error::last_os_error()
                );
            }
        });
        Some(monitor)
    }
}

#[cfg(windows)]
impl Drop for ParentMonitor {
    fn drop(&mut self) {
        use std::os::windows::io::AsRawHandle;
        unsafe { windows_sys::Win32::System::Threading::SetEvent(self.0.as_raw_handle()) };
    }
}

fn read_required_auth_token() -> Result<String, String> {
    let mut token = String::new();
    std::io::stdin()
        .read_line(&mut token)
        .map_err(|error| format!("failed to read auth token from stdin: {error}"))?;
    let token = token.trim().to_string();
    if token.is_empty() {
        return Err("auth token is required on stdin; refusing to listen".to_string());
    }
    Ok(token)
}

/// The pipe, created for the current user alone. The descriptor is given at
/// creation: applied after it, it left a moment in which the pipe had the
/// default descriptor, and another user could take its one instance.
#[cfg(windows)]
fn create_service_pipe(pipe: &str) -> Result<windows_sys::Win32::Foundation::HANDLE, String> {
    use windows_sys::Win32::Foundation::INVALID_HANDLE_VALUE;
    use windows_sys::Win32::Security::SECURITY_ATTRIBUTES;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, PIPE_ACCESS_DUPLEX,
    };
    use windows_sys::Win32::System::Pipes::{
        CreateNamedPipeW, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
    };

    let descriptor = CreatorOnly::new()?;
    let attributes = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: descriptor.0,
        bInheritHandle: 0,
    };
    let pipe_wide: Vec<u16> = pipe.encode_utf16().chain(std::iter::once(0)).collect();
    let raw = unsafe {
        CreateNamedPipeW(
            pipe_wide.as_ptr(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS | PIPE_WAIT,
            1,
            65536,
            65536,
            0,
            &attributes,
        )
    };
    if raw == INVALID_HANDLE_VALUE {
        return Err(format!(
            "failed to create named pipe {pipe}: {}",
            std::io::Error::last_os_error()
        ));
    }
    Ok(raw)
}

/// A security descriptor that grants the current user everything and
/// nobody else anything; freed on drop.
#[cfg(windows)]
struct CreatorOnly(windows_sys::Win32::Security::PSECURITY_DESCRIPTOR);

#[cfg(windows)]
impl CreatorOnly {
    fn new() -> Result<Self, String> {
        use windows_sys::Win32::Security::Authorization::ConvertStringSecurityDescriptorToSecurityDescriptorW;

        let sddl = format!("D:P(A;;GA;;;{})", current_user_sid()?);
        let sddl_wide: Vec<u16> = sddl.encode_utf16().chain(std::iter::once(0)).collect();
        let mut descriptor = std::ptr::null_mut();
        if unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl_wide.as_ptr(),
                1,
                &mut descriptor,
                std::ptr::null_mut(),
            )
        } == 0
        {
            return Err("failed to build creator-only security descriptor".to_string());
        }
        Ok(Self(descriptor))
    }
}

#[cfg(windows)]
impl Drop for CreatorOnly {
    fn drop(&mut self) {
        unsafe { windows_sys::Win32::Foundation::LocalFree(self.0.cast()) };
    }
}

/// The current user's SID, as a string.
#[cfg(windows)]
fn current_user_sid() -> Result<String, String> {
    use windows_sys::Win32::Foundation::{CloseHandle, LocalFree, HANDLE};
    use windows_sys::Win32::Security::Authorization::ConvertSidToStringSidW;
    use windows_sys::Win32::Security::{GetTokenInformation, TokenUser, TOKEN_QUERY, TOKEN_USER};
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    unsafe {
        let mut token: HANDLE = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err("failed to open process token for pipe DACL".to_string());
        }
        let mut needed = 0u32;
        GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed);
        let mut buffer = vec![0u8; needed.max(1) as usize];
        let queried = GetTokenInformation(
            token,
            TokenUser,
            buffer.as_mut_ptr().cast(),
            needed,
            &mut needed,
        );
        CloseHandle(token);
        if queried == 0 {
            return Err("failed to query process user SID for pipe DACL".to_string());
        }
        let user = &*(buffer.as_ptr() as *const TOKEN_USER);
        let mut sid_string = std::ptr::null_mut();
        if ConvertSidToStringSidW(user.User.Sid, &mut sid_string) == 0 {
            return Err("failed to convert user SID for pipe DACL".to_string());
        }
        let mut len = 0usize;
        while *sid_string.add(len) != 0 {
            len += 1;
        }
        let sid = String::from_utf16_lossy(std::slice::from_raw_parts(sid_string, len));
        LocalFree(sid_string.cast());
        Ok(sid)
    }
}

#[derive(Debug)]
struct Args {
    pipe_name: String,
    parent_pid: Option<u32>,
}

impl Args {
    fn parse(args: impl IntoIterator<Item = String>) -> Result<Self, String> {
        let mut pipe_name = format!("SumaFile.dev.{}", std::process::id());
        let mut parent_pid = None;
        let mut items = args.into_iter();
        while let Some(arg) = items.next() {
            match arg.as_str() {
                "--pipe-name" => {
                    pipe_name = items
                        .next()
                        .ok_or_else(|| "missing value for --pipe-name".to_string())?;
                }
                "--auth-token" => {
                    return Err(
                        "--auth-token is no longer accepted; write the token to stdin".to_string(),
                    );
                }
                "--parent-pid" => {
                    let value = items
                        .next()
                        .ok_or_else(|| "missing value for --parent-pid".to_string())?;
                    parent_pid = Some(
                        value
                            .parse::<u32>()
                            .map_err(|e| format!("invalid --parent-pid value: {e}"))?,
                    );
                }
                "--help" | "-h" => {
                    eprintln!("Usage: simplefile-service [--pipe-name NAME] [--parent-pid PID]");
                    std::process::exit(0);
                }
                other => return Err(format!("unknown argument: {other}")),
            }
        }
        Ok(Self {
            pipe_name,
            parent_pid,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::Args;

    #[cfg(windows)]
    #[test]
    fn exited_parent_is_detected_through_its_handle() {
        let mut child = std::process::Command::new("cmd")
            .args(["/c", "exit 0"])
            .spawn()
            .expect("spawn child");
        let parent = super::open_parent_process(child.id()).expect("open child process");
        child.wait().expect("child exits");
        assert!(super::parent_has_exited(&parent, 2000));
    }

    #[cfg(windows)]
    #[test]
    fn live_parent_is_not_reported_exited() {
        let parent = super::open_parent_process(std::process::id()).expect("open self");
        assert!(!super::parent_has_exited(&parent, 50));
    }

    /// The pipe grants the current user, and only them, from the moment it
    /// exists: there is no later step that would leave a moment open.
    #[cfg(windows)]
    #[test]
    fn the_service_pipe_is_created_for_its_user_alone() {
        use windows_sys::Win32::Foundation::{CloseHandle, LocalFree};
        use windows_sys::Win32::Security::Authorization::{
            ConvertSecurityDescriptorToStringSecurityDescriptorW, GetSecurityInfo, SE_KERNEL_OBJECT,
        };
        use windows_sys::Win32::Security::DACL_SECURITY_INFORMATION;

        let name = format!(r"\\.\pipe\SumaFile.test.dacl.{}", std::process::id());
        let pipe = super::create_service_pipe(&name).expect("the pipe is created");
        let mut descriptor = std::ptr::null_mut();
        let found = unsafe {
            GetSecurityInfo(
                pipe,
                SE_KERNEL_OBJECT,
                DACL_SECURITY_INFORMATION,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut descriptor,
            )
        };
        assert_eq!(found, 0, "GetSecurityInfo");
        let mut text = std::ptr::null_mut();
        let mut len = 0u32;
        let converted = unsafe {
            ConvertSecurityDescriptorToStringSecurityDescriptorW(
                descriptor,
                1,
                DACL_SECURITY_INFORMATION,
                &mut text,
                &mut len,
            )
        };
        assert_ne!(
            converted, 0,
            "ConvertSecurityDescriptorToStringSecurityDescriptorW"
        );
        let sddl = unsafe {
            let mut end = 0usize;
            while *text.add(end) != 0 {
                end += 1;
            }
            String::from_utf16_lossy(std::slice::from_raw_parts(text, end))
        };
        unsafe {
            LocalFree(text.cast());
            LocalFree(descriptor);
            CloseHandle(pipe);
        }

        assert!(sddl.starts_with("D:P"), "{sddl}");
        assert_eq!(sddl.matches("(A;").count(), 1, "{sddl}");
        assert_eq!(sddl.matches("(").count(), 1, "{sddl}");
        // Windows writes an account it has a short name for by that name
        // (`LA` for the built-in Administrator the CI runs as), so the two
        // are compared as SIDs, not as text.
        let trustee = sddl
            .trim_end_matches(')')
            .rsplit(';')
            .next()
            .expect("the entry names its account");
        assert!(
            same_account(trustee, &super::current_user_sid().unwrap()),
            "{sddl}"
        );
    }

    #[cfg(windows)]
    fn same_account(left: &str, right: &str) -> bool {
        use windows_sys::Win32::Foundation::LocalFree;
        use windows_sys::Win32::Security::Authorization::ConvertStringSidToSidW;
        use windows_sys::Win32::Security::{EqualSid, PSID};

        let sid = |text: &str| -> PSID {
            let wide: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
            let mut sid: PSID = std::ptr::null_mut();
            let converted = unsafe { ConvertStringSidToSidW(wide.as_ptr(), &mut sid) };
            assert_ne!(converted, 0, "{text} is not an account");
            sid
        };
        let (left, right) = (sid(left), sid(right));
        let same = unsafe { EqualSid(left, right) } != 0;
        unsafe {
            LocalFree(left);
            LocalFree(right);
        }
        same
    }

    #[test]
    fn rejects_auth_token_cli_flag() {
        let error = Args::parse(["--auth-token".to_string(), "secret".to_string()]).unwrap_err();
        assert!(error.contains("stdin"), "{error}");
    }
}
