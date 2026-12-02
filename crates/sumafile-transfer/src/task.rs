//! What the threads of one running task share, found by the task's ID.
//!
//! A task's files are copied on many threads, and a request from the app
//! (pause it, resume it) arrives on another. They meet here: the pass
//! registers its task under its ID when it starts and takes it away when it
//! ends, as the task's list of folders is (`open_list`).

use std::collections::HashMap;
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, PoisonError};
use std::time::Duration;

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
}

/// How often a thread held by a pause looks whether its task was cancelled.
const CANCEL_POLL: Duration = Duration::from_millis(50);

impl Task {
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
        let recycler = self.recycler.get().or_else(|| RECYCLER.get())?;
        recycler.takes(path).then_some(recycler.as_ref())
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
        if !self.is_paused() {
            return;
        }
        let mut gate = self.gate.lock().unwrap_or_else(PoisonError::into_inner);
        while self.paused.load(Ordering::SeqCst) && !cancel.load(Ordering::Relaxed) {
            gate = self
                .resumed
                .wait_timeout(gate, CANCEL_POLL)
                .unwrap_or_else(PoisonError::into_inner)
                .0;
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

#[cfg(test)]
mod tests {
    use super::*;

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
