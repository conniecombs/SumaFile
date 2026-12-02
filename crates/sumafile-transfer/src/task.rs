//! What the threads of one running task share, found by the task's ID.
//!
//! A task's files are copied on many threads, and a request from the app
//! (pause it, resume it) arrives on another. They meet here: the pass
//! registers its task under its ID when it starts and takes it away when it
//! ends, as the task's list of folders is (`open_list`).

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock, PoisonError};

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
}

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
