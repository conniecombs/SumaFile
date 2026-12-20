//! Local-only metadata. Resolve DOS drive mappings before walking names and
//! stop at an unrecognized reparse point rather than following its target.
use super::{Bus, DriveKind, Endpoint, Root};
use std::collections::HashMap;
use std::mem::{offset_of, size_of};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::{Component, Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{
    ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Storage::FileSystem::*;
use windows_sys::Win32::System::Ioctl::*;
use windows_sys::Win32::System::SystemServices::{
    IO_REPARSE_TAG_CLOUD, IO_REPARSE_TAG_CLOUD_MASK, IO_REPARSE_TAG_MOUNT_POINT,
    IO_REPARSE_TAG_ONEDRIVE,
};
use windows_sys::Win32::System::WindowsProgramming::*;
use windows_sys::Win32::System::IO::DeviceIoControl;

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}

fn text(units: &[u16]) -> Option<String> {
    let end = units.iter().position(|&c| c == 0)?;
    String::from_utf16(&units[..end])
        .ok()
        .filter(|s| !s.is_empty())
}

/// Resolve just the requested network letter. The caller bounds any wait
/// on the Windows network provider. This does not open a remote directory.
pub fn network_letter_leads_to(drive_path: &str) -> Option<String> {
    use windows_sys::Win32::Foundation::{ERROR_MORE_DATA, NO_ERROR};
    use windows_sys::Win32::NetworkManagement::WNet::WNetGetConnectionW;

    let local = drive_path.trim_end_matches(['\\', '/']);
    if !matches!(local.as_bytes(), [letter, b':'] if letter.is_ascii_alphabetic()) {
        return None;
    }
    let local = wide(local);
    let mut len = 260;
    let mut remote = vec![0u16; len as usize];
    // SAFETY: both calls receive a terminated local name and a writable
    // UTF-16 output buffer sized to the capacity passed in len.
    let mut status = unsafe { WNetGetConnectionW(local.as_ptr(), remote.as_mut_ptr(), &mut len) };
    if status == ERROR_MORE_DATA && (261..=32768).contains(&len) {
        remote.resize(len as usize, 0);
        status = unsafe { WNetGetConnectionW(local.as_ptr(), remote.as_mut_ptr(), &mut len) };
    }
    if status != NO_ERROR {
        return None;
    }
    text(&remote)
        .map(|path| path.trim().to_string())
        .filter(|path| !path.is_empty())
}

fn device(letter: &str) -> Option<String> {
    let mut target = vec![0; 32768];
    // SAFETY: both buffers are valid for the call. Only the first, current
    // target in the returned MULTI_SZ is relevant.
    let n = unsafe {
        QueryDosDeviceW(
            wide(letter).as_ptr(),
            target.as_mut_ptr(),
            target.len() as u32,
        )
    };
    (n != 0).then(|| text(&target)).flatten()
}

/// SUBST may itself point within another mapped drive. Follow only DOS
/// mappings and use a finite limit for malformed or circular substitutions.
pub(super) fn redirect(root: &str) -> (Root, Option<[u8; 32]>) {
    binding_with(root, device, network_letter_leads_to)
}

fn binding_with(
    root: &str,
    target: impl Fn(&str) -> Option<String>,
    mapping: impl Fn(&str) -> Option<String>,
) -> (Root, Option<[u8; 32]>) {
    fn bind(previous: Option<[u8; 32]>, name: &str) -> Option<[u8; 32]> {
        let mut digest = blake3::Hasher::new();
        digest.update(&previous.unwrap_or_default());
        digest.update(name.trim_end_matches('\\').to_lowercase().as_bytes());
        Some(*digest.finalize().as_bytes())
    }
    let mut digest = None;
    let mut local = root.to_owned();
    for _ in 0..8 {
        if local.as_bytes().get(1) != Some(&b':') {
            return (Root::Local(local), digest);
        }
        let letter = &local[..2];
        let Some(device) = target(letter) else {
            return (Root::Local(local), digest);
        };
        if let Some(path) = device.strip_prefix(r"\??\") {
            digest = bind(digest, path);
            let path = match path.strip_prefix(r"UNC\") {
                Some(share) => format!(r"\\{share}"),
                None => path.to_string(),
            };
            match Root::parse(&path) {
                Root::Local(_) => {
                    local = format!("{}\\{}", path.trim_end_matches('\\'), &local[3..]);
                    continue;
                }
                other => return (other, digest),
            }
        }
        // WNetGetConnection returns the mapped name without opening the share.
        // Skip provider calls on normal local disks.
        if !device.starts_with(r"\Device\HarddiskVolume") && !device.starts_with(r"\Device\CdRom") {
            if let Some(remote) = mapping(letter) {
                if let share @ Root::Share(..) = Root::parse(&remote) {
                    digest = bind(digest, &remote);
                    return (share, digest);
                }
            }
        }
        return (Root::Local(local), digest);
    }
    (Root::Unknown, digest)
}

#[cfg(test)]
fn redirect_with(
    root: &str,
    target: impl Fn(&str) -> Option<String>,
    mapping: impl Fn(&str) -> Option<String>,
) -> Root {
    binding_with(root, target, mapping).0
}

#[derive(Default)]
pub(super) struct Volumes {
    roots: HashMap<String, Endpoint>,
    parents: HashMap<PathBuf, Entry>,
}

#[derive(Clone)]
enum Entry {
    Ordinary,
    Missing,
    Mount(Endpoint),
    Cloud,
    Opaque,
}

impl Volumes {
    pub(super) fn root(&mut self, root: &str) -> Endpoint {
        if let Some(known) = self.roots.get(root) {
            return known.clone();
        }
        let mut result = Endpoint::unknown(root);
        if let Root::Local(base) = Root::parse(root) {
            result = describe(&base);
            // A SUBST root can itself be below a folder mount.
            if base != root {
                self.roots.insert(base.clone(), result.clone());
                if let Some(mounted) = self.descendant(&base, root) {
                    result = mounted;
                }
            }
        }
        self.roots.insert(root.to_owned(), result.clone());
        result
    }

    /// Each parent is asked about once per batch. A missing leaf (common for
    /// new destinations) inherits the nearest known parent's volume.
    pub(super) fn descendant(&mut self, root: &str, path: &str) -> Option<Endpoint> {
        let initial = self.roots.get(root)?;
        if !initial.confirmed || initial.cloud || initial.kind == DriveKind::Network {
            return None;
        }
        let mut selected = None;
        let mut name = PathBuf::from(root);
        let mut parts = Path::new(path).components().skip(2).peekable();
        while let Some(part) = parts.next() {
            let Component::Normal(part) = part else {
                return Some(Endpoint::unknown(root));
            };
            name.push(part);
            let entry = if let Some(cached) = self.parents.get(&name) {
                cached.clone()
            } else if parts.peek().is_some() && self.parents.len() < 4096 {
                self.parents
                    .entry(name.clone())
                    .or_insert_with(|| entry_at(&name))
                    .clone()
            } else {
                entry_at(&name)
            };
            match entry {
                Entry::Ordinary => (),
                Entry::Missing => break,
                Entry::Mount(mount) if !mount.confirmed || mount.cloud => return Some(mount),
                Entry::Mount(mount) => selected = Some(mount),
                Entry::Cloud => return Some(cloud_endpoint(selected.as_ref().unwrap_or(initial))),
                Entry::Opaque => return Some(Endpoint::unknown(root)),
            }
        }
        selected
    }
}

fn cloud_endpoint(volume: &Endpoint) -> Endpoint {
    Endpoint {
        cloud: true,
        kind: DriveKind::Unknown,
        ..volume.clone()
    }
}

fn cloud(attrs: u32, tag: u32) -> bool {
    attrs
        & (FILE_ATTRIBUTE_OFFLINE
            | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
            | FILE_ATTRIBUTE_RECALL_ON_OPEN)
        != 0
        || tag & !IO_REPARSE_TAG_CLOUD_MASK == IO_REPARSE_TAG_CLOUD
        || tag == IO_REPARSE_TAG_ONEDRIVE
}

fn entry_at(name: &Path) -> Entry {
    let Some(path) = name.to_str() else {
        return Entry::Opaque;
    };
    let wide_path = wide(path);
    // SAFETY: terminated path, no file data is opened.
    let attrs = unsafe { GetFileAttributesW(wide_path.as_ptr()) };
    if attrs == INVALID_FILE_ATTRIBUTES {
        return match std::io::Error::last_os_error()
            .raw_os_error()
            .map(|n| n as u32)
        {
            Some(ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND) => Entry::Missing,
            _ => Entry::Opaque,
        };
    }
    if cloud(attrs, 0) {
        return Entry::Cloud;
    }
    if attrs & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
        return Entry::Ordinary;
    }
    let mut data = WIN32_FIND_DATAW::default();
    // SAFETY: FindFirstFile returns metadata of the reparse point itself.
    // Release the search handle without enumerating any further entries.
    let handle = unsafe { FindFirstFileW(wide_path.as_ptr(), &mut data) };
    if handle == INVALID_HANDLE_VALUE {
        return Entry::Opaque;
    }
    unsafe { FindClose(handle) };
    if cloud(attrs, data.dwReserved0) {
        return Entry::Cloud;
    }
    if data.dwReserved0 == IO_REPARSE_TAG_MOUNT_POINT {
        return Entry::Mount(describe(&format!("{path}\\")));
    }
    Entry::Opaque
}

fn describe(root: &str) -> Endpoint {
    let mut result = Endpoint::unknown(root);
    let path = wide(root);
    // SAFETY: root is an absolute, terminated drive or mount path.
    let drive_type = unsafe { GetDriveTypeW(path.as_ptr()) };
    match drive_type {
        DRIVE_REMOTE => {
            result.kind = DriveKind::Network;
            return result;
        }
        DRIVE_RAMDISK => result.ram = true,
        DRIVE_CDROM => result.kind = DriveKind::Optical,
        DRIVE_REMOVABLE => result.kind = DriveKind::Removable,
        DRIVE_FIXED => (),
        _ => return result,
    }
    let mut name = [0; 64];
    // SAFETY: the output is a fixed local buffer with length in UTF-16 units.
    if unsafe {
        GetVolumeNameForVolumeMountPointW(path.as_ptr(), name.as_mut_ptr(), name.len() as u32)
    } == 0
    {
        return result;
    }
    let Some(volume) = text(&name) else {
        return result;
    };
    let mut fs = [0; 128];
    let mut serial = 0;
    // SAFETY: this asks only for the filesystem and serial of the named volume.
    if unsafe {
        GetVolumeInformationW(
            name.as_ptr(),
            null_mut(),
            0,
            &mut serial,
            null_mut(),
            null_mut(),
            fs.as_mut_ptr(),
            fs.len() as u32,
        )
    } != 0
    {
        result.file_system = text(&fs);
    }
    result.id = format!(
        "volume:{}",
        super::key(&format!("{}:{serial}", volume.to_lowercase()))
    );
    result.confirmed = true;
    result.cloud = result
        .file_system
        .as_deref()
        .is_some_and(crate::volume::file_system_is_remote_like);
    if result.cloud || result.ram || drive_type == DRIVE_CDROM {
        return result;
    }
    let device = wide(volume.trim_end_matches('\\'));
    // SAFETY: no read/write access is requested and all sharing is allowed.
    let handle = unsafe {
        CreateFileW(
            device.as_ptr(),
            0,
            FILE_SHARE_DELETE | FILE_SHARE_READ | FILE_SHARE_WRITE,
            null(),
            OPEN_EXISTING,
            0,
            null_mut(),
        )
    };
    if handle.is_null() || handle == INVALID_HANDLE_VALUE {
        return result;
    }
    // SAFETY: this is the only owner of the successful CreateFile handle.
    let handle = unsafe { OwnedHandle::from_raw_handle(handle) };
    let mut buf = [0u8; 16384];
    if let Some(answer) = ioctl(
        &handle,
        IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
        None,
        &mut buf,
    ) {
        result.disks = extents(answer);
    }
    if let Some(answer) = ioctl(
        &handle,
        IOCTL_STORAGE_QUERY_PROPERTY,
        Some(StorageDeviceProperty),
        &mut buf,
    ) {
        (result.bus, result.ram) = transport(answer);
    }
    if drive_type == DRIVE_FIXED
        && !matches!(result.bus, Bus::Virtual | Bus::Network | Bus::StoragePool)
    {
        let seek = ioctl(
            &handle,
            IOCTL_STORAGE_QUERY_PROPERTY,
            Some(StorageDeviceSeekPenaltyProperty),
            &mut buf,
        )
        .and_then(|answer| {
            answer.get(offset_of!(
                DEVICE_SEEK_PENALTY_DESCRIPTOR,
                IncursSeekPenalty
            ))
        })
        .map(|flag| *flag != 0);
        result.kind = DriveKind::classify(false, "Fixed", false, seek);
    }
    result
}

fn ioctl<'a>(
    handle: &OwnedHandle,
    code: u32,
    property: Option<STORAGE_PROPERTY_ID>,
    buffer: &'a mut [u8],
) -> Option<&'a [u8]> {
    let query = STORAGE_PROPERTY_QUERY {
        PropertyId: property.unwrap_or_default(),
        QueryType: PropertyStandardQuery,
        AdditionalParameters: [0],
    };
    let (input, len) = if property.is_some() {
        (
            (&query as *const STORAGE_PROPERTY_QUERY).cast(),
            size_of::<STORAGE_PROPERTY_QUERY>() as u32,
        )
    } else {
        (null(), 0)
    };
    let mut returned = 0;
    // crash-point: read-only storage property and geometry queries.
    // SAFETY: synchronous property query with live input and output buffers.
    // Decode individual bytes instead of assuming driver-sized structure layouts.
    let ok = unsafe {
        DeviceIoControl(
            handle.as_raw_handle(),
            code,
            input,
            len,
            buffer.as_mut_ptr().cast(),
            buffer.len() as u32,
            &mut returned,
            null_mut(),
        )
    };
    if ok == 0 {
        None
    } else {
        buffer.get(..returned as usize)
    }
}

fn word(data: &[u8], offset: usize) -> Option<u32> {
    Some(u32::from_le_bytes(
        data.get(offset..offset + 4)?.try_into().ok()?,
    ))
}

fn extents(data: &[u8]) -> Vec<u32> {
    let count = word(data, 0).unwrap_or_default() as usize;
    let start = offset_of!(VOLUME_DISK_EXTENTS, Extents);
    let width = size_of::<DISK_EXTENT>();
    if count > data.len().saturating_sub(start) / width {
        return Vec::new();
    }
    let mut disks: Vec<u32> = (0..count)
        .filter_map(|n| {
            word(
                data,
                start + n * width + offset_of!(DISK_EXTENT, DiskNumber),
            )
        })
        .collect();
    disks.sort_unstable();
    disks.dedup();
    disks
}

// Some virtual disk drivers advertise Fibre or iSCSI even with local
// backing. A virtual identity alone says nothing about RAM.
fn transport(data: &[u8]) -> (Bus, bool) {
    let offset =
        word(data, offset_of!(STORAGE_DEVICE_DESCRIPTOR, ProductIdOffset)).unwrap_or(0) as usize;
    let Some(bytes) = data.get(offset..).filter(|_| offset != 0) else {
        return (bus(data), false);
    };
    let end = bytes.iter().position(|&b| b == 0).unwrap_or(bytes.len());
    match String::from_utf8_lossy(&bytes[..end])
        .trim()
        .to_ascii_lowercase()
        .as_str()
    {
        "virtual" | "virtual scsi disk" | "virtual disk" => (Bus::Virtual, false),
        "ramdisk" | "ram disk" | "ram drive" => (Bus::Virtual, true),
        _ => (bus(data), false),
    }
}

#[allow(non_upper_case_globals)]
fn bus(data: &[u8]) -> Bus {
    let Some(kind) = word(data, offset_of!(STORAGE_DEVICE_DESCRIPTOR, BusType)) else {
        return Bus::Unknown;
    };
    match kind as i32 {
        BusTypeNvme => Bus::Nvme,
        BusTypeAta | BusTypeAtapi | BusTypeSata => Bus::Sata,
        BusTypeScsi | BusTypeSas => Bus::Scsi,
        BusTypeUsb => Bus::Usb,
        BusTypeMmc | BusTypeSd | BusTypeUfs => Bus::Flash,
        BusTypeVirtual | BusTypeFileBackedVirtual => Bus::Virtual,
        BusTypeSpaces | BusTypeRAID => Bus::StoragePool,
        BusTypeiScsi | BusTypeFibre => Bus::Network,
        BusTypeUnknown => Bus::Unknown,
        _ => Bus::Other,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mapped_folders_on_one_share_have_distinct_bindings() {
        let bound = |folder: &str| {
            binding_with(
                r"M:\",
                |_| Some(r"\Device\LanmanRedirector".into()),
                |_| Some(format!(r"\\NAS\files\{folder}")),
            )
        };
        let (first, a) = bound("backup");
        let (second, b) = bound("media");
        assert_eq!(first, second);
        assert!(a.is_some());
        assert_ne!(a, b);
        assert_eq!(a, bound("BACKUP").1);
    }

    #[test]
    fn a_subst_mapping_can_lead_to_a_share_or_another_volume() {
        let target = |letter: &str| match letter {
            "S:" => Some(r"\??\Y:\deep".to_owned()),
            "Y:" => Some(r"\Device\LanmanRedirector".to_owned()),
            "Q:" => Some(r"\??\UNC\NAS\DATA\folder".to_owned()),
            "X:" => Some(r"\??\D:\mounted".to_owned()),
            "D:" => Some(r"\Device\HarddiskVolume3".to_owned()),
            _ => None,
        };
        for letter in [r"S:\", r"Q:\", r"Y:\"] {
            let answer = redirect_with(letter, target, |_| Some(r"\\nas\data\folder".into()));
            assert_eq!(answer, Root::parse(r"\\NAS\Data\file"));
        }
        assert_eq!(
            redirect_with(r"X:\", target, |_| panic!("must stay local")),
            Root::Local(r"D:\mounted\".into())
        );
        assert_eq!(
            redirect_with(r"X:\", |_| Some(r"\??\X:\loop".into()), |_| None),
            Root::Unknown
        );
    }

    #[test]
    fn mount_cloud_and_reparse_boundaries_are_distinct() {
        let mut volumes = Volumes::default();
        let mut root = Endpoint::unknown("1");
        root.confirmed = true;
        let mut sub = Endpoint::unknown("2");
        sub.confirmed = true;
        volumes.roots.insert(r"D:\".into(), root);
        volumes
            .parents
            .insert(r"D:\mounted".into(), Entry::Mount(sub.clone()));
        volumes
            .parents
            .insert(r"D:\mounted\new".into(), Entry::Missing);
        volumes
            .parents
            .insert(r"D:\mounted\placeholder".into(), Entry::Cloud);
        volumes.parents.insert(r"D:\link".into(), Entry::Opaque);
        assert_eq!(
            volumes.descendant(r"D:\", r"D:\mounted\new\leaf"),
            Some(sub.clone())
        );
        let cloud = volumes
            .descendant(r"D:\", r"D:\mounted\placeholder\file")
            .unwrap();
        assert_eq!(cloud.id, sub.id);
        assert!(cloud.cloud && cloud.constrained());
        assert!(
            !volumes
                .descendant(r"D:\", r"D:\link\target")
                .unwrap()
                .confirmed
        );
    }

    #[test]
    fn cloud_variants_and_recall_attributes_do_not_require_file_access() {
        assert!(cloud(FILE_ATTRIBUTE_RECALL_ON_OPEN, 0));
        assert!(cloud(FILE_ATTRIBUTE_OFFLINE, 0));
        assert!(cloud(0, IO_REPARSE_TAG_CLOUD | 0x9000));
        assert!(!cloud(
            FILE_ATTRIBUTE_REPARSE_POINT,
            IO_REPARSE_TAG_MOUNT_POINT
        ));
    }

    #[test]
    fn disk_extents_are_complete_unique_and_sorted_or_unknown() {
        let start = offset_of!(VOLUME_DISK_EXTENTS, Extents);
        let width = size_of::<DISK_EXTENT>();
        let mut bytes = vec![0; start + 3 * width];
        bytes[..4].copy_from_slice(&3u32.to_le_bytes());
        for (n, number) in [7u32, 2, 7].into_iter().enumerate() {
            let p = start + n * width + offset_of!(DISK_EXTENT, DiskNumber);
            bytes[p..p + 4].copy_from_slice(&number.to_le_bytes());
        }
        assert_eq!(extents(&bytes), vec![2, 7]);
        assert!(extents(&bytes[..bytes.len() - 1]).is_empty());
        assert!(extents(&[]).is_empty());
        bytes[..4].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(extents(&bytes).is_empty());
    }

    #[test]
    fn a_storage_bus_is_independent_of_seek_penalty() {
        let offset = offset_of!(STORAGE_DEVICE_DESCRIPTOR, BusType);
        let mut data = vec![0; offset + 4];
        assert_eq!(bus(&data[..offset]), Bus::Unknown);
        for (kind, expected) in [
            (BusTypeNvme, Bus::Nvme),
            (BusTypeUsb, Bus::Usb),
            (BusTypeFileBackedVirtual, Bus::Virtual),
            (BusTypeiScsi, Bus::Network),
        ] {
            data[offset..].copy_from_slice(&kind.to_le_bytes());
            assert_eq!(bus(&data), expected);
        }
    }

    #[test]
    fn a_virtual_transport_needs_explicit_evidence_before_reporting_ram() {
        let mut data = vec![0; 64];
        let product = offset_of!(STORAGE_DEVICE_DESCRIPTOR, ProductIdOffset);
        let bus = offset_of!(STORAGE_DEVICE_DESCRIPTOR, BusType);
        data[product..product + 4].copy_from_slice(&48u32.to_le_bytes());
        data[bus..bus + 4].copy_from_slice(&BusTypeFibre.to_le_bytes());
        data[48..55].copy_from_slice(b"Virtual");
        assert_eq!(transport(&data), (Bus::Virtual, false));
        data[48..55].copy_from_slice(b"RAMDisk");
        assert_eq!(transport(&data), (Bus::Virtual, true));
    }
}
