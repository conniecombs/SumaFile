use super::{network, server_key, storage, DriveKind, Endpoint, Root};
use std::collections::HashMap;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc;
use std::time::{Duration, Instant};

// Limit the total time spent waiting, including driver calls. A stuck driver
// retains its worker permit until it actually exits. Repeated timeouts cannot
// leak a fresh thread per operation. No work is queued after a timeout.
const BUDGET: Duration = Duration::from_millis(180);
const MAX_WORKERS: usize = 4;
const MAX_ROOTS: usize = 128;
const MAX_PROBE_BYTES: usize = 1024 * 1024;

struct Permit;
static RUNNING: AtomicUsize = AtomicUsize::new(0);

impl Permit {
    fn acquire() -> Option<Self> {
        RUNNING
            .try_update(Ordering::AcqRel, Ordering::Acquire, |n| {
                (n < MAX_WORKERS).then_some(n + 1)
            })
            .ok()
            .map(|_| Self)
    }
}

impl Drop for Permit {
    fn drop(&mut self) {
        RUNNING.fetch_sub(1, Ordering::Release);
    }
}

pub(super) fn remote(host: &str, mut endpoint: Endpoint) -> Endpoint {
    let Some(permit) = Permit::acquire() else {
        return endpoint;
    };
    let (tx, rx) = mpsc::channel();
    let deadline = Instant::now() + BUDGET;
    let host = host.to_owned();
    let _ = std::thread::Builder::new()
        .name("transfer-link".into())
        .spawn(move || {
            let _permit = permit;
            let _ = tx.send(network::cached(&host, deadline, false));
        });
    if let Ok(hints) = rx.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
        hints.apply(&mut endpoint);
    }
    endpoint
}

pub(super) struct Group {
    root: Root,
    paths: Vec<(usize, String)>,
}

pub(super) enum Found {
    Root(usize, Endpoint),
    Path(usize, Endpoint),
    CheckedThrough(usize, usize),
    Connection(String, network::Hints),
}

/// Resolve a batch in input order. The budget is shared by all paths, even
/// if several mapped drives are unavailable. Put the destination first.
/// No UNC root is opened. Only local metadata and cached network state are used.
pub fn resolve(paths: &[String]) -> Vec<Endpoint> {
    resolve_with(paths, BUDGET, collect)
}

pub(super) fn resolve_with(
    paths: &[String],
    budget: Duration,
    probe: impl FnOnce(Vec<Group>, mpsc::Sender<Found>, Instant) + Send + 'static,
) -> Vec<Endpoint> {
    let mut roots = HashMap::new();
    let mut groups = Vec::new();
    let mut endpoints = Vec::new();
    let mut membership = Vec::with_capacity(paths.len());
    let mut remaining = MAX_PROBE_BYTES;
    for (index, path) in paths.iter().enumerate() {
        let root = Root::parse(path);
        let group = *roots.entry(root.clone()).or_insert_with(|| {
            endpoints.push(root.fallback());
            groups.push(Group {
                root,
                paths: Vec::new(),
            });
            groups.len() - 1
        });
        membership.push(group);
        if group < MAX_ROOTS && matches!(&groups[group].root, Root::Local(_)) {
            if remaining >= path.len() {
                groups[group].paths.push((index, path.clone()));
            }
            remaining = remaining.saturating_sub(path.len());
        }
    }
    groups.truncate(MAX_ROOTS);

    let mut overrides = HashMap::new();
    let mut hints = HashMap::new();
    let mut checked = vec![None; endpoints.len()];
    if !groups.is_empty() {
        if let Some(permit) = Permit::acquire() {
            let (tx, rx) = mpsc::channel();
            let deadline = Instant::now() + budget;
            let _ = std::thread::Builder::new()
                .name("transfer-route".into())
                .spawn(move || {
                    let _permit = permit;
                    probe(groups, tx, deadline);
                });
            while let Ok(answer) =
                rx.recv_timeout(deadline.saturating_duration_since(Instant::now()))
            {
                match answer {
                    Found::Root(group, endpoint) => endpoints[group] = endpoint,
                    Found::Path(index, endpoint) => {
                        overrides.insert(index, endpoint);
                    }
                    Found::CheckedThrough(group, index) => checked[group] = Some(index),
                    Found::Connection(server, connection) => {
                        hints.insert(server, connection);
                    }
                }
            }
        }
    }
    for endpoint in &mut endpoints {
        if let Some(connection) = endpoint.server.as_ref().and_then(|k| hints.get(k)) {
            connection.apply(endpoint);
        }
    }
    membership
        .into_iter()
        .enumerate()
        .map(|(i, group)| {
            overrides.remove(&i).unwrap_or_else(|| {
                let mut root = endpoints[group].clone();
                // A drive letter alone cannot tell whether an unchecked path
                // is a cloud placeholder or lies below a nested mount.
                if root.confirmed && root.server.is_none() && checked[group].is_none_or(|n| i > n) {
                    root.confirmed = false;
                    root.kind = DriveKind::Unknown;
                    root.disks.clear();
                }
                root
            })
        })
        .collect()
}

fn collect(groups: Vec<Group>, tx: mpsc::Sender<Found>, deadline: Instant) {
    let mut hosts = std::collections::BTreeSet::new();
    let mut local = Vec::new();
    // Publish share identities before slower device / interface queries.
    for (group, item) in groups.into_iter().enumerate() {
        if Instant::now() >= deadline {
            return;
        }
        let (root, binding) = match &item.root {
            Root::Local(root) => storage::redirect(root),
            _ => (item.root.clone(), None),
        };
        if let Root::Share(host, share) = root {
            if tx
                .send(Found::Root(
                    group,
                    Endpoint {
                        binding,
                        ..Endpoint::share(&host, &share)
                    },
                ))
                .is_err()
            {
                return;
            }
            hosts.insert(host);
        } else if let Root::Local(root) = root {
            local.push((group, root, item.paths, binding));
        }
    }
    let mut volumes = storage::Volumes::default();
    for (group, root, paths, binding) in &local {
        if Instant::now() >= deadline
            || tx
                .send(Found::Root(
                    *group,
                    Endpoint {
                        binding: *binding,
                        ..volumes.root(root)
                    },
                ))
                .is_err()
        {
            return;
        }
        if let Some((index, path)) = paths.first() {
            if let Some(volume) = volumes.descendant(root, path) {
                if tx
                    .send(Found::Path(
                        *index,
                        Endpoint {
                            binding: *binding,
                            ..volume
                        },
                    ))
                    .is_err()
                {
                    return;
                }
            }
            if tx.send(Found::CheckedThrough(*group, *index)).is_err() {
                return;
            }
        }
    }
    for host in hosts {
        if Instant::now() >= deadline {
            return;
        }
        let answer = network::cached(&host, deadline, true);
        if tx
            .send(Found::Connection(server_key(&host), answer))
            .is_err()
        {
            return;
        }
    }
    for (group, root, paths, binding) in local {
        let count = paths.len();
        for (position, (index, path)) in paths.into_iter().enumerate().skip(1) {
            if Instant::now() >= deadline {
                return;
            }
            if let Some(volume) = volumes.descendant(&root, &path) {
                if tx
                    .send(Found::Path(index, Endpoint { binding, ..volume }))
                    .is_err()
                {
                    return;
                }
            }
            if ((position + 1) % 64 == 0 || position + 1 == count)
                && tx.send(Found::CheckedThrough(group, index)).is_err()
            {
                return;
            }
        }
    }
}
