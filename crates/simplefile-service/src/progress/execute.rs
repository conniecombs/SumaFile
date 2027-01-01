//! Copy and move execution with progress callbacks.

use super::checkpoint::Checkpointer;
use super::parallel::ConflictAction;
use super::reporting::{log_flush, CopyContext, PROGRESS_BYTE_STEP, PROGRESS_TIME_STEP};
use super::resources::PooledBuffer;
use crate::transfer_reliability::{Failure, FailureKind, Retry};
use crate::transfer_staging::{
    capture_source_version_for_path, capture_source_version_from_open_file, cleanup_owned_path,
    conflict_for_existing_destination, hash_file_contents, preallocate_file,
    promote_leased_with_policy, source_version_from_metadata, staging_path_for,
    verify_source_unchanged, ContentHasher, DestinationGuard, SourceVersion,
};
use simplefile_core::path_conflict::path_exists_no_follow;
use simplefile_core::utils::recreate_symlink;
use std::fs;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc;
use std::time::{Duration, Instant};
use sumafile_transfer::ops::{crash_point, record as count, Op};
use sumafile_transfer::task::IoPhase;

const OVERLAPPED_RING_SLOTS: usize = 3;

pub(crate) fn is_real_directory(path: &Path) -> bool {
    count(Op::Stat, path);
    fs::symlink_metadata(path)
        .map(|meta| {
            let file_type = meta.file_type();
            file_type.is_dir() && !file_type.is_symlink()
        })
        .unwrap_or(false)
}

#[cfg(windows)]
fn open_source_sequential(src: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    count(Op::Open, src);
    const FILE_FLAG_SEQUENTIAL_SCAN: u32 = 0x0800_0000;
    fs::OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_SEQUENTIAL_SCAN)
        .open(src)
}

#[cfg(not(windows))]
fn open_source_sequential(src: &Path) -> std::io::Result<fs::File> {
    count(Op::Open, src);
    fs::File::open(src)
}

#[cfg(windows)]
fn create_new_staging_sequential(dst: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    count(Op::Open, dst);
    const FILE_FLAG_SEQUENTIAL_SCAN: u32 = 0x0800_0000;
    const FILE_ATTRIBUTE_HIDDEN: u32 = 0x0000_0002;
    let is_staging = dst
        .file_name()
        .and_then(|n| n.to_str())
        .is_some_and(|n| n.ends_with(".sumafile-partial"));
    crash_point(Op::Open, dst);
    let mut opts = fs::OpenOptions::new();
    opts.write(true)
        .create_new(true)
        .custom_flags(FILE_FLAG_SEQUENTIAL_SCAN);
    if is_staging {
        opts.attributes(FILE_ATTRIBUTE_HIDDEN);
    }
    opts.open(dst)
}

#[cfg(not(windows))]
fn create_new_staging_sequential(dst: &Path) -> std::io::Result<fs::File> {
    count(Op::Open, dst);
    crash_point(Op::Open, dst);
    fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(dst)
}

/// From how many bytes a file copied to `dst` can be continued.
fn resumable_from(_dst: &Path) -> u64 {
    #[cfg(test)]
    if let Some((from, _)) = test_faults::resumable(_dst) {
        return from;
    }
    sumafile_transfer::resume::RESUMABLE_FROM
}

/// Whether the two drives let a file be copied in several streams, each
/// writing its own range. Independent byte ranges only pay off on a local
/// fixed disk; a share or a cloud mount serves one sequential stream far
/// better.
fn drives_take_streams(src: &Path, dst: &Path) -> bool {
    #[cfg(test)]
    if test_faults::several_streams(dst) {
        return true;
    }
    cfg!(windows)
        && simplefile_core::utils::is_local_fixed_volume(src)
        && simplefile_core::utils::is_local_fixed_volume(dst)
}

/// How long and how many bytes after a checkpoint the next one is due.
fn checkpoint_every(_dst: &Path) -> (Duration, u64) {
    #[cfg(test)]
    if let Some((_, every)) = test_faults::resumable(_dst) {
        return (Duration::ZERO, every);
    }
    (
        sumafile_transfer::resume::CHECKPOINT_AFTER,
        sumafile_transfer::resume::CHECKPOINT_BYTES,
    )
}

/// After how many bytes a file that keeps checkpoints is flushed again.
fn flush_pacer(_dst: &Path) -> sumafile_transfer::resume::FlushPacer {
    #[cfg(test)]
    if let Some(step) = test_faults::flush_step(_dst) {
        return sumafile_transfer::resume::FlushPacer::within(step, step, step);
    }
    sumafile_transfer::resume::FlushPacer::default()
}

/// What an attempt does with the bytes a partial file already holds.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Partial {
    /// Of unknown origin: continued only after its bytes were compared with
    /// the start of the source.
    Compare,
    /// Written by this operation's earlier attempt, which stopped for a
    /// reason on the source's side: continued where it stopped, unread.
    Continue,
    /// A write or a flush failed, or the checksum did not match
    /// ([`Failure::restart`]), so the bytes may be wrong: the file is emptied
    /// and written again from its first byte.
    Discard,
    /// A file that can be continued, with a checkpoint: its first `at`
    /// bytes are on the drive. The file is cut to that length and goes on
    /// there, once `proof` is given.
    Kept { at: u64, proof: Proof },
}

/// What it takes to go on with the bytes a checkpoint names.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Proof {
    /// The checkpoint's word: the file was flushed before it was written.
    Trusted,
    /// Copies are verified with a checksum, and every kept block has a
    /// fingerprint: the kept part is read back from the drive and compared,
    /// and the file goes on after the last block that matches.
    Fingerprints,
    /// A weak source version needs both checks. Salvage good blocks after
    /// a write failure, then compare the surviving prefix to the open source.
    FingerprintsAndSource,
    /// The bytes are compared with the source's first: the partial file is
    /// the pass's by its name alone, or copies are verified and the record
    /// has nothing to verify these by.
    Source,
}

#[cfg(test)]
pub(crate) fn copy_file_attempt(
    src: &Path,
    dst: &Path,
    partial: Partial,
    ctx: &CopyContext,
    completed_bytes: u64,
    buffer_size: usize,
    file_len: u64,
) -> Result<u64, Failure> {
    copy_file_attempt_versioned(
        src,
        dst,
        dst,
        None,
        None,
        None,
        partial,
        ctx,
        completed_bytes,
        buffer_size,
        file_len,
        true,
        None,
        None,
    )
    .map(|(copied, _, _)| copied)
}

/// Faults a test can plant in a copy attempt.
#[cfg(test)]
pub(crate) mod test_faults {
    use std::io::{Read, Seek, SeekFrom, Write};
    use std::path::{Path, PathBuf};
    use std::sync::Mutex;

    /// Hold a mid-file cancellation at its injection point until the pass
    /// forwards the request. A fast worker could otherwise publish first.
    pub(crate) fn cancel_worker(cancel: &std::sync::atomic::AtomicBool) {
        use std::time::{Duration, Instant};

        cancel.store(true, std::sync::atomic::Ordering::Relaxed);
        let deadline = Instant::now() + Duration::from_secs(10);
        while !sumafile_transfer::task::cancelled() {
            assert!(
                Instant::now() < deadline,
                "worker never received cancellation"
            );
            std::thread::sleep(Duration::from_millis(1));
        }
    }

    /// Simulate a filesystem refusal at specific final paths without changing a drive.
    #[cfg(windows)]
    static NO_STREAMS: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    #[cfg(windows)]
    pub(crate) fn reject_streams(path: PathBuf) {
        NO_STREAMS.lock().unwrap().push(path);
    }

    #[cfg(windows)]
    pub(crate) fn streams_unsupported(path: &Path) -> bool {
        NO_STREAMS
            .lock()
            .unwrap()
            .iter()
            .any(|blocked| path == blocked)
    }

    static CORRUPT_ONCE: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());
    static FAIL: Mutex<Vec<String>> = Mutex::new(Vec::new());

    static RESUMABLE: Mutex<Vec<(PathBuf, u64, u64)>> = Mutex::new(Vec::new());

    /// A file copied to a destination under `root` can be continued from
    /// `from` bytes, and gets a checkpoint every `every` bytes, however
    /// little time has passed: a test of that moves megabytes.
    pub(crate) fn resumable_under(root: &Path, from: u64, every: u64) {
        RESUMABLE
            .lock()
            .unwrap()
            .push((root.to_path_buf(), from, every));
    }

    pub(super) fn resumable(destination: &Path) -> Option<(u64, u64)> {
        RESUMABLE
            .lock()
            .unwrap()
            .iter()
            .rev()
            .find(|(root, _, _)| destination.starts_with(root))
            .map(|(_, from, every)| (*from, *every))
    }

    static FLUSH_STEP: Mutex<Vec<(PathBuf, u64)>> = Mutex::new(Vec::new());

    /// A file that keeps checkpoints and is copied to a destination under
    /// `root` is flushed every `step` bytes, however long its flushes take:
    /// a test that counts flushes does not depend on the drive it runs on.
    pub(crate) fn flush_step_under(root: &Path, step: u64) {
        FLUSH_STEP.lock().unwrap().push((root.to_path_buf(), step));
    }

    pub(super) fn flush_step(destination: &Path) -> Option<u64> {
        FLUSH_STEP
            .lock()
            .unwrap()
            .iter()
            .rev()
            .find(|(root, _)| destination.starts_with(root))
            .map(|(_, step)| *step)
    }

    static MEMORY_HELD: Mutex<Vec<(String, usize)>> = Mutex::new(Vec::new());

    /// The pass `operation` ended, and its buffers held at most `bytes` at
    /// once.
    pub(crate) fn memory_held(operation: &str, bytes: usize) {
        MEMORY_HELD
            .lock()
            .unwrap()
            .push((operation.to_string(), bytes));
    }

    /// The most the buffers of the pass `operation` held at once.
    pub(crate) fn memory_held_by(operation: &str) -> Option<usize> {
        MEMORY_HELD
            .lock()
            .unwrap()
            .iter()
            .find(|(held, _)| held == operation)
            .map(|(_, bytes)| *bytes)
    }

    static LISTS: Mutex<Vec<(PathBuf, PathBuf)>> = Mutex::new(Vec::new());

    static LOST_REPLY: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    pub(crate) fn lose_first_rename_reply(root: &Path) {
        LOST_REPLY.lock().unwrap().push(root.to_path_buf());
    }

    pub(in crate::progress) fn reply_lost(destination: &Path) -> bool {
        let mut pending = LOST_REPLY.lock().unwrap();
        if let Some(i) = pending
            .iter()
            .position(|root| destination.starts_with(root))
        {
            pending.swap_remove(i);
            return true;
        }
        false
    }

    /// A pass that transfers into a destination under `root` keeps the list
    /// of its folders in `lists`, as the file service keeps every pass's
    /// list in a folder of its own.
    pub(crate) fn lists_under(root: &Path, lists: &Path) {
        LISTS
            .lock()
            .unwrap()
            .push((root.to_path_buf(), lists.to_path_buf()));
    }

    pub(crate) fn lists_for(destination: &Path) -> Option<PathBuf> {
        LISTS
            .lock()
            .unwrap()
            .iter()
            .rev()
            .find(|(root, _)| destination.starts_with(root))
            .map(|(_, lists)| lists.clone())
    }

    static STREAMS: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    /// A file copied to a destination under `root` may be copied in several
    /// streams, as on Windows between two local fixed disks.
    pub(crate) fn several_streams_under(root: &Path) {
        STREAMS.lock().unwrap().push(root.to_path_buf());
    }

    static NOTED: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    /// A checkpoint with ranges was written for the partial file `staged`.
    pub(crate) fn ranges_were_noted(staged: &Path) {
        NOTED.lock().unwrap().push(staged.to_path_buf());
    }

    /// How many checkpoints with ranges were written for partial files
    /// whose name holds `name`. A test cannot read the record meanwhile:
    /// the pass holds it.
    pub(crate) fn ranges_noted(name: &str) -> usize {
        NOTED
            .lock()
            .unwrap()
            .iter()
            .filter(|staged| staged.to_string_lossy().contains(name))
            .count()
    }

    static STREAMS_FLUSHED: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    /// The partial file `staged`, written in several streams, was flushed
    /// between two checkpoints.
    pub(crate) fn streams_were_flushed(staged: &Path) {
        STREAMS_FLUSHED.lock().unwrap().push(staged.to_path_buf());
    }

    /// How often partial files whose name holds `name` were flushed between
    /// two checkpoints while several streams wrote them.
    pub(crate) fn streams_flushed(name: &str) -> usize {
        STREAMS_FLUSHED
            .lock()
            .unwrap()
            .iter()
            .filter(|staged| staged.to_string_lossy().contains(name))
            .count()
    }

    pub(super) fn several_streams(destination: &Path) -> bool {
        STREAMS
            .lock()
            .unwrap()
            .iter()
            .any(|root| destination.starts_with(root))
    }

    /// What happens when the copy of a file gets to a byte.
    pub(crate) enum At {
        /// The copy fails there. `in_doubt`: as a write does, which leaves
        /// what was written since the last flush in doubt.
        Fail { retryable: bool, in_doubt: bool },
        /// The test does something, and the copy goes on.
        Then(std::sync::Arc<dyn Fn() + Send + Sync>),
    }

    impl At {
        /// The source cannot be read there, and a further try would not help.
        pub(crate) fn fail_for_good() -> Self {
            Self::Fail {
                retryable: false,
                in_doubt: false,
            }
        }

        /// The source cannot be read there, for now.
        pub(crate) fn fail_for_now() -> Self {
            Self::Fail {
                retryable: true,
                in_doubt: false,
            }
        }

        /// The write there fails, for now.
        pub(crate) fn write_fails_for_now() -> Self {
            Self::Fail {
                retryable: true,
                in_doubt: true,
            }
        }

        /// The write there fails, and a further try would not help.
        pub(crate) fn write_fails_for_good() -> Self {
            Self::Fail {
                retryable: false,
                in_doubt: true,
            }
        }

        pub(crate) fn then(what: impl Fn() + Send + Sync + 'static) -> Self {
            Self::Then(std::sync::Arc::new(what))
        }
    }

    static REFUSE_NAMING: Mutex<Vec<(String, u32)>> = Mutex::new(Vec::new());

    /// The rename that gives a file whose name holds `name` its name is
    /// refused `times` times, as when another program has the complete file
    /// open.
    pub(crate) fn refuse_naming(name: &str, times: u32) {
        REFUSE_NAMING
            .lock()
            .unwrap()
            .push((name.to_string(), times));
    }

    pub(super) fn naming_refused(
        destination: &Path,
    ) -> Option<crate::transfer_reliability::Failure> {
        let name = destination.file_name()?.to_string_lossy().into_owned();
        let mut refusing = REFUSE_NAMING.lock().unwrap();
        let refused = refusing
            .iter_mut()
            .find(|(holds, times)| *times > 0 && name.contains(holds.as_str()))?;
        refused.1 -= 1;
        Some(crate::transfer_reliability::Failure::with_kind(
            format!(
                "The file is in use by another program [{}]",
                destination.display()
            ),
            crate::transfer_reliability::FailureKind::Busy,
        ))
    }

    static FAIL_COMPARING: Mutex<Vec<(String, u32)>> = Mutex::new(Vec::new());

    /// Comparing what was kept of a source whose name holds `name` with
    /// the source fails `times` times, for now: the source could not be
    /// read for a moment.
    pub(crate) fn fail_comparing(name: &str, times: u32) {
        FAIL_COMPARING
            .lock()
            .unwrap()
            .push((name.to_string(), times));
    }

    pub(super) fn comparing_fails(source: &Path) -> Option<crate::transfer_reliability::Failure> {
        let name = source.file_name()?.to_string_lossy().into_owned();
        let mut failing = FAIL_COMPARING.lock().unwrap();
        let fails = failing
            .iter_mut()
            .find(|(holds, times)| *times > 0 && name.contains(holds.as_str()))?;
        fails.1 -= 1;
        Some(crate::transfer_reliability::Failure::new(
            format!("Injected failure of the compare [{}]", source.display()),
            true,
        ))
    }

    static FAIL_EMPTYING: Mutex<Vec<(String, u32)>> = Mutex::new(Vec::new());

    /// Emptying the partial file of a destination whose name holds `name`
    /// fails `times` times: the drive refuses to cut the file.
    pub(crate) fn fail_emptying(name: &str, times: u32) {
        FAIL_EMPTYING
            .lock()
            .unwrap()
            .push((name.to_string(), times));
    }

    pub(super) fn emptying_fails(partial: &Path) -> bool {
        let name = partial
            .file_name()
            .map(|name| name.to_string_lossy().into_owned())
            .unwrap_or_default();
        let mut failing = FAIL_EMPTYING.lock().unwrap();
        match failing
            .iter_mut()
            .find(|(holds, times)| *times > 0 && name.contains(holds.as_str()))
        {
            Some(fails) => {
                fails.1 -= 1;
                true
            }
            None => false,
        }
    }

    type Planted = (String, u64, u32, At);
    static AT: Mutex<Vec<Planted>> = Mutex::new(Vec::new());

    /// When the copy of a source whose name holds `name` has `offset` bytes
    /// and is about to copy the next, `what` happens, `times` times.
    pub(crate) fn at_offset(name: &str, offset: u64, times: u32, what: At) {
        let mut planted = AT.lock().unwrap();
        // A long-running validation process plants thousands of one-shot faults.
        planted.retain(|(_, _, remaining, _)| *remaining > 0);
        planted.push((name.to_string(), offset, times, what));
    }

    static AT_BYTE: Mutex<Vec<(String, u64, At)>> = Mutex::new(Vec::new());

    /// When a stream of the copy of a source whose name holds `name` stands
    /// at exactly `offset`, `what` happens, once. Of a file copied in
    /// several streams only one stream comes to a given byte, where
    /// [`at_offset`] is met by every stream that begins after it.
    pub(crate) fn at_byte(name: &str, offset: u64, what: At) {
        AT_BYTE
            .lock()
            .unwrap()
            .push((name.to_string(), offset, what));
    }

    /// Called by each stream of a file before it copies the byte at
    /// `offset`.
    pub(super) fn reached_in_stream(
        source: &Path,
        offset: u64,
    ) -> Option<crate::transfer_reliability::Failure> {
        let name = source.file_name()?.to_string_lossy().into_owned();
        let planted = {
            let mut planted = AT_BYTE.lock().unwrap();
            planted
                .iter()
                .position(|(holds, at, _)| *at == offset && name.contains(holds.as_str()))
                .map(|index| planted.remove(index).2)
        };
        match planted {
            Some(At::Fail {
                retryable,
                in_doubt,
            }) => {
                let failure = crate::transfer_reliability::Failure::new(
                    format!("Injected failure at byte {offset} [{}]", source.display()),
                    retryable,
                );
                Some(if in_doubt {
                    failure.restart_file()
                } else {
                    failure
                })
            }
            Some(At::Then(then)) => {
                then();
                None
            }
            None => reached(source, offset),
        }
    }

    /// Called by the copy routines before they copy the byte after `copied`.
    pub(super) fn reached(
        source: &Path,
        copied: u64,
    ) -> Option<crate::transfer_reliability::Failure> {
        let name = source.file_name()?.to_string_lossy().into_owned();
        let then = {
            let mut planted = AT.lock().unwrap();
            let fault = planted.iter_mut().find(|(holds, offset, times, _)| {
                *times > 0 && copied >= *offset && name.contains(holds.as_str())
            })?;
            fault.2 -= 1;
            match &fault.3 {
                At::Fail {
                    retryable,
                    in_doubt,
                } => {
                    let failure = crate::transfer_reliability::Failure::new(
                        format!("Injected failure at byte {copied} [{}]", source.display()),
                        *retryable,
                    );
                    return Some(if *in_doubt {
                        failure.restart_file()
                    } else {
                        failure
                    });
                }
                At::Then(then) => then.clone(),
            }
        };
        then();
        None
    }
    static FILE_SIZE_LIMITS: Mutex<Vec<(PathBuf, String, u64)>> = Mutex::new(Vec::new());

    /// A destination under `root` is on a file system of this name that
    /// holds no file larger than `limit`: a FAT32 stick with a limit a test
    /// can reach.
    pub(crate) fn limit_file_size_under(root: &Path, file_system: &str, limit: u64) {
        FILE_SIZE_LIMITS
            .lock()
            .unwrap()
            .push((root.to_path_buf(), file_system.to_string(), limit));
    }

    type FileServer = &'static dyn sumafile_transfer::server_copy::Server;
    static SERVERS: Mutex<Vec<(PathBuf, FileServer)>> = Mutex::new(Vec::new());

    /// The folders under `root` are folders of one file server, `server`:
    /// a file copied between two of them is that server's to copy.
    pub(crate) fn server_under(root: &Path, server: FileServer) {
        SERVERS.lock().unwrap().push((root.to_path_buf(), server));
    }

    pub(super) fn server_of(source: &Path, destination: &Path) -> Option<FileServer> {
        SERVERS
            .lock()
            .unwrap()
            .iter()
            .find(|(root, _)| source.starts_with(root) && destination.starts_with(root))
            .map(|(_, server)| *server)
    }

    type BeforeReading = Box<dyn Fn(&Path) + Send>;
    static BEFORE_READING: Mutex<Vec<(PathBuf, BeforeReading)>> = Mutex::new(Vec::new());

    /// What another program does to a source under `root` in the moment
    /// before it is opened to be read past the cache, after it was opened
    /// the ordinary way: `then` is run once, with the source's path.
    // Its test replaces an open file by a rename, which Windows refuses.
    #[cfg_attr(not(unix), allow(dead_code))]
    pub(crate) fn before_reading_past_the_cache(
        root: &Path,
        then: impl Fn(&Path) + Send + 'static,
    ) {
        BEFORE_READING
            .lock()
            .unwrap()
            .push((root.to_path_buf(), Box::new(then)));
    }

    pub(super) fn about_to_read_past_the_cache(source: &Path) {
        let planted = {
            let mut hooks = BEFORE_READING.lock().unwrap();
            let found = hooks.iter().position(|(root, _)| source.starts_with(root));
            found.map(|index| hooks.remove(index))
        };
        if let Some((_, then)) = planted {
            then(source);
        }
    }

    type BeforeRestaging = Box<dyn Fn(u32) + Send>;
    static BEFORE_RESTAGING: Mutex<Vec<(PathBuf, u32, BeforeRestaging)>> = Mutex::new(Vec::new());

    /// What happens to a destination under `root` before each try to stage a
    /// file again for this PC to copy, after its server failed: `then` is
    /// given the number of the try, from 1.
    #[cfg_attr(not(unix), allow(dead_code))]
    pub(crate) fn before_restaging(root: &Path, then: impl Fn(u32) + Send + 'static) {
        BEFORE_RESTAGING
            .lock()
            .unwrap()
            .push((root.to_path_buf(), 0, Box::new(then)));
    }

    pub(super) fn before_restaging_hook(dst: &Path) {
        let mut hooks = BEFORE_RESTAGING.lock().unwrap();
        if let Some((_, tries, then)) = hooks.iter_mut().find(|(root, _, _)| dst.starts_with(root))
        {
            *tries += 1;
            then(*tries);
        }
    }

    static LARGE_FROM: Mutex<Vec<(PathBuf, u64)>> = Mutex::new(Vec::new());

    /// A file copied to a destination under `root` is large enough to go
    /// past the Windows cache from `length` bytes, so that a test of that
    /// copy moves kilobytes.
    pub(crate) fn past_the_cache_from(root: &Path, length: u64) {
        LARGE_FROM
            .lock()
            .unwrap()
            .push((root.to_path_buf(), length));
    }

    pub(crate) fn large_from(destination: &Path) -> Option<u64> {
        LARGE_FROM
            .lock()
            .unwrap()
            .iter()
            .find(|(root, _)| destination.starts_with(root))
            .map(|(_, length)| *length)
    }

    pub(crate) fn file_size_limit(destination: &Path) -> Option<(String, u64)> {
        FILE_SIZE_LIMITS
            .lock()
            .unwrap()
            .iter()
            .find(|(root, _, _)| destination.starts_with(root))
            .map(|(_, file_system, limit)| (file_system.clone(), *limit))
    }

    /// Every file whose partial file's name holds `name` fails once its
    /// bytes are written, for good: the failure is not retried. For a test
    /// that needs one file of a tree to fail; the name should be its own.
    pub(crate) fn fail_files_named(name: &str) {
        FAIL.lock().unwrap().push(name.to_string());
    }

    type Bin = std::sync::Arc<dyn sumafile_transfer::task::Recycler>;
    static BINS: Mutex<Vec<(PathBuf, Bin)>> = Mutex::new(Vec::new());

    /// A transfer into a destination under `root` has this bin for the
    /// files it replaces. The last one named for a root counts.
    pub(crate) fn recycle_under(root: &Path, bin: Bin) {
        BINS.lock().unwrap().push((root.to_path_buf(), bin));
    }

    pub(crate) fn bin_under(destination: &Path) -> Option<Bin> {
        BINS.lock()
            .unwrap()
            .iter()
            .rev()
            .find(|(root, _)| destination.starts_with(root))
            .map(|(_, bin)| bin.clone())
    }

    /// The folders that stand for drives, each with what the drive says it
    /// is while it is plugged in.
    static DRIVES: Mutex<Vec<(PathBuf, Option<String>)>> = Mutex::new(Vec::new());

    /// The folder `root` stands for a drive from now on, plugged in and
    /// saying it is `identity`. For a drive that was pulled out: it is back,
    /// or another one is in its place.
    pub(crate) fn plug_drive(root: &Path, identity: &str) {
        let mut drives = DRIVES.lock().unwrap();
        drives.retain(|(drive, _)| drive != root);
        drives.push((root.to_path_buf(), Some(identity.to_string())));
    }

    /// Pulls the drive out: nothing answers at `root`, and every file under
    /// it fails.
    pub(crate) fn unplug_drive(root: &Path) {
        for (drive, says) in DRIVES.lock().unwrap().iter_mut() {
            if drive == root {
                *says = None;
            }
        }
    }

    /// `root` is a folder like any other again.
    pub(crate) fn forget_drive(root: &Path) {
        DRIVES.lock().unwrap().retain(|(drive, _)| drive != root);
    }

    /// The test's drive `path` is on.
    pub(crate) fn drive_of(path: &Path) -> Option<PathBuf> {
        DRIVES
            .lock()
            .unwrap()
            .iter()
            .find(|(drive, _)| path.starts_with(drive))
            .map(|(drive, _)| drive.clone())
    }

    /// What a test's drive answers; `None` for a root that is no test's.
    pub(crate) fn drive_says(root: &Path) -> Option<Option<Option<String>>> {
        DRIVES
            .lock()
            .unwrap()
            .iter()
            .find(|(drive, _)| drive == root)
            .map(|(_, says)| says.clone().map(Some))
    }

    /// The failure of any step on a drive that was pulled out, as the system
    /// words "the device is not ready".
    pub(super) fn unplugged(path: &Path) -> Option<crate::transfer_reliability::Failure> {
        let gone = DRIVES
            .lock()
            .unwrap()
            .iter()
            .any(|(drive, says)| says.is_none() && path.starts_with(drive));
        gone.then(|| {
            crate::transfer_reliability::Failure::io(
                "Write destination",
                path,
                std::io::Error::from_raw_os_error(if cfg!(windows) { 21 } else { 5 }),
            )
        })
    }

    static SWAPS: Mutex<Vec<(PathBuf, String, String)>> = Mutex::new(Vec::new());

    /// The drive at `root` is pulled out while the file named `name` is
    /// written to it, and another one, which says it is `identity`, is in
    /// its place at once: the file's write fails as on a drive that left,
    /// and the root answers again by the time anyone looks. Once.
    pub(crate) fn swap_drive_while_writing(root: &Path, name: &str, identity: &str) {
        SWAPS
            .lock()
            .unwrap()
            .push((root.to_path_buf(), name.to_string(), identity.to_string()));
    }

    fn swapped_under(written: &Path) -> Option<crate::transfer_reliability::Failure> {
        let name = written.file_name()?.to_string_lossy().into_owned();
        let (root, _, identity) = {
            let mut swaps = SWAPS.lock().unwrap();
            let found = swaps
                .iter()
                .position(|(root, file, _)| written.starts_with(root) && name.contains(file))?;
            swaps.remove(found)
        };
        plug_drive(&root, &identity);
        // One the engine tries again: on the drive that is there now, a
        // second try would work.
        Some(crate::transfer_reliability::Failure::new(
            format!(
                "Write destination [{}]: the device is not ready",
                written.display()
            ),
            true,
        ))
    }

    type BeforeNaming = Box<dyn Fn(&Path) + Send>;
    static BEFORE_NAMING: Mutex<Vec<(PathBuf, BeforeNaming)>> = Mutex::new(Vec::new());

    /// What another program does in the moment before a file copied into
    /// `root` gets its name: `then` is run once, on the thread that copies
    /// the file, with the name the file is about to get.
    pub(crate) fn before_naming_under(root: &Path, then: impl Fn(&Path) + Send + 'static) {
        BEFORE_NAMING
            .lock()
            .unwrap()
            .push((root.to_path_buf(), Box::new(then)));
    }

    pub(super) fn about_to_name(destination: &Path) {
        let planted = {
            let mut hooks = BEFORE_NAMING.lock().unwrap();
            let found = hooks
                .iter()
                .position(|(root, _)| destination.starts_with(root));
            found.map(|index| hooks.remove(index))
        };
        if let Some((_, then)) = planted {
            then(destination);
        }
    }

    static BEFORE_VERIFYING: Mutex<Vec<(PathBuf, BeforeNaming)>> = Mutex::new(Vec::new());

    /// What happens in the moment before a file copied into `root` is read
    /// back to verify it: `then` is run once, on the thread that copies the
    /// file, with the path that is read back.
    pub(crate) fn before_verifying_under(root: &Path, then: impl Fn(&Path) + Send + 'static) {
        BEFORE_VERIFYING
            .lock()
            .unwrap()
            .push((root.to_path_buf(), Box::new(then)));
    }

    pub(super) fn about_to_verify(written: &Path) {
        let planted = {
            let mut hooks = BEFORE_VERIFYING.lock().unwrap();
            let found = hooks.iter().position(|(root, _)| written.starts_with(root));
            found.map(|index| hooks.remove(index))
        };
        if let Some((_, then)) = planted {
            then(written);
        }
    }

    static WEAK_RETRY: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    pub(super) fn weak_retry(source: &Path) -> bool {
        let mut names = WEAK_RETRY.lock().unwrap();
        if let Some(index) = names.iter().position(|name| name == source) {
            names.swap_remove(index);
            return true;
        }
        false
    }

    pub(crate) fn weaken_next_retry(source: &Path) {
        WEAK_RETRY.lock().unwrap().push(source.to_owned());
    }

    static BEFORE_RETRY: Mutex<Vec<(PathBuf, BeforeNaming)>> = Mutex::new(Vec::new());

    pub(crate) fn before_retrying_under(root: &Path, then: impl Fn(&Path) + Send + 'static) {
        BEFORE_RETRY
            .lock()
            .unwrap()
            .push((root.to_path_buf(), Box::new(then)));
    }

    pub(super) fn retrying(source: &Path) {
        let planted = {
            let mut hooks = BEFORE_RETRY.lock().unwrap();
            let found = hooks.iter().position(|(root, _)| source.starts_with(root));
            found.map(|index| hooks.remove(index))
        };
        if let Some((_, then)) = planted {
            then(source);
        }
    }

    static BEFORE_RETIRING: Mutex<Vec<(PathBuf, BeforeNaming)>> = Mutex::new(Vec::new());

    /// What happens in the moment before the source of a file moved from
    /// `root` is checked one last time and deleted, after its copy got its
    /// name: `then` is run once, on the thread that moves the file, with the
    /// source.
    pub(crate) fn before_retiring_under(root: &Path, then: impl Fn(&Path) + Send + 'static) {
        BEFORE_RETIRING
            .lock()
            .unwrap()
            .push((root.to_path_buf(), Box::new(then)));
    }

    pub(crate) fn about_to_retire(source: &Path) {
        let planted = {
            let mut hooks = BEFORE_RETIRING.lock().unwrap();
            let found = hooks.iter().position(|(root, _)| source.starts_with(root));
            found.map(|index| hooks.remove(index))
        };
        if let Some((_, then)) = planted {
            then(source);
        }
    }

    static FULL: Mutex<Vec<(PathBuf, usize)>> = Mutex::new(Vec::new());

    /// The destination under `root` has room for `files` more files: the
    /// write of the next one is refused as a full drive refuses it.
    pub(crate) fn fill_destination_under(root: &Path, files: usize) {
        FULL.lock().unwrap().push((root.to_path_buf(), files));
    }

    /// Room was made on the destination under `root`.
    pub(crate) fn make_room_under(root: &Path) {
        FULL.lock().unwrap().retain(|(full, _)| full != root);
    }

    fn full_drive(written: &Path) -> Option<crate::transfer_reliability::Failure> {
        let mut full = FULL.lock().unwrap();
        let (_, room) = full
            .iter_mut()
            .find(|(root, _)| written.starts_with(root))?;
        if *room > 0 {
            *room -= 1;
            return None;
        }
        // The error of a full drive, as the system words it.
        let code = if cfg!(windows) { 112 } else { 28 };
        Some(crate::transfer_reliability::Failure::io(
            "Write destination",
            written,
            std::io::Error::from_raw_os_error(code),
        ))
    }

    pub(super) fn injected_failure(written: &Path) -> Option<crate::transfer_reliability::Failure> {
        if let Some(gone) = unplugged(written) {
            return Some(gone);
        }
        if let Some(swapped) = swapped_under(written) {
            return Some(swapped);
        }
        if let Some(full) = full_drive(written) {
            return Some(full);
        }
        let name = written.file_name()?.to_string_lossy().into_owned();
        FAIL.lock()
            .unwrap()
            .iter()
            .any(|failing| name.contains(failing.as_str()))
            .then(|| {
                crate::transfer_reliability::Failure::new(
                    format!("Injected failure [{}]", written.display()),
                    false,
                )
            })
    }

    static CORRUPT_AT: Mutex<Vec<(String, u64)>> = Mutex::new(Vec::new());

    /// The next file whose partial file's name holds `name` gets its byte at
    /// `offset` changed after it was written and before it is verified.
    /// Once.
    pub(crate) fn corrupt_at(name: &str, offset: u64) {
        CORRUPT_AT.lock().unwrap().push((name.to_string(), offset));
    }

    /// The next file written under `dir` gets its first byte changed after
    /// it was written and before it is verified. Once.
    pub(crate) fn corrupt_once_under(dir: &Path) {
        CORRUPT_ONCE.lock().unwrap().push(dir.to_path_buf());
    }

    /// Whether the fault planted for `dir` is still waiting for a file.
    pub(crate) fn pending_under(dir: &Path) -> bool {
        CORRUPT_ONCE.lock().unwrap().iter().any(|d| d == dir)
    }

    pub(super) fn after_write(written: &Path) {
        let planted = {
            let mut dirs = CORRUPT_ONCE.lock().unwrap();
            let found = dirs.iter().position(|dir| written.starts_with(dir));
            found.map(|index| dirs.remove(index))
        };
        let at = {
            let name = written
                .file_name()
                .map(|name| name.to_string_lossy().into_owned())
                .unwrap_or_default();
            let mut named = CORRUPT_AT.lock().unwrap();
            let found = named
                .iter()
                .position(|(holds, _)| name.contains(holds.as_str()));
            found.map(|index| named.remove(index).1)
        };
        let Some(offset) = at.or(planted.map(|_| 0)) else {
            return;
        };
        let mut file = std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(written)
            .unwrap();
        let mut byte = [0u8; 1];
        file.seek(SeekFrom::Start(offset)).unwrap();
        file.read_exact(&mut byte).unwrap();
        file.seek(SeekFrom::Start(offset)).unwrap();
        file.write_all(&[!byte[0]]).unwrap();
    }
}

/// The source handle that supplied the first bytes of a pass. Retry opens
/// the path again, so its own metadata alone cannot authenticate a prefix.
#[derive(Clone, Copy)]
struct RetrySource {
    id: Option<sumafile_transfer::staging::FileIdentity>,
    modified: Option<std::time::SystemTime>,
    change: Option<i64>,
}

impl RetrySource {
    fn of(file: &fs::File, meta: &fs::Metadata) -> Self {
        #[cfg(windows)]
        use std::os::windows::fs::MetadataExt;
        Self {
            id: sumafile_transfer::staging::open_file_identity(file),
            modified: meta.modified().ok(),
            #[cfg(windows)]
            change: sumafile_transfer::staging::guarding_change_time(file, meta.file_attributes()),
            #[cfg(not(windows))]
            change: None,
        }
    }

    fn check(
        &self,
        file: &fs::File,
        meta: &fs::Metadata,
        len: u64,
        src: &Path,
        partial: Partial,
    ) -> Result<Partial, Failure> {
        let now = Self::of(file, meta);
        if meta.len() != len
            || self.modified != now.modified
            || self.id.is_some_and(|id| Some(id) != now.id)
            || self.change.is_some_and(|stamp| Some(stamp) != now.change)
        {
            return Err(Failure::from(format!(
                "Source changed before retry [{}]",
                src.display()
            )));
        }
        #[cfg(windows)]
        let strong = self.id.is_some()
            && self.change.is_some()
            && !sumafile_transfer::staging::renumbers_files(file);
        #[cfg(not(windows))]
        let strong = false;
        #[cfg(test)]
        let strong = !test_faults::weak_retry(src) && strong;
        if strong {
            return Ok(partial);
        }
        // A provider with weak identity cannot vouch for retained bytes.
        Ok(match partial {
            Partial::Continue => Partial::Compare,
            Partial::Kept { at, proof } => Partial::Kept {
                at,
                proof: match proof {
                    Proof::Fingerprints | Proof::FingerprintsAndSource => {
                        Proof::FingerprintsAndSource
                    }
                    _ => Proof::Source,
                },
            },
            other => other,
        })
    }
}

fn hidden_file(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_HIDDEN;
        metadata.file_attributes() & FILE_ATTRIBUTE_HIDDEN != 0
    }
    #[cfg(not(windows))]
    {
        let _ = metadata;
        false
    }
}

/// Refusing a timestamp is tolerable. Publishing a visible source as an
/// invisible copy (or exposing a hidden one) is not, particularly on a move.
fn check_visibility(
    source: &fs::Metadata,
    destination: &fs::File,
    path: &Path,
) -> Result<(), Failure> {
    let actual = destination
        .metadata()
        .map_err(|e| Failure::io("Check visibility", path, e))?;
    if hidden_file(source) != hidden_file(&actual) {
        return Err(Failure::new(
            format!(
                "The destination refused the file's Hidden attribute. The original was kept [{}]",
                path.display()
            ),
            false,
        ));
    }
    Ok(())
}

/// `staged_file` is the destination handle the ownership lease created for this
/// operation (first attempt). Retries pass `None` and say with `partial` what
/// to do with the bytes the earlier attempt left.
/// `source` is the source already opened for the first attempt, with its
/// metadata; later attempts open it again. On success, returns the bytes
/// copied, the source's version and the destination still open.
#[allow(clippy::too_many_arguments)]
fn copy_file_attempt_versioned(
    src: &Path,
    dst: &Path,
    final_path: &Path,
    staged_file: Option<fs::File>,
    source: Option<(fs::File, fs::Metadata)>,
    retry_source: Option<RetrySource>,
    partial: Partial,
    ctx: &CopyContext,
    completed_bytes: u64,
    buffer_size: usize,
    file_len: u64,
    must_sync: bool,
    mut checkpoints: Option<&mut Checkpointer<'_>>,
    staged_identity: Option<sumafile_transfer::staging::FileIdentity>,
) -> Result<(u64, SourceVersion, fs::File), Failure> {
    let buffer_size = buffer_size.min(usize::try_from(file_len.max(1)).unwrap_or(usize::MAX));
    let moving = ctx.progress.operation_type == "move";
    let (mut source, partial) =
        AttemptSource::open(src, source, retry_source, partial, file_len, moving)?;
    let first_open = open_attempt_stage(src, dst, &source.initial, staged_file, staged_identity)?;
    // A hidden move needs durable proof of its completed content. Its
    // attributes alone are indistinguishable from an unfinished staging file.
    let verify_checksum =
        ctx.policy.verifies_contents() || (moving && hidden_file(&source.initial));
    let attempt = CopyAttempt {
        src,
        dst,
        final_path,
        ctx,
        completed_bytes,
        buffer_size,
        file_len,
        partial,
        verify_checksum,
        flush: must_sync || verify_checksum,
    };
    // Experimental writers are available only to the benchmark/test program.
    #[cfg(all(test, windows))]
    let native = (first_open.is_ok()
        && ctx.progress.operation_type == "copy"
        && !ctx.network
        && !ctx.policy.verifies_contents()
        && !ctx.policy.inplace
        && partial != Partial::Discard)
        .then(|| super::native_trials::selected(&source.file))
        .flatten();
    #[cfg(not(all(test, windows)))]
    let native: Option<String> = None;

    let mut stage = match first_open {
        Ok(file) => {
            #[cfg(all(windows, feature = "durable-transfers"))]
            let compressed = crate::local_copy::active()
                && !moving
                && prepare_engine_compression(&file, &source.initial, dst)?;
            #[cfg(not(all(windows, feature = "durable-transfers")))]
            let compressed = false;
            if native.is_none() && !compressed && !engine_sparse(&source.initial) {
                attempt.preallocate(&file);
            }
            AttemptStage {
                file,
                offset: 0,
                ranges: None,
                blocks_from: 0,
            }
        }
        Err(error) => attempt.resume(
            &mut source.file,
            error,
            staged_identity,
            checkpoints.as_deref_mut(),
        )?,
    };

    let mut hasher = ContentHasher::new();
    let copied = attempt.write_contents(
        &mut source,
        &mut stage,
        &mut hasher,
        checkpoints.as_deref_mut(),
        native.as_deref(),
    )?;
    let after = source.recheck(src, file_len)?;
    #[cfg(windows)]
    copy_alternate_streams(
        &source.file,
        src,
        &stage.file,
        dst,
        attempt.flush,
        verify_checksum,
        (ctx.progress.task, final_path),
    )?;

    let proof = attempt.content_proof(
        &mut source.file,
        hasher,
        stage.offset,
        checkpoints.is_some(),
    )?;
    let version = source.version(src, &after, moving, proof.hash)?;
    ctx.progress.check_cancelled()?;
    attempt.finish_writes(&stage, checkpoints.as_deref_mut())?;
    if verify_checksum {
        attempt.verify(&mut source.file, &stage, &proof, checkpoints.as_deref())?;
    }
    apply_attempt_metadata(dst, &stage.file, &after)?;
    ctx.progress.check_cancelled()?;
    Ok((copied, version, stage.file))
}

/// The handle whose bytes are copied, together with the guard obtained from
/// that same handle. The first attempt reuses the original handle.
struct AttemptSource {
    file: fs::File,
    initial: fs::Metadata,
    #[cfg(windows)]
    initial_change: Option<i64>,
}

impl AttemptSource {
    fn open(
        src: &Path,
        source: Option<(fs::File, fs::Metadata)>,
        retry_source: Option<RetrySource>,
        partial: Partial,
        file_len: u64,
        moving: bool,
    ) -> Result<(Self, Partial), Failure> {
        #[cfg(windows)]
        use std::os::windows::fs::MetadataExt;
        #[cfg(not(windows))]
        let _ = moving;
        let (src_file, source_initial) = match source {
            Some(opened) => opened,
            None => {
                let file =
                    open_source_sequential(src).map_err(|e| Failure::io("Open source", src, e))?;
                count(Op::Query, src);
                let meta = file
                    .metadata()
                    .map_err(|e| Failure::io("Inspect opened source", src, e))?;
                (file, meta)
            }
        };
        let partial = match retry_source {
            Some(first) => first.check(&src_file, &source_initial, file_len, src, partial)?,
            None => partial,
        };
        #[cfg(windows)]
        let initial_change = moving
            .then(|| {
                sumafile_transfer::staging::guarding_change_time(
                    &src_file,
                    source_initial.file_attributes(),
                )
            })
            .flatten();

        Ok((
            Self {
                file: src_file,
                initial: source_initial,
                #[cfg(windows)]
                initial_change,
            },
            partial,
        ))
    }

    fn recheck(&self, src: &Path, file_len: u64) -> Result<fs::Metadata, Failure> {
        #[cfg(windows)]
        use std::os::windows::fs::MetadataExt;
        count(Op::Query, src);
        let source_after = self
            .file
            .metadata()
            .map_err(|e| Failure::io("Recheck source", src, e))?;
        #[cfg(windows)]
        let times_changed = (source_after.creation_time(), source_after.last_write_time())
            != (self.initial.creation_time(), self.initial.last_write_time())
            || self.initial_change.is_some_and(|stamp| {
                Some(stamp) != sumafile_transfer::staging::file_change_time(&self.file)
            });
        #[cfg(not(windows))]
        let times_changed = false;
        if source_after.len() != file_len
            || source_after.modified().ok() != self.initial.modified().ok()
            || times_changed
        {
            return Err(Failure::new(
                format!("Source changed during transfer [{}]", src.display()),
                false,
            ));
        }

        Ok(source_after)
    }

    fn version(
        &self,
        src: &Path,
        source_after: &fs::Metadata,
        moving: bool,
        content_hash: Option<[u8; 32]>,
    ) -> Result<SourceVersion, Failure> {
        // Only the deletion of a moved source compares the file ID.
        if !moving {
            return Ok(source_version_from_metadata(source_after, content_hash));
        }
        count(Op::Query, src);
        #[cfg_attr(not(windows), allow(unused_mut))]
        let mut version =
            capture_source_version_from_open_file(&self.file, source_after, content_hash);
        // The deletion is guarded by the change time only when the copy was:
        // a file brought in as it is read changes it meanwhile.
        #[cfg(windows)]
        match self.initial_change {
            Some(stamp) if version.change_time != Some(stamp) => {
                return Err(Failure::from(format!(
                    "Source changed while finishing the copy [{}]",
                    src.display()
                )));
            }
            None => version.change_time = None,
            Some(_) => {}
        }

        Ok(version)
    }
}

/// The inner result preserves a failed exclusive open. Its error is needed
/// if the subsequent check cannot identify an existing partial file.
fn open_attempt_stage(
    src: &Path,
    dst: &Path,
    source_initial: &fs::Metadata,
    staged_file: Option<fs::File>,
    staged_identity: Option<sumafile_transfer::staging::FileIdentity>,
) -> Result<std::io::Result<fs::File>, Failure> {
    let first_open = match staged_file {
        Some(file) => Ok(file),
        // A lease without its initial handle is a retry or a checkpoint.
        // Reopen the recorded object below. Never recreate a missing name
        // and write into a new file under the previous lease.
        None if staged_identity.is_some() => Err(std::io::ErrorKind::AlreadyExists.into()),
        None => match create_new_staging_sequential(dst) {
            Ok(file) => Ok(file),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                if let Some(parent) = dst.parent() {
                    count(Op::CreateDir, parent);
                    crash_point(Op::CreateDir, parent);
                    fs::create_dir_all(parent)
                        .map_err(|e| Failure::io("Create parent directory", parent, e))?;
                }
                create_new_staging_sequential(dst)
            }
            Err(error) => Err(error),
        },
    };
    #[cfg(windows)]
    let first_open = keep_encrypted(src, dst, source_initial, first_open, staged_identity)?;

    #[cfg(not(windows))]
    let _ = (src, source_initial);
    Ok(first_open)
}

/// Offsets for the handle actually opened under the staging lease. The
/// destination stays open through read-back and is returned for publication.
struct AttemptStage {
    file: fs::File,
    offset: u64,
    ranges: Option<Vec<[u64; 3]>>,
    // Skip only the blocks already checked against a strong source version.
    blocks_from: u64,
}

/// A move always needs a whole-file hash when checksums are enabled.
/// An ordinary resumed copy can instead verify its checkpoint blocks.
struct ContentProof {
    hash: Option<[u8; 32]>,
    by_blocks: bool,
}

/// Immutable inputs for one attempt. The source, staging handle and
/// checkpointer have separate lifetimes and are borrowed only as needed.
struct CopyAttempt<'a> {
    src: &'a Path,
    dst: &'a Path,
    final_path: &'a Path,
    ctx: &'a CopyContext<'a>,
    completed_bytes: u64,
    buffer_size: usize,
    file_len: u64,
    partial: Partial,
    verify_checksum: bool,
    flush: bool,
}

impl CopyAttempt<'_> {
    fn preallocate(&self, file: &fs::File) {
        let Self { ctx, file_len, .. } = *self;
        if ctx.policy.preallocates(ctx.network, file_len) {
            count(Op::Set, self.dst);
            crash_point(Op::Set, self.dst);
            preallocate_file(file, file_len);
        }
    }

    fn in_streams(&self) -> bool {
        let Self {
            src,
            dst,
            ctx,
            file_len,
            buffer_size,
            verify_checksum,
            ..
        } = *self;
        !verify_checksum
            && !ctx.network
            && ctx.policy.budgeted_streams(ctx.network) >= 2
            && file_len >= ctx.policy.multi_thread_cutoff_bytes()
            && file_len >= (buffer_size as u64).saturating_mul(2)
            // A file written directly under its final name is written from
            // its first byte on: at full length it is whole, which is all
            // recovery can go by for it. Ranges written out of order reach
            // full length with the first range.
            && dst
                .file_name()
                .is_some_and(|name| name.to_string_lossy().ends_with(".sumafile-partial"))
            && drives_take_streams(src, dst)
    }

    fn partial_length(&self, open_error: std::io::Error, leased: bool) -> Result<u64, Failure> {
        let Self { dst, file_len, .. } = *self;
        count(Op::Stat, dst);
        match fs::symlink_metadata(dst) {
            Ok(meta) if meta.file_type().is_file() && meta.len() <= file_len => Ok(meta.len()),
            Ok(_) if leased => Err(Failure::with_kind(
                format!(
                    "Temporary destination type or length changed [{}]",
                    dst.display()
                ),
                FailureKind::UncertainDestination,
            )),
            Ok(_) => Err(Failure::new(
                format!(
                    "Refusing unexpected temporary destination [{}]",
                    dst.display()
                ),
                false,
            )),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound && leased => {
                Err(Failure::with_kind(
                    format!(
                        "Temporary destination disappeared [{}]: {error}",
                        dst.display()
                    ),
                    FailureKind::UncertainDestination,
                ))
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                Err(Failure::io("Open temporary destination", dst, open_error))
            }
            Err(error) => Err(Failure::io("Inspect temporary destination", dst, error)),
        }
    }

    /// Decide how many bytes can be kept and position the source before
    /// obtaining a writable handle to the partial file.
    fn checked_prefix(
        &self,
        src_file: &mut fs::File,
        existing: u64,
        checkpoints: Option<&Checkpointer<'_>>,
    ) -> Result<(Partial, u64), Failure> {
        let Self {
            src, dst, partial, ..
        } = *self;
        // Bytes in doubt are not continued: the file is emptied below.
        // Of a file with a checkpoint, the bytes up to it are kept; a
        // file shorter than its checkpoint says is not what was noted.
        let mut mode = partial;
        let existing = match mode {
            Partial::Discard => 0,
            Partial::Kept { at, .. } if existing >= at => at,
            Partial::Kept { .. } => {
                mode = Partial::Discard;
                0
            }
            Partial::Compare | Partial::Continue => existing,
        };
        // Copies are verified, and every kept block has a fingerprint:
        // the kept part is read back from the drive, and the file goes
        // on after the last block that holds what was read from the
        // source. The source is not read for this.
        let existing = if let Partial::Kept {
            proof: proof @ (Proof::Fingerprints | Proof::FingerprintsAndSource),
            ..
        } = mode
        {
            let blocks = checkpoints.map(Checkpointer::blocks).unwrap_or_default();
            let read = crate::transfer_staging::verify_blocks(dst, &blocks, 0).map_err(|e| {
                verify_failure(e, |e| {
                    Failure::new(
                        format!("Verify what was kept [{}]: {e}", dst.display()),
                        true,
                    )
                })
            })?;
            let good = read.good.min(existing);
            mode = if good == 0 {
                Partial::Discard
            } else {
                Partial::Kept { at: good, proof }
            };
            good
        } else {
            existing
        };
        let compare = mode == Partial::Compare
            || matches!(
                mode,
                Partial::Kept {
                    proof: Proof::Source | Proof::FingerprintsAndSource,
                    ..
                }
            );

        if existing > 0 && compare && !self.prefix_matches(src_file, existing, mode)? {
            src_file
                .seek(SeekFrom::Start(0))
                .map_err(|e| Failure::io("Resume source", src, e))?;
            return Ok((Partial::Discard, 0));
        }
        if existing > 0 {
            src_file
                .seek(SeekFrom::Start(existing))
                .map_err(|e| Failure::io("Resume source", src, e))?;
        }

        Ok((mode, existing))
    }

    fn prefix_matches(
        &self,
        src_file: &mut fs::File,
        existing: u64,
        mode: Partial,
    ) -> Result<bool, Failure> {
        let Self { src, dst, ctx, .. } = *self;
        #[cfg(test)]
        if let Some(failure) = test_faults::comparing_fails(src) {
            return Err(failure);
        }
        // Resume only a verified prefix. A reused operation ID or a
        // short write cannot silently splice stale bytes into a move.
        count(Op::Open, dst);
        let mut partial =
            fs::File::open(dst).map_err(|e| Failure::io("Inspect resume prefix", dst, e))?;
        let chunk = crate::transfer_staging::VERIFY_CHUNK;
        let mut left = PooledBuffer::acquire(chunk);
        let mut right = PooledBuffer::acquire(chunk);
        let mut remaining = existing;
        while remaining > 0 {
            ctx.progress.check_cancelled()?;
            count(Op::Read, src);
            count(Op::Read, dst);
            let length = remaining.min(chunk as u64) as usize;
            src_file
                .read_exact(&mut left.as_mut_slice()[..length])
                .map_err(|e| Failure::io("Read source prefix", src, e))?;
            partial
                .read_exact(&mut right.as_mut_slice()[..length])
                .map_err(|e| Failure::io("Read resume prefix", dst, e))?;
            if left[..length] != right[..length] {
                if mode == Partial::Compare {
                    return Err(Failure::new(
                        "Temporary destination does not match the source prefix",
                        false,
                    ));
                }
                // A kept file under the pass's name that does not
                // hold the source's bytes: written again.
                return Ok(false);
            }
            remaining -= length as u64;
        }

        Ok(true)
    }

    fn reopen_writer(
        &self,
        mode: Partial,
        staged_identity: Option<sumafile_transfer::staging::FileIdentity>,
    ) -> Result<fs::File, Failure> {
        let dst = self.dst;
        // An existing zero-byte, operation-owned partial is a valid resume point too.
        count(Op::Open, dst);
        let open = || fs::OpenOptions::new().write(true).open(dst);
        let file = match open() {
            // A complete file that was kept has its source's attributes
            // by now, and a read-only one opens for no writing.
            Err(error)
                if error.kind() == std::io::ErrorKind::PermissionDenied
                    && matches!(mode, Partial::Kept { .. })
                    && make_writable(dst, staged_identity)? =>
            {
                open()
            }
            opened => opened,
        }
        .map_err(|e| Failure::io("Open temporary destination", dst, e))?;
        if staged_identity.is_some() {
            check_reopened_writer(
                crate::transfer_staging::open_file_identity(&file),
                dst,
                staged_identity,
            )?;
        }

        Ok(file)
    }

    fn resume(
        &self,
        src_file: &mut fs::File,
        open_error: std::io::Error,
        staged_identity: Option<sumafile_transfer::staging::FileIdentity>,
        mut checkpoints: Option<&mut Checkpointer<'_>>,
    ) -> Result<AttemptStage, Failure> {
        let Self {
            dst,
            partial,
            file_len,
            ..
        } = *self;
        let on_drive = self.partial_length(open_error, staged_identity.is_some())?;
        let (mode, existing) = self.checked_prefix(src_file, on_drive, checkpoints.as_deref())?;
        let mut file = self.reopen_writer(mode, staged_identity)?;
        let mut ranged = None;
        // A file that was written in several streams reaches as far as
        // its furthest stream wrote, with holes below that, and its
        // record says how far each stream got. With a
        // checkpoint that is trusted, and settings and drives that still
        // copy in streams, each goes on where it stopped. Otherwise the
        // file goes on in one stream from its first gap: the ranges are
        // taken back first, and what lay after the gap is written again.
        let noted = checkpoints
            .as_deref()
            .map(Checkpointer::kept_ranges)
            .unwrap_or_default();
        if !noted.is_empty() && mode != Partial::Discard {
            let by_ranges = matches!(
                mode,
                Partial::Kept {
                    proof: Proof::Trusted,
                    ..
                }
            ) && super::checkpoint::ranges_go_on(&noted, file_len, on_drive)
                && self.in_streams();
            if by_ranges {
                ranged = Some(noted);
            } else if let Some(checkpoints) = checkpoints.as_deref_mut() {
                checkpoints.end_ranges()?;
            }
        }

        self.cut_partial(&file, mode, ranged.is_some(), checkpoints.as_deref_mut())?;
        // A kept file that was compared is the pass's from here on,
        // whatever its identity on the volume was: its bytes are the
        // source's, or it was emptied just now to be written again. So
        // is one that an earlier try emptied without getting this far.
        // Only now, with the record cut: before, the record would have
        // vouched for bytes that nobody had found to be the source's.
        let compared = match partial {
            Partial::Kept { proof, .. } => proof != Proof::Trusted,
            _ => false,
        };
        let emptied = mode == Partial::Discard
            && checkpoints
                .as_deref()
                .is_some_and(Checkpointer::awaits_proof);
        if compared || emptied {
            if let Some(checkpoints) = checkpoints {
                checkpoints.proven();
            }
        }

        // A prefix checked against a reopened source can change while the
        // suffix is being written. Read it back again after the flush.
        let blocks_from = match mode {
            Partial::Kept {
                at,
                proof: Proof::Fingerprints,
            } => at,
            _ => 0,
        };
        file.seek(SeekFrom::Start(existing))
            .map_err(|e| Failure::io("Seek temporary destination", dst, e))?;
        if existing == 0 {
            self.preallocate(&file);
        }
        Ok(AttemptStage {
            file,
            offset: existing,
            ranges: ranged,
            blocks_from,
        })
    }

    fn cut_partial(
        &self,
        file: &fs::File,
        mode: Partial,
        ranged: bool,
        mut checkpoints: Option<&mut Checkpointer<'_>>,
    ) -> Result<(), Failure> {
        let dst = self.dst;
        // The record first, then the file: the checkpoints after the
        // place the file is cut at are taken back before it is cut, so
        // that the record never says more than the file holds.
        if let (Partial::Kept { at, .. }, false) = (mode, ranged) {
            if let Some(checkpoints) = checkpoints.as_deref_mut() {
                checkpoints.cut(at)?;
            }
            // What lies after the checkpoint is written again.
            count(Op::Set, dst);
            crash_point(Op::Set, dst);
            file.set_len(at)
                .map_err(|e| Failure::io("Cut temporary destination", dst, e).restart_file())?;
        }
        if mode == Partial::Discard {
            if let Some(checkpoints) = checkpoints {
                checkpoints.cut(0)?;
            }
            count(Op::Set, dst);
            crash_point(Op::Set, dst);
            #[cfg(test)]
            if test_faults::emptying_fails(dst) {
                return Err(Failure::new(
                    format!("Injected failure to empty [{}]", dst.display()),
                    true,
                )
                .restart_file());
            }
            // Still in doubt when this fails, so the attempt after it
            // empties the file too.
            file.set_len(0)
                .map_err(|e| Failure::io("Empty temporary destination", dst, e).restart_file())?;
        }

        Ok(())
    }

    /// Offload uses explicit offsets. Restore both cursors for the local
    /// writer and the subsequent checkpoint even on a short response.
    fn server_offset(
        &self,
        src_file: &mut fs::File,
        dst_file: &mut fs::File,
        resume_from: u64,
    ) -> Result<u64, Failure> {
        let Self {
            src,
            dst,
            ctx,
            file_len,
            completed_bytes,
            ..
        } = *self;
        if self.verify_checksum
            || !ctx.policy.server_side_copy
            || ctx.policy.inplace
            || file_len.saturating_sub(resume_from) < ON_ITS_SERVER_FROM
        {
            return Ok(resume_from);
        }
        let Some(server) = server_of_both(src, dst, ctx) else {
            return Ok(resume_from);
        };
        let root = |path: &Path| {
            super::drives::root_of(path)
                .unwrap_or_else(|| path.parent().unwrap_or(path).to_path_buf())
        };
        let route = ctx.progress.task.server_copy_route(root(src), root(dst));

        if route.server_copy_refused() {
            return Ok(resume_from);
        }
        let upto = copy_file_on_its_server(
            server,
            &route,
            src_file,
            dst_file,
            src,
            dst,
            ctx,
            completed_bytes,
            resume_from,
            file_len,
        )?;
        // The requests named their offsets; the two handles stand
        // where they stood. The ordinary copy goes on at `upto`.
        src_file
            .seek(SeekFrom::Start(upto))
            .map_err(|e| Failure::io("Resume source", src, e))?;
        dst_file
            .seek(SeekFrom::Start(upto))
            .map_err(|e| Failure::io("Seek temporary destination", dst, e))?;

        Ok(upto)
    }

    #[cfg(all(test, windows))]
    fn native_trial(
        &self,
        mode: &str,
        src_file: &mut fs::File,
        dst_file: &mut fs::File,
    ) -> Result<Option<u64>, Failure> {
        let Self {
            dst,
            ctx,
            file_len,
            buffer_size,
            ..
        } = *self;
        let written = super::native_trials::write(
            mode,
            src_file,
            dst_file,
            dst,
            file_len,
            buffer_size,
            |_, bytes| {
                ctx.progress.task.wait_while_paused(ctx.progress.cancel);
                ctx.progress
                    .check_cancelled()
                    .map_err(std::io::Error::other)?;
                if let Some(limiter) = ctx.progress.rate_limit {
                    limiter
                        .wait(bytes, ctx.progress.cancel)
                        .map_err(std::io::Error::other)?;
                }
                Ok(())
            },
        );
        match written {
            Ok(bytes) => {
                ctx.progress.wrote(bytes);
                println!("SUMAFILE_NATIVE_ROUTE {mode}");
                Ok(Some(bytes))
            }
            Err(error) => {
                ctx.progress.check_cancelled()?;
                println!("SUMAFILE_NATIVE_FALLBACK {mode}: {error}");
                crash_point(Op::Set, dst);
                dst_file
                    .set_len(0)
                    .and_then(|()| dst_file.seek(SeekFrom::Start(0)))
                    .and_then(|_| src_file.seek(SeekFrom::Start(0)))
                    .map_err(|e| {
                        Failure::io("Reset native trial staging", dst, e).restart_file()
                    })?;
                Ok(None)
            }
        }
    }

    fn write_contents(
        &self,
        source: &mut AttemptSource,
        stage: &mut AttemptStage,
        stream_hasher: &mut ContentHasher,
        mut checkpoints: Option<&mut Checkpointer<'_>>,
        native: Option<&str>,
    ) -> Result<u64, Failure> {
        let Self {
            src,
            dst,
            ctx,
            completed_bytes,
            file_len,
            buffer_size,
            partial,
            ..
        } = *self;
        let src_file = &mut source.file;
        let dst_file = &mut stage.file;
        let resume_from = self.server_offset(src_file, dst_file, stage.offset)?;
        #[cfg(test)]
        super::bench::count_reuse(stage.offset, resume_from.saturating_sub(stage.offset));
        stage.offset = resume_from;
        if let Some(checkpoints) = checkpoints.as_deref_mut() {
            checkpoints.writes_to(dst_file, resume_from);
        }
        let remaining = file_len.saturating_sub(resume_from);
        let multi_streams = ctx.policy.budgeted_streams(ctx.network);
        let multistream_eligible =
            stage.ranges.is_some() || (resume_from == 0 && self.in_streams());
        #[cfg(all(test, windows))]
        if let Some(mode) = native {
            if let Some(bytes) = self.native_trial(mode, src_file, dst_file)? {
                return Ok(bytes);
            }
        }
        #[cfg(not(all(test, windows)))]
        let _ = native;
        #[cfg(all(windows, feature = "durable-transfers"))]
        if engine_sparse(&source.initial) {
            // Keep the sequential reader, including its checksum, cancellation,
            // checkpoint and progress accounting over the full logical file.
            // Only skip writes beyond EOF. A retained suffix is not a hole.
            let size = dst_file
                .metadata()
                .map_err(|e| Failure::io("Inspect sparse staging file", dst, e))?
                .len();
            if size != resume_from || stage.ranges.is_some() || !self.verify_checksum {
                return Err(Failure::new("Cannot verify sparse staging offset", false));
            }
            count(Op::Set, dst);
            crash_point(Op::Set, dst);
            if !set_sparse(dst_file, true) {
                return Err(Failure::new("Cannot mark the copy as sparse", false));
            }
            return copy_file_stream_with_hash(
                src_file,
                &mut SparseWriter {
                    file: dst_file,
                    destination: dst,
                    pass: ctx.operation_id,
                },
                src,
                dst,
                ctx,
                completed_bytes,
                resume_from,
                file_len,
                buffer_size,
                (resume_from == 0).then_some(stream_hasher),
                checkpoints,
            );
        }
        // "Bypass the Windows cache for large files": a large file that is
        // copied from its first byte. A drive that refuses is copied to the
        // ordinary way, below.
        // Not after a try that left the file's bytes in doubt (`Discard`): a
        // write the drive refused past the cache would be refused again, and
        // the ordinary copy is what is left to try.
        if ctx.policy.direct_io
            && resume_from == 0
            && partial != Partial::Discard
            && file_len >= past_the_cache_from(dst)
        {
            if let Some(copied) = copy_file_past_the_cache(
                dst_file,
                src_file,
                &source.initial,
                src,
                dst,
                ctx,
                completed_bytes,
                file_len,
                buffer_size,
                self.verify_checksum.then_some(&mut *stream_hasher),
                checkpoints.as_deref_mut(),
            )? {
                return Ok(copied);
            }
        }

        if multistream_eligible {
            return copy_file_multistream(
                src_file,
                src,
                dst,
                dst_file,
                ctx,
                completed_bytes,
                file_len,
                buffer_size,
                multi_streams,
                stage.ranges.as_deref(),
                checkpoints,
            );
        }
        let hash = (self.verify_checksum && resume_from == 0).then_some(stream_hasher);
        if remaining > buffer_size as u64 {
            copy_file_overlapped_with_hash(
                src_file,
                dst_file,
                src,
                dst,
                ctx,
                completed_bytes,
                resume_from,
                file_len,
                buffer_size,
                hash,
                checkpoints,
            )
        } else {
            copy_file_stream_with_hash(
                src_file,
                dst_file,
                src,
                dst,
                ctx,
                completed_bytes,
                resume_from,
                file_len,
                buffer_size,
                hash,
                checkpoints,
            )
        }
    }

    fn hash_source(&self, source: &mut fs::File) -> Result<[u8; 32], Failure> {
        let src = self.src;
        // One more read of every byte of the source.
        count(Op::Read, src);
        hash_file_contents(source).map_err(|e| {
            verify_failure(e, |e| {
                Failure::new(format!("Hash source [{}]: {e}", src.display()), false)
            })
        })
    }

    #[inline]
    fn content_proof(
        &self,
        src_file: &mut fs::File,
        stream_hasher: ContentHasher,
        resume_from: u64,
        checkpointed: bool,
    ) -> Result<ContentProof, Failure> {
        let Self {
            src,
            final_path,
            ctx,
            verify_checksum,
            ..
        } = *self;
        // A file that went on from a checkpoint is verified by its blocks: each
        // is read back from the drive and compared with the fingerprint taken
        // when it was read from the source. That needs no hash of the whole
        // source, which would be one more read of every byte of it. A move
        // deletes its source and knows it by that hash, so it reads it as before.
        // A resumed cloud copy also needs a whole-file fingerprint to
        // corroborate an ambiguous response to the final rename.
        let by_blocks = verify_checksum
            && resume_from > 0
            && checkpointed
            && !super::cloud::matches(&ctx.policy, src, final_path)
            && ctx.progress.operation_type != "move";

        let hash = if !verify_checksum {
            None
        } else if resume_from == 0 {
            Some(stream_hasher.finish())
        } else if by_blocks {
            None
        } else {
            Some(self.hash_source(src_file)?)
        };
        Ok(ContentProof { hash, by_blocks })
    }

    fn finish_writes(
        &self,
        stage: &AttemptStage,
        checkpoints: Option<&mut Checkpointer<'_>>,
    ) -> Result<(), Failure> {
        let Self {
            dst,
            ctx,
            file_len,
            flush,
            ..
        } = *self;
        // The checksum is of what the file holds once every write has reached
        // the drive, so Checksum flushes whatever the flush setting says: a
        // write the system reports as failed only later is caught here instead
        // of after the file was verified from memory.
        if flush {
            let unflushed = checkpoints
                .as_deref()
                .map_or(file_len.saturating_sub(stage.offset), |checkpoints| {
                    checkpoints.unflushed(file_len)
                });
            let saving = ctx.progress.saving();
            let began = Instant::now();
            count(Op::Flush, dst);
            crash_point(Op::Flush, dst);
            let flushed = measured!(Flush, stage.file.sync_all());
            ctx.progress.task.record_io(IoPhase::Flush, began.elapsed());
            flushed.map_err(|e| {
                Failure::io("Finalize temporary destination", dst, e).restart_file()
            })?;
            drop(saving);
            log_flush(
                "Flush at the end of a file",
                dst,
                unflushed,
                began.elapsed(),
            );
        }
        // Every byte is written, and on the drive if the file was flushed just
        // now: a file that then fails its check or its rename is not written
        // again.
        if let Some(checkpoints) = checkpoints {
            checkpoints.complete(file_len, flush);
        }
        #[cfg(test)]
        test_faults::after_write(dst);
        #[cfg(test)]
        if let Some(failure) = test_faults::injected_failure(dst) {
            return Err(failure);
        }

        Ok(())
    }

    // Verified before the attributes are applied: a copy that is read-only
    // by then could not be opened for writing by the attempt that follows a
    // mismatch.
    fn verify(
        &self,
        src_file: &mut fs::File,
        stage: &AttemptStage,
        proof: &ContentProof,
        checkpoints: Option<&Checkpointer<'_>>,
    ) -> Result<(), Failure> {
        let Self {
            dst, ctx, file_len, ..
        } = *self;
        let _verify_time = ctx.progress.task.time_io(IoPhase::Verify);
        #[cfg(test)]
        test_faults::about_to_verify(dst);
        #[cfg(test)]
        let _verification = super::bench::phase(super::bench::Phase::Verify);
        let mismatch = || {
            Failure::new(
                format!(
                    "Destination checksum mismatch after transfer [{}]",
                    dst.display()
                ),
                true,
            )
            .restart_file()
        };
        let unreadable = |e: String| {
            verify_failure(e, |e| {
                Failure::new(
                    format!("Verify destination checksum [{}]: {e}", dst.display()),
                    true,
                )
            })
        };
        // Read back past the Windows cache, which would answer from the
        // pages this copy left in memory whatever the drive took.
        let mut verified = None;
        // A move deletes its source next, so it is not verified by its
        // blocks: they say that the kept part holds what was read from the
        // source then, not what the source holds now. A source whose copied
        // part changed since, to the same length and time, would be deleted
        // with the old bytes at the destination. The whole destination is
        // compared with the hash of the source as it is, which a move has.
        if proof.by_blocks {
            let blocks = checkpoints.map(Checkpointer::blocks).unwrap_or_default();
            let read = crate::transfer_staging::verify_blocks(dst, &blocks, stage.blocks_from)
                .map_err(unreadable)?;
            if read.differs {
                return Err(mismatch());
            }
            // Short of the file's end, a block has no fingerprint (a line
            // of the record could not be written): the whole file is
            // compared instead, below.
            if read.good >= file_len {
                verified = Some(read.read_back);
            }
        }
        let read_back = match verified {
            Some(read_back) => read_back,
            None => {
                let source_hash = match proof.hash {
                    Some(hash) => hash,
                    None => self.hash_source(src_file)?,
                };
                let (dst_hash, read_back) =
                    crate::transfer_staging::hash_file_from_disk(dst).map_err(unreadable)?;
                if dst_hash != source_hash {
                    return Err(mismatch());
                }
                read_back
            }
        };
        if cfg!(windows)
            && read_back == crate::transfer_staging::ReadBack::ThroughCache
            && ctx.progress.task.first_read_back_through_cache()
        {
            log::warn!(
                "This transfer's copies are verified through the Windows cache, which the drive does not let a read bypass; the first such file is [{}]",
                dst.display()
            );
        }

        Ok(())
    }
}

fn apply_attempt_metadata(
    dst: &Path,
    dst_file: &fs::File,
    source_after: &fs::Metadata,
) -> Result<(), Failure> {
    // The source's times and its read-only, hidden and system attributes in
    // one call on the handle already held, which also clears the Hidden
    // attribute of a partial file whose source is not hidden.
    // Every byte is written and verified by now; a target that refuses
    // timestamp or attribute updates (some SMB and FAT volumes) gets the same
    // treatment as directories: keep the file, log the loss.
    count(Op::Query, dst);
    count(Op::Set, dst);
    crash_point(Op::Set, dst);
    if let Err(error) =
        simplefile_core::file_ops::apply_basic_metadata_to_handle(dst_file, source_after)
    {
        check_visibility(source_after, dst_file, dst)?;
        log::warn!(
            "Could not preserve file metadata for {}: {error}",
            dst.display()
        );
    }

    Ok(())
}

#[cfg(test)]
mod attempt_tests {
    use super::super::kept::{assert_same, bytes_of, written, Copying, MIB};
    use super::test_faults;
    use sumafile_transfer::ops::{Counter, Op};

    #[cfg(all(windows, feature = "durable-transfers"))]
    #[test]
    fn isolated_copy_does_not_reopen_or_reschedule_a_failed_writer() {
        let job = Copying::new("isolated_retry");
        let name = "isolated-single-attempt.bin";
        let source = job.source(name, 4097);
        // A second attempt (at either level) would succeed.
        test_faults::at_offset(name, 0, 1, test_faults::At::write_fails_for_now());
        let failed = super::super::copy_staged_file(
            source.to_string_lossy().into_owned(),
            job.out().to_string_lossy().into_owned(),
            super::super::generate_transfer_operation_id(),
            Default::default(),
            &|_| {},
        )
        .expect_err("single-use engine writer was retried");
        assert_eq!(failed.outcome.failed.len(), 1);
        assert!(failed.outcome.failed[0].error.contains("Injected failure"));
        assert!(!job.there(name).exists());
        assert_same(source, &bytes_of(4097));
    }

    #[cfg(all(windows, feature = "durable-transfers"))]
    #[test]
    fn isolated_copy_never_publishes_by_name_after_a_handle_refusal() {
        use crate::transfer_journal::StagingLease;
        use std::fs::{self, File};
        use std::io::Write;

        for fault in ["missing", "unguarded", "wrong-file", "no-delete-access"] {
            let job = Copying::new("isolated_publication");
            let source = job.source("original", 127);
            let target = job.there("original");
            let stage = job.there(".original.001.sumafile-partial");
            let mut lease =
                StagingLease::begin(source.to_str().unwrap(), &target, &stage, false).unwrap();
            let mut file = lease.take_staged_file().unwrap();
            file.write_all(b"verified").unwrap();
            let handle = match fault {
                "missing" => None,
                "unguarded" => Some(file),
                "wrong-file" => Some(File::open(&source).unwrap()),
                _ => {
                    // This is the correct file. Its name could be moved,
                    // but the handle does not authorize renaming it.
                    drop(file);
                    Some(File::open(&stage).unwrap())
                }
            };
            let result =
                super::publish_engine_copy(&mut lease, handle, &target, fault != "unguarded");
            let Err(error) = result else {
                panic!("published after {fault}");
            };
            assert!(error.is_uncertain_destination());
            assert!(!target.exists());
            assert_eq!(fs::read(stage).unwrap(), b"verified");
            assert_same(source, &bytes_of(127));
        }
    }

    #[test]
    fn a_resumed_cloud_copy_reconciles_a_lost_reply_using_the_whole_source() {
        let job = Copying::new("resume_cloud");
        let mut policy = Copying::verified();
        policy.mounted_cloud_folders = job.out().to_string_lossy().into_owned();
        let name = "resumed-cloud.bin";
        let src = job.stop_at_with(name, 4 * MIB, 2 * MIB, policy.clone());
        test_faults::lose_first_rename_reply(&job.out());

        let (outcome, updates) = job.retry(&[&src], policy);
        let receipts = outcome.unwrap();
        assert_eq!(receipts.len(), 1);
        assert!(receipts[0].revision.is_none());
        assert!(receipts[0].changes.as_ref().unwrap().files.is_empty());
        assert_eq!(written(&updates), 2 * MIB);
        assert_same(&src, &bytes_of(4 * MIB));
        assert_same(job.there(name), &bytes_of(4 * MIB));
        assert!(job.left().is_empty());
    }

    #[test]
    fn a_verified_copy_reads_the_source_once_and_resumes_only_the_suffix() {
        for prefix in [0, 2 * MIB] {
            let job = Copying::new("resume_source_counts");
            let name = "resume-counts.bin";
            let policy = Copying::verified();
            let len = 4 * MIB;
            let src = if prefix == 0 {
                job.source(name, len)
            } else {
                job.stop_at_with(name, len, prefix, policy.clone())
            };
            let source = Counter::under(&job.root.join("src"));
            let buffer = policy.buffer_size_kib as u64 * 1024;
            let (outcome, updates) = if prefix == 0 {
                job.copy(&[&src], policy)
            } else {
                job.retry(&[&src], policy)
            };
            outcome.unwrap();
            assert_eq!(source.counts().get(Op::Open), 1);
            assert_eq!(written(&updates), len - prefix);
            assert_eq!(source.counts().get(Op::Read), (len - prefix) / buffer);
            assert_same(job.there(name), &bytes_of(len));
            assert!(job.left().is_empty());
        }
    }
}

/// The failure for what a read that verifies a file answered. One that
/// ended because the task was cancelled is a cancellation: not a file that
/// could not be read, which would be tried again, nor one that differs.
/// Any other answer is `failure`'s.
fn verify_failure(error: String, failure: impl FnOnce(String) -> Failure) -> Failure {
    if error == crate::transfer_reliability::CANCELLED_MESSAGE {
        Failure::cancelled()
    } else {
        failure(error)
    }
}

/// Stages a file again for this PC to copy, after its server failed in a way
/// that leaves in doubt what it may still write: the partial file named in
/// its request is deleted, and the file gets a new partial name and record.
/// A partial that cannot be deleted yet keeps its lease, and the failure is
/// tried again like any other.
fn restage_for_client(
    lease: &mut Option<crate::transfer_journal::StagingLease>,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext,
    resumable: Option<&sumafile_transfer::resume::Header>,
    moved: Option<u64>,
) -> Result<PathBuf, Failure> {
    #[cfg(test)]
    test_faults::before_restaging_hook(dst);
    if let Some(owner) = lease.take() {
        if let Err((kept, error)) = ctx
            .progress
            .task
            .measure_io(IoPhase::Cleanup, || owner.abort_or_keep())
        {
            *lease = kept.map(|kept| *kept);
            return Err(Failure::new(
                format!(
                    "Could not delete the partial file the file server was asked to write [{}]: {error}",
                    dst.display()
                ),
                true,
            ));
        }
    }
    let staged = staging_path_for(dst, &format!("{}-client", ctx.operation_id))?;
    let _create = ctx.progress.task.time_io(IoPhase::Create);
    let fresh = match resumable {
        Some(header) => crate::transfer_journal::StagingLease::begin_resumable(
            &src.to_string_lossy(),
            dst,
            &staged,
            moved,
            header.clone(),
        )
        .map(|lease| lease.in_list(ctx.records.list())),
        None => ctx
            .records
            .begin(&src.to_string_lossy(), dst, &staged, moved),
    }
    .map_err(|error| {
        Failure::new(
            format!(
                "Could not stage the file again to copy it through this PC [{}]: {error}",
                dst.display()
            ),
            true,
        )
    })?;
    *lease = Some(fresh);
    Ok(staged)
}

/// An EFS-encrypted source is never written as plaintext. A staging file its
/// folder did not encrypt is encrypted while it is still empty, with no
/// handle open on it (EncryptFile needs the file to itself), and opened again
/// with the access it had. Where that cannot be, the file fails, and only it:
/// the rest of the transfer goes on.
#[cfg(windows)]
pub(super) fn keep_encrypted(
    src: &Path,
    dst: &Path,
    source: &fs::Metadata,
    first_open: std::io::Result<fs::File>,
    ours: Option<sumafile_transfer::staging::FileIdentity>,
) -> Result<std::io::Result<fs::File>, Failure> {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED;
    if source.file_attributes() & FILE_ATTRIBUTE_ENCRYPTED == 0 {
        return Ok(first_open);
    }
    let attributes = match &first_open {
        Ok(file) => file.metadata(),
        Err(_) => fs::symlink_metadata(dst),
    }
    .map_err(|error| Failure::io("Inspect destination encryption", dst, error))?;
    if attributes.file_attributes() & FILE_ATTRIBUTE_ENCRYPTED != 0 {
        return Ok(first_open);
    }
    #[cfg(feature = "durable-transfers")]
    if crate::local_copy::active() {
        // EncryptFileW requires closing the guarded handle and operates by
        // name. Only an already encrypted stage can receive these bytes.
        return Err(Failure::new(
            "An encrypted source requires an encrypted output folder",
            false,
        ));
    }
    let refused = match first_open {
        Ok(file) if attributes.len() == 0 => match encrypt_staged(file, dst) {
            Ok(file) => return Ok(Ok(file)),
            Err(refused) => refused,
        },
        Ok(_) => EncryptRefused::Cannot("the file there is not empty".to_string()),
        // An earlier try's file, still empty: another program held it while
        // it was to be encrypted. When it is the file this copy's record
        // claimed (`ours`), under a partial name or written directly under its
        // final one, it holds nothing in plaintext: it is encrypted now and
        // this try writes it from its first byte.
        Err(_) if attributes.is_file() && attributes.len() == 0 && ours.is_some() => {
            match open_for_its_id(dst) {
                Ok(file) if sumafile_transfer::staging::file_id_from_handle(&file) == ours => {
                    match encrypt_staged(file, dst) {
                        Ok(file) => return Ok(Ok(file)),
                        Err(refused) => refused,
                    }
                }
                Ok(_) => EncryptRefused::Cannot(
                    "an empty file this copy did not make is there".to_string(),
                ),
                Err(error) => EncryptRefused::Cannot(format!(
                    "the empty copy from an earlier try could not be opened ({error})"
                )),
            }
        }
        Err(_) => EncryptRefused::Cannot(
            "an unencrypted partial copy from an earlier try is there".to_string(),
        ),
    };
    Err(encryption_failure(src, dst, refused))
}

/// Whether `dst` is a partial file's name, which only this task writes.
#[cfg(windows)]
fn is_partial_name(dst: &Path) -> bool {
    dst.file_name()
        .and_then(|name| name.to_str())
        .is_some_and(|name| name.ends_with(".sumafile-partial"))
}

/// Opens an earlier try's empty file for its file ID, with attribute access
/// only: `encrypt_staged` closes it before it encrypts the file.
#[cfg(windows)]
fn open_for_its_id(dst: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    const FILE_READ_ATTRIBUTES: u32 = 0x0080;
    count(Op::Open, dst);
    fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .open(dst)
}

/// Why the new copy of an encrypted file could not be encrypted.
#[cfg(windows)]
enum EncryptRefused {
    /// Another program (an antivirus) still had it open after the retries.
    InUse(std::io::Error),
    /// The destination cannot encrypt it, or something else stopped it.
    Cannot(String),
}

/// The failure of an encrypted file whose new copy could not be encrypted:
/// busy, and tried again later, while another program holds it; otherwise
/// the file fails, and only it, without being written as plaintext.
#[cfg(windows)]
fn encryption_failure(src: &Path, dst: &Path, refused: EncryptRefused) -> Failure {
    match refused {
        EncryptRefused::InUse(error) => Failure::io(
            "Encrypt the new copy, which another program had open; it was not written",
            dst,
            error,
        ),
        EncryptRefused::Cannot(reason) => Failure::new(
            format!(
                "The destination would store an encrypted file as plaintext: {reason}. It was not written there. Choose an encrypted destination, such as a folder on an NTFS drive of this PC [{}]",
                src.display()
            ),
            false,
        ),
    }
}

/// Encrypts the empty staging file `file` is open on, at `dst`, and opens it
/// again: the same file, empty and encrypted, with the access it was made
/// with.
#[cfg(windows)]
fn encrypt_staged(file: fs::File, dst: &Path) -> Result<fs::File, EncryptRefused> {
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use windows_sys::Win32::Storage::FileSystem::{EncryptFileW, FILE_ATTRIBUTE_ENCRYPTED};
    const FILE_FLAG_SEQUENTIAL_SCAN: u32 = 0x0800_0000;
    const GENERIC_WRITE: u32 = 0x4000_0000;
    const DELETE: u32 = 0x0001_0000;
    let cannot = |reason: String| EncryptRefused::Cannot(reason);
    // Windows encrypts a file on a FAT or exFAT drive by writing it anew,
    // with a new ID: the copy's record would no longer know its own file.
    // Such a drive counts as one that cannot encrypt, as the docs say.
    if sumafile_transfer::staging::renumbers_files(&file) {
        return Err(cannot(
            "it is a FAT or exFAT drive, where an encrypted file gets a new identity that a transfer cannot keep track of".into(),
        ));
    }
    let id = sumafile_transfer::staging::file_id_from_handle(&file)
        .ok_or_else(|| cannot("its file ID could not be read".into()))?;
    let partial = is_partial_name(dst);
    drop(file);
    let wide: Vec<u16> = dst.as_os_str().encode_wide().chain(Some(0)).collect();
    const TRIES: u32 = 5;
    for attempt in 1..=TRIES {
        crash_point(Op::Set, dst);
        if unsafe { EncryptFileW(wide.as_ptr()) } != 0 {
            break;
        }
        let error = std::io::Error::last_os_error();
        // Another program (an antivirus) may open the file once it is closed.
        if error.raw_os_error() == Some(32) {
            if attempt < TRIES {
                std::thread::sleep(Duration::from_millis(50));
                continue;
            }
            return Err(EncryptRefused::InUse(error));
        }
        return Err(cannot(format!("it cannot encrypt files ({error})")));
    }
    count(Op::Open, dst);
    let mut options = fs::OpenOptions::new();
    options.custom_flags(FILE_FLAG_SEQUENTIAL_SCAN);
    if partial {
        // The lease's access: the partial file gets its name through it.
        options.access_mode(GENERIC_WRITE | DELETE);
    } else {
        options.write(true);
    }
    let reopened = options.open(dst).map_err(|e| {
        cannot(format!(
            "it could not be opened again after it was encrypted ({e})"
        ))
    })?;
    if sumafile_transfer::staging::file_id_from_handle(&reopened) != Some(id) {
        return Err(cannot(
            "another file took its place while it was encrypted".to_string(),
        ));
    }
    let meta = reopened.metadata().map_err(|e| cannot(e.to_string()))?;
    if meta.len() != 0 || meta.file_attributes() & FILE_ATTRIBUTE_ENCRYPTED == 0 {
        return Err(cannot("it was not encrypted".to_string()));
    }
    Ok(reopened)
}

/// Gives the copy the source's alternate data streams (the mark Windows puts
/// on a downloaded file, which makes Windows ask before the file is run, and
/// whatever else programs keep beside a file's bytes) and its extended
/// attributes before publication. Both copies and moves require explicit
/// consent when the destination cannot store them. A locked stream, read
/// failure or verification mismatch must never silently strip metadata.
/// Consent is checked against the final destination, not the staging name.
#[cfg(windows)]
fn copy_alternate_streams(
    source: &fs::File,
    src: &Path,
    destination: &fs::File,
    dst: &Path,
    sync: bool,
    verify: bool,
    (task, final_path): (&sumafile_transfer::task::Task, &Path),
) -> Result<(), Failure> {
    count(Op::Query, src); // NT extended attributes
    count(Op::Query, src); // named data streams
    #[cfg(test)]
    if test_faults::streams_unsupported(final_path) {
        return metadata_not_copied(
            src,
            final_path,
            simplefile_core::file_ops::StreamsNotCopied::Unsupported,
            task,
        )
        .map(|warning| log::warn!("{warning}"));
    }
    match simplefile_core::file_ops::copy_alternate_streams_checked(
        source,
        src,
        destination,
        dst,
        sync,
        verify,
    ) {
        Ok(streams) => {
            task.streams_preserved(src, final_path);
            for _ in 0..streams {
                // Each stream is opened on both sides, read to its end (the
                // last read finds it), emptied, written and, with the file,
                // forced to disk.
                count(Op::Open, src);
                count(Op::Read, src);
                count(Op::Read, src);
                count(Op::Open, dst);
                count(Op::Set, dst);
                count(Op::Write, dst);
                if sync {
                    count(Op::Flush, dst);
                }
            }
            Ok(())
        }
        Err(outcome) => metadata_not_copied(src, final_path, outcome, task)
            .map(|warning| log::warn!("{warning}")),
    }
}

/// What the copy of `src` does when not all of its alternate data streams and
/// extended attributes were copied: `Ok` goes on, with the warning for the
/// service log; `Err` fails the file. See `copy_alternate_streams`.
#[cfg_attr(not(windows), allow(dead_code))]
pub(super) fn metadata_not_copied(
    src: &Path,
    final_path: &Path,
    outcome: simplefile_core::file_ops::StreamsNotCopied,
    task: &sumafile_transfer::task::Task,
) -> Result<String, Failure> {
    use simplefile_core::file_ops::StreamsNotCopied;
    match outcome {
        StreamsNotCopied::Unsupported if !task.record_stream_loss(src, final_path) =>
            Err(Failure::with_kind(
                format!(
                    "Kept [{}] because the destination cannot store its alternate data streams or extended attributes.",
                    src.display()
                ),
                sumafile_transfer::reliability::FailureKind::StreamsUnsupported,
            )),
        StreamsNotCopied::Unsupported => Ok(format!(
            "Approved omission of unsupported streams or extended attributes for {} to {}",
            src.display(), final_path.display()
        )),
        StreamsNotCopied::Failed(error) => Err(Failure::new(
            format!(
                "Copy the alternate data streams or extended attributes of [{}]: {error}",
                src.display()
            ),
            true,
        )),
        StreamsNotCopied::Differs(error) => Err(Failure::new(
            format!(
                "Verify the alternate data streams or extended attributes of [{}]: {error}",
                src.display()
            ),
            true,
        )),
    }
}

/// The writer and checksum see the same immutable source bytes. Only the
/// write itself is timed for tuning. A failed write cannot advance a
/// checkpoint, even if hashing finished first.
fn write_buffer(
    writer: &mut dyn Write,
    dst: &Path,
    ctx: &CopyContext<'_>,
    bytes: &[u8],
    hasher: Option<&mut ContentHasher>,
) -> Result<(), Failure> {
    let mut write = || {
        let started = ctx.progress.write_started(bytes.len());
        count(Op::Write, dst);
        crash_point(Op::Write, dst);
        ctx.progress
            .task
            .measure_io(IoPhase::Write, || measured!(Write, writer.write_all(bytes)))
            .map_err(|e| Failure::io("Write temporary destination", dst, e).restart_file())?;
        ctx.progress.write_finished(started, bytes.len());
        Ok(())
    };
    match hasher {
        Some(hasher) => hasher.update_while(bytes, write),
        None => write(),
    }
}

/// The scoped reader fills a three-slot ring while the caller writes and
/// hashes the previous piece. The reader never waits on a checksum.
#[allow(clippy::too_many_arguments)]
fn copy_file_overlapped_with_hash(
    src_file: &mut fs::File,
    dst_file: &mut fs::File,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    resume_from: u64,
    file_len: u64,
    buffer_size: usize,
    mut hasher: Option<&mut ContentHasher>,
    mut checkpoints: Option<&mut Checkpointer<'_>>,
) -> Result<u64, Failure> {
    let (free_tx, free_rx) = mpsc::sync_channel::<PooledBuffer>(OVERLAPPED_RING_SLOTS);
    let (full_tx, full_rx) =
        mpsc::sync_channel::<Result<(PooledBuffer, usize), Failure>>(OVERLAPPED_RING_SLOTS);
    for _ in 0..OVERLAPPED_RING_SLOTS {
        let _ = free_tx.send(PooledBuffer::acquire(buffer_size));
    }

    let cancel = ctx.progress.cancel;
    // A paused task reads and writes no further buffer.
    let task = ctx.progress.task;
    let mut copied = resume_from;
    let mut next_emit_at = ((resume_from / PROGRESS_BYTE_STEP) + 1) * PROGRESS_BYTE_STEP;
    let mut emitted_at = Instant::now();
    let mut write_result: Result<(), Failure> = Ok(());

    std::thread::scope(|scope| {
        scope.spawn(move || {
            let mut remaining = file_len.saturating_sub(resume_from);
            while remaining > 0 {
                task.wait_while_paused(cancel);
                if cancel.load(Ordering::Relaxed) {
                    let _ = full_tx.send(Err(Failure::new("Operation cancelled", false)));
                    break;
                }
                let Ok(mut buf) = free_rx.recv() else {
                    break;
                };
                let requested = buffer_size.min(usize::try_from(remaining).unwrap_or(usize::MAX));
                count(Op::Read, src);
                match task.measure_io(IoPhase::Read, || {
                    measured!(Read, src_file.read(&mut buf.as_mut_slice()[..requested]))
                }) {
                    Ok(0) => {
                        let _ = full_tx.send(Err(Failure::new(
                            format!("Source became shorter during transfer [{}]", src.display()),
                            false,
                        )));
                        break;
                    }
                    Ok(read) => {
                        remaining = remaining.saturating_sub(read as u64);
                        if full_tx.send(Ok((buf, read))).is_err() {
                            break;
                        }
                    }
                    Err(error) => {
                        let _ = full_tx.send(Err(Failure::io("Read source", src, error)));
                        break;
                    }
                }
            }
        });

        while copied < file_len {
            task.wait_while_paused(cancel);
            if let Err(err) = ctx.progress.check_cancelled() {
                write_result = Err(Failure::new(err, false));
                break;
            }
            #[cfg(test)]
            if let Some(failure) = test_faults::reached(src, copied) {
                write_result = Err(failure);
                break;
            }
            match full_rx.recv() {
                Ok(Ok((buf, read))) => {
                    if let Some(limiter) = ctx.progress.rate_limit {
                        if let Err(err) = limiter
                            .wait(read, ctx.progress.cancel)
                            .map_err(|e| Failure::new(e, false))
                        {
                            write_result = Err(err);
                            break;
                        }
                    }
                    let bytes = &buf[..read];
                    if let Err(failure) =
                        write_buffer(dst_file, dst, ctx, bytes, hasher.as_deref_mut())
                    {
                        write_result = Err(failure);
                        break;
                    }
                    copied = copied.saturating_add(read as u64);
                    let noted = checkpoints.as_deref_mut().map_or(Ok(()), |checkpoints| {
                        checkpoints.wrote(bytes, copied, hasher.as_deref())
                    });
                    let _ = free_tx.send(buf);
                    if let Err(failure) = noted {
                        write_result = Err(failure);
                        break;
                    }
                    if copied >= next_emit_at || emitted_at.elapsed() >= PROGRESS_TIME_STEP {
                        ctx.progress.emit(
                            completed_bytes + copied,
                            src.to_string_lossy().into(),
                            "running",
                            None,
                        );
                        next_emit_at = copied.saturating_add(PROGRESS_BYTE_STEP);
                        emitted_at = Instant::now();
                    }
                }
                Ok(Err(read_failure)) => {
                    write_result = Err(read_failure);
                    break;
                }
                Err(_) => {
                    if copied < file_len {
                        write_result = Err(Failure::new(
                            format!("Source became shorter during transfer [{}]", src.display()),
                            false,
                        ));
                    }
                    break;
                }
            }
        }
        drop(full_rx);
        drop(free_tx);
    });

    write_result?;
    ctx.progress.finalizing(
        completed_bytes.saturating_add(copied),
        src.to_string_lossy().into(),
    );
    ctx.progress.check_cancelled()?;
    dst_file
        .flush()
        .map_err(|e| Failure::io("Flush temporary destination", dst, e))?;
    Ok(copied)
}

/// From this length a file is copied by its server, when it has one: below
/// it, asking the server takes as many round trips as copying the file.
const ON_ITS_SERVER_FROM: u64 = 64 * 1024;

/// The file server both `src` and `dst` are on, when they are on one.
fn server_of_both(
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
) -> Option<&'static dyn sumafile_transfer::server_copy::Server> {
    #[cfg(test)]
    if let Some(server) = test_faults::server_of(src, dst) {
        return Some(server);
    }
    let task = ctx.progress.task;
    let destination = super::drives::server_of(task, dst)?;
    (super::drives::server_of(task, src)? == destination)
        .then(sumafile_transfer::server_copy::windows)
        .flatten()
}

/// Has the server both files are on copy the source's bytes into the
/// destination, from `resume_from`, request by request: sixteen megabytes
/// each, so that the readout moves and Pause and Cancel are not kept
/// waiting. Answers the offset up to which the server copied: `file_len`
/// when it copied all, `resume_from` when it took nothing.
///
/// A server that refuses is not an error: the caller copies the file the
/// ordinary way, and the task asks no server again.
///
/// A file is copied by its server or written by this PC, never both through
/// one handle. Windows learns a file's length from what it writes itself
/// and keeps what it learnt; what a server wrote on its own it may not know
/// of for some seconds. A write after the server's ranges would then be a
/// write past the end of the file as this PC knows it. So a server that
/// stops in the middle of a file fails this attempt, and the next one
/// writes the file from its first byte.
#[allow(clippy::too_many_arguments)]
fn copy_file_on_its_server(
    server: &dyn sumafile_transfer::server_copy::Server,
    route: &sumafile_transfer::task::ServerCopyRoute,
    src_file: &fs::File,
    dst_file: &fs::File,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    resume_from: u64,
    file_len: u64,
) -> Result<u64, Failure> {
    let task = ctx.progress.task;
    let refused = |why: &dyn std::fmt::Display| {
        route.refuse_server_copy();
        log::info!(
            "The file server does not copy [{}] itself ({why}); this transfer copies through this PC from here on",
            src.display()
        );
    };
    count(Op::Query, src);
    let key = match task.measure_io(IoPhase::ServerKey, || server.key(src_file)) {
        Ok(key) => key,
        Err(error) => {
            refused(&error);
            return Ok(resume_from);
        }
    };
    let mut at = resume_from;
    let mut next_emit_at = ((resume_from / PROGRESS_BYTE_STEP) + 1) * PROGRESS_BYTE_STEP;
    let mut emitted_at = Instant::now();
    while at < file_len {
        task.wait_while_paused(ctx.progress.cancel);
        ctx.progress.check_cancelled()?;
        let ranges = sumafile_transfer::server_copy::chunks_with_limit(
            at,
            file_len,
            route.server_copy_ranges(),
            route.range_bytes(),
        );
        let asked: u64 = ranges.iter().map(|range| u64::from(range.length)).sum();
        let paced = usize::try_from(asked).unwrap_or(usize::MAX);
        if let Some(limiter) = ctx.progress.rate_limit {
            limiter.wait(paced, ctx.progress.cancel)?;
        }
        count(Op::Write, dst);
        crash_point(Op::Write, dst);
        let sent = Instant::now();
        let reply = server.copy(dst_file, &key, &ranges);
        if !matches!(reply, Ok(written) if written == asked) {
            task.record_io(IoPhase::ServerUnconfirmed, sent.elapsed());
        }
        match reply {
            Ok(written) if written == asked => {
                task.record_io(IoPhase::ServerCopy, sent.elapsed());
                ctx.progress.wrote(asked);
                at += asked;
            }
            // A server whose limits are lower than the usual ones says
            // "invalid parameter" to sixteen ranges. One is within any
            // limit, and is what the task asks for from now on.
            Err(error) if error.kind() == std::io::ErrorKind::InvalidInput && ranges.len() > 1 => {
                if let Some(limiter) = ctx.progress.rate_limit {
                    limiter.refund(paced);
                }
                route.ask_servers_for_one_range();
                continue;
            }
            Err(error)
                if error.kind() == std::io::ErrorKind::InvalidInput
                    && route.reduce_range(asked) =>
            {
                if let Some(limiter) = ctx.progress.rate_limit {
                    limiter.refund(paced);
                }
                continue;
            }
            unconfirmed => {
                if let Some(limiter) = ctx.progress.rate_limit {
                    limiter.refund(paced);
                }
                match unconfirmed {
                    // The server refused this try's first request, so nothing
                    // it does for it comes later: this PC writes every byte
                    // from `at` itself, through this handle, and what an
                    // earlier try kept before `at` stays.
                    Err(error)
                        if at == resume_from
                            && sumafile_transfer::server_copy::is_refusal(&error) =>
                    {
                        refused(&error);
                        return Ok(at);
                    }
                    Ok(written) => {
                        refused(&format_args!("it answered {written} bytes for {asked}"))
                    }
                    Err(error) => refused(&error),
                }
                return Err(Failure::new(
                    format!(
                        "Unconfirmed server copy [{}] at byte {at}; restarting through this PC",
                        src.display()
                    ),
                    true,
                )
                .through_client());
            }
        }
        if at >= next_emit_at || emitted_at.elapsed() >= PROGRESS_TIME_STEP {
            ctx.progress.emit(
                completed_bytes + at,
                src.to_string_lossy().into(),
                "running",
                None,
            );
            next_emit_at = at.saturating_add(PROGRESS_BYTE_STEP);
            emitted_at = Instant::now();
        }
    }
    // The server's word is checked where one question does it: a file it
    // copied whole has the source's length. Windows knows that length when
    // the last request has been answered (a test on a real share says so).
    count(Op::Query, dst);
    let length = dst_file
        .metadata()
        .map_err(|e| Failure::io("Inspect temporary destination", dst, e))?
        .len();
    if length != file_len {
        route.refuse_server_copy();
        return Err(Failure::new(
            format!(
                "The file server reported a complete copy of [{}], and the copy is {length} bytes of {file_len}; the file has to be written again from its first byte",
                src.display()
            ),
            true,
        )
        .through_client());
    }
    Ok(at)
}

/// From this length a file goes past the Windows cache when the task's
/// policy asks for it (`directIo`).
const PAST_THE_CACHE_FROM: u64 = 64 * 1024 * 1024;

fn past_the_cache_from(_dst: &Path) -> u64 {
    #[cfg(test)]
    if let Some(length) = test_faults::large_from(_dst) {
        return length;
    }
    PAST_THE_CACHE_FROM
}

/// What the thread that reads past the cache hands the one that writes.
enum Piece {
    Bytes(sumafile_transfer::direct_io::AlignedBuffer, usize),
    Failed(Failure),
    /// The source refused the first read through its handle.
    Refused,
}

/// Whether the file behind a second handle is the one behind the first, by
/// what the two say of themselves: where the system tells files apart by a
/// number, that number; and the length and the times.
fn is_the_file_that_was_opened(checked: &fs::Metadata, again: &fs::Metadata) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if (checked.dev(), checked.ino()) != (again.dev(), again.ino()) {
            return false;
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if (checked.creation_time(), checked.last_write_time())
            != (again.creation_time(), again.last_write_time())
        {
            return false;
        }
    }
    checked.len() == again.len() && checked.modified().ok() == again.modified().ok()
}

/// The bytes of a read past the cache that count, with `remaining` bytes of
/// the file still to copy. `None`: the source ended before its length.
///
/// The last read gives what is left of the file, and a read over a network
/// may give less than was asked. Whole sectors are taken as they come: the
/// next read then starts on a sector boundary, as it must. A file that grew
/// gives more than is left; the look at the source that follows the copy
/// catches it.
pub(super) fn piece_of(read: usize, remaining: u64) -> Option<usize> {
    let left = usize::try_from(remaining).unwrap_or(usize::MAX);
    let ended_early = read < left && !read.is_multiple_of(sumafile_transfer::direct_io::ALIGNMENT);
    (read > 0 && !ended_early).then_some(read.min(left))
}

/// Copies a whole file past the Windows cache ("Bypass the Windows cache for
/// large files").
///
/// A large file that goes through the cache fills memory with pages nobody
/// reads again, and pushes out what other programs kept there. Here the
/// file is read through one handle that bypasses the cache and written
/// through another, with a ring of buffers like the ordinary copy's: a
/// thread reads ahead while this one writes.
///
/// Such handles take whole sectors. A file rarely ends on a sector boundary,
/// so what is left of its last sector is written through `dst_file`, the
/// ordinary handle: at no time is the file longer than what was copied of
/// it, which is what a later try and recovery go by.
///
/// `Ok(None)`: a drive gives no such handle, or refused the first read or
/// the first write through it (a drive whose sectors are larger than the
/// buffers are counted in). Nothing was written then, and the caller copies
/// the file the ordinary way.
#[allow(clippy::too_many_arguments)]
fn copy_file_past_the_cache(
    dst_file: &mut fs::File,
    src_file: &fs::File,
    source_checked: &fs::Metadata,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    file_len: u64,
    buffer_size: usize,
    mut hasher: Option<&mut ContentHasher>,
    mut checkpoints: Option<&mut Checkpointer<'_>>,
) -> Result<Option<u64>, Failure> {
    use sumafile_transfer::direct_io::{self, AlignedBuffer, ALIGNMENT};

    #[cfg(test)]
    test_faults::about_to_read_past_the_cache(src);
    let Some(Ok(mut reader)) = direct_io::open_for_reading(src) else {
        return Ok(None);
    };
    // This handle is opened by the path, a moment after the one whose
    // length and times the copy goes by. A program that replaced the file
    // in that moment (an editor saving) must not get its bytes into a copy
    // that is checked against the file that was there: the ordinary copy
    // reads through the handle that was checked.
    let source_identity = crate::transfer_staging::open_file_identity(src_file);
    if source_identity.is_none()
        || reader.identity() != source_identity
        || !reader
            .metadata()
            .is_ok_and(|again| is_the_file_that_was_opened(source_checked, &again))
    {
        return Ok(None);
    }
    let Some(Ok(mut writer)) = direct_io::open_for_writing(dst) else {
        return Ok(None);
    };
    check_reopened_writer(
        writer.identity(),
        dst,
        crate::transfer_staging::open_file_identity(dst_file),
    )?;
    let (free_tx, free_rx) = mpsc::sync_channel::<AlignedBuffer>(OVERLAPPED_RING_SLOTS);
    let (full_tx, full_rx) = mpsc::sync_channel::<Piece>(OVERLAPPED_RING_SLOTS);
    for _ in 0..OVERLAPPED_RING_SLOTS {
        let _ = free_tx.send(AlignedBuffer::new(buffer_size));
    }

    let cancel = ctx.progress.cancel;
    let task = ctx.progress.task;
    let shorter = || {
        Failure::new(
            format!("Source became shorter during transfer [{}]", src.display()),
            false,
        )
    };
    let mut reading_hash = hasher.as_deref_mut();
    let mut copied = 0u64;
    let mut next_emit_at = PROGRESS_BYTE_STEP;
    let mut emitted_at = Instant::now();
    let mut write_result: Result<(), Failure> = Ok(());
    let mut refused = false;

    std::thread::scope(|scope| {
        scope.spawn(move || {
            let mut remaining = file_len;
            while remaining > 0 {
                task.wait_while_paused(cancel);
                if cancel.load(Ordering::Relaxed) {
                    let _ = full_tx.send(Piece::Failed(Failure::new("Operation cancelled", false)));
                    break;
                }
                let Ok(mut buf) = free_rx.recv() else {
                    break;
                };
                count(Op::Read, src);
                // A whole buffer is asked for, which is whole sectors, and
                // the file gives what it has left.
                match task.measure_io(IoPhase::Read, || reader.read(buf.as_mut_slice())) {
                    Ok(got) => {
                        let Some(read) = piece_of(got, remaining) else {
                            // Nothing came: the file ended early. Something
                            // came and ended between two sectors: a share
                            // gave less than was asked, and no further read
                            // past the cache is possible. The next try goes
                            // on from what was written, the ordinary way.
                            let failure = if got == 0 {
                                shorter()
                            } else {
                                Failure::new(
                                    format!(
                                        "Read source [{}]: a read past the Windows cache ended between two sectors",
                                        src.display()
                                    ),
                                    true,
                                )
                            };
                            let _ = full_tx.send(Piece::Failed(failure));
                            break;
                        };
                        if let Some(hasher) = reading_hash.as_deref_mut() {
                            hasher.update(&buf.as_slice()[..read]);
                        }
                        remaining -= read as u64;
                        if full_tx.send(Piece::Bytes(buf, read)).is_err() {
                            break;
                        }
                    }
                    Err(_) if remaining == file_len => {
                        let _ = full_tx.send(Piece::Refused);
                        break;
                    }
                    Err(error) => {
                        let _ = full_tx.send(Piece::Failed(Failure::io("Read source", src, error)));
                        break;
                    }
                }
            }
        });

        while copied < file_len {
            task.wait_while_paused(cancel);
            if let Err(err) = ctx.progress.check_cancelled() {
                write_result = Err(Failure::new(err, false));
                break;
            }
            #[cfg(test)]
            if let Some(failure) = test_faults::reached(src, copied) {
                write_result = Err(failure);
                break;
            }
            match full_rx.recv() {
                Ok(Piece::Bytes(buf, read)) => {
                    if let Some(limiter) = ctx.progress.rate_limit {
                        if let Err(err) = limiter.wait(read, cancel) {
                            write_result = Err(Failure::new(err, false));
                            break;
                        }
                    }
                    let write_started = ctx.progress.write_started(read);
                    let whole = read - read % ALIGNMENT;
                    count(Op::Write, dst);
                    crash_point(Op::Write, dst);
                    if let Err(error) = task.measure_io(IoPhase::Write, || {
                        writer.write_all(&buf.as_slice()[..whole])
                    }) {
                        if copied == 0 {
                            if let Some(limiter) = ctx.progress.rate_limit {
                                limiter.refund(read);
                            }
                            refused = true;
                        } else {
                            // "Invalid parameter" after writes that were
                            // taken is a drive that takes whole buffers and
                            // refuses a shorter one: its sectors are larger
                            // than the buffers are counted in. No fault of
                            // the file's, so it is tried again, and a try
                            // after bytes in doubt goes the ordinary way.
                            let refused_later = error.kind() == std::io::ErrorKind::InvalidInput;
                            let failure = Failure::io("Write temporary destination", dst, error);
                            write_result = Err(if refused_later {
                                Failure::with_kind(failure.message, FailureKind::Retryable)
                            } else {
                                failure
                            }
                            .restart_file());
                        }
                        break;
                    }
                    if whole < read {
                        // What is left of the last sector, through the
                        // handle that takes any length.
                        count(Op::Write, dst);
                        crash_point(Op::Write, dst);
                        let tail = dst_file
                            .seek(SeekFrom::Start(copied + whole as u64))
                            .and_then(|_| {
                                task.measure_io(IoPhase::Write, || {
                                    dst_file.write_all(&buf.as_slice()[whole..read])
                                })
                            });
                        if let Err(error) = tail {
                            write_result =
                                Err(Failure::io("Write temporary destination", dst, error)
                                    .restart_file());
                            break;
                        }
                    }
                    ctx.progress.write_finished(write_started, read);
                    copied = copied.saturating_add(read as u64);
                    let noted = checkpoints.as_deref_mut().map_or(Ok(()), |checkpoints| {
                        // The direct reader's hash may be ahead of this write.
                        checkpoints.wrote(&buf.as_slice()[..read], copied, None)
                    });
                    let _ = free_tx.send(buf);
                    if let Err(failure) = noted {
                        write_result = Err(failure);
                        break;
                    }
                    if copied >= next_emit_at || emitted_at.elapsed() >= PROGRESS_TIME_STEP {
                        ctx.progress.emit(
                            completed_bytes + copied,
                            src.to_string_lossy().into(),
                            "running",
                            None,
                        );
                        next_emit_at = copied.saturating_add(PROGRESS_BYTE_STEP);
                        emitted_at = Instant::now();
                    }
                }
                Ok(Piece::Failed(failure)) => {
                    write_result = Err(failure);
                    break;
                }
                Ok(Piece::Refused) => {
                    refused = true;
                    break;
                }
                Err(_) => {
                    write_result = Err(shorter());
                    break;
                }
            }
        }
        drop(full_rx);
        drop(free_tx);
    });

    if refused {
        // Nothing was written. A hash begun on the way is begun again by
        // the ordinary copy.
        if let Some(hasher) = hasher {
            *hasher = ContentHasher::new();
        }
        return Ok(None);
    }
    write_result?;
    drop(writer);
    ctx.progress.finalizing(
        completed_bytes.saturating_add(copied),
        src.to_string_lossy().into(),
    );
    ctx.progress.check_cancelled()?;
    dst_file
        .flush()
        .map_err(|e| Failure::io("Flush temporary destination", dst, e).restart_file())?;
    Ok(Some(copied))
}

/// The byte ranges a file of `file_len` bytes is copied in by `streams`
/// streams, each as `[start, start, end]`: where the range begins, how far
/// it has been written (nothing yet), and where it ends. The ranges follow
/// one another and cover the file; each begins on a multiple of the buffer.
pub(super) fn stripes_of(file_len: u64, streams: usize, buffer_size: usize) -> Vec<[u64; 3]> {
    let stream_count = streams.clamp(1, 16) as u64;
    let chunk_align = (buffer_size as u64).max(64 * 1024);
    let raw_stripe = file_len.div_ceil(stream_count);
    let aligned_stripe = raw_stripe.div_ceil(chunk_align) * chunk_align;
    (0..stream_count)
        .map(|index| {
            let start = index.saturating_mul(aligned_stripe).min(file_len);
            let end = if index + 1 == stream_count {
                file_len
            } else {
                (index + 1).saturating_mul(aligned_stripe).min(file_len)
            };
            [start, start, end]
        })
        .collect()
}

/// Reads at `offset` without moving the handle's position, which the
/// streams of one file do not share.
fn read_at(file: &fs::File, buffer: &mut [u8], offset: u64) -> std::io::Result<usize> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileExt;
        file.seek_read(buffer, offset)
    }
    #[cfg(not(windows))]
    {
        use std::os::unix::fs::FileExt;
        file.read_at(buffer, offset)
    }
}

/// Writes at `offset`; see [`read_at`].
fn write_at(file: &fs::File, buffer: &[u8], offset: u64) -> std::io::Result<usize> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileExt;
        file.seek_write(buffer, offset)
    }
    #[cfg(not(windows))]
    {
        use std::os::unix::fs::FileExt;
        file.write_at(buffer, offset)
    }
}

/// Multi-stream parallel byte-range copy (`rclone --multi-thread-streams` style)
/// for single large files on local fixed disks.
///
/// Every stripe opens its own source and destination handle: Windows serialises
/// I/O on a handle opened without `FILE_FLAG_OVERLAPPED`, so sharing one handle
/// between threads only interleaves offsets without concurrency. The staging
/// file is preallocated by allocation size and marked sparse for the duration of
/// the copy so out-of-order stripe writes do not make NTFS zero-fill the gap
/// between the valid data length and each write; the sparse flag is cleared
/// again once every byte is written.
///
/// `starts`: the ranges a kept file's record noted, each `[start, done,
/// end]`; every stream then goes on at its `done`. A file that keeps
/// checkpoints (`checkpoints`) notes each stream's position when one is due
/// (`sumafile_transfer::resume`). Returns the bytes of the file that are
/// written, those of earlier tries included: its length.
#[allow(clippy::too_many_arguments)]
pub(crate) fn copy_file_multistream(
    source: &fs::File,
    src: &Path,
    dst: &Path,
    dst_file: &mut fs::File,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    file_len: u64,
    buffer_size: usize,
    streams: usize,
    starts: Option<&[[u64; 3]]>,
    mut checkpoints: Option<&mut Checkpointer<'_>>,
) -> Result<u64, Failure> {
    use sumafile_transfer::tuning::LatencyHistogram;

    let stripes = match starts {
        Some(noted) => noted.to_vec(),
        None => stripes_of(file_len, streams, buffer_size),
    };
    let stream_count = stripes.len();
    // What earlier tries wrote, by the record.
    let already: u64 = stripes.iter().map(|[start, done, _]| done - start).sum();
    if let Some(checkpoints) = checkpoints.as_deref_mut() {
        checkpoints.in_streams(already);
    }
    count(Op::Set, dst);
    crash_point(Op::Set, dst);
    preallocate_file(dst_file, file_len);
    count(Op::Set, dst);
    crash_point(Op::Set, dst);
    let sparse = set_sparse(dst_file, true);

    let stripe_cancel = AtomicBool::new(false);
    let copied_atomic = AtomicU64::new(0);
    // How far each stream has written: what a checkpoint notes.
    let positions: Vec<AtomicU64> = stripes
        .iter()
        .map(|[_, done, _]| AtomicU64::new(*done))
        .collect();
    let (done_tx, done_rx) = mpsc::sync_channel::<Result<u64, Failure>>(stream_count.max(1));
    let cancel = ctx.progress.cancel;
    // A paused task copies no further buffer, in any of its streams.
    let task = ctx.progress.task;
    let rate_limit = ctx.progress.rate_limit;
    let write_latency = ctx.progress.write_latency;
    let transferred = ctx.progress.transferred;
    let noted = |positions: &[AtomicU64]| -> Vec<[u64; 3]> {
        stripes
            .iter()
            .zip(positions)
            .map(|([start, _, end], at)| [*start, at.load(Ordering::Relaxed), *end])
            .collect()
    };

    // Every stream opens the source by its path. What it opens must be the
    // file the copy itself opened (`source`), or the destination would be put
    // together from two files: a save by replacement puts another file under
    // the path while the first is still open.
    let opened = sumafile_transfer::staging::open_file_identity(source);
    let destination_identity = sumafile_transfer::staging::open_file_identity(dst_file);

    let stripe_res = std::thread::scope(|scope| {
        for (idx, [_, start, end]) in stripes.iter().copied().enumerate() {
            let tx = done_tx.clone();
            let local_cancel = &stripe_cancel;
            let copied_ref = &copied_atomic;
            let position = &positions[idx];
            scope.spawn(move || {
                // A stream copies for its task, as the thread that began it.
                sumafile_transfer::task::working_for(task, cancel, || {
                    if start >= end {
                        let _ = tx.send(Ok(0));
                        return;
                    }
                    let src_handle = match open_source_sequential(src) {
                        Ok(file) => file,
                        Err(err) => {
                            local_cancel.store(true, Ordering::Relaxed);
                            let _ = tx.send(Err(Failure::io("Open source stripe", src, err)));
                            return;
                        }
                    };
                    if opened.is_some()
                        && sumafile_transfer::staging::open_file_identity(&src_handle) != opened
                    {
                        local_cancel.store(true, Ordering::Relaxed);
                        let _ = tx.send(Err(Failure::new(
                            format!("Source changed during transfer [{}]", src.display()),
                            false,
                        )));
                        return;
                    }
                    let dst_handle = match fs::OpenOptions::new().write(true).open(dst) {
                        Ok(file) => file,
                        Err(err) => {
                            local_cancel.store(true, Ordering::Relaxed);
                            let _ = tx.send(Err(Failure::io(
                                "Open temporary destination stripe",
                                dst,
                                err,
                            )));
                            return;
                        }
                    };
                    if let Err(error) = check_reopened_writer(
                        crate::transfer_staging::open_file_identity(&dst_handle),
                        dst,
                        destination_identity,
                    ) {
                        local_cancel.store(true, Ordering::Relaxed);
                        let _ = tx.send(Err(error));
                        return;
                    }
                    let mut buf = PooledBuffer::acquire(buffer_size);
                    let mut offset = start;
                    let mut stripe_copied = 0u64;
                    while offset < end {
                        // Before the stream looks whether it was told to
                        // end: a test that holds it here has it end here.
                        #[cfg(test)]
                        if let Some(failure) = test_faults::reached_in_stream(src, offset) {
                            local_cancel.store(true, Ordering::Relaxed);
                            let _ = tx.send(Err(failure));
                            return;
                        }
                        task.wait_while_paused(cancel);
                        if cancel.load(Ordering::Relaxed) {
                            let _ = tx.send(Err(Failure::cancelled()));
                            return;
                        }
                        if local_cancel.load(Ordering::Relaxed) {
                            // A sibling owns the originating error. Do not race it
                            // with a synthetic user-cancellation result.
                            let _ = tx.send(Ok(0));
                            return;
                        }
                        let requested =
                            buffer_size.min(usize::try_from(end - offset).unwrap_or(usize::MAX));
                        if let Some(limiter) = rate_limit {
                            if let Err(err) = limiter.wait(requested, cancel) {
                                local_cancel.store(true, Ordering::Relaxed);
                                let _ = tx.send(Err(Failure::new(err, false)));
                                return;
                            }
                        }
                        let mut read_total = 0usize;
                        while read_total < requested {
                            count(Op::Read, src);
                            match task.measure_io(IoPhase::Read, || {
                                read_at(
                                    &src_handle,
                                    &mut buf.as_mut_slice()[read_total..requested],
                                    offset + read_total as u64,
                                )
                            }) {
                                Ok(0) => {
                                    local_cancel.store(true, Ordering::Relaxed);
                                    let _ = tx.send(Err(Failure::new(
                                        format!(
                                            "Source became shorter during transfer [{}]",
                                            src.display()
                                        ),
                                        false,
                                    )));
                                    return;
                                }
                                Ok(n) => read_total += n,
                                Err(err) => {
                                    local_cancel.store(true, Ordering::Relaxed);
                                    let _ = tx.send(Err(Failure::io("Read source", src, err)));
                                    return;
                                }
                            }
                        }
                        let write_started = write_latency
                            .filter(|_| LatencyHistogram::times(read_total))
                            .map(|_| std::time::Instant::now());
                        let mut written_total = 0usize;
                        while written_total < read_total {
                            count(Op::Write, dst);
                            match task.measure_io(IoPhase::Write, || {
                                write_at(
                                    &dst_handle,
                                    &buf[written_total..read_total],
                                    offset + written_total as u64,
                                )
                            }) {
                                Ok(0) => {
                                    local_cancel.store(true, Ordering::Relaxed);
                                    let _ = tx.send(Err(Failure::new(
                                        format!(
                                            "Write temporary destination returned zero bytes [{}]",
                                            dst.display()
                                        ),
                                        false,
                                    )
                                    .restart_file()));
                                    return;
                                }
                                Ok(n) => written_total += n,
                                Err(err) => {
                                    local_cancel.store(true, Ordering::Relaxed);
                                    let _ = tx.send(Err(Failure::io(
                                        "Write temporary destination",
                                        dst,
                                        err,
                                    )
                                    .restart_file()));
                                    return;
                                }
                            }
                        }
                        if let (Some(histogram), Some(started)) = (write_latency, write_started) {
                            histogram.record(started.elapsed(), read_total);
                        }
                        offset += read_total as u64;
                        stripe_copied += read_total as u64;
                        position.store(offset, Ordering::Relaxed);
                        copied_ref.fetch_add(read_total as u64, Ordering::Relaxed);
                        if let Some(transferred) = transferred {
                            transferred.fetch_add(read_total as u64, Ordering::Relaxed);
                        }
                    }
                    let _ = tx.send(Ok(stripe_copied));
                });
            });
        }
        drop(done_tx);

        let mut finished = 0usize;
        let mut first_err: Option<Failure> = None;
        let mut next_emit_at = PROGRESS_BYTE_STEP;
        let mut emitted_at = Instant::now();
        while finished < stream_count {
            if let Err(err) = ctx.progress.check_cancelled() {
                stripe_cancel.store(true, Ordering::Relaxed);
                if first_err.is_none() {
                    first_err = Some(Failure::new(err, false));
                }
            }
            match done_rx.recv_timeout(Duration::from_millis(25)) {
                Ok(Ok(_)) => finished += 1,
                Ok(Err(err)) => {
                    finished += 1;
                    stripe_cancel.store(true, Ordering::Relaxed);
                    if first_err.is_none() || err.is_uncertain_destination() {
                        first_err = Some(err);
                    }
                }
                Err(mpsc::RecvTimeoutError::Timeout) => {}
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
            let current_copied = copied_atomic.load(Ordering::Relaxed);
            if (current_copied >= next_emit_at || emitted_at.elapsed() >= PROGRESS_TIME_STEP)
                && first_err.is_none()
            {
                ctx.progress.emit(
                    completed_bytes
                        .saturating_add(already)
                        .saturating_add(current_copied),
                    src.to_string_lossy().into(),
                    "running",
                    None,
                );
                next_emit_at = current_copied.saturating_add(PROGRESS_BYTE_STEP);
                emitted_at = Instant::now();
            }
            // A checkpoint, when one is due: the positions are read first,
            // so that the flush that follows covers every byte they name.
            if first_err.is_none() {
                if let Some(checkpoints) = checkpoints.as_deref_mut() {
                    let written = already.saturating_add(current_copied);
                    let flushed = if checkpoints.ranges_due(written) {
                        let ranges = noted(&positions);
                        checkpoints.ranges(&ranges)
                    } else if checkpoints.streams_due(written) {
                        // Between two checkpoints the file is flushed as
                        // one written in a single stream is, and no line
                        // is written.
                        checkpoints.streams_flush(written)
                    } else {
                        Ok(())
                    };
                    if let Err(error) = flushed {
                        stripe_cancel.store(true, Ordering::Relaxed);
                        first_err = Some(error);
                    }
                }
            }
        }
        if let Some(err) = first_err {
            return Err(err);
        }
        Ok(copied_atomic.load(Ordering::Relaxed))
    });
    let copied = match stripe_res {
        Ok(copied) => copied,
        Err(err) if err.is_uncertain_destination() => return Err(err),
        Err(err) => {
            // Every stream has ended. A try that stopped with nothing in
            // doubt notes how far each got, so that the next goes on there.
            // After a failed write, a failed flush or a stop, the last
            // checkpoint stands as it is.
            if let Some(checkpoints) = checkpoints.as_deref_mut() {
                if !err.restart && !err.is_cancelled() {
                    let _ = checkpoints.ranges(&noted(&positions));
                }
                if checkpoints.keeps_ranges() {
                    return Err(err);
                }
            }
            return Err(discard_stripes(dst_file, dst, err));
        }
    };
    if sparse {
        count(Op::Set, dst);
        crash_point(Op::Set, dst);
        set_sparse(dst_file, false);
    }
    let copied = already.saturating_add(copied);
    ctx.progress.finalizing(
        completed_bytes.saturating_add(copied),
        src.to_string_lossy().into(),
    );
    ctx.progress.check_cancelled().map_err(|err| {
        let failure = Failure::new(err, false);
        match checkpoints.as_deref() {
            Some(checkpoints) if checkpoints.keeps_ranges() => failure,
            _ => discard_stripes(dst_file, dst, failure),
        }
    })?;
    if copied != file_len {
        return Err(discard_stripes(
            dst_file,
            dst,
            Failure::new(
                format!(
                    "Multistream copy wrote {copied} of {file_len} bytes [{}]",
                    dst.display()
                ),
                false,
            )
            .restart_file(),
        ));
    }
    Ok(copied)
}

/// Empty a partial file whose stripes did not all arrive, and return the
/// failure to report.
///
/// The next try continues a partial file at its current length without
/// reading it again. A multistream partial has that length from its first
/// write (the last stripe starts near the end) and holes below it, so a try
/// that found it non-empty would write nothing and publish the holes. When
/// the file cannot be emptied (the disk error that stopped the stripes
/// usually stops this too) the failure is therefore not tried again: the
/// partial is deleted, and a new pass starts from a new file.
///
/// A file with a checkpoint that notes its ranges is not emptied: its
/// record says where its holes are, and the next try fills them.
fn discard_stripes(dst_file: &fs::File, dst: &Path, failure: Failure) -> Failure {
    crash_point(Op::Set, dst);
    #[cfg(test)]
    let emptied = if test_faults::emptying_fails(dst) {
        Err(std::io::Error::other("injected: the file cannot be cut"))
    } else {
        dst_file.set_len(0)
    };
    #[cfg(not(test))]
    let emptied = dst_file.set_len(0);
    match emptied {
        Ok(()) => failure,
        Err(_) if failure.is_cancelled() => failure,
        // What the streams wrote is left with holes where the others had
        // not got to: the file must be written again from its start, never
        // kept as it is.
        Err(error) => Failure::with_kind(
            format!(
                "{failure}; the partial file could not be emptied [{}]: {error}",
                dst.display()
            ),
            FailureKind::Permanent,
        )
        .restart_file(),
    }
}

// A new NTFS stage inherits its parent's compression. Match the selected
// source before allocating or writing bytes, including clearing inheritance
// before the sparse writer runs. Never alter a directory or the source.
#[cfg(all(windows, feature = "durable-transfers"))]
fn prepare_engine_compression(
    file: &fs::File,
    source: &fs::Metadata,
    dst: &Path,
) -> Result<bool, Failure> {
    use std::os::windows::fs::MetadataExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        COMPRESSION_FORMAT_DEFAULT, COMPRESSION_FORMAT_NONE, FILE_ATTRIBUTE_COMPRESSED,
        FILE_ATTRIBUTE_ENCRYPTED, FILE_ATTRIBUTE_SPARSE_FILE,
    };
    use windows_sys::Win32::System::Ioctl::FSCTL_SET_COMPRESSION;
    use windows_sys::Win32::System::IO::DeviceIoControl;

    let staged = file
        .metadata()
        .map_err(|e| Failure::io("Inspect staged compression", dst, e))?;
    let requested = source.file_attributes() & FILE_ATTRIBUTE_COMPRESSED != 0;
    if requested
        && (source.file_attributes() | staged.file_attributes())
            & (FILE_ATTRIBUTE_ENCRYPTED | FILE_ATTRIBUTE_SPARSE_FILE)
            != 0
    {
        return Err(Failure::new("Incompatible NTFS compression flags", false));
    }
    if requested == (staged.file_attributes() & FILE_ATTRIBUTE_COMPRESSED != 0) {
        return Ok(requested);
    }
    if staged.len() != 0 {
        return Err(Failure::new("Expected an empty staging file", false));
    }
    let format = if requested {
        COMPRESSION_FORMAT_DEFAULT
    } else {
        COMPRESSION_FORMAT_NONE
    };
    let mut returned = 0;
    count(Op::Set, dst);
    crash_point(Op::Set, dst);
    // SAFETY: the leased handle and both buffers remain live for this
    // synchronous call. FSCTL_SET_COMPRESSION takes one USHORT.
    let ok = unsafe {
        DeviceIoControl(
            file.as_raw_handle(),
            FSCTL_SET_COMPRESSION,
            (&format as *const u16).cast(),
            std::mem::size_of_val(&format) as u32,
            std::ptr::null_mut(),
            0,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 {
        return Err(Failure::io(
            "Set staged NTFS compression",
            dst,
            std::io::Error::last_os_error(),
        ));
    }
    Ok(requested)
}

fn engine_sparse(_source: &fs::Metadata) -> bool {
    #[cfg(all(windows, feature = "durable-transfers"))]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_SPARSE_FILE;
        crate::local_copy::active() && _source.file_attributes() & FILE_ATTRIBUTE_SPARSE_FILE != 0
    }
    #[cfg(not(all(windows, feature = "durable-transfers")))]
    false
}

// NTFS releases sparse regions at 64 KiB granularity. The last run can
// be shorter. Grow EOF even for an all-zero tail, before any checkpoint
// may claim those bytes. Never skip reading or hashing the source.
#[cfg(all(windows, feature = "durable-transfers"))]
struct SparseWriter<'a> {
    file: &'a mut fs::File,
    destination: &'a Path,
    pass: &'a str,
}

#[cfg(all(windows, feature = "durable-transfers"))]
impl Write for SparseWriter<'_> {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        const BLOCK: usize = 64 * 1024;
        let zeros: usize = bytes
            .chunks(BLOCK)
            .take_while(|part| part.iter().all(|&b| b == 0))
            .map(<[u8]>::len)
            .sum();
        if zeros == 0 {
            crash_point(Op::Write, self.destination);
            let written = self.file.write(&bytes[..bytes.len().min(BLOCK)])?;
            crate::local_copy::sparse_boundary(self.pass, "sparse-data-written");
            return Ok(written);
        }
        let end = self.file.seek(SeekFrom::Current(zeros as i64))?;
        count(Op::Set, self.destination);
        crash_point(Op::Set, self.destination);
        self.file.set_len(end)?;
        crate::local_copy::sparse_boundary(self.pass, "sparse-range-extended");
        Ok(zeros)
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.file.flush()
    }
}

/// Mark or unmark the file sparse. Best effort: a filesystem without sparse
/// support simply pays the zero-fill cost. Returns whether the flag was set.
#[cfg(windows)]
fn set_sparse(file: &fs::File, sparse: bool) -> bool {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::System::Ioctl::{FILE_SET_SPARSE_BUFFER, FSCTL_SET_SPARSE};
    use windows_sys::Win32::System::IO::DeviceIoControl;

    let input = FILE_SET_SPARSE_BUFFER { SetSparse: sparse };
    let mut returned = 0u32;
    let ok = unsafe {
        // crash-point: its callers', which know the path
        DeviceIoControl(
            file.as_raw_handle() as _,
            FSCTL_SET_SPARSE,
            (&input as *const FILE_SET_SPARSE_BUFFER).cast(),
            std::mem::size_of::<FILE_SET_SPARSE_BUFFER>() as u32,
            std::ptr::null_mut(),
            0,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 {
        log::debug!(
            "FSCTL_SET_SPARSE({sparse}) not applied: {}",
            std::io::Error::last_os_error()
        );
        return false;
    }
    true
}

/// Only NTFS zero-fills the gap below a write; elsewhere nothing is marked.
#[cfg(not(windows))]
fn set_sparse(_file: &fs::File, _sparse: bool) -> bool {
    false
}

/// Shared by filesystem copies, folder workers and moves that copy across volumes.
/// Successful I/O may take arbitrarily long; duration is not an error signal.
#[cfg(test)]
#[allow(clippy::too_many_arguments)]
pub(super) fn copy_file_stream(
    reader: &mut dyn Read,
    writer: &mut dyn Write,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    resume_from: u64,
    file_len: u64,
    buffer_size: usize,
) -> Result<u64, Failure> {
    copy_file_stream_with_hash(
        reader,
        writer,
        src,
        dst,
        ctx,
        completed_bytes,
        resume_from,
        file_len,
        buffer_size,
        None,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
fn copy_file_stream_with_hash(
    reader: &mut dyn Read,
    writer: &mut dyn Write,
    src: &Path,
    dst: &Path,
    ctx: &CopyContext<'_>,
    completed_bytes: u64,
    resume_from: u64,
    file_len: u64,
    buffer_size: usize,
    mut hasher: Option<&mut ContentHasher>,
    mut checkpoints: Option<&mut Checkpointer<'_>>,
) -> Result<u64, Failure> {
    // A buffer cut to this file's length is of no use to any other file;
    // only the configured size is worth keeping for the next one.
    let mut buffer = if buffer_size < ctx.buffer_size() {
        PooledBuffer::exact(buffer_size)
    } else {
        PooledBuffer::acquire(buffer_size)
    };
    let mut copied = resume_from;
    let mut next_emit_at = ((resume_from / PROGRESS_BYTE_STEP) + 1) * PROGRESS_BYTE_STEP;
    let mut emitted_at = Instant::now();
    while copied < file_len {
        ctx.progress.task.wait_while_paused(ctx.progress.cancel);
        ctx.progress.check_cancelled()?;
        #[cfg(test)]
        if let Some(failure) = test_faults::reached(src, copied) {
            return Err(failure);
        }
        let requested = buffer_size.min((file_len - copied) as usize);
        if let Some(limiter) = ctx.progress.rate_limit {
            limiter.wait(requested, ctx.progress.cancel)?;
        }
        count(Op::Read, src);
        let read = ctx
            .progress
            .task
            .measure_io(IoPhase::Read, || {
                reader.read(&mut buffer.as_mut_slice()[..requested])
            })
            .map_err(|e| Failure::io("Read source", src, e))?;
        if let Some(limiter) = ctx.progress.rate_limit {
            limiter.refund(requested - read);
        }
        if read == 0 {
            return Err(Failure::new(
                format!("Source became shorter during transfer [{}]", src.display()),
                false,
            ));
        }
        let bytes = &buffer[..read];
        write_buffer(writer, dst, ctx, bytes, hasher.as_deref_mut())?;
        copied += read as u64;
        if let Some(checkpoints) = checkpoints.as_deref_mut() {
            checkpoints.wrote(bytes, copied, hasher.as_deref())?;
        }
        if copied >= next_emit_at || emitted_at.elapsed() >= PROGRESS_TIME_STEP {
            ctx.progress.emit(
                completed_bytes + copied,
                src.to_string_lossy().into(),
                "running",
                None,
            );
            next_emit_at = copied.saturating_add(PROGRESS_BYTE_STEP);
            emitted_at = Instant::now();
        }
    }
    ctx.progress.finalizing(
        completed_bytes.saturating_add(copied),
        src.to_string_lossy().into(),
    );
    ctx.progress.check_cancelled()?;
    writer
        .flush()
        .map_err(|e| Failure::io("Flush temporary destination", dst, e).restart_file())?;
    Ok(copied)
}

/// A single-writer move keeps its original handle open through retirement.
/// Replace, parallel writers and retries can require reopening by name.
#[cfg(windows)]
#[derive(Debug)]
pub(crate) enum Published {
    /// A move denies other writers until retirement. A copy holds its renamed
    /// handle until the worker reads the receipt and needs no retirement guard.
    Held(fs::File),
    Reopen(sumafile_transfer::staging::FileIdentity),
}

/// What happened to one file after its copy attempt(s).
#[derive(Debug)]
#[allow(
    clippy::large_enum_variant,
    reason = "Successful files carry both identities inline to avoid an allocation per file in the worker queue"
)]
pub(crate) enum FileOutcome {
    Copied {
        #[cfg(windows)]
        publication: Option<Published>,
        reused: bool,
        version: SourceVersion,
        /// Where the file was published; differs from the plan after keep-both.
        destination: PathBuf,
    },
    /// The destination existed and the action was skip.
    Skipped,
}

#[cfg(test)]
pub(crate) fn copy_file_with_progress(
    src: &Path,
    dst: &Path,
    ctx: &CopyContext,
    completed_bytes: &mut u64,
    replace_existing: bool,
) -> Result<(), String> {
    copy_file_with_progress_versioned(
        src,
        dst,
        ctx,
        completed_bytes,
        if replace_existing {
            ConflictAction::Replace
        } else {
            ConflictAction::Error
        },
        false,
    )
    .map(|_| ())
    .map_err(|error| error.message)
}

/// Resolve the planned destination against what exists there right now.
/// Returns the destination to use and whether an existing file may be replaced,
/// or `None` when the file should be skipped.
fn resolve_file_conflict(
    dst: &Path,
    conflict: ConflictAction,
) -> Result<Option<(PathBuf, bool)>, Failure> {
    match conflict {
        ConflictAction::Replace => {
            // Replace swaps a file for a file. A directory occupying the name is
            // a type conflict the user must resolve; never delete it to make room.
            count(Op::Stat, dst);
            let existing_is_dir = fs::symlink_metadata(dst)
                .is_ok_and(|meta| meta.file_type().is_dir() && !meta.file_type().is_symlink());
            if existing_is_dir {
                return Err(Failure::conflict(format!(
                    "destination exists with a different type: {}",
                    dst.display()
                )));
            }
            Ok(Some((dst.to_path_buf(), true)))
        }
        ConflictAction::Error | ConflictAction::CreateOnly => Ok(Some((dst.to_path_buf(), false))),
        // A rule is settled into Replace or Skip before a file comes here
        // (`ConflictAction::for_file`). One that was not is never taken for
        // Replace: it leaves what is there.
        ConflictAction::Skip | ConflictAction::ReplaceOlder | ConflictAction::ReplaceDifferent => {
            if path_exists_no_follow(dst) {
                Ok(None)
            } else {
                Ok(Some((dst.to_path_buf(), false)))
            }
        }
        ConflictAction::KeepBoth => {
            if path_exists_no_follow(dst) {
                let parent = dst
                    .parent()
                    .ok_or_else(|| Failure::from("Cannot get destination directory"))?;
                let name = dst
                    .file_name()
                    .ok_or_else(|| Failure::from("Cannot get destination file name"))?;
                let unique = super::plan::unique_destination_path(
                    parent,
                    name,
                    &std::collections::HashSet::new(),
                )?;
                Ok(Some((unique, false)))
            } else {
                Ok(Some((dst.to_path_buf(), false)))
            }
        }
    }
}

/// Waits before the next attempt at a file, or returns the failure to report.
///
/// `source` and `destination` are the file's two ends. When the drive of
/// either no longer answers, the failure is returned at once: another try
/// would fail the same way, and the tries are not what a drive that dropped
/// out is waited for with (see [`drive_came_back`]).
fn wait_to_retry(
    ctx: &CopyContext,
    retry: &mut Retry,
    error: Failure,
    source: &Path,
    destination: &Path,
) -> Result<(), Failure> {
    // A file that fails has its drives looked at before it is tried again.
    // One that left is waited for by the caller. One that is another than
    // the task started on (a stick pulled out and another put in, before
    // anyone waited) gets nothing: tried again, the file would be written
    // to the other drive and reported as copied.
    match super::drives::look(ctx.progress.task, source, destination) {
        super::drives::Drives::Here => {}
        super::drives::Drives::Lost(_) => return Err(error),
        super::drives::Drives::Another(root) => return Err(Failure::another_drive(&root)),
    }
    let reason = error.to_string();
    let transport_retry = error.kind == FailureKind::Retryable;
    let delay = retry.failed_with(error)?;
    // A file held open elsewhere says nothing about the transport; only
    // transient I/O feeds the tuner.
    if transport_retry {
        if let Some(retries) = ctx.progress.retry_count {
            retries.all.fetch_add(1, Ordering::Relaxed);
            if retry.first_report() {
                retries.files.fetch_add(1, Ordering::Relaxed);
            }
        }
    }
    if let Some(limiter) = ctx.progress.rate_limit {
        limiter.retrying(delay, &reason);
    }
    crate::transfer_reliability::wait(delay, ctx.progress.cancel).map_err(|_| Failure::cancelled())
}

/// Opens the source and reads its size and times, trying again as an attempt
/// at copying it would. The first attempt copies through this handle.
fn open_source(
    src: &Path,
    ctx: &CopyContext,
    retry: &mut Retry,
) -> Result<(fs::File, fs::Metadata), Failure> {
    loop {
        if ctx.progress.check_cancelled().is_err() {
            return Err(Failure::cancelled());
        }
        let opened = open_source_sequential(src)
            .map_err(|e| Failure::io("Open source", src, e))
            .and_then(|file| {
                count(Op::Query, src);
                let meta = file
                    .metadata()
                    .map_err(|e| Failure::io("Inspect opened source", src, e))?;
                Ok((file, meta))
            });
        match opened {
            Ok(opened) => return Ok(opened),
            Err(error) if error.is_cancelled() => return Err(error),
            Err(error) => wait_to_retry(ctx, retry, error, src, src)?,
        }
    }
}

/// After a file failed before it had its name: whether a drive it needs had
/// dropped out and is back now, so that the file can be begun again.
///
/// A drive that does not answer is waited for, for as long as it takes; the
/// task says so meanwhile, and Cancel ends the wait. `Ok(false)` means that
/// both drives are there, and the failure was the file's own.
fn drive_came_back(src: &Path, dst: &Path, ctx: &CopyContext) -> Result<bool, Failure> {
    use sumafile_transfer::task::DriveWait;

    let root = match super::drives::look(ctx.progress.task, src, dst) {
        super::drives::Drives::Here => return Ok(false),
        super::drives::Drives::Another(root) => return Err(Failure::another_drive(&root)),
        super::drives::Drives::Lost(root) => root,
    };
    log::warn!(
        "The drive at {} does not answer; the transfer waits for it [{}]",
        root.display(),
        src.display()
    );
    match ctx
        .progress
        .task
        .wait_for_drive(&root, ctx.progress.cancel, &super::drives::ask)
    {
        DriveWait::Back => {
            // The records of its folders died with the drive's handles.
            ctx.records.forget_under(&root);
            Ok(true)
        }
        DriveWait::Cancelled => Err(Failure::cancelled()),
        DriveWait::Another => Err(Failure::another_drive(&root)),
    }
}

/// Copies one file to its destination. A drive that drops out meanwhile is
/// waited for, and the file is then begun again: its handles, and its
/// record's, died with the drive. A large file that had a checkpoint is
/// taken over and goes on from it; any other is copied from its first byte.
///
/// `in_new_folder` says that this transfer created the destination's folder,
/// so that nothing else can have the destination's name yet.
pub(crate) fn copy_file_with_progress_versioned(
    src: &Path,
    planned_dst: &Path,
    ctx: &CopyContext,
    completed_bytes: &mut u64,
    conflict: ConflictAction,
    in_new_folder: bool,
) -> Result<FileOutcome, Failure> {
    loop {
        if let Err(error) = super::drives::check_media(ctx.progress.task, src, planned_dst) {
            if !error.is_another_drive() && drive_came_back(src, planned_dst, ctx)? {
                continue;
            }
            return Err(error);
        }
        // Other roots still get a periodic check, including remapped shares.
        if ctx.progress.task.drive_look_is_due() {
            if let super::drives::Drives::Another(root) =
                super::drives::look(ctx.progress.task, src, planned_dst)
            {
                return Err(Failure::another_drive(&root));
            }
        }
        // Nothing more is begun on a drive that came back as another one.
        if let Some(changed) = ctx.progress.task.changed_drive() {
            let on_it = |path: &Path| super::drives::root_of(path).as_ref() == Some(&changed);
            if on_it(planned_dst) || on_it(src) {
                return Err(Failure::another_drive(&changed));
            }
        }
        let mut named = false;
        // Resolve a late Keep Both collision here so even an ambiguous
        // publication is associated with the actual final name.
        let unique = if conflict == ConflictAction::KeepBoth {
            resolve_file_conflict(planned_dst, conflict)?.map(|(path, _)| path)
        } else {
            None
        };
        let destination = unique.as_deref().unwrap_or(planned_dst);
        let failure = match copy_file_once(
            src,
            destination,
            ctx,
            completed_bytes,
            if unique.is_some() {
                ConflictAction::CreateOnly
            } else {
                conflict
            },
            in_new_folder,
            &mut named,
        )
        .map_err(|mut failure| {
            if destination != planned_dst {
                failure.actual_destination = Some(destination.into());
            }
            failure
        }) {
            // Once the file has its name, what failed after that is not
            // undone by copying it again: the failure stands.
            Err(failure)
                if !named
                    && !failure.is_cancelled()
                    && !failure.is_conflict()
                    && !failure.is_uncertain_destination() =>
            {
                failure
            }
            outcome => return outcome,
        };
        if !drive_came_back(src, planned_dst, ctx)? {
            return Err(failure);
        }
    }
}

/// One go at [`copy_file_with_progress_versioned`]. `named` is set once the
/// file is under its final name, where a later failure no longer means that
/// it has to be copied again.
fn copy_file_once(
    src: &Path,
    planned_dst: &Path,
    ctx: &CopyContext,
    completed_bytes: &mut u64,
    conflict: ConflictAction,
    in_new_folder: bool,
    named: &mut bool,
) -> Result<FileOutcome, Failure> {
    #[cfg(test)]
    if let Some(gone) = test_faults::unplugged(planned_dst).or_else(|| test_faults::unplugged(src))
    {
        return Err(gone);
    }
    // Resolve the actual name before opening the source. A skipped file needs no source handle.
    let Some(CopyDestination {
        path,
        mounted,
        #[cfg(windows)]
        replace_existing,
        promotion,
    }) = plan_copy_destination(src, planned_dst, conflict, in_new_folder, ctx)?
    else {
        return Ok(FileOutcome::Skipped);
    };
    let dst = path.as_path();
    let use_inplace = promotion.is_none();
    // Once a direct writer can touch the final name, drive recovery cannot replay this attempt.
    *named = use_inplace;
    let staged_path = if use_inplace {
        dst.to_path_buf()
    } else {
        staging_path_for(dst, ctx.operation_id)?
    };
    // The length and times the copy must reproduce come from the handle the
    // first attempt reads through, not from asking the path beforehand.
    let mut retry = Retry::from_policy(&ctx.policy);
    let (source_file, source_metadata) = open_source(src, ctx, &mut retry)?;
    let file_len = source_metadata.len();
    // Refused before its first byte: the drive would take every byte up to
    // its limit and only then say no.
    if let Some((file_system, limit)) = ctx.progress.task.too_large(file_len) {
        return Err(Failure::with_kind(
            format!(
                "The file is too large for the destination: {file_len} bytes, and a {file_system} drive \
                 holds no file larger than {limit} bytes [{}]",
                src.display()
            ),
            crate::transfer_reliability::FailureKind::Permanent,
        ));
    }
    let source_modified = source_metadata.modified().ok();
    let known = ctx.progress.total_bytes.load(Ordering::Relaxed);
    let needed = (*completed_bytes).saturating_add(file_len);
    if needed > known {
        ctx.progress.total_bytes.store(needed, Ordering::Relaxed);
    }
    let first_source = RetrySource::of(&source_file, &source_metadata);
    let resumable = resume_header(ctx, dst, file_len, first_source);
    let hidden = hidden_file(&source_metadata);
    let mut opened_source = Some((source_file, source_metadata));

    // A move deletes this file's source once the file has its final name. Its
    // record line says so, with the length of the complete file, so recovery
    // never deletes what may by then be the only copy; and its bytes are
    // flushed before it gets that name, whatever the setting says.
    let moving = ctx.progress.operation_type == "move";
    // EFS can reopen the file to encrypt it. Direct I/O and multistream
    // copies open more writers. Replace publishes by path.
    #[cfg(windows)]
    let deny_writers = {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED;
        #[cfg(feature = "durable-transfers")]
        let isolated_copy = crate::local_copy::active();
        #[cfg(not(feature = "durable-transfers"))]
        let isolated_copy = false;
        isolated_copy
            || (moving
                && !replace_existing
                && !ctx.policy.direct_io
                && !ctx.policy.multistream_candidate(ctx.network, file_len)
                && opened_source.as_ref().is_some_and(|(_, meta)| {
                    meta.file_attributes() & FILE_ATTRIBUTE_ENCRYPTED == 0
                }))
    };
    #[cfg(not(windows))]
    let deny_writers = false;
    let copy = FileCopy {
        src,
        dst,
        moving,
        mounted,
        file_len,
        source_modified,
        hidden,
        first_source,
        resumable,
    };
    let mut stage = copy.begin_stage(ctx, staged_path, promotion.as_ref(), deny_writers)?;
    match copy.write_with_retries(
        ctx,
        &mut stage,
        &mut retry,
        &mut opened_source,
        *completed_bytes,
    ) {
        Ok(result) => copy.finish(ctx, stage, promotion, result, named, completed_bytes),
        Err(error) => Err(copy.failed_attempt(ctx, stage, error)),
    }
}

struct CopyDestination {
    path: PathBuf,
    mounted: bool,
    #[cfg(windows)]
    replace_existing: bool,
    // Direct writes have no rename step.
    promotion: Option<Promotion>,
}

struct Promotion {
    guard: DestinationGuard,
    fresh_copy: bool,
    fresh_cloud_copy: bool,
}

fn plan_copy_destination(
    src: &Path,
    planned_dst: &Path,
    conflict: ConflictAction,
    in_new_folder: bool,
    ctx: &CopyContext,
) -> Result<Option<CopyDestination>, Failure> {
    // Settled first: a skipped file costs its source nothing.
    let mounted = super::cloud::matches(&ctx.policy, src, planned_dst);
    let conditional = matches!(
        conflict,
        ConflictAction::ReplaceDifferent | ConflictAction::ReplaceOlder
    ) || (conflict == ConflictAction::Error
        && ctx.progress.operation_type == "copy");
    let (conflict, pinned) = if mounted && conditional {
        use super::cloud::Decision;
        match super::cloud::decide(src, planned_dst, conflict, ctx)? {
            Decision::Skip => return Ok(None),
            Decision::Create => (ConflictAction::CreateOnly, None),
            Decision::Replace(guard) => (ConflictAction::Replace, Some(guard)),
        }
    } else {
        (conflict, None)
    };
    let Some((dst, replace_existing)) = resolve_file_conflict(planned_dst, conflict)? else {
        return Ok(None);
    };
    let path = dst;
    let dst = path.as_path();

    // In a folder this transfer created, no other item has the name. The
    // rename that gives the file its name refuses one that appeared since
    // all the same. Writing directly has no such rename, so it asks.
    let cloud_destination = ctx.policy.is_mounted_cloud(dst);
    let exists = if in_new_folder
        && !mounted
        && !ctx.policy.inplace
        && matches!(conflict, ConflictAction::Error | ConflictAction::CreateOnly)
    {
        false
    } else {
        path_exists_no_follow(dst)
    };
    // Writing directly is for new files. A file that replaces an existing one
    // is always copied under a temporary name first: written directly, the
    // existing file would be emptied before the first byte was copied, and a
    // failed or cancelled copy would leave neither the old file nor the new.
    let use_inplace = ctx.policy.inplace && !exists && ctx.progress.operation_type == "copy";
    // If a caller permitted replacement but there was no file, still
    // publish exclusively. A competing writer must not lose its file.
    let replace_existing = replace_existing && exists;
    let destination_guard = if mounted && replace_existing {
        match pinned {
            Some(guard) => guard,
            None => DestinationGuard::replacing(dst).map_err(Failure::conflict)?,
        }
    } else {
        DestinationGuard::from(replace_existing)
    };
    if exists && is_real_directory(dst) {
        return Err(Failure::conflict(format!(
            "destination exists with a different type: {}",
            dst.display()
        )));
    }
    if exists && !replace_existing {
        // Nothing was decided about a file that is there: the task asks about
        // it after its pass. A copy's file that is the same as the incoming
        // one, by the check mode that decides when a file is up to date, is no
        // question. It is there already, and done (a folder copied again). A
        // move asks all the same: a source is not deleted for a file that was
        // only compared.
        if conflict == ConflictAction::Error
            && ctx.progress.operation_type != "move"
            && !mounted
            && matches!(
                ConflictAction::ReplaceDifferent.for_file(src, dst, ctx.policy.check_mode),
                Ok(ConflictAction::Skip)
            )
        {
            return Ok(None);
        }
        return Err(Failure::conflict(conflict_for_existing_destination(dst)));
    }
    let fresh_copy = !replace_existing && !exists && ctx.progress.operation_type == "copy";
    #[cfg(all(windows, feature = "durable-transfers"))]
    if crate::local_copy::active() && (!fresh_copy || use_inplace || mounted || cloud_destination) {
        return Err(Failure::new("Expected a new, staged local copy", false));
    }
    Ok(Some(CopyDestination {
        path,
        mounted,
        #[cfg(windows)]
        replace_existing,
        promotion: (!use_inplace).then_some(Promotion {
            guard: destination_guard,
            fresh_copy,
            fresh_cloud_copy: cloud_destination && fresh_copy,
        }),
    }))
}

/// The source observations and actual destination remain fixed across retries.
struct FileCopy<'a> {
    src: &'a Path,
    dst: &'a Path,
    file_len: u64,
    source_modified: Option<std::time::SystemTime>,
    first_source: RetrySource,
    resumable: Option<sumafile_transfer::resume::Header>,
    moving: bool,
    mounted: bool,
    hidden: bool,
}

/// A server fallback may relinquish the original lease before a new one can be acquired.
struct CopyStage {
    lease: Option<crate::transfer_journal::StagingLease>,
    staged_path: PathBuf,
    taken_over: Option<bool>,
    candidate_identity: Option<sumafile_transfer::staging::FileIdentity>,
    unflushed: u64,
    #[cfg(windows)]
    guarded_writer: bool,
}

/// A confirmed content match does not grant ownership of a file at the final name.
/// An uncertain rename is returned as a Failure and bypasses cleanup and retries.
enum PromotionReceipt {
    Owned(Option<fs::File>),
    Reconciled,
}

// The general service can retry by name when a filesystem refuses a handle
// rename. An isolated NTFS operation needs continuous ownership of the very
// handle that passed verification, including while publication was paused.
#[cfg(all(windows, feature = "durable-transfers"))]
fn publish_engine_copy(
    owner: &mut crate::transfer_journal::StagingLease,
    handle: Option<fs::File>,
    destination: &Path,
    guarded: bool,
) -> Result<PromotionReceipt, Failure> {
    let Some(file) = handle.filter(|file| {
        guarded
            && crate::transfer_staging::file_id_from_handle(file) == Some(owner.staged_identity())
    }) else {
        return Err(owner.uncertain_destination("The verified staging handle is unavailable"));
    };
    crate::transfer_staging::rename_handle_exclusive(&file, destination)
        .map_err(|error| owner.uncertain_destination(error))?;
    Ok(PromotionReceipt::Owned(Some(file)))
}

/// Only a checkpoint retry consumes the takeover indication. A restage resets
/// the trust state only after a new lease has been acquired.
#[derive(Default)]
struct PartialState {
    taken_over: Option<bool>,
    distrusted: bool,
    unproven: bool,
}

impl PartialState {
    fn select(
        &mut self,
        checkpoint: u64,
        retrying: bool,
        moving: bool,
        mounted: bool,
        verified: bool,
        fingerprinted: impl FnOnce() -> bool,
    ) -> Partial {
        if checkpoint == 0 || (!retrying && self.taken_over.is_none()) {
            return if self.distrusted {
                Partial::Discard
            } else if retrying && !moving {
                Partial::Continue
            } else {
                Partial::Compare
            };
        }

        let takeover = self.taken_over.take().is_some();
        let fingerprinted = fingerprinted();
        let proof = if mounted && verified {
            if fingerprinted {
                Proof::FingerprintsAndSource
            } else {
                Proof::Source
            }
        } else if moving && !verified {
            // A reopened source can have the same size and timestamps but different bytes.
            Proof::Source
        } else if verified && (takeover || self.distrusted) {
            if fingerprinted {
                Proof::Fingerprints
            } else {
                Proof::Source
            }
        } else if self.unproven {
            Proof::Source
        } else {
            Proof::Trusted
        };
        Partial::Kept {
            at: checkpoint,
            proof,
        }
    }
}

#[test]
fn partial_file_proof_depends_on_the_checkpoint_source_and_route() {
    use Partial::{Compare, Continue, Discard, Kept};
    use Proof::{Fingerprints, FingerprintsAndSource, Source, Trusted};
    #[derive(Clone, Copy, Debug, PartialEq)]
    enum Condition {
        Retry,
        Taken,
        Move,
        Mounted,
        Verify,
        HasHashes,
        Distrusted,
        Unproven,
    }
    use Condition::*;
    let kept = |proof| Kept { at: 8, proof };
    let cases: &[(u64, &[Condition], Partial)] = &[
        (0, &[], Compare),
        (0, &[Retry], Continue),
        (0, &[Retry, Move], Compare),
        (0, &[Retry, Taken, Distrusted], Discard),
        (8, &[Verify, HasHashes], Compare),
        (8, &[Retry], kept(Trusted)),
        (8, &[Retry, Move, HasHashes], kept(Source)),
        (8, &[Taken, Verify, HasHashes], kept(Fingerprints)),
        (8, &[Taken, Unproven, HasHashes], kept(Source)),
        (
            8,
            &[Retry, Mounted, Verify, HasHashes],
            kept(FingerprintsAndSource),
        ),
        (8, &[Retry, Mounted, Verify], kept(Source)),
        (
            8,
            &[Retry, Verify, HasHashes, Distrusted],
            kept(Fingerprints),
        ),
        (8, &[Retry, Verify, Distrusted], kept(Source)),
        (8, &[Retry, Unproven], kept(Source)),
    ];
    for &(at, conditions, expected) in cases {
        let has = |flag| conditions.contains(&flag);
        let taken_over = has(Taken).then(|| !has(Unproven));
        let mut state = PartialState {
            taken_over,
            distrusted: has(Distrusted),
            unproven: has(Unproven),
        };
        let selected = state.select(at, has(Retry), has(Move), has(Mounted), has(Verify), || {
            has(HasHashes)
        });
        assert_eq!(selected, expected, "checkpoint {at}, {conditions:?}");
        assert_eq!(state.taken_over, if at == 0 { taken_over } else { None });
        assert_eq!(state.distrusted, has(Distrusted));
    }
}

impl FileCopy<'_> {
    fn begin_stage(
        &self,
        ctx: &CopyContext,
        mut staged_path: PathBuf,
        promotion: Option<&Promotion>,
        deny_writers: bool,
    ) -> Result<CopyStage, Failure> {
        let Self {
            src,
            dst,
            moving,
            file_len,
            ..
        } = *self;
        // Set for a file that was kept and is taken over: whether it is still
        // the recorded file by its identity on the volume.
        let mut taken_over: Option<bool> = None;
        let mut candidate_identity = None;
        // A file written under a temporary name is a line in its folder's
        // record. One written straight to its final name keeps a record of its
        // own, which carries the mark that says the file was completed.
        let opening = ctx.progress.task.time_io(IoPhase::Create);
        let lease = Some(if promotion.is_none() {
            // A file with a record of its own: its folder goes into the pass's
            // list here, as `FolderRecords::begin` does for the others.
            if let Some(folder) = staged_path.parent() {
                ctx.records.enter(folder);
            }
            crate::transfer_journal::StagingLease::begin_direct(
                &src.to_string_lossy(),
                dst,
                file_len,
            )?
            .in_list(ctx.records.list())
        } else if let Some(header) = self.resumable.clone() {
            // A large file keeps a record of its own, which gains a line for
            // every checkpoint: stopped, it is continued and not copied again.
            if let Some(folder) = staged_path.parent() {
                ctx.records.enter(folder);
            }
            // What an earlier try, round or pass kept of this very file is
            // taken over, under the name it has.
            count(Op::List, staged_path.parent().unwrap_or(dst));
            let taken = crate::transfer_journal::StagingLease::take_over(
                &src.to_string_lossy(),
                dst,
                &header,
                moving.then_some(file_len),
                std::time::SystemTime::now(),
            );
            match taken {
                Some(mut taken) => {
                    staged_path = taken.lease.staged().to_path_buf();
                    // A reconnected share may have assigned a checkpoint a
                    // different ID. Its prefix still needs verification. Pin
                    // this candidate ID across attempts until that is done.
                    if !taken.proven {
                        candidate_identity = Some(
                            crate::transfer_staging::file_identity(&staged_path)
                                .map_err(|reason| taken.lease.uncertain_destination(reason))?,
                        );
                    }
                    taken_over = Some(taken.proven);
                    taken.lease
                }
                None => crate::transfer_journal::StagingLease::begin_resumable_with_sharing(
                    &src.to_string_lossy(),
                    dst,
                    &staged_path,
                    moving.then_some(file_len),
                    header,
                    deny_writers,
                )?,
            }
            .in_list(ctx.records.list())
        } else if promotion.is_some_and(|plan| plan.fresh_cloud_copy) {
            let owner = ctx
                .records
                .begin_cloud_copy(&src.to_string_lossy(), dst, &ctx.policy)?;
            staged_path = owner.staged().to_path_buf();
            owner
        } else {
            let begin = || {
                #[cfg(all(windows, feature = "durable-transfers"))]
                if crate::local_copy::active() && !moving {
                    return ctx.records.begin_compression_capable_copy(
                        &src.to_string_lossy(),
                        dst,
                        &staged_path,
                    );
                }
                ctx.records.begin_with_sharing(
                    &src.to_string_lossy(),
                    dst,
                    &staged_path,
                    moving.then_some(file_len),
                    deny_writers,
                )
            };
            match begin() {
                Ok(lease) => lease,
                // The folder's record may have died with a drive that dropped
                // out and came back while nothing was written to the folder (the
                // task was paused, or was reading its source): nobody waited for
                // the drive then, and nobody let go of its records. With both
                // drives there, and the same, the folder gets a fresh record,
                // once. A drive that is away or another is the caller's to find.
                Err(first) => {
                    match super::drives::look(ctx.progress.task, src, dst) {
                        super::drives::Drives::Here => {}
                        _ => return Err(first.into()),
                    }
                    if let Some(folder) = staged_path.parent() {
                        ctx.records.forget_under(folder);
                    }
                    begin()?
                }
            }
        });
        drop(opening);
        Ok(CopyStage {
            lease,
            staged_path,
            taken_over,
            candidate_identity,
            unflushed: file_len,
            #[cfg(windows)]
            guarded_writer: deny_writers && taken_over.is_none(),
        })
    }

    fn write_with_retries(
        &self,
        ctx: &CopyContext,
        stage: &mut CopyStage,
        retry: &mut Retry,
        opened_source: &mut Option<(fs::File, fs::Metadata)>,
        completed_bytes: u64,
    ) -> Result<(u64, SourceVersion, fs::File), Failure> {
        let Self {
            src,
            dst,
            moving,
            mounted,
            file_len,
            first_source,
            ..
        } = *self;
        let must_sync = ctx.policy.flush_on_close || moving;
        let CopyStage {
            lease, staged_path, ..
        } = stage;
        let mut state = PartialState {
            taken_over: stage.taken_over,
            distrusted: false,
            unproven: stage.taken_over == Some(false),
        };
        let mut restage = false;
        loop {
            // A try is not begun while the task is paused.
            ctx.progress.task.wait_while_paused(ctx.progress.cancel);
            if ctx.progress.check_cancelled().is_err() {
                break Err(Failure::cancelled());
            }
            if restage {
                #[cfg(windows)]
                {
                    stage.guarded_writer = false;
                }
                match restage_for_client(
                    lease,
                    src,
                    dst,
                    ctx,
                    self.resumable.as_ref(),
                    moving.then_some(file_len),
                ) {
                    Ok(path) => {
                        *staged_path = path;
                        restage = false;
                        state = PartialState::default();
                    }
                    Err(error) => {
                        if let Err(error) = wait_to_retry(ctx, retry, error, src, dst) {
                            break Err(error);
                        }
                        continue;
                    }
                }
            }
            #[cfg(test)]
            if opened_source.is_none() {
                test_faults::retrying(src);
            }
            let staged_file = lease.as_mut().and_then(|owner| owner.take_staged_file());
            #[cfg(windows)]
            {
                stage.guarded_writer &= staged_file.is_some();
            }
            // The lease created the staging file exclusively, so any bytes already
            // in it came from this operation's previous attempt. They are
            // continued when that attempt stopped on the source's side, and
            // written again when it stopped on the destination's.
            // A file with a checkpoint goes on from it: when it was taken
            // over, and in every later try, also after a failure that put what
            // was written since in doubt.
            let kept = lease.as_ref().and_then(|owner| owner.kept());
            let partial = state.select(
                kept.map_or(0, |file| file.at),
                retry.failures > 0,
                moving,
                mounted,
                ctx.policy.verifies_contents(),
                || kept.is_some_and(|file| file.fingerprinted()),
            );
            // The file this copy's record claimed: a later try may find it still
            // empty after another program held it (`keep_encrypted`).
            let staged_identity = if state.unproven {
                stage.candidate_identity
            } else {
                lease.as_ref().map(|owner| owner.staged_identity())
            };
            let mut checkpoints =
                lease
                    .as_mut()
                    .filter(|owner| owner.kept().is_some())
                    .map(|owner| {
                        Checkpointer::new(
                            owner,
                            staged_path,
                            file_len,
                            checkpoint_every(dst),
                            ctx.policy.verifies_contents(),
                            flush_pacer(dst),
                            ctx.progress,
                        )
                    });
            if let Some(checkpoints) = checkpoints.as_mut().filter(|_| state.unproven) {
                checkpoints.not_yet_proven();
            }
            let retry_source = opened_source.is_none().then_some(first_source);
            let attempt = copy_file_attempt_versioned(
                src,
                staged_path,
                dst,
                staged_file,
                opened_source.take(),
                retry_source,
                partial,
                ctx,
                completed_bytes,
                ctx.buffer_size(),
                file_len,
                must_sync,
                checkpoints.as_mut(),
                staged_identity,
            );
            if let Some(checkpoints) = checkpoints.as_ref() {
                state.unproven = checkpoints.awaits_proof();
                stage.unflushed = checkpoints.unflushed(file_len);
            }
            if let (Some(checkpoints), Err(error)) = (checkpoints.as_mut(), &attempt) {
                // What the try has written is not in doubt: the next try, or
                // whoever continues the file, goes on from there.
                if !error.restart && !error.is_cancelled() && !error.is_uncertain_destination() {
                    checkpoints.give_up();
                }
            }
            drop(checkpoints);
            if attempt
                .as_ref()
                .is_err_and(|failure| failure.switch_to_client)
            {
                // A server can have written despite its reply: the next try
                // deletes the object named in its request and stages the file
                // again before any write of this PC or any checkpoint. That uses
                // no retry when it works.
                restage = true;
                continue;
            }
            match attempt {
                Ok(copied) => break Ok(copied),
                Err(error) if error.is_cancelled() || error.is_uncertain_destination() => {
                    break Err(error)
                }
                Err(error) => {
                    state.distrusted |= error.restart;
                    if let Err(error) = wait_to_retry(ctx, retry, error, src, dst) {
                        break Err(error);
                    }
                }
            }
        }
    }

    fn publish(
        &self,
        ctx: &CopyContext,
        stage: &mut CopyStage,
        promotion: Promotion,
        written_file: &mut Option<fs::File>,
        version: &SourceVersion,
    ) -> Result<PromotionReceipt, Failure> {
        let Self {
            src,
            dst,
            moving,
            hidden,
            file_len,
            source_modified,
            ..
        } = *self;
        let CopyStage {
            staged_path, lease, ..
        } = stage;
        let unflushed = stage.unflushed;
        #[cfg(test)]
        test_faults::about_to_name(dst);
        #[cfg(test)]
        let refused = test_faults::naming_refused(dst);
        #[cfg(not(test))]
        let refused: Option<Failure> = None;
        let refused = refused
            .or_else(|| super::drives::check_media(ctx.progress.task, src, dst).err())
            .or_else(|| {
                if !moving || !hidden {
                    return None;
                }
                match (lease.as_mut(), version.content_hash) {
                    (Some(owner), Some(hash)) => {
                        owner.confirm_hidden_move(hash).err().map(Failure::from)
                    }
                    _ => Some(Failure::from("Cannot verify the completed hidden move")),
                }
            });
        let publication_time = ctx.progress.task.time_io(IoPhase::Publish);
        let Promotion {
            guard: destination_guard,
            fresh_copy,
            fresh_cloud_copy,
        } = promotion;
        #[cfg(all(windows, feature = "durable-transfers"))]
        if crate::local_copy::active() {
            if let Some(error) = refused {
                return Err(error);
            }
            ctx.progress.check_cancelled()?;
            return publish_engine_copy(
                lease.as_mut().ok_or("Missing engine staging lease")?,
                written_file.take(),
                dst,
                stage.guarded_writer && fresh_copy && !fresh_cloud_copy,
            );
        }
        let promoted = measured!(
            Publish,
            match refused {
                Some(refused) => Err(refused),
                None if fresh_cloud_copy => {
                    drop(written_file.take());
                    let owner = lease.as_mut().expect("cloud copy has an ownership lease");
                    super::cloud::publish_new_copy(src, staged_path, dst, version, owner, ctx).map(
                        |matched| {
                            if matched {
                                PromotionReceipt::Reconciled
                            } else {
                                PromotionReceipt::Owned(None)
                            }
                        },
                    )
                }
                None => promote_leased_with_policy(
                    staged_path,
                    dst,
                    destination_guard,
                    ctx.progress.cancel,
                    &ctx.policy,
                    lease.as_mut().expect("staged copy has an ownership lease"),
                    ctx.progress.task.bin_for(dst, ctx.policy.recycle_replaced),
                    written_file.take(),
                    |delay, reason| {
                        if let Some(limiter) = ctx.progress.rate_limit {
                            limiter.retrying(delay, reason);
                        }
                    },
                )
                .map(PromotionReceipt::Owned),
            }
        );
        drop(publication_time);
        #[cfg(test)]
        let promoted = promoted.and_then(|receipt| {
            if !fresh_cloud_copy && test_faults::reply_lost(dst) {
                drop(receipt);
                Err(lease
                    .as_mut()
                    .unwrap()
                    .uncertain_destination("Lost rename reply"))
            } else {
                Ok(receipt)
            }
        });
        match promoted {
            Ok(receipt) => Ok(receipt),
            // A nested mount can look exactly like an ordinary SMB
            // folder. A lost reply is evidence of neither failure
            // nor ownership. Read back a new copy only; never replay
            // the rename or use a content match for a move/replace.
            Err(error)
                if error.is_uncertain_destination()
                    && fresh_copy
                    && !fresh_cloud_copy
                    && super::cloud::confirm_new_copy(src, staged_path, dst, version, ctx) =>
            {
                Ok(PromotionReceipt::Reconciled)
            }
            Err(error) => {
                drop(written_file.take());
                if error.is_uncertain_destination() {
                    // The server may have committed the rename before
                    // disconnecting. Never truncate, reopen or recycle
                    // either name on the basis of a missing reply.
                    return Err(error.context("Finalize destination", &dst.to_string_lossy()));
                }
                let failure = error;
                let failure = if failure.is_conflict() || failure.is_cancelled() {
                    failure
                } else {
                    Failure::with_kind(
                        format!("Finalize destination [{}]: {}", dst.display(), failure),
                        failure.kind,
                    )
                };
                // A complete file that could not be given its name
                // (another program has it open) is kept: the next
                // try is a rename, not a copy. A file that is not
                // kept is cleaned up, and a clean-up that fails is
                // part of the report.
                Err(keep_or_clean_up(
                    lease.take(),
                    failure,
                    ctx,
                    src,
                    staged_path,
                    file_len,
                    source_modified,
                    Some(unflushed),
                ))
            }
        }
    }

    fn finish(
        &self,
        ctx: &CopyContext,
        mut stage: CopyStage,
        promotion: Option<Promotion>,
        (written, version, written_file): (u64, SourceVersion, fs::File),
        named: &mut bool,
        completed_bytes: &mut u64,
    ) -> Result<FileOutcome, Failure> {
        let Self {
            src,
            dst,
            moving,
            file_len,
            source_modified,
            ..
        } = *self;
        // Kept open until the file has its name: it is renamed through
        // this handle. Closed before anything removes the partial file.
        #[cfg(windows)]
        let mut publication = stage
            .lease
            .as_ref()
            .map(|owner| Published::Reopen(owner.staged_identity()));
        let mut written_file = Some(written_file);
        ctx.progress.finalizing(
            completed_bytes.saturating_add(written),
            dst.to_string_lossy().to_string(),
        );
        if ctx.progress.check_cancelled().is_err() {
            drop(written_file.take());
            return Err(keep_or_clean_up(
                stage.lease.take(),
                Failure::cancelled(),
                ctx,
                src,
                &stage.staged_path,
                file_len,
                source_modified,
                Some(stage.unflushed),
            ));
        }
        let mut not_durable = None;
        let mut reconciled = false;
        let use_inplace = promotion.is_none();
        if let Some(promotion) = promotion {
            #[cfg(all(windows, feature = "durable-transfers"))]
            crate::local_copy::before_promotion(
                ctx.operation_id,
                &stage.staged_path,
                written_file.as_ref(),
            )?;
            let receipt = self.publish(ctx, &mut stage, promotion, &mut written_file, &version)?;
            #[cfg(all(windows, feature = "durable-transfers"))]
            if let PromotionReceipt::Owned(handle) = &receipt {
                crate::local_copy::after_promotion(ctx.operation_id, handle.as_ref());
            }
            let renamed = match receipt {
                PromotionReceipt::Owned(file) => file,
                PromotionReceipt::Reconciled => {
                    reconciled = true;
                    None
                }
            };
            *named = true;
            #[cfg(test)]
            super::bench::published(dst);
            #[cfg(windows)]
            let mut renamed = renamed;
            if moving {
                // FAT assigns a new ID on rename. An owned handle returned by
                // promotion still names exactly the object we wrote.
                let _saving = ctx.progress.saving();
                let _flush_time = ctx.progress.task.time_io(IoPhase::Flush);
                #[cfg(windows)]
                if let Some(handle) = renamed.take() {
                    not_durable = flush_moved_file(&handle, dst).err();
                    publication = if stage.guarded_writer
                        && !self.mounted
                        && !crate::transfer_staging::renumbers_files(&handle)
                    {
                        Some(Published::Held(handle))
                    } else {
                        crate::transfer_staging::file_id_from_handle(&handle).map(Published::Reopen)
                    };
                } else {
                    not_durable = flush_under_final_name(None, dst).err();
                }
                #[cfg(not(windows))]
                {
                    not_durable = flush_under_final_name(renamed, dst).err();
                }
            }
            #[cfg(windows)]
            if reconciled {
                publication = None;
            } else if !moving {
                if let Some(file) = renamed {
                    publication = Some(Published::Held(file));
                }
            }
        }
        if moving {
            // The source goes next, and this copy may then be the only
            // one: the folder it is in must be in the task's list on
            // disk, where recovery at start looks.
            if let Some(list) = ctx.records.list() {
                list.settle();
            }
        }
        drop(written_file);
        if let Some(error) = not_durable {
            let reason = format!(
                "Copied, but the copy could not be forced to disk; the source was kept [{}]: {error}",
                dst.display()
            );
            return Err(match stage.lease.as_mut() {
                Some(owner) => owner.uncertain_destination(reason),
                None => Failure::with_kind(reason, FailureKind::UncertainDestination),
            });
        }
        if let Some(mut owner) = stage.lease.take() {
            if use_inplace {
                // The writer has closed. Another program may already
                // have replaced the name, even after a successful flush.
                #[cfg(test)]
                test_faults::about_to_name(dst);
                if let Err(reason) =
                    crate::transfer_staging::check_direct_copy(dst, owner.staged_identity())
                {
                    return Err(owner.uncertain_destination(reason));
                }
            }
            // Failed journal finalization leaves the file unconfirmed.
            // Never retire a source on an incomplete publication receipt.
            ctx.progress
                .task
                .measure_io(IoPhase::Cleanup, || {
                    if reconciled {
                        owner.finish_verified_copy()
                    } else {
                        owner.finish()
                    }
                })
                .map_err(|error| {
                    Failure::with_kind(
                        format!("Finish destination [{}]: {error}", dst.display()),
                        FailureKind::UncertainDestination,
                    )
                })?;
        }
        #[cfg(test)]
        if use_inplace {
            super::bench::published(dst);
        }
        *completed_bytes += written;
        ctx.progress
            .complete_file(*completed_bytes, src.to_string_lossy().to_string());
        Ok(FileOutcome::Copied {
            #[cfg(windows)]
            publication,
            reused: reconciled,
            version,
            destination: dst.to_path_buf(),
        })
    }

    fn failed_attempt(&self, ctx: &CopyContext, stage: CopyStage, error: Failure) -> Failure {
        let Self {
            src,
            file_len,
            source_modified,
            ..
        } = *self;
        let CopyStage {
            mut lease,
            staged_path,
            ..
        } = stage;
        // If switching from server copy to a new local staging object
        // failed after releasing the old one, neither name is ours.
        let Some(mut owner) = lease.take() else {
            return error;
        };
        if error.is_uncertain_destination() {
            return owner.uncertain_destination(error);
        }
        count(Op::Stat, &staged_path);
        if fs::symlink_metadata(&staged_path)
            .is_ok_and(|meta| !meta.file_type().is_file() || meta.len() > file_len)
        {
            return error;
        }
        keep_or_clean_up(
            Some(owner),
            error,
            ctx,
            src,
            &staged_path,
            file_len,
            source_modified,
            None,
        )
    }
}

/// Inspect the writer itself. A path check alone would leave a race before
/// reopening in which a different file could be truncated or appended to.
fn check_reopened_writer(
    actual: Option<crate::transfer_staging::FileIdentity>,
    path: &Path,
    expected: Option<crate::transfer_staging::FileIdentity>,
) -> Result<(), Failure> {
    if expected.is_none() || actual != expected {
        return Err(Failure::with_kind(
            format!(
                "Cannot confirm the reopened destination identity [{}]",
                path.display()
            ),
            FailureKind::UncertainDestination,
        ));
    }
    Ok(())
}

/// Lift read-only on the verified file handle, never on a name that may
/// have been reassigned during a retry.
fn make_writable(
    path: &Path,
    expected: Option<crate::transfer_staging::FileIdentity>,
) -> Result<bool, Failure> {
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_WRITE_ATTRIBUTES,
        };
        options
            .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let Ok(file) = options.open(path) else {
        return Ok(false);
    };
    if expected.is_some() {
        check_reopened_writer(
            crate::transfer_staging::open_file_identity(&file),
            path,
            expected,
        )?;
    }
    Ok(file
        .metadata()
        .map(|meta| meta.permissions())
        .and_then(|mut permissions| {
            #[allow(clippy::permissions_set_readonly_false)]
            permissions.set_readonly(false);
            count(Op::Set, path);
            crash_point(Op::Set, path);
            file.set_permissions(permissions)
        })
        .is_ok())
}

/// What a record says of the source of a file that can be continued; `None`
/// for a file that cannot: one under the size, or whose source has no
/// modification time to know it by.
fn resume_header(
    ctx: &CopyContext,
    dst: &Path,
    file_len: u64,
    source: RetrySource,
) -> Option<sumafile_transfer::resume::Header> {
    // A new pilot ticket must never claim an unrelated legacy checkpoint.
    #[cfg(all(windows, feature = "durable-transfers"))]
    if crate::local_copy::active() {
        return None;
    }
    (file_len >= resumable_from(dst)).then_some(())?;
    Some(sumafile_transfer::resume::Header {
        pass: ctx.operation_id.to_string(),
        source_len: file_len,
        source_id: source.id,
        source_change: source.change,
        source_modified: sumafile_transfer::resume::modified_nanos(source.modified?),
    })
}

/// Ends the lease of a file that failed or was stopped, and answers the
/// failure to report.
///
/// A file with a checkpoint is kept with its record, to be continued, and
/// the failure says how much of it is on the drive. It is cleaned up, as
/// every other file is, when the user cancelled the task or when its source
/// has changed: the kept bytes would be of a file that is no longer there.
/// A source that cannot be looked at (its drive dropped out) has not changed.
/// `written_whole`: the copy wrote the whole file, and what failed came
/// after it (its name, or a stop before it); with how many of its bytes
/// were written since its last flush. Only such a file may be flushed and
/// kept as complete without a checkpoint.
#[allow(clippy::too_many_arguments)]
fn keep_or_clean_up(
    lease: Option<crate::transfer_journal::StagingLease>,
    failure: Failure,
    ctx: &CopyContext,
    src: &Path,
    staged: &Path,
    file_len: u64,
    source_modified: Option<std::time::SystemTime>,
    written_whole: Option<u64>,
) -> Failure {
    let Some(mut owner) = lease else {
        return failure;
    };
    // With its checkpoints taken back: a partial file that cannot be
    // deleted now (another program has it open) is then removed at the next
    // visit to the folder, and is not a kept file meanwhile.
    let clean_up = |owner: crate::transfer_journal::StagingLease, failure: Failure| {
        let kind = failure.kind;
        match ctx
            .progress
            .task
            .measure_io(IoPhase::Cleanup, || owner.discard())
        {
            Ok(()) => failure,
            Err(_) if matches!(kind, FailureKind::Conflict | FailureKind::Cancelled) => failure,
            Err(cleanup) => failure.after_cleanup(Err(cleanup)),
        }
    };
    let has_checkpoint = |owner: &crate::transfer_journal::StagingLease| {
        owner.kept().is_some_and(|kept| kept.at > 0)
    };
    // A complete file whose last flush was left out ("Flush to disk before
    // finishing each file" is off) is flushed now, so that it is kept whole:
    // also one that has no checkpoint yet, because it was copied in less
    // time than one takes. What failed is its rename.
    // Not when the task is being stopped: closing does not wait for a flush.
    // Not a file whose record notes ranges: it has its full length from its
    // first write, with holes that only the record knows of.
    let needs_flush = written_whole.is_some()
        && owner
            .kept()
            .is_some_and(|kept| kept.at < file_len && kept.ranges.is_empty())
        && !failure.restart
        && !failure.is_cancelled()
        && !ctx.policy.verifies_contents()
        && {
            count(Op::Stat, staged);
            fs::symlink_metadata(staged).is_ok_and(|meta| meta.len() == file_len)
        };
    let keep = (has_checkpoint(&owner) || needs_flush) && !ctx.progress.task.discards() && {
        count(Op::Stat, src);
        !fs::metadata(src)
            .is_ok_and(|now| now.len() != file_len || now.modified().ok() != source_modified)
    };
    if !keep {
        return clean_up(owner, failure);
    }
    if needs_flush {
        let unflushed = written_whole.unwrap_or(file_len);
        let saving = ctx.progress.saving();
        let began = Instant::now();
        count(Op::Flush, staged);
        crash_point(Op::Flush, staged);
        let flushed = fs::OpenOptions::new()
            .write(true)
            .open(staged)
            .and_then(|file| file.sync_all());
        ctx.progress.task.record_io(IoPhase::Flush, began.elapsed());
        drop(saving);
        if flushed.is_ok() {
            log_flush(
                "Flush of a whole file that is kept",
                staged,
                unflushed,
                began.elapsed(),
            );
            let _ = owner.checkpoint(file_len, None, &[]);
        }
        if !has_checkpoint(&owner) {
            // Nothing says that any of it is on the drive.
            return clean_up(owner, failure);
        }
    }
    failure.keeping(owner.keep())
}

/// Forces a moved file to disk under its final name, before its source is
/// deleted.
///
/// A move between volumes renames its copy on one volume and deletes the
/// source on another. A power loss, or a pulled drive, can take a rename that
/// was not yet on disk and leave the delete: the copy is then back under its
/// hidden partial name with its source gone. Flushing the file once more
/// after the rename puts the rename on disk first.
///
/// `renamed` is the handle the file was renamed through, when it was. A file
/// renamed by path (every Replace, and wherever the rename through the
/// handle is refused) is opened again. A read-only file, which Windows lets
/// nobody open to write, has the attribute taken off for that open and put
/// back through the handle before the flush. A file that cannot be opened, or
/// a flush that is refused, keeps the source.
pub(super) fn flush_under_final_name(renamed: Option<fs::File>, dst: &Path) -> Result<(), Failure> {
    let file = match renamed {
        Some(file) => file,
        None => open_to_flush(dst)?,
    };
    flush_moved_file(&file, dst)
}

fn flush_moved_file(file: &fs::File, dst: &Path) -> Result<(), Failure> {
    let began = Instant::now();
    count(Op::Flush, dst);
    crash_point(Op::Flush, dst);
    file.sync_all()
        .map_err(|error| Failure::io("Force the moved file to disk", dst, error))?;
    // The file was flushed before it got its name, or an earlier pass had
    // written it: this flush is of the name, and of no bytes this pass
    // wrote since a flush.
    log_flush(
        "Flush of a moved file under its name",
        dst,
        0,
        began.elapsed(),
    );
    Ok(())
}

/// What a move still owes a destination that a retry found complete, before
/// the source is deleted: the source's alternate data streams, which the
/// comparison does not see, and the flush under the final name. A read-only
/// destination has its attribute off only while its streams are written. A
/// failure here keeps the source.
pub(super) fn finish_reused_move(
    task: &sumafile_transfer::task::Task,
    src: &Path,
    dst: &Path,
    destination: &fs::File,
) -> Result<(), Failure> {
    #[cfg(windows)]
    {
        count(Op::Open, src);
        let source = fs::File::open(src).map_err(|error| {
            Failure::io("Open the source for its alternate data streams", src, error)
        })?;
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_ENCRYPTED;
        let source_attributes = source
            .metadata()
            .map_err(|e| Failure::io("Inspect source encryption", src, e))?
            .file_attributes();
        let destination_attributes = destination
            .metadata()
            .map_err(|e| Failure::io("Inspect destination encryption", dst, e))?
            .file_attributes();
        if source_attributes & FILE_ATTRIBUTE_ENCRYPTED != 0
            && destination_attributes & FILE_ATTRIBUTE_ENCRYPTED == 0
        {
            return Err(Failure::new(
                "The existing destination is unencrypted; source retained",
                false,
            ));
        }
        crate::transfer_staging::with_read_only_lifted(destination, dst, || {
            copy_alternate_streams(&source, src, destination, dst, true, true, (task, dst))
        })?;
    }
    #[cfg(not(windows))]
    let _ = (src, task);
    task.measure_io(IoPhase::Flush, || flush_moved_file(destination, dst))
}

fn open_to_flush(dst: &Path) -> Result<fs::File, Failure> {
    const TRIES: u32 = 5;
    for attempt in 1..=TRIES {
        count(Op::Open, dst);
        match crate::transfer_staging::open_past_read_only(dst, fs::OpenOptions::new().write(true))
        {
            Ok(file) => return Ok(file),
            Err(error) => {
                let failure = Failure::io(
                    "Open the moved file to force it to disk; source retained",
                    dst,
                    error,
                );
                if failure.kind != FailureKind::Busy || attempt == TRIES {
                    return Err(failure);
                }
                std::thread::sleep(Duration::from_millis(100));
            }
        }
    }
    unreachable!("a final attempt always returns")
}

pub(crate) fn copy_symlink_with_progress(
    src_path: &Path,
    planned_dst: &Path,
    ctx: &CopyContext,
    completed_bytes: u64,
    conflict: ConflictAction,
) -> Result<FileOutcome, Failure> {
    super::drives::check_media(ctx.progress.task, src_path, planned_dst)?;
    // A drive mounted into a folder is not copied: say so before anyone is
    // asked about a name it would take, and before anything is staged.
    if simplefile_core::links::link_kind_of(src_path)
        == Some(simplefile_core::links::LinkKind::MountPoint)
    {
        return Err(Failure::from(
            simplefile_core::links::MOUNTED_DRIVE_NOT_COPIED.to_string(),
        ));
    }
    let Some((dst_path, replace_existing)) = resolve_file_conflict(planned_dst, conflict)? else {
        return Ok(FileOutcome::Skipped);
    };
    let dst_path = dst_path.as_path();
    if !replace_existing && path_exists_no_follow(dst_path) {
        return Err(Failure::conflict(conflict_for_existing_destination(
            dst_path,
        )));
    }
    let version = capture_source_version_for_path(src_path)?;
    let staged_path = staging_path_for(dst_path, ctx.operation_id)?;
    if path_exists_no_follow(&staged_path) {
        return Err(Failure::from(
            "Refusing an unowned temporary symlink destination",
        ));
    }
    if let Some(folder) = staged_path.parent() {
        ctx.records.enter(folder);
    }
    let opening = ctx.progress.task.time_io(IoPhase::Create);
    recreate_symlink(src_path, &staged_path)?;
    let mut lease = match crate::transfer_journal::StagingLease::record_created(
        &src_path.to_string_lossy(),
        dst_path,
        &staged_path,
    ) {
        Ok(lease) => lease.in_list(ctx.records.list()),
        Err(error) => {
            // Without a record nothing would ever claim the link just
            // created: recovery acts on recorded files only.
            let _ = cleanup_owned_path(&staged_path);
            return Err(Failure::from(error));
        }
    };
    drop(opening);
    if let Err(error) = verify_source_unchanged(src_path, &version) {
        let _ = ctx
            .progress
            .task
            .measure_io(IoPhase::Cleanup, || lease.abort());
        return Err(Failure::from(error));
    }
    if ctx.progress.check_cancelled().is_err() {
        let _ = ctx
            .progress
            .task
            .measure_io(IoPhase::Cleanup, || lease.abort());
        return Err(Failure::cancelled());
    }
    if let Err(error) = ctx.progress.task.measure_io(IoPhase::Publish, || {
        promote_leased_with_policy(
            &staged_path,
            dst_path,
            replace_existing,
            ctx.progress.cancel,
            &ctx.policy,
            &mut lease,
            ctx.progress
                .task
                .bin_for(dst_path, ctx.policy.recycle_replaced),
            None,
            |delay, reason| {
                if let Some(limiter) = ctx.progress.rate_limit {
                    limiter.retrying(delay, reason);
                }
            },
        )
    }) {
        if !error.is_uncertain_destination() {
            let _ = ctx
                .progress
                .task
                .measure_io(IoPhase::Cleanup, || lease.abort());
        }
        let failure = error;
        return Err(if failure.is_conflict() || failure.is_cancelled() {
            failure
        } else {
            Failure::with_kind(
                format!("Finalize destination [{}]: {}", dst_path.display(), failure),
                failure.kind,
            )
        });
    }
    #[cfg(test)]
    super::bench::published(dst_path);
    // A link's record names a partial name that is gone by now: `finish`
    // cannot fail for it.
    #[cfg(windows)]
    let publication = Some(Published::Reopen(lease.staged_identity()));
    if let Err(error) = ctx
        .progress
        .task
        .measure_io(IoPhase::Cleanup, || lease.finish())
    {
        log::warn!("{error}");
    }
    ctx.progress
        .complete_file(completed_bytes, src_path.to_string_lossy().to_string());
    Ok(FileOutcome::Copied {
        #[cfg(windows)]
        publication,
        reused: false,
        version,
        destination: dst_path.to_path_buf(),
    })
}

/// Whether a rename was refused because the two paths are on different
/// volumes (`ERROR_NOT_SAME_DEVICE`, `EXDEV`).
pub(super) fn crosses_volumes(error: &std::io::Error) -> bool {
    error.kind() == std::io::ErrorKind::CrossesDevices
        || (cfg!(windows) && error.raw_os_error() == Some(17))
}

/// A lost reply can mean that the rename already happened. Do not run a
/// merge, replacement or copy fallback on the basis of that reply. This
/// applies to entire folders as well as individual files.
pub(super) fn uncertain_move(
    source: &Path,
    destination: &Path,
    error: &std::io::Error,
) -> Option<Failure> {
    if crosses_volumes(error) {
        return None;
    }
    let reason = if crate::transfer_reliability::transient_io(error) {
        format!("Rename interrupted: {error}")
    } else {
        count(Op::Stat, source);
        let inspection = fs::symlink_metadata(source).err()?;
        format!("Rename reported {error}. Cannot confirm the source: {inspection}")
    };
    Some(Failure::from(format!(
        "{} {reason}. Verify the source [{}] and destination [{}] before retrying",
        crate::transfer_reliability::UNCERTAIN_DESTINATION_PREFIX,
        source.display(),
        destination.display(),
    )))
}

fn rename_move_source(source: &Path, destination: &Path) -> std::io::Result<()> {
    simplefile_core::path_conflict::rename_exclusive(source, destination)?;
    #[cfg(test)]
    if test_faults::reply_lost(destination) {
        return Err(std::io::ErrorKind::ConnectionReset.into());
    }
    Ok(())
}

/// Same-volume moves rename instead of copying. `None` means "not applicable,
/// copy instead" (different volume, an unpublished tree, or a rename error that
/// a copy may still get around). A source held by another program is not such
/// an error: it is reported as busy.
pub(crate) fn move_by_rename(
    source: &Path,
    planned_dst: &Path,
    conflict: ConflictAction,
    ctx: &CopyContext,
) -> Option<Result<FileOutcome, Failure>> {
    use simplefile_core::path_conflict::is_already_exists_error;

    if super::cloud::matches(&ctx.policy, source, planned_dst)
        || !super::plan::same_volume(source, planned_dst)
    {
        return None;
    }
    if let Err(error) = super::drives::check_media(ctx.progress.task, source, planned_dst) {
        return Some(Err(error));
    }
    let (dst, replace_existing) = match resolve_file_conflict(planned_dst, conflict) {
        Ok(Some(resolved)) => resolved,
        Ok(None) => return Some(Ok(FileOutcome::Skipped)),
        Err(error) => return Some(Err(error)),
    };
    if ctx.progress.check_cancelled().is_err() {
        return Some(Err(Failure::cancelled()));
    }
    let renamed = ctx
        .progress
        .task
        .measure_io(IoPhase::Publish, || rename_move_source(source, &dst));
    if let Err(error) = &renamed {
        if let Some(mut failure) = uncertain_move(source, &dst, error) {
            if dst != planned_dst {
                failure.actual_destination = Some(dst.into_boxed_path());
            }
            return Some(Err(failure));
        }
    }
    match renamed {
        Ok(()) => Some(Ok(renamed_outcome(&dst))),
        // Another volume after all: a folder where one is mounted, a letter
        // remapped since it was looked up. The item is copied. A name that
        // exists took this refusal into the Replace swap below, refused the
        // same way, and the item failed.
        Err(error) if crosses_volumes(&error) => None,
        Err(error) if is_already_exists_error(&error) || path_exists_no_follow(&dst) => {
            if !replace_existing {
                return Some(Err(Failure::conflict(conflict_for_existing_destination(
                    &dst,
                ))));
            }
            count(Op::Stat, &dst);
            let existing_is_dir = fs::symlink_metadata(&dst)
                .is_ok_and(|meta| meta.file_type().is_dir() && !meta.file_type().is_symlink());
            if existing_is_dir {
                return Some(Err(Failure::conflict(format!(
                    "destination exists with a different type: {}",
                    dst.display()
                ))));
            }
            // Swap through a unique backup name: the source is renamed, never
            // copied, so no journal entry may ever treat it as a disposable
            // staging object. A locked destination gets the same bounded,
            // visible retries as a staged promotion.
            let mut retry = Retry::from_policy(&ctx.policy);
            loop {
                if ctx.progress.check_cancelled().is_err() {
                    return Some(Err(Failure::cancelled()));
                }
                let bin = ctx.progress.task.bin_for(&dst, ctx.policy.recycle_replaced);
                match ctx.progress.task.measure_io(IoPhase::Publish, || {
                    swap_source_into_place(source, &dst, ctx.records, bin)
                }) {
                    Ok(Swapped::Yes) => return Some(Ok(renamed_outcome(&dst))),
                    // The existing file is back under its name; the item is
                    // copied over it instead.
                    Ok(Swapped::OtherVolume) => return None,
                    Err(error) if error.is_uncertain_destination() => return Some(Err(error)),
                    Err(error) => {
                        let reason = error.to_string();
                        match retry.failed_with(error) {
                            Err(error) => return Some(Err(error)),
                            Ok(delay) => {
                                if let Some(limiter) = ctx.progress.rate_limit {
                                    limiter.retrying(delay, &reason);
                                }
                                if crate::transfer_reliability::wait(delay, ctx.progress.cancel)
                                    .is_err()
                                {
                                    return Some(Err(Failure::cancelled()));
                                }
                            }
                        }
                    }
                }
            }
        }
        Err(error) => {
            // Another program holds the source and lets nobody rename or
            // delete it. Copying instead cannot finish this move, because
            // the source could not be deleted afterwards either: it would
            // read and write the whole file and leave it in both places.
            // The file is reported as busy and gets another round later,
            // like any other busy file.
            let failure = Failure::io("Move source", source, error);
            (failure.kind == FailureKind::Busy).then_some(Err(failure))
        }
    }
}

/// Rename the existing destination aside, rename the source into place, then
/// remove the backup. Any failure leaves the original destination in place.
///
/// Between the two renames the destination's name is free and its file lies
/// under a hidden backup name. The swap is therefore recorded first, on disk,
/// so that recovery puts the original back after a stop at that point, and
/// removes the backup after a stop one step later. The record is removed when
/// the swap is over, and left for recovery when it ends with a file still to
/// put back or a backup still to remove.
/// What a swap through a backup name did, when it failed nothing.
enum Swapped {
    Yes,
    /// The source is on another volume after all: the existing file was put
    /// back under its name, and nothing else changed.
    OtherVolume,
}

/// Renames `source` over `dst` by sending the file at `dst` to the Recycle
/// Bin first, under its own name. `None` when the bin was not used and the
/// swap through a backup name is to be made instead: nothing has changed.
///
/// The swap's record says, on disk, that the original is recycled before it
/// goes. A stop after that leaves the name free, the original in the bin and
/// the source where it was; recovery reports the name.
fn swap_through_the_bin(
    source: &Path,
    dst: &Path,
    records: &crate::transfer_journal::FolderRecords,
    bin: &dyn sumafile_transfer::task::Recycler,
) -> Option<Result<Swapped, Failure>> {
    use crate::transfer_journal::SwapRecord;
    use simplefile_core::path_conflict::is_already_exists_error;

    // A folder that has taken the name is somebody's data: the swap without
    // a bin reports it.
    if is_real_directory(dst) {
        return None;
    }
    if let Some(folder) = dst.parent() {
        records.enter(folder);
    }
    let record = match SwapRecord::begin_recycling(source, dst) {
        Ok(record) => record,
        Err(error)
            if error.starts_with(crate::transfer_reliability::UNCERTAIN_DESTINATION_PREFIX) =>
        {
            return Some(Err(Failure::from(error)));
        }
        Err(error) => {
            return Some(Err(crate::transfer_staging::unrecorded_replacement(
                dst, &error,
            )));
        }
    };
    // The folder is in the task's list on disk before the name is freed, or
    // recovery at start would not look here after a power loss.
    if let Some(list) = records.list() {
        list.settle();
    }
    count(Op::Delete, dst);
    crash_point(Op::Delete, dst);
    if let Err(error) = crate::transfer_staging::recycle_replacement(bin, dst, source) {
        record.finish();
        return Some(Err(error));
    }
    let error = match rename_move_source(source, dst) {
        Ok(()) => {
            record.finish();
            return Some(Ok(Swapped::Yes));
        }
        Err(error) => error,
    };
    if let Some(failure) = uncertain_move(source, dst, &error) {
        if let Some(list) = records.list() {
            list.left_behind();
        }
        return Some(Err(record.hold_for_review(failure)));
    }
    // Another program took the name in that moment: its file is left alone,
    // and the original stays where the user can get it back.
    if is_already_exists_error(&error) || path_exists_no_follow(dst) {
        record.finish();
        return Some(Err(Failure::conflict(format!(
            "destination already exists: {}; the file that had the name before is in the Recycle Bin",
            dst.display()
        ))));
    }
    let restored = bin.restore(dst);
    record.finish();
    Some(match (crosses_volumes(&error), restored) {
        // The source is on another volume after all, and the file is copied.
        // With the original back, as if nothing had been tried; without, the
        // copy finds the name free and the original is where it was to go.
        (true, _) => Ok(Swapped::OtherVolume),
        (false, Ok(())) => Err(Failure::io(
            "Finalize destination (original destination was restored)",
            dst,
            error,
        )),
        (false, Err(restore)) => Err(Failure::from(format!(
            "Finalize destination [{}]: {error}; the original is in the Recycle Bin, and putting it back failed: {restore}",
            dst.display()
        ))),
    })
}

fn swap_source_into_place(
    source: &Path,
    dst: &Path,
    records: &crate::transfer_journal::FolderRecords,
    bin: Option<&dyn sumafile_transfer::task::Recycler>,
) -> Result<Swapped, Failure> {
    use crate::transfer_journal::SwapRecord;
    use simplefile_core::path_conflict::rename_exclusive;

    if let Some(bin) = bin {
        if let Some(swapped) = swap_through_the_bin(source, dst, records, bin) {
            return swapped;
        }
    }

    let backup = crate::transfer_staging::unique_backup_path(dst).map_err(Failure::from)?;
    // The swap keeps a record of its own in the destination's folder, and
    // can leave the existing file under its backup name there.
    if let Some(folder) = dst.parent() {
        records.enter(folder);
    }
    // Where the swap ends with its record still on disk, for recovery to
    // finish: the pass's list stays, so the next start does it.
    let left_for_recovery = || {
        if let Some(list) = records.list() {
            list.left_behind();
        }
    };
    let record = match SwapRecord::begin(source, dst, &backup) {
        Ok(record) => record,
        Err(error)
            if error.starts_with(crate::transfer_reliability::UNCERTAIN_DESTINATION_PREFIX) =>
        {
            return Err(Failure::from(error));
        }
        // A record that cannot be written does not stop the Replace: the
        // renames need no free space, and a full drive is when they are
        // wanted most. But the two renames of the swap are made only with
        // their record: a stop between them would leave the original under
        // its backup name with nothing to put it back. Without a record the
        // file is replaced by one rename, which has no state in between.
        Err(error) => {
            log::warn!(
                "Replacing [{}] in one step, without a recovery record: {error}",
                dst.display()
            );
            let renamed = simplefile_core::path_conflict::rename_replacing(source, dst);
            if let Err(error) = &renamed {
                if let Some(failure) = uncertain_move(source, dst, error) {
                    return Err(failure);
                }
            }
            return match renamed {
                Ok(()) => Ok(Swapped::Yes),
                Err(error) if crosses_volumes(&error) => Ok(Swapped::OtherVolume),
                Err(_) if is_real_directory(dst) => Err(Failure::conflict(format!(
                    "destination exists with a different type: {}",
                    dst.display()
                ))),
                Err(error) => Err(Failure::io("Replace destination", dst, error)),
            };
        }
    };
    // Between the two renames the original lies under its backup name:
    // the folder must be in the task's list on disk before the first, or
    // recovery at start would not look here after a power loss.
    if let Some(list) = records.list() {
        list.settle();
    }
    if let Err(error) = rename_exclusive(dst, &backup) {
        if let Some(failure) = uncertain_move(dst, &backup, &error) {
            left_for_recovery();
            return Err(record.hold_for_review(failure));
        }
        record.finish();
        return Err(Failure::io("Prepare destination replacement", dst, error));
    }
    // The caller saw a file under this name a moment ago. A folder that has
    // taken it since is somebody's data: it goes back under its name and is
    // reported, never deleted as the backup of a replaced file.
    if is_real_directory(&backup) {
        let restored = rename_exclusive(&backup, dst);
        // The record is about a file. It can do nothing for a folder.
        record.finish();
        return Err(match restored {
            Ok(()) => Failure::conflict(format!(
                "destination exists with a different type: {}",
                dst.display()
            )),
            Err(restore) => Failure::from(format!(
                "A folder took the name [{}] and was moved to [{}]; moving it back failed: {restore}",
                dst.display(),
                backup.display()
            )),
        });
    }
    if let Err(error) = rename_move_source(source, dst) {
        if let Some(failure) = uncertain_move(source, dst, &error) {
            left_for_recovery();
            return Err(record.hold_for_review(failure));
        }
        return match rename_exclusive(&backup, dst) {
            Ok(()) if crosses_volumes(&error) => {
                record.finish();
                Ok(Swapped::OtherVolume)
            }
            Ok(()) => Err({
                record.finish();
                Failure::io(
                    "Finalize destination (original destination was restored)",
                    dst,
                    error,
                )
            }),
            // The record stays for review: the restore itself might have
            // completed before the refusal reached the client.
            Err(restore) => Err({
                left_for_recovery();
                record.hold_for_review(Failure::from(format!(
                    "Finalize destination [{}]: {error}; restore from [{}] failed: {restore}",
                    dst.display(),
                    backup.display()
                )))
            }),
        };
    }
    let verified = match record.verified_replacement() {
        Ok(verified) => verified,
        Err(error) => {
            left_for_recovery();
            return Err(record.hold_for_review(Failure::from(error)));
        }
    };
    // Promotion already committed: never replay it just because backup cleanup failed.
    match verified.remove() {
        Ok(()) => {
            record.finish();
            Ok(Swapped::Yes)
        }
        // The move is made: the source has the name, and what it replaced
        // lies beside it. It is a move that was made, and is reported as
        // one: reported as failed, with a source that is gone, it could be
        // neither tried again nor undone. The record stays, and recovery
        // removes what was moved aside.
        Err(error) => {
            left_for_recovery();
            log::warn!(
                "Moved, but the file that was replaced could not be cleared away and remains as [{}]: {error}",
                backup.display()
            );
            Ok(Swapped::Yes)
        }
    }
}

/// The file is at `dst` and its source name is gone: the move is complete.
///
/// Nothing is read back from the renamed file. Its version has no reader (no
/// source is left to verify or delete), opening it to capture one cost several
/// requests for every file of a same-drive move, and a file that could be
/// renamed but not opened for reading (held by another program, or not
/// readable by this user) was reported as failed after it had been moved.
fn renamed_outcome(dst: &Path) -> FileOutcome {
    #[cfg(test)]
    super::bench::published(dst);
    FileOutcome::Copied {
        #[cfg(windows)]
        publication: None,
        reused: false,
        version: SourceVersion::renamed(),
        destination: dst.to_path_buf(),
    }
}

#[cfg(all(test, windows))]
mod encryption_tests {
    use super::{encryption_failure, EncryptRefused};
    use crate::transfer_reliability::FailureKind;
    use std::path::Path;

    /// A program (an antivirus) that held the new file past the retries is
    /// a busy file, tried again later, not a destination that cannot encrypt.
    #[test]
    fn a_new_copy_another_program_holds_is_busy_not_refused() {
        let (src, dst) = (Path::new(r"C:\src\a.bin"), Path::new(r"D:\out\a.bin"));
        let busy = encryption_failure(
            src,
            dst,
            EncryptRefused::InUse(std::io::Error::from_raw_os_error(32)),
        );
        assert_eq!(busy.kind, FailureKind::Busy);
        assert!(busy.message.contains("another program"), "{}", busy.message);
        assert!(!busy.message.contains("Choose an encrypted destination"));

        let refused = encryption_failure(
            src,
            dst,
            EncryptRefused::Cannot("it cannot encrypt files".into()),
        );
        assert_eq!(refused.kind, FailureKind::Permanent);
        assert!(refused.message.contains("plaintext"), "{}", refused.message);
    }
}

#[cfg(test)]
mod conflict_guard_tests {
    use super::{resolve_file_conflict, ConflictAction};
    use crate::progress::kept::Copying;
    use std::fs;

    // If a conditional action reaches publication without a decision,
    // a competing writer must still be protected.
    #[test]
    fn unresolved_rules_never_grant_replacement() {
        for name in ["replace-older", "replace-different"] {
            let job = Copying::new("unresolved_rule");
            let target = job.there("photo.jpg");
            let rule = ConflictAction::parse(name);
            assert_eq!(
                resolve_file_conflict(&target, rule).unwrap(),
                Some((target.clone(), false))
            );
            fs::write(&target, b"another writer").unwrap();
            assert_eq!(resolve_file_conflict(&target, rule).unwrap(), None);
            assert_eq!(
                resolve_file_conflict(&target, ConflictAction::Replace).unwrap(),
                Some((target.clone(), true))
            );
            assert_eq!(fs::read(&target).unwrap(), b"another writer");
        }
    }
}

#[cfg(test)]
mod retry_identity_tests {
    use super::test_faults::{self, At};
    use crate::progress::kept::{Copying, MIB};
    use crate::progress::tuning::Policy;
    use std::fs;

    #[test]
    fn an_in_place_retry_neither_truncates_nor_appends_to_a_replacement() {
        for (name, fault) in [
            ("retry-truncate.bin", At::write_fails_for_now()),
            ("retry-append.bin", At::fail_for_now()),
        ] {
            let copying = Copying::new(name);
            let source = copying.source(name, MIB / 2);
            let destination = copying.there(name);
            let target = destination.clone();
            test_faults::at_offset(name, 64 * 1024, 1, fault);
            test_faults::before_retrying_under(&copying.root, move |_| {
                fs::rename(&target, target.with_extension("aside")).unwrap();
                fs::write(&target, b"another writer").unwrap();
            });
            let (outcome, _) = copying.copy(
                &[&source],
                Policy {
                    inplace: true,
                    ..Copying::policy()
                },
            );
            let error = outcome.unwrap_err();
            assert_eq!(error.outcome.failed[0].kind, "uncertain", "{error:?}");
            assert_eq!(fs::read(&destination).unwrap(), b"another writer");
            assert_eq!(fs::metadata(&source).unwrap().len(), MIB / 2);
        }
    }

    #[test]
    fn secondary_writers_reject_a_different_file_at_the_staging_name() {
        use sumafile_transfer::direct_io::seam;
        for striped in [false, true] {
            let copying = Copying::new("secondary-writer");
            let source = copying.source("secondary.bin", 2 * MIB);
            let target = copying.there("secondary.bin");
            let operation = crate::progress::generate_transfer_operation_id();
            let staging = super::staging_path_for(&target, &operation).unwrap();
            let replaced = staging.clone();
            seam::allow_under(&copying.root);
            test_faults::past_the_cache_from(&copying.root, MIB);
            if striped {
                // Direct I/O falls back to parallel ranges after this hook.
                seam::refuse_under(&copying.out());
                test_faults::several_streams_under(&copying.out());
            }
            test_faults::before_reading_past_the_cache(&copying.root, move |_| {
                fs::rename(&replaced, replaced.with_extension("aside")).unwrap();
                fs::write(&replaced, b"foreign file").unwrap();
            });
            let (outcome, _) = copying.pass_called(
                &operation,
                "copy",
                crate::progress::Request::Selection {
                    sources: vec![source.to_string_lossy().into_owned()],
                    conflict_action: "error".into(),
                },
                Policy {
                    direct_io: true,
                    multi_thread_streams: if striped { 4 } else { 1 },
                    multi_thread_cutoff_mib: 1,
                    ..Copying::policy()
                },
            );
            let error = outcome.unwrap_err();
            assert_eq!(
                error.outcome.failed[0].kind, "uncertain",
                "{striped}: {error:?}"
            );
            assert_eq!(fs::read(&staging).unwrap(), b"foreign file");
            assert!(!target.exists());
        }
    }

    #[test]
    fn a_replaced_direct_copy_is_not_reported_complete_after_the_writer_closes() {
        let copying = Copying::new("direct-finish");
        let source = copying.source("closed.bin", 16384);
        test_faults::before_naming_under(&copying.out(), |destination| {
            fs::rename(destination, destination.with_extension("aside")).unwrap();
            fs::write(destination, b"replacement").unwrap();
        });
        let (outcome, _) = copying.copy(
            &[&source],
            Policy {
                inplace: true,
                ..Copying::policy()
            },
        );
        let error = outcome.unwrap_err();
        assert_eq!(error.outcome.failed[0].kind, "uncertain", "{error:?}");
        assert!(error.outcome.committed.is_empty());
        assert_eq!(
            fs::read(copying.there("closed.bin")).unwrap(),
            b"replacement"
        );
        assert_eq!(
            fs::metadata(copying.there("closed.aside")).unwrap().len(),
            16384
        );
    }
}

#[cfg(test)]
mod uncertain_move_tests {
    use super::*;
    use crate::transfer_journal::{recover_directory_into, FolderRecords};
    use std::io::ErrorKind;
    use sumafile_transfer::interrupted::Report;

    #[test]
    fn an_interrupted_folder_rename_never_becomes_a_merge() {
        let root = super::super::bench::unique_root("lost-folder-reply");
        let source = root.join("original");
        let target = root.join("target");
        fs::create_dir_all(&source).unwrap();
        let exists = std::io::Error::from(ErrorKind::AlreadyExists);
        assert!(uncertain_move(&source, &target, &exists).is_none());
        let timed_out = std::io::Error::from(ErrorKind::TimedOut);
        assert!(uncertain_move(&source, &target, &timed_out)
            .unwrap()
            .is_uncertain_destination());
        fs::rename(&source, &target).unwrap();
        assert!(uncertain_move(&source, &target, &exists)
            .unwrap()
            .is_uncertain_destination());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_missing_swap_participant_cannot_trigger_an_unjournaled_rename() {
        let root = super::super::bench::unique_root("missing-swap-file");
        let source = root.join("original");
        let target = root.join("target");
        for (present, missing) in [(&source, &target), (&target, &source)] {
            fs::create_dir_all(&root).unwrap();
            fs::write(present, b"keep me").unwrap();
            let records = FolderRecords::new("missing-swap-file");
            let failure = swap_source_into_place(&source, &target, &records, None)
                .err()
                .unwrap();
            assert!(failure.is_uncertain_destination(), "{failure}");
            assert_eq!(fs::read(present).unwrap(), b"keep me");
            assert!(!missing.exists());
            fs::remove_dir_all(&root).unwrap();
        }
    }

    #[test]
    fn a_live_swap_record_cannot_be_bypassed_by_an_unjournaled_rename() {
        let root = super::super::bench::unique_root("locked-swap");
        fs::create_dir_all(&root).unwrap();
        let source = root.join("original");
        let target = root.join("target");
        let other = root.join("other");
        let backup = root.join("backup");
        fs::write(&source, b"first move").unwrap();
        fs::write(&other, b"second move").unwrap();
        fs::write(&target, b"original contents").unwrap();
        let held = crate::transfer_journal::SwapRecord::begin(&source, &target, &backup).unwrap();
        let records = FolderRecords::new("locked-swap");
        let failure = swap_source_into_place(&other, &target, &records, None)
            .err()
            .unwrap();
        assert!(failure.is_uncertain_destination(), "{failure}");
        assert_eq!(fs::read(&source).unwrap(), b"first move");
        assert_eq!(fs::read(&other).unwrap(), b"second move");
        assert_eq!(fs::read(&target).unwrap(), b"original contents");
        assert!(!backup.exists());
        held.finish();
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_lost_same_volume_swap_reply_preserves_the_published_file_and_the_original() {
        let root = super::super::bench::unique_root("lost-swap-reply");
        fs::create_dir_all(&root).unwrap();
        let source = root.join("original");
        let target = root.join("target");
        fs::write(&source, b"new file").unwrap();
        fs::write(&target, b"previous contents").unwrap();
        let records = FolderRecords::new("reply-lost");
        test_faults::lose_first_rename_reply(&target);
        let failure = swap_source_into_place(&source, &target, &records, None)
            .err()
            .unwrap();
        assert!(failure.is_uncertain_destination(), "{failure}");
        assert!(!source.exists());
        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();
        assert_eq!(report.review_required, 1);
        assert!(report.removed.is_empty());
        assert!(report.restored.is_empty());
        let backup = report
            .kept
            .iter()
            .find(|path| path.to_string_lossy().ends_with(".sumafile-replace-backup"))
            .unwrap();
        assert_eq!(fs::read(backup).unwrap(), b"previous contents");
        assert_eq!(fs::read(&target).unwrap(), b"new file");

        // Reusing a source name must not turn the held record into the
        // unrecorded single-rename fallback of a full disk.
        fs::write(&source, b"unrelated").unwrap();
        let failure = swap_source_into_place(&source, &target, &records, None)
            .err()
            .unwrap();
        assert!(failure.is_uncertain_destination());
        assert_eq!(fs::read(&source).unwrap(), b"unrelated");
        assert_eq!(fs::read(&target).unwrap(), b"new file");
        assert_eq!(fs::read(backup).unwrap(), b"previous contents");
        fs::remove_dir_all(root).unwrap();
    }
}

#[cfg(test)]
mod verify_failure_tests {
    use super::verify_failure;
    use crate::transfer_reliability::{Failure, FailureKind, CANCELLED_MESSAGE};

    /// A read back that ended on Cancel is reported as cancelled: not as a
    /// copy that could not be verified, which would be tried again.
    #[test]
    fn a_cancelled_read_back_is_a_cancellation() {
        let unreadable = |e: String| Failure::new(format!("Verify [a.bin]: {e}"), true);

        let cancelled = verify_failure(CANCELLED_MESSAGE.to_string(), unreadable);
        assert_eq!(cancelled.kind, FailureKind::Cancelled);
        assert_eq!(cancelled.message, CANCELLED_MESSAGE);

        let failed = verify_failure("Access is denied".to_string(), unreadable);
        assert_eq!(failed.kind, FailureKind::Retryable);
        assert_eq!(failed.message, "Verify [a.bin]: Access is denied");
        // The source is hashed again with a failure that is not tried again,
        // which a cancelled pass would count as settled rather than pending.
        let hash_source = |e: String| Failure::new(format!("Hash source [a.bin]: {e}"), false);
        let cancelled = verify_failure(CANCELLED_MESSAGE.to_string(), hash_source);
        assert_eq!(cancelled.kind, FailureKind::Cancelled);
        let failed = verify_failure("Access is denied".to_string(), hash_source);
        assert_eq!(failed.kind, FailureKind::Permanent);
    }
}
