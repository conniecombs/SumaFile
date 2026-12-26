//! Eligibility for the existing per-user Setup update. Registry strings are
//! corroborating evidence only. Never execute them or use them as a destination.
use std::path::Path;

#[cfg(windows)]
pub(super) fn registered_setup(folder: &Path) -> bool {
    const SETUP: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI";
    const MSI: &str = r"Software\SumaFile\WinUI";
    let Ok(Some(location)) = read_string(SETUP, "InstallLocation") else {
        return false;
    };
    let Ok(Some(command)) = read_string(SETUP, "UninstallString") else {
        return false;
    };
    let Ok(msi) = read_string(MSI, "InstallDir") else {
        return false;
    };
    matches_setup(
        folder,
        Path::new(&location),
        &command,
        msi.as_deref().map(Path::new),
    )
}

#[cfg(windows)]
fn read_string(key: &str, name: &str) -> Result<Option<String>, ()> {
    use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_SUCCESS};
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegGetValueW, RegOpenKeyExW, HKEY_CURRENT_USER, KEY_QUERY_VALUE, RRF_RT_REG_SZ,
    };

    let key: Vec<_> = key.encode_utf16().chain([0]).collect();
    let name: Vec<_> = name.encode_utf16().chain([0]).collect();
    let mut buffer = vec![0u16; 32768];
    let mut bytes = (buffer.len() * 2) as u32;
    // Only a missing key indicates absence. An existing MSI key without its
    // InstallDir value is an incomplete registration and must block Setup.
    let mut handle = std::ptr::null_mut();
    // SAFETY: The key name is terminated and handle receives the opened key.
    match unsafe {
        RegOpenKeyExW(
            HKEY_CURRENT_USER,
            key.as_ptr(),
            0,
            KEY_QUERY_VALUE,
            &mut handle,
        )
    } {
        ERROR_FILE_NOT_FOUND => return Ok(None),
        ERROR_SUCCESS => (),
        _ => return Err(()),
    }
    // SAFETY: The key is open, name terminated and buffer sized in bytes.
    let status = unsafe {
        RegGetValueW(
            handle,
            std::ptr::null(),
            name.as_ptr(),
            RRF_RT_REG_SZ,
            std::ptr::null_mut(),
            buffer.as_mut_ptr().cast(),
            &mut bytes,
        )
    };
    // SAFETY: We own the key returned by the successful open above.
    unsafe { RegCloseKey(handle) };
    match status {
        ERROR_SUCCESS => decode_string(&buffer, bytes).map(Some),
        _ => Err(()),
    }
}

fn decode_string(buffer: &[u16], bytes: u32) -> Result<String, ()> {
    let words = buffer.get(..bytes as usize / 2).ok_or(())?;
    let text = words.strip_suffix(&[0]).ok_or(())?;
    if bytes & 1 != 0 || text.is_empty() || text.contains(&0) {
        return Err(());
    }
    String::from_utf16(text).map_err(|_| ())
}

fn local_directory(path: &Path) -> bool {
    #[cfg(windows)]
    if !matches!(path.components().next(), Some(std::path::Component::Prefix(p))
        if matches!(p.kind(), std::path::Prefix::Disk(_)))
    {
        return false;
    }
    path.is_absolute()
        && path.parent().is_some()
        && !crate::utils::is_network_path(path)
        && path
            .ancestors()
            .collect::<Vec<_>>()
            .into_iter()
            .rev()
            .all(|p| ordinary(p, true))
}

fn ordinary(path: &Path, directory: bool) -> bool {
    let Ok(meta) = path.symlink_metadata() else {
        return false;
    };
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return false;
        }
    }
    if directory {
        meta.is_dir()
    } else {
        meta.is_file()
    }
}

pub(super) fn matches_setup(
    folder: &Path,
    location: &Path,
    uninstall: &str,
    msi: Option<&Path>,
) -> bool {
    if folder != location
        || folder.to_str().is_none()
        || uninstall != format!("\"{}\"", folder.join("uninstall.exe").display())
        || !local_directory(folder)
        || !["SumaFile.exe", "simplefile-service.exe", "uninstall.exe"]
            .iter()
            .all(|name| ordinary(&folder.join(name), false))
    {
        return false;
    }
    // Windows Installer remembers its own root. A collision, an alias or an
    // unreadable registration must leave installation to the user.
    if let Some(msi) = msi {
        if !local_directory(msi) {
            return false;
        }
        let (Ok(owner), Ok(running)) = (msi.canonicalize(), folder.canonicalize()) else {
            return false;
        };
        if owner.starts_with(&running) || running.starts_with(&owner) {
            return false;
        }
    }
    true
}

#[cfg(windows)]
#[test]
fn registration_never_follows_a_network_or_device_path() {
    for path in [
        r"\\server\share\setup",
        r"\\?\C:\setup",
        r"\\.\C:\setup",
        r"C:relative",
        r"C:\",
    ] {
        assert!(!local_directory(Path::new(path)));
    }
}

#[test]
fn malformed_registry_values_do_not_look_like_absent_owners() {
    assert_eq!(decode_string(&[65, 0], 4).as_deref(), Ok("A"));
    for (words, bytes) in [
        (&[65u16, 0][..], 3),
        (&[65, 0], 8),
        (&[65], 2),
        (&[0], 2),
        (&[65, 0, 66, 0], 8),
        (&[0xd800, 0], 4),
    ] {
        assert!(decode_string(words, bytes).is_err());
    }
}
