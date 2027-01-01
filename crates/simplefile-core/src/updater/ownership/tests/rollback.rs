use super::*;
use crate::updater::ownership::rollback::Previous;
use crate::APP_DISPLAY_VERSION as NEW;
use inventory::Phase::{Original, Replaced};
use std::cell::RefCell;

const OLD: &str = "0.0.1";
const SELECTED: [bool; 6] = [true, false, true, false, true, false];

#[test]
fn previous_selection_is_bound_to_the_signed_files_and_their_physical_copy() {
    with_fixture(|root, signer, key| {
        let trial = root.join("checkpoint");
        let installed = root.join("installed");
        write_release(&installed, signer, OLD, SELECTED, &[]);
        write_release(&trial, signer, NEW, [false; 6], &[]);
        let owner = register(&installed, OLD, SELECTED);
        let source = owner.verify(None, key).unwrap().proof;
        let proof = owner
            .transition(&trial, key, Original, &source)
            .unwrap()
            .proof;
        write_release(&installed, signer, NEW, SELECTED, &[]);
        fs::create_dir(installed.join(inventory::PENDING)).unwrap();
        let activation = owner
            .transition(&trial, key, Replaced, &proof)
            .unwrap()
            .activation()
            .unwrap();
        let host = inventory::Trial::open(&trial, key).unwrap();
        let current = registration(&installed, NEW, SELECTED);
        let admitted = || {
            current
                .generation(&host, key, activation::Check::Registration(&activation))
                .is_some()
        };
        assert!(admitted());
        let extra = host.previous.join("plugins-data");
        fs::create_dir(&extra).unwrap();
        assert!(!admitted());
        fs::remove_dir(extra).unwrap();
        let app = host.previous.join("SumaFile.exe");
        let saved = root.join("saved.exe");
        fs::rename(&app, &saved).unwrap();
        fs::copy(&saved, &app).unwrap();
        assert!(owner.transition(&trial, key, Replaced, &proof).is_none());
        assert!(!admitted());
    });
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Outcome {
    Restored,
    Busy,
    OwnerChanged,
    Incompatible,
    AddedHostFile,
    RegistrationFailed,
    RegistrationIgnored,
    LateWrite,
}

#[test]
fn a_failed_exit_can_only_restore_a_compatible_selection_and_never_rewinds_user_data() {
    use Outcome::*;
    for outcome in [
        Restored,
        Busy,
        OwnerChanged,
        Incompatible,
        AddedHostFile,
        RegistrationFailed,
        RegistrationIgnored,
        LateWrite,
    ] {
        with_fixture(|root, signer, key| {
            let installed = root.join("installed");
            let saved = root.join("previous");
            let pending = installed.join(inventory::PENDING);
            let app = installed.join("SumaFile.exe");
            let user = installed.join("plugins-data");
            let plugin = installed.join("plugins/custom");
            write_release(&installed, signer, OLD, SELECTED, &[]);
            register(&installed, OLD, SELECTED);
            fs::create_dir(&user).unwrap();
            fs::create_dir(&plugin).unwrap();
            let open = |version| {
                inventory::Installation::open(
                    &installed,
                    version,
                    SELECTED,
                    key,
                    Admission::Current,
                )
                .unwrap()
            };
            open(OLD).retain(&saved, OLD, key).unwrap();
            assert!(!saved.join("plugins-data").exists());
            assert!(!saved.join("plugins/custom").exists());
            let added: &[&str] = if outcome == AddedHostFile {
                &["lib/added.dll"]
            } else {
                &[]
            };
            write_release(&installed, signer, NEW, SELECTED, added);
            let owner = registration(&installed, NEW, SELECTED);
            fs::write(installed.join("uninstall.exe"), b"new uninstaller").unwrap();
            fs::write(user.join("latest"), b"after update").unwrap();
            fs::write(plugin.join("latest"), b"user extension").unwrap();
            let previous = Previous::open(&saved, &owner, key).unwrap();
            let current = open(NEW);
            let _reader =
                (outcome == Busy).then(|| crate::updater::files::open_plain(&app).unwrap());
            let registered = RefCell::new(owner.clone());
            let result = previous.replace(
                &owner,
                current,
                key,
                || (outcome != OwnerChanged).then(|| registered.borrow().clone()),
                |version| {
                    assert!(pending.is_dir());
                    assert_eq!(version, OLD);
                    if outcome == RegistrationFailed {
                        return Err("registration".into());
                    }
                    if outcome != RegistrationIgnored {
                        registered.borrow_mut().version = version.into();
                    }
                    Ok(())
                },
                || {
                    if outcome == Incompatible || (outcome == LateWrite && pending.exists()) {
                        Err("workspace".into())
                    } else {
                        Ok(())
                    }
                },
            );
            assert_eq!(result.is_ok(), outcome == Restored, "{outcome:?}");
            assert_eq!(
                pending.exists(),
                matches!(
                    outcome,
                    RegistrationFailed | RegistrationIgnored | LateWrite
                )
            );
            assert_eq!(fs::read(user.join("latest")).unwrap(), b"after update");
            assert_eq!(fs::read(plugin.join("latest")).unwrap(), b"user extension");
            if !pending.exists() {
                let version = if outcome == Restored { OLD } else { NEW };
                assert_eq!(registered.borrow().version, version);
                open(version).verify_membership().unwrap();
                assert_eq!(
                    fs::read_to_string(installed.join("uninstall.exe")).unwrap(),
                    if outcome == Restored {
                        "generated"
                    } else {
                        "new uninstaller"
                    }
                );
            }
        });
    }
}
