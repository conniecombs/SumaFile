//! The disk cleanup scan used by the WinUI IPC service. The duplicate checker's
//! scan is `crate::duplicates`, which uses this module's folder check and
//! exclusion patterns.

use crate::models::{CleanupFile, CleanupResult, DuplicateGroup};
use crate::utils::{hex_encode, validate_existing_path_no_resolve};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::fs;
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

pub const DEFAULT_LARGE_FILE_THRESHOLD: u64 = 100 * 1024 * 1024;
pub const DEFAULT_PARTIAL_HASH_BYTES: u64 = 1024 * 1024;
const FIRST_PASS_PROGRESS_INTERVAL: u64 = 128;
const HASH_PROGRESS_INTERVAL: u64 = 16;
const LOCAL_HASH_BUFFER_BYTES: usize = 64 * 1024;

pub fn scan_disk_cleanup(
    directory: &str,
    size_threshold: Option<u64>,
    cancel: &AtomicBool,
    mut progress: impl FnMut(u64, u64, &str),
) -> Result<CleanupResult, String> {
    let root = validate_scan_directory(directory)?;
    let threshold = size_threshold.unwrap_or(DEFAULT_LARGE_FILE_THRESHOLD);
    check_cancelled(cancel)?;

    let mut large_files: Vec<CleanupFile> = Vec::new();
    let mut size_map: HashMap<u64, Vec<PathBuf>> = HashMap::new();
    let mut scanned_files = 0u64;

    progress(0, 0, "Scanning files");

    walk_files(
        &root,
        ScanWalkOptions::default(),
        cancel,
        |_, _| {},
        |path, metadata| -> Result<(), String> {
            scanned_files += 1;
            if scanned_files == 1 || scanned_files.is_multiple_of(FIRST_PASS_PROGRESS_INTERVAL) {
                progress(scanned_files, 0, &path.to_string_lossy());
            }

            let size = metadata.len();
            if size >= threshold {
                large_files.push(CleanupFile {
                    path: path.to_string_lossy().to_string(),
                    size,
                });
            }
            // Empty files are trivially identical; grouping every placeholder
            // and lock file as duplicates is noise and hashes them all.
            if size > 0 {
                size_map.entry(size).or_default().push(path);
            }
            Ok(())
        },
    )?;

    let duplicate_candidates: u64 = size_map
        .values()
        .filter(|files| files.len() > 1)
        .map(|files| files.len() as u64)
        .sum();

    let mut hashed_files = 0u64;
    let mut duplicates: Vec<DuplicateGroup> = Vec::new();
    for files in size_map.into_values() {
        check_cancelled(cancel)?;
        if files.len() < 2 {
            continue;
        }

        let mut seen_identities = std::collections::HashSet::new();
        let unique_files: Vec<PathBuf> = files
            .into_iter()
            .filter(
                |file_path| match sumafile_transfer::staging::file_identity(file_path) {
                    Ok(id) => seen_identities.insert(id),
                    Err(_) => true,
                },
            )
            .collect();
        if unique_files.len() < 2 {
            continue;
        }

        let mut partial_buckets: Vec<Vec<PathBuf>> = Vec::new();
        let mut partial_map: HashMap<String, Vec<PathBuf>> = HashMap::new();
        for file_path in unique_files {
            check_cancelled(cancel)?;
            match compute_partial_sha256(
                &file_path,
                DEFAULT_PARTIAL_HASH_BYTES,
                LOCAL_HASH_BUFFER_BYTES,
                cancel,
            ) {
                Ok(partial_hash) => {
                    partial_map.entry(partial_hash).or_default().push(file_path);
                }
                Err(error) if error.kind() == io::ErrorKind::Interrupted => {
                    return Err("cancelled".to_string());
                }
                Err(_) => continue,
            }
        }
        partial_buckets.extend(partial_map.into_values().filter(|group| group.len() > 1));

        let mut hash_map: HashMap<String, Vec<String>> = HashMap::new();
        for bucket in partial_buckets {
            for file_path in bucket {
                check_cancelled(cancel)?;
                hashed_files += 1;
                if hashed_files == 1 || hashed_files.is_multiple_of(HASH_PROGRESS_INTERVAL) {
                    progress(
                        hashed_files,
                        duplicate_candidates,
                        &file_path.to_string_lossy(),
                    );
                }

                match compute_sha256(&file_path, LOCAL_HASH_BUFFER_BYTES, cancel) {
                    Ok(hash) => {
                        hash_map
                            .entry(hash)
                            .or_default()
                            .push(file_path.to_string_lossy().to_string());
                    }
                    Err(error) if error.kind() == io::ErrorKind::Interrupted => {
                        return Err("cancelled".to_string());
                    }
                    Err(_) => continue,
                }
            }
        }

        for (hash, mut group) in hash_map {
            if group.len() > 1 {
                group.sort();
                duplicates.push(DuplicateGroup { hash, files: group });
            }
        }
    }

    large_files.sort_by(|a, b| b.size.cmp(&a.size).then_with(|| a.path.cmp(&b.path)));
    duplicates.sort_by(|a, b| {
        a.files
            .first()
            .cmp(&b.files.first())
            .then_with(|| a.hash.cmp(&b.hash))
    });

    Ok(CleanupResult {
        large_files,
        duplicates,
        scanned_files,
    })
}

pub(crate) fn validate_scan_directory(directory: &str) -> Result<PathBuf, String> {
    let root = validate_existing_path_no_resolve(directory)?;
    if !root.is_dir() {
        return Err(format!("Path is not a directory: {directory}"));
    }
    Ok(root)
}

#[derive(Default)]
struct ScanWalkOptions {
    max_depth: Option<usize>,
    exclude_matcher: ExcludeMatcher,
}

#[derive(Default)]
pub(crate) struct ExcludeMatcher {
    patterns: Vec<String>,
}

impl ExcludeMatcher {
    pub(crate) fn new(patterns: Vec<String>) -> Self {
        let patterns = patterns
            .into_iter()
            .map(|pattern| normalize_exclude_pattern(&pattern))
            .filter(|pattern| !pattern.is_empty())
            .take(128)
            .collect();
        Self { patterns }
    }

    pub(crate) fn is_excluded(&self, path: &Path, name: &str) -> bool {
        if self.patterns.is_empty() {
            return false;
        }

        let name = name.to_ascii_lowercase();
        let path = normalize_exclude_path(&path.to_string_lossy());
        self.patterns
            .iter()
            .any(|pattern| exclude_pattern_matches(pattern, &name, &path))
    }
}

fn normalize_exclude_pattern(pattern: &str) -> String {
    normalize_exclude_path(pattern.trim())
        .chars()
        .take(256)
        .collect()
}

/// Paths under test are never truncated: cutting them at 256 characters made
/// slash-containing patterns stop matching below deep directories.
fn normalize_exclude_path(path: &str) -> String {
    path.replace('\\', "/").to_ascii_lowercase()
}

fn exclude_pattern_matches(pattern: &str, name: &str, path: &str) -> bool {
    if pattern.contains('*') || pattern.contains('?') {
        return wildcard_matches(pattern, name) || wildcard_matches(pattern, path);
    }

    if pattern.contains('/') {
        path.contains(pattern)
    } else {
        name == pattern || path.split('/').any(|part| part == pattern)
    }
}

fn wildcard_matches(pattern: &str, text: &str) -> bool {
    let pattern = pattern.as_bytes();
    let text = text.as_bytes();
    let mut pattern_index = 0usize;
    let mut text_index = 0usize;
    let mut star_index = None;
    let mut match_index = 0usize;

    while text_index < text.len() {
        if pattern_index < pattern.len()
            && (pattern[pattern_index] == b'?' || pattern[pattern_index] == text[text_index])
        {
            pattern_index += 1;
            text_index += 1;
        } else if pattern_index < pattern.len() && pattern[pattern_index] == b'*' {
            star_index = Some(pattern_index);
            match_index = text_index;
            pattern_index += 1;
        } else if let Some(star) = star_index {
            pattern_index = star + 1;
            match_index += 1;
            text_index = match_index;
        } else {
            return false;
        }
    }

    while pattern_index < pattern.len() && pattern[pattern_index] == b'*' {
        pattern_index += 1;
    }

    pattern_index == pattern.len()
}

fn walk_files(
    root: &Path,
    options: ScanWalkOptions,
    cancel: &AtomicBool,
    mut on_error: impl FnMut(&Path, String),
    mut on_file: impl FnMut(PathBuf, fs::Metadata) -> Result<(), String>,
) -> Result<(), String> {
    let mut stack = vec![root.to_path_buf()];
    let mut depths = vec![0usize];

    while let (Some(dir), Some(depth)) = (stack.pop(), depths.pop()) {
        check_cancelled(cancel)?;
        let entries = match fs::read_dir(&dir) {
            Ok(entries) => entries,
            Err(error) => {
                on_error(&dir, format!("{}: {error}", dir.display()));
                continue;
            }
        };

        for entry in entries {
            check_cancelled(cancel)?;
            let entry = match entry {
                Ok(entry) => entry,
                Err(error) => {
                    on_error(&dir, format!("{}: {error}", dir.display()));
                    continue;
                }
            };
            let path = entry.path();
            let name = entry.file_name().to_string_lossy().to_string();
            if options.exclude_matcher.is_excluded(&path, &name) {
                continue;
            }

            let file_type = match entry.file_type() {
                Ok(file_type) => file_type,
                Err(error) => {
                    on_error(&path, format!("{}: {error}", path.display()));
                    continue;
                }
            };

            if file_type.is_symlink() {
                continue;
            }
            if file_type.is_dir() {
                if options.max_depth.is_none_or(|max_depth| depth < max_depth) {
                    stack.push(path);
                    depths.push(depth + 1);
                }
            } else if file_type.is_file() {
                match entry.metadata() {
                    Ok(metadata) => on_file(path, metadata)?,
                    Err(error) => on_error(&path, format!("{}: {error}", path.display())),
                }
            }
        }
    }

    Ok(())
}

fn check_cancelled(cancel: &AtomicBool) -> Result<(), String> {
    if cancel.load(Ordering::Relaxed) {
        Err("cancelled".to_string())
    } else {
        Ok(())
    }
}

fn compute_partial_sha256(
    path: &Path,
    max_bytes: u64,
    buffer_size: usize,
    cancel: &AtomicBool,
) -> Result<String, io::Error> {
    let mut file = fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; buffer_size.max(4096)];
    let mut remaining = max_bytes;
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "cancelled"));
        }
        if remaining == 0 {
            break;
        }

        let limit = remaining.min(buffer.len() as u64) as usize;
        let n = file.read(&mut buffer[..limit])?;
        if n == 0 {
            break;
        }
        hasher.update(&buffer[..n]);
        remaining = remaining.saturating_sub(n as u64);
    }
    Ok(hex_encode(hasher.finalize()))
}

fn compute_sha256(
    path: &Path,
    buffer_size: usize,
    cancel: &AtomicBool,
) -> Result<String, io::Error> {
    let mut file = fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; buffer_size.max(4096)];
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "cancelled"));
        }
        let n = file.read(&mut buffer)?;
        if n == 0 {
            break;
        }
        hasher.update(&buffer[..n]);
    }
    Ok(hex_encode(hasher.finalize()))
}

#[cfg(test)]
mod tests {
    use super::scan_disk_cleanup;
    use std::fs;
    use std::path::PathBuf;
    use std::sync::atomic::AtomicBool;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_path(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile_core_cleanup_{name}_{nanos}"))
    }

    #[test]
    fn scan_disk_cleanup_finds_large_and_duplicate_files() {
        let root = unique_temp_path("scan");
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("large.bin"), vec![1u8; 16]).unwrap();
        fs::write(root.join("dupe_a.txt"), b"same").unwrap();
        fs::write(root.join("dupe_b.txt"), b"same").unwrap();
        fs::write(root.join("unique.txt"), b"different").unwrap();

        let cancel = AtomicBool::new(false);
        let result =
            scan_disk_cleanup(&root.to_string_lossy(), Some(10), &cancel, |_, _, _| {}).unwrap();

        assert_eq!(result.large_files.len(), 1);
        assert!(result.large_files[0].path.ends_with("large.bin"));
        assert_eq!(result.large_files[0].size, 16);
        assert_eq!(result.duplicates.len(), 1);
        assert_eq!(result.duplicates[0].files.len(), 2);
        assert_eq!(result.scanned_files, 4);

        let _ = fs::remove_dir_all(&root);
    }

    /// Empty files are all byte-identical; reporting every placeholder and
    /// lock file as one giant duplicate group is noise, not a finding.
    #[test]
    fn scan_disk_cleanup_ignores_zero_byte_files() {
        let root = unique_temp_path("cleanup-zero");
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("a.lock"), b"").unwrap();
        fs::write(root.join("b.lock"), b"").unwrap();
        fs::write(root.join("same1.txt"), b"same").unwrap();
        fs::write(root.join("same2.txt"), b"same").unwrap();
        let cancel = AtomicBool::new(false);

        let result =
            scan_disk_cleanup(&root.to_string_lossy(), Some(1), &cancel, |_, _, _| {}).unwrap();

        assert_eq!(result.duplicates.len(), 1, "{:?}", result.duplicates);
        assert!(result.duplicates[0]
            .files
            .iter()
            .all(|file| file.ends_with("same1.txt") || file.ends_with("same2.txt")));
        let _ = fs::remove_dir_all(root);
    }

    /// Paths deeper than 256 characters used to be truncated before matching,
    /// so a `build/cache` exclusion silently stopped applying down there.
    #[test]
    fn exclusions_match_arbitrarily_deep_paths() {
        let matcher = super::ExcludeMatcher::new(vec!["build/cache".to_string()]);
        let mut deep = PathBuf::from("C:/projects");
        for level in 0..30 {
            deep.push(format!("level-{level:02}-with-a-long-name"));
        }
        deep.push("build");
        deep.push("cache");
        deep.push("object.o");
        assert!(deep.to_string_lossy().len() > 256);
        assert!(matcher.is_excluded(&deep, "object.o"));
    }

    #[test]
    fn scan_disk_cleanup_respects_cancellation() {
        let root = unique_temp_path("cancel");
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("file.txt"), b"content").unwrap();

        let cancel = AtomicBool::new(true);
        let result = scan_disk_cleanup(&root.to_string_lossy(), Some(1), &cancel, |_, _, _| {});
        assert_eq!(result.unwrap_err(), "cancelled");

        let _ = fs::remove_dir_all(&root);
    }
}
