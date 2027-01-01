//! Exercise registration decisions without writing any registry keys.
use super::*;
use crate::utils::hex_encode;
use base64::{engine::general_purpose::STANDARD, Engine as _};
use ed25519_dalek::{Signer, SigningKey};
use inventory::{COMPONENTS, MANIFEST, REQUIRED};
use sha2::{Digest, Sha256};
use std::fs;

mod rollback;
mod transition;

fn with_fixture(run: impl FnOnce(&Path, &SigningKey, &str)) {
    let mut seed = [0; 32];
    getrandom::fill(&mut seed).unwrap();
    let signer = SigningKey::from_bytes(&seed);
    let public = STANDARD.encode(signer.verifying_key().to_bytes());
    let root = std::env::temp_dir().join(format!(
        "SumaFile # 分 {}",
        hex_encode(&signer.verifying_key().to_bytes()[..8])
    ));
    fs::create_dir(&root).unwrap();
    run(&root, &signer, &public);
    fs::remove_dir_all(root).unwrap();
}

fn write_release(
    root: &Path,
    signer: &SigningKey,
    version: &str,
    choices: [bool; 6],
    extra: &[&str],
) {
    let mut paths: Vec<String> = REQUIRED.iter().map(|s| s.to_string()).collect();
    for (_, folder) in COMPONENTS {
        paths.push(format!("{folder}/plugin.json"));
        paths.push(format!("{folder}/bin/plugin.dll"));
    }
    paths.extend(extra.iter().map(|s| s.to_string()));
    paths.sort();
    let entries: Vec<_> = paths
        .iter()
        .map(|name| {
            let bytes = format!("{version}:{name}");
            let selected = COMPONENTS
                .iter()
                .zip(choices)
                .all(|((_, folder), selected)| selected || !Path::new(name).starts_with(folder));
            if selected {
                let file = root.join(name);
                fs::create_dir_all(file.parent().unwrap()).unwrap();
                fs::write(file, bytes.as_bytes()).unwrap();
            }
            (
                name,
                bytes.len(),
                hex_encode(Sha256::digest(bytes.as_bytes())),
            )
        })
        .collect();
    let bytes = serde_json::to_vec(&(
        "SumaFile.Setup.Inventory",
        1,
        "windows-x86_64",
        version,
        entries,
    ))
    .unwrap();
    fs::write(root.join(MANIFEST), &bytes).unwrap();
    fs::write(
        root.join(format!("{MANIFEST}.sig")),
        STANDARD.encode(signer.sign(&bytes).to_bytes()) + "\n",
    )
    .unwrap();
}

fn register(root: &Path, version: &str, choices: [bool; 6]) -> Registration {
    fs::write(root.join("uninstall.exe"), b"generated").unwrap();
    registration(root, version, choices)
}

fn registration(root: &Path, version: &str, choices: [bool; 6]) -> Registration {
    Registration {
        location: root.display().to_string(),
        command: format!("\"{}\"", root.join("uninstall.exe").display()),
        quiet_command: format!("\"{}\" /S", root.join("uninstall.exe").display()),
        icon: root.join("SumaFile.exe").display().to_string(),
        version: version.to_owned(),
        msi: None,
        choices,
    }
}

fn with_setup(run: impl FnOnce(&Path, &mut Registration, &str)) {
    with_fixture(|root, signer, public| {
        write_release(root, signer, crate::APP_DISPLAY_VERSION, [true; 6], &[]);
        let mut current = register(root, crate::APP_DISPLAY_VERSION, [true; 6]);
        run(root, &mut current, public);
    });
}

#[test]
fn every_selection_requires_exactly_the_registered_setup_components() {
    with_setup(|root, reg, public| {
        let mut bindings = std::collections::HashSet::new();
        let data = root.join("plugins-data");
        fs::create_dir(&data).unwrap();
        for mask in 0..64 {
            for (index, (name, folder)) in COMPONENTS.into_iter().enumerate() {
                let selected = (mask & (1 << index)) != 0;
                if reg.choices[index] != selected {
                    let path = root.join(folder);
                    let parked = data.join(name);
                    if selected {
                        fs::rename(parked, path).unwrap();
                    } else {
                        fs::rename(path, parked).unwrap();
                    }
                    reg.choices[index] = selected;
                }
            }
            let source = reg.verify(Some(root), public).unwrap();
            assert_eq!(source.proof, reg.verify(None, public).unwrap().proof);
            assert!(bindings.insert(source.proof));
            reg.choices[0] = !reg.choices[0];
            assert!(reg.verify(None, public).is_none());
            reg.choices[0] = !reg.choices[0];
        }
    });
}

#[test]
fn proof_is_bound_to_version_root_payload_and_generated_uninstaller() {
    with_setup(|root, reg, public| {
        let before = reg.verify(Some(root), public).unwrap().proof;
        assert!(reg.verify(Some(root.parent().unwrap()), public).is_none());
        assert!(reg.verify(None, &STANDARD.encode([0; 32])).is_none());
        reg.msi = Some(root.display().to_string());
        assert!(reg.verify(None, public).is_none());
        reg.msi = None;
        reg.icon.push('x');
        assert!(reg.verify(None, public).is_none());
        reg.icon.pop();
        reg.quiet_command.push('x');
        assert!(reg.verify(None, public).is_none());
        reg.quiet_command.pop();
        reg.version = "0.0.1".into();
        assert!(reg.verify(None, public).is_none());
        reg.version = crate::APP_DISPLAY_VERSION.to_owned();
        fs::write(root.join("uninstall.exe"), b"other").unwrap();
        assert_ne!(before, reg.verify(None, public).unwrap().proof);
        for path in [
            "SumaFile.exe",
            "plugins/com.sumafile.git/bin/plugin.dll",
            MANIFEST,
            &format!("{MANIFEST}.sig"),
        ] {
            let file = root.join(path);
            let original = fs::read(&file).unwrap();
            fs::write(&file, vec![b'!'; original.len()]).unwrap();
            assert!(reg.verify(None, public).is_none(), "{path}");
            fs::write(file, original).unwrap();
        }
        let exe = root.join("SumaFile.exe");
        fs::hard_link(&exe, root.join("duplicate.exe")).unwrap();
        assert!(reg.verify(None, public).is_none());
    });
}

#[test]
fn replacing_a_member_without_changing_its_bytes_invalidates_consent() {
    with_setup(|root, reg, public| {
        let mut previous = reg.verify(Some(root), public).unwrap().proof;
        let data = root.join("plugins-data");
        fs::create_dir(&data).unwrap();
        for path in [
            "simplefile-service.exe",
            "plugins/com.sumafile.remote/plugin.json",
            "uninstall.exe",
            MANIFEST,
        ] {
            let file = root.join(path);
            let parked = data.join(file.file_name().unwrap());
            fs::rename(&file, &parked).unwrap();
            fs::copy(&parked, &file).unwrap();
            let current = reg.verify(None, public).unwrap().proof;
            assert_ne!(previous, current, "{path}");
            previous = current;
        }
        // Keep the same plugin files but replace their parent directory.
        let folder = root.join("plugins/com.sumafile.git/bin");
        let saved = data.join("bin");
        fs::rename(&folder, &saved).unwrap();
        fs::create_dir(&folder).unwrap();
        fs::rename(saved.join("plugin.dll"), folder.join("plugin.dll")).unwrap();
        assert_ne!(previous, reg.verify(None, public).unwrap().proof);
    });
}

#[test]
fn package_internals_and_mutable_data_are_not_interchangeable() {
    with_setup(|root, reg, public| {
        let internal = root.join("$PLUGINSDIR");
        fs::create_dir(&internal).unwrap();
        inventory::verify_extracted(root, public).unwrap();
        assert!(reg.verify(None, public).is_none());
        fs::rename(internal, root.join("plugins-data")).unwrap();
        assert!(inventory::verify_extracted(root, public).is_err());
        assert!(reg.verify(None, public).is_some());
    });
}

#[test]
fn unexpected_files_in_recursive_removal_targets_block_a_silent_update() {
    with_setup(|root, reg, public| {
        let proof = reg.verify(Some(root), public).unwrap().proof;
        for file in [
            "plugins/other/plugin.json",
            "plugins-data/user.json",
            "plugin-approvals.json",
            "plugins.log",
        ] {
            let path = root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, b"not Setup owned").unwrap();
        }
        assert_eq!(proof, reg.verify(None, public).unwrap().proof);
        for name in [
            "foreign.dll",
            "plugins/unlisted.dll",
            "plugins/.sumafile-setup/foreign.dat",
            "plugins/.sumafile-setup/com.sumafile.filemix/bin/user.dat",
        ] {
            let extra = root.join(name);
            fs::write(&extra, b"user").unwrap();
            assert!(reg.verify(None, public).is_none(), "{name}");
            fs::remove_file(extra).unwrap();
        }
        fs::create_dir_all(root.join("tools/7zip")).unwrap();
        assert!(reg.verify(None, public).is_none());
    });
}
