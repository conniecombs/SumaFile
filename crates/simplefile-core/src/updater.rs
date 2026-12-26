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
use std::time::Duration;

#[cfg(any(windows, test))]
mod ownership;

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
    // Older releases did not include this field. An explicit false
    // must stop both the offer and a later install after the manifest changes.
    install_ready: Option<bool>,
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
    let installable = manifest.update_package().is_ok()
        && configured_public_key().is_some_and(|key| decode_public_key(key).is_ok())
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

    let package = manifest.update_package()?;
    let public_key = configured_public_key().ok_or_else(|| {
        concat!(
            "Automatic update installation is not configured for this build. ",
            "Rebuild SumaFile with SIMPLEFILE_UPDATER_PUBLIC_KEY set to the ",
            "base64 Ed25519 public key that matches the release signing key."
        )
        .to_string()
    })?;
    decode_public_key(public_key)?;
    let folder = installed_by_setup_in().ok_or_else(|| {
        concat!(
            "SumaFile could not confirm that Setup owns this copy. ",
            "Download the new version from the release page: the .msi for an MSI install, the zip for a portable copy."
        )
        .to_string()
    })?;
    let downloaded = download_verified_update(&package, public_key, progress)?;
    let result = verify_installer_version(&downloaded.path, &manifest.version).and_then(|()| {
        if installed_by_setup_in().as_ref() != Some(&folder) {
            return Err("Installation ownership changed. Setup was not started.".to_string());
        }
        launch_installer(&downloaded.path, &folder)
    });
    if result.is_err() {
        let _ = std::fs::remove_file(&downloaded.path);
    }
    // Once launched, Setup owns this path even if registration failed.
    result?.registration
}

/// The folder this copy runs from, when the SumaFile setup installed it
/// there; `None` for an MSI install, a portable copy, or a build.
#[cfg(windows)]
fn installed_by_setup_in() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    let folder = exe.parent()?;
    ownership::registered_setup(folder).then(|| folder.to_path_buf())
}

#[cfg(not(windows))]
fn installed_by_setup_in() -> Option<PathBuf> {
    None
}

impl LatestManifest {
    fn update_package(&self) -> Result<UpdatePackage<'_>, String> {
        if self.install_ready == Some(false) {
            return Err("This release is not available for automatic installation.".to_string());
        }
        let platform = current_platform_key();
        let package = self
            .platforms
            .get(platform)
            .ok_or_else(|| format!("Update manifest does not include a package for {platform}."))?
            .update_package()?;
        let version = self.version.trim();
        let version = version.strip_prefix('v').unwrap_or(version);
        let expected = format!("/SumaFile_{version}{TRUSTED_INSTALLER_SUFFIX}");
        if version_parts(&self.version).is_none() || !package.url.ends_with(&expected) {
            return Err("The update package name does not match the release version.".to_string());
        }
        Ok(package)
    }
}

impl ManifestPlatform {
    fn update_package(&self) -> Result<UpdatePackage<'_>, String> {
        validate_update_url(&self.url)?;
        let signature = self
            .signature
            .as_deref()
            .filter(|value| !value.trim().is_empty())
            .ok_or_else(|| "Update manifest is missing installer signature.".to_string())?;
        decode_signature(signature)?;
        let sha256 = self
            .sha256
            .as_deref()
            .map(str::trim)
            .filter(|value| !value.is_empty())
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
    progress: F,
) -> Result<DownloadedUpdate, String>
where
    F: FnMut(u64, u64),
{
    let path = update_installer_path()?;
    let downloaded = download_file(package.url, &path, package.size, progress)?;
    if let Err(error) = verify_download_metadata(&downloaded, package)
        .and_then(|()| verify_downloaded_signature(&downloaded, package.signature, public_key))
    {
        let _ = std::fs::remove_file(&path);
        return Err(error);
    }
    Ok(downloaded)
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
    decode_public_key(public_key_b64)?
        .verify(payload, &decode_signature(signature_b64)?)
        .map_err(|error| format!("Update signature verification failed: {error}"))
}

fn decode_public_key(value: &str) -> Result<VerifyingKey, String> {
    let bytes: [u8; PUBLIC_KEY_BYTES] = decode_base64(value, "updater public key")?
        .try_into()
        .map_err(|_| {
            format!("Updater public key must be {PUBLIC_KEY_BYTES} bytes after base64 decoding.")
        })?;
    VerifyingKey::from_bytes(&bytes).map_err(|error| format!("Invalid updater public key: {error}"))
}

fn decode_signature(value: &str) -> Result<Signature, String> {
    let bytes: [u8; SIGNATURE_BYTES] = decode_base64(value, "update signature")?
        .try_into()
        .map_err(|_| {
            format!("Update signature must be {SIGNATURE_BYTES} bytes after base64 decoding.")
        })?;
    Ok(Signature::from_bytes(&bytes))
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
    let valid_path = match url[TRUSTED_ASSET_PREFIX.len()..]
        .split('/')
        .collect::<Vec<_>>()
        .as_slice()
    {
        ["latest", "download", file] => file.starts_with("SumaFile_"),
        ["download", tag, file] => version_parts(tag).is_some() && file.starts_with("SumaFile_"),
        _ => false,
    };
    if !valid_path
        || !url
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b":/._-+".contains(&b))
    {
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
    let (Some((candidate, prerelease)), Some((current, was_prerelease))) =
        (version_parts(candidate), version_parts(current))
    else {
        return false;
    };
    // SumaFile restarted at 0.8.0. The shared latest-release URL can still
    // return a signed legacy 1.x build. Keep both offers and installs on
    // the 0.x line until a new stable release has a distinct upgrade path.
    if current[0] == 0 && candidate[0] != 0 {
        return false;
    }
    candidate > current || (candidate == current && was_prerelease && !prerelease)
}

/// The offer and the installer's version resource must compare the same
/// three numbers. Older manifests can omit a trailing zero component.
fn version_parts(version: &str) -> Option<([u64; 3], bool)> {
    let version = version.trim();
    let version = version.strip_prefix('v').unwrap_or(version);
    let valid_suffix = |value: &str| {
        value.split('.').all(|word| {
            !word.is_empty() && word.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
        })
    };
    let version = match version.split_once('+') {
        Some((core, build)) if valid_suffix(build) => core,
        Some(_) => return None,
        None => version,
    };
    let (core, prerelease) = match version.split_once('-') {
        Some((core, tag)) if valid_suffix(tag) => (core, true),
        Some(_) => return None,
        None => (version, false),
    };
    let mut parts = [0; 3];
    for (i, number) in core.split('.').enumerate() {
        *parts.get_mut(i)? = u64::from(number.parse::<u16>().ok()?);
    }
    Some((parts, prerelease))
}

fn update_installer_path() -> Result<PathBuf, String> {
    let mut nonce = [0u8; 16];
    getrandom::fill(&mut nonce).map_err(|error| error.to_string())?;
    Ok(std::env::temp_dir().join(format!("sumafile-update-{}.exe", hex_encode(nonce))))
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
    progress: F,
) -> Result<DownloadedUpdate, String>
where
    F: FnMut(u64, u64),
{
    let response = http_agent(DOWNLOAD_TIMEOUTS)
        .get(url)
        .call()
        .map_err(|error| format!("Failed to download update: {error}"))?;
    let mut file = std::fs::File::create_new(path)
        .map_err(|error| format!("Failed to create update file: {error}"))?;
    let result = write_download(
        response.into_body().into_reader(),
        &mut file,
        path,
        total,
        progress,
    );
    drop(file);
    if result.is_err() {
        let _ = std::fs::remove_file(path);
    }
    result
}

fn write_download(
    mut reader: impl Read,
    file: &mut std::fs::File,
    path: &Path,
    total: u64,
    mut progress: impl FnMut(u64, u64),
) -> Result<DownloadedUpdate, String> {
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
    if version_parts(manifest_version).is_some_and(|(named, _)| named == installer) {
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
fn launch_installer(path: &Path, folder: &Path) -> Result<crate::writer_child::Launch, String> {
    use std::os::windows::process::CommandExt;
    // Use the running folder after rechecking its registration.
    // `/D=` must be the last argument and must not be quoted,
    // spaces in the path included: the setup takes the rest of the line.
    crate::writer_child::spawn(
        std::process::Command::new(path)
            .arg("/S")
            .raw_arg(format!("/D={}", folder.display())),
        "verified SumaFile installer",
    )
}

#[cfg(not(windows))]
fn launch_installer(_path: &Path, _folder: &Path) -> Result<crate::writer_child::Launch, String> {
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
        LatestManifest, ManifestPlatform, UpdatePackage,
    };
    use std::path::PathBuf;
    use std::time::Duration;

    /// A stray uninstaller in a portable or MSI copy must never opt it in.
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
            std::fs::write(folder.join("simplefile-service.exe"), b"service").unwrap();
        }
        std::fs::write(setup.join("uninstall.exe"), b"uninstaller").unwrap();
        std::fs::write(other.join("uninstall.exe"), b"stray").unwrap();
        std::fs::create_dir(odd.join("uninstall.exe")).unwrap();

        use super::ownership::matches_setup;
        let command =
            |dir: &std::path::Path| format!("\"{}\"", dir.join("uninstall.exe").display());
        let uninstall = command(&setup);
        assert!(matches_setup(&setup, &setup, &uninstall, None));
        assert!(matches_setup(&setup, &setup, &uninstall, Some(&other)));
        assert!(!matches_setup(&other, &setup, &uninstall, None));
        assert!(!matches_setup(&setup, &other, &uninstall, None));
        assert!(!matches_setup(&setup, &setup, &command(&other), None));
        assert!(!matches_setup(&setup, &setup, &uninstall, Some(&setup)));
        assert!(!matches_setup(&odd, &odd, &command(&odd), None));
        assert!(!matches_setup(
            &setup,
            &setup,
            &(uninstall.clone() + " /S"),
            None
        ));
        let missing = root.join("missing");
        assert!(!matches_setup(&missing, &missing, &command(&missing), None));
        std::fs::remove_file(setup.join("simplefile-service.exe")).unwrap();
        assert!(!matches_setup(&setup, &setup, &uninstall, None));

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
        let path = super::update_installer_path().unwrap();

        let result = download_file(&url, &path, declared, |_, _| {});
        let error = result.err().expect("oversized body must be rejected");
        assert!(error.contains("exceeds"), "{error}");
        assert!(!path.exists(), "partial installer left on disk");
    }

    #[test]
    fn download_never_overwrites_or_removes_an_existing_file() {
        let path = super::update_installer_path().unwrap();
        std::fs::write(&path, b"other file").unwrap();
        let url = serve_once(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok".to_vec());
        let result = download_file(&url, &path, 2, |_, _| {});
        let contents = std::fs::read(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert!(result.is_err());
        assert_eq!(contents, b"other file");
    }

    #[cfg(windows)]
    #[test]
    #[ignore = "requires a signed dist/winui setup and its updater public key"]
    fn signed_setup_passes_the_installed_updater() {
        let dist = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../dist/winui");
        let manifest: LatestManifest =
            serde_json::from_slice(&std::fs::read(dist.join("latest-winui.json")).unwrap())
                .unwrap();
        assert_eq!(manifest.version, crate::APP_DISPLAY_VERSION);
        assert_eq!(manifest.install_ready, Some(true));
        let package = manifest.update_package().unwrap();
        let setup = dist.join(package.url.rsplit('/').next().unwrap());
        let mut response = format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            package.size
        )
        .into_bytes();
        response.extend(std::fs::read(setup).unwrap());
        // Exercise download, hash, signature and the actual PE resource over
        // loopback. Never invoke a real installer from the test.
        let url = serve_once(response);
        let local = UpdatePackage {
            url: &url,
            ..package
        };
        let mut last = (0, 0);
        let key = super::configured_public_key().expect("set SIMPLEFILE_UPDATER_PUBLIC_KEY");
        let downloaded =
            super::download_verified_update(&local, key, |n, total| last = (n, total)).unwrap();
        let result = super::verify_installer_version(&downloaded.path, &manifest.version);
        std::fs::remove_file(&downloaded.path).unwrap();
        result.unwrap();
        assert_eq!(last, (local.size, local.size));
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
    fn public_beta_only_updates_within_the_zero_major_line() {
        assert!(!is_newer_version("1.0.0", "0.8.0"));
        assert!(!is_newer_version("v1.2.0", "0.8.0-nightly.1"));
        assert!(!is_newer_version("0.8.0", "0.8.0"));
        assert!(!is_newer_version("0.8.0", "0.8.1"));
        assert!(is_newer_version("0.8.0", "0.8.0-nightly.1"));
        assert!(is_newer_version("v0.8.1", "0.8.0"));
        assert!(is_newer_version("0.9.0", "0.8.1"));
    }

    #[test]
    fn a_malformed_release_cannot_trigger_a_reinstall() {
        for version in [
            "3.0.0.1",
            "4.invalid",
            "4..1",
            "4.0-",
            "4.0.0+",
            "v4.0.0/1",
            "4.0.65536",
        ] {
            assert!(!is_newer_version(version, "3.0.0"), "{version}");
            assert!(require_installer_version([3, 0, 0], version).is_err());
        }
    }

    #[test]
    fn automatic_install_requires_a_matching_package_and_honors_a_withdrawn_offer() {
        let platform = super::current_platform_key();
        let mut manifest: LatestManifest = serde_json::from_value(serde_json::json!({
            "version": "1.2.3",
            "platforms": {
                (platform): {
                    "url": "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.2.3_x64-winui-setup.exe",
                    "signature": RFC8032_EMPTY_MESSAGE_SIGNATURE,
                    "sha256": "a".repeat(64),
                    "size": 123
                }
            }
        })).unwrap();
        assert!(
            manifest.update_package().is_ok(),
            "older manifest without install_ready"
        );
        manifest.install_ready = Some(false);
        assert!(manifest.update_package().is_err());
        manifest.install_ready = Some(true);
        assert!(manifest.update_package().is_ok());
        manifest.version = "1.2.4".into();
        assert!(manifest.update_package().is_err());
        manifest.version = "1.2.3".into();
        for invalid in ["not base64", "dGVzdA=="] {
            manifest.platforms.get_mut(platform).unwrap().signature = Some(invalid.into());
            assert!(manifest.update_package().is_err());
        }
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
        for path in [
            "download/../",
            "download/%2e%2e/",
            "latest/download/../",
            "latest/download/?",
        ] {
            assert!(validate_update_url(&format!(
                "{}{path}SumaFile_1.0.1_x64-winui-setup.exe",
                super::TRUSTED_ASSET_PREFIX
            ))
            .is_err());
        }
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
