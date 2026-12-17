//! Local, cross-process interlock for destinations with an uncertain write.
//! Markers are independent of the potentially disconnected destination. Each
//! writer adds its own generation; acknowledging an old dialog cannot clear
//! a newer incident. File locks disappear on process exit, markers do not.
use crate::reliability::{Failure, UNCERTAIN_DESTINATION_PREFIX};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};

/// The same root for the service and a remote backend running separately.
pub fn directory() -> Option<PathBuf> {
    crate::app_data::app_data_dir()
        .ok()
        .map(|root| root.join("transfers"))
}

/// Gate keys shared by native jobs, startup recovery and remote downloads.
pub fn destination_scope(
    destination: &str,
    endpoint: Option<&crate::transfer_route::Endpoint>,
) -> Vec<String> {
    // Keep the spelling as well as the share key. A disconnected mapped
    // letter may be unresolvable just when its last transfer needs review.
    let mut scopes = vec![crate::path_conflict::path_collision_key(Path::new(
        destination,
    ))];
    if let Some(endpoint) = endpoint.filter(|e| e.server.is_some()) {
        scopes.push(endpoint.id.clone());
    }
    scopes
}

fn uncertain(why: impl std::fmt::Display) -> Failure {
    Failure::from(format!("{UNCERTAIN_DESTINATION_PREFIX} {why}"))
}

fn unavailable(error: io::Error) -> Failure {
    uncertain(format!(
        "Cannot check the local transfer review record: {error}"
    ))
}

fn normalized(path: &Path) -> PathBuf {
    #[cfg(windows)]
    let text = path.to_string_lossy().replace('/', "\\").to_lowercase();
    #[cfg(windows)]
    let path = PathBuf::from(if let Some(unc) = text.strip_prefix(r"\\?\unc\") {
        format!(r"\\{unc}")
    } else if let Some(local) = text
        .strip_prefix(r"\\?\")
        .filter(|p| p.as_bytes().get(1) == Some(&b':'))
    {
        local.to_owned()
    } else {
        text
    });
    let mut out = PathBuf::new();
    for component in path.components() {
        match component {
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                out.pop();
            }
            _ => out.push(component),
        }
    }
    out
}

pub struct Gate {
    owner: String,
    _locks: Vec<File>,
    pending: PathBuf,
    keys: Vec<String>,
    publish: Vec<String>,
}

impl Gate {
    fn open(root: &Path, scopes: &[String], exclusive: bool) -> Result<Self, Failure> {
        if scopes.is_empty() {
            return Err(uncertain("No destination to review"));
        }
        let root = root.join("review");
        fs::create_dir_all(&root).map_err(unavailable)?;
        // A parent operation can enter a held subfolder, and vice versa.
        // Match in both directions without holding siblings on the same volume.
        // Only the exact names are used as locks. A matching ancestor has
        // its own exact lock, taken shared by a child writer as well.
        let digest = |key: &str| blake3::hash(key.as_bytes()).to_hex().to_string();
        let mut keys = Vec::new();
        let mut publish = Vec::new();
        for scope in scopes {
            let path = Path::new(scope);
            if path.is_absolute() {
                let normalized = normalized(path);
                let key = crate::path_conflict::path_collision_key(&normalized);
                publish.push(digest(&key));
                keys.push(digest(&key));
                keys.push(digest(&format!("below:{key}")));
                for parent in normalized.ancestors().skip(1) {
                    let key = crate::path_conflict::path_collision_key(parent);
                    keys.push(digest(&key));
                    publish.push(digest(&format!("below:{key}")));
                }
            } else {
                keys.push(digest(scope));
                publish.push(digest(scope));
            }
        }
        let owner = publish[0].clone();
        publish.sort_unstable();
        publish.dedup();
        keys.sort_unstable();
        keys.dedup();
        // Sharding bounds the number of empty lock files left behind.
        let mut shards = keys.iter().map(|key| &key[..2]).collect::<Vec<_>>();
        shards.dedup();
        let mut locks = Vec::new();
        for shard in shards {
            let file = OpenOptions::new()
                .create(true)
                .truncate(false)
                .read(true)
                .write(true)
                .open(root.join(format!("{shard}.lock")))
                .map_err(unavailable)?;
            let locked = if exclusive {
                file.try_lock()
            } else {
                file.try_lock_shared()
            };
            locked.map_err(|_| {
                uncertain("A transfer or review is still active. Check again after it ends.")
            })?;
            locks.push(file);
        }
        Ok(Self {
            owner,
            _locks: locks,
            pending: root.join("pending"),
            keys,
            publish,
        })
    }

    pub fn enter(root: &Path, scopes: &[String]) -> Result<Self, Failure> {
        let gate = Self::open(root, scopes, false)?;
        gate.check()?;
        Ok(gate)
    }

    fn markers(&self) -> Result<Vec<PathBuf>, Failure> {
        let mut markers = Vec::new();
        let entries = match fs::read_dir(&self.pending) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(markers),
            other => other.map_err(unavailable)?,
        };
        for entry in entries {
            let entry = entry.map_err(unavailable)?;
            let path = entry.path();
            if !path.extension().is_some_and(|ext| ext == "review")
                || !entry.file_type().map_err(unavailable)?.is_file()
            {
                continue;
            }
            let mut keys = String::new();
            let file = match File::open(&path) {
                Err(e) if e.kind() == io::ErrorKind::NotFound => continue,
                other => other.map_err(unavailable)?,
            };
            file.take(64 * 1024 * 1024)
                .read_to_string(&mut keys)
                .map_err(unavailable)?;
            if !keys.ends_with('\n') || keys.lines().any(|key| key.len() != 64) {
                return Err(uncertain(
                    "The local transfer review record is incomplete. Check both locations.",
                ));
            }
            if keys
                .lines()
                .any(|key| self.keys.binary_search_by(|k| k.as_str().cmp(key)).is_ok())
            {
                markers.push(path);
            }
        }
        markers.sort_unstable();
        Ok(markers)
    }

    pub fn check(&self) -> Result<(), Failure> {
        if self.markers()?.is_empty() {
            Ok(())
        } else {
            Err(uncertain("A previous transfer needs review. Check the originals and destination in Transfers before continuing."))
        }
    }

    /// All spellings of a destination belong to one incident. Releasing
    /// it through a mapped letter also releases its UNC alias.
    pub fn hold(&self) -> Result<(), Failure> {
        let marker = format!(
            "{}-{}.review",
            self.owner,
            crate::ids::generate_transfer_operation_id()
        );
        fs::create_dir_all(&self.pending).map_err(unavailable)?;
        let marker = self.pending.join(marker);
        let staged = marker.with_extension("new");
        let mut file = File::create_new(&staged).map_err(unavailable)?;
        let mut keys = self.publish.join("\n");
        keys.push('\n');
        file.write_all(keys.as_bytes())
            .and_then(|()| file.sync_all())
            .map_err(unavailable)?;
        drop(file);
        fs::rename(staged, marker).map_err(unavailable)
    }

    /// Empty expected token reads. Releasing only acknowledges the exact
    /// set displayed and never touches the user's files or journal.
    pub fn review(root: &Path, scopes: &[String], expected: &str) -> Result<String, Failure> {
        let gate = Self::open(root, scopes, !expected.is_empty())?;
        let markers = gate.markers()?;
        if markers.is_empty() {
            return Ok(String::new());
        }
        let mut digest = blake3::Hasher::new();
        for path in &markers {
            digest
                .update(path.as_os_str().as_encoded_bytes())
                .update(&[0]);
        }
        let token = digest.finalize().to_hex().to_string();
        if token != expected {
            return Ok(token);
        }
        // An alias, parent or sibling on one share can block admission,
        // but a review of one destination cannot acknowledge another.
        let prefix = format!("{}-", gate.owner);
        let mut blocked = false;
        for marker in markers {
            if marker
                .file_name()
                .is_some_and(|n| n.to_string_lossy().starts_with(&prefix))
            {
                fs::remove_file(marker).map_err(unavailable)?;
            } else {
                blocked = true;
            }
        }
        if blocked {
            return Err(uncertain("Another folder is waiting for review. Select the original destination of that transfer."));
        }
        Ok(String::new())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(windows)]
    #[test]
    fn verbatim_and_standard_windows_spellings_match() {
        for (verbatim, plain) in [
            (r"\\?\C:\Out\Batch", r"c:\out\batch"),
            (r"\\?\UNC\Box\Share\Out", r"\\box\share\out"),
            (r"C:/Out/sub/../batch/", r"c:\out\batch"),
        ] {
            assert_eq!(
                normalized(Path::new(verbatim)),
                normalized(Path::new(plain))
            );
        }
    }

    #[test]
    fn parent_and_child_block_each_other_without_blocking_siblings() {
        let root = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let keys = |path: &str| destination_scope(&root.join(path).to_string_lossy(), None);
        let parent = keys("out");
        let child = keys("out/batch");
        let outside = keys("out2");
        Gate::enter(&root, &parent).unwrap().hold().unwrap();
        assert!(Gate::enter(&root, &child).is_err());
        assert!(Gate::enter(&root, &outside).is_ok());
        let token = Gate::review(&root, &parent, "").unwrap();
        assert!(Gate::review(&root, &parent, &token).unwrap().is_empty());
        Gate::enter(&root, &child).unwrap().hold().unwrap();
        assert!(Gate::enter(&root, &parent).is_err());
        assert!(Gate::enter(&root, &keys("out/other")).is_ok());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn release_covers_aliases_but_never_a_different_incident() {
        let root = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let first = vec!["mapped".into(), "share".into()];
        let alias = vec!["unc".into(), "share".into()];
        let other = vec!["separate".into()];
        Gate::enter(&root, &first).unwrap().hold().unwrap();
        Gate::enter(&root, &other).unwrap().hold().unwrap();
        assert!(Gate::enter(&root, &alias).is_err());
        let token = Gate::review(&root, &alias, "").unwrap();
        assert!(!token.is_empty());
        assert!(Gate::review(&root, &alias, &token).is_err());
        assert!(Gate::enter(&root, &first).is_err());
        let token = Gate::review(&root, &first, "").unwrap();
        assert!(Gate::review(&root, &first, &token).unwrap().is_empty());
        assert!(Gate::enter(&root, &alias).is_ok());
        assert!(Gate::enter(&root, &first).is_ok());
        assert!(Gate::enter(&root, &other).is_err());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn hold_survives_restart_and_stale_review_cannot_release_a_new_incident() {
        let root = std::env::temp_dir().join(crate::ids::generate_transfer_operation_id());
        let keys = vec!["volume:one".into()];
        let first = Gate::enter(&root, &keys).unwrap();
        let second = Gate::enter(&root, &keys).unwrap();
        first.hold().unwrap();
        assert!(second.check().unwrap_err().is_uncertain_destination());
        let old = Gate::review(&root, &keys, "").unwrap();
        assert!(!old.is_empty());
        assert!(Gate::review(&root, &keys, &old).is_err());
        second.hold().unwrap();
        drop((first, second));
        assert!(Gate::enter(&root, &keys).is_err());
        assert!(Gate::enter(&root, &["independent".into()]).is_ok());
        let current = Gate::review(&root, &keys, &old).unwrap();
        assert_ne!(old, current);
        assert!(!current.is_empty());
        assert!(Gate::review(&root, &keys, &current).unwrap().is_empty());
        assert!(Gate::enter(&root, &keys).is_ok());
        fs::remove_dir_all(root).unwrap();
    }
}
