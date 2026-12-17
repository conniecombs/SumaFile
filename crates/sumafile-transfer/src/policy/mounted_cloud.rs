//! A share can contain an rclone mount that Windows reports as an ordinary
//! directory. Match the configured paths without opening the mounted tree.
use super::{CheckMode, Mode, Policy};
use std::cell::RefCell;
use std::collections::BTreeSet;
use std::path::Path;

impl Policy {
    /// True for a configured folder and its descendants, never a sibling
    /// whose name merely starts with the same text.
    pub fn is_mounted_cloud(&self, path: &Path) -> bool {
        self.matches_mount(path, false)
    }

    /// A recursive selection may enter a mounted subtree further down.
    pub fn touches_mounted_cloud(&self, path: &Path) -> bool {
        self.matches_mount(path, true)
    }

    fn matches_mount(&self, path: &Path, recursive: bool) -> bool {
        if self.mounted_cloud_folders.is_empty() {
            return false;
        }
        let Some(path) = key(&path.to_string_lossy()) else {
            return false;
        };
        // Remember only the last list on this worker. Dispatch clones the
        // policy, so a cache on the policy itself would be cloned per file.
        thread_local! {
            static LAST: RefCell<(String, Vec<String>)> = const { RefCell::new((String::new(), Vec::new())) };
        }
        LAST.with_borrow_mut(|(settings, roots)| {
            if settings.as_str() != self.mounted_cloud_folders {
                *roots = folders(&self.mounted_cloud_folders).collect();
                settings.clone_from(&self.mounted_cloud_folders);
            }
            roots
                .iter()
                .any(|root| path.starts_with(root) || (recursive && root.starts_with(&path)))
        })
    }

    /// Bind alternate spellings only on the session's copy of the settings.
    /// Windows supplies the current drive mappings once, outside the file loop.
    pub fn bind_mounted_cloud_aliases<'a>(&mut self, paths: impl Iterator<Item = &'a Path>) {
        if !self.mounted_cloud_folders.is_empty() {
            bind_aliases(
                &mut self.mounted_cloud_folders,
                paths,
                crate::transfer_route::network_letter_leads_to,
            );
        }
    }

    /// Effective settings only. Keep the user's bandwidth, queue, and retry
    /// limits. Manual mode also prevents a second lane for small files.
    pub fn for_mounted_cloud(self) -> Self {
        Self {
            mode: Mode::Manual,
            max_concurrency: 1,
            manual_concurrency: 1,
            checkers: 1,
            checkers_source: 1,
            checkers_destination: 1,
            server_side_copy: false,
            direct_io: false,
            preallocate: false,
            multi_thread_streams: 0,
            inplace: false,
            check_mode: CheckMode::Checksum,
            verify_contents: Some(true),
            flush_on_close: true,
            ..self
        }
    }
}

fn folders(roots: &str) -> impl Iterator<Item = String> + '_ {
    roots.split(['\r', '\n']).filter_map(|s| key(s.trim()))
}

/// Use a trailing separator on both sides so a prefix comparison is always
/// on a component boundary. Parse Windows spellings on any build host.
fn key(input: &str) -> Option<String> {
    let path = input.replace('/', r"\").to_lowercase();
    let plain = path
        .strip_prefix(r"\\?\")
        .or_else(|| path.strip_prefix(r"\\.\"))
        .unwrap_or(&path);
    let (mut root, rest) = match plain.as_bytes() {
        [letter, b':', b'\\', ..] if letter.is_ascii_alphabetic() => {
            (plain[..3].to_owned(), &plain[3..])
        }
        _ => {
            let unc = if plain == path {
                plain.strip_prefix(r"\\")?
            } else {
                plain.strip_prefix(r"unc\")?
            };
            let mut parts = unc.splitn(3, '\\');
            let server = parts.next()?;
            let share = parts.next()?;
            if [server, share]
                .iter()
                .any(|s| matches!(*s, "" | "." | "..") || s.contains([':', '?', '*', '\0']))
            {
                return None;
            }
            (format!(r"\\{server}\{share}\"), parts.next().unwrap_or(""))
        }
    };
    let mut parts = Vec::new();
    for part in rest.split('\\') {
        match part {
            "" | "." => continue,
            ".." => {
                parts.pop()?;
            }
            _ if part.contains([':', '?', '*', '\0']) => return None,
            _ => parts.push(part),
        }
    }
    for part in parts {
        root.push_str(part);
        root.push('\\');
    }
    Some(root)
}

fn bind_aliases<'a>(
    settings: &mut String,
    paths: impl Iterator<Item = &'a Path>,
    mut resolve: impl FnMut(&str) -> Option<String>,
) {
    let mut roots: BTreeSet<_> = folders(settings).collect();
    if roots.is_empty() {
        return;
    }
    let mut letters = BTreeSet::new();
    let mut unc = false;
    for path in roots
        .iter()
        .cloned()
        .chain(paths.filter_map(|p| key(&p.to_string_lossy())))
    {
        if path.starts_with(r"\\") {
            unc = true;
        } else {
            letters.insert(path[..3].to_owned());
        }
    }
    // A single shared spelling needs no Windows mapping lookups.
    if letters.is_empty() || (letters.len() == 1 && !unc) {
        return;
    }
    let mappings: Vec<_> = letters
        .into_iter()
        .filter_map(|drive| {
            let remote = key(&resolve(&drive.to_ascii_uppercase())?)?;
            remote.starts_with(r"\\").then_some((drive, remote))
        })
        .collect();
    if mappings.is_empty() {
        return;
    }
    // Drive mappings can point inside a share. Project configured roots to
    // UNC first, then back onto all the spellings in this selection.
    let original = roots.clone();
    for (drive, remote) in &mappings {
        for root in &original {
            if let Some(child) = root.strip_prefix(drive) {
                roots.insert(format!("{remote}{child}"));
            }
        }
    }
    let mut aliases = roots.clone();
    for (drive, remote) in mappings {
        for root in &roots {
            if let Some(child) = root.strip_prefix(&remote) {
                aliases.insert(format!("{drive}{child}"));
            } else if remote.starts_with(root) {
                aliases.insert(drive.clone());
            }
        }
    }
    for alias in aliases.difference(&original) {
        settings.push('\n');
        settings.push_str(alias);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_existing_settings_and_keeps_the_users_spelling() {
        let old: Policy = serde_json::from_str("{}").unwrap();
        assert_eq!(
            serde_json::to_value(old).unwrap()["mountedCloudFolders"],
            ""
        );
        let roots = "V:\\sync\\Sync\r\n\\\\host\\Data\\Été\rW:/Backups/\n";
        let policy: Policy = serde_json::from_value(serde_json::json!({
            "mountedCloudFolders": roots
        }))
        .unwrap();
        assert_eq!(
            serde_json::to_value(&policy).unwrap()["mountedCloudFolders"],
            roots
        );
        for path in [
            r"v:/SYNC/sync",
            r"\\?\V:\Sync\\Sync\Pics",
            r"\\?\UNC\HOST\Data\été\001.jpg",
            r"w:\Backups\dir\..\pic.jpg",
        ] {
            assert!(policy.is_mounted_cloud(Path::new(path)), "{path}");
        }
        for path in [
            r"v:\sync\Sync-old\Pics",
            r"V:\sync\Sync\..\Elsewhere",
            r"V:sync\Sync",
            r"\\host\Data\Été2",
            r"W:\",
        ] {
            assert!(!policy.is_mounted_cloud(Path::new(path)), "{path}");
        }
        assert!(policy.touches_mounted_cloud(Path::new(r"V:\Sync")));
        assert!(!policy.touches_mounted_cloud(Path::new(r"V:\sync2")));
    }

    #[test]
    fn binds_aliases_per_session_including_drives_mapped_below_the_mount() {
        let mut policy = Policy {
            mounted_cloud_folders: r"V:\sync".into(),
            ..Policy::default()
        };
        let paths = [r"\\nas\Share\sync", r"X:\Pics", r"Y:\Other", r"X:\More"];
        let mut calls = 0;
        bind_aliases(
            &mut policy.mounted_cloud_folders,
            paths.map(Path::new).into_iter(),
            |drive| {
                calls += 1;
                Some(
                    match drive {
                        r"V:\" | r"Y:\" => r"\\NAS\Share",
                        r"X:\" => r"\\NAS\Share\Sync\Sync",
                        _ => return None,
                    }
                    .to_string(),
                )
            },
        );
        assert_eq!(calls, 3);
        assert!(policy.is_mounted_cloud(Path::new(r"\\NAS\SHARE\SYNC\file")));
        assert!(policy.is_mounted_cloud(Path::new(r"Y:\Sync\file")));
        assert!(policy.is_mounted_cloud(Path::new(r"X:\Pics")));
        assert!(!policy.is_mounted_cloud(Path::new(r"Y:\Pics")));
    }
}
