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
    // This mode can only return a readiness result. It never starts a
    // service, opens a pipe, logs to the profile or initializes metadata.
    #[cfg(windows)]
    if let Some(mode) = std::env::args_os().nth(1).filter(|arg| {
        arg.to_str()
            .is_some_and(|s| s.starts_with("--verify-setup-"))
    }) {
        use simplefile_core::updater;
        let mut args = std::env::args_os().skip(2);
        let value = args.next();
        simplefile_service::writer_mode::protect_process(false)?;
        return match (mode.to_str(), value.as_deref(), args.next()) {
            (Some("--verify-setup-checkpoint"), Some(v), None) => {
                updater::verify_setup_checkpoint(v.to_str().ok_or("Invalid Setup checkpoint.")?)
            }
            (Some("--verify-setup-trial"), Some(v), None) => {
                updater::verify_setup_trial(v.to_str().ok_or("Invalid Setup checkpoint.")?)
            }
            (Some("--verify-setup-source"), Some(v), None) => {
                updater::verify_setup_source(v.to_str().ok_or("Invalid Setup source.")?)
            }
            (Some("--verify-setup-inventory"), None, None) => updater::verify_setup_inventory(),
            _ => Err("Invalid Setup verification arguments.".into()),
        };
    }
    let args = Args::parse(std::env::args().skip(1))?;
    // Both restricted roles still have to pass their independent profile
    // checks below. Neither marker permits ordinary dispatch in engine mode.
    #[cfg(windows)]
    if args.explorer_browser && std::env::var_os("SUMAFILE_BACKGROUND_BROWSER").is_some() {
        simplefile_service::writer_mode::protect_background()?;
    } else {
        simplefile_service::writer_mode::protect_process(
            args.explorer_browser || std::env::var_os("SUMAFILE_COPY_PILOT_ID").is_some(),
        )?;
    }
    let _browser_pins = check_browser_profile(args.explorer_browser)?;
    let pilot = configure_profile()?;
    simplefile_service::logging::install();
    // Reading the normal log setting can create or migrate a metadata DB
    // on a detached thread. Neither restricted role owns that startup work.
    if !pilot && !args.explorer_browser {
        std::thread::spawn(|| {
            let setting = simplefile_core::settings_store::get_db_setting(
                simplefile_service::logging::LEVEL_SETTING_KEY.to_string(),
            )
            .ok()
            .flatten();
            simplefile_service::logging::apply_setting(setting.as_deref());
        });
        simplefile_core::open_with::sweep_archive_open_temps_in_background();
        simplefile_service::media_provider::install();
        simplefile_service::recycler::install();
    }
    if !args.explorer_browser {
        if let Some(profile) = sumafile_transfer::coordination::profile() {
            sumafile_transfer::resources::use_shared_budget(profile);
        }
        // The transfer worker owns its active-folder records. A browser
        // cannot start transfers and must not initialize their storage.
        sumafile_transfer::open_list::use_directory(
            sumafile_transfer::app_data::app_data_dir()
                .ok()
                .map(|root| root.join("transfers")),
        );
    }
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
            explorer_browser: args.explorer_browser,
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

// The explicit switch fences old executables (which reject unknown flags).
// The independent marker prevents a dropped switch on restart from silently
// launching a full service against an Explorer session's settings directory.
fn check_browser_profile(enabled: bool) -> Result<Vec<std::fs::File>, String> {
    let marker = std::env::var_os("SUMAFILE_ENGINE_EXPLORER_SESSION");
    let binding = std::env::var_os("SUMAFILE_ENGINE_EXPLORER_BINDING");
    let background = std::env::var_os("SUMAFILE_BACKGROUND_BROWSER");
    if !enabled && marker.is_none() && binding.is_none() && background.is_none() {
        return Ok(Vec::new());
    }
    let invalid = "The Explorer browser requires a matching isolated profile";
    let id = marker.as_ref().and_then(|s| s.to_str()).ok_or(invalid)?;
    let root = std::path::PathBuf::from(
        std::env::var_os(sumafile_transfer::app_data::APP_DATA_DIR_ENV).ok_or(invalid)?,
    );
    if !enabled
        || std::env::var_os("SUMAFILE_COPY_PILOT_ID").is_some()
        || id.len() != 32
        || !id
            .bytes()
            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
        || !root.is_absolute()
        || root.file_name() != Some(format!("explorer-{id}").as_ref())
        || background.is_some() && background != marker
        || background.is_some()
            != (root.parent().and_then(std::path::Path::file_name)
                == Some("background-v1".as_ref()))
        || std::env::var_os("SIMPLEFILE_METADATA_DB").as_deref()
            != Some(root.join("metadata.db").as_os_str())
    {
        return Err(invalid.into());
    }
    #[cfg(windows)]
    return pin_browser_profile(
        &root,
        binding.and_then(|s| s.into_string().ok()).ok_or(invalid)?,
    )
    .map_err(|_| invalid.into());
    #[cfg(not(windows))]
    Err(invalid.into())
}

// Keep the selected directory chain and the exact database open without
// delete sharing until this service exits. Repeat on every new connection.
#[cfg(windows)]
fn pin_browser_profile(root: &std::path::Path, binding: String) -> Result<Vec<std::fs::File>, ()> {
    use std::fs::OpenOptions;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use std::os::windows::io::AsRawHandle;
    use sumafile_transfer::staging::{file_id_from_handle, FileIdentity};
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_REPARSE_POINT,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_LIST_DIRECTORY,
        FILE_READ_ATTRIBUTES, FILE_SHARE_READ, FILE_SHARE_WRITE,
    };
    let raw = root.to_str().ok_or(())?;
    if !matches!(raw.as_bytes(), [drive, b':', b'\\', ..] if drive.is_ascii_alphabetic())
        || raw[3..]
            .split('\\')
            .any(|s| simplefile_core::utils::validate_name(s).is_err())
    {
        return Err(());
    }
    let mut pins = Vec::new();
    for path in root.ancestors().collect::<Vec<_>>().into_iter().rev() {
        let handle = OpenOptions::new()
            .access_mode(FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(path)
            .map_err(|_| ())?;
        let meta = handle.metadata().map_err(|_| ())?;
        if !meta.is_dir() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Err(());
        }
        pins.push(handle);
    }
    let folder = pins.last().ok_or(())?;
    let FileIdentity(volume, index) = file_id_from_handle(folder).ok_or(())?;
    let created = folder.metadata().map_err(|_| ())?.creation_time();
    let prefix = format!("{volume:x}.{index:x}.0.{created:x}:");
    let expected = binding.strip_prefix(&prefix).ok_or(())?;
    // A reconnect can find SQLite sidecars. Check them before SQLite gets
    // access, but let SQLite manage their rotation and deletion itself.
    for name in [
        "metadata.db",
        "metadata.db-journal",
        "metadata.db-wal",
        "metadata.db-shm",
    ] {
        let handle = match OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(root.join(name))
        {
            Ok(file) => file,
            Err(e) if name != "metadata.db" && e.raw_os_error() == Some(2) => continue,
            Err(_) => return Err(()),
        };
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        // SAFETY: this handle remains live and the output has the required layout.
        let read = unsafe { GetFileInformationByHandle(handle.as_raw_handle() as _, &mut info) };
        if read == 0
            || info.nNumberOfLinks != 1
            || info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT != 0
        {
            return Err(());
        }
        if name == "metadata.db" {
            let FileIdentity(volume, index) = file_id_from_handle(&handle).ok_or(())?;
            if expected != format!("{volume:x}.{index:x}.") {
                return Err(());
            }
            pins.push(handle);
        }
    }
    Ok(pins)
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

#[cfg(windows)]
use simplefile_service::secure_pipe::create_service_pipe;
#[cfg(all(windows, test))]
use simplefile_service::secure_pipe::current_user_sid;

#[derive(Debug)]
struct Args {
    pipe_name: String,
    parent_pid: Option<u32>,
    explorer_browser: bool,
}

impl Args {
    fn parse(args: impl IntoIterator<Item = String>) -> Result<Self, String> {
        let mut pipe_name = format!("SumaFile.dev.{}", std::process::id());
        let mut parent_pid = None;
        let mut explorer_browser = false;
        let mut items = args.into_iter();
        while let Some(arg) = items.next() {
            match arg.as_str() {
                "--explorer-browser" if !explorer_browser => explorer_browser = true,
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
                    eprintln!("Usage: simplefile-service [--pipe-name NAME] [--parent-pid PID] [--explorer-browser]");
                    std::process::exit(0);
                }
                other => return Err(format!("unknown argument: {other}")),
            }
        }
        Ok(Self {
            pipe_name,
            parent_pid,
            explorer_browser,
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
