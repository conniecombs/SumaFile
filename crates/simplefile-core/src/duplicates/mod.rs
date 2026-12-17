//! The duplicate checker's scan: which files under some folders are copies
//! of each other.
//!
//! Content (the usual way): files are grouped by size, files of one size by
//! their first and last bytes (`read::quick`; a file no larger than those is
//! read whole, once), and what still matches by the hash of all of it.
//! Several folders are listed and several files read at once
//! ([`DuplicateScanOptions::reads_at_once`], which the file service sets by
//! the kind of drive). Hard links to one file are one file. A hash cache
//! (`cache`) lets a scan of the same files again read only what changed.
//!
//! Size and name, and name alone, read no file: they are a quick look, and
//! the groups they make are marked unconfirmed. No action is taken on them
//! (`act::verify_groups`).

pub mod act;
mod cache;
#[cfg(windows)]
mod extra_data;
mod read;
mod walk;

use crate::cleanup::ExcludeMatcher;
use crate::models::{DuplicateCheckFile, DuplicateCheckGroup, DuplicateCheckResult};
use crate::utils::{format_system_time, hex_encode, is_network_path};
use read::Key;
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use walk::Found;

pub const DEFAULT_MIN_SIZE: u64 = 1;
pub const NETWORK_MIN_SIZE: u64 = 64 * 1024;
/// How much of each end of a file the quick look reads.
pub const DEFAULT_QUICK_CHECK_BYTES: u64 = 64 * 1024;
pub const MIN_QUICK_CHECK_BYTES: u64 = 4 * 1024;
pub const MAX_QUICK_CHECK_BYTES: u64 = 16 * 1024 * 1024;
/// The file in the app's data folder that holds the hash cache.
pub const CACHE_FILE_NAME: &str = "duplicate-hashes.txt";

/// What files are the same by.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum MatchBy {
    /// Their contents, byte for byte (by hash). The only way an action may
    /// follow.
    #[default]
    Content,
    /// Their size and their name. Reads no file.
    SizeAndName,
    /// Their name alone, whatever their sizes. Reads no file.
    Name,
}

impl MatchBy {
    fn label(self) -> &'static str {
        match self {
            Self::Content => "content",
            Self::SizeAndName => "size_and_name",
            Self::Name => "name",
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct DuplicateScanOptions {
    /// The folders to scan. A folder inside another one of them is part of
    /// that one.
    pub roots: Vec<String>,
    pub min_size: Option<u64>,
    pub max_size: Option<u64>,
    /// The bytes the quick look reads at each end of a file.
    pub quick_check_bytes: Option<u64>,
    pub max_depth: Option<usize>,
    pub exclude_patterns: Vec<String>,
    /// Only files with these extensions (without the dot); all when empty.
    pub include_extensions: Vec<String>,
    /// Never files with these extensions.
    pub exclude_extensions: Vec<String>,
    /// Hidden and system files and folders are left out.
    pub skip_hidden: bool,
    /// Links and junctions are followed (each folder once) instead of
    /// passed over.
    pub follow_links: bool,
    pub match_by: MatchBy,
    /// Only groups with copies in two or more of the folders.
    pub across_roots_only: bool,
    /// Whether the folders are on a network share; by their paths when None.
    pub network_mode: Option<bool>,
    /// How many files are read, and folders listed, at once.
    pub reads_at_once: Option<usize>,
    /// The hash cache's file; no cache when None.
    pub cache_file: Option<PathBuf>,
}

/// What a scan does as it goes, shared by its workers. The wait is for a
/// test: it makes each listing and each open as slow as on a share.
pub(crate) struct Ctx<'a> {
    pub cancel: &'a AtomicBool,
    pub opens: AtomicU64,
    pub listings: AtomicU64,
    pub found: AtomicU64,
    pub wait: Duration,
}

impl<'a> Ctx<'a> {
    pub(crate) fn new(cancel: &'a AtomicBool) -> Self {
        Self {
            cancel,
            opens: AtomicU64::new(0),
            listings: AtomicU64::new(0),
            found: AtomicU64::new(0),
            wait: Duration::ZERO,
        }
    }

    pub(crate) fn cancelled(&self) -> bool {
        self.cancel.load(Ordering::Relaxed)
    }

    pub(crate) fn wait_as_a_share_would(&self) {
        if !self.wait.is_zero() {
            std::thread::sleep(self.wait);
        }
    }
}

/// What the scan read and listed, for the tests that hold it to a budget.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Counts {
    pub opens: u64,
    pub listings: u64,
}

pub fn scan_duplicates(
    options: DuplicateScanOptions,
    cancel: &AtomicBool,
    progress: impl FnMut(u64, u64, &str),
) -> Result<DuplicateCheckResult, String> {
    scan_counting(options, &Ctx::new(cancel), progress).map(|(result, _)| result)
}

/// A file that may have copies, with what is known of its contents.
struct Candidate {
    found: Found,
    modified_ns: Option<u64>,
    key: Option<Key>,
    whole: Option<[u8; 32]>,
    from_cache: bool,
}

pub(crate) fn scan_counting(
    options: DuplicateScanOptions,
    ctx: &Ctx,
    mut progress: impl FnMut(u64, u64, &str),
) -> Result<(DuplicateCheckResult, Counts), String> {
    let roots = chosen_roots(&options.roots)?;
    let network = options
        .network_mode
        .unwrap_or_else(|| roots.iter().any(|root| is_network_path(root)));
    let min_size = options.min_size.unwrap_or(if network {
        NETWORK_MIN_SIZE
    } else {
        DEFAULT_MIN_SIZE
    });
    let max_size = options.max_size.unwrap_or(u64::MAX);
    let ends = options
        .quick_check_bytes
        .unwrap_or(DEFAULT_QUICK_CHECK_BYTES)
        .clamp(MIN_QUICK_CHECK_BYTES, MAX_QUICK_CHECK_BYTES);
    let reads = options
        .reads_at_once
        .unwrap_or(if network { 8 } else { 4 })
        .clamp(1, 32);
    let include: HashSet<String> = extensions(&options.include_extensions);
    let exclude: HashSet<String> = extensions(&options.exclude_extensions);
    let matcher = ExcludeMatcher::new(options.exclude_patterns.clone());
    if ctx.cancelled() {
        return Err("cancelled".to_string());
    }

    progress(0, 0, "Reading folders");
    let walked = walk::walk(
        &roots,
        &walk::WalkOptions {
            max_depth: options.max_depth,
            exclude: &matcher,
            skip_hidden: options.skip_hidden,
            follow_links: options.follow_links,
            threads: reads.min(8),
            reads_files: options.match_by == MatchBy::Content,
        },
        ctx,
        |found| progress(found, 0, &format!("Reading folders: {found} files")),
    )?;
    let scanned_files = walked.files.len() as u64;
    let mut errors = walked.errors;
    let mut skipped_files = errors.len() as u64;

    let wanted = |file: &Found| {
        if file.size < min_size || file.size > max_size {
            return false;
        }
        let extension = file
            .path
            .extension()
            .map(|extension| extension.to_string_lossy().to_lowercase())
            .unwrap_or_default();
        (include.is_empty() || include.contains(&extension)) && !exclude.contains(&extension)
    };
    // Each file once, and a file with several names (hard links, or a link
    // followed to it) once, where the listing tells.
    let mut seen = HashSet::new();
    let files: Vec<Found> = walked
        .files
        .into_iter()
        .filter(|file| wanted(file))
        .filter(|file| file.identity.is_none_or(|identity| seen.insert(identity)))
        .collect();

    let (groups, tally) = match options.match_by {
        MatchBy::Content => {
            let mut cache = options
                .cache_file
                .as_deref()
                .map(|path| cache::Cache::load(path, SystemTime::now()));
            let outcome = by_content(
                files,
                ends,
                reads,
                ctx,
                cache.as_mut(),
                &mut progress,
                &mut errors,
                &mut skipped_files,
            );
            if let Some(cache) = cache {
                if let Err(error) = cache.save() {
                    log::warn!("duplicate scan: the hash cache could not be saved: {error}");
                }
            }
            outcome?
        }
        MatchBy::SizeAndName => (by_name(files, true), Tally::default()),
        MatchBy::Name => (by_name(files, false), Tally::default()),
    };

    let mut groups: Vec<DuplicateCheckGroup> = groups
        .into_iter()
        .filter(|group| {
            !options.across_roots_only
                || group
                    .files
                    .iter()
                    .map(|file| file.root)
                    .collect::<HashSet<_>>()
                    .len()
                    > 1
        })
        .collect();
    groups.sort_by(|a, b| {
        b.wasted_bytes
            .cmp(&a.wasted_bytes)
            .then_with(|| {
                a.files
                    .first()
                    .map(|file| &file.path)
                    .cmp(&b.files.first().map(|file| &file.path))
            })
            .then_with(|| a.id.cmp(&b.id))
    });
    let total_reclaimable_bytes = groups.iter().map(|group| group.wasted_bytes).sum();
    let in_groups: u64 = groups.iter().map(|group| group.files.len() as u64).sum();
    progress(1, 1, "Duplicate scan complete");
    let counts = Counts {
        opens: ctx.opens.load(Ordering::Relaxed),
        listings: ctx.listings.load(Ordering::Relaxed),
    };
    let candidate_files = if options.match_by == MatchBy::Content {
        tally.candidates
    } else {
        in_groups
    };
    Ok((
        DuplicateCheckResult {
            groups,
            scanned_files,
            candidate_files,
            hashed_files: tally.read,
            cached_files: tally.cached,
            skipped_files,
            errors,
            total_reclaimable_bytes,
            roots: roots
                .iter()
                .map(|root| root.to_string_lossy().to_string())
                .collect(),
            match_by: options.match_by.label().to_string(),
        },
        counts,
    ))
}

/// The folders to scan, each once: a folder inside another is part of it.
fn chosen_roots(roots: &[String]) -> Result<Vec<PathBuf>, String> {
    if roots.is_empty() {
        return Err("Choose a folder to scan".to_string());
    }
    let mut chosen: Vec<PathBuf> = Vec::new();
    for root in roots {
        let path = crate::cleanup::validate_scan_directory(root)?;
        if !chosen.iter().any(|other| inside(&path, other)) {
            chosen.retain(|other| !inside(other, &path));
            chosen.push(path);
        }
    }
    // In the order they were given, less those inside others.
    let keys: Vec<String> = roots
        .iter()
        .map(|root| crate::path_conflict::path_collision_key(Path::new(root)))
        .collect();
    chosen.sort_by_key(|path| {
        let key = crate::path_conflict::path_collision_key(path);
        keys.iter()
            .position(|given| *given == key)
            .unwrap_or(usize::MAX)
    });
    Ok(chosen)
}

/// Whether `path` is `folder` or inside it.
fn inside(path: &Path, folder: &Path) -> bool {
    let key = |path: &Path| {
        let mut key = crate::path_conflict::path_collision_key(path).replace('\\', "/");
        while key.ends_with('/') && key.len() > 1 {
            key.pop();
        }
        key
    };
    let (path, folder) = (key(path), key(folder));
    path == folder || path.starts_with(&format!("{folder}/"))
}

fn extensions(list: &[String]) -> HashSet<String> {
    list.iter()
        .map(|extension| {
            extension
                .trim()
                .trim_start_matches('*')
                .trim_start_matches('.')
                .to_lowercase()
        })
        .filter(|extension| !extension.is_empty())
        .collect()
}

/// What a scan by content counted: files that share a size with another,
/// files it read (their ends or all of them), and files in a group of copies
/// whose hash came from the cache.
#[derive(Default)]
struct Tally {
    candidates: u64,
    read: u64,
    cached: u64,
}

#[allow(clippy::too_many_arguments)]
fn by_content(
    files: Vec<Found>,
    ends: u64,
    reads: usize,
    ctx: &Ctx,
    mut cache: Option<&mut cache::Cache>,
    progress: &mut impl FnMut(u64, u64, &str),
    errors: &mut Vec<String>,
    skipped: &mut u64,
) -> Result<(Vec<DuplicateCheckGroup>, Tally), String> {
    // By size: a file whose size no other file has has no copy.
    let mut by_size: BTreeMap<u64, Vec<Found>> = BTreeMap::new();
    for file in files {
        by_size.entry(file.size).or_default().push(file);
    }
    let mut candidates: Vec<Candidate> = by_size
        .into_values()
        .filter(|files| files.len() > 1)
        .flatten()
        .map(|found| {
            let modified_ns = cache::nanoseconds(found.modified);
            Candidate {
                found,
                modified_ns,
                key: None,
                whole: None,
                from_cache: false,
            }
        })
        .collect();

    // What the cache knows of a file as it is.
    if let Some(cache) = cache.as_deref_mut() {
        for candidate in &mut candidates {
            let Some(modified_ns) = candidate.modified_ns else {
                continue;
            };
            let path = candidate.found.path.to_string_lossy();
            if let Some(whole) = cache.whole(&path, candidate.found.size, modified_ns) {
                candidate.whole = Some(whole);
                candidate.from_cache = true;
                if candidate.found.size <= ends.saturating_mul(2) {
                    candidate.key = Some(Key::Whole(whole));
                }
            }
            if candidate.key.is_none() {
                if let Some(quick) = cache.quick(&path, candidate.found.size, modified_ns, ends) {
                    candidate.key = Some(Key::Ends(quick));
                }
            }
        }
    }
    // A size whose every file the cache knows whole needs no quick look.
    let mut known_whole: HashMap<u64, bool> = HashMap::new();
    for candidate in &candidates {
        let known = known_whole.entry(candidate.found.size).or_insert(true);
        *known &= candidate.whole.is_some();
    }

    // The quick look: all of a small file, the two ends of a larger one.
    let to_look: Vec<usize> = (0..candidates.len())
        .filter(|&index| {
            candidates[index].key.is_none() && !known_whole[&candidates[index].found.size]
        })
        .collect();
    let quick_total = to_look.len() as u64;
    let looked = in_parallel(
        &to_look,
        reads,
        ctx,
        |&index| {
            let candidate = &candidates[index];
            read::quick(&candidate.found.path, candidate.found.size, ends, ctx)
        },
        |done| {
            progress(
                done,
                quick_total,
                "Comparing the ends of files of the same size",
            )
        },
    )?;
    for (index, outcome) in to_look.iter().zip(looked) {
        match outcome {
            Ok(key) => {
                let candidate = &mut candidates[*index];
                if let Key::Whole(whole) = key {
                    candidate.whole = Some(whole);
                }
                candidate.key = Some(key);
                remember(cache.as_deref_mut(), candidate, Some(ends));
            }
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => {
                return Err("cancelled".to_string())
            }
            Err(error) => {
                *skipped += 1;
                errors.push(format!(
                    "{}: {error}",
                    candidates[*index].found.path.display()
                ));
            }
        }
    }

    // What still matches is read whole.
    let mut by_key: HashMap<(u64, Option<Key>), Vec<usize>> = HashMap::new();
    for (index, candidate) in candidates.iter().enumerate() {
        if known_whole[&candidate.found.size] {
            by_key
                .entry((candidate.found.size, None))
                .or_default()
                .push(index);
        } else if candidate.key.is_some() {
            by_key
                .entry((candidate.found.size, candidate.key))
                .or_default()
                .push(index);
        }
    }
    let mut to_read: Vec<usize> = by_key
        .values()
        .filter(|members| members.len() > 1)
        .flatten()
        .copied()
        .filter(|&index| candidates[index].whole.is_none())
        .collect();
    to_read.sort_unstable();
    let whole_total = to_read.len() as u64;
    let wholes = in_parallel(
        &to_read,
        reads,
        ctx,
        |&index| read::whole(&candidates[index].found.path, ctx),
        |done| {
            progress(
                quick_total + done,
                quick_total + whole_total,
                "Comparing whole files",
            )
        },
    )?;
    for (index, outcome) in to_read.iter().zip(wholes) {
        match outcome {
            Ok(whole) => {
                let candidate = &mut candidates[*index];
                candidate.whole = Some(whole);
                remember(cache.as_deref_mut(), candidate, None);
            }
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => {
                return Err("cancelled".to_string())
            }
            Err(error) => {
                *skipped += 1;
                errors.push(format!(
                    "{}: {error}",
                    candidates[*index].found.path.display()
                ));
            }
        }
    }

    // Copies: the same size and the same hash of all of them.
    let mut by_whole: HashMap<(u64, [u8; 32]), Vec<usize>> = HashMap::new();
    for members in by_key.into_values().filter(|members| members.len() > 1) {
        for index in members {
            if let Some(whole) = candidates[index].whole {
                by_whole
                    .entry((candidates[index].found.size, whole))
                    .or_default()
                    .push(index);
            }
        }
    }
    let read: HashSet<usize> = to_look.iter().chain(&to_read).copied().collect();
    let mut tally = Tally {
        candidates: candidates.len() as u64,
        read: read.len() as u64,
        cached: 0,
    };
    let mut groups = Vec::new();
    for ((size, whole), members) in by_whole {
        // A file with no copy is not opened to tell whether it has another name.
        if members.len() < 2 {
            continue;
        }
        let members = one_name_each(members, &candidates, ctx);
        if members.len() < 2 {
            continue;
        }
        tally.cached += members
            .iter()
            .filter(|&&index| candidates[index].from_cache)
            .count() as u64;
        let hash = hex_encode(whole);
        let mut files: Vec<DuplicateCheckFile> = members
            .iter()
            .map(|&index| file_of(&candidates[index].found, candidates[index].from_cache))
            .collect();
        files.sort_by(|a, b| a.path.cmp(&b.path));
        groups.push(DuplicateCheckGroup {
            id: format!("{size}-{}", &hash[..16]),
            hash,
            size,
            wasted_bytes: size.saturating_mul(files.len() as u64 - 1),
            files,
            confirmed: true,
        });
    }
    Ok((groups, tally))
}

/// A file with several names counts once. Where the listing gave no
/// identity (Windows), the files of a group of copies are opened for it:
/// only those, not every file of the same size.
fn one_name_each(members: Vec<usize>, candidates: &[Candidate], ctx: &Ctx) -> Vec<usize> {
    if members
        .iter()
        .all(|&index| candidates[index].found.identity.is_some())
    {
        return members;
    }
    let mut seen = HashSet::new();
    members
        .into_iter()
        .filter(|&index| {
            ctx.opens.fetch_add(1, Ordering::Relaxed);
            match sumafile_transfer::staging::file_identity(&candidates[index].found.path) {
                Ok(identity) => seen.insert(identity),
                Err(_) => true,
            }
        })
        .collect()
}

fn remember(cache: Option<&mut cache::Cache>, candidate: &Candidate, ends: Option<u64>) {
    let (Some(cache), Some(modified_ns)) = (cache, candidate.modified_ns) else {
        return;
    };
    let quick = match (ends, candidate.key) {
        (Some(ends), Some(Key::Ends(hash))) => Some((ends, hash)),
        _ => None,
    };
    cache.remember(
        &candidate.found.path.to_string_lossy(),
        candidate.found.size,
        modified_ns,
        quick,
        candidate.whole,
    );
}

/// Runs `work` on each item with `threads` workers, the results in the
/// items' order. `tick` is called on this thread with how many are done.
fn in_parallel<T: Sync, R: Send>(
    items: &[T],
    threads: usize,
    ctx: &Ctx,
    work: impl Fn(&T) -> R + Sync,
    mut tick: impl FnMut(u64),
) -> Result<Vec<R>, String> {
    let next = AtomicUsize::new(0);
    let done = AtomicU64::new(0);
    let results: Mutex<Vec<Option<R>>> = Mutex::new((0..items.len()).map(|_| None).collect());
    std::thread::scope(|scope| {
        for _ in 0..threads.clamp(1, items.len().max(1)) {
            scope.spawn(|| loop {
                if ctx.cancelled() {
                    return;
                }
                let index = next.fetch_add(1, Ordering::Relaxed);
                let Some(item) = items.get(index) else { return };
                let result = work(item);
                results.lock().unwrap()[index] = Some(result);
                done.fetch_add(1, Ordering::Relaxed);
            });
        }
        let mut last = u64::MAX;
        loop {
            let now = done.load(Ordering::Relaxed);
            if now != last {
                tick(now);
                last = now;
            }
            if now as usize >= items.len() || ctx.cancelled() {
                break;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
    });
    if ctx.cancelled() {
        return Err("cancelled".to_string());
    }
    Ok(results
        .into_inner()
        .unwrap()
        .into_iter()
        .map(|result| result.expect("every item was done"))
        .collect())
}

/// Groups by name, and by size as well when `with_size`. Nothing is read.
fn by_name(files: Vec<Found>, with_size: bool) -> Vec<DuplicateCheckGroup> {
    let mut by: BTreeMap<(u64, String), Vec<Found>> = BTreeMap::new();
    for file in files {
        let name = file
            .path
            .file_name()
            .map(|name| name.to_string_lossy().to_lowercase())
            .unwrap_or_default();
        by.entry((if with_size { file.size } else { 0 }, name))
            .or_default()
            .push(file);
    }
    by.into_iter()
        .filter(|(_, files)| files.len() > 1)
        .map(|((size, name), files)| {
            let largest = files.iter().map(|file| file.size).max().unwrap_or(0);
            let total: u64 = files.iter().map(|file| file.size).sum();
            let mut files: Vec<DuplicateCheckFile> =
                files.iter().map(|file| file_of(file, false)).collect();
            files.sort_by(|a, b| a.path.cmp(&b.path));
            DuplicateCheckGroup {
                id: if with_size {
                    format!("{size}-name-{name}")
                } else {
                    format!("name-{name}")
                },
                hash: String::new(),
                size: if with_size { size } else { largest },
                wasted_bytes: total - largest,
                files,
                confirmed: false,
            }
        })
        .collect()
}

fn file_of(found: &Found, from_cache: bool) -> DuplicateCheckFile {
    let name = found
        .path
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_else(|| found.path.to_string_lossy().to_string());
    DuplicateCheckFile {
        path: found.path.to_string_lossy().to_string(),
        name,
        size: found.size,
        modified: found
            .modified
            .map(format_system_time)
            .unwrap_or_else(|| "-".to_string()),
        modified_ms: found
            .modified
            .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
            .map_or(0, |since| {
                u64::try_from(since.as_millis()).unwrap_or(u64::MAX)
            }),
        root: found.root as u32,
        from_cache,
    }
}

#[cfg(test)]
mod tests;
