//! Eligibility for the existing per-user Setup update. Registry strings are
//! corroborating evidence only. Never execute them or use them as a destination.
use std::path::Path;

#[cfg(all(test, windows))]
mod tests;

#[cfg(windows)]
mod activation;
#[cfg(windows)]
mod rollback;
#[cfg(windows)]
pub(super) use activation::ACTIVATION_ENV;
#[cfg(windows)]
pub use activation::{activate_setup, verify_setup_registration, verify_setup_repair, Activation};

#[cfg(windows)]
use super::{configured_public_key, inventory, inventory::Admission, InstalledSetup};

#[cfg(windows)]
const SETUP: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI";

#[cfg(windows)]
#[derive(Clone, PartialEq, Eq, serde::Serialize)]
struct Registration {
    location: String,
    command: String,
    quiet_command: String,
    icon: String,
    version: String,
    msi: Option<String>,
    choices: [bool; 6],
}

#[cfg(windows)]
struct CheckedTransition<'a> {
    installed: inventory::Installation<'a>,
    proof: String,
    previous: String,
}

#[cfg(windows)]
fn bind_selection(candidate: &str, previous: &str) -> String {
    use sha2::{Digest, Sha256};
    let mut digest = Sha256::new();
    digest.update(b"SumaFile.Setup.Selection.v1\0");
    digest.update(candidate);
    digest.update(previous);
    crate::utils::hex_encode(digest.finalize())
}

#[cfg(windows)]
impl CheckedTransition<'_> {
    fn activation(&self) -> Option<String> {
        Some(bind_selection(
            &self.installed.activation_proof().ok()?,
            &self.previous,
        ))
    }
}

#[cfg(windows)]
impl Registration {
    fn read() -> Option<Self> {
        let mut choices = [false; 6];
        for (selected, (name, _)) in choices.iter_mut().zip(inventory::COMPONENTS) {
            *selected = read_selection(&format!("Plugin{name}"))?;
        }
        Some(Self {
            location: read_string(SETUP, "InstallLocation").ok()??,
            command: read_string(SETUP, "UninstallString").ok()??,
            quiet_command: read_string(SETUP, "QuietUninstallString").ok()??,
            icon: read_string(SETUP, "DisplayIcon").ok()??,
            version: read_string(SETUP, "DisplayVersion").ok()??,
            msi: read_string(r"Software\SumaFile\WinUI", "InstallDir").ok()?,
            choices,
        })
    }

    fn checked_folder(&self, running: Option<&Path>) -> Option<&Path> {
        let folder = Path::new(&self.location);
        if (running.is_some() && self.version != crate::APP_DISPLAY_VERSION)
            || self.quiet_command != format!("{} /S", self.command)
            || self.icon != folder.join("SumaFile.exe").to_str()?
            || !matches_setup(
                running.unwrap_or(folder),
                folder,
                &self.command,
                self.msi.as_deref().map(Path::new),
            )
        {
            return None;
        }
        Some(folder)
    }

    fn verify(&self, running: Option<&Path>, key: &str) -> Option<InstalledSetup> {
        let folder = self.checked_folder(running)?;
        let installed = inventory::Installation::open(
            folder,
            &self.version,
            self.choices,
            key,
            Admission::Current,
        )
        .ok()?;
        Some(InstalledSetup {
            folder: folder.to_owned(),
            proof: installed.source_proof().ok()?,
        })
    }

    fn transition(
        &self,
        trial: &Path,
        key: &str,
        phase: inventory::Phase,
        expected: &str,
    ) -> Option<CheckedTransition<'_>> {
        // The extracted helper must enforce forward-only updates even when
        // Setup is called directly, including before the registration write.
        if !super::is_newer_version(crate::APP_DISPLAY_VERSION, &self.version) {
            return None;
        }
        let folder = self.checked_folder(None)?;
        let (version, admission) = match phase {
            inventory::Phase::Original => (self.version.as_str(), Admission::Current),
            inventory::Phase::Replaced => (crate::APP_DISPLAY_VERSION, Admission::Pending),
        };
        let installed =
            inventory::Installation::open(folder, version, self.choices, key, admission).ok()?;
        if matches!(phase, inventory::Phase::Original) && installed.source_proof().ok()? != expected
        {
            return None;
        }
        let registration = serde_json::to_vec(self).ok()?;
        let continuity = installed
            .continuity(trial, key, &registration, phase)
            .ok()?;
        let path = inventory::previous_root(trial).ok()?;
        let previous = match phase {
            inventory::Phase::Original => installed.retain(&path, &self.version, key),
            inventory::Phase::Replaced => {
                inventory::Installation::retained(&path, &self.version, self.choices, key)
            }
        }
        .ok()?
        .source_proof()
        .ok()?;
        let proof = bind_selection(&continuity, &previous);
        if matches!(phase, inventory::Phase::Replaced) && proof != expected {
            return None;
        }
        Some(CheckedTransition {
            installed,
            proof,
            previous,
        })
    }
}

#[cfg(windows)]
pub(super) fn registered_setup(running: &Path) -> Option<InstalledSetup> {
    let key = configured_public_key()?;
    let registration = Registration::read()?;
    let result = registration.verify(Some(running), key)?;
    (Registration::read()? == registration).then_some(result)
}

#[cfg(windows)]
fn check_transition(
    phase: inventory::Phase,
    expected: &str,
    workspace: super::checkpoint::StoppedWorkspace<'_>,
) -> Option<String> {
    super::validate_sha256(expected).ok()?;
    let exe = std::env::current_exe().ok()?;
    let registration = Registration::read()?;
    let checked =
        registration.transition(exe.parent()?, configured_public_key()?, phase, expected)?;
    // Retain every installed pin during the workspace and ownership checks.
    // A new file can still have appeared while hashing the private host.
    workspace.verify().ok()?;
    checked.installed.verify_membership().ok()?;
    if Registration::read()? != registration {
        return None;
    }
    match phase {
        inventory::Phase::Original => Some(checked.proof),
        inventory::Phase::Replaced => checked.activation(),
    }
}

/// The destination's embedded helper runs under the Setup maintenance
/// gate after the old service exits. Return a binding to the state which
/// must survive replacement, without running code from the installation.
#[cfg(windows)]
pub fn verify_setup_source(checkpoint: &str, expected: &str) -> Result<String, String> {
    let workspace = super::checkpoint::StoppedWorkspace::open(checkpoint)?;
    check_transition(inventory::Phase::Original, expected, workspace)
        .ok_or_else(|| "Could not verify the original Setup installation or transition.".into())
}

/// Only for a checked update, after extraction and before registration.
#[cfg(windows)]
pub fn verify_setup_target(checkpoint: &str, proof: &str) -> Result<String, String> {
    let workspace = super::checkpoint::StoppedWorkspace::open(checkpoint)?;
    check_transition(inventory::Phase::Replaced, proof, workspace)
        .ok_or_else(|| "Could not verify the installed Setup target.".into())
}

/// Qualify the signed, fully selected package in an extracted directory.
/// This does not consult or change installation registration.
#[cfg(windows)]
pub fn verify_setup_inventory() -> Result<(), String> {
    let check = || {
        let exe = std::env::current_exe().ok()?;
        inventory::verify_extracted(exe.parent()?, configured_public_key()?).ok()
    };
    check().ok_or_else(|| "Could not verify the extracted Setup inventory.".into())
}

#[cfg(windows)]
fn read_selection(name: &str) -> Option<bool> {
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_DWORD};
    let key: Vec<_> = SETUP.encode_utf16().chain([0]).collect();
    let name: Vec<_> = name.encode_utf16().chain([0]).collect();
    let mut value = 0u32;
    let mut bytes = size_of::<u32>() as u32;
    // SAFETY: Both names are terminated. The destination is one DWORD.
    let status = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            key.as_ptr(),
            name.as_ptr(),
            RRF_RT_REG_DWORD,
            std::ptr::null_mut(),
            std::ptr::from_mut(&mut value).cast(),
            &mut bytes,
        )
    };
    (status == ERROR_SUCCESS && bytes == 4 && value <= 1).then_some(value == 1)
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
