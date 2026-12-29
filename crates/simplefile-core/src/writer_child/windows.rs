//! Pass only the two synchronization handles during process creation. A
//! service dying before CreateProcessW returns cannot leave an unregistered
//! writer. The setup process needs to take the installation lock itself.
use super::{ordinary_gate, Mode, PROCESS};
use std::ffi::{OsStr, OsString};
use std::io;
use std::os::windows::ffi::{OsStrExt, OsStringExt};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{DuplicateHandle, WAIT_OBJECT_0};
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
use windows_sys::Win32::System::Threading::{
    CreateProcessW, DeleteProcThreadAttributeList, GetCurrentProcess,
    InitializeProcThreadAttributeList, UpdateProcThreadAttribute, WaitForSingleObject,
    EXTENDED_STARTUPINFO_PRESENT, INFINITE, LPPROC_THREAD_ATTRIBUTE_LIST, PROCESS_INFORMATION,
    PROC_THREAD_ATTRIBUTE_HANDLE_LIST, STARTUPINFOEXW,
};

pub(crate) type Writer = OwnedHandle;

pub(crate) fn wait(child: Writer) -> bool {
    // SAFETY: this launch handle is owned until the wait completes.
    unsafe { WaitForSingleObject(child.as_raw_handle(), INFINITE) == WAIT_OBJECT_0 }
}

pub(crate) fn spawn_viewer(application: &Path, file: &Path) -> Result<Writer, String> {
    start(application, &[file.as_os_str()], None)
}

pub(crate) fn spawn_installer(path: &Path, folder: &Path, checkpoint: &str) -> Result<(), String> {
    start(path, &[], Some((folder, checkpoint))).map(drop)
}

pub(crate) fn spawn_terminal(args: &[String]) -> Result<(), String> {
    let directory = system_directory().map_err(|e| e.to_string())?;
    let shell = directory.join(r"WindowsPowerShell\v1.0\powershell.exe");
    let args: Vec<_> = args.iter().map(OsStr::new).collect();
    start(&shell, &args, None).map(drop)
}

fn system_directory() -> io::Result<PathBuf> {
    let mut path = vec![0u16; 32768];
    // SAFETY: the entire buffer is writable and the capacity is in UTF-16 units.
    let len = unsafe { GetSystemDirectoryW(path.as_mut_ptr(), path.len() as u32) } as usize;
    if len == 0 || len >= path.len() {
        return Err(io::Error::last_os_error());
    }
    Ok(OsString::from_wide(&path[..len]).into())
}

fn start(program: &Path, args: &[&OsStr], folder: Option<(&Path, &str)>) -> Result<Writer, String> {
    let mode = ordinary_gate(PROCESS.get())?;
    let command = command_line(program, args, folder)?;
    launch(mode, program, command, folder.is_none(), 0)
        .map_err(|error| format!("Failed to launch {}: {error}", program.display()))
}

// This narrow interface accepts only file names, fixed switches and base64.
// Never interpret a quoted path as a command or silently truncate at a NUL.
fn command_line(
    program: &Path,
    args: &[&OsStr],
    folder: Option<(&Path, &str)>,
) -> Result<Vec<u16>, String> {
    let valid = |part: &OsStr| !part.encode_wide().any(|unit| matches!(unit, 0 | 34));
    if !program.is_absolute() || !valid(program.as_os_str()) {
        return Err("Invalid writer executable path.".into());
    }
    let mut encoded = OsString::from("\"");
    encoded.push(program);
    encoded.push("\"");
    for arg in args {
        if !valid(arg) || arg.encode_wide().last() == Some(92) {
            return Err("Invalid writer file or switch.".into());
        }
        encoded.push(" \"");
        encoded.push(arg);
        encoded.push("\"");
    }
    if let Some((folder, checkpoint)) = folder {
        if !folder.is_absolute() || !valid(folder.as_os_str()) || !args.is_empty() {
            return Err("Invalid installer directory.".into());
        }
        if checkpoint.len() != 192
            || !checkpoint
                .bytes()
                .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
        {
            return Err("Invalid installer checkpoint.".into());
        }
        // NSIS requires /D= last, unquoted, including any spaces.
        encoded.push(" /S /SumaFileUpdateV2=");
        encoded.push(checkpoint);
        encoded.push(" /D=");
        encoded.push(folder);
    }
    let line: Vec<_> = encoded.encode_wide().chain([0]).collect();
    if line.len() > 32767 {
        return Err("Writer command is too long.".into());
    }
    Ok(line)
}

fn inheritable(source: &OwnedHandle) -> io::Result<OwnedHandle> {
    let mut copy = null_mut();
    // SAFETY: both process pseudo handles refer to us. Copy synchronization
    // rights only, even if a different owner supplied a stronger handle.
    unsafe {
        let current = GetCurrentProcess();
        if DuplicateHandle(
            current,
            source.as_raw_handle(),
            current,
            &mut copy,
            0x0010_0000,
            1,
            0,
        ) == 0
        {
            return Err(io::Error::last_os_error());
        }
        Ok(OwnedHandle::from_raw_handle(copy))
    }
}

struct Attributes(LPPROC_THREAD_ATTRIBUTE_LIST);

impl Drop for Attributes {
    fn drop(&mut self) {
        // SAFETY: constructed only after initialization. The backing buffer
        // and handle array outlive this guard.
        unsafe { DeleteProcThreadAttributeList(self.0) };
    }
}

fn launch(
    mode: &Mode,
    program: &Path,
    mut line: Vec<u16>,
    keep_install: bool,
    flags: u32,
) -> io::Result<Writer> {
    let exe: Vec<_> = program.as_os_str().encode_wide().chain([0]).collect();
    let mut size = 0;
    // SAFETY: a null list requests the required byte count.
    unsafe { InitializeProcThreadAttributeList(null_mut(), 1, 0, &mut size) };
    if size == 0 {
        return Err(io::Error::last_os_error());
    }
    let mut storage = vec![0usize; size.div_ceil(size_of::<usize>())];
    let account = inheritable(&mode.gate)?;
    let install = keep_install
        .then(|| inheritable(&mode.installation))
        .transpose()?;
    let mut handles = vec![account.as_raw_handle()];
    if let Some(handle) = &install {
        handles.push(handle.as_raw_handle());
    }
    let list = storage.as_mut_ptr().cast();
    // SAFETY: storage is pointer aligned, writable and at least size bytes.
    if unsafe { InitializeProcThreadAttributeList(list, 1, 0, &mut size) } == 0 {
        return Err(io::Error::last_os_error());
    }
    let attributes = Attributes(list);
    // SAFETY: the list references only these live synchronization handles.
    // The vector never reallocates after registration.
    if unsafe {
        UpdateProcThreadAttribute(
            attributes.0,
            0,
            PROC_THREAD_ATTRIBUTE_HANDLE_LIST as usize,
            handles.as_ptr().cast(),
            size_of_val(handles.as_slice()),
            null_mut(),
            null(),
        )
    } == 0
    {
        return Err(io::Error::last_os_error());
    }
    let mut startup = STARTUPINFOEXW::default();
    startup.StartupInfo.cb = size_of::<STARTUPINFOEXW>() as u32;
    startup.lpAttributeList = attributes.0;
    let mut info = PROCESS_INFORMATION::default();
    // SAFETY: the application and writable command are terminated. The
    // extended structure starts with StartupInfo. No ambient standard
    // streams or other handles are on the explicit inheritance list.
    unsafe {
        if CreateProcessW(
            exe.as_ptr(),
            line.as_mut_ptr(),
            null(),
            null(),
            1,
            EXTENDED_STARTUPINFO_PRESENT | flags,
            null(),
            null(),
            std::ptr::from_ref(&startup).cast(),
            &mut info,
        ) == 0
        {
            return Err(io::Error::last_os_error());
        }
        drop(OwnedHandle::from_raw_handle(info.hThread));
        Ok(OwnedHandle::from_raw_handle(info.hProcess))
    }
}

#[cfg(test)]
mod tests;
