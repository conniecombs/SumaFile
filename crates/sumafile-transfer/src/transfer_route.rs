//! Passive, per-batch storage and connection hints for scheduling transfers.
//!
//! Never use these answers for file ownership, offload eligibility or a move's
//! delete decision. A share can span servers, drive letters can be reassigned,
//! and an apparent local disk can be a virtual device. There is deliberately
//! no process-wide mount cache. A new snapshot observes remaps and link changes.
pub use crate::tuning::server_key;
use crate::tuning::DriveKind;

#[cfg(windows)]
mod network;
#[cfg(windows)]
mod probe;
#[cfg(windows)]
mod storage;

#[cfg(windows)]
pub use probe::resolve;
#[cfg(windows)]
pub use storage::network_letter_leads_to;

#[cfg(not(windows))]
pub fn network_letter_leads_to(_: &str) -> Option<String> {
    None
}

/// The protocol-independent server and adapter budgets for an FTP, FTPS
/// or SFTP host. Accept a bare host or IP address, never a URI or credentials.
/// Do not infer SMB sessions or contact the host.
pub fn remote_server(host: &str) -> Endpoint {
    let host = host.trim();
    if host.is_empty()
        || host.len() > 255
        || host.contains(['@', '/', '\\', '%', '?', '#', '\0'])
        || host.contains(char::is_whitespace)
        || (host.contains(':')
            && host
                .trim_matches(['[', ']'])
                .parse::<std::net::IpAddr>()
                .is_err())
    {
        return Endpoint::unknown("unresolved-server");
    }
    let server = server_key(host);
    let endpoint = Endpoint {
        id: server.clone(),
        kind: DriveKind::Network,
        confirmed: true,
        server: Some(server),
        bus: Bus::Network,
        ..Endpoint::unknown("remote")
    };
    #[cfg(windows)]
    let endpoint = probe::remote(host, endpoint);
    endpoint
}

/// On other hosts retain lexical share identities without inferring Windows storage details.
#[cfg(not(windows))]
pub fn resolve(paths: &[String]) -> Vec<Endpoint> {
    paths
        .iter()
        .map(|path| Root::parse(path).fallback())
        .collect()
}

#[cfg(not(windows))]
pub fn commit_headroom_bytes() -> Option<u64> {
    None
}

#[cfg(windows)]
/// Current system-wide commit headroom. A hint for adjusting buffer limits,
/// never a reservation or a substitute for handling allocation failures.
pub fn commit_headroom_bytes() -> Option<u64> {
    use windows_sys::Win32::System::ProcessStatus::{GetPerformanceInfo, PERFORMANCE_INFORMATION};
    let mut info = PERFORMANCE_INFORMATION::default();
    // SAFETY: the size matches the writable, stack-allocated output structure.
    let ok = unsafe {
        GetPerformanceInfo(
            &mut info,
            std::mem::size_of::<PERFORMANCE_INFORMATION>() as u32,
        )
    };
    if ok == 0 || info.PageSize == 0 {
        return None;
    }
    (info.CommitLimit.saturating_sub(info.CommitTotal) as u64).checked_mul(info.PageSize as u64)
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum Bus {
    #[default]
    Unknown,
    Nvme,
    Sata,
    Scsi,
    Usb,
    Flash,
    Virtual,
    StoragePool,
    Network,
    Other,
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum Link {
    #[default]
    Unknown,
    Ethernet,
    Wifi,
    Tunnel,
    Cellular,
    Other,
}

/// An endpoint never contains a raw server name, path, volume label or serial.
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Endpoint {
    /// Opaque volume or share key. Equal for aliases even when link hints differ.
    pub id: String,
    /// In-memory digest of the full DOS mapping. A remap to a different
    /// subfolder may leave the share ID and all scheduling keys unchanged.
    /// Never persisted in a tuning record or used as proof of file identity.
    pub binding: Option<[u8; 32]>,
    pub kind: DriveKind,
    /// A volume GUID or a server (plus share for UNC) was identified. Does not imply reachability.
    pub confirmed: bool,
    pub server: Option<String>,
    /// All backing disk numbers Windows reported, empty if unavailable.
    pub disks: Vec<u32>,
    pub bus: Bus,
    pub file_system: Option<String>,
    pub cloud: bool,
    pub ram: bool,
    pub link: Link,
    pub metered: Option<bool>,
    /// Local interface LUIDs. More than one path can be active to a server.
    pub interfaces: Vec<u64>,
    /// An established connection to TCP port 445 is a hint, never proof of
    /// protocol negotiation, capabilities, or use of offload by this copy.
    pub smb: bool,
}

fn key(name: &str) -> String {
    blake3::hash(name.as_bytes()).to_hex().to_string()
}

impl Endpoint {
    fn unknown(root: &str) -> Self {
        Self {
            id: format!("volume:{}", key(root)),
            binding: None,
            kind: DriveKind::Unknown,
            confirmed: false,
            server: None,
            disks: Vec::new(),
            bus: Bus::Unknown,
            file_system: None,
            cloud: false,
            ram: false,
            link: Link::Unknown,
            metered: None,
            interfaces: Vec::new(),
            smb: false,
        }
    }

    fn share(host: &str, share: &str) -> Self {
        let server = server_key(host);
        Self {
            kind: DriveKind::Network,
            confirmed: true,
            server: Some(server.clone()),
            bus: Bus::Network,
            ..Self::unknown(&format!(r"{server}\{}", share.to_lowercase()))
        }
    }

    /// History must not move from one connection class to another. Keep
    /// resource identity separate so changes in cost do not bypass a limit.
    pub fn learning_key(&self) -> String {
        key(&format!(
            "route-v1|{}|{:?}|{:?}|{:?}|{:?}|{:?}|{}|{}|{}|{}|{:?}",
            self.id,
            self.kind,
            self.bus,
            self.link,
            self.metered,
            self.interfaces,
            self.cloud,
            self.ram,
            self.smb,
            self.confirmed,
            self.file_system,
        ))
    }

    /// Shared scheduling keys. The caller can apply different limits at
    /// volume, disk, server and interface granularity.
    pub fn resources(&self) -> Vec<String> {
        let mut resources = vec![self.id.clone()];
        if let Some(server) = self.server.as_ref().filter(|s| **s != self.id) {
            resources.push(server.clone());
        }
        resources.extend(self.disks.iter().map(|id| format!("disk:{id}")));
        resources.extend(self.interfaces.iter().map(|id| format!("interface:{id}")));
        resources
    }

    pub fn shares_disk(&self, other: &Self) -> bool {
        self.disks.iter().any(|id| other.disks.contains(id))
    }

    pub fn constrained(&self) -> bool {
        !self.confirmed
            || self.cloud
            || self.ram
            || matches!(
                self.bus,
                Bus::Usb | Bus::Flash | Bus::Virtual | Bus::StoragePool
            )
            || (self.bus == Bus::Network && self.server.is_none())
            || match self.kind {
                DriveKind::Network => self.link != Link::Ethernet || self.metered != Some(false),
                DriveKind::SolidState => false,
                _ => true,
            }
    }
}

#[derive(Clone, Debug, Hash, PartialEq, Eq)]
enum Root {
    Local(String),
    Share(String, String),
    Unknown,
}

fn volume_guid(name: &str) -> bool {
    name.len() == 44
        && name
            .get(..7)
            .is_some_and(|s| s.eq_ignore_ascii_case("Volume{"))
        && name.ends_with('}')
        && name.as_bytes()[7..43].iter().enumerate().all(|(i, b)| {
            if matches!(i, 8 | 13 | 18 | 23) {
                *b == b'-'
            } else {
                b.is_ascii_hexdigit()
            }
        })
}

fn share_root(unc: &str) -> Root {
    let mut parts = unc.split('\\');
    match (parts.next(), parts.next()) {
        (Some(host), Some(share))
            if !matches!(host, "" | "." | ".." | "?") && !matches!(share, "" | "." | "..") =>
        {
            Root::Share(host.to_lowercase(), share.to_lowercase())
        }
        _ => Root::Unknown,
    }
}

impl Root {
    // Parse Windows names independently of the build host. No case folding of
    // user paths outside the server/share portion is needed for learning.
    fn parse(path: &str) -> Self {
        if path.contains('\0') {
            return Self::Unknown;
        }
        let normalized;
        let path = if path.contains('/') {
            normalized = path.replace('/', "\\");
            &normalized
        } else {
            path
        };
        let path = if let Some(tail) = path.strip_prefix(r"\\?\") {
            if tail
                .get(..4)
                .is_some_and(|prefix| prefix.eq_ignore_ascii_case(r"UNC\"))
            {
                return share_root(&tail[4..]);
            }
            let name = tail.split('\\').next().unwrap_or_default();
            if volume_guid(name) {
                return Self::Local(format!(r"\\?\{name}\"));
            }
            tail
        } else if let Some(unc) = path.strip_prefix(r"\\") {
            return share_root(unc);
        } else {
            path
        };
        match path.as_bytes() {
            [letter, b':', b'\\', ..] if letter.is_ascii_alphabetic() => {
                Self::Local(format!("{}:\\", letter.to_ascii_uppercase() as char))
            }
            _ => Self::Unknown,
        }
    }

    fn fallback(&self) -> Endpoint {
        match self {
            Self::Share(host, share) => Endpoint::share(host, share),
            Self::Local(volume) => Endpoint::unknown(volume),
            Self::Unknown => Endpoint::unknown("unknown"),
        }
    }
}

#[cfg(test)]
mod tests;
