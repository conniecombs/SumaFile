//! Disk-backed thumbnail cache to avoid re-generating thumbnails on every visit.
//!
//! Cache key: SHA-256(canonical_path + ":" + file_modified_time + ":" + file_size + ":" + thumb_size)
//! Layout: `%LOCALAPPDATA%\SumaFile\thumbnail-cache\<hex[0..2]>\<hex[2..4]>\<hex>.jpg`
//!
//! The cache stores raw JPEG bytes (no Base64). On cache hit, the thumbnail is
//! served in ~1ms from a disk read instead of ~50ms from image decode + resize.

use sha2::{Digest, Sha256};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// A file earlier versions wrote at the cache root, and went by to tell the
/// cache's folder from the user's. It told nothing: the first thumbnail
/// stored wrote it, into whatever folder the cache path named. Eviction and
/// clearing now go by [`is_cache_file`]; the name is kept so that a clear
/// takes the file away with the thumbnails.
const CACHE_MARKER: &str = ".sumafile-thumbnail-cache";

/// Eviction walks the whole cache; run it at most this often.
const EVICTION_INTERVAL: Duration = Duration::from_secs(60);

/// Default maximum cache size in bytes (500 MB).
const DEFAULT_MAX_CACHE_BYTES: u64 = 500 * 1024 * 1024;

/// Settings key for the user-configurable maximum cache size in MB.
/// Set to 0 to disable the thumbnail cache entirely.
const SETTING_MAX_KEY: &str = "thumbnailCacheMaxMb";

/// Settings key for the user-configurable cache directory path.
/// When empty or unset, defaults to `%LOCALAPPDATA%\SumaFile\thumbnail-cache`.
const SETTING_PATH_KEY: &str = "thumbnailCachePath";

/// Returns the user-configured max cache size in bytes, or the default (500 MB).
/// A value of 0 means the cache is disabled.
fn configured_max_bytes() -> u64 {
    match crate::settings_store::get_db_setting(SETTING_MAX_KEY.to_string()) {
        Ok(Some(value)) => value
            .parse::<u64>()
            .map(|mb| mb * 1024 * 1024)
            .unwrap_or(DEFAULT_MAX_CACHE_BYTES),
        _ => DEFAULT_MAX_CACHE_BYTES,
    }
}

/// Returns true if the thumbnail cache is enabled (max size > 0).
pub fn is_enabled() -> bool {
    configured_max_bytes() > 0
}

/// Returns the default cache root directory.
fn default_cache_root() -> PathBuf {
    let local_app_data = std::env::var("LOCALAPPDATA")
        .unwrap_or_else(|_| std::env::temp_dir().to_string_lossy().to_string());
    PathBuf::from(local_app_data)
        .join("SumaFile")
        .join("thumbnail-cache")
}

/// Returns the thumbnail cache root directory, respecting the user's
/// configured path if set.
fn cache_root() -> PathBuf {
    match crate::settings_store::get_db_setting(SETTING_PATH_KEY.to_string()) {
        Ok(Some(value)) if !value.trim().is_empty() => PathBuf::from(value.trim()),
        _ => default_cache_root(),
    }
}

/// How thumbnails are rendered. Raise it when a rendering change should
/// replace the thumbnails already cached: 2 turns photos the way their Exif
/// orientation says, which 1 did not.
const THUMBNAIL_FORMAT: u32 = 2;

/// Computes the cache key for a given file path, modification time, file size,
/// and requested thumbnail size. A video thumbnail also has the position of
/// its frame, in percent; a picture has none, and its key is the one it had
/// before videos were cached.
fn cache_key(
    path: &str,
    modified: SystemTime,
    size: u64,
    thumb_size: u32,
    position_percent: Option<u8>,
) -> String {
    cache_key_for(
        path,
        modified,
        size,
        thumb_size,
        position_percent,
        VIDEO_THUMBNAIL_FORMAT,
    )
}

/// How video thumbnails are rendered. Raise it when the way a frame is
/// chosen, turned or shaped changes, so that the video thumbnails already
/// cached are left behind. Pictures have [`THUMBNAIL_FORMAT`].
const VIDEO_THUMBNAIL_FORMAT: u32 = 1;

fn cache_key_for(
    path: &str,
    modified: SystemTime,
    size: u64,
    thumb_size: u32,
    position_percent: Option<u8>,
    video_format: u32,
) -> String {
    // The whole time, not its seconds: two saves within one second, to the
    // same size, are two versions of the file.
    let modified_epoch = modified
        .duration_since(SystemTime::UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);

    let mut hasher = Sha256::new();
    hasher.update(b"format:");
    hasher.update(THUMBNAIL_FORMAT.to_le_bytes());
    hasher.update(b":");
    hasher.update(path.as_bytes());
    hasher.update(b":");
    hasher.update(modified_epoch.to_le_bytes());
    hasher.update(b":");
    hasher.update(size.to_le_bytes());
    hasher.update(b":");
    hasher.update(thumb_size.to_le_bytes());
    if let Some(position_percent) = position_percent {
        hasher.update(b":position:");
        hasher.update([position_percent]);
        hasher.update(b":video-format:");
        hasher.update(video_format.to_le_bytes());
    }
    let hash = hasher.finalize();
    hex::encode(hash)
}

/// Returns the cache file path for a given hex key.
fn cache_path(key: &str) -> PathBuf {
    cache_path_in(&cache_root(), key)
}

fn cache_path_in(root: &Path, key: &str) -> PathBuf {
    // Use first 2 hex chars as first directory, next 2 as second directory.
    let (a, rest) = key.split_at(2.min(key.len()));
    let (b, _) = rest.split_at(2.min(rest.len()));
    root.join(a).join(b).join(format!("{key}.jpg"))
}

/// Attempts to read a cached thumbnail. Returns `Some(jpeg_bytes)` on hit.
pub fn get(path: &str, modified: SystemTime, size: u64, thumb_size: u32) -> Option<Vec<u8>> {
    get_at(path, modified, size, thumb_size, None)
}

/// As [`get`], for the thumbnail of a video's frame at `position_percent`.
/// `None` is a picture.
pub fn get_at(
    path: &str,
    modified: SystemTime,
    size: u64,
    thumb_size: u32,
    position_percent: Option<u8>,
) -> Option<Vec<u8>> {
    let key = cache_key(path, modified, size, thumb_size, position_percent);
    let cached = cache_path(&key);
    fs::read(&cached).ok()
}

/// Stores a thumbnail in the cache. Creates parent directories as needed.
/// If the cache write fails (e.g. disk full), the error is silently ignored.
pub fn put(path: &str, modified: SystemTime, size: u64, thumb_size: u32, jpeg_bytes: &[u8]) {
    put_at(path, modified, size, thumb_size, None, jpeg_bytes);
}

/// As [`put`], for the thumbnail of a video's frame at `position_percent`.
/// `None` is a picture.
pub fn put_at(
    path: &str,
    modified: SystemTime,
    size: u64,
    thumb_size: u32,
    position_percent: Option<u8>,
    jpeg_bytes: &[u8],
) {
    let key = cache_key(path, modified, size, thumb_size, position_percent);
    put_in(&cache_root(), &key, jpeg_bytes);
}

fn put_in(root: &Path, key: &str, jpeg_bytes: &[u8]) {
    let cached = cache_path_in(root, key);
    if let Some(parent) = cached.parent() {
        let _ = fs::create_dir_all(parent);
    }
    // Write atomically: a per-call temp name, then rename. A shared `<key>.tmp`
    // let two generators of the same thumbnail truncate each other's file and
    // publish a half-written JPEG.
    let temp = temp_path_for(&cached);
    let written = if let Ok(mut file) = fs::File::create(&temp) {
        file.write_all(jpeg_bytes).is_ok()
    } else {
        false
    };
    if written {
        let _ = fs::rename(&temp, &cached);
    } else {
        let _ = fs::remove_file(&temp);
    }
}

fn temp_path_for(cached: &Path) -> PathBuf {
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let sequence = COUNTER.fetch_add(1, Ordering::Relaxed);
    cached.with_extension(format!("{}.{sequence}.tmp", std::process::id()))
}

/// True for a file the cache itself wrote under `root`: a thumbnail, which
/// lies two folders down under the name its key gives it
/// (`<root>/ab/cd/abcd….jpg`), or the temporary file of one being written.
/// Nothing else under the root is the cache's to count, evict or clear,
/// whatever folder the cache path was pointed at.
fn is_cache_file(root: &Path, file: &Path) -> bool {
    let Ok(relative) = file.strip_prefix(root) else {
        return false;
    };
    let parts: Vec<_> = relative.components().collect();
    let [first, second, name] = parts.as_slice() else {
        return false;
    };
    let (Some(first), Some(second), Some(name)) = (
        first.as_os_str().to_str(),
        second.as_os_str().to_str(),
        name.as_os_str().to_str(),
    ) else {
        return false;
    };
    let Some((key, extension)) = name.split_once('.') else {
        return false;
    };
    let is_key = key.len() == 64
        && key
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte));
    // `<pid>.<sequence>.tmp`, as `temp_path_for` names a write under way.
    let is_temporary = || {
        let mut pieces = extension.split('.');
        let numbers = |piece: Option<&str>| {
            piece
                .is_some_and(|piece| !piece.is_empty() && piece.bytes().all(|b| b.is_ascii_digit()))
        };
        numbers(pieces.next())
            && numbers(pieces.next())
            && pieces.next() == Some("tmp")
            && pieces.next().is_none()
    };
    is_key && key[..2] == *first && key[2..4] == *second && (extension == "jpg" || is_temporary())
}

/// The folders thumbnails lie in: every `<root>/xx/yy` whose two names are
/// two hexadecimal digits each. A folder of the user's can have such a name;
/// what is taken from it is still only what [`is_cache_file`] says.
fn cache_folders(root: &Path) -> Vec<PathBuf> {
    let two_hex = |entry: &fs::DirEntry| {
        entry.file_type().is_ok_and(|kind| kind.is_dir())
            && entry.file_name().to_str().is_some_and(|name| {
                name.len() == 2
                    && name
                        .bytes()
                        .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
            })
    };
    let mut folders = Vec::new();
    for first in fs::read_dir(root).into_iter().flatten().flatten() {
        if !two_hex(&first) {
            continue;
        }
        for second in fs::read_dir(first.path()).into_iter().flatten().flatten() {
            if two_hex(&second) {
                folders.push(second.path());
            }
        }
    }
    folders
}

/// Every file of the cache under `root`, with its time and size.
fn cache_files(root: &Path) -> Vec<(PathBuf, SystemTime, u64)> {
    let mut files = Vec::new();
    for folder in cache_folders(root) {
        for entry in fs::read_dir(&folder).into_iter().flatten().flatten() {
            let path = entry.path();
            let Ok(meta) = entry.metadata() else {
                continue;
            };
            if meta.is_file() && is_cache_file(root, &path) {
                let modified = meta.modified().unwrap_or(SystemTime::UNIX_EPOCH);
                files.push((path, modified, meta.len()));
            }
        }
    }
    files
}

/// Returns the total size of the thumbnail cache in bytes.
pub fn total_size() -> u64 {
    total_size_in(&cache_root())
}

fn total_size_in(root: &Path) -> u64 {
    cache_files(root).iter().map(|(_, _, size)| size).sum()
}

/// Evicts oldest cache entries until total size is under `max_bytes`.
/// Uses file modification time as the LRU proxy (last write = creation time for
/// cache entries since they are write-once).
pub fn evict_if_needed(max_bytes: u64) {
    evict_if_needed_in(&cache_root(), max_bytes);
}

fn evict_if_needed_in(root: &Path, max_bytes: u64) {
    // Only the cache's own files are counted and only they are removed.
    let mut files = cache_files(root);
    let current: u64 = files.iter().map(|(_, _, size)| size).sum();
    if current <= max_bytes {
        return;
    }

    // Sort oldest first.
    files.sort_by_key(|(_, mtime, _)| *mtime);

    let mut freed: u64 = 0;
    let target = current.saturating_sub(max_bytes);
    for (path, _, size) in &files {
        if freed >= target {
            break;
        }
        if fs::remove_file(path).is_ok() {
            freed += size;
        }
    }
}

/// Evicts with the user-configured maximum cache size.
pub fn evict_default() {
    let max = configured_max_bytes();
    if max > 0 {
        evict_if_needed(max);
    }
}

static EVICTION_RUNNING: AtomicBool = AtomicBool::new(false);
static LAST_EVICTION_SECS: AtomicU64 = AtomicU64::new(0);

/// Decide whether an eviction pass should start now: at most one at a time and
/// at most once per `EVICTION_INTERVAL`. The caller that gets `true` owns the
/// pass and must call `finish_eviction` afterwards.
fn should_run_eviction(now: SystemTime) -> bool {
    let now_secs = now
        .duration_since(UNIX_EPOCH)
        .map(|elapsed| elapsed.as_secs())
        .unwrap_or(0);
    let last = LAST_EVICTION_SECS.load(Ordering::Acquire);
    if last != 0 && now_secs.saturating_sub(last) < EVICTION_INTERVAL.as_secs() {
        return false;
    }
    if EVICTION_RUNNING
        .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return false;
    }
    LAST_EVICTION_SECS.store(now_secs, Ordering::Release);
    true
}

fn finish_eviction() {
    EVICTION_RUNNING.store(false, Ordering::Release);
}

/// Run eviction in the background if it is due. Generating a folder of
/// thumbnails used to start one full cache walk per thumbnail.
pub fn schedule_eviction() {
    if !should_run_eviction(SystemTime::now()) {
        return;
    }
    let spawned = std::thread::Builder::new()
        .name("thumb-cache-evict".into())
        .spawn(|| {
            evict_default();
            finish_eviction();
        });
    if spawned.is_err() {
        finish_eviction();
    }
}

/// Clears the thumbnail cache: its own files, and the folders that are
/// empty once they are gone. A file of the user's under the cache path stays.
pub fn clear() {
    clear_in(&cache_root());
}

fn clear_in(root: &Path) {
    for (path, _, _) in cache_files(root) {
        let _ = fs::remove_file(path);
    }
    // `remove_dir` takes an empty folder only, so a folder that still holds
    // something of the user's is left, and so is the root with it.
    for folder in cache_folders(root) {
        let _ = fs::remove_dir(&folder);
        if let Some(parent) = folder.parent() {
            let _ = fs::remove_dir(parent);
        }
    }
    let _ = fs::remove_file(root.join(CACHE_MARKER));
    let _ = fs::remove_dir(root);
}

// A simple inline hex encoder to avoid adding the `hex` crate.
mod hex {
    pub fn encode(bytes: impl AsRef<[u8]>) -> String {
        bytes.as_ref().iter().fold(
            String::with_capacity(bytes.as_ref().len() * 2),
            |mut s, b| {
                use std::fmt::Write;
                let _ = write!(s, "{b:02x}");
                s
            },
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cache_key_is_deterministic() {
        let t = SystemTime::UNIX_EPOCH;
        let k1 = cache_key(r"C:\test.jpg", t, 1234, 128, None);
        let k2 = cache_key(r"C:\test.jpg", t, 1234, 128, None);
        assert_eq!(k1, k2);
        assert_eq!(k1.len(), 64); // SHA-256 hex = 64 chars
    }

    /// Video thumbnails brought the frame's position into the key. A
    /// picture has none, and its key must stay what it was: otherwise every
    /// cached picture thumbnail would be made again.
    #[test]
    fn a_picture_key_is_what_it_was() {
        let modified = SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
        // The key of 2026-12-10, when the modified time went into it whole
        // and not as seconds: every thumbnail was made again once, then.
        let before = "4e1e1757a66c744357f217d70a6b62894cfd4c59303f6c6401b3ae300d46f5e8";

        assert_eq!(
            cache_key(r"C:\p\a.jpg", modified, 12_345, 256, None),
            before
        );
    }

    #[test]
    fn each_position_of_a_video_has_a_key_of_its_own() {
        let t = SystemTime::UNIX_EPOCH;
        let key = |position| cache_key(r"C:\v\a.mp4", t, 1234, 128, position);

        assert_ne!(key(Some(25)), key(Some(60)));
        assert_ne!(key(Some(25)), key(None));
        assert_eq!(key(Some(25)), key(Some(25)));
    }

    /// When the way a video's frame is turned or shaped changes, the
    /// thumbnails already cached are wrong. The video key carries a version
    /// so they can be left behind. A picture's key does not carry it.
    #[test]
    fn a_video_key_carries_its_rendering_version() {
        let t = SystemTime::UNIX_EPOCH;
        let key = |position, version| cache_key_for(r"C:\v\a.mp4", t, 1234, 128, position, version);

        assert_ne!(key(Some(25), 1), key(Some(25), 2));
        assert_eq!(key(None, 1), key(None, 2));
        assert_eq!(
            key(Some(25), VIDEO_THUMBNAIL_FORMAT),
            cache_key(r"C:\v\a.mp4", t, 1234, 128, Some(25))
        );
    }

    #[test]
    fn two_positions_of_one_video_are_kept_apart() {
        let modified = SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_001);
        let path = format!(r"C:\v\kept-apart-{}.mp4", std::process::id());

        put_at(&path, modified, 77, 96, Some(25), b"at a quarter");
        put_at(&path, modified, 77, 96, Some(60), b"past the middle");

        assert_eq!(
            get_at(&path, modified, 77, 96, Some(25)).as_deref(),
            Some(b"at a quarter".as_slice())
        );
        assert_eq!(
            get_at(&path, modified, 77, 96, Some(60)).as_deref(),
            Some(b"past the middle".as_slice())
        );
        assert_eq!(
            get(&path, modified, 77, 96),
            None,
            "a picture's key finds neither"
        );
    }

    /// Two saves of a file within one second, to the same size: the second
    /// has its own thumbnail. The time used to be cut to whole seconds.
    #[test]
    fn cache_key_differs_on_a_change_within_one_second() {
        let saved = SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000);
        let again = saved + Duration::from_millis(40);
        assert_ne!(
            cache_key(r"C:\p\a.jpg", saved, 12_345, 256, None),
            cache_key(r"C:\p\a.jpg", again, 12_345, 256, None)
        );
    }

    #[test]
    fn cache_key_differs_on_size() {
        let t = SystemTime::UNIX_EPOCH;
        let k1 = cache_key(r"C:\test.jpg", t, 1234, 128, None);
        let k2 = cache_key(r"C:\test.jpg", t, 5678, 128, None);
        assert_ne!(k1, k2);
    }

    /// 1.1.2 and earlier cached thumbnails that ignored the photo's orientation. The key carries a format
    /// version, so those entries are left behind instead of shown.
    #[test]
    fn cache_key_is_not_the_key_of_an_earlier_thumbnail_format() {
        let t = SystemTime::UNIX_EPOCH;
        let mut old = Sha256::new();
        old.update(br"C:\test.jpg:");
        old.update(0u64.to_le_bytes());
        old.update(b":");
        old.update(1234u64.to_le_bytes());
        old.update(b":");
        old.update(128u32.to_le_bytes());
        assert_ne!(
            hex::encode(old.finalize()),
            cache_key(r"C:\test.jpg", t, 1234, 128, None)
        );
    }

    #[test]
    fn cache_key_differs_on_thumb_size() {
        let t = SystemTime::UNIX_EPOCH;
        let k1 = cache_key(r"C:\test.jpg", t, 1234, 128, None);
        let k2 = cache_key(r"C:\test.jpg", t, 1234, 256, None);
        assert_ne!(k1, k2);
    }

    // `cache_path` and `get` read the cache folder setting from the metadata
    // database in the app data folder, which other tests redirect: without
    // the lock these two created that database inside another test's folder.
    #[test]
    fn cache_path_has_subdirectories() {
        let _lock = crate::test_support::env_lock().lock().unwrap();
        let key = "abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890";
        let path = cache_path(key);
        let _components: Vec<_> = path.components().collect();
        // Should contain .../ab/cd/<key>.jpg
        let filename = path.file_name().unwrap().to_string_lossy();
        assert!(filename.ends_with(".jpg"));
        assert!(filename.starts_with("ab"));
        let parent = path
            .parent()
            .unwrap()
            .file_name()
            .unwrap()
            .to_string_lossy();
        assert_eq!(parent, "cd");
    }

    #[test]
    fn put_and_get_roundtrip() {
        let _lock = crate::test_support::env_lock().lock().unwrap();
        let jpeg_data = b"fake jpeg bytes for test";
        let t = SystemTime::UNIX_EPOCH;
        let path = r"C:\test-roundtrip-thumb-cache.jpg";

        put(path, t, 999, 128, jpeg_data);
        let cached = get(path, t, 999, 128);

        assert_eq!(cached.as_deref(), Some(jpeg_data.as_slice()));

        // Clean up.
        let key = cache_key(path, t, 999, 128, None);
        let _ = fs::remove_file(cache_path(&key));
    }

    #[test]
    fn get_returns_none_on_miss() {
        let _lock = crate::test_support::env_lock().lock().unwrap();
        let t = SystemTime::UNIX_EPOCH;
        let cached = get(r"C:\nonexistent-thumb-cache-test.jpg", t, 0, 128);
        assert!(cached.is_none());
    }
}

#[cfg(test)]
mod safety_tests {
    use super::{
        cache_path_in, clear_in, evict_if_needed_in, is_cache_file, put_in, should_run_eviction,
        temp_path_for, total_size_in, CACHE_MARKER,
    };
    use std::fs;
    use std::path::{Path, PathBuf};
    use std::time::{Duration, SystemTime};

    fn scratch(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-thumb-safety-{label}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(SystemTime::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Two generators of the same thumbnail must never share a temp file.
    #[test]
    fn temp_paths_are_unique_per_write() {
        let cached = Path::new("C:/cache/ab/cd/abcd.jpg");
        let first = temp_path_for(cached);
        let second = temp_path_for(cached);
        assert_ne!(first, second);
        assert!(first.to_string_lossy().ends_with(".tmp"));
    }

    const KEY: &str = "abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890";

    /// A cache path pointed at a folder that holds the user's own files:
    /// thumbnails are written there, and eviction and clearing take the
    /// thumbnails alone. A marker file used to make the whole folder the
    /// cache's, and the first thumbnail written put the marker there.
    #[test]
    fn eviction_and_clearing_take_only_what_the_cache_wrote() {
        let root = scratch("users-folder");
        fs::write(root.join("holiday.jpg"), vec![1u8; 4096]).unwrap();
        // The user's own files, in folders and under names that look like the cache's.
        fs::create_dir_all(root.join("ab").join("cd")).unwrap();
        fs::write(root.join("ab").join("cd").join("notes.txt"), b"mine").unwrap();
        fs::write(root.join("ab").join("cd").join("abcd.jpg"), b"mine").unwrap();
        fs::write(root.join("ab").join(format!("{KEY}.jpg")), b"mine").unwrap();
        fs::create_dir_all(root.join("ab").join("cd").join("deeper")).unwrap();
        fs::write(
            root.join("ab")
                .join("cd")
                .join("deeper")
                .join(format!("{KEY}.jpg")),
            b"mine",
        )
        .unwrap();

        put_in(&root, KEY, &[7u8; 2048]);
        let thumbnail = cache_path_in(&root, KEY);
        assert_eq!(fs::read(&thumbnail).unwrap(), vec![7u8; 2048]);
        assert_eq!(
            total_size_in(&root),
            2048,
            "only thumbnails count toward the limit"
        );

        evict_if_needed_in(&root, 0);
        assert!(!thumbnail.exists(), "the thumbnail is evicted");
        let mine = [
            root.join("holiday.jpg"),
            root.join("ab").join("cd").join("notes.txt"),
            root.join("ab").join("cd").join("abcd.jpg"),
            root.join("ab").join(format!("{KEY}.jpg")),
            root.join("ab")
                .join("cd")
                .join("deeper")
                .join(format!("{KEY}.jpg")),
        ];
        for file in &mine {
            assert!(file.exists(), "{} was evicted", file.display());
        }

        put_in(&root, KEY, &[7u8; 2048]);
        clear_in(&root);
        assert!(!thumbnail.exists(), "the thumbnail is cleared");
        for file in &mine {
            assert!(file.exists(), "{} was cleared", file.display());
        }
    }

    /// A folder that holds thumbnails only is emptied and removed by a clear,
    /// the marker of an earlier version included.
    #[test]
    fn a_folder_of_thumbnails_alone_is_cleared_away() {
        let root = scratch("cache-only");
        fs::write(root.join(CACHE_MARKER), b"marker").unwrap();
        put_in(&root, KEY, b"jpeg");
        let other = KEY.replace("ab", "12");
        put_in(&root, &other, b"jpeg");
        // A write that was cut short leaves its temporary file.
        let stale = temp_path_for(&cache_path_in(&root, KEY));
        fs::write(&stale, b"half").unwrap();
        assert!(is_cache_file(&root, &stale));

        clear_in(&root);
        assert!(!root.exists());
    }

    /// The oldest thumbnails go first, and only as many as the limit asks.
    #[test]
    fn eviction_takes_the_oldest_thumbnails_until_the_limit_is_met() {
        let root = scratch("oldest-first");
        let old = KEY.replace("ab", "01");
        let new = KEY.replace("ab", "02");
        put_in(&root, &old, &[1u8; 1000]);
        put_in(&root, &new, &[2u8; 1000]);
        let earlier = SystemTime::now() - Duration::from_secs(3600);
        fs::File::options()
            .write(true)
            .open(cache_path_in(&root, &old))
            .unwrap()
            .set_modified(earlier)
            .unwrap();

        evict_if_needed_in(&root, 1500);
        assert!(!cache_path_in(&root, &old).exists());
        assert!(cache_path_in(&root, &new).exists());
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn only_a_file_at_the_place_and_under_the_name_of_a_thumbnail_is_the_caches() {
        let root = Path::new("C:/cache");
        assert!(is_cache_file(root, &cache_path_in(root, KEY)));
        assert!(is_cache_file(
            root,
            &temp_path_for(&cache_path_in(root, KEY))
        ));
        for not_ours in [
            root.join("holiday.jpg"),
            root.join("ab").join(format!("{KEY}.jpg")),
            root.join("ab").join("cd").join("abcd.jpg"),
            root.join("ab").join("cd").join(format!("{KEY}.png")),
            root.join("ab")
                .join("cd")
                .join(format!("{}.jpg", KEY.to_uppercase())),
            root.join("AB").join("cd").join(format!("{KEY}.jpg")),
            root.join("ab")
                .join("cd")
                .join("e")
                .join(format!("{KEY}.jpg")),
            // Not under the two folders its own name gives.
            root.join("12").join("34").join(format!("{KEY}.jpg")),
            root.join("ab").join("cd").join(format!("{KEY}.jpg.bak")),
            Path::new("C:/elsewhere/ab/cd").join(format!("{KEY}.jpg")),
        ] {
            assert!(!is_cache_file(root, &not_ours), "{}", not_ours.display());
        }
    }

    #[test]
    fn eviction_runs_at_most_once_per_interval() {
        // The state is shared with every test that makes a thumbnail, and
        // those run on the real clock. A time years ahead of it is past
        // anything they recorded, and makes their own passes not due.
        let later = SystemTime::now() + Duration::from_secs(10 * 365 * 24 * 3600);
        // One of their passes may be running at this moment.
        let waiting_since = std::time::Instant::now();
        while !should_run_eviction(later) {
            assert!(waiting_since.elapsed() < Duration::from_secs(30));
            std::thread::sleep(Duration::from_millis(5));
        }
        super::finish_eviction();
        assert!(!should_run_eviction(later + Duration::from_secs(5)));
        assert!(should_run_eviction(later + Duration::from_secs(120)));
        super::finish_eviction();
    }
}
