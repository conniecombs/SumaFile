//! Match the reader capability in PilotInstallation.Membership and keep the
//! marker pinned through admission, file mutation and receipt settlement.
use simplefile_core::checksum::sha256_bytes;
use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Read};
use std::os::windows::fs::OpenOptionsExt;
use std::path::Path;
use sumafile_transfer::staging;
use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ};

#[derive(Clone, Copy)]
pub(super) enum Reader {
    Reviewed,
    Replacement,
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
    let current = format!("replace-v9:{suffix}");
    let mut bytes = Vec::new();
    (&mut marker)
        .take(current.len() as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    let legacy =
        matches!(required, Reader::Reviewed) && bytes == format!("move-v7:{suffix}").as_bytes();
    if (!legacy && bytes != current.as_bytes())
        || simplefile_core::file_ops::has_alternate_streams(&marker).map_err(|e| e.to_string())?
    {
        return Err("Missing or incompatible managed transfer membership".into());
    }
    Ok(Some(marker))
}
