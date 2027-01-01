//! Same-user reservations on a local volume. Only lock ownership matters:
//! an abandoned file or a previous PID never counts as a live reservation.
//! No paths, transfer contents or credentials enter the control directory.
use super::{GLOBAL_BYTES, RATE_MIN_TURN, RATE_POLL};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const MIB: usize = 1024 * 1024;
const SLOT: usize = 8 * MIB;
const SLOTS: usize = GLOBAL_BYTES / SLOT;
const MAX_RATE: usize = 1_048_576;
const MAX_DEBT_US: u64 = 125_000;
const MAX_SLICE_US: u64 = 62_500;

struct Shared {
    directory: PathBuf,
    credit: Mutex<Option<Credit>>,
}

static SHARED: OnceLock<Shared> = OnceLock::new();

/// Enable shared buffer and configured bandwidth budgets at service startup.
/// The caller supplies the same local, per-user application directory to
/// every participating process. Embedders that omit this retain local limits.
pub fn use_shared_budget(root: PathBuf) {
    SHARED.get_or_init(|| Shared {
        directory: root.join("shared-budget-v1"),
        credit: Mutex::new(None),
    });
}

fn coordination_error(error: io::Error) -> String {
    format!("Cannot coordinate local transfer budgets: {error}")
}

fn open(path: &Path) -> io::Result<File> {
    let create = || {
        // crash-point: a per-user control file for shared resource limits.
        OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(path)
    };
    match create() {
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            // crash-point: profile directory for shared budgets, outside the transfer tree.
            fs::create_dir_all(path.parent().expect("a budget path has a parent"))?;
            create()
        }
        result => result,
    }
}

fn try_lock(file: &File) -> io::Result<bool> {
    match file.try_lock() {
        Ok(()) => Ok(true),
        Err(fs::TryLockError::WouldBlock) => Ok(false),
        Err(fs::TryLockError::Error(error)) => Err(error),
    }
}

/// Reserve the sum of active bytes in this process, rounded once per process
/// rather than once per file. File handles can be reused without holding their
/// locks while idle. All methods run under the existing process allocation lock.
pub(super) struct Slots {
    held: Vec<(usize, File)>,
    handles: Vec<Option<File>>,
}

pub(super) fn capacity_for(active: usize) -> usize {
    if SHARED.get().is_some() {
        active.div_ceil(SLOT) * SLOT
    } else {
        GLOBAL_BYTES
    }
}

impl Slots {
    pub(super) const fn new() -> Self {
        Self {
            held: Vec::new(),
            handles: Vec::new(),
        }
    }

    pub(super) fn capacity(&self) -> usize {
        if SHARED.get().is_some() {
            self.held.len() * SLOT
        } else {
            GLOBAL_BYTES
        }
    }

    pub(super) fn try_grow(&mut self, active: usize) -> Result<bool, String> {
        match SHARED.get() {
            None => Ok(true),
            Some(shared) => self
                .reserve(&shared.directory, active)
                .map_err(coordination_error),
        }
    }

    fn reserve(&mut self, root: &Path, active: usize) -> io::Result<bool> {
        let wanted = active.div_ceil(SLOT);
        if wanted <= self.held.len() {
            return Ok(true);
        }
        let before = self.held.len();
        let result = self.claim(root, wanted);
        // Never hold a partial reservation while waiting. Two processes that
        // both need the remaining slots would otherwise wait on one another.
        if !matches!(result, Ok(true)) {
            self.release_to(before);
        }
        result
    }

    fn claim(&mut self, root: &Path, wanted: usize) -> io::Result<bool> {
        self.handles.resize_with(SLOTS, || None);
        for index in 0..SLOTS {
            if self.held.iter().any(|(slot, _)| *slot == index) {
                continue;
            }
            let file = match self.handles[index].take() {
                Some(file) => file,
                None => open(&root.join("buffers").join(format!("buffer-{index:02}.lock")))?,
            };
            if try_lock(&file)? {
                self.held.push((index, file));
                if self.held.len() == wanted {
                    return Ok(true);
                }
            } else {
                self.handles[index] = Some(file);
            }
        }
        Ok(false)
    }

    pub(super) fn shrink(&mut self, active: usize) {
        self.release_to(active.div_ceil(SLOT));
    }

    fn release_to(&mut self, keep: usize) {
        for (index, file) in self.held.drain(keep.min(self.held.len())..) {
            if file.unlock().is_ok() {
                self.handles[index] = Some(file);
            }
        }
    }
}

/// A live limiter has a shared lock on its configured rate. An exclusive
/// probe succeeds only after all instances with that rate have exited.
/// Multiple jobs with the same setting need one directory entry.
pub(super) fn register(process: bool, mib: usize) -> Result<Option<File>, String> {
    let Some(shared) = SHARED.get().filter(|_| process && mib > 0) else {
        return Ok(None);
    };
    let name = format!("limit-{}.lock", mib.min(MAX_RATE));
    let file = open(&shared.directory.join(name)).map_err(coordination_error)?;
    // The only exclusive holder is a momentary, non-blocking liveness
    // probe. Bound even that wait in case of an unrelated file lock.
    for _ in 0..25 {
        match file.try_lock_shared() {
            Ok(()) => return Ok(Some(file)),
            Err(fs::TryLockError::WouldBlock) => std::thread::sleep(Duration::from_millis(1)),
            Err(fs::TryLockError::Error(error)) => return Err(coordination_error(error)),
        }
    }
    Err("Local transfer rate registration is busy".into())
}

/// Only called under the clock lock and once per batch of charged bytes.
fn active_rate(directory: &Path, own_rate: usize) -> io::Result<usize> {
    let mut rate = own_rate.min(MAX_RATE);
    for entry in fs::read_dir(directory)? {
        if rate <= 1 {
            break;
        }
        let entry = entry?;
        let name = entry.file_name();
        let Some(lower) = name
            .to_str()
            .and_then(|name| name.strip_prefix("limit-"))
            .and_then(|name| name.strip_suffix(".lock"))
            .and_then(|n| n.parse::<usize>().ok())
            .filter(|n| *n > 0 && *n < rate)
        else {
            continue;
        };
        if entry.file_type()?.is_file() {
            let marker = File::options().read(true).write(true).open(entry.path())?;
            if !try_lock(&marker)? {
                rate = lower;
            }
        }
    }
    Ok(rate)
}

struct Credit {
    bytes: usize,
    ready: Instant,
}

/// A short read returns only a bounded part of the already paid reservation.
/// Keep the clock monotonic and never move a pending grant forward.
pub(super) fn refund(bytes: usize) {
    if let Some(shared) = SHARED.get() {
        let mut slot = shared.credit.lock().unwrap_or_else(|e| e.into_inner());
        let mut held = slot
            .take()
            .filter(|c| c.ready.elapsed() < Duration::from_secs(1))
            .unwrap_or_else(|| Credit {
                bytes: 0,
                ready: Instant::now(),
            });
        held.bytes = held.bytes.saturating_add(bytes).min(RATE_MIN_TURN);
        *slot = Some(held);
    }
}

enum Grant {
    Bytes(usize, Duration),
    Busy(Duration),
}

/// Claim at most one sixteenth of a second. The single shared clock tracks
/// *when* the next bytes may start. A process never sleeps holding its lock.
/// Corrupt, stale or torn clock data can impose at most three turns of delay.
/// The OS wall clock provides the common epoch; a clock jump resets debt.
fn grant(directory: &Path, wanted: usize, own_rate: usize) -> io::Result<Grant> {
    let mut file = open(&directory.join("pacing.bin"))?;
    if !try_lock(&file)? {
        return Ok(Grant::Busy(Duration::from_millis(1)));
    }
    let rate = active_rate(directory, own_rate)? as u64 * MIB as u64;
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_micros() as u64;
    let mut bytes = [0u8; 8];
    let next = match file.read_exact(&mut bytes) {
        Ok(()) => u64::from_le_bytes(bytes),
        Err(error) if error.kind() == io::ErrorKind::UnexpectedEof => now,
        Err(error) => return Err(error),
    };
    let debt = next.saturating_sub(now);
    let debt = if debt > MAX_DEBT_US + MAX_SLICE_US {
        0
    } else {
        debt
    };
    if debt > MAX_DEBT_US {
        return Ok(Grant::Busy(
            Duration::from_micros(debt - MAX_DEBT_US).min(RATE_POLL),
        ));
    }
    let slice = (rate / 16).min(4 * MIB as u64) as usize;
    let amount = wanted.max(RATE_MIN_TURN).min(slice);
    let cost = (amount as u64 * 1_000_000).div_ceil(rate);
    file.rewind()?;
    // crash-point: pacing.bin contains only a bounded time debt in the user's profile.
    file.write_all(&now.saturating_add(debt).saturating_add(cost).to_le_bytes())?;
    Ok(Grant::Bytes(amount, Duration::from_micros(debt)))
}

pub(super) fn wait(mut left: usize, own: &AtomicU64, cancel: &AtomicBool) -> Result<(), String> {
    let Some(shared) = SHARED.get() else {
        return Ok(());
    };
    while left > 0 {
        if cancel.load(Ordering::Relaxed) {
            return Err("Operation cancelled".into());
        }
        let rate = own.load(Ordering::Relaxed) as usize;
        if rate == 0 {
            return Ok(());
        }
        // Tiny files draw on the unused part of a recent 64 KiB reservation.
        // No per-byte control I/O or sleeping while holding this mutex.
        let (amount, until) = {
            let mut slot = shared.credit.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(credit) = slot
                .as_mut()
                .filter(|c| c.bytes > 0 && c.ready.elapsed() < Duration::from_secs(1))
            {
                let take = left.min(credit.bytes);
                credit.bytes -= take;
                (take, credit.ready)
            } else {
                match grant(&shared.directory, left, rate).map_err(coordination_error)? {
                    Grant::Busy(delay) => (0, Instant::now() + delay),
                    Grant::Bytes(amount, delay) => {
                        let ready = Instant::now() + delay;
                        *slot = (amount > left).then(|| Credit {
                            bytes: amount - left,
                            ready,
                        });
                        (amount, ready)
                    }
                }
            }
        };
        while Instant::now() < until {
            if cancel.load(Ordering::Relaxed) {
                return Err("Operation cancelled".into());
            }
            if own.load(Ordering::Relaxed) == 0 {
                return Ok(());
            }
            std::thread::sleep(
                until
                    .saturating_duration_since(Instant::now())
                    .min(RATE_POLL),
            );
        }
        left = left.saturating_sub(amount);
    }
    Ok(())
}

#[cfg(test)]
mod tests;
