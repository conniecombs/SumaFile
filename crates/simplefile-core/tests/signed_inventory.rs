//! Offline inventory feasibility fixture. Only synthetic bytes and disposable trust
//! live here. No updater feed, install root, activation, or production keys.

use ed25519_dalek::{Signature, Signer, SigningKey, Verifier, VerifyingKey};
use serde::{Deserialize, Serialize};
use simplefile_core::checksum::sha256_bytes;
use std::collections::{BTreeMap, BTreeSet};

type Files = BTreeMap<String, Vec<u8>>;
const TARGET: &str = "fixture/windows-x64";
const NOW: u64 = 100;
const INSTALLED_SEQUENCE: u64 = 5;

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
enum Component {
    App,
    Archive,
    Text,
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Entry {
    component: Component,
    path: String,
    length: usize,
    sha256: String,
}

impl Entry {
    fn matches(&self, bytes: &[u8]) -> bool {
        bytes.len() == self.length && sha256_bytes(bytes) == self.sha256
    }

    // A deliberately small fixture grammar: one lowercase ASCII filename
    // per path under the owning component's fixed directory.
    fn valid_path(&self) -> bool {
        let prefix = match self.component {
            Component::App => "app/",
            Component::Archive => "plugins/archive/",
            Component::Text => "plugins/text/",
        };
        let Some(name) = self.path.strip_prefix(prefix) else {
            return false;
        };
        let stem = name.split('.').next().unwrap_or_default();
        !stem.is_empty()
            && name.len() <= 80
            && !name.ends_with('.')
            && name
                .bytes()
                .all(|b| matches!(b, b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.'))
            && !matches!(stem, "con" | "prn" | "aux" | "nul")
            && !matches!(
                stem.as_bytes(),
                [b'c', b'o', b'm', b'0'..=b'9'] | [b'l', b'p', b't', b'0'..=b'9']
            )
    }
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Inventory {
    target: String,
    sequence: u64,
    expires: u64,
    held: bool,
    files: Vec<Entry>,
}

struct Signed {
    bytes: Vec<u8>,
    signature: Signature,
}

fn sign(key: &SigningKey, inventory: &Inventory) -> Signed {
    let bytes = serde_json::to_vec(inventory).unwrap();
    let signature = key.sign(&bytes);
    Signed { bytes, signature }
}

fn select(
    key: &VerifyingKey,
    signed: &Signed,
    plugins: &[Component],
) -> Result<Vec<Entry>, &'static str> {
    if signed.bytes.len() > 16 * 1024 {
        return Err("metadata limit");
    }
    key.verify(&signed.bytes, &signed.signature)
        .map_err(|_| "signature")?;
    let inventory: Inventory = serde_json::from_slice(&signed.bytes).map_err(|_| "format")?;
    if inventory.target != TARGET
        || inventory.sequence <= INSTALLED_SEQUENCE
        || inventory.expires <= NOW
        || inventory.held
    {
        return Err("ineligible");
    }
    // Validate the whole inventory, including unselected plugin namespaces.
    let mut seen = BTreeSet::new();
    for entry in &inventory.files {
        if !entry.valid_path() || !seen.insert(&entry.path) {
            return Err("path");
        }
        if entry.length > 1024 {
            return Err("file limit");
        }
    }
    for component in std::iter::once(&Component::App).chain(plugins) {
        if !inventory
            .files
            .iter()
            .any(|file| file.component == *component)
        {
            return Err("missing component");
        }
    }
    Ok(inventory
        .files
        .into_iter()
        .filter(|file| file.component == Component::App || plugins.contains(&file.component))
        .collect())
}

fn exact_inventory(target: &[Entry], staged: &Files) -> bool {
    staged.len() == target.len()
        && target.iter().all(|file| {
            staged
                .get(&file.path)
                .is_some_and(|bytes| file.matches(bytes))
        })
}

// Estimate from the signed lengths. Count raw whole-file bytes only, excluding
// metadata, compression and transport overhead. Staging rechecks the local bytes.
fn estimate_payload(target: &[Entry], active: &Files) -> usize {
    target
        .iter()
        .filter(|file| {
            !active
                .get(&file.path)
                .is_some_and(|bytes| file.matches(bytes))
        })
        .map(|file| file.length)
        .sum()
}

#[derive(Debug, PartialEq, Eq)]
struct Staged {
    files: Files,
    payload_bytes: usize,
}

// Start from empty scratch on every try. Only return a complete generation.
fn stage(target: &[Entry], active: &Files, full: &Files) -> Result<Staged, &'static str> {
    let mut files = Files::new();
    let mut payload_bytes = 0;
    for file in target {
        let bytes = match active.get(&file.path) {
            Some(local) if file.matches(local) => local,
            _ => {
                let payload = full
                    .get(&file.path)
                    .filter(|bytes| file.matches(bytes))
                    .ok_or("missing or corrupt payload")?;
                payload_bytes += payload.len();
                payload
            }
        };
        files.insert(file.path.clone(), bytes.clone());
    }
    if !exact_inventory(target, &files) {
        return Err("staged inventory");
    }
    Ok(Staged {
        files,
        payload_bytes,
    })
}

fn fixture() -> (SigningKey, Inventory, Files) {
    let mut seed = [0; 32];
    getrandom::fill(&mut seed).unwrap();
    let mut inventory = Inventory {
        target: TARGET.into(),
        sequence: INSTALLED_SEQUENCE + 1,
        expires: NOW + 1,
        held: false,
        files: Vec::new(),
    };
    let mut full = Files::new();
    for (component, path, contents) in [
        (Component::App, "app/sumafile.exe", "new"),
        (Component::App, "app/runtime.dll", "same"),
        (Component::Archive, "plugins/archive/worker.exe", "archive"),
        (Component::Text, "plugins/text/worker.exe", "text"),
    ] {
        inventory.files.push(Entry {
            component,
            path: path.into(),
            length: contents.len(),
            sha256: sha256_bytes(contents.as_bytes()),
        });
        full.insert(path.into(), contents.as_bytes().to_vec());
    }
    (SigningKey::from_bytes(&seed), inventory, full)
}

#[test]
fn whole_files_recreate_exactly_the_selected_full_generation() {
    let (key, inventory, mut full) = fixture();
    let signed = sign(&key, &inventory);
    let target = select(&key.verifying_key(), &signed, &[Component::Archive]).unwrap();
    let mut expected = full.clone();
    expected.remove("plugins/text/worker.exe");
    assert_eq!(
        stage(&target, &Files::new(), &full).unwrap().files,
        expected
    );

    let mut active = full.clone();
    active.insert("app/sumafile.exe".into(), b"old".to_vec());
    active.insert("app/retired.dll".into(), vec![0]);
    full.remove("app/runtime.dll"); // Unchanged bytes must be reused.
    let mut staged = stage(&target, &active, &full).unwrap().files;
    assert_eq!(staged, expected);
    staged.insert("app/retired.dll".into(), vec![0]);
    assert!(!exact_inventory(&target, &staged));
    staged.remove("app/retired.dll");
    staged.get_mut("app/runtime.dll").unwrap()[0] ^= 1;
    assert!(!exact_inventory(&target, &staged));
}

#[test]
fn whole_file_estimates_match_consumed_bytes_across_three_baselines() {
    let (key, inventory, full) = fixture();
    let signed = sign(&key, &inventory);
    let mut recent = full.clone();
    recent.insert("app/sumafile.exe".into(), b"old".to_vec());
    recent.insert("app/retired.dll".into(), b"removed".to_vec());
    let mut older = recent.clone();
    older.remove("plugins/archive/worker.exe");
    let mut damaged = older.clone();
    damaged.remove("plugins/text/worker.exe");
    damaged.get_mut("app/runtime.dll").unwrap()[0] ^= 1; // Same length, wrong bytes.

    // Raw sizes: executable 3, runtime 4, archive plugin 7, text plugin 4.
    // Expected payload columns are recent, older and damaged, respectively.
    let cases: &[(&[Component], [usize; 3])] = &[
        (&[], [3, 3, 7]),
        (&[Component::Archive], [3, 10, 14]),
        (&[Component::Text], [3, 3, 11]),
        (&[Component::Archive, Component::Text], [3, 10, 18]),
    ];
    for &(plugins, expected_bytes) in cases {
        let target = select(&key.verifying_key(), &signed, plugins).unwrap();
        let mut expected = full.clone();
        if !plugins.contains(&Component::Archive) {
            expected.remove("plugins/archive/worker.exe");
        }
        if !plugins.contains(&Component::Text) {
            expected.remove("plugins/text/worker.exe");
        }
        for (active, bytes) in [&recent, &older, &damaged].into_iter().zip(expected_bytes) {
            let estimate = estimate_payload(&target, active);
            let staged = stage(&target, active, &full).unwrap();
            assert_eq!(estimate, bytes, "{plugins:?}");
            assert_eq!(staged.payload_bytes, estimate, "{plugins:?}");
            assert_eq!(staged.files, expected, "{plugins:?}");
        }
    }
}

#[test]
fn damaged_base_falls_back_to_verified_payload_and_failed_staging_can_restart() {
    let (key, inventory, full) = fixture();
    let target = select(&key.verifying_key(), &sign(&key, &inventory), &[]).unwrap();
    let mut active = full.clone();
    active.get_mut("app/runtime.dll").unwrap()[0] ^= 1;
    let before = active.clone();
    for invalid in [b"evil".to_vec(), b"sam".to_vec(), b"same!".to_vec()] {
        let mut broken = full.clone();
        broken.insert("app/runtime.dll".into(), invalid);
        assert_eq!(
            stage(&target, &active, &broken),
            Err("missing or corrupt payload")
        );
    }
    let staged = stage(&target, &active, &full).unwrap();
    assert_eq!(staged.files.len(), 2);
    assert_eq!(staged.files["app/runtime.dll"], b"same");
    assert_eq!(active, before);
}

#[test]
fn only_trusted_fresh_eligible_inventory_can_select_files() {
    let (key, mut inventory, _) = fixture();
    let trusted = key.verifying_key();
    let mut signed = sign(&key, &inventory);
    let (other, _, _) = fixture();
    assert_eq!(
        select(&other.verifying_key(), &signed, &[]).unwrap_err(),
        "signature"
    );
    signed.bytes.push(b' '); // Equivalent JSON, different signed bytes.
    assert_eq!(select(&trusted, &signed, &[]).unwrap_err(), "signature");
    for change in [
        (|i: &mut Inventory| i.expires = NOW) as fn(&mut Inventory),
        |i| i.sequence = INSTALLED_SEQUENCE,
        |i| i.held = true,
        |i| i.target = "other/windows-x64".into(),
    ] {
        let (_, mut candidate, _) = fixture();
        change(&mut candidate);
        assert_eq!(
            select(&trusted, &sign(&key, &candidate), &[]).unwrap_err(),
            "ineligible"
        );
    }
    inventory
        .files
        .retain(|file| file.component != Component::Archive);
    assert_eq!(
        select(&trusted, &sign(&key, &inventory), &[Component::Archive]).unwrap_err(),
        "missing component"
    );
}

#[test]
fn malformed_unselected_and_duplicate_paths_are_rejected_before_staging() {
    let (key, mut inventory, _) = fixture();
    for path in [
        "plugins/text/../bad",
        "plugins/text/dir\\bad",
        "plugins/text/bad:ads",
        "plugins/text/con.dll",
        "plugins/text/a.",
        "plugins/text/Worker.exe",
        "plugins/archive/worker.exe",
        "c:/outside",
        &format!("plugins/text/{}", "a".repeat(81)),
    ] {
        inventory.files.last_mut().unwrap().path = path.into();
        assert_eq!(
            select(&key.verifying_key(), &sign(&key, &inventory), &[]).unwrap_err(),
            "path",
            "{path}"
        );
    }
    inventory.files.last_mut().unwrap().component = Component::App;
    inventory.files.last_mut().unwrap().path = "app/runtime.dll".into();
    assert_eq!(
        select(&key.verifying_key(), &sign(&key, &inventory), &[]).unwrap_err(),
        "path"
    );
}
