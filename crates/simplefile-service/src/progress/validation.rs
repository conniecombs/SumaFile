//! Test-only transport for the independent validation runner. One test process
//! can run thousands of real operations without resetting its resource state.
use super::execute::test_faults::{self, At};
use super::{generate_transfer_operation_id, transfer_with_policy_blocking, Policy, Request};
use serde::Deserialize;
use serde_json::{json, Value};
use std::cell::{Cell, RefCell};
use std::io::{self, BufRead, Write};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::Instant;
use sumafile_transfer::ops::{Counter, Op};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Job {
    sources: Vec<String>,
    destination: String,
    operation: String,
    conflict: String,
    policy: Policy,
    fault: Option<String>,
}

fn fixture(root: &Path, name: &str) -> PathBuf {
    let path = Path::new(name);
    assert!(!name.is_empty() && !name.contains(':'));
    let mut out = root.to_owned();
    for component in path.components() {
        assert!(matches!(component, Component::Normal(_)));
        out.push(component);
        assert!(!out.symlink_metadata().unwrap().is_symlink());
    }
    assert!(out
        .canonicalize()
        .unwrap()
        .starts_with(root.canonicalize().unwrap()));
    out
}

fn run(root: &Path, job: Job) -> Value {
    let policy = job.policy.normalized();
    let destination = fixture(root, &job.destination);
    let sources: Vec<_> = job.sources.iter().map(|s| fixture(root, s)).collect();
    let operation = match job.operation.as_str() {
        "copy" => "copy",
        "move" => "move",
        _ => panic!("invalid operation"),
    };
    let cancel = Arc::new(AtomicBool::new(false));
    if let Some(fault) = job.fault.as_deref() {
        let name = sources[0].file_name().unwrap().to_str().unwrap();
        let action = match fault {
            "read" => At::fail_for_good(),
            "write" => At::write_fails_for_good(),
            "transient" => At::fail_for_now(),
            "cancel" => {
                let flag = cancel.clone();
                At::then(move || test_faults::cancel_worker(&flag))
            }
            _ => panic!("invalid fault"),
        };
        test_faults::at_offset(name, 65536, 1, action);
    }
    let id = generate_transfer_operation_id();
    let terminal = RefCell::new(String::new());
    let current = Cell::new(0);
    let updates = Cell::new(0u64);
    let workers = Cell::new(0);
    let scanners = Cell::new((0, 0));
    let counters = Counter::under(&destination);
    let start = Instant::now();
    let result = transfer_with_policy_blocking(
        operation,
        Request::Selection {
            sources: sources
                .iter()
                .map(|p| p.to_string_lossy().into_owned())
                .collect(),
            conflict_action: job.conflict,
        },
        destination.to_string_lossy().into_owned(),
        id.clone(),
        cancel,
        &|event| {
            assert_eq!(event.operation_id, id);
            updates.set(updates.get() + 1);
            current.set(current.get().max(event.transferred));
            terminal.replace(event.status);
        },
        &|event| {
            assert_eq!(event.operation_id, id);
            workers.set(workers.get().max(event.active_files.len()));
            let (s, d) = scanners.get();
            scanners.set((s.max(event.scan_source), d.max(event.scan_destination)));
        },
        &|| policy.clone(),
    );
    let elapsed = start.elapsed().as_secs_f64();
    let counts = counters.counts();
    let (items, error) = match result {
        Ok(items) => (items, None),
        Err(error) => (error.outcome.committed, Some(error.message)),
    };
    json!({
        "seconds":elapsed, "error":error, "committed":items.len(),
        "status":terminal.into_inner(), "transferred":current.get(),
        "updates":updates.get(), "workers":workers.get(),"scanners":scanners.get(),
        "flushes":counts.get(Op::Flush),"reads":counts.get(Op::Read),
        "writes":counts.get(Op::Write),"policy":policy,
        "bufferBytes":policy.buffer_bytes(false),"scanLimits":policy.scan_limits(),
        "verifies":policy.verifies_contents()
    })
}

#[test]
#[ignore = "driven by scripts/transfer-validation/run.mjs"]
fn engine() {
    let root = PathBuf::from(std::env::var_os("SUMAFILE_VALIDATION_ROOT").unwrap());
    assert!(
        root.is_absolute()
            && root
                .file_name()
                .unwrap()
                .to_string_lossy()
                .starts_with("sf-validation-")
    );
    assert_eq!(
        PathBuf::from(std::env::var_os("SIMPLEFILE_METADATA_DB").unwrap()),
        root.join("settings.db")
    );
    assert!(root.join(".fixture").is_file());
    // This dedicated driver bypasses service startup. Give mounted-copy
    // receipts the same local home as the service, outside the test mount.
    sumafile_transfer::open_list::use_directory(Some(root.join("transfers")));
    for line in io::stdin().lock().lines() {
        let job = serde_json::from_str(&line.unwrap()).unwrap();
        println!("\nSF_VALIDATION {}", run(&root, job));
        io::stdout().flush().unwrap();
    }
}
