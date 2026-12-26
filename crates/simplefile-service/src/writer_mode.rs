//! Cross-process exclusion for the two SumaFile writer populations on Windows.
//! Must match WriterModeGate.cs, including the object types and name.
use std::os::windows::io::{FromRawHandle, OwnedHandle};
use windows_sys::Win32::System::Threading::{CreateEventExW, CreateSemaphoreExW};

pub fn protect_process(engine: bool) -> Result<(), String> {
    let sid = crate::secure_pipe::current_user_sid()?;
    let name: Vec<_> = format!(r"Global\SumaFile.WriterMode.v1.{sid}")
        .encode_utf16()
        .chain([0])
        .collect();
    // Events and semaphores share a namespace. Creation is one atomic open
    // or create for matching peers and fails for an incompatible object.
    // Never signal, wait or rely on a particular thread staying alive.
    const SYNCHRONIZE: u32 = 0x0010_0000;
    // SAFETY: name is NUL terminated. The default security attributes
    // produce a non-inheritable handle. No other input pointers are used.
    let raw = unsafe {
        if engine {
            CreateSemaphoreExW(std::ptr::null(), 0, 1, name.as_ptr(), 0, SYNCHRONIZE)
        } else {
            CreateEventExW(std::ptr::null(), name.as_ptr(), 0, SYNCHRONIZE)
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
    simplefile_core::writer_child::protect(handle, engine)
}
