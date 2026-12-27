//! Exercise the last checks on a real, pinned PE without launching a process
//! or changing the machine's Setup registration.
use super::{
    current_platform_key, hex_encode, installer_version, update_installer_path,
    verify_downloaded_signature, DownloadedUpdate, LatestManifest, SelectedSetup, StartedSetup,
    VerifiedInstaller, SIGNATURE_BYTES, TRUSTED_ASSET_PREFIX, TRUSTED_INSTALLER_SUFFIX,
};
use base64::{engine::general_purpose::STANDARD, Engine as _};
use ed25519_dalek::{Signer, SigningKey};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Foundation::ERROR_SHARING_VIOLATION;

const FOLDER: &str = r"C:\Test Setup\SumaFile";

fn fixture() -> (VerifiedInstaller, LatestManifest) {
    // Use the same versioned Windows fixture as the PE reader test. Sign only
    // a disposable copy with an ephemeral test key.
    let source = PathBuf::from(std::env::var_os("SystemRoot").unwrap()).join(r"System32\cmd.exe");
    let [major, minor, patch] = installer_version(&source).unwrap();
    let version = format!("{major}.{minor}.{patch}");
    let bytes = fs::read(source).unwrap();
    let mut seed = [0; 32];
    getrandom::fill(&mut seed).unwrap();
    let key = SigningKey::from_bytes(&seed);
    let public_key = STANDARD.encode(key.verifying_key().to_bytes());
    let signature = STANDARD.encode(key.sign(&bytes).to_bytes());
    let downloaded = DownloadedUpdate {
        path: update_installer_path().unwrap(),
        size: bytes.len() as u64,
        sha256: hex_encode(Sha256::digest(&bytes)),
    };
    let manifest = serde_json::from_value(json!({
        "version": version,
        "install_ready": true,
        "platforms": { (current_platform_key()): {
            "url": format!("{TRUSTED_ASSET_PREFIX}latest/download/SumaFile_{version}{TRUSTED_INSTALLER_SUFFIX}"),
            "signature": signature, "sha256": downloaded.sha256, "size": downloaded.size,
        }}
    })).unwrap();
    fs::File::create_new(&downloaded.path)
        .unwrap()
        .write_all(&bytes)
        .unwrap();
    let pin = verify_downloaded_signature(&downloaded, &signature, &public_key).unwrap();
    (
        VerifiedInstaller {
            path: downloaded.path,
            pin,
        },
        manifest,
    )
}

fn exercise(
    (downloaded, manifest): (VerifiedInstaller, LatestManifest),
    refresh: impl FnOnce(LatestManifest) -> Result<LatestManifest, String>,
    owner: impl FnOnce() -> Option<PathBuf>,
    launch: impl FnOnce() -> Result<StartedSetup, String>,
) -> Result<(), String> {
    let package = manifest.update_package().unwrap();
    let offer = serde_json::from_value(json!({
        "version": manifest.version, "channel": manifest.channel,
        "url": package.url, "sha256": package.sha256, "size": package.size,
    }))
    .unwrap();
    let signature = package.signature.to_owned();
    let version = manifest.version.clone();
    let path = downloaded.path.clone();
    let mut started = false;
    let result = downloaded.handoff(
        SelectedSetup {
            offer: &offer,
            version: &version,
            signature: &signature,
            folder: Path::new(FOLDER),
        },
        || refresh(manifest),
        owner,
        |file, folder| {
            assert_eq!(file, path.as_path());
            assert_eq!(folder, Path::new(FOLDER));
            assert!(fs::File::open(file).is_ok());
            let denied = fs::File::options().write(true).open(file).unwrap_err();
            assert_eq!(denied.raw_os_error(), Some(ERROR_SHARING_VIOLATION as i32));
            let outcome = launch();
            started = outcome.is_ok();
            outcome
        },
    );
    if started {
        fs::remove_file(&path).expect("Setup owns a retained, unpinned file once started");
    } else {
        assert!(
            !path.try_exists().unwrap(),
            "unstarted Setup must be discarded"
        );
    }
    result
}

fn same_owner() -> Option<PathBuf> {
    Some(PathBuf::from(FOLDER))
}

fn must_not_launch() -> Result<StartedSetup, String> {
    panic!("a refused update reached the launcher")
}

#[test]
fn a_mismatched_pe_version_is_discarded_before_refresh() {
    let (downloaded, mut manifest) = fixture();
    manifest.version = "0.1.2".into();
    let platform = manifest.platforms.get_mut(current_platform_key()).unwrap();
    platform.url =
        format!("{TRUSTED_ASSET_PREFIX}latest/download/SumaFile_0.1.2{TRUSTED_INSTALLER_SUFFIX}");
    let error = exercise(
        (downloaded, manifest),
        |_| panic!("refresh preceded the PE version check"),
        same_owner,
        must_not_launch,
    );
    assert!(error.unwrap_err().contains("not the 0.1.2"));
}

#[test]
fn a_failed_refresh_blocks_launch() {
    let error = exercise(
        fixture(),
        |_| Err("offline".into()),
        same_owner,
        must_not_launch,
    );
    assert_eq!(error, Err("offline".into()));
}

#[test]
fn a_withdrawal_during_download_blocks_launch() {
    let error = exercise(
        fixture(),
        |mut manifest| {
            manifest.install_ready = Some(false);
            Ok(manifest)
        },
        same_owner,
        must_not_launch,
    );
    assert!(error.unwrap_err().contains("not available"));
}

#[test]
fn a_replaced_signature_blocks_launch_even_if_the_offer_fields_match() {
    let error = exercise(
        fixture(),
        |mut manifest| {
            let platform = manifest.platforms.get_mut(current_platform_key()).unwrap();
            platform.signature = Some(STANDARD.encode([17u8; SIGNATURE_BYTES]));
            Ok(manifest)
        },
        same_owner,
        must_not_launch,
    );
    assert!(error.unwrap_err().contains("update changed"));
}

#[test]
fn a_missing_or_moved_owner_blocks_launch() {
    for owner in [None, Some(PathBuf::from(r"C:\Other Setup"))] {
        let error = exercise(fixture(), Ok, || owner, must_not_launch);
        assert!(error.unwrap_err().contains("ownership changed"));
    }
}

#[test]
fn launch_failure_discards_the_verified_file() {
    let result = exercise(fixture(), Ok, same_owner, || Err("launch failed".into()));
    assert_eq!(result, Err("launch failed".into()));
}

#[test]
fn registration_failure_after_launch_keeps_the_verified_file() {
    let result = exercise(fixture(), Ok, same_owner, || {
        Ok(StartedSetup {
            registration: Err("registration failed".into()),
        })
    });
    assert_eq!(result, Err("registration failed".into()));
}

pub(super) fn expect_success(downloaded: VerifiedInstaller, manifest: LatestManifest) {
    let mut launched = false;
    exercise((downloaded, manifest), Ok, same_owner, || {
        launched = true;
        Ok(StartedSetup {
            registration: Ok(()),
        })
    })
    .unwrap();
    assert!(launched);
}

#[test]
fn unchanged_offer_and_owner_hand_off_the_pinned_file() {
    let (downloaded, manifest) = fixture();
    expect_success(downloaded, manifest);
}
