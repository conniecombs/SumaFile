//! Simulate the two private checks around an overlay in disposable folders.
//! No registry writes, installed executable or real Setup are involved.
use super::*;
use crate::APP_DISPLAY_VERSION as NEW;
use activation::Check;
use inventory::Phase::{Original, Replaced};

const OLD: &str = "0.0.1";
const MIXED: [bool; 6] = [true, false, true, false, true, false];

#[test]
fn readiness_requires_the_same_owner_and_inventory_after_the_first_writes() {
    use activation::checked_startup;
    with_fixture(|root, signer, public| {
        write_release(root, signer, NEW, MIXED, &[]);
        let owner = register(root, NEW, MIXED);
        let installed =
            inventory::Installation::open(root, NEW, MIXED, public, Admission::Current).unwrap();
        let current = || Some(registration(root, NEW, MIXED));
        let settings = root.join("plugins-data");
        assert!(
            checked_startup::<()>(&owner, &installed, || None, || panic!("lost owner")).is_err()
        );
        checked_startup(&owner, &installed, current, || fs::create_dir(&settings)).unwrap();

        let changed = std::cell::Cell::new(false);
        let read = || {
            Some(registration(
                root,
                if changed.get() { OLD } else { NEW },
                MIXED,
            ))
        };
        let latest = settings.join("after.json");
        let result = checked_startup(&owner, &installed, read, || {
            changed.set(true);
            fs::write(&latest, b"current")
        });
        assert!(result.is_err());
        assert!(checked_startup(&owner, &installed, current, || {
            fs::write(root.join("late.dll"), b"unlisted")
        })
        .is_err());
        assert_eq!(fs::read(latest).unwrap(), b"current");
    });
}

#[test]
fn activation_binds_the_checked_target_across_registration() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        write_release(&trial, signer, NEW, [false; 6], &[]);
        write_release(&installed, signer, OLD, MIXED, &[]);
        let old = register(&installed, OLD, MIXED);
        let source = old.verify(None, public).unwrap().proof;
        let proof = old
            .transition(&trial, public, Original, &source)
            .unwrap()
            .proof;
        write_release(&installed, signer, NEW, MIXED, &[]);
        let marker = installed.join(inventory::PENDING);
        assert!(old.transition(&trial, public, Replaced, &proof).is_none());
        fs::create_dir(&marker).unwrap();
        let activation = old
            .transition(&trial, public, Replaced, &proof)
            .unwrap()
            .activation()
            .unwrap();
        let host = inventory::Trial::open(&trial, public).unwrap();
        let active = |owner: &Registration, proof| {
            owner
                .generation(&host, public, Check::Activation(proof))
                .is_some()
        };
        assert!(!active(&old, &activation));
        fs::rename(installed.join("uninstall.exe"), root.join("saved.exe")).unwrap();
        let mut current = register(&installed, NEW, MIXED);
        fs::write(installed.join("uninstall.exe"), b"new uninstaller").unwrap();
        assert!(!active(&current, &activation));
        assert!(current.verify(None, public).is_none());
        assert!(current
            .generation(&host, public, Check::Registration(&proof))
            .is_none());
        assert!(current
            .generation(&host, public, Check::Registration(&activation))
            .is_some());
        fs::remove_dir(marker).unwrap();
        assert!(current
            .generation(&host, public, Check::Registration(&activation))
            .is_none());
        assert!(active(&current, &activation));
        assert!(!active(&current, &proof));
        current.msi = Some(current.location.clone());
        assert!(!active(&current, &activation));
        current.msi = None;
        current.choices[0] = false;
        assert!(!active(&current, &activation));
        current.choices = MIXED;
        // A different file with the same bytes still breaks continuity.
        let app = installed.join("SumaFile.exe");
        let other = root.join("replaced.exe");
        fs::rename(&app, &other).unwrap();
        fs::copy(other, app).unwrap();
        assert!(!active(&current, &activation));
    });
}

#[test]
fn a_valid_source_proof_cannot_authorize_reinstall_or_downgrade() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        write_release(&trial, signer, NEW, [false; 6], &[]);
        for version in [NEW, "99.0.0"] {
            write_release(&installed, signer, version, MIXED, &[]);
            let reg = register(&installed, version, MIXED);
            let source = reg.verify(None, public).unwrap().proof;
            assert!(reg.transition(&trial, public, Original, &source).is_none());
        }
    });
}

#[test]
fn retired_host_files_and_mutable_path_claims_stop_the_original_check() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        write_release(&installed, signer, OLD, MIXED, &["lib/old.dll"]);
        let reg = register(&installed, OLD, MIXED);
        let source = reg.verify(None, public).unwrap().proof;
        for (index, extra) in [
            &["lib/new.dll"][..],
            &["lib/old.dll", "plugins-data/user.json"],
            &["lib/old.dll", "Plugin-approvals.json"],
            &["lib/old.dll", "uninstall.exe/data"],
            &["lib/old.dll", "SumaFile.Setup.pending/data"],
        ]
        .into_iter()
        .enumerate()
        {
            let trial = root.join(format!("private-{index}"));
            write_release(&trial, signer, NEW, [false; 6], extra);
            assert!(reg.transition(&trial, public, Original, &source).is_none());
        }
        assert_eq!(reg.verify(None, public).unwrap().proof, source);
    });
}

#[test]
fn component_refresh_requires_a_reversible_selected_layout() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        let added = ["lib/new.dll", "plugins/com.sumafile.git/selected.dll"];
        write_release(&trial, signer, NEW, [false; 6], &added);
        write_release(&installed, signer, OLD, MIXED, &added);
        let mut reg = register(&installed, OLD, MIXED);
        let source = reg.verify(None, public).unwrap().proof;
        for (i, changed) in [
            &["lib/new.dll"][..],
            &[
                "lib/new.dll",
                "plugins/com.sumafile.git/selected.dll",
                "lib/extra.dll",
            ],
            &["lib/new.dll", "plugins/com.sumafile.git/renamed.dll"],
        ]
        .into_iter()
        .enumerate()
        {
            let other = root.join(format!("incompatible-{i}"));
            write_release(&other, signer, NEW, [false; 6], changed);
            assert!(reg.transition(&other, public, Original, &source).is_none());
            assert!(!root.join("previous").exists());
        }
        assert!(reg
            .transition(&trial, public, Original, &"0".repeat(64))
            .is_none());
        let proof = reg
            .transition(&trial, public, Original, &source)
            .unwrap()
            .proof;
        assert_eq!(proof.len(), 64);
        fs::create_dir(installed.join(inventory::PENDING)).unwrap();
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        fs::rename(
            installed.join("plugins/com.sumafile.git"),
            root.join("removed"),
        )
        .unwrap();
        write_release(&installed, signer, NEW, MIXED, &added);
        fs::write(installed.join("plugins.log"), b"user log").unwrap();
        let checked = reg.transition(&trial, public, Replaced, &proof).unwrap();
        assert_eq!(checked.proof, proof);
        assert!(fs::write(installed.join("SumaFile.exe"), b"changed").is_err());
        let late = installed.join("late.dll");
        fs::write(&late, b"new").unwrap();
        assert!(checked.installed.verify_membership().is_err());
        fs::remove_file(late).unwrap();
        drop(checked);
        assert!(reg.transition(&trial, public, Replaced, &source).is_none());

        for name in [
            "SumaFile.exe",
            "plugins/com.sumafile.git/bin/plugin.dll",
            "uninstall.exe",
        ] {
            let file = installed.join(name);
            let bytes = fs::read(&file).unwrap();
            fs::write(&file, b"partial").unwrap();
            assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
            fs::write(&file, bytes).unwrap();
        }
        // A changed selection must fail even when the current files fit it.
        reg.choices[1] = true;
        write_release(&installed, signer, NEW, reg.choices, &added);
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        assert_eq!(
            fs::read(installed.join("plugins.log")).unwrap(),
            b"user log"
        );
    });
}

#[test]
fn previous_owner_version_and_generated_uninstaller_survive_until_registration() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        write_release(&trial, signer, NEW, [false; 6], &[]);
        write_release(&installed, signer, OLD, [false; 6], &[]);
        let mut reg = register(&installed, OLD, [false; 6]);
        let source = reg.verify(None, public).unwrap().proof;
        let proof = reg
            .transition(&trial, public, Original, &source)
            .unwrap()
            .proof;
        write_release(&installed, signer, NEW, reg.choices, &[]);
        fs::create_dir(installed.join(inventory::PENDING)).unwrap();
        assert!(reg.transition(&trial, public, Replaced, &proof).is_some());
        for version in ["0.0.2", NEW, "99.0.0"] {
            reg.version = version.into();
            assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        }
        reg.version = OLD.into();
        reg.msi = Some(root.display().to_string());
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        reg.msi = None;
        let uninstall = installed.join("uninstall.exe");
        fs::rename(&uninstall, root.join("before")).unwrap();
        fs::copy(root.join("before"), &uninstall).unwrap();
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
    });
}

#[test]
fn a_different_signed_package_for_the_same_version_cannot_replace_the_private_target() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        write_release(&trial, signer, NEW, [false; 6], &[]);
        write_release(&installed, signer, OLD, [true; 6], &[]);
        let reg = register(&installed, OLD, [true; 6]);
        let source = reg.verify(None, public).unwrap().proof;
        let proof = reg
            .transition(&trial, public, Original, &source)
            .unwrap()
            .proof;
        let alternate = ["alternate.dll"];
        write_release(&installed, signer, NEW, reg.choices, &alternate);
        fs::create_dir(installed.join(inventory::PENDING)).unwrap();
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        write_release(&trial, signer, NEW, [false; 6], &alternate);
        assert!(reg.transition(&trial, public, Replaced, &proof).is_none());
        assert!(reg
            .transition(&trial, public, Replaced, &"0".repeat(64))
            .is_none());
    });
}

#[test]
fn manual_repair_requires_an_empty_marker_and_the_exact_private_generation() {
    with_fixture(|root, signer, public| {
        let installed = root.join("installed");
        let trial = root.join("private");
        write_release(&trial, signer, NEW, [false; 6], &[]);
        write_release(&installed, signer, NEW, MIXED, &[]);
        let current = register(&installed, NEW, MIXED);
        let host = inventory::Trial::open(&trial, public).unwrap();
        let repair = || current.generation(&host, public, Check::Repair);
        let marker = installed.join(inventory::PENDING);
        assert!(repair().is_none());
        fs::write(&marker, b"unexpected").unwrap();
        assert!(repair().is_none());
        fs::remove_file(&marker).unwrap();
        fs::create_dir(&marker).unwrap();
        let pending = repair().unwrap();
        assert!(fs::remove_dir(&marker).is_err());
        assert!(fs::write(trial.join("SumaFile.exe"), b"change").is_err());
        fs::write(marker.join("unexpected"), b"user data").unwrap();
        assert!(pending.verify_membership().is_err());
        drop(pending);
        assert!(repair().is_none());
        fs::remove_file(marker.join("unexpected")).unwrap();
        write_release(&installed, signer, NEW, MIXED, &["alternate.dll"]);
        assert!(repair().is_none());
        fs::remove_dir(marker).unwrap();
        let proof =
            inventory::Installation::open(&installed, NEW, MIXED, public, Admission::Current)
                .unwrap()
                .activation_proof()
                .unwrap();
        assert!(current
            .generation(&host, public, Check::Activation(&proof))
            .is_none());
    });
}
