//! Read-only roles for the service extracted into Setup's private directory.
//! No caller-supplied installation path or commands are accepted.
use simplefile_core::updater;
use std::ffi::{OsStr, OsString};
use std::io::{self, Write};

pub(super) fn verify(mode: &OsStr, mut args: impl Iterator<Item = OsString>) -> Result<(), String> {
    let first = args.next();
    let second = args.next();
    if args.next().is_some() {
        return Err("Invalid Setup verification arguments.".into());
    }
    match (mode.to_str(), first.as_deref(), second.as_deref()) {
        (Some("--verify-setup-checkpoint"), Some(v), None) => {
            updater::verify_setup_checkpoint(v.to_str().ok_or("Invalid Setup checkpoint.")?)
        }
        (Some("--verify-setup-trial"), Some(v), None) => {
            updater::verify_setup_trial(v.to_str().ok_or("Invalid Setup checkpoint.")?)
        }
        (Some("--verify-setup-source"), Some(v), None) => {
            let proof = updater::verify_setup_source(v.to_str().ok_or("Invalid Setup source.")?)?;
            // NSIS accepts exactly one lowercase digest without a line ending.
            let mut output = io::stdout().lock();
            output
                .write_all(proof.as_bytes())
                .and_then(|()| output.flush())
                .map_err(|_| "Could not return the Setup continuity proof.".into())
        }
        (Some("--verify-setup-target"), Some(checkpoint), Some(proof)) => {
            updater::verify_setup_target(
                checkpoint.to_str().ok_or("Invalid Setup checkpoint.")?,
                proof.to_str().ok_or("Invalid Setup continuity proof.")?,
            )
        }
        (Some("--verify-setup-inventory"), None, None) => updater::verify_setup_inventory(),
        _ => Err("Invalid Setup verification arguments.".into()),
    }
}

#[test]
fn rejects_missing_or_extra_arguments_before_reading_any_installation() {
    for (mode, required) in [
        ("--verify-setup-inventory", 0),
        ("--verify-setup-checkpoint", 1),
        ("--verify-setup-trial", 1),
        ("--verify-setup-source", 1),
        ("--verify-setup-target", 2),
    ] {
        for count in (0..=3).filter(|&count| count != required) {
            let args = (0..count).map(|_| OsString::from("unused"));
            assert_eq!(
                verify(OsStr::new(mode), args),
                Err("Invalid Setup verification arguments.".into()),
                "{mode} with {count} arguments"
            );
        }
    }
}
