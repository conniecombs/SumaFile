use super::*;
use crate::resources::{Permit, RateGroup, RateLimit};
use std::process::{Child, Command, Stdio};

fn root() -> PathBuf {
    let root = crate::test_folder().join(crate::ids::generate_transfer_operation_id());
    fs::create_dir(&root).unwrap();
    root
}

#[test]
fn a_failed_growth_returns_every_new_slot_and_keeps_prior_reservations() {
    let dir = root();
    let mut first = Slots::new();
    let mut second = Slots::new();
    assert!(first.reserve(&dir, SLOT).unwrap());
    assert!(second.reserve(&dir, SLOT).unwrap());
    assert!(!first.reserve(&dir, GLOBAL_BYTES).unwrap());
    assert_eq!(first.held.len(), 1);
    assert!(second.reserve(&dir, GLOBAL_BYTES - SLOT).unwrap());
    second.shrink(0);
    assert!(first.reserve(&dir, GLOBAL_BYTES).unwrap());
    drop(first);
    drop(second);
    fs::remove_dir_all(dir).unwrap();
}

#[test]
fn participating_jobs_apply_the_smallest_nonzero_limit_and_remove_old_votes() {
    let group = RateGroup::with_scope(true);
    let slow = RateLimit::in_group(1, &group);
    let fast = RateLimit::in_group(64, &group);
    let unlimited = RateLimit::in_group(0, &group);
    assert_eq!(group.bytes_per_second(), MIB as f64);
    let cancel = AtomicBool::new(false);
    let started = Instant::now();
    fast.wait(MIB / 4, &cancel).unwrap();
    assert!(started.elapsed() >= Duration::from_millis(180));
    unlimited.wait(usize::MAX, &cancel).unwrap();
    slow.update(2);
    assert_eq!(group.bytes_per_second(), 2.0 * MIB as f64);
    drop(slow);
    assert_eq!(group.bytes_per_second(), 64.0 * MIB as f64);
    fast.update(0);
    assert_eq!(group.bytes_per_second(), 0.0);
}

const TEST_ROOT: &str = "SUMAFILE_TRANSFER_BUDGET_CHILD_ROOT";
const TEST_MODE: &str = "SUMAFILE_TRANSFER_BUDGET_CHILD_MODE";

/// The process-global setup belongs only to isolated test processes.
#[test]
fn participant() {
    let Some(dir) = std::env::var_os(TEST_ROOT).map(PathBuf::from) else {
        return;
    };
    use_shared_budget(dir.clone());
    let group = RateGroup::process();
    let cancel = AtomicBool::new(false);
    match std::env::var(TEST_MODE).unwrap().as_str() {
        "hold" => {
            let _limit = RateLimit::in_group(1, group);
            let _permit = Permit::acquire(GLOBAL_BYTES, &cancel).unwrap();
            fs::write(dir.join("ready"), b"locked").unwrap();
            std::thread::sleep(Duration::from_secs(30));
        }
        "send" => {
            let limited = RateLimit::in_group(64, group);
            let unlimited = RateLimit::in_group(0, group);
            unlimited.wait(usize::MAX, &cancel).unwrap();
            let start = Instant::now();
            limited.wait(MIB / 2, &cancel).unwrap();
            assert!(start.elapsed() >= Duration::from_millis(350));
            std::thread::scope(|threads| {
                threads.spawn(|| {
                    std::thread::sleep(Duration::from_millis(60));
                    cancel.store(true, Ordering::Relaxed);
                });
                let error = Permit::acquire(1, &cancel).err().unwrap();
                assert_eq!(error, "Operation cancelled");
            });
        }
        "update" => {
            let slow = RateLimit::in_group(1, group);
            let _other = RateLimit::in_group(1, group);
            let shared = SHARED.get().unwrap();
            assert_eq!(active_rate(&shared.directory, 64).unwrap(), 1);
            slow.update(2);
            assert_eq!(active_rate(&shared.directory, 64).unwrap(), 1);
            drop(_other);
            assert_eq!(active_rate(&shared.directory, 64).unwrap(), 2);
            slow.update(0);
            assert_eq!(active_rate(&shared.directory, 64).unwrap(), 64);
            let _permit = Permit::acquire(GLOBAL_BYTES, &cancel).unwrap();
        }
        _ => panic!("unknown isolated test"),
    }
}

struct Participant(Child);

impl Participant {
    fn start(root: &Path, mode: &str) -> Self {
        let mut command = Command::new(std::env::current_exe().unwrap());
        command
            .args([
                "--exact",
                "resources::shared::tests::participant",
                "--nocapture",
            ])
            .env(TEST_ROOT, root)
            .env(TEST_MODE, mode)
            .stdin(Stdio::null())
            .stdout(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000); // CREATE_NO_WINDOW
        }
        Self(command.spawn().unwrap())
    }

    fn finish(mut self) {
        let start = Instant::now();
        while self.0.try_wait().unwrap().is_none() {
            assert!(start.elapsed() < Duration::from_secs(10), "child stalled");
            std::thread::sleep(Duration::from_millis(15));
        }
        assert!(self.0.wait().unwrap().success());
    }
}

impl Drop for Participant {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[test]
fn independent_processes_share_rate_and_memory_and_a_crash_releases_both() {
    let root = root();
    let mut holder = Participant::start(&root, "hold");
    let start = Instant::now();
    while !root.join("ready").exists() {
        assert!(start.elapsed() < Duration::from_secs(10));
        assert!(holder.0.try_wait().unwrap().is_none());
        std::thread::sleep(Duration::from_millis(15));
    }
    let start = Instant::now();
    let first = Participant::start(&root, "send");
    let second = Participant::start(&root, "send");
    first.finish();
    second.finish();
    // Each client asks for 64 MiB/s and sends 512 KiB. Together they
    // inherit the 1 MiB/s rate and cannot each have their own clock.
    assert!(start.elapsed() >= Duration::from_millis(820));
    drop(holder);
    let dir = root.join("shared-budget-v1");
    assert_eq!(active_rate(&dir, 64).unwrap(), 64);
    Participant::start(&root, "update").finish();
    fs::remove_dir_all(root).unwrap();
}
