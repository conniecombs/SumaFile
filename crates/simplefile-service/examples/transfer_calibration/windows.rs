use serde_json::{json, Value};
use simplefile_core::transfer_route::{commit_headroom_bytes, resolve, Endpoint};
use std::collections::BTreeMap;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component, Path};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};
use sumafile_transfer::coordination;
use sumafile_transfer::ids::generate_transfer_operation_id;
use sumafile_transfer::policy::Policy;
use sumafile_transfer::resources::{Permit, RateLimit};
use sumafile_transfer::review::Gate;
use sumafile_transfer::staging::{self, ContentHasher};
use sumafile_transfer::tuning::DriveKind;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_DELETE_ON_CLOSE,
    FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

const USAGE: &str =
    "Use inspect PATH [PATH ...] or calibrate EMPTY_SOURCE_DIRECTORY EMPTY_DESTINATION_DIRECTORY";
const MIB: usize = 1 << 20;
const MIN_FREE: u64 = 64 * MIB as u64;
const MAX_TIME: Duration = Duration::from_secs(120);
const SMALL: (usize, usize) = (32, 8 * 1024);
const LARGE: (usize, usize) = (4, 4 * MIB);

fn report(endpoint: &Endpoint) -> Value {
    json!({
        "id": endpoint.id, "confirmed": endpoint.confirmed,
        "resources": endpoint.resources(),
        "kind": format!("{:?}", endpoint.kind), "bus": format!("{:?}", endpoint.bus),
        "file_system": endpoint.file_system, "cloud": endpoint.cloud, "ram": endpoint.ram,
        "link": format!("{:?}", endpoint.link), "metered": endpoint.metered,
        "smb_observed": endpoint.smb, "constrained": endpoint.constrained(),
    })
}

fn empty(path: &Path) -> io::Result<()> {
    if fs::read_dir(path)?.next().transpose()?.is_some() {
        return Err(io::Error::other(
            "Expected an empty disposable directory. No existing files will be removed.",
        ));
    }
    Ok(())
}

/// Deny deletion of the directory while the sample runs. Never accept a root,
/// a relative path, or a junction/symlink to a different directory.
fn sandbox(path: &Path) -> io::Result<File> {
    if !path.is_absolute()
        || path.parent().is_none()
        || path.components().any(|p| p == Component::ParentDir)
    {
        return Err(io::Error::other(
            "Provide absolute paths to two existing disposable subdirectories",
        ));
    }
    let ancestors: Vec<_> = path.ancestors().filter(|p| p.parent().is_some()).collect();
    for dir in ancestors.into_iter().rev() {
        let meta = dir.symlink_metadata()?;
        if !meta.is_dir() || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Err(io::Error::other(
                "Calibration requires ordinary directories without reparse points",
            ));
        }
    }
    let handle = OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    empty(path)?;
    if simplefile_core::utils::volume_facts(path)
        .free_bytes
        .is_none_or(|free| free < MIN_FREE)
    {
        return Err(io::Error::other(
            "Cannot confirm 64 MiB of free scratch space on both volumes",
        ));
    }
    Ok(handle)
}

/// Exclusive CREATE_NEW and delete-on-close bind cleanup to the file object
/// even on cancellation or process termination. Never retry cleanup by name.
fn temporary(directory: &Path) -> io::Result<File> {
    let name = format!(
        ".sumafile-calibration-{}.tmp",
        generate_transfer_operation_id()
    );
    OpenOptions::new()
        .create_new(true)
        .read(true)
        .write(true)
        .share_mode(0)
        .custom_flags(FILE_FLAG_DELETE_ON_CLOSE)
        .open(directory.join(name))
}

struct Sample {
    file: File,
    size: usize,
    expected: [u8; 32],
}

struct Run<'a> {
    destination: &'a Path,
    deadline: Instant,
    cancel: AtomicBool,
    buffer_size: usize,
    limiter: RateLimit,
    gate: Gate,
}

impl Run<'_> {
    fn check(&self) -> io::Result<()> {
        if self.cancel.load(Ordering::Acquire) || Instant::now() >= self.deadline {
            return Err(io::Error::other(
                "Calibration stopped or exceeded the time budget",
            ));
        }
        if commit_headroom_bytes().is_none_or(|n| n < MIN_FREE) {
            return Err(io::Error::other("Insufficient system commit headroom"));
        }
        Ok(())
    }

    fn before_write(&self, bytes: usize) -> io::Result<()> {
        self.limiter
            .wait(bytes, &self.cancel)
            .map_err(io::Error::other)?;
        self.check()
    }

    fn source(&self, path: &Path, size: usize, seed: u64) -> io::Result<Sample> {
        self.check()?;
        let mut file = temporary(path)?;
        let mut data = vec![0; size.min(65536)];
        let mut hash = ContentHasher::new();
        let mut state = seed;
        let mut remaining = size;
        while remaining != 0 {
            let n = remaining.min(data.len());
            // Per-file, repeatable pseudo-random data avoids testing zero filling.
            for word in data[..n].as_chunks_mut::<8>().0 {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                word.copy_from_slice(&state.to_le_bytes());
            }
            self.before_write(n)?;
            hash.update(&data[..n]);
            file.write_all(&data[..n])?;
            remaining -= n;
        }
        file.sync_all()?;
        Ok(Sample {
            file,
            size,
            expected: hash.finish(),
        })
    }

    fn stream(&self, sample: &mut Sample, buffer: &mut [u8]) -> io::Result<()> {
        self.check()?;
        let mut destination = temporary(self.destination)?;
        sample.file.rewind()?;
        let mut remaining = sample.size;
        let mut read_hash = ContentHasher::new();
        while remaining > 0 {
            let n = buffer.len().min(remaining);
            self.before_write(n)?;
            sample.file.read_exact(&mut buffer[..n])?;
            read_hash.update(&buffer[..n]);
            destination.write_all(&buffer[..n])?;
            remaining -= n;
        }
        destination.sync_all()?;
        if read_hash.finish() != sample.expected
            || destination.metadata()?.len() != sample.size as u64
        {
            return Err(io::Error::other(
                "Source hash or destination length changed",
            ));
        }
        destination.rewind()?;
        let mut remaining = sample.size;
        let mut written_hash = ContentHasher::new();
        while remaining > 0 {
            self.check()?;
            let n = buffer.len().min(remaining);
            destination.read_exact(&mut buffer[..n])?;
            written_hash.update(&buffer[..n]);
            remaining -= n;
        }
        if written_hash.finish() != sample.expected {
            return Err(io::Error::other("Destination failed BLAKE3 verification"));
        }
        Ok(())
    }

    fn pass(&self, samples: &mut [Sample], files: usize) -> io::Result<(Duration, Vec<Duration>)> {
        self.check()?;
        self.gate
            .check()
            .map_err(|e| io::Error::other(e.to_string()))?;
        let start = Instant::now();
        let len = samples.len().div_ceil(files);
        let elapsed = std::thread::scope(|scope| {
            let mut workers = Vec::new();
            for chunk in samples.chunks_mut(len) {
                workers.push(std::thread::Builder::new().spawn_scoped(scope, move || {
                    let size = chunk[0].size.min(self.buffer_size);
                    let _permit = Permit::acquire(size, &self.cancel).map_err(io::Error::other)?;
                    let mut buffer = vec![0; size];
                    let mut times = Vec::new();
                    for item in chunk {
                        let start = Instant::now();
                        if let Err(err) = self.stream(item, &mut buffer) {
                            self.cancel.store(true, Ordering::Release);
                            return Err(err);
                        }
                        times.push(start.elapsed());
                    }
                    Ok::<_, io::Error>(times)
                })?);
            }
            let mut times = Vec::new();
            for worker in workers {
                times.extend(
                    worker
                        .join()
                        .map_err(|_| io::Error::other("Calibration worker failed"))??,
                );
            }
            Ok::<_, io::Error>(times)
        })?;
        let duration = start.elapsed();
        // Never start another round if the provider retained a destination.
        empty(self.destination)?;
        Ok((duration, elapsed))
    }

    fn measure(&self, source: &Path, workload: (usize, usize), cap: usize) -> io::Result<usize> {
        self.gate
            .check()
            .map_err(|e| io::Error::other(e.to_string()))?;
        let (count, size) = workload;
        let mut samples = (1..=count)
            .map(|n| self.source(source, size, n as u64))
            .collect::<io::Result<Vec<_>>>()?;
        let mut best = None;
        for files in [1, 2, 4].into_iter().filter(|n| *n <= cap) {
            let mut durations = [Duration::ZERO; 3];
            let mut latencies = Vec::new();
            for trial in &mut durations {
                let (elapsed, mut per_file) = self.pass(&mut samples, files)?;
                *trial = elapsed;
                latencies.append(&mut per_file);
            }
            durations.sort_unstable();
            latencies.sort_unstable();
            let seconds = durations[1].as_secs_f64().max(1e-9);
            let point = Point {
                files,
                rate: count as f64 / seconds,
                p95: latencies[(latencies.len() * 95).div_ceil(100) - 1],
            };
            eprintln!(
                "{} files × {} bytes, {} at once, {:.1} files/s, {:.1} MiB/s, p95 {:.2} ms",
                count,
                size,
                files,
                point.rate,
                point.rate * size as f64 / MIB as f64,
                point.p95.as_secs_f64() * 1000.0
            );
            if !improves(best, point) {
                break;
            }
            best = Some(point);
            if point.p95 >= Duration::from_secs(1) {
                break;
            }
        }
        drop(samples);
        empty(source)?;
        Ok(best.map_or(1, |p| p.files))
    }
}

#[derive(Clone, Copy)]
struct Point {
    files: usize,
    rate: f64,
    p95: Duration,
}

fn improves(previous: Option<Point>, sample: Point) -> bool {
    previous.is_none_or(|old| {
        sample.rate >= old.rate * 1.08
            && sample.p95 <= (old.p95 * 2).max(Duration::from_millis(5))
            && sample.p95 < Duration::from_secs(1)
    })
}

fn ceiling(a: &Endpoint, b: &Endpoint) -> usize {
    if [a, b].iter().any(|ep| {
        matches!(
            ep.kind,
            DriveKind::Rotational | DriveKind::Unknown | DriveKind::Optical
        )
    }) {
        1
    } else if a.constrained() || b.constrained() || (a.server.is_some() && a.server == b.server) {
        2
    } else {
        4
    }
}

fn calibrate(paths: &[String]) -> io::Result<Value> {
    let endpoints = resolve(paths);
    let [a, b] = endpoints.as_slice() else {
        return Err(io::Error::other(USAGE));
    };
    if endpoints
        .iter()
        .any(|ep| !ep.confirmed || ep.cloud || ep.metered == Some(true))
    {
        return Err(io::Error::other(
            "Cannot calibrate unresolved, cloud or metered endpoints",
        ));
    }
    let src = Path::new(&paths[0]);
    let dst = Path::new(&paths[1]);
    let source = sandbox(src)?;
    let destination = sandbox(dst)?;
    let identity = |file: &File| {
        staging::open_file_identity(file)
            .ok_or_else(|| io::Error::other("Cannot establish sandbox directory identity"))
    };
    let ids = [identity(&source)?, identity(&destination)?];
    if ids[0] == ids[1] {
        return Err(io::Error::other(
            "Two distinct directories with stable identities are required",
        ));
    }
    let profile = coordination::profile()
        .ok_or_else(|| io::Error::other("No local coordination directory"))?;
    let lists = simplefile_core::settings_store::app_data_dir()
        .map_err(io::Error::other)?
        .join("transfers");
    // If the caller redirected app data, keep review / coordination locks
    // outside both disposable trees, even through an alias of a sandbox.
    for folder in [profile.join("transfer-locks"), lists.join("review")] {
        let parent = folder
            .ancestors()
            .find(|p| p.is_dir())
            .ok_or_else(|| io::Error::other("Cannot locate coordination folder parent"))?;
        if ids.contains(&staging::file_identity(parent).map_err(io::Error::other)?) {
            return Err(io::Error::other(
                "Use separate app data and calibration directories",
            ));
        }
    }
    let keys: BTreeMap<_, _> = endpoints
        .iter()
        .flat_map(Endpoint::resources)
        .map(|k| (k, 1))
        .collect();
    let busy = AtomicBool::new(false);
    let reservation = coordination::reserve(&profile, &keys, &busy, || {
        busy.store(true, Ordering::Release)
    })
    .map_err(|e| {
        io::Error::other(if busy.load(Ordering::Acquire) {
            "Transfer route in use".to_owned()
        } else {
            e.to_string()
        })
    })?;
    let policy = Policy::default();
    let buffer = policy.buffer_bytes(a.server.is_some() || b.server.is_some());
    let cap = ceiling(a, b)
        .min(policy.limit(buffer))
        .min(reservation.caps.files.unwrap_or(4));
    let scopes = endpoints
        .iter()
        .map(|ep| ep.id.clone())
        .chain(
            [src, dst]
                .iter()
                .map(|p| sumafile_transfer::path_conflict::path_collision_key(p)),
        )
        .collect::<Vec<_>>();
    let gate = Gate::enter(&lists, &scopes).map_err(|e| io::Error::other(e.to_string()))?;
    let run = Run {
        destination: dst,
        deadline: Instant::now() + MAX_TIME,
        cancel: AtomicBool::new(false),
        buffer_size: buffer,
        limiter: RateLimit::new(reservation.caps.bandwidth(policy.bandwidth_mib)),
        gate,
    };
    empty(src)?;
    empty(dst)?;
    eprintln!("Testing at most {cap} files at once. Progress includes flush and BLAKE3 readback.");
    let small = run.measure(src, SMALL, cap)?;
    let large = run.measure(src, LARGE, cap)?;
    run.check()?;
    run.gate
        .check()
        .map_err(|e| io::Error::other(e.to_string()))?;
    if resolve(paths) != endpoints {
        return Err(io::Error::other(
            "Storage or connection changed during calibration. No recommendation.",
        ));
    }
    let files = small.min(large);
    eprintln!(
        "Suggested destination cap is {files}. Review before merging into transfer-routes.json."
    );
    Ok(json!({"version":1,"limits":{(b.id.clone()):{"files":files,"scanners":1,"jobs":1}}}))
}

pub(super) fn run() -> io::Result<()> {
    let args: Vec<_> = std::env::args().skip(1).collect();
    let result = match args.as_slice() {
        [command, paths @ ..] if command == "inspect" && !paths.is_empty() => {
            Value::Array(resolve(paths).iter().map(report).collect())
        }
        [command, paths @ ..] if command == "calibrate" && paths.len() == 2 => calibrate(paths)?,
        _ => return Err(io::Error::other(USAGE)),
    };
    println!("{}", serde_json::to_string_pretty(&result)?);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn increasing_parallelism_requires_more_throughput_and_reasonable_tail_latency() {
        let one = Point {
            files: 1,
            rate: 100.0,
            p95: Duration::from_millis(20),
        };
        let faster = Point {
            files: 2,
            rate: 112.0,
            ..one
        };
        assert!(improves(None, one));
        assert!(improves(Some(one), faster));
        assert!(!improves(
            Some(one),
            Point {
                rate: 107.0,
                ..faster
            }
        ));
        assert!(!improves(
            Some(one),
            Point {
                p95: Duration::from_millis(50),
                ..faster
            }
        ));
    }

    #[test]
    fn the_sandbox_rejects_populated_and_relative_paths() -> io::Result<()> {
        let root = std::env::temp_dir().join(generate_transfer_operation_id());
        fs::create_dir(&root)?;
        let mut unrelated = temporary(&root)?;
        unrelated.write_all(b"keep this")?;
        assert!(sandbox(&root).is_err());
        assert!(sandbox(Path::new(".")).is_err());
        unrelated.rewind()?;
        let mut unchanged = String::new();
        unrelated.read_to_string(&mut unchanged)?;
        assert_eq!(unchanged, "keep this");
        drop(unrelated);
        fs::remove_dir(root)
    }

    #[test]
    fn streams_verify_at_each_width_and_errors_leave_no_sample_files() -> io::Result<()> {
        let root = std::env::temp_dir().join(generate_transfer_operation_id());
        fs::create_dir(&root)?;
        let src = root.join("source");
        let dst = root.join("destination");
        fs::create_dir(&src)?;
        fs::create_dir(&dst)?;
        let run = Run {
            destination: &dst,
            deadline: Instant::now() + MAX_TIME,
            cancel: AtomicBool::new(false),
            buffer_size: 8192,
            limiter: RateLimit::new(0),
            gate: Gate::enter(&root, &["calibration-fixture".into()]).unwrap(),
        };
        let mut samples: Vec<_> = (1..=4)
            .map(|n| run.source(&src, 32768, n))
            .collect::<io::Result<_>>()?;
        for width in [1, 2, 4] {
            let (_, latencies) = run.pass(&mut samples, width)?;
            assert_eq!(latencies.len(), 4);
            empty(&dst)?;
        }
        samples[0].expected[0] ^= 1;
        assert!(run.pass(&mut samples, 1).is_err());
        assert!(run.cancel.load(Ordering::Acquire));
        assert!(run.pass(&mut samples, 1).is_err());
        drop(samples);
        drop(run);
        fs::remove_dir(src)?;
        fs::remove_dir(dst)?;
        // This fixture owns the gate's one empty lock file.
        let review = root.join("review");
        let files = fs::read_dir(&review)?.collect::<io::Result<Vec<_>>>()?;
        assert_eq!(files.len(), 1);
        assert!(files[0].path().extension().is_some_and(|e| e == "lock"));
        fs::remove_file(files[0].path())?;
        fs::remove_dir(review)?;
        fs::remove_dir(root)
    }
}
