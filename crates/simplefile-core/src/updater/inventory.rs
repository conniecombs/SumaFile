//! The signed list belongs only to NSIS. Read every selected file and
//! require exact membership in Setup-owned trees. User plugins, approvals,
//! logs and user data are allowed only in an existing installation.
use super::files::{self, invalid};
use super::verify_payload_signature;
use crate::utils::{hex_encode, validate_name};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashSet};
use std::fs::{self, File};
use std::io::{self, Read};
use std::path::{Path, PathBuf};

pub(super) const MANIFEST: &str = "SumaFile.Setup.inventory.json";
pub(super) const REQUIRED: [&str; 6] = [
    "SumaFile.exe",
    "simplefile-service.exe",
    "sumafile-engine.exe",
    "SumaFile.Supervisor.exe",
    "plugins/bundled.json",
    "plugins/.sumafile-setup/bundled.json",
];
pub(super) const COMPONENTS: [(&str, &str); 6] = [
    ("SevenZip", "plugins/com.sumafile.sevenzip"),
    ("Remote", "plugins/com.sumafile.remote"),
    ("Git", "plugins/com.sumafile.git"),
    (
        "TextInspector",
        "plugins/.sumafile-setup/com.sumafile.textinspector",
    ),
    ("FileMix", "plugins/.sumafile-setup/com.sumafile.filemix"),
    (
        "IntelligentAutoTagger",
        "plugins/.sumafile-setup/com.sumafile.intelligentautotagger",
    ),
];

type Entries = Vec<(String, u64, String)>;

fn decode(bytes: &[u8], version: &str) -> io::Result<Entries> {
    let (scope, schema, platform, release, entries): (String, u32, String, String, Entries) =
        serde_json::from_slice(bytes).map_err(|_| invalid())?;
    if scope != "SumaFile.Setup.Inventory"
        || schema != 1
        || platform != "windows-x86_64"
        || release != version
        || entries.len() > 4096
    {
        return Err(invalid());
    }
    let mut names = HashSet::new();
    let mut remaining = 1_u64 << 30;
    let mut last = "";
    for (name, len, hash) in &entries {
        if name.as_str() <= last
            || name.len() > 512
            || !name.is_ascii()
            || name.split('/').any(|part| validate_name(part).is_err())
            || !names.insert(name.to_ascii_lowercase())
            || hash.len() != 64
            || !hash
                .bytes()
                .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
        {
            return Err(invalid());
        }
        remaining = remaining.checked_sub(*len).ok_or_else(invalid)?;
        last = name;
    }
    let listed = |path: &str| {
        entries
            .binary_search_by(|row| row.0.as_str().cmp(path))
            .is_ok()
    };
    if !REQUIRED.iter().all(|name| listed(name))
        || !COMPONENTS
            .iter()
            .all(|(_, name)| listed(&format!("{name}/plugin.json")))
        || [
            "uninstall.exe",
            "sumafile.setup.inventory.json",
            "sumafile.setup.inventory.json.sig",
        ]
        .iter()
        .any(|name| names.contains(*name))
    {
        return Err(invalid());
    }
    Ok(entries)
}

struct Pinned<'a> {
    root: &'a Path,
    dirs: BTreeMap<PathBuf, File>,
    files: BTreeMap<PathBuf, File>,
}

#[derive(Clone, Copy)]
enum Layout {
    Trial,
    Extracted,
    Installed,
}

impl Layout {
    fn allows(self, dir: &Path, entry: &fs::DirEntry) -> io::Result<bool> {
        let name = entry.file_name();
        let Some(name) = name.to_str() else {
            return Ok(false);
        };
        let kind = entry.file_type()?;
        if dir.as_os_str().is_empty() {
            return Ok(match self {
                Self::Trial => false,
                // 7-Zip exposes NSIS internals. Never exempt this directory
                // when checking a registered source or launching a trial.
                Self::Extracted => name == "$PLUGINSDIR" && kind.is_dir(),
                Self::Installed => match name {
                    "plugins-data" => kind.is_dir(),
                    "plugin-approvals.json" | "plugins.log" => kind.is_file(),
                    _ => false,
                },
            });
        }
        // A user plugin is a separate, untouched directory. No exception
        // applies below a managed component or inside .sumafile-setup.
        Ok(matches!(self, Self::Installed)
            && dir == Path::new("plugins")
            && kind.is_dir()
            && !name.eq_ignore_ascii_case(".sumafile-setup")
            && !COMPONENTS.iter().any(|(_, path)| {
                path.strip_prefix("plugins/")
                    .is_some_and(|part| name.eq_ignore_ascii_case(part))
            }))
    }
}

impl Pinned<'_> {
    fn file(&mut self, name: &str) -> io::Result<&mut File> {
        let path = self.root.join(name);
        let relative = Path::new(name);
        let mut parent = self.root.to_owned();
        for part in relative.parent().ok_or_else(invalid)? {
            parent.push(part);
            if !self.dirs.contains_key(&parent) {
                self.dirs
                    .insert(parent.clone(), files::hold_folder(&parent)?);
            }
        }
        let file = files::open_plain(&path)?;
        match self.files.entry(path) {
            std::collections::btree_map::Entry::Vacant(slot) => Ok(slot.insert(file)),
            _ => Err(invalid()),
        }
    }

    fn read(&mut self, name: &str, limit: u64) -> io::Result<Vec<u8>> {
        let file = self.file(name)?;
        if file.metadata()?.len() > limit {
            return Err(invalid());
        }
        let mut bytes = Vec::new();
        file.read_to_end(&mut bytes)?;
        Ok(bytes)
    }

    fn verify(&mut self, entries: Entries, choices: [bool; 6]) -> io::Result<()> {
        for (name, len, hash) in entries {
            if name.to_ascii_lowercase().starts_with("plugins/")
                && !REQUIRED.contains(&name.as_str())
            {
                let index = COMPONENTS
                    .iter()
                    .position(|(_, root)| {
                        name.strip_prefix(root)
                            .is_some_and(|suffix| suffix.starts_with('/'))
                    })
                    .ok_or_else(invalid)?;
                if !choices[index] {
                    continue;
                }
            }
            let file = self.file(&name)?;
            if file.metadata()?.len() != len || hex_encode(files::hash(file, len)?) != hash {
                return Err(invalid());
            }
        }
        Ok(())
    }

    fn check_members(&self, layout: Layout) -> io::Result<()> {
        for folder in std::iter::once(self.root).chain(self.dirs.keys().map(PathBuf::as_path)) {
            let relative = folder.strip_prefix(self.root).map_err(|_| invalid())?;
            for entry in fs::read_dir(folder)? {
                let entry = entry?;
                let path = entry.path();
                if !self.files.contains_key(&path)
                    && !self.dirs.contains_key(&path)
                    && !layout.allows(relative, &entry)?
                {
                    return Err(invalid());
                }
            }
        }
        Ok(())
    }

    // Stable path order binds every selected file and directory, including
    // the manifest pair and generated uninstaller, to its physical identity.
    fn bind_identities(&self, digest: &mut Sha256) -> io::Result<()> {
        for (path, file) in self.dirs.iter().chain(&self.files) {
            let id = sumafile_transfer::staging::open_file_identity(file).ok_or_else(invalid)?;
            digest.update(path.as_os_str().as_encoded_bytes());
            digest.update([0]);
            digest.update(id.0.to_le_bytes());
            digest.update(id.1.to_le_bytes());
        }
        Ok(())
    }
}

fn signed<'a>(
    root: &'a Path,
    version: &str,
    choices: [bool; 6],
    key: &str,
) -> io::Result<(Pinned<'a>, Vec<u8>)> {
    let mut pins = Pinned {
        root,
        dirs: BTreeMap::new(),
        files: BTreeMap::new(),
    };
    let manifest = pins.read(MANIFEST, 1024 * 1024)?;
    let signature = pins.read(&format!("{MANIFEST}.sig"), 90)?;
    let signature = std::str::from_utf8(&signature).map_err(|_| invalid())?;
    verify_payload_signature(&manifest, signature.trim_end_matches(['\r', '\n']), key)
        .map_err(|_| invalid())?;
    pins.verify(decode(&manifest, version)?, choices)?;
    Ok((pins, manifest))
}

// The extracted reader tree contains the signed host without any optional
// plugins or user files. Keep every file pinned until the desktop exits.
pub(super) fn with_trial(
    root: &Path,
    key: &str,
    run: impl FnOnce(&Path) -> io::Result<()>,
) -> io::Result<()> {
    let _ancestors = files::hold_root(root)?;
    let (pins, _) = signed(root, crate::APP_DISPLAY_VERSION, [false; 6], key)?;
    pins.check_members(Layout::Trial)?;
    run(&root.join("SumaFile.exe"))
}

pub(super) fn verify_extracted(root: &Path, key: &str) -> io::Result<()> {
    let _ancestors = files::hold_root(root)?;
    let (mut pins, _) = signed(root, crate::APP_DISPLAY_VERSION, [true; 6], key)?;
    pins.file("uninstall.exe")?;
    pins.check_members(Layout::Extracted)
}

pub(super) fn verify(
    root: &Path,
    version: &str,
    choices: [bool; 6],
    key: &str,
) -> io::Result<String> {
    let ancestors = files::hold_root(root)?;
    let id = ancestors
        .last()
        .and_then(sumafile_transfer::staging::open_file_identity)
        .ok_or_else(invalid)?;
    let (mut pins, manifest) = signed(root, version, choices, key)?;
    // NSIS generates its uninstaller after packaging. It is not publisher
    // evidence. Bind its bytes to the handoff without executing it.
    let uninstall = pins.read("uninstall.exe", 16 * 1024 * 1024)?;
    pins.check_members(Layout::Installed)?;
    let mut binding = Sha256::new();
    binding.update(b"SumaFile.Setup.Source.v1\0");
    binding.update(root.as_os_str().as_encoded_bytes());
    binding.update([0]);
    binding.update(id.0.to_le_bytes());
    binding.update(id.1.to_le_bytes());
    binding.update(choices.map(u8::from));
    binding.update(Sha256::digest(manifest));
    binding.update(Sha256::digest(uninstall));
    pins.bind_identities(&mut binding)?;
    Ok(hex_encode(binding.finalize()))
}
