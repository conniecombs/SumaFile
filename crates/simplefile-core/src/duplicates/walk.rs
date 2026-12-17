//! The folders of a duplicate scan, read several at a time.
//!
//! On a network share each listing waits for the server, so listing one
//! folder after another spends most of a scan waiting. Here a few workers
//! take folders from one queue and put the folders they find back on it.

use super::Ctx;
use crate::cleanup::ExcludeMatcher;
use std::collections::{HashSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::{Condvar, Mutex};
use std::time::{Duration, SystemTime};

pub(super) struct WalkOptions<'a> {
    pub max_depth: Option<usize>,
    pub exclude: &'a ExcludeMatcher,
    pub skip_hidden: bool,
    pub follow_links: bool,
    pub threads: usize,
    /// Whether the scan goes on to read the files it finds (it matches by
    /// content). Then an online-only file in a cloud folder is left out.
    pub reads_files: bool,
}

/// A file the walk found.
#[derive(Clone, Debug)]
pub(super) struct Found {
    pub path: PathBuf,
    pub size: u64,
    pub modified: Option<SystemTime>,
    /// Which of the chosen folders it is in.
    pub root: usize,
    /// The device and file number, where the listing gives them: not on
    /// Windows, where a file is opened for them, and only when it has to be.
    pub identity: Option<(u64, u64)>,
}

#[derive(Default)]
pub(super) struct Walked {
    pub files: Vec<Found>,
    pub errors: Vec<String>,
}

struct Queue {
    folders: VecDeque<(PathBuf, usize, usize)>,
    busy: usize,
}

/// Every file under `roots`, read by `options.threads` workers. `tick` is
/// called on this thread now and then with the number of files found so
/// far. Returns "cancelled" when `ctx.cancel` was set.
pub(super) fn walk(
    roots: &[PathBuf],
    options: &WalkOptions,
    ctx: &Ctx,
    mut tick: impl FnMut(u64),
) -> Result<Walked, String> {
    let queue = Mutex::new(Queue {
        folders: roots
            .iter()
            .enumerate()
            .map(|(root, path)| (path.clone(), 0, root))
            .collect(),
        busy: 0,
    });
    let ready = Condvar::new();
    let walked = Mutex::new(Walked::default());
    // With links followed, a folder can be reached twice, or inside itself.
    let visited = Mutex::new(HashSet::new());
    if options.follow_links {
        let mut visited = visited.lock().unwrap();
        for root in roots {
            if let Ok(real) = fs::canonicalize(root) {
                visited.insert(real);
            }
        }
    }

    std::thread::scope(|scope| {
        for _ in 0..options.threads.max(1) {
            scope.spawn(|| loop {
                let job = {
                    let mut state = queue.lock().unwrap();
                    loop {
                        if ctx.cancel.load(Ordering::Relaxed) {
                            return;
                        }
                        if let Some(job) = state.folders.pop_front() {
                            state.busy += 1;
                            break job;
                        }
                        if state.busy == 0 {
                            return;
                        }
                        state = ready
                            .wait_timeout(state, Duration::from_millis(50))
                            .unwrap()
                            .0;
                    }
                };
                let (folder, depth, root) = job;
                let mut found = Walked::default();
                let mut below = Vec::new();
                list(
                    &folder, depth, root, options, ctx, &visited, &mut found, &mut below,
                );
                {
                    let mut state = queue.lock().unwrap();
                    state.folders.extend(below);
                    state.busy -= 1;
                }
                ready.notify_all();
                let mut walked = walked.lock().unwrap();
                walked.files.append(&mut found.files);
                walked.errors.append(&mut found.errors);
            });
        }
        // This thread says how far the walk has got while the workers read.
        loop {
            tick(ctx.found.load(Ordering::Relaxed));
            let state = queue.lock().unwrap();
            if ctx.cancel.load(Ordering::Relaxed) || (state.folders.is_empty() && state.busy == 0) {
                break;
            }
            drop(
                ready
                    .wait_timeout(state, Duration::from_millis(100))
                    .unwrap(),
            );
        }
    });
    if ctx.cancel.load(Ordering::Relaxed) {
        return Err("cancelled".to_string());
    }
    let mut walked = walked.into_inner().unwrap();
    // The same order on every run, however the workers took the folders.
    walked.files.sort_by(|a, b| a.path.cmp(&b.path));
    walked.errors.sort();
    Ok(walked)
}

#[allow(clippy::too_many_arguments)]
fn list(
    folder: &Path,
    depth: usize,
    root: usize,
    options: &WalkOptions,
    ctx: &Ctx,
    visited: &Mutex<HashSet<PathBuf>>,
    found: &mut Walked,
    below: &mut Vec<(PathBuf, usize, usize)>,
) {
    ctx.wait_as_a_share_would();
    ctx.listings.fetch_add(1, Ordering::Relaxed);
    let entries = match fs::read_dir(folder) {
        Ok(entries) => entries,
        Err(error) => {
            found.errors.push(format!("{}: {error}", folder.display()));
            return;
        }
    };
    for entry in entries {
        if ctx.cancel.load(Ordering::Relaxed) {
            return;
        }
        let entry = match entry {
            Ok(entry) => entry,
            Err(error) => {
                found.errors.push(format!("{}: {error}", folder.display()));
                continue;
            }
        };
        let path = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        if options.exclude.is_excluded(&path, &name) {
            continue;
        }
        let file_type = match entry.file_type() {
            Ok(file_type) => file_type,
            Err(error) => {
                found.errors.push(format!("{}: {error}", path.display()));
                continue;
            }
        };
        // A link is passed over, or with links followed, taken for what it
        // leads to.
        let metadata = if file_type.is_symlink() {
            if !options.follow_links {
                continue;
            }
            match fs::metadata(&path) {
                Ok(metadata) => metadata,
                Err(error) => {
                    found.errors.push(format!("{}: {error}", path.display()));
                    continue;
                }
            }
        } else {
            match entry.metadata() {
                Ok(metadata) => metadata,
                Err(error) => {
                    found.errors.push(format!("{}: {error}", path.display()));
                    continue;
                }
            }
        };
        if options.skip_hidden && is_hidden(&name, &metadata) {
            continue;
        }
        if metadata.is_dir() {
            if options.max_depth.is_some_and(|max| depth >= max) {
                continue;
            }
            if options.follow_links {
                let Ok(real) = fs::canonicalize(&path) else {
                    continue;
                };
                if !visited.lock().unwrap().insert(real) {
                    continue;
                }
            }
            below.push((path, depth + 1, root));
        } else if metadata.is_file() {
            // Comparing contents does not download a cloud folder: an
            // online-only file is left out and counted with the unread.
            if options.reads_files && is_left_online(&metadata) {
                found
                    .errors
                    .push(format!("{}: online only, not downloaded", path.display()));
                continue;
            }
            ctx.found.fetch_add(1, Ordering::Relaxed);
            found.files.push(Found {
                size: metadata.len(),
                modified: metadata.modified().ok(),
                root,
                identity: identity_of(&metadata),
                path,
            });
        }
    }
}

/// Whether the file is online only in a cloud folder and is to stay so.
fn is_left_online(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        crate::file_attributes::leave_unread_with(metadata.file_attributes())
    }
    #[cfg(not(windows))]
    {
        let _ = metadata;
        false
    }
}

/// Hidden and system files: by their attributes on Windows, by a name
/// that begins with a dot elsewhere.
fn is_hidden(name: &str, metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const HIDDEN: u32 = 0x2;
        const SYSTEM: u32 = 0x4;
        let _ = name;
        metadata.file_attributes() & (HIDDEN | SYSTEM) != 0
    }
    #[cfg(not(windows))]
    {
        let _ = metadata;
        name.starts_with('.')
    }
}

fn identity_of(metadata: &fs::Metadata) -> Option<(u64, u64)> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        Some((metadata.dev(), metadata.ino()))
    }
    #[cfg(not(unix))]
    {
        let _ = metadata;
        None
    }
}
