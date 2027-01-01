//! Physical installation gate shared by the service and checked Setup.
//! Must match FileRevision.InstallationKey and InstallationGate.nsh.
use std::fs::File;
use std::io;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use windows_sys::Win32::Foundation::ERROR_ALREADY_EXISTS;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION,
};
use windows_sys::Win32::System::Threading::CreateMutexExW;

pub fn gate_name(directory: &File) -> io::Result<Vec<u16>> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the directory and the entire output structure are live for the call.
    if unsafe { GetFileInformationByHandle(directory.as_raw_handle(), &mut info) } == 0 {
        return Err(io::Error::last_os_error());
    }
    if info.nFileIndexHigh | info.nFileIndexLow == 0 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    Ok(format!(
        r"Global\SumaFile.Install.v1.{:08X}.{:08X}.{:08X}",
        info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow
    )
    .encode_utf16()
    .chain([0])
    .collect())
}

// Launchers share an event with this name. Only a newly created mutex
// admits maintenance. Do not wait for or stop an intervening launch.
pub(crate) fn maintenance(directory: &File) -> io::Result<OwnedHandle> {
    let key = gate_name(directory)?;
    // SAFETY: terminated name, default security, non-inherited handle.
    let raw = unsafe { CreateMutexExW(std::ptr::null(), key.as_ptr(), 0, 0x0010_0000) };
    let status = io::Error::last_os_error();
    if raw.is_null() {
        return Err(status);
    }
    // SAFETY: take ownership of the one new handle, including on refusal.
    let lease = unsafe { OwnedHandle::from_raw_handle(raw) };
    if status.raw_os_error() == Some(ERROR_ALREADY_EXISTS as i32) {
        return Err(status);
    }
    Ok(lease)
}
