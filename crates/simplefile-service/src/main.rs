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
    simplefile_service::logging::install();
    // Only registers a provider; the media process starts when a thumbnail
    // or a preview first needs it.
    simplefile_service::media_provider::install();
    // Transfers keep, while they run, a list of the folders they write into;
    // one left by a transfer that did not end is what recovery at start
    // goes by. Without an app-data folder no lists are kept.
    sumafile_transfer::open_list::use_directory(
        simplefile_core::settings_store::app_data_dir()
            .ok()
            .map(|folder| folder.join("transfers")),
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
        use windows_sys::Win32::Foundation::INVALID_HANDLE_VALUE;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, PIPE_ACCESS_DUPLEX, WRITE_DAC,
        };
        use windows_sys::Win32::System::Pipes::{
            CreateNamedPipeW, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
        };

        let pipe_wide: Vec<u16> = pipe.encode_utf16().chain(std::iter::once(0)).collect();
        let raw = unsafe {
            CreateNamedPipeW(
                pipe_wide.as_ptr(),
                PIPE_ACCESS_DUPLEX
                    | FILE_FLAG_FIRST_PIPE_INSTANCE
                    | FILE_FLAG_OVERLAPPED
                    | WRITE_DAC,
                PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS | PIPE_WAIT,
                1,
                65536,
                65536,
                0,
                std::ptr::null(),
            )
        };
        if raw == INVALID_HANDLE_VALUE {
            return Err(format!(
                "failed to create named pipe {pipe}: {}",
                std::io::Error::last_os_error()
            ));
        }
        eprintln!(
            "simplefile-service startup pipe-created total_ms={:.1}",
            startup.elapsed().as_secs_f64() * 1000.0
        );
        let server = unsafe {
            tokio::net::windows::named_pipe::NamedPipeServer::from_raw_handle(raw as RawHandle)
        }
        .map_err(|error| format!("failed to register named pipe with tokio: {error}"))?;

        apply_creator_only_dacl(&server)?;
        eprintln!(
            "simplefile-service startup pipe-ready total_ms={:.1}",
            startup.elapsed().as_secs_f64() * 1000.0
        );

        // Watch the host before waiting for it to connect: a host that dies
        // first must not leave the service parked on the pipe forever. The
        // handle is opened once, so a reused PID cannot pose as the host.
        if let Some(parent_pid) = args.parent_pid {
            match open_parent_process(parent_pid) {
                Some(parent) => {
                    tokio::spawn(monitor_parent_liveness(parent));
                }
                None => eprintln!(
                    "simplefile-service: cannot open parent process {parent_pid}; liveness monitor disabled"
                ),
            }
        }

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
#[cfg(windows)]
fn parent_has_exited(parent: &ParentProcess, timeout_ms: u32) -> bool {
    use windows_sys::Win32::Foundation::WAIT_OBJECT_0;
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    unsafe { WaitForSingleObject(parent.0, timeout_ms) == WAIT_OBJECT_0 }
}

#[cfg(windows)]
async fn monitor_parent_liveness(parent: ParentProcess) {
    use windows_sys::Win32::System::Threading::INFINITE;
    let _ =
        tokio::task::spawn_blocking(move || while !parent_has_exited(&parent, INFINITE) {}).await;
    eprintln!("Parent process is no longer alive, exiting.");
    std::process::exit(0);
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
fn apply_creator_only_dacl(
    server: &tokio::net::windows::named_pipe::NamedPipeServer,
) -> Result<(), String> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::{LocalFree, HANDLE};
    use windows_sys::Win32::Security::Authorization::{
        ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW,
    };
    use windows_sys::Win32::Security::{
        GetTokenInformation, SetKernelObjectSecurity, TokenUser, DACL_SECURITY_INFORMATION,
        PSECURITY_DESCRIPTOR, TOKEN_QUERY, TOKEN_USER,
    };
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    unsafe {
        let mut token: HANDLE = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err("failed to open process token for pipe DACL".to_string());
        }

        let mut needed = 0u32;
        GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed);
        let mut buffer = vec![0u8; needed.max(1) as usize];
        if GetTokenInformation(
            token,
            TokenUser,
            buffer.as_mut_ptr().cast(),
            needed,
            &mut needed,
        ) == 0
        {
            windows_sys::Win32::Foundation::CloseHandle(token);
            return Err("failed to query process user SID for pipe DACL".to_string());
        }
        windows_sys::Win32::Foundation::CloseHandle(token);

        let user = &*(buffer.as_ptr() as *const TOKEN_USER);
        let mut sid_string = std::ptr::null_mut();
        if ConvertSidToStringSidW(user.User.Sid, &mut sid_string) == 0 {
            return Err("failed to convert user SID for pipe DACL".to_string());
        }
        let sid = {
            let mut len = 0usize;
            while *sid_string.add(len) != 0 {
                len += 1;
            }
            String::from_utf16_lossy(std::slice::from_raw_parts(sid_string, len))
        };
        LocalFree(sid_string.cast());

        let sddl = format!("D:P(A;;GA;;;{sid})");
        let sddl_wide: Vec<u16> = sddl.encode_utf16().chain(std::iter::once(0)).collect();
        let mut sd: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl_wide.as_ptr(),
            1,
            &mut sd,
            std::ptr::null_mut(),
        ) == 0
        {
            return Err("failed to build creator-only security descriptor".to_string());
        }

        let ok = SetKernelObjectSecurity(
            server.as_raw_handle() as HANDLE,
            DACL_SECURITY_INFORMATION,
            sd,
        );
        LocalFree(sd.cast());
        if ok == 0 {
            return Err("failed to apply creator-only DACL to named pipe".to_string());
        }
    }
    Ok(())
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

    #[test]
    fn rejects_auth_token_cli_flag() {
        let error = Args::parse(["--auth-token".to_string(), "secret".to_string()]).unwrap_err();
        assert!(error.contains("stdin"), "{error}");
    }
}
