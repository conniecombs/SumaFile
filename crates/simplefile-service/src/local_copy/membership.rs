//! Match the reader capability in PilotInstallation.Membership and keep the
//! marker pinned through admission, file mutation and receipt settlement.
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Read};
use std::os::windows::fs::OpenOptionsExt;
use std::path::Path;
use sumafile_transfer::staging;
use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ};

// Each enrollment promises every reader from the preceding version.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub(super) enum Reader {
    Reviewed = 2,
    Replacement = 3,
    VerifiedMove = 4,
    Folder = 5,
    Preservation = 6,
}

pub(super) fn pin(profile: &Path, required: Reader) -> Result<Option<File>, String> {
    let profiles = profile.parent().and_then(Path::parent);
    let named = |path: Option<&Path>, name: &str| {
        path.and_then(Path::file_name).is_some_and(|part| {
            part.to_str()
                .is_some_and(|part| part.eq_ignore_ascii_case(name))
        })
    };
    let path = profile.join("pilot-member.bin");
    let root = profiles.and_then(Path::parent);
    if !named(profiles, "profiles") || !named(root, "pilot-install") {
        return match fs::symlink_metadata(path) {
            Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
            _ => Err("Cannot verify the transfer profile's installation".into()),
        };
    }
    let root = root.ok_or("Missing managed installation")?;
    let member = profile
        .parent()
        .and_then(Path::file_name)
        .and_then(|n| n.to_str());
    if !member.is_some_and(super::catalog::valid_id) {
        return Err("Invalid managed profile name".into());
    }
    let mut marker = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|e| format!("Cannot pin managed membership: {e}"))?;
    super::migration::ordinary(&marker)?;
    let identity = |path| -> Result<String, String> {
        let id = staging::file_id_from_handle(&super::directory(path)?)
            .ok_or("Missing managed directory identity")?;
        Ok(format!("{:x}.{:x}", id.0, id.1))
    };
    let install = sha256_bytes(
        format!(
            "sumafile/pilot-trial/windows-x64\0{}\0{}",
            root.to_str().ok_or("Invalid installation path")?,
            identity(root)?
        )
        .as_bytes(),
    );
    let suffix = format!("{install}:{}", identity(profile)?);
    // The prefix records the highest reader promised at enrollment. Later
    // trial upgrades cannot grant a capability to an older installation.
    let mut contents = String::new();
    (&mut marker)
        .take(("verified-v10:".len() + suffix.len() + 1) as u64)
        .read_to_string(&mut contents)
        .map_err(|e| e.to_string())?;
    let (prefix, binding) = contents
        .split_once(':')
        .ok_or("Invalid managed membership")?;
    let enrolled = match prefix {
        "move-v7" => Reader::Reviewed,
        "replace-v9" => Reader::Replacement,
        "verified-v10" => Reader::VerifiedMove,
        "folder-v11" => Reader::Folder,
        "review-v5" => Reader::Preservation,
        _ => return Err("Unknown managed transfer membership".into()),
    };
    if enrolled < required
        || binding != suffix
        || simplefile_core::file_ops::has_alternate_streams(&marker).map_err(|e| e.to_string())?
    {
        return Err("Missing or incompatible managed transfer membership".into());
    }
    Ok(Some(marker))
}
