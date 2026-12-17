//! Counts the file-system operations a transfer makes, for the tests and the
//! benchmark.
//!
//! Each call site names the kind of operation and the path it is made on. A
//! [`Counter`] counts the operations on paths under its folder, whatever
//! thread makes them, so tests that run at the same time in folders of their
//! own count only their own. Without the `test-support` feature (the app's
//! build) [`record`] is empty and no counter exists.
//!
//! On Windows the kinds cost these calls: a `Stat` is an open, a query and a
//! close; an `Open` is an open and later a close; each other kind is one call.

use std::path::Path;

/// One kind of file-system operation.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum Op {
    /// Facts or existence asked of a path: the file is opened, asked and
    /// closed again.
    Stat,
    /// A handle opened or created; it is closed later.
    Open,
    /// Facts read through an open handle: size, times, file ID, attributes.
    Query,
    Read,
    Write,
    /// Data forced to the disk.
    Flush,
    /// Times, attributes, length or allocation set through a handle.
    Set,
    Rename,
    Delete,
    /// A byte-range lock taken on an open handle.
    Lock,
    /// A folder created.
    CreateDir,
    /// A folder listed.
    List,
}

impl Op {
    pub const ALL: [Op; 12] = [
        Op::Stat,
        Op::Open,
        Op::Query,
        Op::Read,
        Op::Write,
        Op::Flush,
        Op::Set,
        Op::Rename,
        Op::Delete,
        Op::Lock,
        Op::CreateDir,
        Op::List,
    ];

    #[cfg(any(test, feature = "test-support"))]
    fn index(self) -> usize {
        self as usize
    }

    /// The Windows calls one operation of this kind costs.
    pub fn windows_calls(self) -> u64 {
        match self {
            Op::Stat => 3,
            Op::Open => 2,
            _ => 1,
        }
    }
}

/// Counts `op`, made on `path`, for every counter whose folder holds `path`.
#[cfg(any(test, feature = "test-support"))]
pub fn record(op: Op, path: &Path) {
    counting::record(op, path);
}

/// Counts nothing: the app's build has no counters.
#[cfg(not(any(test, feature = "test-support")))]
#[inline(always)]
pub fn record(_op: Op, _path: &Path) {}

#[cfg(any(test, feature = "test-support"))]
pub use counting::{Counter, Counts};

/// Marks the place just before a call that changes the file system: a file
/// or folder created, written, flushed, set (times, attributes, length),
/// renamed (`path` is the new name), deleted or locked. The crash tests stop
/// the process at one of these and check what recovery makes of the result;
/// see [`crash`].
#[cfg(any(test, feature = "test-support"))]
pub fn crash_point(op: Op, path: &Path) {
    crash::reached(op, path);
}

/// Does nothing: the app's build has no crash points.
#[cfg(not(any(test, feature = "test-support")))]
#[inline(always)]
pub fn crash_point(_op: Op, _path: &Path) {}

/// The crash points of the process, for the tests that end a transfer at one
/// of them.
///
/// Armed from the environment the first time a crash point is reached, or by
/// [`arm`]. Every crash point on a path under the root gets the next number,
/// from 1, and a line in the log. The one whose number was asked for ends the
/// process there and then, with no unwinding and no clean-up, as a kill or a
/// crash would.
#[cfg(any(test, feature = "test-support"))]
pub mod crash {
    use super::Op;
    use std::fs::{File, OpenOptions};
    use std::io::Write;
    use std::path::{Path, PathBuf};
    use std::sync::{Mutex, Once, PoisonError};

    /// The folder whose paths have crash points.
    pub const ROOT: &str = "SUMAFILE_CRASH_ROOT";
    /// The number of the crash point that ends the process. Without it, or
    /// with 0, the crash points are logged and none ends the process.
    pub const AT: &str = "SUMAFILE_CRASH_AT";
    /// The file the crash points are logged to.
    pub const LOG: &str = "SUMAFILE_CRASH_LOG";

    /// One crash point that was reached.
    #[derive(Clone, Debug, PartialEq, Eq)]
    pub struct Entry {
        pub number: u64,
        pub op: Op,
        pub path: PathBuf,
        /// For a flush: the length the file had, which is what the flush
        /// makes durable.
        pub length: Option<u64>,
    }

    struct Armed {
        root: PathBuf,
        at: Option<u64>,
        log: File,
        reached: u64,
        end: fn(u64),
    }

    static ARMED: Mutex<Option<Armed>> = Mutex::new(None);

    /// The crash points are one for the process: the tests of this crate
    /// that arm them take turns.
    #[cfg(test)]
    pub(crate) fn one_test_at_a_time() -> std::sync::MutexGuard<'static, ()> {
        static TURN: Mutex<()> = Mutex::new(());
        TURN.lock().unwrap_or_else(PoisonError::into_inner)
    }
    static FROM_ENVIRONMENT: Once = Once::new();

    fn armed() -> std::sync::MutexGuard<'static, Option<Armed>> {
        ARMED.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// Arms the crash points under `root`. `at`: the one that ends the
    /// process; `None` only logs.
    pub fn arm(root: &Path, at: Option<u64>, log: &Path) {
        arm_with(root, at, log, end_the_process);
    }

    pub(super) fn arm_with(root: &Path, at: Option<u64>, log: &Path, end: fn(u64)) {
        // What the environment says no longer counts.
        FROM_ENVIRONMENT.call_once(|| {});
        set(root, at, log, end);
    }

    fn set(root: &Path, at: Option<u64>, log: &Path, end: fn(u64)) {
        let log = OpenOptions::new().create(true).append(true).open(log).ok();
        *armed() = log.map(|log| Armed {
            root: root.to_path_buf(),
            at: at.filter(|number| *number > 0),
            log,
            reached: 0,
            end,
        });
    }

    /// No crash point is counted, logged or acted on from here.
    pub fn disarm() {
        FROM_ENVIRONMENT.call_once(|| {});
        *armed() = None;
    }

    fn arm_from_environment() {
        let (Some(root), Some(log)) = (std::env::var_os(ROOT), std::env::var_os(LOG)) else {
            return;
        };
        let at = std::env::var(AT)
            .ok()
            .and_then(|number| number.trim().parse::<u64>().ok());
        // Not `arm`: this runs inside the one-time call that `arm` makes too.
        set(Path::new(&root), at, Path::new(&log), end_the_process);
    }

    pub(super) fn reached(op: Op, path: &Path) {
        FROM_ENVIRONMENT.call_once(arm_from_environment);
        // Counting, logging and ending happen under one lock: "the Nth" is
        // one point whatever the threads do.
        let mut state = armed();
        let Some(armed) = state.as_mut() else {
            return;
        };
        if !path.starts_with(&armed.root) {
            return;
        }
        armed.reached += 1;
        let length = (op == Op::Flush)
            .then(|| std::fs::metadata(path).ok().map(|meta| meta.len()))
            .flatten();
        let length = length.map_or_else(|| "-".to_string(), |length| length.to_string());
        // One write for the line, straight to the file: nothing of it stays
        // in this process when the process ends.
        let line = format!("{}\t{op:?}\t{length}\t{}\n", armed.reached, path.display());
        let _ = armed.log.write_all(line.as_bytes());
        if armed.at == Some(armed.reached) {
            (armed.end)(armed.reached);
        }
    }

    /// Ends the process as a kill does: no unwinding, no destructors, no
    /// error-reporting dialog.
    fn end_the_process(_number: u64) {
        #[cfg(windows)]
        {
            use windows_sys::Win32::System::Threading::{GetCurrentProcess, TerminateProcess};
            // SAFETY: both calls take no pointers; the handle is the
            // process's own pseudo-handle.
            unsafe {
                TerminateProcess(GetCurrentProcess(), 0xC4A5);
            }
        }
        std::process::abort();
    }

    /// The crash points a log holds, in the order they were reached. A last
    /// line that was cut short is left out.
    pub fn read_log(path: &Path) -> std::io::Result<Vec<Entry>> {
        let text = match std::fs::read_to_string(path) {
            Ok(text) => text,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(error) => return Err(error),
        };
        Ok(text
            .split_inclusive('\n')
            .filter(|line| line.ends_with('\n'))
            .filter_map(|line| {
                let mut parts = line.trim_end_matches('\n').splitn(4, '\t');
                let number = parts.next()?.parse().ok()?;
                let name = parts.next()?;
                let op = *Op::ALL.iter().find(|op| format!("{op:?}") == name)?;
                let length = parts.next()?.parse().ok();
                let path = PathBuf::from(parts.next()?);
                Some(Entry {
                    number,
                    op,
                    path,
                    length,
                })
            })
            .collect())
    }
}

#[cfg(any(test, feature = "test-support"))]
mod counting {
    use super::Op;
    use std::path::{Path, PathBuf};
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::sync::{Arc, RwLock};

    struct Scope {
        root: PathBuf,
        counts: [AtomicU64; Op::ALL.len()],
    }

    static SCOPES: RwLock<Vec<Arc<Scope>>> = RwLock::new(Vec::new());

    pub(super) fn record(op: Op, path: &Path) {
        let Ok(scopes) = SCOPES.read() else {
            return;
        };
        for scope in scopes.iter() {
            if path.starts_with(&scope.root) {
                scope.counts[op.index()].fetch_add(1, Ordering::Relaxed);
            }
        }
    }

    /// Counts the operations on paths under one folder while it lives.
    pub struct Counter {
        scope: Arc<Scope>,
    }

    impl Counter {
        /// Starts counting the operations on `root` and on every path under it.
        pub fn under(root: &Path) -> Self {
            let scope = Arc::new(Scope {
                root: root.to_path_buf(),
                counts: Default::default(),
            });
            SCOPES
                .write()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .push(scope.clone());
            Self { scope }
        }

        /// What has been counted so far.
        pub fn counts(&self) -> Counts {
            Counts(Op::ALL.map(|op| self.scope.counts[op.index()].load(Ordering::Relaxed)))
        }

        /// Starts again from zero.
        pub fn reset(&self) {
            for count in &self.scope.counts {
                count.store(0, Ordering::Relaxed);
            }
        }
    }

    impl Drop for Counter {
        fn drop(&mut self) {
            SCOPES
                .write()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .retain(|scope| !Arc::ptr_eq(scope, &self.scope));
        }
    }

    /// Operations by kind.
    #[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
    pub struct Counts([u64; Op::ALL.len()]);

    impl Counts {
        pub fn get(&self, op: Op) -> u64 {
            self.0[op.index()]
        }

        /// All operations, of every kind.
        pub fn total(&self) -> u64 {
            self.0.iter().sum()
        }

        /// What the operations cost in Windows calls; see [`Op::windows_calls`].
        pub fn windows_calls(&self) -> u64 {
            Op::ALL
                .iter()
                .map(|op| self.get(*op) * op.windows_calls())
                .sum()
        }

        /// The counts of `self` and `other` together.
        pub fn add(&self, other: &Counts) -> Counts {
            Counts(Op::ALL.map(|op| self.get(op) + other.get(op)))
        }

        /// What `self` counted beyond `earlier`.
        pub fn since(&self, earlier: &Counts) -> Counts {
            Counts(Op::ALL.map(|op| self.get(op).saturating_sub(earlier.get(op))))
        }

        /// The kinds that were counted, with their counts, for a message.
        pub fn describe(&self) -> String {
            Op::ALL
                .iter()
                .filter(|op| self.get(**op) > 0)
                .map(|op| format!("{op:?} {}", self.get(*op)))
                .collect::<Vec<_>>()
                .join(", ")
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn folder(name: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "sumafile_ops_{name}_{}",
            crate::ids::generate_transfer_operation_id()
        ))
    }

    #[test]
    fn a_counter_counts_the_operations_under_its_folder_only() {
        let mine = folder("mine");
        let other = folder("other");
        let counter = Counter::under(&mine);

        record(Op::Stat, &mine.join("a.txt"));
        record(Op::Stat, &mine.join("sub").join("b.txt"));
        record(Op::Rename, &mine);
        record(Op::Stat, &other.join("a.txt"));

        let counts = counter.counts();
        assert_eq!(counts.get(Op::Stat), 2);
        assert_eq!(counts.get(Op::Rename), 1);
        assert_eq!(counts.total(), 3);
        assert_eq!(counts.describe(), "Stat 2, Rename 1");
    }

    #[test]
    fn a_name_that_only_begins_like_the_folder_is_not_under_it() {
        let mine = folder("prefix");
        let counter = Counter::under(&mine);
        let mut longer = mine.clone().into_os_string();
        longer.push("-not-mine");

        record(Op::Write, &PathBuf::from(longer).join("a.txt"));

        assert_eq!(counter.counts().total(), 0);
    }

    #[test]
    fn operations_on_other_threads_are_counted() {
        let mine = folder("threads");
        let counter = Counter::under(&mine);
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    for _ in 0..100 {
                        record(Op::Write, &mine.join("a.bin"));
                    }
                });
            }
        });
        assert_eq!(counter.counts().get(Op::Write), 400);
    }

    #[test]
    fn a_dropped_counter_counts_nothing_more_and_others_go_on() {
        let mine = folder("dropped");
        let first = Counter::under(&mine);
        let second = Counter::under(&mine);
        drop(first);

        record(Op::Flush, &mine.join("a.bin"));

        assert_eq!(second.counts().get(Op::Flush), 1);
    }

    #[test]
    fn counts_convert_to_windows_calls_and_subtract() {
        let mine = folder("calls");
        let counter = Counter::under(&mine);
        record(Op::Stat, &mine.join("a"));
        record(Op::Open, &mine.join("a"));
        record(Op::Write, &mine.join("a"));
        let before = counter.counts();
        record(Op::Rename, &mine.join("a"));

        assert_eq!(before.windows_calls(), 3 + 2 + 1);
        assert_eq!(counter.counts().since(&before).describe(), "Rename 1");
        counter.reset();
        assert_eq!(counter.counts().total(), 0);
    }

    static FIRED: std::sync::Mutex<Vec<u64>> = std::sync::Mutex::new(Vec::new());

    fn note(number: u64) {
        FIRED.lock().unwrap().push(number);
    }

    /// Arms the crash points under a new folder, with an action that notes
    /// the number in place of ending the process.
    fn armed(
        name: &str,
        at: Option<u64>,
    ) -> (std::sync::MutexGuard<'static, ()>, PathBuf, PathBuf) {
        let turn = crash::one_test_at_a_time();
        let root = folder(name);
        std::fs::create_dir_all(&root).unwrap();
        let log = root.join("crash.log");
        FIRED.lock().unwrap().clear();
        crash::arm_with(&root, at, &log, note);
        (turn, root, log)
    }

    #[test]
    fn a_crash_point_outside_the_root_is_not_counted() {
        let (_turn, root, log) = armed("crash_outside", Some(1));
        let other = folder("crash_elsewhere");

        crash_point(Op::Write, &other.join("a.txt"));

        crash::disarm();
        assert!(crash::read_log(&log).unwrap().is_empty());
        assert!(FIRED.lock().unwrap().is_empty());
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn crash_points_are_numbered_and_logged_in_order() {
        let (_turn, root, log) = armed("crash_order", None);
        let first = root.join("a.txt");
        let second = root.join("sub").join("b.txt");

        crash_point(Op::Open, &first);
        crash_point(Op::Write, &first);
        crash_point(Op::Rename, &second);

        crash::disarm();
        let entries = crash::read_log(&log).unwrap();
        let seen: Vec<(u64, Op, PathBuf)> = entries
            .iter()
            .map(|entry| (entry.number, entry.op, entry.path.clone()))
            .collect();
        assert_eq!(
            seen,
            vec![
                (1, Op::Open, first.clone()),
                (2, Op::Write, first),
                (3, Op::Rename, second),
            ]
        );
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn only_the_nth_crash_point_fires_and_only_once() {
        let (_turn, root, log) = armed("crash_nth", Some(2));
        let file = root.join("a.txt");

        for _ in 0..4 {
            crash_point(Op::Write, &file);
        }

        crash::disarm();
        assert_eq!(*FIRED.lock().unwrap(), vec![2]);
        // The point that fires is logged before it does.
        assert_eq!(crash::read_log(&log).unwrap().len(), 4);
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn a_flush_logs_the_length_the_file_has() {
        let (_turn, root, log) = armed("crash_flush", None);
        let file = root.join("a.txt");
        std::fs::write(&file, b"12345").unwrap();

        crash_point(Op::Write, &file);
        crash_point(Op::Flush, &file);
        crash_point(Op::Flush, &root.join("missing.txt"));

        crash::disarm();
        let lengths: Vec<Option<u64>> = crash::read_log(&log)
            .unwrap()
            .iter()
            .map(|entry| entry.length)
            .collect();
        assert_eq!(lengths, vec![None, Some(5), None]);
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn without_a_number_everything_is_logged_and_nothing_fires() {
        let (_turn, root, log) = armed("crash_log_only", None);

        for _ in 0..3 {
            crash_point(Op::Delete, &root.join("a.txt"));
        }

        crash::disarm();
        assert_eq!(crash::read_log(&log).unwrap().len(), 3);
        assert!(FIRED.lock().unwrap().is_empty());
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn disarmed_crash_points_do_nothing() {
        let (_turn, root, log) = armed("crash_disarmed", Some(1));
        crash::disarm();

        crash_point(Op::Write, &root.join("a.txt"));

        assert!(crash::read_log(&log).unwrap().is_empty());
        assert!(FIRED.lock().unwrap().is_empty());
        let _ = std::fs::remove_dir_all(root);
    }
}
