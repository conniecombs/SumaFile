//! One-way transfer of the existing profile. No second queue, no fallback
//! to the adapter after the engine has changed the durable owner binding.
pub(crate) use super::BACKGROUND;
use super::{
    catalog::Shared, directory, open_profile, register, shared_session, store::Job, FIXTURE,
};
use std::io::{Read, Seek, Write};
use sumafile_transfer::staging;

pub(crate) fn active() -> bool {
    FIXTURE.get().is_some_and(|f| {
        f.binding.starts_with("engine-v1:") || f.binding.starts_with("background-v1:")
    })
}

pub(crate) fn seal_exit() -> Result<(), String> {
    shared_session()?.0.seal_exit()
}

pub(crate) fn configure(
    generation: &str,
    identity: &str,
    hold: Option<String>,
) -> Result<(), String> {
    let (profile, pins, mut owner) = open_profile()?;
    let id =
        staging::file_id_from_handle(&directory(&profile)?).ok_or("Unknown profile identity")?;
    if identity != format!("{:x}.{:x}", id.0, id.1) {
        return Err("Engine profile identity changed".into());
    }
    // A product queue belongs to its directory identity across upgrades.
    // The supervisor authenticates the particular live generation separately.
    let binding = if BACKGROUND {
        format!("background-v1:{identity}")
    } else {
        if profile
            .join("local-copy.new")
            .try_exists()
            .map_err(|e| e.to_string())?
        {
            return Err("Engine handoff requires an existing checked profile".into());
        }
        format!("engine-v1:{generation}")
    };
    let mut previous = Vec::new();
    (&mut owner)
        .take(75)
        .read_to_end(&mut previous)
        .map_err(|e| e.to_string())?;
    let already_bound = previous == binding.as_bytes();
    if !already_bound && (BACKGROUND || !interrupted(&previous, binding.as_bytes())) {
        return Err("Wrong profile or generation".into());
    }
    let shared = Shared::open_for_owner(&profile, already_bound)?;
    if !already_bound {
        let state = shared.control("handoff", None)?;
        if !state.frozen || !state.drained {
            return Err("Freeze and drain the adapter before handoff".into());
        }
        // First extend the old binding with the generation. No existing
        // adapter recognizes that length. Write the role only after sync.
        if previous.len() < binding.len() {
            super::startup_boundary("handoff-before-extend");
            owner
                .write_all(&binding.as_bytes()[previous.len()..])
                .and_then(|_| owner.sync_all())
                .map_err(|e| e.to_string())?;
        }
        super::startup_boundary("handoff-before-bind");
        owner.rewind().map_err(|e| e.to_string())?;
        owner
            .write_all(b"engine-v1")
            .and_then(|_| owner.sync_all())
            .map_err(|e| e.to_string())?;
        super::startup_boundary("handoff-bound");
    }
    // The previous writer is gone. Reconcile abandoned acceptances under
    // their original lease before admitting a client. Never re-run a submit.
    for operation in shared.unresolved()? {
        let mut job = Job::claim(&profile, &operation)?;
        job.attach(&shared)?;
        job.recover()?
            .ok_or("Unresolved copy has no accepted ticket")?;
    }
    let stop = hold.as_ref().map(|_| "hold-after-acceptance".into());
    register(profile, pins, owner, Some(shared), binding, stop, hold)
}

fn interrupted(previous: &[u8], binding: &[u8]) -> bool {
    let adapter = b"shared-v1";
    if !(adapter.len()..=binding.len()).contains(&previous.len())
        || previous[adapter.len()..] != binding[adapter.len()..previous.len()]
    {
        return false;
    }
    previous.starts_with(adapter)
        || previous.len() == binding.len()
            && (1..adapter.len()).any(|n| {
                previous[..n] == binding[..n] && previous[n..adapter.len()] == adapter[n..]
            })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn interrupted_role_switch_recognizes_only_the_selected_generation() {
        let binding = format!("engine-v1:{}", "a".repeat(64));
        let bytes = binding.as_bytes();
        let mut prior = b"shared-v1".to_vec();
        for &byte in &bytes[9..] {
            assert!(interrupted(&prior, bytes));
            prior.push(byte);
        }
        for i in 0..9 {
            assert!(interrupted(&prior, bytes));
            prior[i] = bytes[i];
        }
        prior[30] = b'b';
        assert!(!interrupted(&prior, bytes));
        assert!(!interrupted(b"shared-v2", bytes));
        assert!(!interrupted(b"shared", bytes));
    }
}
