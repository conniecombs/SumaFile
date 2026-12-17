//! Network hints are local observations only. Never open a share or connect
//! to a server for scheduling, including when a DNS cache entry has expired.
use super::{Endpoint, Link};
use std::collections::BTreeSet;
use std::mem::{offset_of, size_of};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr};
use std::ptr::{null, null_mut};
use std::time::Instant;
use windows::Win32::Networking::NetworkListManager::{
    INetworkCostManager, NetworkListManager, NLM_CONNECTION_COST_UNRESTRICTED, NLM_SOCKADDR,
};
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_ALL, COINIT_MULTITHREADED,
};
use windows_sys::Win32::Foundation::{ERROR_INSUFFICIENT_BUFFER, NO_ERROR};
use windows_sys::Win32::NetworkManagement::Dns::*;
use windows_sys::Win32::NetworkManagement::IpHelper::*;
use windows_sys::Win32::NetworkManagement::Ndis::{IfOperStatusUp, TUNNEL_TYPE_NONE};
use windows_sys::Win32::Networking::WinSock::*;

#[derive(Default)]
pub(super) struct Hints {
    interfaces: BTreeSet<u64>,
    link: Link,
    metered: Option<bool>,
    smb: bool,
}

impl Hints {
    pub(super) fn apply(&self, endpoint: &mut Endpoint) {
        endpoint.interfaces = self.interfaces.iter().copied().collect();
        endpoint.link = self.link;
        endpoint.metered = self.metered;
        endpoint.smb = self.smb;
    }

    fn add_path(&mut self, id: u64, link: Link, cost: Option<bool>) {
        if self.interfaces.is_empty() {
            self.link = link;
            self.metered = cost;
        } else {
            if self.link != link {
                self.link = Link::Other;
            }
            self.metered = match (self.metered, cost) {
                (Some(true), _) | (_, Some(true)) => Some(true),
                (Some(false), Some(false)) => Some(false),
                _ => None,
            };
        }
        self.interfaces.insert(id);
    }
}

pub(super) fn cached(host: &str, deadline: Instant, share: bool) -> Hints {
    let mut hints = Hints::default();
    let addresses = addresses(host);
    if addresses.is_empty() || Instant::now() >= deadline {
        return hints;
    }
    let sessions = if share {
        smb_sources(&addresses)
    } else {
        BTreeSet::new()
    };
    hints.smb = !sessions.is_empty();
    // Prefer the local addresses of existing sessions. With no observed
    // sessions the best route is only an estimate of the likely interface.
    let paths = if sessions.is_empty() {
        addresses
            .into_iter()
            .map(|ip| (ip, None))
            .collect::<Vec<_>>()
    } else {
        sessions
            .into_iter()
            .map(|(ip, source)| (ip, Some(source)))
            .collect()
    };
    for (ip, source) in paths.into_iter().take(16) {
        if Instant::now() >= deadline {
            return Hints::default();
        }
        if let Some((id, link)) = interface(ip, source) {
            hints.add_path(id, link, cost(ip));
        }
    }
    hints
}

fn addresses(host: &str) -> BTreeSet<IpAddr> {
    let mut addresses = BTreeSet::new();
    if let Ok(ip) = host.trim_matches(['[', ']']).parse::<IpAddr>() {
        addresses.insert(ip.to_canonical());
        return addresses;
    }
    if host.len() > 255 || host.contains(['@', '$', ':', '\0']) {
        return addresses;
    }
    let host: Vec<u16> = host.encode_utf16().chain([0]).collect();
    for kind in [DNS_TYPE_A, DNS_TYPE_AAAA] {
        let mut first = null_mut();
        // SAFETY: terminated host buffer and valid list out-parameter. The
        // NO_WIRE_QUERY flag restricts DnsQuery to the local resolver cache.
        let status = unsafe {
            DnsQuery_W(
                host.as_ptr(),
                kind,
                DNS_QUERY_NO_WIRE_QUERY | DNS_QUERY_NO_NETBT | DNS_QUERY_NO_MULTICAST,
                null_mut(),
                &mut first,
                null_mut(),
            )
        };
        if status != NO_ERROR || first.is_null() {
            continue;
        }
        let mut node = first;
        while !node.is_null() && addresses.len() < 16 {
            // SAFETY: DNS owns this list until DnsFree. A and AAAA union
            // members are read only on matching type and payload size.
            unsafe {
                match ((*node).wType, (*node).wDataLength) {
                    (DNS_TYPE_A, 4) => {
                        addresses.insert(IpAddr::V4(Ipv4Addr::from(
                            (*node).Data.A.IpAddress.to_ne_bytes(),
                        )));
                    }
                    (DNS_TYPE_AAAA, 16) => {
                        addresses.insert(
                            IpAddr::V6(Ipv6Addr::from((*node).Data.AAAA.Ip6Address.IP6Byte))
                                .to_canonical(),
                        );
                    }
                    _ => (),
                }
                node = (*node).pNext;
            }
        }
        // SAFETY: release the original record list once, including CNAMEs.
        unsafe { DnsFree(first.cast(), DnsFreeRecordList) };
    }
    addresses
}

/// GetTcp[6]Table2's trailing array has a runtime size. Use the real row
/// offset and reject truncated or excessively large tables. A race that grows
/// the table simply leaves this optional hint unknown.
fn table<T>(get: unsafe extern "system" fn(*mut T, *mut u32, i32) -> u32) -> Vec<u64> {
    let mut bytes = 0;
    // SAFETY: both Windows table functions support a null size query.
    if unsafe { get(null_mut(), &mut bytes, 0) } != ERROR_INSUFFICIENT_BUFFER
        || !(4..=4 * 1024 * 1024).contains(&bytes)
    {
        return Vec::new();
    }
    let mut words = vec![0u64; (bytes as usize).div_ceil(8)];
    // SAFETY: aligned storage for at least the requested byte count.
    if unsafe { get(words.as_mut_ptr().cast(), &mut bytes, 0) } == NO_ERROR {
        words
    } else {
        Vec::new()
    }
}

fn smb_sources(addresses: &BTreeSet<IpAddr>) -> BTreeSet<(IpAddr, IpAddr)> {
    let mut found = BTreeSet::new();
    // Both MIB table/row layouts contain only integer fields and unions over
    // integers. Limit slices to the allocation, even on invalid row counts.
    macro_rules! rows {
        ($words:ident, $table:ty, $row:ty) => {{
            let offset = offset_of!($table, table);
            let count = $words.first().copied().unwrap_or(0) as u32 as usize;
            if count == 0 || count > ($words.len() * 8).saturating_sub(offset) / size_of::<$row>() {
                &[] as &[$row]
            } else {
                // SAFETY: bounds checked above. The table and row offsets
                // meet the alignment of these Win32 row structures.
                unsafe {
                    std::slice::from_raw_parts(
                        $words.as_ptr().byte_add(offset).cast::<$row>(),
                        count,
                    )
                }
            }
        }};
    }
    if addresses.iter().any(IpAddr::is_ipv4) {
        let words = table(GetTcpTable2);
        for row in rows!(words, MIB_TCPTABLE2, MIB_TCPROW2) {
            let remote = IpAddr::from(row.dwRemoteAddr.to_ne_bytes());
            if row.dwState == MIB_TCP_STATE_ESTAB as u32
                && u16::from_be(row.dwRemotePort as u16) == 445
                && addresses.contains(&remote)
            {
                found.insert((remote, IpAddr::from(row.dwLocalAddr.to_ne_bytes())));
            }
        }
    }
    if addresses.iter().any(IpAddr::is_ipv6) {
        let words = table(GetTcp6Table2);
        for row in rows!(words, MIB_TCP6TABLE2, MIB_TCP6ROW2) {
            // SAFETY: IN6_ADDR is a 16-byte union over two integer layouts.
            let remote = IpAddr::from(unsafe { row.RemoteAddr.u.Byte });
            if row.State == MIB_TCP_STATE_ESTAB
                && u16::from_be(row.dwRemotePort as u16) == 445
                && addresses.contains(&remote)
            {
                found.insert((remote, IpAddr::from(unsafe { row.LocalAddr.u.Byte })));
            }
        }
    }
    found
}

fn socket(ip: IpAddr) -> SOCKADDR_INET {
    let mut socket = SOCKADDR_INET::default();
    match ip {
        IpAddr::V4(ip) => {
            socket.Ipv4.sin_family = AF_INET;
            socket.Ipv4.sin_addr.S_un.S_addr = u32::from_ne_bytes(ip.octets());
        }
        IpAddr::V6(ip) => {
            socket.Ipv6.sin6_family = AF_INET6;
            socket.Ipv6.sin6_addr.u.Byte = ip.octets();
        }
    }
    socket
}

fn interface(ip: IpAddr, source: Option<IpAddr>) -> Option<(u64, Link)> {
    let source = source.map(socket);
    let mut route = MIB_IPFORWARD_ROW2::default();
    let mut chosen = SOCKADDR_INET::default();
    // SAFETY: route lookup is local. Both optional input and output storage
    // remain valid for the synchronous calls.
    let status = unsafe {
        GetBestRoute2(
            null(),
            0,
            source.as_ref().map_or(null(), std::ptr::from_ref),
            &socket(ip),
            0,
            &mut route,
            &mut chosen,
        )
    };
    if status != NO_ERROR {
        return None;
    }
    let mut row = MIB_IF_ROW2 {
        InterfaceLuid: route.InterfaceLuid,
        ..Default::default()
    };
    // SAFETY: row carries a LUID from GetBestRoute2.
    if unsafe { GetIfEntry2(&mut row) } != NO_ERROR || row.OperStatus != IfOperStatusUp {
        return None;
    }
    // SAFETY: Value is the full 64-bit representation of the LUID.
    Some((
        unsafe { row.InterfaceLuid.Value },
        classify(row.Type, row.TunnelType),
    ))
}

fn classify(kind: u32, tunnel: i32) -> Link {
    match kind {
        IF_TYPE_TUNNEL | IF_TYPE_PPP => Link::Tunnel,
        _ if tunnel != TUNNEL_TYPE_NONE => Link::Tunnel,
        IF_TYPE_IEEE80211 => Link::Wifi,
        IF_TYPE_ETHERNET_CSMACD => Link::Ethernet,
        IF_TYPE_WWANPP | IF_TYPE_WWANPP2 => Link::Cellular,
        _ => Link::Other,
    }
}

fn cost(ip: IpAddr) -> Option<bool> {
    let mut destination = NLM_SOCKADDR::default();
    // NLM_SOCKADDR is byte storage for a SOCKADDR_IN or SOCKADDR_IN6.
    match ip {
        IpAddr::V4(ip) => {
            destination.data[..2].copy_from_slice(&AF_INET.to_ne_bytes());
            destination.data[4..8].copy_from_slice(&ip.octets());
        }
        IpAddr::V6(ip) => {
            destination.data[..2].copy_from_slice(&AF_INET6.to_ne_bytes());
            destination.data[8..24].copy_from_slice(&ip.octets());
        }
    }
    // SAFETY: a dedicated worker initializes COM, makes a read-only cost
    // request for this destination, and releases the interface before COM.
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().ok()?;
        let result =
            CoCreateInstance::<_, INetworkCostManager>(&NetworkListManager, None, CLSCTX_ALL)
                .ok()
                .and_then(|api| {
                    let mut flags = 0;
                    api.GetCost(&mut flags, &destination).ok()?;
                    (flags != 0).then_some(flags != NLM_CONNECTION_COST_UNRESTRICTED.0 as u32)
                });
        CoUninitialize();
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn multichannel_uses_all_interface_budgets_and_the_more_cautious_cost() {
        let mut hints = Hints::default();
        hints.add_path(13, Link::Ethernet, Some(false));
        hints.add_path(7, Link::Wifi, None);
        assert_eq!(hints.metered, None);
        hints.add_path(7, Link::Wifi, Some(true));
        let mut endpoint = Endpoint::share("fixture.invalid", "share");
        hints.apply(&mut endpoint);
        assert_eq!(endpoint.interfaces, [7, 13]);
        assert_eq!(endpoint.metered, Some(true));
        assert_eq!(endpoint.link, Link::Other);
        assert!(endpoint.constrained());
        for key in ["interface:7", "interface:13"] {
            assert!(endpoint.resources().iter().any(|item| item == key));
        }
    }

    #[test]
    fn network_classification_uses_interface_and_tunnel_type() {
        for (kind, expected) in [
            (IF_TYPE_ETHERNET_CSMACD, Link::Ethernet),
            (IF_TYPE_IEEE80211, Link::Wifi),
            (IF_TYPE_PPP, Link::Tunnel),
            (IF_TYPE_WWANPP2, Link::Cellular),
            (0, Link::Other),
        ] {
            assert_eq!(classify(kind, TUNNEL_TYPE_NONE), expected);
        }
        assert_eq!(classify(IF_TYPE_ETHERNET_CSMACD, 1), Link::Tunnel);
    }

    #[test]
    fn literal_addresses_need_no_dns() {
        for s in ["192.0.2.8", "2001:db8::2"] {
            let ip = s.parse::<IpAddr>().unwrap();
            assert_eq!(addresses(s), BTreeSet::from([ip]));
        }
        assert!(addresses("webdav@ssl").is_empty());
    }
}
