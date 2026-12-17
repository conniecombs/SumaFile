//! Session-only RAM cache for filesystem listings, file/image metadata,
//! thumbnails, and recursive folder metrics.
//!
//! Entries live strictly in process memory for the lifetime of the service
//! session and are selectively invalidated on watcher events and on
//! mutating file/archive/trash operations.

use simplefile_core::file_ops::TreeHints;
use simplefile_core::listing_view::ListingView;
use simplefile_core::models::{
    DirectoryListing, FileEntry, FileMetadata, FolderMetrics, ImageMetadata, TreeNode,
};
use simplefile_core::utils::is_network_path;
use std::collections::{HashMap, VecDeque};
use std::fs;
use std::hash::Hash;
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::UNIX_EPOCH;

const DEFAULT_ORDERED_VIEW_MAX_BYTES: usize = 80 * 1024 * 1024;
const DEFAULT_DIR_LISTING_MAX_ENTRIES: usize = 256;
const DEFAULT_DIR_LISTING_MAX_BYTES: usize = 32 * 1024 * 1024;

const DEFAULT_ENTRY_INFO_MAX_ENTRIES: usize = 4_096;
const DEFAULT_ENTRY_INFO_MAX_BYTES: usize = 4 * 1024 * 1024;

const DEFAULT_FILE_METADATA_MAX_ENTRIES: usize = 2_048;
const DEFAULT_FILE_METADATA_MAX_BYTES: usize = 8 * 1024 * 1024;

const DEFAULT_IMAGE_METADATA_MAX_ENTRIES: usize = 2_048;
const DEFAULT_IMAGE_METADATA_MAX_BYTES: usize = 8 * 1024 * 1024;

const DEFAULT_FOLDER_METRICS_MAX_ENTRIES: usize = 1_024;
const DEFAULT_FOLDER_METRICS_MAX_BYTES: usize = 8 * 1024 * 1024;

const DEFAULT_SUBDIRS_MAX_ENTRIES: usize = 1_024;
const DEFAULT_SUBDIRS_MAX_BYTES: usize = 4 * 1024 * 1024;

const DEFAULT_THUMBNAILS_MAX_ENTRIES: usize = 1_024;
const DEFAULT_THUMBNAILS_MAX_BYTES: usize = 24 * 1024 * 1024;

const DEFAULT_CACHE_BYTES: usize = DEFAULT_ORDERED_VIEW_MAX_BYTES
    + DEFAULT_DIR_LISTING_MAX_BYTES
    + DEFAULT_ENTRY_INFO_MAX_BYTES
    + DEFAULT_FILE_METADATA_MAX_BYTES
    + DEFAULT_IMAGE_METADATA_MAX_BYTES
    + DEFAULT_FOLDER_METRICS_MAX_BYTES
    + DEFAULT_SUBDIRS_MAX_BYTES
    + DEFAULT_THUMBNAILS_MAX_BYTES;

#[derive(Debug, serde::Serialize)]
pub struct SessionCacheStats {
    pub name: &'static str,
    pub count: usize,
    pub max_entries: usize,
    pub estimated_bytes: usize,
    pub max_bytes: usize,
    pub hits: u64,
    pub misses: u64,
    pub evictions: u64,
    pub bypasses: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct LruStats {
    pub count: usize,
    pub max_entries: usize,
    pub estimated_bytes: usize,
    pub max_bytes: usize,
    pub hits: u64,
    pub misses: u64,
    pub evictions: u64,
    pub bypasses: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PathStamp {
    pub is_dir: bool,
    pub size: u64,
    pub modified_nanos: u128,
}

impl PathStamp {
    pub fn for_path(path: &Path) -> Option<Self> {
        Self::of(path, false)
    }

    /// The stamp of what `path` holds: for a link, of the file it leads to.
    /// What is made from a file's content (a thumbnail) is stamped with
    /// this: a link does not change when its target does.
    pub fn for_content(path: &Path) -> Option<Self> {
        Self::of(path, true)
    }

    fn of(path: &Path, follow: bool) -> Option<Self> {
        if is_network_path(path) {
            return None;
        }
        let metadata = if follow {
            fs::metadata(path)
        } else {
            fs::symlink_metadata(path)
        }
        .ok()?;
        let modified_nanos = metadata
            .modified()
            .ok()
            .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
            .map(|dur| dur.as_nanos())
            .unwrap_or(0);
        Some(Self {
            is_dir: metadata.is_dir(),
            size: metadata.len(),
            modified_nanos,
        })
    }
}

#[derive(Debug, Clone)]
struct StampedValue<T> {
    stamp: PathStamp,
    value: T,
}

/// How far a cached directory listing can be trusted.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ListingFreshness {
    /// Enumerated moments ago and the folder has not changed since.
    Fresh,
    /// The folder's own stamp still matches, but the listing is old enough
    /// that a file may have changed in place.
    Unverified,
}

/// A directory's own mtime does not change when a child's contents change in
/// place, so a stamped listing can only be trusted for a short while.
const DIRECTORY_LISTING_MAX_AGE: std::time::Duration = std::time::Duration::from_secs(10);

#[derive(Clone)]
struct RecentMetrics {
    checked: std::time::Instant,
    stamp: PathStamp,
    value: FolderMetrics,
}

struct LruSlot<V> {
    value: V,
    estimated_bytes: usize,
    generation: u64,
}

struct BoundedByteLruInner<K, V> {
    max_entries: usize,
    max_bytes: usize,
    estimated_bytes: usize,
    next_generation: u64,
    hits: u64,
    misses: u64,
    evictions: u64,
    bypasses: u64,
    map: HashMap<K, LruSlot<V>>,
    order: VecDeque<(K, u64)>,
}

pub struct BoundedByteLru<K, V> {
    inner: Mutex<BoundedByteLruInner<K, V>>,
}

impl<K, V> BoundedByteLru<K, V>
where
    K: Eq + Hash + Clone,
{
    pub fn new(max_entries: usize, max_bytes: usize) -> Self {
        let max_entries = max_entries.max(1);
        let max_bytes = max_bytes.max(1);
        Self {
            inner: Mutex::new(BoundedByteLruInner {
                max_entries,
                max_bytes,
                estimated_bytes: 0,
                next_generation: 0,
                hits: 0,
                misses: 0,
                evictions: 0,
                bypasses: 0,
                map: HashMap::new(),
                order: VecDeque::new(),
            }),
        }
    }

    pub fn get(&self, key: &K) -> Option<V>
    where
        V: Clone,
    {
        let mut guard = self.inner.lock().ok()?;
        guard.next_generation = guard.next_generation.wrapping_add(1);
        let generation = guard.next_generation;
        if let Some(slot) = guard.map.get_mut(key) {
            slot.generation = generation;
            let value = slot.value.clone();
            guard.order.push_back((key.clone(), generation));
            guard.hits = guard.hits.saturating_add(1);
            Self::compact_order_if_needed(&mut guard);
            Some(value)
        } else {
            guard.misses = guard.misses.saturating_add(1);
            None
        }
    }

    /// Whether `key` is cached, without counting a hit or touching its age.
    pub fn contains_key(&self, key: &K) -> bool {
        self.inner
            .lock()
            .map(|guard| guard.map.contains_key(key))
            .unwrap_or(false)
    }

    pub fn put(&self, key: K, value: V, estimated_bytes: usize) {
        let Ok(mut guard) = self.inner.lock() else {
            return;
        };
        let item_bytes = estimated_bytes.max(1);
        if item_bytes > guard.max_bytes {
            if let Some(removed) = guard.map.remove(&key) {
                guard.estimated_bytes = guard
                    .estimated_bytes
                    .saturating_sub(removed.estimated_bytes);
            }
            guard.bypasses = guard.bypasses.saturating_add(1);
            return;
        }

        if let Some(previous) = guard.map.remove(&key) {
            guard.estimated_bytes = guard
                .estimated_bytes
                .saturating_sub(previous.estimated_bytes);
        }

        while (guard.map.len() >= guard.max_entries
            || guard.estimated_bytes.saturating_add(item_bytes) > guard.max_bytes)
            && !guard.map.is_empty()
        {
            if !Self::evict_oldest(&mut guard) {
                break;
            }
        }

        guard.next_generation = guard.next_generation.wrapping_add(1);
        let generation = guard.next_generation;
        guard.estimated_bytes = guard.estimated_bytes.saturating_add(item_bytes);
        guard.map.insert(
            key.clone(),
            LruSlot {
                value,
                estimated_bytes: item_bytes,
                generation,
            },
        );
        guard.order.push_back((key, generation));
        Self::compact_order_if_needed(&mut guard);
    }

    /// Move an item out without cloning it. The stale recency marker is discarded
    /// by the same compaction path as an explicit removal.
    fn take(&self, key: &K) -> Option<V> {
        let mut guard = self.inner.lock().ok()?;
        if let Some(slot) = guard.map.remove(key) {
            guard.estimated_bytes = guard.estimated_bytes.saturating_sub(slot.estimated_bytes);
            guard.hits = guard.hits.saturating_add(1);
            Some(slot.value)
        } else {
            guard.misses = guard.misses.saturating_add(1);
            None
        }
    }

    pub fn remove(&self, key: &K) -> bool {
        let Ok(mut guard) = self.inner.lock() else {
            return false;
        };
        if let Some(removed) = guard.map.remove(key) {
            guard.estimated_bytes = guard
                .estimated_bytes
                .saturating_sub(removed.estimated_bytes);
            true
        } else {
            false
        }
    }

    pub fn remove_where(&self, predicate: impl Fn(&K, &V) -> bool) -> usize {
        let Ok(mut guard) = self.inner.lock() else {
            return 0;
        };
        let matching_keys: Vec<K> = guard
            .map
            .iter()
            .filter_map(|(k, slot)| {
                if predicate(k, &slot.value) {
                    Some(k.clone())
                } else {
                    None
                }
            })
            .collect();
        let mut removed_count = 0usize;
        for key in matching_keys {
            if let Some(removed) = guard.map.remove(&key) {
                guard.estimated_bytes = guard
                    .estimated_bytes
                    .saturating_sub(removed.estimated_bytes);
                removed_count += 1;
            }
        }
        // The order queue is not rebuilt here. An entry whose key is gone is
        // skipped when eviction reaches it, and the queue is compacted when it
        // grows; rebuilding it (clone and sort every key) on each removal made
        // an invalidation cost more than the scan that found what to remove.
        removed_count
    }

    pub fn clear(&self) {
        if let Ok(mut guard) = self.inner.lock() {
            guard.map.clear();
            guard.order.clear();
            guard.estimated_bytes = 0;
        }
    }

    // Zero disables admission, including work completed after the limit changed.
    fn set_max_bytes(&self, bytes: usize) {
        if let Ok(mut guard) = self.inner.lock() {
            guard.max_bytes = bytes;
            while guard.estimated_bytes > bytes && Self::evict_oldest(&mut guard) {}
            if guard.map.is_empty() {
                guard.order.clear();
            }
        }
    }

    fn status(&self, name: &'static str) -> SessionCacheStats {
        let stats = self.stats();
        SessionCacheStats {
            name,
            count: stats.count,
            max_entries: stats.max_entries,
            estimated_bytes: stats.estimated_bytes,
            max_bytes: stats.max_bytes,
            hits: stats.hits,
            misses: stats.misses,
            evictions: stats.evictions,
            bypasses: stats.bypasses,
        }
    }

    pub fn stats(&self) -> LruStats {
        let Ok(guard) = self.inner.lock() else {
            return LruStats::default();
        };
        LruStats {
            count: guard.map.len(),
            max_entries: guard.max_entries,
            estimated_bytes: guard.estimated_bytes,
            max_bytes: guard.max_bytes,
            hits: guard.hits,
            misses: guard.misses,
            evictions: guard.evictions,
            bypasses: guard.bypasses,
        }
    }

    fn evict_oldest(guard: &mut BoundedByteLruInner<K, V>) -> bool {
        while let Some((oldest_key, generation)) = guard.order.pop_front() {
            if let Some(slot) = guard.map.get(&oldest_key) {
                if slot.generation == generation {
                    if let Some(removed) = guard.map.remove(&oldest_key) {
                        guard.estimated_bytes = guard
                            .estimated_bytes
                            .saturating_sub(removed.estimated_bytes);
                        guard.evictions = guard.evictions.saturating_add(1);
                        return true;
                    }
                }
            }
        }
        false
    }

    fn compact_order_if_needed(guard: &mut BoundedByteLruInner<K, V>) {
        if guard.order.len() <= guard.max_entries.saturating_mul(4).max(64) {
            return;
        }
        Self::rebuild_order(guard);
    }

    fn rebuild_order(guard: &mut BoundedByteLruInner<K, V>) {
        let mut valid: Vec<(K, u64)> = guard
            .map
            .iter()
            .map(|(k, slot)| (k.clone(), slot.generation))
            .collect();
        valid.sort_by_key(|(_, generation)| *generation);
        guard.order.clear();
        guard.order.extend(valid);
    }
}

#[derive(Clone)]
pub struct SessionCache {
    ordered_views: Arc<BoundedByteLru<String, StampedValue<ListingView>>>,
    directory_listings: Arc<BoundedByteLru<String, StampedValue<DirectoryListing>>>,
    listing_stored_at: Arc<std::sync::Mutex<std::collections::HashMap<String, std::time::Instant>>>,
    entry_info: Arc<BoundedByteLru<String, StampedValue<FileEntry>>>,
    file_metadata: Arc<BoundedByteLru<String, StampedValue<FileMetadata>>>,
    image_metadata: Arc<BoundedByteLru<String, StampedValue<ImageMetadata>>>,
    folder_metrics: Arc<BoundedByteLru<String, RecentMetrics>>,
    subdirectories: Arc<BoundedByteLru<String, TreeHints>>,
    thumbnails: Arc<BoundedByteLru<String, StampedValue<Vec<u8>>>>,
}

impl Default for SessionCache {
    fn default() -> Self {
        Self::new()
    }
}

impl SessionCache {
    pub fn new() -> Self {
        Self {
            ordered_views: Arc::new(BoundedByteLru::new(24, DEFAULT_ORDERED_VIEW_MAX_BYTES)),
            directory_listings: Arc::new(BoundedByteLru::new(
                DEFAULT_DIR_LISTING_MAX_ENTRIES,
                DEFAULT_DIR_LISTING_MAX_BYTES,
            )),
            listing_stored_at: Arc::new(std::sync::Mutex::new(std::collections::HashMap::new())),
            entry_info: Arc::new(BoundedByteLru::new(
                DEFAULT_ENTRY_INFO_MAX_ENTRIES,
                DEFAULT_ENTRY_INFO_MAX_BYTES,
            )),
            file_metadata: Arc::new(BoundedByteLru::new(
                DEFAULT_FILE_METADATA_MAX_ENTRIES,
                DEFAULT_FILE_METADATA_MAX_BYTES,
            )),
            image_metadata: Arc::new(BoundedByteLru::new(
                DEFAULT_IMAGE_METADATA_MAX_ENTRIES,
                DEFAULT_IMAGE_METADATA_MAX_BYTES,
            )),
            folder_metrics: Arc::new(BoundedByteLru::new(
                DEFAULT_FOLDER_METRICS_MAX_ENTRIES,
                DEFAULT_FOLDER_METRICS_MAX_BYTES,
            )),
            subdirectories: Arc::new(BoundedByteLru::new(
                DEFAULT_SUBDIRS_MAX_ENTRIES,
                DEFAULT_SUBDIRS_MAX_BYTES,
            )),
            thumbnails: Arc::new(BoundedByteLru::new(
                DEFAULT_THUMBNAILS_MAX_ENTRIES,
                DEFAULT_THUMBNAILS_MAX_BYTES,
            )),
        }
    }

    /// Affects only reusable entries. Open views and operations own their data.
    pub(crate) fn session_stats(
        &self,
        budget_bytes: Option<u64>,
        clear: bool,
    ) -> Result<Vec<SessionCacheStats>, String> {
        if let Some(bytes) = budget_bytes {
            if bytes > 1024 * 1024 * 1024 {
                return Err("Session cache budget exceeds 1 GiB.".into());
            }
            let share =
                |weight: usize| (bytes * weight as u64 / DEFAULT_CACHE_BYTES as u64) as usize;
            // Trim the most readily regenerated objects first.
            self.thumbnails
                .set_max_bytes(share(DEFAULT_THUMBNAILS_MAX_BYTES));
            self.image_metadata
                .set_max_bytes(share(DEFAULT_IMAGE_METADATA_MAX_BYTES));
            self.file_metadata
                .set_max_bytes(share(DEFAULT_FILE_METADATA_MAX_BYTES));
            self.entry_info
                .set_max_bytes(share(DEFAULT_ENTRY_INFO_MAX_BYTES));
            self.folder_metrics
                .set_max_bytes(share(DEFAULT_FOLDER_METRICS_MAX_BYTES));
            self.subdirectories
                .set_max_bytes(share(DEFAULT_SUBDIRS_MAX_BYTES));
            self.directory_listings
                .set_max_bytes(share(DEFAULT_DIR_LISTING_MAX_BYTES));
            self.ordered_views
                .set_max_bytes(share(DEFAULT_ORDERED_VIEW_MAX_BYTES));
            if let Ok(mut stored) = self.listing_stored_at.lock() {
                stored.retain(|key, _| self.directory_listings.contains_key(key));
            }
        }
        if clear {
            self.clear_all();
        }
        Ok(vec![
            self.ordered_views.status("ordered_views"),
            self.directory_listings.status("directory_listings"),
            self.subdirectories.status("subdirectories"),
            self.entry_info.status("entry_info"),
            self.file_metadata.status("file_metadata"),
            self.image_metadata.status("image_metadata"),
            self.folder_metrics.status("folder_metrics"),
            self.thumbnails.status("thumbnails"),
        ])
    }

    pub fn normalize_key(path: &str) -> String {
        let mut normalized = path.trim().replace('/', "\\");
        while normalized.len() > 3 && normalized.ends_with('\\') {
            normalized.pop();
        }
        normalized.to_lowercase()
    }

    fn parent_key(normalized_key: &str) -> Option<String> {
        let path = Path::new(normalized_key);
        let parent = path.parent()?.to_string_lossy();
        if parent.is_empty() || parent == normalized_key {
            return None;
        }
        Some(Self::normalize_key(&parent))
    }

    /// A cached listing that is certainly current: the folder's stamp still
    /// matches and it was enumerated within [`DIRECTORY_LISTING_MAX_AGE`].
    pub fn get_directory_listing(&self, path: &str) -> Option<DirectoryListing> {
        match self.lookup_directory_listing(path)? {
            (listing, ListingFreshness::Fresh) => Some(listing),
            // Kept for callers that can show it and then check it.
            (_, ListingFreshness::Unverified) => None,
        }
    }

    /// A cached listing and how far it can be trusted. A listing whose
    /// folder stamp changed (an entry was added, removed or renamed) is
    /// dropped. One whose stamp still matches but which is older than
    /// [`DIRECTORY_LISTING_MAX_AGE`] comes back as
    /// [`ListingFreshness::Unverified`]: the names are almost certainly
    /// right, but a file may have changed in place, so the caller shows it
    /// at once and enumerates again behind it.
    pub fn lookup_directory_listing(
        &self,
        path: &str,
    ) -> Option<(DirectoryListing, ListingFreshness)> {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return None;
        }
        // A miss must never probe a disconnected drive on the session thread.
        if !self.directory_listings.contains_key(&key) {
            return None;
        }
        let current_stamp = PathStamp::for_path(Path::new(path))?;
        let cached = self.directory_listings.get(&key)?;
        if cached.stamp != current_stamp {
            self.directory_listings.remove(&key);
            if let Ok(mut stored) = self.listing_stored_at.lock() {
                stored.remove(&key);
            }
            return None;
        }

        let fresh = self
            .listing_stored_at
            .lock()
            .ok()
            .and_then(|stored| stored.get(&key).copied())
            .is_some_and(|stored| stored.elapsed() < DIRECTORY_LISTING_MAX_AGE);
        let freshness = if fresh {
            ListingFreshness::Fresh
        } else {
            ListingFreshness::Unverified
        };
        Some((cached.value, freshness))
    }

    /// A detached pane can donate its local, sorted rows. This consumes the old
    /// view, never copies it, and falls back to a new enumeration on a changed stamp.
    /// Its contents are still revalidated because a write to a file need not touch
    /// its parent's timestamp.
    pub(crate) fn remember_view(&self, view: ListingView) {
        if !view.is_cacheable() {
            return;
        }
        let path = view.path();
        let key = Self::normalize_key(path);
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        if key.is_empty() || !stamp.is_dir {
            return;
        }
        let bytes = view.retained_bytes();
        self.forget_directory_listing(path);
        self.ordered_views
            .put(key, StampedValue { stamp, value: view }, bytes);
    }

    pub(crate) fn has_ordered_view(&self, path: &str) -> bool {
        self.ordered_views.contains_key(&Self::normalize_key(path))
    }

    pub(crate) fn take_view(&self, path: &str) -> Option<ListingView> {
        let cached = self.ordered_views.take(&Self::normalize_key(path))?;
        // Casing can be significant in an opted-in directory.
        if cached.value.path() != path || cached.stamp != PathStamp::for_path(Path::new(path))? {
            return None;
        }
        Some(cached.value)
    }

    /// A forced view reload must not leave its older cached copy behind.
    pub fn forget_directory_listing(&self, path: &str) {
        let key = Self::normalize_key(path);
        self.ordered_views.remove(&key);
        self.directory_listings.remove(&key);
        if let Ok(mut stored) = self.listing_stored_at.lock() {
            stored.remove(&key);
        }
    }

    /// Whether a listing of `path` is cached at all, current or not.
    pub fn has_directory_listing(&self, path: &str) -> bool {
        self.directory_listings
            .contains_key(&Self::normalize_key(path))
    }

    pub fn put_directory_listing(&self, path: &str, listing: DirectoryListing) {
        self.store_directory_listing(path, listing, true);
    }

    /// Stores a listing that was not just enumerated (a closing view's
    /// entries, kept current by change events but never re-read as a whole).
    /// It is only ever served as [`ListingFreshness::Unverified`].
    pub fn put_unverified_directory_listing(&self, path: &str, listing: DirectoryListing) {
        self.store_directory_listing(path, listing, false);
    }

    fn store_directory_listing(&self, path: &str, listing: DirectoryListing, verified: bool) {
        if listing.is_network {
            return;
        }
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        if let Ok(mut stored) = self.listing_stored_at.lock() {
            if verified {
                stored.insert(key.clone(), std::time::Instant::now());
            } else {
                stored.remove(&key);
            }
        }
        let estimated_bytes = estimate_directory_listing_bytes(&listing);
        self.directory_listings.put(
            key.clone(),
            StampedValue {
                stamp,
                value: listing,
            },
            estimated_bytes,
        );
        if !self.directory_listings.contains_key(&key) {
            if let Ok(mut stored) = self.listing_stored_at.lock() {
                stored.remove(&key);
            }
        }
        self.forget_times_without_listings();
    }

    /// Lets go of the times of listings that are no longer cached: one was
    /// kept for every folder ever listed. Only once there are more times
    /// than listings can be, so that a store does not walk the map each time.
    fn forget_times_without_listings(&self) {
        if let Ok(mut stored) = self.listing_stored_at.lock() {
            if stored.len() > DEFAULT_DIR_LISTING_MAX_ENTRIES {
                stored.retain(|key, _| self.directory_listings.contains_key(key));
            }
        }
    }

    pub fn get_entry_info(&self, path: &str) -> Option<FileEntry> {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return None;
        }
        let current_stamp = PathStamp::for_path(Path::new(path))?;
        let cached = self.entry_info.get(&key)?;
        if cached.stamp == current_stamp {
            Some(cached.value)
        } else {
            self.entry_info.remove(&key);
            None
        }
    }

    pub fn put_entry_info(&self, path: &str, entry: FileEntry) {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        let bytes = estimate_file_entry_bytes(&entry);
        self.entry_info.put(
            key,
            StampedValue {
                stamp,
                value: entry,
            },
            bytes,
        );
    }

    pub fn get_file_metadata(&self, path: &str) -> Option<FileMetadata> {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return None;
        }
        let current_stamp = PathStamp::for_path(Path::new(path))?;
        let cached = self.file_metadata.get(&key)?;
        if cached.stamp == current_stamp {
            Some(cached.value)
        } else {
            self.file_metadata.remove(&key);
            None
        }
    }

    pub fn put_file_metadata(&self, path: &str, metadata: FileMetadata) {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        let bytes = estimate_file_metadata_bytes(&metadata);
        self.file_metadata.put(
            key,
            StampedValue {
                stamp,
                value: metadata,
            },
            bytes,
        );
    }

    pub fn get_image_metadata(&self, path: &str) -> Option<ImageMetadata> {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return None;
        }
        let current_stamp = PathStamp::for_path(Path::new(path))?;
        let cached = self.image_metadata.get(&key)?;
        if cached.stamp == current_stamp {
            Some(cached.value)
        } else {
            self.image_metadata.remove(&key);
            None
        }
    }

    pub fn put_image_metadata(&self, path: &str, metadata: ImageMetadata) {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        let bytes = estimate_image_metadata_bytes(&metadata);
        self.image_metadata.put(
            key,
            StampedValue {
                stamp,
                value: metadata,
            },
            bytes,
        );
    }

    /// Run on a blocking worker, including cache hits. Reading a stamp can wait on a redirector.
    pub(crate) fn read_folder_metrics(
        &self,
        path: &str,
        cancel: &std::sync::atomic::AtomicBool,
    ) -> Option<FolderMetrics> {
        if cancel.load(std::sync::atomic::Ordering::Relaxed) {
            return None;
        }
        if let Some(metrics) = self.get_folder_metrics(path) {
            return Some(metrics);
        }
        let key = Self::normalize_key(path);
        let mut hints = self.subdirectories.get(&key).unwrap_or_default();
        let metrics =
            simplefile_core::file_ops::get_folder_metrics_with_hints(path, cancel, &mut hints)?;
        self.store_hints(key, hints);
        self.put_folder_metrics(path, metrics.clone());
        Some(metrics)
    }

    pub fn get_folder_metrics(&self, path: &str) -> Option<FolderMetrics> {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return None;
        }
        let current_stamp = PathStamp::for_path(Path::new(path))?;
        let cached = self.folder_metrics.get(&key)?;
        // A file edited in place won't change the containing directory's time.
        if cached.stamp == current_stamp && cached.checked.elapsed() < DIRECTORY_LISTING_MAX_AGE {
            Some(cached.value)
        } else {
            self.folder_metrics.remove(&key);
            None
        }
    }

    pub fn put_folder_metrics(&self, path: &str, metrics: FolderMetrics) {
        let key = Self::normalize_key(path);
        if key.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_path(Path::new(path)) else {
            return;
        };
        let bytes = estimate_folder_metrics_bytes(&metrics);
        self.folder_metrics.put(
            key,
            RecentMetrics {
                checked: std::time::Instant::now(),
                stamp,
                value: metrics,
            },
            bytes,
        );
    }

    /// A parent listing alone cannot prove that an expander is still valid.
    /// Read its direct children and reuse probes only for unchanged local children.
    pub(crate) fn read_subdirectories(&self, path: &str) -> Result<Vec<TreeNode>, String> {
        let key = Self::normalize_key(path);
        let mut hints = self.subdirectories.get(&key).unwrap_or_default();
        let nodes = simplefile_core::file_ops::list_subdirectories_with_hints(path, &mut hints)?;
        self.store_hints(key, hints);
        Ok(nodes)
    }

    fn store_hints(&self, key: String, hints: TreeHints) {
        let bytes = hints.estimated_bytes();
        if !key.is_empty() {
            self.subdirectories.put(key, hints, bytes);
        }
    }

    /// `position`: the frame of a video thumbnail, in percent. A picture
    /// has none, and its key is the path and the size.
    fn thumbnail_key(path: &str, size: Option<u32>, position: Option<u8>) -> String {
        let key = format!("{}\u{1f}{}", Self::normalize_key(path), size.unwrap_or(0));
        match position {
            Some(position) => format!("{key}@{position}"),
            None => key,
        }
    }

    fn extract_thumbnail_path(cache_key: &str) -> &str {
        cache_key
            .split_once('\u{1f}')
            .map(|(path, _)| path)
            .unwrap_or(cache_key)
    }

    pub fn get_thumbnail(&self, path: &str, size: Option<u32>) -> Option<Vec<u8>> {
        self.get_thumbnail_at(path, size, None)
    }

    /// As [`Self::get_thumbnail`], for a video's frame at `position` percent.
    pub fn get_thumbnail_at(
        &self,
        path: &str,
        size: Option<u32>,
        position: Option<u8>,
    ) -> Option<Vec<u8>> {
        let norm_path = Self::normalize_key(path);
        if norm_path.is_empty() {
            return None;
        }
        let current_stamp = PathStamp::for_content(Path::new(path))?;
        let key = Self::thumbnail_key(path, size, position);
        let cached = self.thumbnails.get(&key)?;
        if cached.stamp == current_stamp {
            Some(cached.value)
        } else {
            self.thumbnails.remove(&key);
            None
        }
    }

    pub fn put_thumbnail(&self, path: &str, size: Option<u32>, bytes: Vec<u8>) {
        self.put_thumbnail_at(path, size, None, bytes);
    }

    /// As [`Self::put_thumbnail`], for a video's frame at `position` percent.
    pub fn put_thumbnail_at(
        &self,
        path: &str,
        size: Option<u32>,
        position: Option<u8>,
        bytes: Vec<u8>,
    ) {
        let norm_path = Self::normalize_key(path);
        if norm_path.is_empty() {
            return;
        }
        let Some(stamp) = PathStamp::for_content(Path::new(path)) else {
            return;
        };
        let key = Self::thumbnail_key(path, size, position);
        let estimated = bytes.len().saturating_add(key.len()).saturating_add(64);
        self.thumbnails.put(
            key,
            StampedValue {
                stamp,
                value: bytes,
            },
            estimated,
        );
    }

    /// Selectively invalidates cached entries affected by a mutation or watcher event at `path`.
    /// - Evicts exact path and descendant subtree entries across all caches.
    /// - Evicts the parent directory from `directory_listings` and `subdirectories`.
    /// - Evicts all ancestor directories from `folder_metrics` since recursive size/count changed.
    pub fn invalidate_path(&self, path: &str) {
        self.invalidate_paths([path]);
    }

    /// [`Self::invalidate_path`] for many paths in one pass over each cache.
    /// Deleting ten thousand selected files used to scan every cache ten
    /// thousand times; the scan now runs once, and a key is matched by
    /// looking its own ancestors up in the set of invalidated paths.
    pub fn invalidate_paths<I, S>(&self, paths: I)
    where
        I: IntoIterator<Item = S>,
        S: AsRef<str>,
    {
        let targets = InvalidatedPaths::new(paths.into_iter().filter_map(|path| {
            let target = Self::normalize_key(path.as_ref());
            (!target.is_empty()).then(|| {
                let parent = Self::parent_key(&target);
                (target, parent)
            })
        }));
        if targets.is_empty() {
            return;
        }

        self.ordered_views
            .remove_where(|key, _| targets.covers(key) || targets.is_parent(key));
        self.directory_listings
            .remove_where(|key, _| targets.covers(key) || targets.is_parent(key));
        if let Ok(mut stored) = self.listing_stored_at.lock() {
            stored.retain(|key, _| !(targets.covers(key) || targets.is_parent(key)));
        }
        self.subdirectories
            .remove_where(|key, _| targets.covers(key) || targets.is_parent(key));
        self.entry_info.remove_where(|key, _| targets.covers(key));
        self.file_metadata
            .remove_where(|key, _| targets.covers(key));
        self.image_metadata
            .remove_where(|key, _| targets.covers(key));
        self.thumbnails
            .remove_where(|key, _| targets.covers(Self::extract_thumbnail_path(key)));
        // Recursive folder metrics are affected if the cached folder is a target,
        // a descendant of a target, OR an ancestor of a target.
        self.folder_metrics
            .remove_where(|key, _| targets.covers(key) || targets.is_ancestor(key));
    }

    pub fn clear_all(&self) {
        self.ordered_views.clear();
        self.directory_listings.clear();
        if let Ok(mut stored) = self.listing_stored_at.lock() {
            stored.clear();
        }
        self.entry_info.clear();
        self.file_metadata.clear();
        self.image_metadata.clear();
        self.folder_metrics.clear();
        self.subdirectories.clear();
        self.thumbnails.clear();
    }

    pub fn directory_listing_stats(&self) -> LruStats {
        self.directory_listings.stats()
    }

    pub fn entry_info_stats(&self) -> LruStats {
        self.entry_info.stats()
    }

    pub fn file_metadata_stats(&self) -> LruStats {
        self.file_metadata.stats()
    }

    pub fn image_metadata_stats(&self) -> LruStats {
        self.image_metadata.stats()
    }

    pub fn folder_metrics_stats(&self) -> LruStats {
        self.folder_metrics.stats()
    }
}

/// The normalized paths of one invalidation, arranged so that a cache key is
/// tested in time proportional to its own depth, however many paths there are.
struct InvalidatedPaths {
    targets: std::collections::HashSet<String>,
    parents: std::collections::HashSet<String>,
    /// Every prefix of a target that a cached folder key could be.
    ancestors: std::collections::HashSet<String>,
}

impl InvalidatedPaths {
    fn new(paths: impl Iterator<Item = (String, Option<String>)>) -> Self {
        let mut invalidated = Self {
            targets: Default::default(),
            parents: Default::default(),
            ancestors: Default::default(),
        };
        for (target, parent) in paths {
            for prefix in path_prefixes(&target).skip(1) {
                if !invalidated.ancestors.insert(prefix.to_string()) {
                    // Its own prefixes went in with it.
                    break;
                }
            }
            if let Some(parent) = parent {
                invalidated.parents.insert(parent);
            }
            invalidated.targets.insert(target);
        }
        invalidated
    }

    fn is_empty(&self) -> bool {
        self.targets.is_empty()
    }

    /// `key` is a target or lies below one.
    fn covers(&self, key: &str) -> bool {
        path_prefixes(key).any(|prefix| self.targets.contains(prefix))
    }

    fn is_parent(&self, key: &str) -> bool {
        self.parents.contains(key)
    }

    /// A target lies below `key`.
    fn is_ancestor(&self, key: &str) -> bool {
        self.ancestors.contains(key)
    }
}

/// `path` itself, then each shorter path it lies below, longest first. A
/// prefix is given both without and with its trailing separator, because a
/// drive root is kept as `c:\` and every other folder without one.
fn path_prefixes(path: &str) -> impl Iterator<Item = &str> {
    let separators = path
        .char_indices()
        .rev()
        .filter(|(_, ch)| *ch == '\\')
        .flat_map(move |(index, _)| [&path[..=index], &path[..index]]);
    std::iter::once(path)
        .chain(separators)
        .filter(|prefix| !prefix.is_empty())
}

#[cfg(test)]
fn path_is_same_or_descendant(candidate: &str, root: &str) -> bool {
    if candidate == root {
        return true;
    }
    let Some(rest) = candidate.strip_prefix(root) else {
        return false;
    };
    root.ends_with('\\') || rest.starts_with('\\')
}

fn estimate_file_entry_bytes(entry: &FileEntry) -> usize {
    std::mem::size_of::<FileEntry>()
        .saturating_add(entry.name.len())
        .saturating_add(entry.path.len())
        .saturating_add(entry.modified.len())
        .saturating_add(entry.extension.len())
        .saturating_add(entry.permissions.as_ref().map_or(0, String::len))
        .saturating_add(entry.symlink_target.as_ref().map_or(0, String::len))
        .saturating_add(entry.git_status.as_ref().map_or(0, String::len))
        .saturating_add(entry.link_kind.as_ref().map_or(0, String::len))
        .saturating_add(entry.link_state.as_ref().map_or(0, String::len))
}

fn estimate_directory_listing_bytes(listing: &DirectoryListing) -> usize {
    let entries_bytes: usize = listing.entries.iter().map(estimate_file_entry_bytes).sum();
    std::mem::size_of::<DirectoryListing>()
        .saturating_add(listing.path.len())
        .saturating_add(listing.parent.as_ref().map_or(0, String::len))
        .saturating_add(entries_bytes)
}

fn estimate_file_metadata_bytes(metadata: &FileMetadata) -> usize {
    let fields_bytes: usize = metadata
        .fields
        .iter()
        .map(|(k, v)| k.len().saturating_add(v.len()).saturating_add(32))
        .sum();
    std::mem::size_of::<FileMetadata>()
        .saturating_add(metadata.kind.len())
        .saturating_add(metadata.summary.as_ref().map_or(0, String::len))
        .saturating_add(fields_bytes)
}

fn estimate_image_metadata_bytes(metadata: &ImageMetadata) -> usize {
    let exif_bytes: usize = metadata
        .exif
        .iter()
        .map(|(k, v)| k.len().saturating_add(v.len()).saturating_add(32))
        .sum();
    std::mem::size_of::<ImageMetadata>().saturating_add(exif_bytes)
}

fn estimate_tree_node_bytes(node: &TreeNode) -> usize {
    let children_bytes: usize = node.children.iter().map(estimate_tree_node_bytes).sum();
    std::mem::size_of::<TreeNode>()
        .saturating_add(node.name.len())
        .saturating_add(node.path.len())
        .saturating_add(children_bytes)
}

fn estimate_folder_metrics_bytes(metrics: &FolderMetrics) -> usize {
    let subdirs_bytes: usize = metrics
        .subdirectories
        .iter()
        .map(estimate_tree_node_bytes)
        .sum();
    std::mem::size_of::<FolderMetrics>().saturating_add(subdirs_bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resizing_evicts_in_recency_order_and_zero_rejects_new_work() {
        let cache = BoundedByteLru::new(4, 200);
        cache.put(1, "one", 25);
        cache.put(2, "two", 50);
        assert_eq!(cache.get(&1), Some("one"));
        cache.set_max_bytes(50);
        assert!(cache.contains_key(&1));
        assert!(!cache.contains_key(&2));
        cache.set_max_bytes(0);
        cache.put(3, "three", 1);
        let stats = cache.stats();
        assert_eq!(
            (stats.count, stats.estimated_bytes, stats.max_bytes),
            (0, 0, 0)
        );
        assert_eq!((stats.evictions, stats.bypasses, stats.hits), (2, 1, 1));
        cache.set_max_bytes(200);
        cache.put(4, "four", 100);
        cache.clear();
        assert_eq!(cache.stats().count, 0);
        assert_eq!(cache.stats().evictions, 2);
    }

    #[test]
    fn session_stats_preserve_budget_and_validate_before_clearing() {
        let cache = SessionCache::new();
        let defaults = cache.session_stats(None, false).unwrap();
        assert_eq!(defaults.len(), 8);
        assert_eq!(
            defaults.iter().map(|s| s.max_bytes).sum::<usize>(),
            DEFAULT_CACHE_BYTES
        );
        let limit = 65_537;
        let resized = cache.session_stats(Some(limit), false).unwrap();
        let sum = resized.iter().map(|s| s.max_bytes as u64).sum::<u64>();
        assert!((limit - 7..=limit).contains(&sum));
        let tmp = std::env::current_dir().unwrap();
        let path = tmp.to_string_lossy();
        cache.put_directory_listing(
            &path,
            DirectoryListing {
                path: path.to_string(),
                parent: None,
                entries: vec![],
                is_network: false,
            },
        );
        assert!(cache.has_directory_listing(&path));
        assert!(cache.session_stats(Some(u64::MAX), true).is_err());
        assert!(cache.has_directory_listing(&path));
        assert!(cache
            .session_stats(None, true)
            .unwrap()
            .iter()
            .all(|s| s.count == 0));
        assert_eq!(
            cache.session_stats(None, false).unwrap()[0].max_bytes,
            resized[0].max_bytes
        );
        cache.session_stats(Some(0), false).unwrap();
        cache.put_directory_listing(
            &path,
            DirectoryListing {
                path: path.to_string(),
                parent: None,
                entries: vec![],
                is_network: false,
            },
        );
        assert!(!cache.has_directory_listing(&path));
        assert!(cache.listing_stored_at.lock().unwrap().is_empty());
        let off = cache.session_stats(None, false).unwrap();
        assert!(off.iter().all(|s| s.max_bytes == 0 && s.count == 0));
        assert_eq!(off[1].bypasses, 1);
    }

    /// The cache's byte budget counts what a link entry carries about its link.
    #[test]
    fn a_link_entrys_fields_count_toward_its_size() {
        let plain = FileEntry {
            name: "link".to_string(),
            path: r"C:\work\link".to_string(),
            is_dir: true,
            is_symlink: true,
            is_hidden: false,
            is_system: false,
            size: 0,
            modified: String::new(),
            extension: String::new(),
            permissions: None,
            symlink_target: Some(r"C:\data".to_string()),
            git_status: None,
            created: String::new(),
            accessed: String::new(),
            attributes: String::new(),
            link_kind: None,
            link_state: None,
        };
        let link = FileEntry {
            link_kind: Some("junction".to_string()),
            link_state: Some("not-checked".to_string()),
            ..plain.clone()
        };
        assert_eq!(
            estimate_file_entry_bytes(&link),
            estimate_file_entry_bytes(&plain) + "junction".len() + "not-checked".len()
        );
    }

    /// A thumbnail shows what a file holds. For a link that is what its
    /// target holds: the link itself does not change when the target does,
    /// and stamped by the link, the old picture was served for ever.
    #[cfg(unix)]
    #[test]
    fn a_thumbnail_of_a_link_is_not_served_after_its_target_changed() {
        let dir = unique_temp_dir("thumbnail-link");
        let target = dir.join("picture.jpg");
        let link = dir.join("shortcut.jpg");
        std::fs::write(&target, b"first picture").unwrap();
        std::os::unix::fs::symlink(&target, &link).unwrap();
        let cache = SessionCache::default();
        let path = link.to_string_lossy().to_string();

        cache.put_thumbnail(&path, Some(256), b"thumbnail of the first".to_vec());
        assert_eq!(
            cache.get_thumbnail(&path, Some(256)).as_deref(),
            Some(&b"thumbnail of the first"[..])
        );

        std::fs::write(&target, b"a second, longer picture").unwrap();

        assert_eq!(cache.get_thumbnail(&path, Some(256)), None);
        let _ = std::fs::remove_dir_all(dir);
    }

    /// The one-pass matcher must agree with the plain comparison it replaced,
    /// for every pairing of a cache key with a set of invalidated paths.
    #[test]
    fn batched_invalidation_matches_the_per_path_comparison() {
        let paths = [
            r"c:\",
            r"c:\users",
            r"c:\users\test",
            r"c:\users\test\notes.txt",
            r"c:\users\tester",
            r"c:\users\test\photos\2025\a.jpg",
            r"d:\",
            r"d:\media",
            r"\\nas\share",
            r"\\nas\share\films\a.mkv",
            r"\\nas\shared",
        ];
        for mask in 1u32..(1 << paths.len()) {
            // Sets of up to three paths cover every interaction that matters.
            if mask.count_ones() > 3 {
                continue;
            }
            let chosen: Vec<&str> = paths
                .iter()
                .enumerate()
                .filter(|(index, _)| mask & (1 << index) != 0)
                .map(|(_, path)| *path)
                .collect();
            let targets = InvalidatedPaths::new(chosen.iter().map(|path| (path.to_string(), None)));
            for key in paths {
                let covered = chosen
                    .iter()
                    .any(|target| path_is_same_or_descendant(key, target));
                // Folder metrics go when the folder is a target, below one or above one.
                let metrics = chosen.iter().any(|target| {
                    path_is_same_or_descendant(key, target)
                        || path_is_same_or_descendant(target, key)
                });
                assert_eq!(targets.covers(key), covered, "covers {key} for {chosen:?}");
                assert_eq!(
                    targets.covers(key) || targets.is_ancestor(key),
                    metrics,
                    "metrics {key} for {chosen:?}"
                );
            }
        }
    }

    #[test]
    fn removal_leaves_the_cache_bounded_and_usable_without_rebuilding_its_order() {
        let cache = BoundedByteLru::<String, u32>::new(4, 1024);
        for round in 0..200u32 {
            cache.put(format!("key-{round}"), round, 8);
            cache.remove_where(|key, _| key.ends_with('7'));
        }
        let stats = cache.stats();
        assert!(stats.count <= 4, "{} entries", stats.count);
        assert_eq!(cache.get(&"key-199".to_string()), Some(199));
        assert_eq!(cache.get(&"key-197".to_string()), None);
    }
    use std::time::SystemTime;

    fn unique_temp_dir(label: &str) -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-session-cache-{label}-{}-{nanos}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn expanders_follow_children_even_if_their_parent_stamp_did_not_change() {
        let root = unique_temp_dir("expander");
        let child = root.join("Child");
        fs::create_dir(&child).unwrap();
        let cache = SessionCache::new();
        let path = root.to_string_lossy();
        let read = || {
            cache
                .read_subdirectories(&path)
                .expect("list")
                .remove(0)
                .has_children
        };
        assert!(!read());
        let stamp = PathStamp::for_path(&root);
        // Ensure distinct times on filesystems with coarse timestamp precision.
        std::thread::sleep(std::time::Duration::from_millis(20));
        fs::create_dir(child.join("First")).unwrap();
        assert_eq!(stamp, PathStamp::for_path(&root));
        assert!(read());
        std::thread::sleep(std::time::Duration::from_millis(20));
        fs::remove_dir(child.join("First")).unwrap();
        assert!(!read());
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn recursive_sizes_expire_even_when_the_folder_time_is_unchanged() {
        let root = unique_temp_dir("metrics-expiry");
        let cache = SessionCache::new();
        let path = root.to_string_lossy();
        let cancel = std::sync::atomic::AtomicBool::new(false);
        fs::write(root.join("longer.txt"), b"a").unwrap();
        let key = SessionCache::normalize_key(&path);
        let mut metrics = RecentMetrics {
            checked: std::time::Instant::now() - DIRECTORY_LISTING_MAX_AGE,
            stamp: PathStamp::for_path(&root).unwrap(),
            value: cache.read_folder_metrics(&path, &cancel).unwrap(),
        };
        assert_eq!(metrics.value.size, 1);
        fs::write(root.join("longer.txt"), b"abcdef").unwrap();
        metrics.stamp = PathStamp::for_path(&root).unwrap();
        cache.folder_metrics.put(key, metrics, 100);
        assert_eq!(cache.read_folder_metrics(&path, &cancel).unwrap().size, 6);
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn bounded_byte_lru_evicts_least_recently_used_by_byte_budget() {
        let cache = BoundedByteLru::<String, Vec<u8>>::new(16, 100);
        cache.put("a".to_string(), vec![1; 40], 40);
        cache.put("b".to_string(), vec![2; 40], 40);
        // Touch "a" so "b" is oldest
        assert!(cache.get(&"a".to_string()).is_some());
        // Adding "c" (40 bytes) exceeds 100-byte budget -> "b" must be evicted
        cache.put("c".to_string(), vec![3; 40], 40);

        assert!(cache.get(&"a".to_string()).is_some());
        assert!(cache.get(&"b".to_string()).is_none());
        assert!(cache.get(&"c".to_string()).is_some());
        let stats = cache.stats();
        assert_eq!(stats.count, 2);
        assert_eq!(stats.estimated_bytes, 80);
        assert_eq!(stats.evictions, 1);
    }

    /// When each listing was read is kept beside the listings, which are
    /// limited in number. The times were not: one stayed for every folder
    /// ever listed, also after its listing was dropped or everything was
    /// cleared.
    #[test]
    fn the_times_of_listings_go_with_their_listings() {
        let root = unique_temp_dir("stamps");
        let cache = SessionCache::new();
        let folders = DEFAULT_DIR_LISTING_MAX_ENTRIES + 40;
        for index in 0..folders {
            let folder = root.join(format!("f{index}"));
            fs::create_dir_all(&folder).unwrap();
            let path = folder.to_string_lossy().to_string();
            cache.put_directory_listing(
                &path,
                DirectoryListing {
                    path: path.clone(),
                    parent: None,
                    entries: vec![],
                    is_network: false,
                },
            );
        }
        let times = |cache: &SessionCache| cache.listing_stored_at.lock().unwrap().len();
        assert!(
            times(&cache) <= DEFAULT_DIR_LISTING_MAX_ENTRIES,
            "{} times for at most {DEFAULT_DIR_LISTING_MAX_ENTRIES} listings",
            times(&cache)
        );

        cache.invalidate_path(&root.join(format!("f{}", folders - 1)).to_string_lossy());
        assert!(times(&cache) < DEFAULT_DIR_LISTING_MAX_ENTRIES);

        cache.clear_all();
        assert_eq!(times(&cache), 0);
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn ordered_views_move_once_and_do_not_bypass_change_invalidation() {
        let root = unique_temp_dir("ordered");
        let file = root.join("photo.jpg");
        fs::write(&file, b"photo").unwrap();
        let path = root.to_string_lossy().to_string();
        let cache = SessionCache::new();
        let make = || {
            let listing = simplefile_core::dir_list::list_directory_collect(path.clone()).unwrap();
            ListingView::new("original", listing, true, Default::default())
        };
        let mut view = make();
        assert_eq!(view.total(), 1);
        let estimate = view.retained_bytes();
        cache.remember_view(view);
        assert_eq!(cache.ordered_views.stats().estimated_bytes, estimate);
        view = cache.take_view(&path).expect("one owner");
        assert!(cache.take_view(&path).is_none());
        assert_eq!(cache.ordered_views.stats().estimated_bytes, 0);
        cache.remember_view(view);
        cache.invalidate_path(&file.to_string_lossy());
        assert!(!cache.has_ordered_view(&path));
        cache.remember_view(make());
        cache.clear_all();
        assert!(cache.take_view(&path).is_none());
        cache.remember_view(make());
        fs::remove_dir_all(&root).unwrap();
        assert!(cache.take_view(&path).is_none());
    }

    #[test]
    fn session_cache_selectively_invalidates_parent_listing_and_ancestor_metrics() {
        let root = unique_temp_dir("invalidate");
        let sub = root.join("sub");
        let nested = sub.join("nested");
        fs::create_dir_all(&nested).unwrap();
        let file = nested.join("note.txt");
        fs::write(&file, b"hello").unwrap();

        let sibling = root.join("sibling");
        fs::create_dir_all(&sibling).unwrap();

        let cache = SessionCache::new();
        let root_str = root.to_string_lossy().to_string();
        let sub_str = sub.to_string_lossy().to_string();
        let nested_str = nested.to_string_lossy().to_string();
        let file_str = file.to_string_lossy().to_string();
        let sibling_str = sibling.to_string_lossy().to_string();

        cache.put_directory_listing(
            &nested_str,
            DirectoryListing {
                path: nested_str.clone(),
                parent: Some(sub_str.clone()),
                entries: vec![],
                is_network: false,
            },
        );
        cache.put_directory_listing(
            &sibling_str,
            DirectoryListing {
                path: sibling_str.clone(),
                parent: Some(root_str.clone()),
                entries: vec![],
                is_network: false,
            },
        );
        cache.put_folder_metrics(
            &root_str,
            FolderMetrics {
                size: 5,
                item_count: 1,
                subdirectories: vec![],
                total_files: 0,
                total_folders: 0,
            },
        );
        cache.put_folder_metrics(
            &sub_str,
            FolderMetrics {
                size: 5,
                item_count: 1,
                subdirectories: vec![],
                total_files: 0,
                total_folders: 0,
            },
        );
        cache.put_folder_metrics(
            &sibling_str,
            FolderMetrics {
                size: 0,
                item_count: 0,
                subdirectories: vec![],
                total_files: 0,
                total_folders: 0,
            },
        );
        cache.put_file_metadata(
            &file_str,
            FileMetadata {
                kind: "text".to_string(),
                summary: None,
                fields: vec![],
            },
        );

        // Mutating `root/sub/nested/note.txt` should invalidate:
        // - `file_metadata` for `note.txt`
        // - `directory_listings` for `nested` (its parent)
        // - `folder_metrics` for `sub` and `root` (its ancestors)
        // While keeping `sibling` directory listing and `sibling` folder metrics intact!
        cache.invalidate_path(&file_str);

        assert!(cache.get_file_metadata(&file_str).is_none());
        assert!(cache.get_directory_listing(&nested_str).is_none());
        assert!(cache.get_folder_metrics(&sub_str).is_none());
        assert!(cache.get_folder_metrics(&root_str).is_none());

        assert!(cache.get_directory_listing(&sibling_str).is_some());
        assert!(cache.get_folder_metrics(&sibling_str).is_some());

        let _ = fs::remove_dir_all(&root);
    }
}
