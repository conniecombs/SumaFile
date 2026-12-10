use crate::models::{AppAboutInfo, UpdateInfo};
use crate::utils::hex_encode;
use crate::APP_IDENTIFIER;
use base64::{engine::general_purpose, Engine as _};
use ed25519_dalek::{Signature, Verifier, VerifyingKey};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

const APP_NAME: &str = "SumaFile";
const UPDATE_MANIFEST_URL: &str =
    "https://github.com/conniecombs/SumaFile/releases/latest/download/latest-winui.json";
const TRUSTED_ASSET_PREFIX: &str = "https://github.com/conniecombs/SumaFile/releases/";
const TRUSTED_INSTALLER_SUFFIX: &str = "_x64-winui-setup.exe";
const PUBLIC_KEY_BYTES: usize = 32;
const SIGNATURE_BYTES: usize = 64;

#[derive(Debug, Deserialize)]
struct LatestManifest {
    version: String,
    notes: Option<String>,
    pub_date: Option<String>,
    #[serde(default)]
    channel: Option<String>,
    #[serde(default)]
    platforms: HashMap<String, ManifestPlatform>,
}

#[derive(Debug, Deserialize)]
struct ManifestPlatform {
    url: String,
    #[serde(default)]
    signature: Option<String>,
    #[serde(default)]
    sha256: Option<String>,
    #[serde(default)]
    size: Option<u64>,
}

#[derive(Debug)]
struct UpdatePackage<'a> {
    url: &'a str,
    signature: &'a str,
    sha256: &'a str,
    size: u64,
}

struct DownloadedUpdate {
    path: PathBuf,
    size: u64,
    sha256: String,
}

pub fn get_app_about_info() -> AppAboutInfo {
    AppAboutInfo {
        name: APP_NAME.to_string(),
        version: crate::APP_DISPLAY_VERSION.to_string(),
        identifier: APP_IDENTIFIER.to_string(),
        os: std::env::consts::OS.to_string(),
        arch: std::env::consts::ARCH.to_string(),
        authors: env!("CARGO_PKG_AUTHORS").to_string(),
        repository: option_env!("CARGO_PKG_REPOSITORY")
            .unwrap_or("https://github.com/conniecombs/SumaFile")
            .to_string(),
    }
}

pub fn check_for_update() -> Result<Option<UpdateInfo>, String> {
    let manifest = load_manifest()?;
    if !is_newer_version(&manifest.version, crate::APP_DISPLAY_VERSION) {
        return Ok(None);
    }

    let platform = manifest.platforms.get(current_platform_key());
    let installable = platform
        .and_then(|platform| platform.update_package().ok())
        .is_some()
        && configured_public_key().is_some()
        // The update is the setup, run where this copy is. Only a copy the
        // setup itself installed is upgraded by that: an MSI install would
        // get a second, unregistered copy beside its own, and a portable
        // copy an installation somewhere else. Those get the download page.
        && installed_by_setup_in().is_some();

    Ok(Some(UpdateInfo {
        version: manifest.version,
        date: manifest.pub_date,
        body: manifest.notes,
        installable,
        channel: manifest.channel,
        url: platform.map(|platform| platform.url.clone()),
        sha256: platform.and_then(|platform| platform.sha256.clone()),
        size: platform.and_then(|platform| platform.size),
    }))
}

pub fn install_update() -> Result<(), String> {
    install_update_with_progress(|_, _| {})
}

pub fn install_update_with_progress<F>(progress: F) -> Result<(), String>
where
    F: FnMut(u64, u64),
{
    let manifest = load_manifest()?;
    if !is_newer_version(&manifest.version, crate::APP_DISPLAY_VERSION) {
        return Err("No newer SumaFile update is available.".to_string());
    }

    let platform = manifest
        .platforms
        .get(current_platform_key())
        .ok_or_else(|| {
            format!(
                "Update manifest does not include a package for {}.",
                current_platform_key()
            )
        })?;
    let package = platform.update_package()?;
    let public_key = configured_public_key().ok_or_else(|| {
        concat!(
            "Automatic update installation is not configured for this build. ",
            "Rebuild SumaFile with SIMPLEFILE_UPDATER_PUBLIC_KEY set to the ",
            "base64 Ed25519 public key that matches the release signing key."
        )
        .to_string()
    })?;
    let folder = installed_by_setup_in().ok_or_else(|| {
        concat!(
            "This copy of SumaFile was not installed by the SumaFile setup, so the setup cannot update it. ",
            "Download the new version from the release page: the .msi for an MSI install, the zip for a portable copy."
        )
        .to_string()
    })?;
    let downloaded = download_verified_update(&package, public_key, progress)?;
    if let Err(error) = verify_installer_version(&downloaded.path, &manifest.version) {
        let _ = std::fs::remove_file(&downloaded.path);
        return Err(error);
    }
    launch_installer(&downloaded.path, &folder)
}

/// The folder this copy runs from, when the SumaFile setup installed it
/// there; `None` for an MSI install, a portable copy, or a build.
fn installed_by_setup_in() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    let folder = exe.parent()?;
    is_setup_install(folder).then(|| folder.to_path_buf())
}

/// Whether `folder` is an installation the SumaFile setup made: the setup
/// writes its uninstaller there, and neither the MSI nor the portable zip
/// has one.
fn is_setup_install(folder: &Path) -> bool {
    folder.join("uninstall.exe").is_file()
}

impl ManifestPlatform {
    fn update_package(&self) -> Result<UpdatePackage<'_>, String> {
        validate_update_url(&self.url)?;
        let signature = self
            .signature
            .as_deref()
            .filter(|value| !value.trim().is_empty())
            .ok_or_else(|| "Update manifest is missing installer signature.".to_string())?;
        let sha256 = self
            .sha256
            .as_deref()
            .filter(|value| !value.trim().is_empty())
            .ok_or_else(|| "Update manifest is missing installer SHA-256.".to_string())?;
        validate_sha256(sha256)?;
        let size = self
            .size
            .filter(|value| *value > 0)
            .ok_or_else(|| "Update manifest is missing installer size.".to_string())?;

        Ok(UpdatePackage {
            url: &self.url,
            signature,
            sha256,
            size,
        })
    }
}

fn configured_public_key() -> Option<&'static str> {
    option_env!("SIMPLEFILE_UPDATER_PUBLIC_KEY").filter(|value| !value.trim().is_empty())
}

fn download_verified_update<F>(
    package: &UpdatePackage<'_>,
    public_key: &str,
    mut progress: F,
) -> Result<DownloadedUpdate, String>
where
    F: FnMut(u64, u64),
{
    let path = update_installer_path(package.url)?;
    let result = download_file(package.url, &path, package.size, |downloaded, total| {
        progress(downloaded, total)
    })
    .and_then(|downloaded| {
        verify_download_metadata(&downloaded, package)?;
        verify_downloaded_signature(&downloaded, package.signature, public_key)?;
        Ok(downloaded)
    });

    if result.is_err() {
        let _ = std::fs::remove_file(&path);
    }

    result
}

fn verify_download_metadata(
    downloaded: &DownloadedUpdate,
    package: &UpdatePackage<'_>,
) -> Result<(), String> {
    if downloaded.size != package.size {
        return Err(format!(
            "Downloaded update size mismatch. Expected {} bytes, got {} bytes.",
            package.size, downloaded.size
        ));
    }

    if !downloaded.sha256.eq_ignore_ascii_case(package.sha256) {
        return Err(format!(
            "Downloaded update SHA-256 mismatch. Expected {}, got {}.",
            package.sha256, downloaded.sha256
        ));
    }

    Ok(())
}

fn verify_payload_signature(
    payload: &[u8],
    signature_b64: &str,
    public_key_b64: &str,
) -> Result<(), String> {
    let public_key = decode_base64(public_key_b64, "updater public key")?;
    if public_key.len() != PUBLIC_KEY_BYTES {
        return Err(format!(
            "Updater public key must be {PUBLIC_KEY_BYTES} bytes after base64 decoding."
        ));
    }
    let signature = decode_base64(signature_b64, "update signature")?;
    if signature.len() != SIGNATURE_BYTES {
        return Err(format!(
            "Update signature must be {SIGNATURE_BYTES} bytes after base64 decoding."
        ));
    }

    let public_key: [u8; PUBLIC_KEY_BYTES] = public_key
        .try_into()
        .map_err(|_| "Updater public key had an unexpected length.".to_string())?;
    let signature: [u8; SIGNATURE_BYTES] = signature
        .try_into()
        .map_err(|_| "Update signature had an unexpected length.".to_string())?;
    let verifying_key = VerifyingKey::from_bytes(&public_key)
        .map_err(|error| format!("Invalid updater public key: {error}"))?;
    let signature = Signature::from_bytes(&signature);
    verifying_key
        .verify(payload, &signature)
        .map_err(|error| format!("Update signature verification failed: {error}"))
}

fn decode_base64(value: &str, label: &str) -> Result<Vec<u8>, String> {
    general_purpose::STANDARD
        .decode(value.trim())
        .map_err(|error| format!("Invalid {label}: {error}"))
}

fn validate_update_url(url: &str) -> Result<(), String> {
    if !url.starts_with(TRUSTED_ASSET_PREFIX) {
        return Err(format!(
            "Update URL must start with trusted SumaFile release prefix {TRUSTED_ASSET_PREFIX}."
        ));
    }
    if !url.ends_with(TRUSTED_INSTALLER_SUFFIX) {
        return Err(format!(
            "Update URL must point to a SumaFile x64 WinUI setup executable ending with {TRUSTED_INSTALLER_SUFFIX}."
        ));
    }
    if url.contains('\\') || url.contains(' ') {
        return Err("Update URL contains unsupported path characters.".to_string());
    }

    Ok(())
}

fn validate_sha256(value: &str) -> Result<(), String> {
    let value = value.trim();
    if value.len() != 64 || !value.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("Update manifest SHA-256 must be a 64-character hex string.".to_string());
    }

    Ok(())
}

fn load_manifest() -> Result<LatestManifest, String> {
    let content = if let Ok(json) = std::env::var("SIMPLEFILE_UPDATE_MANIFEST_JSON") {
        json
    } else if let Ok(path) = std::env::var("SIMPLEFILE_UPDATE_MANIFEST_PATH") {
        std::fs::read_to_string(path)
            .map_err(|error| format!("Failed to read update manifest: {error}"))?
    } else {
        download_text(UPDATE_MANIFEST_URL)?
    };

    serde_json::from_str(&content).map_err(|error| format!("Invalid update manifest: {error}"))
}

fn current_platform_key() -> &'static str {
    match std::env::consts::ARCH {
        "x86_64" => "windows-x86_64",
        "aarch64" => "windows-aarch64",
        _ => "windows-x86_64",
    }
}

fn is_newer_version(candidate: &str, current: &str) -> bool {
    let (candidate, candidate_prerelease) = version_parts(candidate);
    let (current, current_prerelease) = version_parts(current);
    let max_len = candidate.len().max(current.len());
    for index in 0..max_len {
        let left = *candidate.get(index).unwrap_or(&0);
        let right = *current.get(index).unwrap_or(&0);
        if left > right {
            return true;
        }
        if left < right {
            return false;
        }
    }
    // Same numeric core: a release is newer than its own prerelease, and a
    // prerelease (or build-tagged copy) is never offered over the release.
    current_prerelease && !candidate_prerelease
}

/// Numeric components of the version core, plus whether a prerelease tag
/// follows it. Build metadata (`+...`) is ignored, as semver requires.
fn version_parts(version: &str) -> (Vec<u64>, bool) {
    let version = version.trim().trim_start_matches('v');
    let (core, prerelease) = match version.find(['-', '+']) {
        Some(index) => (&version[..index], version[index..].starts_with('-')),
        None => (version, false),
    };
    let parts = core
        .split(|character: char| !character.is_ascii_digit())
        .filter(|part| !part.is_empty())
        .map(|part| part.parse().unwrap_or(0))
        .collect();
    (parts, prerelease)
}

fn update_installer_path(url: &str) -> Result<PathBuf, String> {
    let file_name = url
        .rsplit('/')
        .next()
        .filter(|value| !value.trim().is_empty())
        .unwrap_or("SumaFile-update.exe");
    let millis = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|error| error.to_string())?
        .as_millis();
    Ok(std::env::temp_dir().join(format!("sumafile-update-{millis}-{file_name}")))
}

/// Timeouts for the updater's HTTP calls. ureq's default configuration has
/// none, which let a stalled connection freeze the caller indefinitely.
#[derive(Clone, Copy, Debug)]
struct HttpTimeouts {
    connect: Duration,
    response: Duration,
    idle_read: Duration,
    global: Option<Duration>,
}

const MANIFEST_TIMEOUTS: HttpTimeouts = HttpTimeouts {
    connect: Duration::from_secs(15),
    response: Duration::from_secs(30),
    idle_read: Duration::from_secs(30),
    global: Some(Duration::from_secs(60)),
};

const DOWNLOAD_TIMEOUTS: HttpTimeouts = HttpTimeouts {
    connect: Duration::from_secs(15),
    response: Duration::from_secs(60),
    idle_read: Duration::from_secs(60),
    global: None,
};

fn http_agent(timeouts: HttpTimeouts) -> ureq::Agent {
    ureq::Agent::config_builder()
        .timeout_connect(Some(timeouts.connect))
        .timeout_send_request(Some(timeouts.connect))
        .timeout_recv_response(Some(timeouts.response))
        .timeout_per_read(Some(timeouts.idle_read))
        .timeout_global(timeouts.global)
        .build()
        .into()
}

fn download_text(url: &str) -> Result<String, String> {
    download_text_with_agent(&http_agent(MANIFEST_TIMEOUTS), url)
}

fn download_text_with_agent(agent: &ureq::Agent, url: &str) -> Result<String, String> {
    let response = agent
        .get(url)
        .call()
        .map_err(|error| format!("Failed to check for updates: {error}"))?;
    response
        .into_body()
        .read_to_string()
        .map_err(|error| format!("Failed to read update response: {error}"))
}

fn download_file<F>(
    url: &str,
    path: &Path,
    total: u64,
    mut progress: F,
) -> Result<DownloadedUpdate, String>
where
    F: FnMut(u64, u64),
{
    let response = http_agent(DOWNLOAD_TIMEOUTS)
        .get(url)
        .call()
        .map_err(|error| format!("Failed to download update: {error}"))?;
    let mut reader = response.into_body().into_reader();
    let mut file = std::fs::File::create(path)
        .map_err(|error| format!("Failed to create update file: {error}"))?;
    let mut hasher = Sha256::new();
    let mut downloaded = 0u64;
    let mut buffer = [0u8; 64 * 1024];

    loop {
        let read = reader
            .read(&mut buffer)
            .map_err(|error| format!("Failed to read update response: {error}"))?;
        if read == 0 {
            break;
        }
        // Stop at the manifest's declared size: an oversized response is
        // rejected before it fills the disk or the hash is wasted on it.
        if downloaded.saturating_add(read as u64) > total {
            return Err(format!(
                "Downloaded update exceeds the declared size of {total} bytes."
            ));
        }
        file.write_all(&buffer[..read])
            .map_err(|error| format!("Failed to write update file: {error}"))?;
        hasher.update(&buffer[..read]);
        downloaded += read as u64;
        progress(downloaded, total);
    }

    file.flush()
        .map_err(|error| format!("Failed to flush update file: {error}"))?;

    Ok(DownloadedUpdate {
        path: path.to_path_buf(),
        size: downloaded,
        sha256: hex_encode(hasher.finalize()),
    })
}

/// Verify the installer that will actually be launched: the bytes on disk,
/// read back after the download, rather than a second in-memory copy.
fn verify_downloaded_signature(
    downloaded: &DownloadedUpdate,
    signature_b64: &str,
    public_key_b64: &str,
) -> Result<(), String> {
    let payload = std::fs::read(&downloaded.path)
        .map_err(|error| format!("Failed to read downloaded update for verification: {error}"))?;
    verify_payload_signature(&payload, signature_b64, public_key_b64)
}

/// The manifest is not signed, the installer is. The installer says which
/// version it is in its own, signed bytes: one that is not the version the
/// manifest names is not started. Without this a changed manifest could
/// name a new version and point at an older installer with that
/// installer's valid signature.
fn verify_installer_version(path: &Path, manifest_version: &str) -> Result<(), String> {
    require_installer_version(installer_version(path)?, manifest_version)
}

/// Compares major, minor and patch. A prerelease tag or build metadata in
/// the manifest's version has no counterpart in the installer.
fn require_installer_version(installer: [u64; 3], manifest_version: &str) -> Result<(), String> {
    let (named, _) = version_parts(manifest_version);
    let agrees = !named.is_empty()
        && (0..3).all(|index| installer[index] == named.get(index).copied().unwrap_or(0));
    if agrees {
        return Ok(());
    }
    let [major, minor, patch] = installer;
    Err(format!(
        "The downloaded installer is SumaFile {major}.{minor}.{patch}, not the {} the update names. \
         It was not started.",
        manifest_version.trim().trim_start_matches('v')
    ))
}

/// Major, minor and patch of the product version in the file's version
/// resource (`VIProductVersion` in the installer script).
#[cfg(windows)]
fn installer_version(path: &Path) -> Result<[u64; 3], String> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileVersionInfoSizeW, GetFileVersionInfoW, VerQueryValueW, VS_FIXEDFILEINFO,
    };

    let unreadable = || "The downloaded installer does not say which version it is.".to_string();
    let wide: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let mut ignored = 0u32;
    // SAFETY: `wide` is NUL-terminated and outlives the call.
    let size = unsafe { GetFileVersionInfoSizeW(wide.as_ptr(), &mut ignored) };
    if size == 0 {
        return Err(unreadable());
    }
    let mut block = vec![0u8; size as usize];
    // SAFETY: `block` holds `size` writable bytes.
    if unsafe { GetFileVersionInfoW(wide.as_ptr(), 0, size, block.as_mut_ptr().cast()) } == 0 {
        return Err(unreadable());
    }
    let root: [u16; 2] = [u16::from(b'\\'), 0];
    let mut fixed: *mut core::ffi::c_void = std::ptr::null_mut();
    let mut fixed_len = 0u32;
    // SAFETY: `block` was filled by GetFileVersionInfoW; on success `fixed`
    // points into it and `fixed_len` is the length of what it points at.
    let found = unsafe {
        VerQueryValueW(
            block.as_ptr().cast(),
            root.as_ptr(),
            &mut fixed,
            &mut fixed_len,
        )
    };
    if found == 0
        || fixed.is_null()
        || (fixed_len as usize) < std::mem::size_of::<VS_FIXEDFILEINFO>()
    {
        return Err(unreadable());
    }
    // SAFETY: checked above that `fixed` points at a whole VS_FIXEDFILEINFO
    // inside `block`; the resource need not be aligned for the struct.
    let info = unsafe { std::ptr::read_unaligned(fixed.cast::<VS_FIXEDFILEINFO>()) };
    Ok([
        u64::from(info.dwProductVersionMS >> 16),
        u64::from(info.dwProductVersionMS & 0xFFFF),
        u64::from(info.dwProductVersionLS >> 16),
    ])
}

#[cfg(not(windows))]
fn installer_version(_path: &Path) -> Result<[u64; 3], String> {
    Err("Automatic update installation is only supported on Windows.".to_string())
}

#[cfg(windows)]
fn launch_installer(path: &Path, folder: &Path) -> Result<(), String> {
    use std::os::windows::process::CommandExt;
    // Into the folder this copy runs from, whatever folder an install
    // recorded last. `/D=` must be the last argument and must not be quoted,
    // spaces in the path included: the setup takes the rest of the line.
    std::process::Command::new(path)
        .arg("/S")
        .raw_arg(format!("/D={}", folder.display()))
        .spawn()
        .map_err(|error| format!("Failed to launch verified SumaFile installer: {error}"))?;
    Ok(())
}

#[cfg(not(windows))]
fn launch_installer(_path: &Path, _folder: &Path) -> Result<(), String> {
    Err("Automatic update installation is only supported on Windows.".to_string())
}

#[cfg(test)]
mod tests {
    #[cfg(windows)]
    use super::installer_version;
    use super::{
        download_file, download_text_with_agent, http_agent, is_newer_version,
        require_installer_version, validate_sha256, validate_update_url, verify_download_metadata,
        verify_downloaded_signature, verify_payload_signature, DownloadedUpdate, HttpTimeouts,
        ManifestPlatform, UpdatePackage,
    };
    use std::path::PathBuf;
    use std::time::Duration;

    /// The automatic update runs the setup. Only a folder the setup itself
    /// installed into has its uninstaller; an MSI install and a portable
    /// copy have the program and nothing else, and must not be offered it.
    #[test]
    fn only_a_folder_the_setup_installed_into_is_updated_by_the_setup() {
        let root = std::env::temp_dir().join(format!(
            "sumafile-updater-kind-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let setup = root.join("setup");
        let other = root.join("msi or portable");
        let odd = root.join("folder named like it");
        for folder in [&setup, &other, &odd] {
            std::fs::create_dir_all(folder).unwrap();
            std::fs::write(folder.join("SumaFile.exe"), b"program").unwrap();
        }
        std::fs::write(setup.join("uninstall.exe"), b"uninstaller").unwrap();
        std::fs::create_dir(odd.join("uninstall.exe")).unwrap();

        assert!(super::is_setup_install(&setup));
        assert!(!super::is_setup_install(&other));
        assert!(!super::is_setup_install(&odd));
        assert!(!super::is_setup_install(&root.join("missing")));

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn stalled_server_times_out_instead_of_hanging() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            if let Ok((stream, _)) = listener.accept() {
                std::thread::sleep(Duration::from_secs(3));
                drop(stream);
            }
        });
        let agent = http_agent(HttpTimeouts {
            connect: Duration::from_millis(500),
            response: Duration::from_millis(200),
            idle_read: Duration::from_millis(200),
            global: Some(Duration::from_millis(400)),
        });
        let started = std::time::Instant::now();
        let error = download_text_with_agent(&agent, &format!("http://{address}/latest.json"))
            .expect_err("a silent server must time out");
        assert!(started.elapsed() < Duration::from_secs(2), "{error}");
    }

    #[test]
    fn signature_is_verified_against_the_file_on_disk() {
        let path = std::env::temp_dir().join(format!(
            "sumafile-updater-ondisk-{}.exe",
            std::process::id()
        ));
        std::fs::write(&path, b"").unwrap();
        let downloaded = DownloadedUpdate {
            path: path.clone(),
            size: 0,
            sha256: String::new(),
        };
        verify_downloaded_signature(
            &downloaded,
            RFC8032_EMPTY_MESSAGE_SIGNATURE,
            RFC8032_PUBLIC_KEY,
        )
        .expect("empty file matches the RFC8032 empty-message signature");
        std::fs::write(&path, b"tampered after download").unwrap();
        assert!(verify_downloaded_signature(
            &downloaded,
            RFC8032_EMPTY_MESSAGE_SIGNATURE,
            RFC8032_PUBLIC_KEY
        )
        .is_err());
        let _ = std::fs::remove_file(&path);
    }

    const RFC8032_PUBLIC_KEY: &str = "11qYAYKxCrfVS/7TyWQHOg7hcvPapiMlrwIaaPcHURo=";
    const RFC8032_EMPTY_MESSAGE_SIGNATURE: &str =
        "5VZDAMNgrHKQhuLMgG6CioSHfx645dl02HPgZSJJAVVfuIIVkKM7rMYeOXAc+bRr0lv18FlbviRlUUFDjnoQCw==";

    #[test]
    fn prerelease_and_build_suffixes_are_not_newer_than_the_release() {
        assert!(!is_newer_version("1.1.0-beta.2", "1.1.0"));
        assert!(!is_newer_version("1.0.2+build5", "1.0.2"));
        assert!(is_newer_version("1.1.0", "1.1.0-beta.2"));
        assert!(is_newer_version("1.1.1-rc.1", "1.1.0"));
    }

    fn serve_once(response: Vec<u8>) -> String {
        use std::io::{Read, Write};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            if let Ok((mut stream, _)) = listener.accept() {
                let mut request = [0u8; 4096];
                let _ = stream.read(&mut request);
                let _ = stream.write_all(&response);
                let _ = stream.flush();
            }
        });
        format!("http://{address}/update.exe")
    }

    #[test]
    fn download_stops_once_the_body_exceeds_the_declared_size() {
        let declared = 1024u64;
        let body = vec![b'x'; 8 * 1024];
        let mut response = format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            body.len()
        )
        .into_bytes();
        response.extend_from_slice(&body);
        let url = serve_once(response);
        let path = std::env::temp_dir().join(format!(
            "sumafile-updater-cap-{}-{}.exe",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));

        let result = download_file(&url, &path, declared, |_, _| {});
        let _ = std::fs::remove_file(&path);
        let error = result.err().expect("oversized body must be rejected");
        assert!(error.contains("exceeds"), "{error}");
    }

    /// The manifest is not signed, the installer is. A manifest that names
    /// a new version and points at an older installer, with that
    /// installer's own valid signature, would take the user back to it.
    #[test]
    fn an_installer_must_be_the_version_the_manifest_names() {
        assert_eq!(require_installer_version([1, 2, 0], "v1.2.0"), Ok(()));
        assert_eq!(require_installer_version([1, 2, 0], "1.2.0-beta.1"), Ok(()));
        assert_eq!(require_installer_version([1, 2, 0], "1.2"), Ok(()));
        assert_eq!(
            require_installer_version([1, 10, 3], "1.10.3+build7"),
            Ok(())
        );

        assert_eq!(
            require_installer_version([1, 0, 1], "9.9.9"),
            Err(
                "The downloaded installer is SumaFile 1.0.1, not the 9.9.9 the update names. \
                 It was not started."
                    .to_string()
            )
        );
        assert!(require_installer_version([1, 2, 0], "1.2.1").is_err());
        assert!(require_installer_version([1, 2, 0], "").is_err());
    }

    #[cfg(windows)]
    #[test]
    fn an_installers_version_is_read_from_the_file_itself() {
        let system_root = std::env::var_os("SystemRoot").expect("SystemRoot is set");
        let cmd = PathBuf::from(system_root).join("System32").join("cmd.exe");
        let version = installer_version(&cmd).unwrap();
        assert!(version[0] >= 10, "cmd.exe says it is {version:?}");

        let plain = std::env::temp_dir().join(format!(
            "sumafile-updater-no-version-{}.exe",
            std::process::id()
        ));
        std::fs::write(&plain, b"not a program").unwrap();
        let read = installer_version(&plain);
        let _ = std::fs::remove_file(&plain);
        assert!(read.is_err(), "{read:?}");
    }

    #[test]
    fn version_compare_handles_multi_digit_parts() {
        assert!(is_newer_version("v1.10.0", "1.9.9"));
        assert!(!is_newer_version("1.1.0", "1.1.0"));
        assert!(!is_newer_version("1.0.9", "1.1.0"));
    }

    #[test]
    fn platform_metadata_requires_signed_sumafile_setup() {
        let valid = ManifestPlatform {
            url: "https://github.com/conniecombs/SumaFile/releases/download/v1.2.3/SumaFile_1.2.3_x64-winui-setup.exe".to_string(),
            signature: Some(RFC8032_EMPTY_MESSAGE_SIGNATURE.to_string()),
            sha256: Some("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855".to_string()),
            size: Some(123),
        };
        assert!(valid.update_package().is_ok());

        let missing_signature = ManifestPlatform {
            signature: Some(String::new()),
            ..valid
        };
        assert!(missing_signature.update_package().is_err());
    }

    #[test]
    fn update_urls_are_allowlisted() {
        assert!(validate_update_url(
            "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.0.1_x64-winui-setup.exe"
        )
        .is_ok());
        assert!(validate_update_url(
            "https://example.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.0.1_x64-winui-setup.exe"
        )
        .is_err());
        assert!(validate_update_url(
            "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.0.1_x64-winui.msi"
        )
        .is_err());
    }

    #[test]
    fn sha256_must_be_hex_encoded() {
        assert!(validate_sha256(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        )
        .is_ok());
        assert!(validate_sha256("not-a-hash").is_err());
    }

    #[test]
    fn payload_signature_uses_ed25519() {
        verify_payload_signature(&[], RFC8032_EMPTY_MESSAGE_SIGNATURE, RFC8032_PUBLIC_KEY)
            .expect("valid RFC8032 signature");
        assert!(verify_payload_signature(
            b"tampered",
            RFC8032_EMPTY_MESSAGE_SIGNATURE,
            RFC8032_PUBLIC_KEY
        )
        .is_err());
    }

    #[test]
    fn downloaded_metadata_must_match_manifest() {
        let package = UpdatePackage {
            url: "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.0.1_x64-winui-setup.exe",
            signature: RFC8032_EMPTY_MESSAGE_SIGNATURE,
            sha256: "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            size: 0,
        };
        let downloaded = DownloadedUpdate {
            path: PathBuf::from("SumaFile_1.0.1_x64-winui-setup.exe"),
            size: 0,
            sha256: package.sha256.to_string(),
        };

        verify_download_metadata(&downloaded, &package).expect("matching metadata");
        let wrong_hash = DownloadedUpdate {
            sha256: "0000000000000000000000000000000000000000000000000000000000000000".to_string(),
            ..downloaded
        };
        assert!(verify_download_metadata(&wrong_hash, &package).is_err());
    }
}
