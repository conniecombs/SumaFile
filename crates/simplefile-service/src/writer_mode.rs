//! Cross-process exclusion for SumaFile writer populations on Windows.
//! Must match WriterModeGate.cs, including the object types and name.
use std::os::windows::io::{FromRawHandle, OwnedHandle};
use windows_sys::Win32::System::Threading::{CreateEventExW, CreateMutexExW, CreateSemaphoreExW};

enum Mode {
    Ordinary,
    Fixture,
    Background,
}

pub fn protect_process(engine: bool) -> Result<(), String> {
    join(if engine {
        Mode::Fixture
    } else {
        Mode::Ordinary
    })
}

pub fn protect_background() -> Result<(), String> {
    join(Mode::Background)
}

fn join(mode: Mode) -> Result<(), String> {
    let sid = crate::secure_pipe::current_user_sid()?;
    let name: Vec<_> = format!(r"Global\SumaFile.WriterMode.v1.{sid}")
        .encode_utf16()
        .chain([0])
        .collect();
    // Events, semaphores and mutexes share a namespace. Creation is an atomic open
    // or create for matching peers and fails for an incompatible object.
    // Never signal, wait or rely on a particular thread staying alive.
    const SYNCHRONIZE: u32 = 0x0010_0000;
    // SAFETY: name is NUL terminated. The default security attributes
    // produce a non-inheritable handle. No other input pointers are used.
    let raw = unsafe {
        match mode {
            Mode::Fixture => {
                CreateSemaphoreExW(std::ptr::null(), 0, 1, name.as_ptr(), 0, SYNCHRONIZE)
            }
            Mode::Ordinary => CreateEventExW(std::ptr::null(), name.as_ptr(), 0, SYNCHRONIZE),
            Mode::Background => CreateMutexExW(std::ptr::null(), name.as_ptr(), 0, SYNCHRONIZE),
        }
    };
    if raw.is_null() {
        return Err(format!(
            "Cannot join SumaFile writer mode. Close incompatible SumaFile processes. {}",
            std::io::Error::last_os_error()
        ));
    }
    // SAFETY: the successful call returned one owned kernel handle.
    let handle = unsafe { OwnedHandle::from_raw_handle(raw) };
    if matches!(mode, Mode::Ordinary) {
        ordinary_release()?;
    }
    simplefile_core::writer_child::protect(
        handle,
        installation().map_err(|error| format!("Cannot open this installation. {error}"))?,
        !matches!(mode, Mode::Ordinary),
    )
}

// Match FileRevision.InstallationKey and InstallationGate.nsh, including
// when the same installation is reached through a different spelling.
fn installation() -> std::io::Result<OwnedHandle> {
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS,
        FILE_READ_ATTRIBUTES,
    };
    let executable = std::env::current_exe()?;
    let path = executable.parent().ok_or(std::io::ErrorKind::InvalidData)?;
    let directory = std::fs::File::options()
        .access_mode(FILE_READ_ATTRIBUTES)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(path)?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the handle and the entire output structure are live for the call.
    if unsafe { GetFileInformationByHandle(directory.as_raw_handle() as _, &mut info) } == 0 {
        return Err(std::io::Error::last_os_error());
    }
    if info.nFileIndexHigh | info.nFileIndexLow == 0 {
        return Err(std::io::ErrorKind::InvalidData.into());
    }
    let key: Vec<_> = format!(
        r"Global\SumaFile.Install.v1.{:08X}.{:08X}.{:08X}",
        info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow
    )
    .encode_utf16()
    .chain([0])
    .collect();
    // SAFETY: terminated name, no inheritance. Setup uses a mutex so that
    // an exclusive maintenance session and any launcher exclude each other.
    let raw = unsafe { CreateEventExW(std::ptr::null(), key.as_ptr(), 0, 0x0010_0000) };
    if raw.is_null() {
        let error = std::io::Error::last_os_error();
        return Err(std::io::Error::other(format!(
            "Wait for SumaFile maintenance to finish. {error}"
        )));
    }
    // SAFETY: CreateEventExW returned one owned handle.
    let lease = unsafe { OwnedHandle::from_raw_handle(raw) };
    require_completed_setup(path)?;
    Ok(lease)
}

// Setup's mutex disappears on a crash. Under the shared installation
// event, only a missing final entry admits writers. Never follow links.
fn require_completed_setup(root: &std::path::Path) -> std::io::Result<()> {
    use windows_sys::Win32::Foundation::ERROR_FILE_NOT_FOUND;
    match std::fs::symlink_metadata(root.join("SumaFile.Setup.pending")) {
        Err(e) if e.raw_os_error() == Some(ERROR_FILE_NOT_FOUND as i32) => Ok(()),
        _ => Err(std::io::Error::other(
            "Run the signed SumaFile Setup again to repair it.",
        )),
    }
}

// Must match BackgroundRelease.cs and SumaFilePaths.DataDirectory. Check
// under the incompatible kernel handle, before opening any ordinary store.
fn ordinary_release() -> Result<(), String> {
    let data = sumafile_transfer::app_data::desktop_data_dir().ok_or("Missing SumaFile profile")?;
    if matches!(released(&data.join("background-v1")), Ok(true)) {
        Ok(())
    } else {
        Err(
            "Reopen background transfers and stop the session before using ordinary commands."
                .into(),
        )
    }
}

fn released(workspace: &std::path::Path) -> std::io::Result<bool> {
    use std::fs::{self, File};
    use std::io::{self, Read};
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
    };
    let profile = workspace.join("profile");
    for path in [workspace, &profile] {
        let meta = match fs::symlink_metadata(path) {
            Err(e) if path == workspace && e.kind() == io::ErrorKind::NotFound => return Ok(true),
            other => other?,
        };
        if !meta.is_dir() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Ok(false);
        }
    }
    let read = |name: &str, maximum: u64| -> io::Result<Vec<u8>> {
        let mut file = File::options()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(profile.join(name))?;
        let meta = file.metadata()?;
        if !meta.is_file()
            || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
            || !(1..=maximum).contains(&meta.len())
        {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut bytes = vec![0; meta.len() as usize];
        file.read_exact(&mut bytes)?;
        Ok(bytes)
    };
    let fingerprint = simplefile_core::checksum::sha256_bytes(&read("engine-session.bin", 16384)?);
    Ok(read("ordinary-release.sha256", 64)? == fingerprint.as_bytes())
}

// The account-wide mode prevents competing adapters. The engine also needs
// singleton authority across sessions, installations and profile overrides.
#[cfg(feature = "engine")]
pub(crate) fn claim_engine() -> Result<OwnedHandle, String> {
    use windows_sys::Win32::Foundation::{GetLastError, ERROR_ALREADY_EXISTS};
    let sid = crate::secure_pipe::current_user_sid()?;
    let name: Vec<_> = format!(r"Global\SumaFile.TransferEngine.v1.{sid}")
        .encode_utf16()
        .chain([0])
        .collect();
    // SAFETY: The name is NUL terminated. No ownership or inheritance.
    let raw = unsafe { CreateMutexExW(std::ptr::null(), name.as_ptr(), 0, 0x0010_0000) };
    // SAFETY: No intervening Win32 calls before inspecting creation status.
    let error = unsafe { GetLastError() };
    if raw.is_null() {
        return Err("Cannot reserve transfer engine authority".into());
    }
    // SAFETY: a successfully opened handle has exactly one owner here.
    let handle = unsafe { OwnedHandle::from_raw_handle(raw) };
    if error == ERROR_ALREADY_EXISTS {
        return Err("A background transfer engine is already active".into());
    }
    Ok(handle)
}

#[test]
fn only_an_absent_setup_marker_allows_launch() {
    use std::fs;
    let root = std::env::temp_dir().join(format!(
        "sumafile-setup-gate-{}",
        sumafile_transfer::ids::generate_transfer_operation_id()
    ));
    let pending = root.join("SumaFile.Setup.pending");
    fs::create_dir(&root).unwrap();
    require_completed_setup(&root).unwrap();
    fs::create_dir(&pending).unwrap();
    assert!(require_completed_setup(&root).is_err());
    fs::remove_dir(&pending).unwrap();
    fs::write(&pending, b"unexpected").unwrap();
    assert!(require_completed_setup(&root).is_err());
    assert_eq!(fs::read(&pending).unwrap(), b"unexpected");
    fs::remove_file(pending).unwrap();
    require_completed_setup(&root).unwrap();
    fs::remove_dir(&root).unwrap();
    // A missing installation directory is a failed lookup, not admission.
    assert!(require_completed_setup(&root).is_err());
}
