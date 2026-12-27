//! The standalone engine owns the profile across client connections. It
//! reuses the service dispatcher and transfers without the parent monitor,
//! service helpers or a second instance of the file mutation algorithms.
use crate::{local_copy::handoff, pipe_path, secure_pipe, serve_connection, SessionState};
use serde::Deserialize;
use std::io::Read;
use std::os::windows::io::{AsRawHandle, RawHandle};
use std::sync::Arc;
use tokio::net::windows::named_pipe::NamedPipeServer;
use tokio::sync::{Notify, Semaphore};
use windows_sys::Win32::System::Pipes::{
    GetNamedPipeClientSessionId, GetNamedPipeServerProcessId, GetNamedPipeServerSessionId,
};

static STOP: Notify = Notify::const_new();

pub(crate) fn stop() {
    STOP.notify_one();
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Launch {
    pipe: String,
    token: String,
    generation: String,
    profile_id: String,
    hold: Option<String>,
}

// Verify the process on the launch handle before accepting a registration.
// The parent may subsequently exit. The engine has its own lifetime.
fn verify_launcher() -> Result<(), String> {
    use std::os::windows::io::{FromRawHandle, OwnedHandle};
    use windows_sys::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION,
    };
    let mut pid = 0;
    // SAFETY: stdin is held by this process. Outputs use initialized storage.
    if unsafe { GetNamedPipeServerProcessId(std::io::stdin().as_raw_handle(), &mut pid) } == 0
        || pid == 0
    {
        return Err("Expected a supervisor launch pipe".into());
    }
    let raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if raw.is_null() {
        return Err("Cannot verify launcher".into());
    }
    // SAFETY: OpenProcess returned a new valid handle, owned here exactly once.
    let process = unsafe { OwnedHandle::from_raw_handle(raw) };
    let mut path = vec![0u16; 32768];
    let mut length = path.len() as u32;
    if unsafe {
        QueryFullProcessImageNameW(process.as_raw_handle(), 0, path.as_mut_ptr(), &mut length)
    } == 0
    {
        return Err("Cannot identify launcher".into());
    }
    let image =
        String::from_utf16(&path[..length as usize]).map_err(|_| "Invalid launcher path")?;
    let expected = std::env::current_exe()
        .map_err(|e| e.to_string())?
        .with_file_name(if handoff::BACKGROUND {
            "SumaFile.Supervisor.exe"
        } else {
            "SumaFile.PilotSupervisor.exe"
        });
    if !expected
        .to_str()
        .is_some_and(|name| name.eq_ignore_ascii_case(&image))
    {
        return Err("Unexpected launcher image".into());
    }
    Ok(())
}

fn launch() -> Result<Launch, String> {
    if std::env::args_os().len() != 1 || std::env::var_os("SUMAFILE_COPY_PILOT_ID").is_some() {
        return Err("Unexpected launch options".into());
    }
    verify_launcher()?;
    let mut data = Vec::new();
    std::io::stdin()
        .take(4097)
        .read_to_end(&mut data)
        .map_err(|e| e.to_string())?;
    let launch: Launch = serde_json::from_slice(&data).map_err(|_| "Malformed engine launch")?;
    let hex = |s: &str, len| s.len() == len && s.bytes().all(|b| b.is_ascii_hexdigit());
    if data.len() > 4096
        || !hex(&launch.pipe, 32)
        || !hex(&launch.token, 64)
        || !hex(&launch.generation, 64)
        || launch.generation.bytes().any(|b| b.is_ascii_uppercase())
        || launch
            .hold
            .as_ref()
            .is_some_and(|id| handoff::BACKGROUND || !hex(id, 32))
    {
        return Err("Invalid engine launch".into());
    }
    Ok(launch)
}

fn listener(path: &str, first: bool) -> Result<NamedPipeServer, String> {
    let raw = secure_pipe::create_pipe(path, first, 16)?;
    // SAFETY: create_pipe supplies a unique overlapped server handle.
    unsafe { NamedPipeServer::from_raw_handle(raw as RawHandle) }.map_err(|e| e.to_string())
}

fn same_session(server: &NamedPipeServer) -> bool {
    let handle = server.as_raw_handle();
    let (mut client, mut local) = (0, 0);
    // SAFETY: server owns the handle for the duration of both queries.
    unsafe {
        GetNamedPipeClientSessionId(handle, &mut client) != 0
            && GetNamedPipeServerSessionId(handle, &mut local) != 0
            && client == local
    }
}

pub async fn run() -> Result<(), String> {
    // Join the mode and installation before reading even the launcher pipe.
    // Only a verified supervisor may reserve singleton transfer authority.
    if handoff::BACKGROUND {
        crate::writer_mode::protect_background()?;
    } else {
        crate::writer_mode::protect_process(true)?;
    }
    let startup = launch()?;
    if handoff::BACKGROUND {
        // Do not relinquish authority during Tokio shutdown. Blocking jobs
        // can still be settling their receipts after run() has returned.
        static OWNER: std::sync::OnceLock<std::os::windows::io::OwnedHandle> =
            std::sync::OnceLock::new();
        OWNER
            .set(crate::writer_mode::claim_engine()?)
            .map_err(|_| "Transfer authority already claimed")?;
    }
    let path = pipe_path(&format!("SumaFile.Engine.{}", startup.pipe));
    let mut server = listener(&path, true)?;
    handoff::configure(&startup.generation, &startup.profile_id, startup.hold)?;
    if let Some(profile) = sumafile_transfer::coordination::profile() {
        sumafile_transfer::resources::use_shared_budget(profile);
    }
    let root = sumafile_transfer::app_data::app_data_dir().map_err(|e| e.to_string())?;
    sumafile_transfer::open_list::use_directory(Some(root.join("transfers")));
    let clients = Arc::new(Semaphore::new(8));
    loop {
        let slot = tokio::select! {
            _=STOP.notified()=>return Ok(()),
            permit=clients.clone().acquire_owned()=>permit.map_err(|e|e.to_string())?,
        };
        let accepted = tokio::select! {
            _=STOP.notified()=>return Ok(()),
            accepted=server.connect()=>accepted,
        };
        // Windows may report ERROR_NO_DATA if a client connected and
        // disconnected before ConnectNamedPipe. Discard just that instance.
        if let Err(error) = &accepted {
            if error.raw_os_error() != Some(windows_sys::Win32::Foundation::ERROR_NO_DATA as i32)
                && !matches!(
                    error.kind(),
                    std::io::ErrorKind::BrokenPipe | std::io::ErrorKind::ConnectionReset
                )
            {
                return Err(error.to_string());
            }
        }
        // Keep a name-owning instance open even between unrelated clients.
        let connection = std::mem::replace(&mut server, listener(&path, false)?);
        if accepted.is_err() || !same_session(&connection) {
            continue;
        }
        let state = SessionState {
            expected_token: Some(startup.token.clone()),
            ..SessionState::default()
        };
        tokio::spawn(async move {
            let _slot = slot;
            let (reader, writer) = tokio::io::split(connection);
            let _ = serve_connection(reader, writer, state).await;
        });
    }
}
