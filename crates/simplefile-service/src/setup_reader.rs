//! Verification and activation for the service in Setup's private directory.
//! No caller-supplied installation path or commands are accepted.
use simplefile_core::updater;
use std::ffi::{OsStr, OsString};
use std::io::{self, Write};

fn send_proof(proof: String) -> Result<(), String> {
    // NSIS accepts exactly one lowercase digest without a line ending.
    let mut output = io::stdout().lock();
    output
        .write_all(proof.as_bytes())
        .and_then(|()| output.flush())
        .map_err(|_| "Could not return the Setup proof.".into())
}

pub(super) fn run(mode: &OsStr, mut args: impl Iterator<Item = OsString>) -> Result<(), String> {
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
        (Some("--verify-setup-source"), Some(checkpoint), Some(source)) => {
            updater::verify_setup_source(
                checkpoint.to_str().ok_or("Invalid Setup checkpoint.")?,
                source.to_str().ok_or("Invalid Setup source.")?,
            )
            .and_then(send_proof)
        }
        (Some("--verify-setup-target"), Some(checkpoint), Some(proof)) => {
            updater::verify_setup_target(
                checkpoint.to_str().ok_or("Invalid Setup checkpoint.")?,
                proof.to_str().ok_or("Invalid Setup continuity proof.")?,
            )
            .and_then(send_proof)
        }
        (Some("--verify-setup-registration"), Some(checkpoint), Some(proof)) => {
            updater::verify_setup_registration(
                checkpoint.to_str().ok_or("Invalid Setup checkpoint.")?,
                proof.to_str().ok_or("Invalid Setup activation proof.")?,
            )
        }
        (Some("--verify-setup-repair"), None, None) => updater::verify_setup_repair(),
        (Some("--activate-setup"), Some(checkpoint), Some(proof)) => updater::activate_setup(
            checkpoint.to_str().ok_or("Invalid Setup checkpoint.")?,
            proof.to_str().ok_or("Invalid Setup activation proof.")?,
        )
        .and_then(|outcome| match outcome {
            updater::Activation::Started => Ok(()),
            updater::Activation::Restored => send_proof("restored".into()),
        }),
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
        ("--verify-setup-source", 2),
        ("--verify-setup-target", 2),
        ("--verify-setup-registration", 2),
        ("--verify-setup-repair", 0),
        ("--activate-setup", 2),
    ] {
        for count in (0..=3).filter(|&count| count != required) {
            let args = (0..count).map(|_| OsString::from("unused"));
            assert_eq!(
                run(OsStr::new(mode), args),
                Err("Invalid Setup verification arguments.".into()),
                "{mode} with {count} arguments"
            );
        }
    }
}
