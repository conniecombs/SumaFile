//! What the threads of one running task share, found by the task's ID.
//!
//! A task's files are copied on many threads, and a request from the app
//! (pause it, resume it) arrives on another. They meet here: the pass
//! registers its task under its ID when it starts and takes it away when it
//! ends, as the task's list of folders is (`open_list`).

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, PoisonError};
use std::time::{Duration, Instant};

mod timings;
pub use timings::{IoPhase, IoSample, IoTimer};

/// Where a file that a Replace replaces goes instead of being deleted: the
/// Recycle Bin, which the engine knows only through this.
///
/// The file service supplies the real one. The engine's tests use a folder.
pub trait Recycler: Send + Sync {
    /// Whether a file at `path` can go to a bin: its volume has one.
    fn takes(&self, path: &Path) -> bool;
    /// Sends the file at `path` to the bin. After `Ok` nothing is under
    /// `path`.
    fn recycle(&self, path: &Path) -> Result<(), String>;
    /// Puts the file that [`Self::recycle`] took from `path` back under it,
    /// for a Replace that could not put the new file there.
    fn restore(&self, path: &Path) -> Result<(), String>;
}

static RECYCLER: OnceLock<Arc<dyn Recycler>> = OnceLock::new();

/// Names the bin of the process, once: the file service does when it starts.
/// Without one, a replaced file is deleted, as before there was a bin.
pub fn use_recycler(recycler: Arc<dyn Recycler>) {
    let _ = RECYCLER.set(recycler);
}

/// Select the same process bin for a standalone plugin as for a local task.
pub fn replacement_bin(path: &Path, wanted: bool) -> Option<&'static dyn Recycler> {
    if !wanted {
        return None;
    }
    let recycler = RECYCLER.get()?;
    recycler.takes(path).then_some(recycler.as_ref())
}

/// The largest file a file system of this name can hold, when it has a limit
/// a file can meet. The FAT family keeps a file's length in 32 bits; NTFS,
/// exFAT and ReFS hold more than any drive does.
pub fn max_file_size_on(file_system: &str) -> Option<u64> {
    let name = file_system.trim().to_ascii_uppercase();
    matches!(name.as_str(), "FAT" | "FAT12" | "FAT16" | "FAT32").then_some(u32::MAX as u64)
}

/// The state of one task.
#[derive(Default)]
pub struct Task {
    io: timings::Timings,
    review: OnceLock<crate::review::Gate>,
    incident: OnceLock<crate::reliability::Failure>,
    /// Exact source and final destination pairs approved for this pass only.
    stream_choices: OnceLock<HashMap<PathBuf, HashMap<PathBuf, AtomicBool>>>,
    /// The largest file the destination's file system holds; 0 for none known.
    max_file_size: AtomicU64,
    file_system: OnceLock<String>,
    /// The bin replaced files go to; the process's own unless a test gave
    /// the task another.
    recycler: OnceLock<Arc<dyn Recycler>>,
    /// Whether the log has said that this task's copies are verified
    /// through the cache.
    told_read_back_through_cache: AtomicBool,
    /// Whether the user paused the task. The threads that copy for it wait
    /// at `resumed` while it is set.
    paused: AtomicBool,
    gate: Mutex<()>,
    resumed: Condvar,
    /// What each drive the task uses was when the task started, by its root:
    /// what tells it from another drive that later answers under its name.
    drives: Mutex<HashMap<PathBuf, Option<String>>>,
    /// Roots on which another device can take over between two files.
    /// Prepared once before workers start. Ordinary fixed disks and shares
    /// pay only a read of the empty list.
    removable: OnceLock<Vec<PathBuf>>,
    /// The drives the task's threads wait for now, one entry a thread.
    awaited: Mutex<Vec<PathBuf>>,
    /// A drive that came back as another one: the task begins nothing more
    /// on it.
    changed: OnceLock<PathBuf>,
    /// Milliseconds between two looks at a drive that is away; 0 for the
    /// usual two seconds.
    drive_poll: AtomicU64,
    /// When the task's drives were last looked at as it went.
    looked: Mutex<Option<Instant>>,
    /// Offload negotiation is specific to the source/destination share pair.
    copy_routes: Mutex<HashMap<(PathBuf, PathBuf), Arc<ServerCopyRoute>>>,
    /// The file server each drive of the task is on, by the drive's root;
    /// `None` for a drive of this PC.
    servers: Mutex<HashMap<PathBuf, Option<String>>>,
    /// The user cancelled the task: a file that ends now deletes what it
    /// has written, also what it would otherwise keep to be continued.
    discards: AtomicBool,
    /// SumaFile is closing and stops the task: what can be continued is
    /// kept, whatever cancels the task's work after this.
    stopping: AtomicBool,
}

#[derive(Default)]
pub struct ServerCopyRoute {
    refused_until: AtomicU64,
    one_range: AtomicBool,
    range_limit: AtomicU64,
}

impl ServerCopyRoute {
    fn elapsed_millis() -> u64 {
        static EPOCH: OnceLock<Instant> = OnceLock::new();
        EPOCH.get_or_init(Instant::now).elapsed().as_millis() as u64
    }

    fn refused_at(&self, now_ms: u64) -> bool {
        self.refused_until.load(Ordering::Relaxed) > now_ms
    }

    /// Remember a refusal only for this route. A long-lived transfer can
    /// probe again after a reconnect or a change in server capabilities.
    pub fn server_copy_refused(&self) -> bool {
        self.refused_until.load(Ordering::Relaxed) != 0 && self.refused_at(Self::elapsed_millis())
    }

    /// The route's server is not asked to copy for five minutes. When it is
    /// asked again, it is with the usual request: what made it refuse may
    /// have had nothing to do with the request's size, and a server with
    /// lower limits is found out again in a few requests.
    pub fn refuse_server_copy(&self) {
        const RETRY_AFTER_MS: u64 = 5 * 60 * 1000;
        self.refused_until.fetch_max(
            Self::elapsed_millis().saturating_add(RETRY_AFTER_MS),
            Ordering::Relaxed,
        );
        self.one_range.store(false, Ordering::Relaxed);
        self.range_limit.store(0, Ordering::Relaxed);
    }

    /// How many ranges a request to the task's server names:
    /// [`crate::server_copy::CHUNKS_PER_REQUEST`], or one once the server
    /// refused more.
    pub fn server_copy_ranges(&self) -> usize {
        if self.one_range.load(Ordering::Relaxed) {
            1
        } else {
            crate::server_copy::CHUNKS_PER_REQUEST
        }
    }

    pub fn range_bytes(&self) -> u64 {
        let limit = self.range_limit.load(Ordering::Relaxed);
        if limit == 0 {
            crate::server_copy::CHUNK
        } else {
            limit
        }
    }

    pub fn reduce_range(&self, rejected: u64) -> bool {
        if rejected <= 4096 {
            return false;
        }
        let smaller = (rejected / 2).max(4096);
        // Concurrent refusals of an older, larger request cannot raise the current limit.
        let _ = self
            .range_limit
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |old| {
                (old == 0 || smaller < old).then_some(smaller)
            });
        true
    }

    /// The task's server refused a request of several ranges: from now on
    /// it is asked for one at a time.
    pub fn ask_servers_for_one_range(&self) {
        self.one_range.store(true, Ordering::Relaxed);
    }
}

/// How a wait for a drive ended.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DriveWait {
    /// The drive answers again, and is the one that left as far as it says.
    Back,
    /// The task was cancelled meanwhile.
    Cancelled,
    /// Another drive answers under the name: a different stick in the same
    /// socket. Nothing may be written to it.
    Another,
}

/// How often a drive that dropped out is looked for.
const DRIVE_POLL: Duration = Duration::from_secs(2);

/// How often a thread held by a pause looks whether its task was cancelled.
const CANCEL_POLL: Duration = Duration::from_millis(50);

impl Task {
    pub fn review_at(&self, gate: crate::review::Gate) {
        self.review
            .set(gate)
            .unwrap_or_else(|_| panic!("duplicate review gate"));
    }

    /// Notify other processes before the coordinator can offer another file.
    /// Repeated worker errors on this task create a single review generation.
    pub fn freeze(&self, failure: &crate::reliability::Failure) {
        self.stop();
        self.incident.get_or_init(|| {
            let mut error = failure.clone();
            if let Some(gate) = self.review.get() {
                if let Err(e) = gate.hold() {
                    error
                        .message
                        .push_str(&format!(" (could not save the local hold: {e})"));
                    log::error!("{}", error.message);
                }
            }
            error
        });
    }

    /// Nonblocking status for the IPC deadline. No drive or marker probes.
    pub fn incident(&self) -> Option<&crate::reliability::Failure> {
        self.incident.get()
    }

    pub fn review_failure(&self) -> Option<crate::reliability::Failure> {
        if let Some(error) = self.incident.get() {
            return Some(error.clone());
        }
        self.review.get()?.check().err()
    }

    /// Permission is specific to a single transfer item, never inherited from a
    /// parent folder, another output path, another pass or a saved checkpoint.
    pub fn allow_stream_loss(&self, pairs: impl Iterator<Item = (PathBuf, PathBuf)>) {
        let mut choices = HashMap::<PathBuf, HashMap<PathBuf, AtomicBool>>::new();
        for (source, destination) in pairs {
            choices
                .entry(source)
                .or_default()
                .insert(destination, AtomicBool::new(false));
        }
        if !choices.is_empty() {
            let _ = self.stream_choices.set(choices);
        }
    }

    fn stream_choice(&self, source: &Path, destination: &Path) -> Option<&AtomicBool> {
        self.stream_choices.get()?.get(source)?.get(destination)
    }

    /// The caller has verified that the destination cannot store the metadata.
    pub fn record_stream_loss(&self, source: &Path, destination: &Path) -> bool {
        let Some(flag) = self.stream_choice(source, destination) else {
            return false;
        };
        flag.store(true, Ordering::Relaxed);
        true
    }

    /// A new attempt may have a different outcome from a previous failed one.
    pub fn streams_preserved(&self, source: &Path, destination: &Path) {
        if let Some(flag) = self.stream_choice(source, destination) {
            flag.store(false, Ordering::Relaxed);
        }
    }

    pub fn streams_omitted(&self, source: &Path, destination: &Path) -> bool {
        self.stream_choice(source, destination)
            .is_some_and(|flag| flag.load(Ordering::Relaxed))
    }

    /// Says what the destination's file system is, once, when the task
    /// starts. A name without a limit changes nothing.
    pub fn destination_is_on(&self, file_system: &str) {
        self.limit_file_size(file_system, max_file_size_on(file_system));
    }

    /// As [`Self::destination_is_on`], with the limit given: for a test.
    pub fn limit_file_size(&self, file_system: &str, limit: Option<u64>) {
        if let Some(limit) = limit {
            let _ = self.file_system.set(file_system.trim().to_string());
            self.max_file_size.store(limit, Ordering::Relaxed);
        }
    }

    /// Gives the task a bin of its own, in place of the process's: for a
    /// test. Only the first call counts.
    pub fn recycle_into(&self, recycler: Arc<dyn Recycler>) {
        let _ = self.recycler.set(recycler);
    }

    /// The bin for the file a Replace finds at `path`, when replaced files
    /// are recycled (`wanted`, the task's setting) and the volume has one.
    pub fn bin_for(&self, path: &Path, wanted: bool) -> Option<&dyn Recycler> {
        if !wanted {
            return None;
        }
        let Some(recycler) = self.recycler.get() else {
            return replacement_bin(path, wanted);
        };
        recycler.takes(path).then_some(recycler.as_ref())
    }

    /// The user cancelled the task. A large file that stops is otherwise
    /// kept to be continued ([`crate::resume`]); a cancelled one is deleted,
    /// as every file of a cancelled task is. Nothing changes when the task
    /// is being stopped ([`Self::stop`]).
    pub fn cancel_by_user(&self) {
        if !self.stopping.load(Ordering::Relaxed) {
            self.discards.store(true, Ordering::Relaxed);
        }
    }

    /// SumaFile is closing: the task's work ends through the flag that
    /// cancels it, and its files that can be continued are kept.
    pub fn stop(&self) {
        self.stopping.store(true, Ordering::Relaxed);
    }

    /// Whether the task is being stopped ([`Self::stop`]): what ends it now
    /// is SumaFile closing, not the user giving the transfer up.
    pub fn stopped(&self) -> bool {
        self.stopping.load(Ordering::Relaxed)
    }

    /// Whether a file of the task that ends now deletes what it has
    /// written instead of keeping it to be continued.
    pub fn discards(&self) -> bool {
        self.discards.load(Ordering::Relaxed) && self.incident.get().is_none()
    }

    /// Pauses the task: its threads stop at their next pause point, each
    /// with the file it is copying open. True when the task was running.
    pub fn pause(&self) -> bool {
        !self.paused.swap(true, Ordering::SeqCst)
    }

    /// Lets a paused task go on. True when it was paused.
    pub fn resume(&self) -> bool {
        let was_paused = {
            // Under the gate, so that no thread decides to wait between the
            // change and the wake-up.
            let _gate = self.gate.lock().unwrap_or_else(PoisonError::into_inner);
            self.paused.swap(false, Ordering::SeqCst)
        };
        self.resumed.notify_all();
        was_paused
    }

    pub fn is_paused(&self) -> bool {
        self.paused.load(Ordering::Relaxed)
    }

    /// A pause point: returns at once while the task runs, and holds the
    /// calling thread while it is paused. `cancel` ends the wait, so that a
    /// paused task can be cancelled; the caller's own loop then finds the
    /// cancellation.
    pub fn wait_while_paused(&self, cancel: &AtomicBool) {
        self.wait_while_paused_until(&|| cancel.load(Ordering::Relaxed));
    }

    /// [`Self::wait_while_paused`] for a thread with more than the user's
    /// Cancel to end its wait: `ended` also says when the thread's own pass
    /// is over. A pass that is stopped while the task is paused (a write
    /// under way met a full drive) would otherwise wait for Resume.
    pub fn wait_while_paused_until(&self, ended: &dyn Fn() -> bool) {
        if !self.is_paused() {
            return;
        }
        let mut gate = self.gate.lock().unwrap_or_else(PoisonError::into_inner);
        while self.paused.load(Ordering::SeqCst) && !ended() {
            gate = self
                .resumed
                .wait_timeout(gate, CANCEL_POLL)
                .unwrap_or_else(PoisonError::into_inner)
                .0;
        }
    }

    /// Says what the drive at `root` is, while it can be reached, so that a
    /// drive that comes back can be told from another. Only the first word
    /// on a drive counts: what it was when the task started.
    pub fn knows_drive(&self, root: &Path, identity: Option<String>) {
        self.drives
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .entry(root.to_path_buf())
            .or_insert(identity);
    }

    pub fn watch_removable(&self, roots: Vec<PathBuf>) {
        let _ = self.removable.set(roots);
    }

    pub fn removable(&self) -> &[PathBuf] {
        self.removable.get().map(Vec::as_slice).unwrap_or_default()
    }

    /// Whether the drive that answers at `root` now, and says it is `now`,
    /// is another than the one the task was told of when it started: a
    /// different stick in the same socket. A drive that does not say what it
    /// is, and one the task was never told of, are taken for the same.
    ///
    /// The first drive found to be another is remembered
    /// ([`Self::changed_drive`]): nothing more is begun on it.
    pub fn is_another_drive(&self, root: &Path, now: &Option<String>) -> bool {
        let known = self
            .drives
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(root)
            .cloned()
            .flatten();
        match (known, now) {
            (Some(known), Some(now)) if known != *now => {
                let _ = self.changed.set(root.to_path_buf());
                true
            }
            _ => false,
        }
    }

    /// Whether it is time to look at the task's drives as it goes: true at
    /// most once in the time between two looks for a lost drive, and never
    /// for a task that knows no drive.
    ///
    /// A file that fails has its drives looked at there and then. This is
    /// for the swap that fails nothing: one stick out and another in between
    /// two files.
    pub fn drive_look_is_due(&self) -> bool {
        if self
            .drives
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .values()
            .all(Option::is_none)
        {
            return false;
        }
        let every = self.drive_poll_interval();
        let mut looked = self.looked.lock().unwrap_or_else(PoisonError::into_inner);
        if looked.is_some_and(|at| at.elapsed() < every) {
            return false;
        }
        *looked = Some(Instant::now());
        true
    }

    fn drive_poll_interval(&self) -> Duration {
        match self.drive_poll.load(Ordering::Relaxed) {
            0 => DRIVE_POLL,
            millis => Duration::from_millis(millis),
        }
    }

    pub fn server_copy_route(&self, from: PathBuf, to: PathBuf) -> Arc<ServerCopyRoute> {
        let mut routes = self
            .copy_routes
            .lock()
            .unwrap_or_else(PoisonError::into_inner);
        let pair = (from, to);
        if routes.len() >= 128 && !routes.contains_key(&pair) {
            let route = Arc::new(ServerCopyRoute::default());
            route.refuse_server_copy();
            return route;
        }
        routes.entry(pair).or_default().clone()
    }

    /// The file server the drive at `root` is on, asked of `find` the first
    /// time and remembered for the task: for a mapped letter the answer
    /// takes a call to Windows.
    pub fn server_of(&self, root: &Path, find: impl FnOnce() -> Option<String>) -> Option<String> {
        if let Some(known) = self
            .servers
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(root)
        {
            return known.clone();
        }
        let found = find();
        self.servers
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .entry(root.to_path_buf())
            .or_insert(found)
            .clone()
    }

    /// The drive the task waits for, while one of its threads does.
    pub fn waiting_for(&self) -> Option<PathBuf> {
        self.awaited
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .first()
            .cloned()
    }

    /// The drive that came back as another one, when one did.
    pub fn changed_drive(&self) -> Option<PathBuf> {
        self.changed.get().cloned()
    }

    /// Sets how often a drive that is away is looked for: for a test.
    pub fn poll_drives_every(&self, interval: Duration) {
        let millis = u64::try_from(interval.as_millis()).unwrap_or(u64::MAX);
        self.drive_poll.store(millis.max(1), Ordering::Relaxed);
    }

    /// Holds the calling thread until the drive at `root`, which dropped
    /// out, answers again; there is no limit to the wait but `cancel`.
    ///
    /// `ask` looks at a drive: `None` while nothing answers under its root,
    /// and otherwise what the drive says it is (`None` inside when it does
    /// not say). A drive that says it is another than the one the task knew
    /// ends the wait as [`DriveWait::Another`].
    pub fn wait_for_drive(
        &self,
        root: &Path,
        cancel: &AtomicBool,
        ask: &dyn Fn(&Path) -> Option<Option<String>>,
    ) -> DriveWait {
        /// Takes the thread's entry out again, however the wait ends.
        struct Awaited<'a>(&'a Task, &'a Path);
        impl Drop for Awaited<'_> {
            fn drop(&mut self) {
                let mut awaited = self
                    .0
                    .awaited
                    .lock()
                    .unwrap_or_else(PoisonError::into_inner);
                if let Some(index) = awaited.iter().position(|root| root == self.1) {
                    awaited.remove(index);
                }
            }
        }
        self.awaited
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .push(root.to_path_buf());
        let _awaited = Awaited(self, root);

        let poll = self.drive_poll_interval();
        loop {
            if cancel.load(Ordering::Relaxed) {
                return DriveWait::Cancelled;
            }
            if let Some(now) = ask(root) {
                return if self.is_another_drive(root, &now) {
                    DriveWait::Another
                } else {
                    DriveWait::Back
                };
            }
            // In short steps, so that Cancel is not kept waiting.
            let mut waited = Duration::ZERO;
            while waited < poll && !cancel.load(Ordering::Relaxed) {
                let step = CANCEL_POLL.min(poll - waited);
                std::thread::sleep(step);
                waited += step;
            }
        }
    }

    /// True the first time it is asked of a task, when a copy was verified
    /// through the Windows cache because its drive lets no read bypass it.
    /// The log says so once for a task, not for each of its files.
    pub fn first_read_back_through_cache(&self) -> bool {
        !self
            .told_read_back_through_cache
            .swap(true, Ordering::Relaxed)
    }

    /// For a file of `length` bytes the destination cannot hold: the file
    /// system's name and its limit.
    pub fn too_large(&self, length: u64) -> Option<(&str, u64)> {
        let limit = self.max_file_size.load(Ordering::Relaxed);
        (limit > 0 && length > limit)
            .then(|| (self.file_system.get().map_or("", String::as_str), limit))
    }
}

static RUNNING: Mutex<Option<HashMap<String, Arc<Task>>>> = Mutex::new(None);

/// A task with no pass behind it: one a test builds a context for by hand.
/// Nothing ever limits or pauses it.
pub fn detached() -> &'static Task {
    static DETACHED: OnceLock<Task> = OnceLock::new();
    DETACHED.get_or_init(Task::default)
}

/// A task for as long as its pass runs. Dropping it takes the task away.
pub struct Running {
    id: String,
    task: Arc<Task>,
}

impl std::ops::Deref for Running {
    type Target = Task;

    fn deref(&self) -> &Task {
        &self.task
    }
}

impl Drop for Running {
    fn drop(&mut self) {
        let mut running = RUNNING.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(tasks) = running.as_mut() {
            // A later pass of the same task may have taken the ID over.
            if tasks
                .get(&self.id)
                .is_some_and(|task| Arc::ptr_eq(task, &self.task))
            {
                tasks.remove(&self.id);
            }
        }
    }
}

/// Registers the task of the pass that starts now under `id`.
pub fn begin(id: &str) -> Running {
    let task = Arc::new(Task::default());
    RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .get_or_insert_with(HashMap::new)
        .insert(id.to_string(), task.clone());
    Running {
        id: id.to_string(),
        task,
    }
}

/// The running task with this ID, when there is one.
pub fn find(id: &str) -> Option<Arc<Task>> {
    RUNNING
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .as_ref()
        .and_then(|tasks| tasks.get(id).cloned())
}

/// Pauses the running task with this ID. False when there is none: the
/// pass has not begun, or has ended.
pub fn pause(id: &str) -> bool {
    find(id).map(|task| task.pause()).is_some()
}

/// Lets the running task with this ID go on. False when there is none.
pub fn resume(id: &str) -> bool {
    find(id).map(|task| task.resume()).is_some()
}

thread_local! {
    /// The task this thread copies for, and the flag that cancels its work.
    static WORKING_FOR: std::cell::Cell<Option<(*const Task, *const AtomicBool)>> =
        const { std::cell::Cell::new(None) };
}

/// Runs `work` as work for `task`: every [`pause_point`] the thread passes
/// meanwhile is one of that task's.
pub fn working_for<T>(task: &Task, cancel: &AtomicBool, work: impl FnOnce() -> T) -> T {
    /// Puts back what the thread worked for before, also when `work` panics.
    struct Before(Option<(*const Task, *const AtomicBool)>);
    impl Drop for Before {
        fn drop(&mut self) {
            WORKING_FOR.with(|current| current.set(self.0));
        }
    }
    let _before = Before(WORKING_FOR.with(|current| {
        current.replace(Some((std::ptr::from_ref(task), std::ptr::from_ref(cancel))))
    }));
    work()
}

/// Holds the thread while the task it works for is paused; see
/// [`Task::wait_while_paused`]. A thread that works for no task goes on.
///
/// For the loops of this crate that read a whole file (a verification) and
/// are handed no task.
pub fn pause_point() {
    if let Some((task, cancel)) = WORKING_FOR.with(std::cell::Cell::get) {
        // SAFETY: the two were borrowed by `working_for`, which is still on
        // this thread's stack: it takes them out again before it returns.
        let (task, cancel) = unsafe { (&*task, &*cancel) };
        task.wait_while_paused(cancel);
    }
}

/// Whether the task this thread works for was cancelled; false for a thread
/// that works for none. For a long read that is nobody's copy loop: a
/// comparison of two files.
pub fn cancelled() -> bool {
    WORKING_FOR
        .with(std::cell::Cell::get)
        .is_some_and(|(_, cancel)| {
            // SAFETY: as in `pause_point`.
            unsafe { &*cancel }.load(Ordering::Relaxed)
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A route asked again after it refused starts from the usual request:
    /// what made it refuse may have had nothing to do with the request's
    /// size, and a server with lower limits is found out again in a few
    /// requests. A refusal used to leave it at 4 KiB requests for good.
    #[test]
    fn a_refused_route_is_asked_again_with_the_usual_request() {
        use crate::server_copy::{CHUNK, CHUNKS_PER_REQUEST};
        let route = ServerCopyRoute::default();
        route.ask_servers_for_one_range();
        route.reduce_range(CHUNK);
        route.reduce_range(8192);
        assert_eq!(route.range_bytes(), 4096);
        assert_eq!(route.server_copy_ranges(), 1);

        route.refuse_server_copy();

        assert!(route.server_copy_refused());
        assert_eq!(route.server_copy_ranges(), CHUNKS_PER_REQUEST);
        assert_eq!(route.range_bytes(), CHUNK);
    }

    #[test]
    fn only_the_fat_family_has_a_limit_a_file_can_meet() {
        for name in ["FAT32", "fat32", " FAT ", "FAT16", "FAT12"] {
            assert_eq!(
                max_file_size_on(name),
                Some(4 * 1024 * 1024 * 1024 - 1),
                "{name}"
            );
        }
        for name in ["NTFS", "exFAT", "ReFS", "UDF", "", "FAT64", "CSC-CACHE"] {
            assert_eq!(max_file_size_on(name), None, "{name}");
        }
    }

    /// A stop keeps what can be continued, and a cancel by the user deletes
    /// it. A task that is being stopped is cancelled through the same flag,
    /// and stays a stopped one.
    #[test]
    fn a_cancelled_task_discards_and_a_stopped_one_keeps() {
        let task = Task::default();
        assert!(!task.discards());
        task.cancel_by_user();
        assert!(task.discards());

        let closing = Task::default();
        closing.stop();
        closing.cancel_by_user();
        assert!(!closing.discards());
    }

    #[test]
    fn a_task_knows_which_files_its_destination_cannot_hold() {
        let task = Task::default();
        assert_eq!(task.too_large(u64::MAX), None, "nothing is known yet");

        task.destination_is_on("NTFS");
        assert_eq!(task.too_large(u64::MAX), None);

        task.destination_is_on("FAT32");
        let limit = u32::MAX as u64;
        assert_eq!(
            task.too_large(limit),
            None,
            "a file of exactly the limit fits"
        );
        assert_eq!(task.too_large(limit + 1), Some(("FAT32", limit)));
        assert_eq!(detached().too_large(u64::MAX), None);
    }

    /// What would be said of every file of a task is said of its first.
    #[test]
    fn a_task_says_once_that_its_copies_are_verified_through_the_cache() {
        let task = Task::default();
        assert!(task.first_read_back_through_cache());
        assert!(!task.first_read_back_through_cache());
        assert!(!task.first_read_back_through_cache());
        assert!(
            Task::default().first_read_back_through_cache(),
            "another task says it for itself"
        );
    }

    fn flag() -> std::sync::atomic::AtomicBool {
        std::sync::atomic::AtomicBool::new(false)
    }

    #[test]
    fn a_task_that_is_not_paused_holds_nobody() {
        let task = Task::default();
        assert!(!task.is_paused());
        task.wait_while_paused(&flag());
        assert!(!task.resume(), "there was nothing to resume");
    }

    #[test]
    fn a_paused_task_holds_whoever_asks_until_it_is_resumed() {
        let task = Arc::new(Task::default());
        assert!(task.pause(), "it was running");
        assert!(!task.pause(), "a second pause changes nothing");
        assert!(task.is_paused());

        let waiter = {
            let task = task.clone();
            std::thread::spawn(move || task.wait_while_paused(&flag()))
        };
        std::thread::sleep(std::time::Duration::from_millis(150));
        assert!(!waiter.is_finished(), "a paused task let its thread go on");

        assert!(task.resume());
        waiter.join().unwrap();
        assert!(!task.is_paused());
    }

    /// A paused task can be cancelled: whoever waits is let go, and finds
    /// the cancellation in its own loop.
    #[test]
    fn a_wait_ends_when_the_task_is_cancelled() {
        let task = Arc::new(Task::default());
        task.pause();
        let cancel = Arc::new(flag());
        let waiter = {
            let (task, cancel) = (task.clone(), cancel.clone());
            std::thread::spawn(move || task.wait_while_paused(&cancel))
        };
        std::thread::sleep(std::time::Duration::from_millis(100));
        assert!(!waiter.is_finished());

        cancel.store(true, Ordering::Relaxed);
        waiter.join().unwrap();
        assert!(task.is_paused(), "cancelling does not resume the task");
    }

    #[test]
    fn a_task_is_paused_and_resumed_by_its_id() {
        let id = format!("task-test-{}", crate::ids::generate_transfer_operation_id());
        assert!(!pause(&id), "no task has this ID yet");
        assert!(!resume(&id));

        let running = begin(&id);
        assert!(pause(&id));
        assert!(running.is_paused());
        assert!(pause(&id), "the task is there, paused already");
        assert!(resume(&id));
        assert!(!running.is_paused());

        drop(running);
        assert!(!pause(&id), "the pass ended");
    }

    /// Code that reads a file for a task, deep in this crate, has no task in
    /// its hands: it asks for the one its thread works for.
    #[test]
    fn a_thread_waits_at_a_pause_point_for_the_task_it_works_for() {
        pause_point(); // works for no task: goes on

        let task = Arc::new(Task::default());
        task.pause();
        let cancel = flag();
        let waiter = {
            let task = task.clone();
            std::thread::spawn(move || {
                let cancel = flag();
                working_for(&task, &cancel, pause_point);
                pause_point(); // the work is done: no task any more
            })
        };
        std::thread::sleep(std::time::Duration::from_millis(150));
        assert!(!waiter.is_finished());
        // Another thread, working for the same task and cancelled, goes on.
        cancel.store(true, Ordering::Relaxed);
        working_for(&task, &cancel, pause_point);

        task.resume();
        waiter.join().unwrap();
    }

    /// What a test's drive says when it is asked: nothing while it is
    /// unplugged, and then the name it was given.
    struct Socket(Mutex<Option<Option<String>>>);

    impl Socket {
        fn empty() -> Arc<Self> {
            Arc::new(Self(Mutex::new(None)))
        }

        fn plug(&self, identity: Option<&str>) {
            *self.0.lock().unwrap() = Some(identity.map(str::to_string));
        }

        fn ask(&self) -> Option<Option<String>> {
            self.0.lock().unwrap().clone()
        }
    }

    fn fast() -> Arc<Task> {
        let task = Arc::new(Task::default());
        task.poll_drives_every(Duration::from_millis(10));
        task
    }

    /// A drive is another one when it says something else than the task was
    /// told when it started. One that does not say, or one the task was
    /// never told about, is taken for the same. The first drive found to be
    /// another is remembered.
    #[test]
    fn a_drive_is_another_when_it_says_it_is() {
        let task = fast();
        let (stick, share, silent) = (Path::new("E:\\"), Path::new("Z:\\"), Path::new("F:\\"));
        task.knows_drive(stick, Some("stick".into()));
        task.knows_drive(silent, None);

        assert!(!task.is_another_drive(stick, &Some("stick".into())));
        assert!(!task.is_another_drive(stick, &None));
        assert!(!task.is_another_drive(silent, &Some("anything".into())));
        assert!(!task.is_another_drive(share, &Some("never told".into())));
        assert_eq!(task.changed_drive(), None);

        assert!(task.is_another_drive(stick, &Some("other".into())));
        assert_eq!(task.changed_drive().as_deref(), Some(stick));
    }

    /// The drives of a task are looked at as it goes, no more often than a
    /// lost drive is looked for, and not at all while it knows none.
    #[test]
    fn a_look_at_the_drives_is_due_once_in_a_while() {
        let unknown = fast();
        assert!(!unknown.drive_look_is_due(), "the task knows no drive");

        let task = fast();
        task.knows_drive(Path::new("E:\\"), Some("stick".into()));
        assert!(task.drive_look_is_due());
        assert!(!task.drive_look_is_due(), "it was looked at a moment ago");
        std::thread::sleep(Duration::from_millis(30));
        assert!(task.drive_look_is_due());
    }

    /// What a task learns of its file server it keeps for its other files:
    /// that the server does not copy, that it takes one range a request,
    /// and which server a drive is on.
    #[test]
    fn a_share_can_be_probed_again_when_its_refusal_expires() {
        let route = super::ServerCopyRoute::default();
        route.refuse_server_copy();
        let deadline = route
            .refused_until
            .load(std::sync::atomic::Ordering::Relaxed);
        assert!(route.refused_at(deadline - 1));
        assert!(!route.refused_at(deadline));
    }

    #[test]
    fn a_task_remembers_what_its_server_said() {
        let task = fast();
        let route = task.server_copy_route("source".into(), "first".into());
        assert!(!route.server_copy_refused());
        assert_eq!(
            route.server_copy_ranges(),
            crate::server_copy::CHUNKS_PER_REQUEST
        );

        route.ask_servers_for_one_range();
        assert_eq!(route.server_copy_ranges(), 1);
        route.refuse_server_copy();
        assert!(route.server_copy_refused());

        assert!(!task
            .server_copy_route("source".into(), "second".into())
            .server_copy_refused());
        assert!(task
            .server_copy_route("source".into(), "first".into())
            .server_copy_refused());

        let asked = std::cell::Cell::new(0);
        let find = |server: Option<&str>| {
            asked.set(asked.get() + 1);
            server.map(str::to_string)
        };
        let (z, c) = (Path::new("Z:\\"), Path::new("C:\\"));
        assert_eq!(
            task.server_of(z, || find(Some("nas"))).as_deref(),
            Some("nas")
        );
        assert_eq!(
            task.server_of(z, || find(Some("other"))).as_deref(),
            Some("nas")
        );
        assert_eq!(task.server_of(c, || find(None)), None);
        assert_eq!(
            task.server_of(c, || find(Some("nas"))),
            None,
            "a drive of this PC stays one"
        );
        assert_eq!(asked.get(), 2);
    }

    /// A thread that waits because the task is paused is let go when its
    /// own pass has ended, not only when the user cancels: a pass that is
    /// stopped while paused must not wait for Resume.
    #[test]
    fn a_paused_wait_ends_when_the_pass_ends() {
        let task = fast();
        task.pause();
        let ended = Arc::new(AtomicBool::new(false));
        let waiter = {
            let (task, ended) = (task.clone(), ended.clone());
            std::thread::spawn(move || {
                task.wait_while_paused_until(&|| ended.load(Ordering::Relaxed));
            })
        };
        std::thread::sleep(Duration::from_millis(120));
        assert!(!waiter.is_finished(), "the task is paused");

        ended.store(true, Ordering::Relaxed);
        waiter.join().unwrap();
        assert!(task.is_paused(), "nobody resumed it");
    }

    /// A drive that dropped out is waited for: whoever needs it is held
    /// until it answers again, and the task says which drive it waits for.
    #[test]
    fn a_task_waits_for_a_drive_until_it_is_back() {
        let task = fast();
        let root = Path::new("E:\\");
        task.knows_drive(root, Some("stick".into()));
        let socket = Socket::empty();
        assert_eq!(task.waiting_for(), None);

        let waiter = {
            let (task, socket) = (task.clone(), socket.clone());
            std::thread::spawn(move || task.wait_for_drive(root, &flag(), &|_| socket.ask()))
        };
        std::thread::sleep(Duration::from_millis(120));
        assert!(!waiter.is_finished(), "the drive is still away");
        assert_eq!(task.waiting_for().as_deref(), Some(root));

        socket.plug(Some("stick"));
        assert_eq!(waiter.join().unwrap(), DriveWait::Back);
        assert_eq!(task.waiting_for(), None);
        assert_eq!(task.changed_drive(), None);
    }

    /// Another stick under the same letter is not the drive the task was
    /// writing to. The wait ends, and the task remembers: nothing more is
    /// begun on that drive.
    #[test]
    fn a_drive_that_comes_back_as_another_ends_the_wait_for_good() {
        let task = fast();
        let root = Path::new("E:\\");
        task.knows_drive(root, Some("stick".into()));
        // Told once: what the drive was when the task started is what counts.
        task.knows_drive(root, Some("later".into()));
        let socket = Socket::empty();
        socket.plug(Some("another stick"));

        assert_eq!(
            task.wait_for_drive(root, &flag(), &|_| socket.ask()),
            DriveWait::Another
        );
        assert_eq!(task.changed_drive().as_deref(), Some(root));
        assert_eq!(task.waiting_for(), None);
    }

    /// A drive that does not say what it is, or that the task never asked,
    /// is taken for the one that left.
    #[test]
    fn a_drive_that_cannot_be_told_apart_is_taken_back() {
        let task = fast();
        let socket = Socket::empty();
        socket.plug(None);
        task.knows_drive(Path::new("E:\\"), Some("stick".into()));
        assert_eq!(
            task.wait_for_drive(Path::new("E:\\"), &flag(), &|_| socket.ask()),
            DriveWait::Back
        );

        socket.plug(Some("whatever"));
        assert_eq!(
            task.wait_for_drive(Path::new("F:\\"), &flag(), &|_| socket.ask()),
            DriveWait::Back,
            "the task was never told what F: was"
        );
        assert_eq!(task.changed_drive(), None);
    }

    #[test]
    fn cancel_ends_the_wait_for_a_drive() {
        let task = fast();
        let cancel = Arc::new(flag());
        let waiter = {
            let (task, cancel) = (task.clone(), cancel.clone());
            std::thread::spawn(move || task.wait_for_drive(Path::new("E:\\"), &cancel, &|_| None))
        };
        std::thread::sleep(Duration::from_millis(80));
        assert!(!waiter.is_finished());

        cancel.store(true, Ordering::Relaxed);
        assert_eq!(waiter.join().unwrap(), DriveWait::Cancelled);
        assert_eq!(task.waiting_for(), None);
    }

    /// Several files can wait for the same drive, and for different ones.
    /// The task says it waits until the last of them goes on.
    #[test]
    fn the_task_waits_until_its_last_thread_goes_on() {
        let task = fast();
        let (first, second) = (Socket::empty(), Socket::empty());
        let wait = |root: &'static str, socket: &Arc<Socket>| {
            let (task, socket) = (task.clone(), socket.clone());
            std::thread::spawn(move || {
                task.wait_for_drive(Path::new(root), &flag(), &|_| socket.ask())
            })
        };
        let (on_e, on_f) = (wait("E:\\", &first), wait("F:\\", &second));
        std::thread::sleep(Duration::from_millis(80));
        assert!(task.waiting_for().is_some());

        first.plug(None);
        on_e.join().unwrap();
        assert_eq!(task.waiting_for().as_deref(), Some(Path::new("F:\\")));
        second.plug(None);
        on_f.join().unwrap();
        assert_eq!(task.waiting_for(), None);
    }

    #[test]
    fn a_task_is_found_by_its_id_while_its_pass_runs() {
        let id = format!("task-test-{}", crate::ids::generate_transfer_operation_id());
        assert!(find(&id).is_none());
        let first = begin(&id);
        first.destination_is_on("FAT32");
        assert!(find(&id).unwrap().too_large(u64::MAX).is_some());

        // A later pass under the same ID takes it over; the earlier pass
        // ending does not take the later one's task away.
        let second = begin(&id);
        drop(first);
        assert!(find(&id).unwrap().too_large(u64::MAX).is_none());
        drop(second);
        assert!(find(&id).is_none());
    }
}
