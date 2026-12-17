//! Matching the unnamed data stream is enough to find candidates, not to discard a copy.
//! Compare the extra data on the checked files and keep the named streams open until
//! the action completes. A query failure must leave the affected copy alone.
use super::{read, Ctx};
use crate::file_ops::{
    alternate_stream_names, extended_attributes, same_extended_attributes, stream_path,
    ExtendedAttribute,
};
use std::ffi::OsString;
use std::fs::{File, Metadata, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::Path;
use sumafile_transfer::staging::{open_file_identity, FileIdentity};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_ENCRYPTED, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE, FILE_SHARE_READ,
};

struct Stream {
    name: OsString,
    digest: [u8; 32],
    _guard: File,
}

pub(super) struct ExtraData {
    attributes: Vec<ExtendedAttribute>,
    streams: Vec<Stream>,
    encrypted: bool,
}

fn names(file: &File) -> Result<Vec<OsString>, String> {
    let mut names = alternate_stream_names(file)
        .map_err(|e| format!("Cannot check alternate data streams: {e}"))?;
    names.sort_unstable();
    Ok(names)
}

fn attributes(file: &File) -> Result<Vec<ExtendedAttribute>, String> {
    extended_attributes(file).map_err(|e| format!("Cannot read extended attributes: {e}"))
}

impl ExtraData {
    pub(super) fn read(
        file: &File,
        path: &Path,
        meta: &Metadata,
        identity: FileIdentity,
        ctx: &Ctx,
    ) -> Result<Self, String> {
        let mut streams = Vec::new();
        for name in names(file)? {
            if ctx.cancelled() {
                return Err("cancelled".into());
            }
            let mut stream = OpenOptions::new()
                .read(true)
                .share_mode(FILE_SHARE_READ | FILE_SHARE_DELETE)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
                .open(stream_path(path, &name))
                .map_err(|e| format!("Cannot open a data stream on {}: {e}", path.display()))?;
            if open_file_identity(&stream) != Some(identity) {
                return Err(format!(
                    "A data stream no longer belongs to {}",
                    path.display()
                ));
            }
            let digest = read::whole_open(&mut stream, ctx)
                .map_err(|e| format!("Cannot check a data stream on {}: {e}", path.display()))?;
            streams.push(Stream {
                name,
                digest,
                _guard: stream,
            });
        }
        Ok(Self {
            attributes: attributes(file)?,
            streams,
            encrypted: meta.file_attributes() & FILE_ATTRIBUTE_ENCRYPTED != 0,
        })
    }

    pub(super) fn require_same(&self, kept: &Self, path: &Path) -> Result<(), String> {
        if self.encrypted != kept.encrypted {
            return Err(format!(
                "{} has different encryption settings",
                path.display()
            ));
        }
        if !same_extended_attributes(&self.attributes, &kept.attributes) {
            return Err(format!(
                "{} has different extended attributes",
                path.display()
            ));
        }
        fn parts(s: &Stream) -> (&OsString, [u8; 32]) {
            (&s.name, s.digest)
        }
        if !self
            .streams
            .iter()
            .map(parts)
            .eq(kept.streams.iter().map(parts))
        {
            return Err(format!(
                "{} has different alternate data streams",
                path.display()
            ));
        }
        Ok(())
    }

    pub(super) fn require_current(&self, file: &File, path: &Path) -> Result<(), String> {
        // New streams and user attributes can appear while the rest of the group is checked.
        if !self.streams.iter().map(|s| &s.name).eq(names(file)?.iter())
            || !same_extended_attributes(&self.attributes, &attributes(file)?)
        {
            return Err(format!(
                "Extra data changed on {} during comparison",
                path.display()
            ));
        }
        Ok(())
    }
}
